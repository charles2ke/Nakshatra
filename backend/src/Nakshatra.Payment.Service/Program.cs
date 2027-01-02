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
builder.Services.AddScoped<GiftCardPurchases>();
builder.Services.AddScoped<OrderPayments>();
builder.Services.AddHostedService<RefundOnCancellationConsumer>();
builder.Services.AddHostedService<RefundOnLateCaptureConsumer>();
builder.Services.AddHostedService<PaymentAttemptRecoveryService>();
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

// The purchase key is a recovery capability and travels only in the request body.
app.MapPost("/api/gift-cards", async (
    GiftCardPurchaseRequest request,
    GiftCardPurchases purchases,
    HttpContext context,
    CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var outcome = await purchases.BuyAsync(request, ct);
    return Results.Json(outcome.Body, statusCode: outcome.Status);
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
