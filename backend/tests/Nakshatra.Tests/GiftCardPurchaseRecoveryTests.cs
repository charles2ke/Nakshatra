using System.Linq.Expressions;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nakshatra.Payment.Service;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Tests;

public class GiftCardPurchaseRecoveryTests
{
    private static GiftCardPurchaseRequest Request() => new(
        "buyer", 25, "USD", "Card", null, null, null, null, "pm_test",
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());

    [Fact]
    public async Task Unknown_charge_outcome_retries_same_intent_and_delivers_same_code()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var cards = new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString());
        var provider = new RecordingProvider(intents) { ThrowAfterCapture = true };
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(cards), provider);
        var request = Request();

        await Assert.ThrowsAsync<HttpRequestException>(() => purchases.BuyAsync(request, default));
        var pending = Assert.Single(await intents.ListAsync());
        Assert.Equal("Pending", pending.Status);
        Assert.Equal(409, (await purchases.BuyAsync(request with { RecoverOnly = true }, default)).Status);
        Assert.Equal(409, (await purchases.BuyAsync(request with { PaymentMethodToken = "other" }, default)).Status);
        Assert.Equal(409, (await purchases.BuyAsync(request with { CardNumber = "4242424242424242" }, default)).Status);

        var (status, body) = await purchases.BuyAsync(request, default);
        var (_, recovered) = await purchases.BuyAsync(request with { RecoverOnly = true, CardNumber = null, Cvv = null, PaymentMethodToken = null }, default);
        Assert.Equal(201, status);
        Assert.Equal(JsonSerializer.Serialize(body), JsonSerializer.Serialize(recovered));
        Assert.Equal(1, provider.Charges);
        Assert.Single(await cards.ListAsync());
        Assert.Single(provider.Keys.Distinct());
        var stored = JsonSerializer.Serialize(await intents.ListAsync());
        var deliveredCode = JsonSerializer.SerializeToElement(body).GetProperty("code").GetString()!;
        Assert.DoesNotContain(request.PurchaseKey!, stored);
        Assert.DoesNotContain(deliveredCode, stored);
        Assert.DoesNotContain("4242424242424242", stored);
        Assert.DoesNotContain("\"Cvv\"", stored);
        Assert.DoesNotContain(request.PaymentMethodToken!, stored);
    }

    [Fact]
    public async Task Unknown_raw_card_outcome_cannot_be_replayed_with_same_or_different_instrument()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var cards = new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString());
        var provider = new RecordingProvider(intents) { ThrowAfterCapture = true };
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(cards), provider);
        var request = Request() with { CardNumber = "4242424242424242", CardHolder = "Buyer", Expiry = "12/34", Cvv = "123", PaymentMethodToken = null };

        await Assert.ThrowsAsync<HttpRequestException>(() => purchases.BuyAsync(request, default));
        Assert.Equal("InFlight", Assert.Single(await intents.ListAsync()).Status);
        Assert.Equal(409, (await purchases.BuyAsync(request, default)).Status);
        Assert.Equal(409, (await purchases.BuyAsync(request with { CardNumber = "4000000000050000" }, default)).Status);
        Assert.Equal(409, (await purchases.BuyAsync(request with { Cvv = "999" }, default)).Status);
        Assert.Equal(409, (await purchases.BuyAsync(request with { RecoverOnly = true }, default)).Status);
        Assert.Single(provider.Keys);
        Assert.Empty(await cards.ListAsync());
        var stored = JsonSerializer.Serialize(await intents.ListAsync());
        Assert.DoesNotContain(request.CardNumber!, stored);
        Assert.DoesNotContain($"\"{request.Cvv}\"", stored);
    }

    [Fact]
    public async Task Concurrent_raw_card_requests_cannot_change_the_instrument_in_flight()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var cards = new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString());
        var provider = new BlockingProvider();
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(cards), provider);
        var request = Request() with { CardNumber = "4242424242424242", CardHolder = "Buyer", Expiry = "12/34", Cvv = "123", PaymentMethodToken = null };

        var first = purchases.BuyAsync(request, default);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Equal(409, (await purchases.BuyAsync(request with { CardNumber = "4000000000050000" }, default)).Status);
            Assert.Equal(409, (await purchases.BuyAsync(request, default)).Status);
            Assert.Equal(1, provider.Calls);
            Assert.Equal(request.CardNumber, provider.Instrument);
        }
        finally { provider.Release.TrySetResult(); }
        Assert.Equal(201, (await first).Status);
        Assert.Single(await cards.ListAsync());
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Tokenless_payment_with_unknown_outcome_is_not_resent()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var provider = new RecordingProvider(intents) { ThrowAfterCapture = true };
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString())), provider);
        var request = Request() with { Method = "UPI", PaymentMethodToken = null };

        await Assert.ThrowsAsync<HttpRequestException>(() => purchases.BuyAsync(request, default));
        Assert.Equal(409, (await purchases.BuyAsync(request, default)).Status);
        Assert.Single(provider.Keys);
    }

    [Fact]
    public async Task Provider_without_explicit_replay_guarantee_is_never_retried()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var provider = new UnknownOutcomeProvider();
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString())), provider);
        var request = Request();

        await Assert.ThrowsAsync<HttpRequestException>(() => purchases.BuyAsync(request, default));
        Assert.Equal(409, (await purchases.BuyAsync(request, default)).Status);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Legacy_pending_purchase_is_not_replayed()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var provider = new RecordingProvider(intents) { ThrowAfterCapture = true };
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString())), provider);
        var request = Request();
        await Assert.ThrowsAsync<HttpRequestException>(() => purchases.BuyAsync(request, default));
        var intent = Assert.Single(await intents.ListAsync());
        intent.RetryableWithToken = false;
        await intents.UpsertAsync(intent);

        Assert.Equal(409, (await purchases.BuyAsync(request, default)).Status);
        Assert.Single(provider.Keys);
    }

    [Fact]
    public async Task Captured_purchase_recovers_after_issuance_write_fails()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var cards = new FailingCardRepository();
        var provider = new RecordingProvider(intents);
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(cards), provider);
        var request = Request();

        await Assert.ThrowsAsync<InvalidOperationException>(() => purchases.BuyAsync(request, default));
        Assert.Equal("Captured", Assert.Single(await intents.ListAsync()).Status);
        Assert.Equal(201, (await purchases.BuyAsync(request with { RecoverOnly = true }, default)).Status);
        Assert.Equal(1, provider.Charges);
        Assert.Single(await cards.ListAsync());
    }

    [Fact]
    public async Task Concurrent_retries_issue_one_card_and_reject_key_reuse()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var cards = new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString());
        var provider = new RecordingProvider(intents);
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(cards), provider);
        var request = Request();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => purchases.BuyAsync(request, default)));

        Assert.All(results, result => Assert.Equal(201, result.Status));
        Assert.Single(results.Select(r => JsonSerializer.Serialize(r.Body)).Distinct());
        Assert.Single(await cards.ListAsync());
        Assert.Equal(1, provider.Charges);
        Assert.Equal(409, (await purchases.BuyAsync(request with { Amount = 50 }, default)).Status);
    }

    [Fact]
    public async Task Unknown_purchase_is_not_charged_after_provider_key_retention_window()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var provider = new RecordingProvider(intents) { ThrowAfterCapture = true };
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString())), provider);
        var request = Request();
        await Assert.ThrowsAsync<HttpRequestException>(() => purchases.BuyAsync(request, default));
        var intent = Assert.Single(await intents.ListAsync());
        intent.CreatedAt = DateTime.UtcNow.AddHours(-24);
        await intents.UpsertAsync(intent);

        Assert.Equal(409, (await purchases.BuyAsync(request, default)).Status);
        Assert.Equal(1, provider.Charges);
        Assert.Single(provider.Keys);
    }

    [Fact]
    public async Task Captured_purchase_can_be_recovered_after_idempotency_expiry()
    {
        var intents = new InMemoryDocumentRepository<GiftCardPurchaseIntent>(Guid.NewGuid().ToString());
        var cards = new FailingCardRepository();
        var provider = new RecordingProvider(intents);
        var purchases = new GiftCardPurchases(intents, new GiftCardLedger(cards), provider);
        var request = Request();
        await Assert.ThrowsAsync<InvalidOperationException>(() => purchases.BuyAsync(request, default));
        var intent = Assert.Single(await intents.ListAsync());
        intent.CreatedAt = DateTime.UtcNow.AddDays(-2);
        await intents.UpsertAsync(intent);

        Assert.Equal(201, (await purchases.BuyAsync(request with { RecoverOnly = true }, default)).Status);
        Assert.Single(provider.Keys);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"unavailable"}}""")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"message":"busy"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"type":"idempotency_error"}}""")]
    [InlineData(HttpStatusCode.OK, """{"id":"pi_123","status":"processing"}""")]
    [InlineData(HttpStatusCode.OK, """{"status":"succeeded"}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task Stripe_ambiguous_results_do_not_become_declines(HttpStatusCode status, string body)
    {
        var handler = new LambdaHttpMessageHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });
        var provider = new StripePaymentProvider(new HttpClient(handler), new StripeOptions { SecretKey = "test" }, NullLogger<StripePaymentProvider>.Instance);
        var request = new PaymentRequest("purchase", "buyer", 25, "USD", "Card", null, null, null, null, "pm_test")
            { IdempotencyKey = "stable-key" };

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            try { await provider.AuthorizeAsync(request, PaymentMethod.Card); }
            catch (JsonException ex) { throw new HttpRequestException("Invalid provider response", ex); }
        });
    }

    private sealed class RecordingProvider(IDocumentRepository<GiftCardPurchaseIntent> intents) : IPaymentProvider, IReplaySafeGiftCardPaymentProvider
    {
        private readonly object gate = new();
        private readonly HashSet<string> captures = [];
        public List<string> Keys { get; } = [];
        public bool ThrowAfterCapture { get; set; }
        public int Charges { get { lock (gate) return captures.Count; } }
        public string Name => "test";

        public async Task<GatewayResult> AuthorizeAsync(PaymentRequest request, PaymentMethod method, CancellationToken ct = default)
        {
            Assert.NotNull(await intents.GetAsync(request.OrderId["giftcard-".Length..], ct));
            await Task.Yield();
            lock (gate)
            {
                var key = Assert.IsType<string>(request.IdempotencyKey);
                Keys.Add(key);
                captures.Add(key);
                if (ThrowAfterCapture)
                {
                    ThrowAfterCapture = false;
                    throw new HttpRequestException("Simulated lost provider response.");
                }
            }
            return new GatewayResult(true, "masked", "", "provider-reference");
        }

        public Task<RefundResult> RefundAsync(Nakshatra.Shared.Models.Payment payment, CancellationToken ct = default) =>
            Task.FromResult(new RefundResult(true, ""));
    }

    private sealed class UnknownOutcomeProvider : IPaymentProvider
    {
        public int Calls;
        public string Name => "unknown";
        public Task<GatewayResult> AuthorizeAsync(PaymentRequest request, PaymentMethod method, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            throw new HttpRequestException("Unknown outcome.");
        }
        public Task<RefundResult> RefundAsync(Nakshatra.Shared.Models.Payment payment, CancellationToken ct = default) =>
            Task.FromResult(new RefundResult(true, ""));
    }

    private sealed class BlockingProvider : IPaymentProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public string? Instrument;
        public string Name => "blocking";
        public async Task<GatewayResult> AuthorizeAsync(PaymentRequest request, PaymentMethod method, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            Instrument = request.CardNumber;
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new GatewayResult(true, "masked", "", "provider-reference");
        }
        public Task<RefundResult> RefundAsync(Nakshatra.Shared.Models.Payment payment, CancellationToken ct = default) =>
            Task.FromResult(new RefundResult(true, ""));
    }

    private sealed class FailingCardRepository : IDocumentRepository<GiftCard>
    {
        private readonly InMemoryDocumentRepository<GiftCard> inner = new(Guid.NewGuid().ToString());
        private int failures = 1;
        public Task<IReadOnlyList<GiftCard>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);
        public Task<GiftCard?> GetAsync(string id, CancellationToken ct = default) => inner.GetAsync(id, ct);
        public Task<IReadOnlyList<GiftCard>> FindAsync(Expression<Func<GiftCard, bool>> predicate, CancellationToken ct = default) => inner.FindAsync(predicate, ct);
        public Task<GiftCard> UpsertAsync(GiftCard entity, CancellationToken ct = default) => inner.UpsertAsync(entity, ct);
        public Task<bool> TryCreateAsync(GiftCard entity, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref failures, 0) == 1) throw new InvalidOperationException("Simulated storage failure.");
            return inner.TryCreateAsync(entity, ct);
        }
        public Task<bool> TryReplaceAsync(Expression<Func<GiftCard, bool>> predicate, GiftCard entity, CancellationToken ct = default) => inner.TryReplaceAsync(predicate, entity, ct);
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => inner.DeleteAsync(id, ct);
    }
}
