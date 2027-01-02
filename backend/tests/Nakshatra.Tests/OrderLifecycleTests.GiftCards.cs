using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using Nakshatra.Payment.Service;
using CatalogService = Nakshatra.Catalog.Service.ServiceMarker;
using OrderEntity = Nakshatra.Shared.Models.Order;
using PaymentService = Nakshatra.Payment.Service.ServiceMarker;

namespace Nakshatra.Tests;

/// <summary>Gift cards: purchase, partial redemption, balance lookup, reversal and refund, with the ledger behind them.</summary>
public partial class OrderLifecycleTests
{
    [Fact]
    public async Task Gift_card_payment_persists_recoverable_attempt_progress()
    {
        var order = TestHosts.AwaitingPayment(50);
        using var payments = TestHosts.PaymentServiceFor(order);
        using var client = payments.CreateClient();
        var code = await BuyGiftCardAsync(client, order.UserId, 50);

        Assert.Equal(HttpStatusCode.Created, (await PayAsync(client, order, null, code, method: "GiftCard")).StatusCode);

        var attempt = await payments.Services.GetRequiredService<IDocumentRepository<PaymentAttempt>>().GetAsync(order.Id);
        Assert.NotNull(attempt);
        Assert.NotEmpty(attempt.GiftCardId);
        Assert.NotEmpty(attempt.GiftPaymentId);
        Assert.True(attempt.GiftCardDebited);
        Assert.True(attempt.GiftPaymentRecorded);
        Assert.Equal(50m, attempt.GiftCardAmount);
    }

    [Fact]
    public async Task Gift_cards_pay_part_of_an_order_and_are_refunded_when_it_is_cancelled()
    {
        using var catalog = TestHosts.Create<CatalogService>();
        using var orders = OrderServiceUsing(catalog);
        using var payments = TestHosts.Create<PaymentService>(s => s.Route<OrderClient>(() => orders.Server.CreateHandler()));
        using var catalogClient = catalog.CreateClient();
        using var orderClient = orders.CreateClient();
        using var paymentClient = payments.CreateClient();
        var order = await PlaceOrderAsync(orderClient, await CreateProductAsync(catalogClient, stock: 5), 1);
        var code = await BuyGiftCardAsync(paymentClient, order.UserId, 50);

        var paid = await PayAsync(paymentClient, order, "4242424242424242", code, 30);
        Assert.Equal(HttpStatusCode.Created, paid.StatusCode);
        await Eventually(async () => (await GetOrderAsync(orderClient, order.Id)).Status == OrderStatus.Paid);
        // The code is accepted however it is typed.
        Assert.Equal(20m, (await BalanceAsync(paymentClient, code.ToLowerInvariant().Replace("-", " "))).GetProperty("balance").GetDecimal());

        var recorded = (await paymentClient.GetFromJsonAsync<List<Shared.Models.Payment>>($"/api/payments/by-order/{order.Id}", ServiceDefaults.JsonOptions))!;
        Assert.Equal(order.Total, recorded.Sum(p => p.Amount));
        Assert.Equal(30m, Assert.Single(recorded, p => p.Method == PaymentMethod.GiftCard).Amount);

        (await orderClient.PostAsync($"/api/orders/{order.Id}/cancel", null)).EnsureSuccessStatusCode();
        await Eventually(async () => (await BalanceAsync(paymentClient, code)).GetProperty("balance").GetDecimal() == 50m);

        var card = await BalanceAsync(paymentClient, code);
        var entries = card.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(["Issued", "Redeemed", "Refunded"], entries.Select(e => e.GetProperty("kind").GetString()));
        Assert.Equal(50m, entries.Sum(e => e.GetProperty("amount").GetDecimal()));
        await Eventually(async () => (await paymentClient.GetFromJsonAsync<List<Shared.Models.Payment>>(
            $"/api/payments/by-order/{order.Id}", ServiceDefaults.JsonOptions))!.All(p => p.Status == PaymentStatus.Refunded));
    }

