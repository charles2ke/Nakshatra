using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNakshatraInfrastructure(builder.Configuration);
builder.Services.AddHttpClient<CatalogClient>();
builder.Services.AddSingleton<OrderPricing>();
builder.Services.AddSingleton<TaxCalculator>();
builder.Services.AddSingleton<CurrencyConverter>();
builder.Services.AddScoped<OrderCheckout>();
builder.Services.AddSingleton<SubscriptionOptions>();
builder.Services.AddScoped<SubscriptionBilling>();
builder.Services.AddHostedService<PaymentStreamConsumer>();
builder.Services.AddHostedService<SubscriptionWorker>();

var app = builder.Build();
// Bad rates stop the service at start-up instead of failing the first checkout.
app.Services.GetRequiredService<CurrencyConverter>();
app.Services.GetRequiredService<TaxCalculator>();
app.UseNakshatraDefaults("order-service");

// Prices a checkout without placing it: item subtotal, coupon, delivery options, gift wrap and tax.
// An invalid coupon is reported in the quote rather than failing it, so the shopper can fix the code.
app.MapPost("/api/orders/quote", async (
    CreateOrderRequest request,
    OrderCheckout checkout,
    CancellationToken ct) =>
{
    if (ValidateCheckout(request, requireUser: false) is { } invalid)
    {
        return invalid;
    }

    var (priced, failure) = await checkout.PriceAsync(request, DateTime.UtcNow, ct);
    if (priced is null)
    {
        return failure!.ToResult();
    }

    var (price, coupon) = (priced.Price, priced.Coupon);
    return Results.Ok(new
    {
        priced.Items,
        price.Subtotal,
        price.Discount,
        couponCode = coupon is { Applied: true } ? coupon.Code : string.Empty,
        couponError = coupon?.Error,
        price.ShippingFee,
        price.GiftWrapFee,
        price.Tax,
        taxLines = price.Taxes.Lines,
        taxCountry = price.Taxes.Country,
        taxRegion = price.Taxes.Region,
        price.Total,
        priced.Money.Currency,
        deliverySpeed = priced.Speed,
        price.EstimatedDelivery,
        priced.DeliveryOptions,
        priced.FreeShippingThreshold
    });
});

// Currencies a checkout can be charged in, with the configured units per US dollar.
app.MapGet("/api/orders/currencies", (CurrencyConverter converter) => Results.Ok(new
{
    baseCurrency = CurrencyConverter.BaseCurrency,
    converter.Rates
}));

// Lets the portal show progress towards free shipping from the cart, before there is a quote.
app.MapGet("/api/orders/shipping-policy", (OrderPricing pricing) => Results.Ok(new
{
    pricing.FreeShippingThreshold,
    OrderPricing.StandardShippingFee
}));

// Orders are persisted in MongoDB and streamed to Kafka for fulfillment, billing and analytics.
app.MapPost("/api/orders", async (
    CreateOrderRequest request,
    OrderCheckout checkout,
    CancellationToken ct) =>
{
    if (ValidateCheckout(request, requireUser: true) is { } invalid)
    {
        return invalid;
    }

    var (order, failure) = await checkout.PlaceAsync(request, subscription: null, ct);
    return order is null ? failure!.ToResult() : Results.Created($"/api/orders/{order.Id}", order);
});

app.MapGet("/api/orders", async (IDocumentRepository<Order> repo, CancellationToken ct) =>
    Results.Ok((await repo.ListAsync(ct)).OrderByDescending(o => o.CreatedAt).ToList()));

app.MapGet("/api/orders/user/{userId}", async (string userId, IDocumentRepository<Order> repo, CancellationToken ct) =>
    Results.Ok((await repo.FindAsync(o => o.UserId == userId, ct)).OrderByDescending(o => o.CreatedAt).ToList()));

app.MapGet("/api/orders/{id}", async (string id, IDocumentRepository<Order> repo, CancellationToken ct) =>
    await repo.GetAsync(id, ct) is { } order ? Results.Ok(order) : Results.NotFound());

