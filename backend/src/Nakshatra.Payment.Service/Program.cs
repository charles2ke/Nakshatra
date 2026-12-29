using Nakshatra.Payment.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNakshatraInfrastructure(builder.Configuration);
builder.Services.AddPaymentProvider(builder.Configuration);
builder.Services.AddHttpClient<OrderClient>();
builder.Services.AddScoped<GiftCardLedger>();
builder.Services.AddScoped<OrderPayments>();
builder.Services.AddHostedService<RefundOnCancellationConsumer>();
builder.Services.AddHostedService<SubscriptionPaymentConsumer>();

var app = builder.Build();
app.UseNakshatraDefaults("payment-service");

// Payment gateway: authorizes and immediately captures, then streams the result on Kafka so the
// order service can flip the order to Paid and billing can raise the invoice.
app.MapPost("/api/payments", async (PaymentRequest request, OrderPayments orderPayments, CancellationToken ct) =>
{
    var outcome = await orderPayments.ChargeAsync(request, ct);
    return outcome is { StatusCode: StatusCodes.Status201Created, Body: Payment payment }
        ? Results.Created($"/api/payments/{payment.Id}", payment)
        : Results.Json(outcome.Body, statusCode: outcome.StatusCode);
});

// Saves a card for subscriptions with the simulated gateway. Real providers do this in the browser, so card
// numbers never reach the platform.
app.MapPost("/api/payments/methods", (SaveCardRequest request, IPaymentProvider provider) =>
{
    if (provider is not SimulatedPaymentProvider)
    {
        return Results.BadRequest(new { error = "Save the card with the payment provider in the browser and use its token." });
    }

    var (token, result) = PaymentGateway.SaveCard(request);
    return token is null
        ? Results.BadRequest(new { error = result.FailureReason })
        : Results.Ok(new { token, result.MaskedInstrument });
});

app.MapGet("/api/payments/{id}", async (string id, IDocumentRepository<Payment> repo, CancellationToken ct) =>
    await repo.GetAsync(id, ct) is { } payment ? Results.Ok(payment) : Results.NotFound());

app.MapGet("/api/payments/by-order/{orderId}", async (string orderId, IDocumentRepository<Payment> repo, CancellationToken ct) =>
    Results.Ok((await repo.FindAsync(p => p.OrderId == orderId, ct)).OrderByDescending(p => p.CreatedAt).ToList()));

app.MapPost("/api/payments/{id}/refund", async (
    string id,
    IDocumentRepository<Payment> repo,
    IEventPublisher publisher,
    IPaymentProvider provider,
    GiftCardLedger giftCards,
    CancellationToken ct) =>
{
    var payment = await repo.GetAsync(id, ct);
    if (payment is null)
    {
        return Results.NotFound();
    }

    var outcome = await PaymentRefunds.RefundAsync(payment, repo, publisher, provider, giftCards, ct);
    return outcome.Status switch
    {
        RefundStatus.Refunded => Results.Ok(payment),
        RefundStatus.NotRefundable => Results.Conflict(new { error = outcome.Error }),
        _ => Results.BadRequest(new { error = outcome.Error })
    };
});

// Buys a gift card. The response is the only time the code is shown; only its hash is stored.
app.MapPost("/api/gift-cards", async (
    GiftCardPurchaseRequest request,
    GiftCardLedger giftCards,
    IPaymentProvider provider,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.UserId))
    {
        return Results.BadRequest(new { error = "A user is required." });
    }

    var currency = string.IsNullOrWhiteSpace(request.Currency) ? "USD" : request.Currency.Trim().ToUpperInvariant();
    if (GiftCardRules.Validate(request.Amount, currency) is { } invalid)
    {
        return Results.BadRequest(new { error = invalid });
    }

    if (!Enum.TryParse<PaymentMethod>(request.Method, ignoreCase: true, out var method) || !Enum.IsDefined(method) || method == PaymentMethod.GiftCard)
    {
        return Results.BadRequest(new { error = $"Unsupported payment method '{request.Method}'." });
    }

    var charge = new PaymentRequest(
        $"giftcard-{Guid.NewGuid():N}", request.UserId, request.Amount, currency, method.ToString(),
        request.CardNumber, request.CardHolder, request.Expiry, request.Cvv, request.PaymentMethodToken);
    var result = await provider.AuthorizeAsync(charge, method, ct);
    if (!result.Approved)
    {
        return Results.BadRequest(new { error = result.FailureReason });
    }

    // Paid for now, so the shopper going away must not stop the card from being issued.
    var code = GiftCardLedger.NewCode();
    var card = await giftCards.IssueAsync(
        code, request.UserId, request.Amount, currency, provider.Name, result.ProviderReference, CancellationToken.None);
    return Results.Created($"/api/gift-cards/user/{Uri.EscapeDataString(request.UserId)}", new { code, card });
});

// The code travels in the body so it does not end up in access logs or browser history.
app.MapPost("/api/gift-cards/balance", async (GiftCardBalanceRequest request, GiftCardLedger giftCards, CancellationToken ct) =>
    await giftCards.FindAsync(request.Code, ct) is { } card
        ? Results.Ok(new { card.Last4, card.Currency, card.InitialAmount, card.Balance, card.Entries })
        : Results.NotFound(new { error = "Gift card was not found." }));

app.MapGet("/api/gift-cards/user/{userId}", async (string userId, GiftCardLedger giftCards, CancellationToken ct) =>
    Results.Ok(await giftCards.ListAsync(userId, ct)));

app.Run();

public partial class Program;