    [Fact]
    public async Task A_declined_card_gives_the_gift_card_amount_back()
    {
        var order = TestHosts.AwaitingPayment(80);
        using var payments = TestHosts.PaymentServiceFor(order);
        using var client = payments.CreateClient();
        var code = await BuyGiftCardAsync(client, order.UserId, 50);

        // 4000 0000 0000 0000-style numbers ending in 0000 are declined by the simulated gateway.
        Assert.Equal(HttpStatusCode.BadRequest, (await PayAsync(client, order, "4000000000050000", code)).StatusCode);

        var card = await BalanceAsync(client, code);
        Assert.Equal(50m, card.GetProperty("balance").GetDecimal());
        Assert.Equal(["Issued", "Redeemed", "Reversed"], card.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("kind").GetString()));

        Assert.Equal(HttpStatusCode.Created, (await PayAsync(client, order, "4242424242424242", code)).StatusCode);
        Assert.Equal(0m, (await BalanceAsync(client, code)).GetProperty("balance").GetDecimal());
    }

    [Fact]
    public async Task Gift_cards_are_only_accepted_for_their_currency_and_balance()
    {
        var order = TestHosts.AwaitingPayment(80);
        using var payments = TestHosts.PaymentServiceFor(order);
        using var client = payments.CreateClient();
        var dollars = await BuyGiftCardAsync(client, order.UserId, 50);
        var euros = await BuyGiftCardAsync(client, order.UserId, 100, "EUR");

        Assert.Equal(HttpStatusCode.NotFound, (await PayAsync(client, order, "4242424242424242", "NKGC-0000-0000-0000-0000")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PayAsync(client, order, "4242424242424242", euros)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PayAsync(client, order, "4242424242424242", dollars, 60)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PayAsync(client, order, null, dollars, method: "GiftCard")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/gift-cards/balance", new { code = "nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/gift-cards", new { userId = "u", amount = 1, method = "UPI" })).StatusCode);

        // None of the refusals touched the balance, and the list never exposes a code.
        Assert.Equal(50m, (await BalanceAsync(client, dollars)).GetProperty("balance").GetDecimal());
        var listed = await client.GetStringAsync($"/api/gift-cards/user/{order.UserId}");
        Assert.DoesNotContain(dollars, listed);
        Assert.Contains(dollars[^4..], listed);
    }

    [Fact]
    public async Task A_gift_card_can_pay_for_a_whole_order_and_concurrent_payments_never_overspend_it()
    {
        var orders = Enumerable.Range(0, 5).Select(_ => TestHosts.AwaitingPayment(40)).ToList();
        using var payments = TestHosts.Create<PaymentService>(s =>
        {
            s.Route<OrderClient>(() => new LambdaHttpMessageHandler(request =>
                TestHosts.Json(orders.Single(o => request.RequestUri!.AbsolutePath.EndsWith(o.Id, StringComparison.Ordinal)))));
            s.AddSingleton<IEventPublisher>(new CapturingPublisher());
        });
        using var client = payments.CreateClient();
        var code = await BuyGiftCardAsync(client, "buyer", 100);

        var results = await Task.WhenAll(orders.Select(o => PayAsync(client, o, null, code, method: "GiftCard")));

        Assert.Equal(2, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        var card = await BalanceAsync(client, code);
        Assert.Equal(20m, card.GetProperty("balance").GetDecimal());
        Assert.Equal(20m, card.GetProperty("entries").EnumerateArray().Sum(e => e.GetProperty("amount").GetDecimal()));
    }

    private static async Task<string> BuyGiftCardAsync(HttpClient payments, string userId, decimal amount, string currency = "USD")
    {
        var response = await payments.PostAsJsonAsync("/api/gift-cards", new
        {
            userId, amount, currency, method = "Card", cardNumber = "4242424242424242", cardHolder = "Asha", expiry = "12/34", cvv = "123",
            purchaseKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!;
    }

    private static async Task<JsonElement> BalanceAsync(HttpClient payments, string code)
    {
        var response = await payments.PostAsJsonAsync("/api/gift-cards/balance", new { code });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<HttpResponseMessage> PayAsync(
        HttpClient payments, OrderEntity order, string? cardNumber, string giftCardCode, decimal? giftCardAmount = null, string method = "Card")
        => payments.PostAsJsonAsync("/api/payments", new
        {
            orderId = order.Id, userId = order.UserId, amount = order.Total, currency = order.Currency, method,
            cardNumber, cardHolder = "Asha", expiry = "12/34", cvv = "123", giftCardCode, giftCardAmount
        });

    /// <summary>Waits for work that happens on the event bus.</summary>
    private static async Task Eventually(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The expected state was not reached within 5 seconds.");
    }
}