app.MapGet("/api/orders/{id}/status", async (string id, IDocumentRepository<Order> repo, CancellationToken ct) =>
{
    var order = await repo.GetAsync(id, ct);
    return order is null
        ? Results.NotFound()
        : Results.Ok(new { orderId = order.Id, status = order.Status, history = order.History });
});

app.MapPost("/api/orders/{id}/status", async (
    string id,
    UpdateOrderStatusRequest request,
    IDocumentRepository<Order> repo,
    IDocumentRepository<OrderCancellationWork> cancellationWorkRepo,
    IEventPublisher publisher,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    var order = await repo.GetAsync(id, ct);
    if (order is null)
    {
        return Results.NotFound();
    }

    if (!Enum.TryParse<OrderStatus>(request.Status, ignoreCase: true, out var status))
    {
        return Results.BadRequest(new { error = $"Unknown status '{request.Status}'." });
    }

    // Returns restock and refund, so they only go through the return endpoints.
    if (status is OrderStatus.ReturnRequested or OrderStatus.Returned)
    {
        return Results.BadRequest(new { error = "Use the return endpoints to request or complete a return." });
    }

    if (OrderReturns.IsInReturn(order))
    {
        return Results.Conflict(new { error = "Orders being returned cannot change status." });
    }

    if (status == OrderStatus.Cancelled)
    {
        var note = string.IsNullOrWhiteSpace(request.Note) ? "Order cancelled." : request.Note;
        return Results.Ok(await OrderCancellation.CancelAsync(repo, cancellationWorkRepo, publisher, catalog, order, note, ct));
    }

    if (order.Status == OrderStatus.Cancelled)
    {
        return Results.Conflict(new { error = "Cancelled orders cannot change status." });
    }

    var updated = await OrderStatusUpdater.ApplyAsync(repo, publisher, order, status, request.Note ?? string.Empty, ct);
    return Results.Ok(updated);
});

// Customer and admin cancellation. Repeating the call is harmless: stock is only released once.
app.MapPost("/api/orders/{id}/cancel", async (
    string id,
    IDocumentRepository<Order> repo,
    IDocumentRepository<OrderCancellationWork> cancellationWorkRepo,
    IEventPublisher publisher,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    var order = await repo.GetAsync(id, ct);
    if (order is null)
    {
        return Results.NotFound();
    }

    if (order.Status is OrderStatus.Shipped or OrderStatus.Delivered)
    {
        return Results.Conflict(new { error = "Shipped orders cannot be cancelled." });
    }

    if (OrderReturns.IsInReturn(order))
    {
        return Results.Conflict(new { error = "Orders being returned cannot be cancelled." });
    }

    var updated = await OrderCancellation.CancelAsync(repo, cancellationWorkRepo, publisher, catalog, order, "Cancelled by user.", ct);
    return Results.Ok(updated);
});

// A customer asks to return a delivered order within the return window. Asking again is harmless.
app.MapPost("/api/orders/{id}/return", async (
    string id,
    ReturnOrderRequest request,
    IDocumentRepository<Order> repo,
    IEventPublisher publisher,
    CancellationToken ct) =>
{
    var reason = request.Reason?.Trim() ?? string.Empty;
    if (reason.Length is 0 or > OrderReturns.MaxReasonLength)
    {
        return Results.BadRequest(new { error = $"A return reason of 1 to {OrderReturns.MaxReasonLength} characters is required." });
    }

    var order = await repo.GetAsync(id, ct);
    if (order is null)
    {
        return Results.NotFound();
    }

    if (order.Status == OrderStatus.ReturnRequested)
    {
        return Results.Ok(order);
    }

    if (OrderReturns.CheckEligibility(order, DateTime.UtcNow) is { } notEligible)
    {
        return Results.Conflict(new { error = notEligible });
    }

    order.ReturnReason = reason;
    return Results.Ok(await OrderStatusUpdater.ApplyAsync(repo, publisher, order, OrderStatus.ReturnRequested, $"Return requested: {reason}", ct));
});

