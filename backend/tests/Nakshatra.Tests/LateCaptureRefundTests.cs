using System.Linq.Expressions;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Nakshatra.Payment.Service;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using OrderEntity = Nakshatra.Shared.Models.Order;
using PaymentEntity = Nakshatra.Shared.Models.Payment;

namespace Nakshatra.Tests;

public class LateCaptureRefundTests
{
    [Fact]
    public async Task Stale_capture_event_cannot_overwrite_a_cancelled_order()
    {
        var orders = new InMemoryDocumentRepository<OrderEntity>(Guid.NewGuid().ToString());
        var stale = new OrderEntity { Id = "order", Status = OrderStatus.AwaitingPayment };
        await orders.UpsertAsync(new OrderEntity { Id = "order", Status = OrderStatus.Cancelled });
        var publisher = new CapturingPublisher();

        Assert.False(await OrderStatusUpdater.ApplyPaymentStatusAsync(
            orders, publisher, stale, OrderStatus.Paid, "captured"));
        Assert.Equal(OrderStatus.Cancelled, (await orders.GetAsync("order"))!.Status);
        Assert.Empty(publisher.Events);
    }

    [Fact]
    public async Task Capture_after_cancellation_is_reconciled_without_an_event()
    {
        var fixture = new Fixture();
        await fixture.Scan();
        var payment = await fixture.Capture();
        await fixture.Scan();
        await fixture.Scan();

        Assert.Equal(PaymentStatus.Refunded, (await fixture.Payments.GetAsync(payment.Id))!.Status);
        Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Lookup_and_refund_failures_are_retried()
    {
        var fixture = new Fixture { LookupAvailable = false };
        var payment = await fixture.Capture();
        await fixture.Scan();
        Assert.Equal(0, fixture.Provider.Calls);

        fixture.LookupAvailable = true;
        fixture.Provider.Fail = true;
        await fixture.Scan();
        Assert.Equal(PaymentStatus.Captured, (await fixture.Payments.GetAsync(payment.Id))!.Status);
        fixture.Provider.Fail = false;
        await fixture.Scan();
        Assert.Equal(PaymentStatus.Refunded, (await fixture.Payments.GetAsync(payment.Id))!.Status);
        Assert.Equal(2, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Concurrent_refunds_reload_payment_and_call_provider_once()
    {
        var fixture = new Fixture();
        var payment = await fixture.Capture();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PaymentRefunds.RefundAsync(
            payment, fixture.Payments, fixture.Publisher, fixture.Provider, fixture.GiftCards)));
        Assert.Single(results, x => x.Status == RefundStatus.Refunded);
        Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Refund_event_can_trigger_another_refund_without_deadlocking()
    {
        var fixture = new Fixture();
        var payment = await fixture.Capture();
        var publisher = new CallbackPublisher(async () =>
        {
            var repeated = await PaymentRefunds.RefundAsync(payment, fixture.Payments,
                fixture.Publisher, fixture.Provider, fixture.GiftCards);
            Assert.Equal(RefundStatus.NotRefundable, repeated.Status);
        });

        await PaymentRefunds.RefundAsync(payment, fixture.Payments, publisher, fixture.Provider, fixture.GiftCards)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Failed_refund_publication_is_durably_retried_without_refunding_again()
    {
        var fixture = new Fixture();
        var payment = await fixture.Capture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PaymentRefunds.RefundAsync(
            payment, fixture.Payments, new CallbackPublisher(() => throw new InvalidOperationException("offline")),
            fixture.Provider, fixture.GiftCards));
        var stored = (await fixture.Payments.GetAsync(payment.Id))!;
        Assert.Equal(PaymentStatus.Refunded, stored.Status);
        Assert.False(stored.RefundEventPublished);
        Assert.Equal(BsonBoolean.False, stored.ToBsonDocument()["RefundEventPublished"]);

        fixture.LookupAvailable = false;
        await fixture.Scan();
        await fixture.Scan();

        Assert.True((await fixture.Payments.GetAsync(payment.Id))!.RefundEventPublished);
        Assert.Single(fixture.Publisher.Events);
        Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Reconciliation_mongo_filter_selects_explicitly_unpublished_refunds_only()
    {
        var fixture = new Fixture();
        await fixture.Scan();

        FilterDefinition<PaymentEntity> filter = fixture.Payments.LastPredicate!;
        var registry = BsonSerializer.SerializerRegistry;
        var rendered = filter.Render(new RenderArgs<PaymentEntity>(registry.GetSerializer<PaymentEntity>(), registry));
        var branches = rendered["$or"].AsBsonArray.Select(value => value.AsBsonDocument).ToList();
        var refundBranch = Assert.Single(branches, branch => branch.Contains("RefundEventPublished"));
        Assert.Equal(BsonBoolean.False, refundBranch["RefundEventPublished"]);
        Assert.Equal(2, branches.Count);
        var statusFilter = Builders<PaymentEntity>.Filter.Eq(p => p.Status, PaymentStatus.Refunded);
        var status = statusFilter.Render(new RenderArgs<PaymentEntity>(registry.GetSerializer<PaymentEntity>(), registry));
        Assert.Equal(status["Status"], refundBranch["Status"]);

        var legacy = new PaymentEntity { Status = PaymentStatus.Refunded }.ToBsonDocument();
        legacy.Remove("RefundEventPublished");
        Assert.False(BsonSerializer.Deserialize<PaymentEntity>(legacy).RefundEventPublished);
        Assert.False(legacy.Contains("RefundEventPublished"));
    }

    [Fact]
    public async Task Already_published_refund_is_not_published_again()
    {
        var fixture = new Fixture();
        await fixture.Payments.UpsertAsync(new PaymentEntity
        {
            Id = "published", Status = PaymentStatus.Refunded, RefundEventPublished = true
        });

        await fixture.Scan();

        Assert.Empty(fixture.Publisher.Events);
        Assert.Equal(0, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Both_gift_card_and_provider_captures_are_refunded()
    {
        var fixture = new Fixture();
        var card = await fixture.GiftCards.IssueAsync("NKGC-ABCD-EFGH-JKLM-NPQR", "user", 20, "USD", "", "", default);
        Assert.True(await fixture.GiftCards.RedeemAsync(card.Id, 10, "order", "gift", default));
        await fixture.Payments.UpsertAsync(new PaymentEntity
        {
            Id = "gift", OrderId = "order", Amount = 10, Provider = OrderPayments.GiftCardProvider,
            ProviderReference = card.Id, Status = PaymentStatus.Captured
        });
        await fixture.Capture();
        await fixture.Scan();
        Assert.Equal(20, (await fixture.Cards.GetAsync(card.Id))!.Balance);
        Assert.Equal(PaymentStatus.Refunded, (await fixture.Payments.GetAsync("gift"))!.Status);
        Assert.Equal(1, fixture.Provider.Calls);
    }

    [Fact]
    public async Task Stripe_refund_retries_use_the_same_key_and_refresh_pending_status()
    {
        var keys = new List<string>();
        var status = "pending";
        var handler = new LambdaHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                keys.Add(request.Headers.GetValues("Idempotency-Key").Single());
                return TestHosts.Json(new { id = "re_1", status = "pending" });
            }
            return TestHosts.Json(new { id = "re_1", status });
        });
        var provider = new StripePaymentProvider(new HttpClient(handler), new StripeOptions(),
            NullLogger<StripePaymentProvider>.Instance);
        var payment = new PaymentEntity { Id = "payment", ProviderReference = "pi_1" };

        Assert.False((await provider.RefundAsync(payment)).Succeeded);
        status = "succeeded";
        Assert.True((await provider.RefundAsync(payment)).Succeeded);
        Assert.Equal(2, keys.Count);
        Assert.Equal(keys[0], keys[1]);
    }

    private sealed class Fixture
    {
        public readonly CapturingPaymentRepository Payments = new();
        public readonly IDocumentRepository<GiftCard> Cards = new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString());
        public readonly CapturingPublisher Publisher = new();
        public readonly ProviderStub Provider = new();
        public GiftCardLedger GiftCards => new(Cards);
        public bool LookupAvailable = true;

        public Task<PaymentEntity> Capture() => Payments.UpsertAsync(new PaymentEntity
        {
            Id = "payment", OrderId = "order", Amount = 10, Provider = "stub",
            ProviderReference = "reference", Status = PaymentStatus.Captured
        });

        public async Task Scan()
        {
            var client = new OrderClient(new HttpClient(new LambdaHttpMessageHandler(_ =>
                LookupAvailable
                    ? TestHosts.Json(new OrderEntity { Id = "order", Status = OrderStatus.Cancelled })
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
                new ConfigurationBuilder().Build(), NullLogger<OrderClient>.Instance);
            using var services = new ServiceCollection()
                .AddSingleton<IDocumentRepository<PaymentEntity>>(Payments)
                .AddSingleton<IEventPublisher>(Publisher)
                .AddSingleton<IPaymentProvider>(Provider)
                .AddSingleton(GiftCards)
                .AddSingleton(client)
                .BuildServiceProvider();
            await RefundOnLateCaptureConsumer.ReconcileAsync(services, NullLogger.Instance);
        }
    }

    private sealed class CapturingPaymentRepository : IDocumentRepository<PaymentEntity>
    {
        private readonly IDocumentRepository<PaymentEntity> inner = new InMemoryDocumentRepository<PaymentEntity>(Guid.NewGuid().ToString());
        public Expression<Func<PaymentEntity, bool>>? LastPredicate { get; private set; }

        public Task<IReadOnlyList<PaymentEntity>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);
        public Task<PaymentEntity?> GetAsync(string id, CancellationToken ct = default) => inner.GetAsync(id, ct);
        public Task<IReadOnlyList<PaymentEntity>> FindAsync(Expression<Func<PaymentEntity, bool>> predicate, CancellationToken ct = default)
        {
            LastPredicate = predicate;
            return inner.FindAsync(predicate, ct);
        }
        public Task<PaymentEntity> UpsertAsync(PaymentEntity entity, CancellationToken ct = default) => inner.UpsertAsync(entity, ct);
        public Task<bool> TryCreateAsync(PaymentEntity entity, CancellationToken ct = default) => inner.TryCreateAsync(entity, ct);
        public Task<bool> TryReplaceAsync(Expression<Func<PaymentEntity, bool>> predicate, PaymentEntity entity, CancellationToken ct = default)
            => inner.TryReplaceAsync(predicate, entity, ct);
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => inner.DeleteAsync(id, ct);
    }

    private sealed class ProviderStub : IPaymentProvider
    {
        public string Name => "stub";
        public int Calls;
        public bool Fail;
        public Task<GatewayResult> AuthorizeAsync(PaymentRequest request, PaymentMethod method, CancellationToken ct = default)
            => throw new NotSupportedException();
        public async Task<RefundResult> RefundAsync(PaymentEntity payment, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(10, ct);
            return new RefundResult(!Fail, Fail ? "failed" : "");
        }

    }

    private sealed class CallbackPublisher(Func<Task> callback) : IEventPublisher
    {
        public Task PublishAsync<T>(string topic, string key, T payload, CancellationToken ct = default) => callback();
    }
}