// The returned goods arrived: restock them and stream Returned, which refunds the payment.
// Repeating the call resumes an interrupted completion without restocking twice.
app.MapPost("/api/orders/{id}/return/complete", async (
    string id,
    IDocumentRepository<Order> repo,
    IDocumentRepository<OrderReturnWork> returnWorkRepo,
    IEventPublisher publisher,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    var order = await repo.GetAsync(id, ct);
    if (order is null)
    {
        return Results.NotFound();
    }

    if (!OrderReturns.IsInReturn(order))
    {
        return Results.Conflict(new { error = "Only orders with a requested return can be completed." });
    }

    return Results.Ok(await OrderReturns.CompleteAsync(repo, returnWorkRepo, publisher, catalog, order, ct));
});

app.MapSubscriptions();

// Promotion codes applied at checkout.
app.MapGet("/api/coupons", async (IDocumentRepository<Coupon> repo, CancellationToken ct) =>
    Results.Ok((await repo.ListAsync(ct)).OrderBy(c => c.Id).ToList()));

app.MapPost("/api/coupons", async (CouponRequest request, IDocumentRepository<Coupon> repo, CancellationToken ct) =>
{
    var code = Coupons.Normalize(request.Code);
    if ((Coupons.ValidateCode(code) ?? Coupons.Validate(request)) is { } error)
    {
        return Results.BadRequest(new { error });
    }

    var coupon = new Coupon { Id = code };
    Coupons.Apply(coupon, request);
    return await repo.TryCreateAsync(coupon, ct)
        ? Results.Created($"/api/coupons/{code}", coupon)
        : Results.Conflict(new { error = $"Coupon '{code}' already exists." });
});

app.MapPut("/api/coupons/{code}", async (string code, CouponRequest request, IDocumentRepository<Coupon> repo, CancellationToken ct) =>
{
    if (Coupons.Validate(request) is { } error)
    {
        return Results.BadRequest(new { error });
    }

    var coupon = await repo.GetAsync(Coupons.Normalize(code), ct);
    if (coupon is null)
    {
        return Results.NotFound();
    }

    Coupons.Apply(coupon, request);
    await repo.UpsertAsync(coupon, ct);
    return Results.Ok(coupon);
});

app.MapDelete("/api/coupons/{code}", async (string code, IDocumentRepository<Coupon> repo, CancellationToken ct) =>
    await repo.DeleteAsync(Coupons.Normalize(code), ct) ? Results.NoContent() : Results.NotFound());

await SeedData.SeedAsync(app.Services, Coupons.Seed);
app.Run();

static IResult? ValidateCheckout(CreateOrderRequest request, bool requireUser)
{
    if ((requireUser && string.IsNullOrWhiteSpace(request.UserId)) || request.Items is not { Count: > 0 })
    {
        return Results.BadRequest(new { error = "An order requires a user and at least one item." });
    }

    if (request.Items.Any(line => line.Quantity <= 0))
    {
        return Results.BadRequest(new { error = "Item quantities must be greater than zero." });
    }

    if (request.DeliverySpeed is { } speed && !Enum.IsDefined(speed))
    {
        return Results.BadRequest(new { error = $"Unknown delivery speed '{speed}'." });
    }

    if ((request.Country?.Length ?? 0) > MaxPlaceLength || (request.Region?.Length ?? 0) > MaxPlaceLength)
    {
        return Results.BadRequest(new { error = $"The country and region must be at most {MaxPlaceLength} characters." });
    }

    return request.GiftMessage?.Trim().Length > MaxGiftMessageLength
        ? Results.BadRequest(new { error = $"Gift messages must be at most {MaxGiftMessageLength} characters." })
        : null;
}

public record CreateOrderLine(string ProductId, int Quantity);

public record CreateOrderRequest(
    string? UserId,
    List<CreateOrderLine> Items,
    string? ShippingAddress,
    string? CouponCode = null,
    DeliverySpeed? DeliverySpeed = null,
    bool GiftWrap = false,
    string? GiftMessage = null,
    bool BuyNow = false,
    string? Currency = null,
    string? Country = null,
    string? Region = null);

public record UpdateOrderStatusRequest(string Status, string? Note);

public partial class Program
{
    private const int MaxGiftMessageLength = 250;
    private const int MaxPlaceLength = 100;
}
