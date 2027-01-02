using System.Linq.Expressions;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Nakshatra.Payment.Service;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using OrderEntity = Nakshatra.Shared.Models.Order;
using PaymentEntity = Nakshatra.Shared.Models.Payment;

namespace Nakshatra.Tests;

public class OrderPaymentsRecoveryTests
{
    [Fact]
    public async Task Split_capture_reconciles_partial_write_without_a_second_authorization()
    {
        var fixture = new Fixture(80);
        var code = await fixture.Card(50);
        fixture.Payments.FailProviderWrite = true;
        var request = fixture.Request(code, "pm_original");

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ChargeAsync(request, default));
        Assert.Single(await fixture.Payments.ListAsync());
        var result = await fixture.Service.ChargeAsync(request, default);

        Assert.Equal(201, result.StatusCode);
        Assert.Single(fixture.Provider.Calls);
        Assert.Equal(2, (await fixture.Payments.ListAsync()).Count);
        Assert.Equal(0, (await fixture.Ledger.FindAsync(code, default))!.Balance);
        Assert.Single(fixture.Publisher.Published);
    }

    [Fact]
    public async Task Gift_only_retry_recovers_after_balance_reaches_zero()
    {
        var fixture = new Fixture(50);
        var code = await fixture.Card(50);
        fixture.Payments.FailGiftWrite = true;
        var request = fixture.Request(code, null) with { Method = "GiftCard" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ChargeAsync(request, default));
        Assert.Equal(0, (await fixture.Ledger.FindAsync(code, default))!.Balance);
        Assert.Equal(201, (await fixture.Service.ChargeAsync(request, default)).StatusCode);
        Assert.Single(await fixture.Payments.ListAsync());
        Assert.Empty(fixture.Provider.Calls);
    }

    [Fact]
    public async Task Decline_is_replayed_after_publish_failure_then_new_attempt_uses_new_ids()
    {
        var fixture = new Fixture(80);
        var code = await fixture.Card(50);
        fixture.Provider.Results.Enqueue(new GatewayResult(false, "", "declined"));
        fixture.Publisher.FailNext = true;
        var request = fixture.Request(code, "pm_decline");

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ChargeAsync(request, default));
        Assert.Equal(50, (await fixture.Ledger.FindAsync(code, default))!.Balance);
        Assert.Equal(400, (await fixture.Service.ChargeAsync(request, default)).StatusCode);
        Assert.Single(fixture.Provider.Calls);
        Assert.Equal(201, (await fixture.Service.ChargeAsync(request with { PaymentMethodToken = "pm_new" }, default)).StatusCode);

        var card = (await fixture.Ledger.FindAsync(code, default))!;
        var redemptions = card.Entries.Where(e => e.Kind == GiftCardEntryKind.Redeemed).ToList();
        Assert.Equal(2, redemptions.Count);
        Assert.NotEqual(redemptions[0].PaymentId, redemptions[1].PaymentId);
        Assert.NotEqual(fixture.Provider.Calls[0].IdempotencyKey, fixture.Provider.Calls[1].IdempotencyKey);
        Assert.Equal(0, card.Balance);
        Assert.Equal(2, (await fixture.Payments.ListAsync()).Count(p => p.Method == PaymentMethod.Card));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Published_decline_can_be_replaced_only_after_its_lease_expires(bool expired)
    {
        var fixture = new Fixture(30);
        fixture.Provider.Results.Enqueue(new GatewayResult(false, "", "declined"));
        Assert.Equal(400, (await fixture.Service.ChargeAsync(fixture.Request(null, "pm_decline"), default)).StatusCode);
        var declined = (await fixture.Attempts.GetAsync(fixture.Order.Id))!;
        var leased = declined.Copy();
        leased.Owner = "previous-owner";
        leased.LeaseUntil = expired ? DateTime.UtcNow.AddMinutes(-1) : DateTime.UtcNow.AddMinutes(1);
        leased.Revision++;
        await fixture.Attempts.UpsertAsync(leased);

        var result = await fixture.Service.ChargeAsync(fixture.Request(null, "pm_new"), default);

        Assert.Equal(expired ? 201 : 409, result.StatusCode);
        var current = (await fixture.Attempts.GetAsync(fixture.Order.Id))!;
        Assert.Equal(expired ? 2 : 1, fixture.Provider.Calls.Count);
        if (expired)
        {
            Assert.NotEqual(leased.AttemptId, current.AttemptId);
            Assert.True(current.Revision > leased.Revision);
            Assert.False(await fixture.Attempts.TryReplaceAsync(
                a => a.Id == leased.Id && a.Revision == leased.Revision && a.Owner == leased.Owner, leased));
        }
        else
        {
            Assert.Equal(leased.AttemptId, current.AttemptId);
            Assert.Equal(leased.Revision, current.Revision);
        }
    }

    [Fact]
    public async Task Published_subscription_decline_is_replayed_without_another_authorization()
    {
        var fixture = new Fixture(30);
        fixture.Order.SubscriptionId = "subscription";
        fixture.Provider.Results.Enqueue(new GatewayResult(false, "", "declined"));
        fixture.Publisher.FailNext = true;
        var request = fixture.Request(null, "pm_decline");

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ChargeAsync(request, default));
        var first = await fixture.Service.ChargeAsync(request, default);
        var failed = Assert.IsType<PaymentEntity>(first.Body);
        Assert.Equal(400, first.StatusCode);
        Assert.Equal(PaymentStatus.Failed, failed.Status);

        // The order can still be awaiting the failure event when the due event repeats.
        var repeated = await fixture.Service.ChargeAsync(request, default);
        Assert.Equal(400, repeated.StatusCode);
        Assert.Equal(failed.Id, Assert.IsType<PaymentEntity>(repeated.Body).Id);
        Assert.Equal(409, (await fixture.Service.ChargeAsync(request with { PaymentMethodToken = "pm_other" }, default)).StatusCode);
        fixture.Order.Status = OrderStatus.Cancelled;
        Assert.Equal(failed.Id, Assert.IsType<PaymentEntity>((await fixture.Service.ChargeAsync(request, default)).Body).Id);

        Assert.Single(fixture.Provider.Calls);
        Assert.Single(await fixture.Payments.ListAsync());
        Assert.Equal(3, fixture.Publisher.Published.Count);
        Assert.All(fixture.Publisher.Published, p => Assert.Equal(failed.Id, Assert.IsType<PaymentEntity>(p).Id));
    }

    [Fact]
    public async Task Concurrent_subscription_decline_replays_remain_exclusive()
    {
        var fixture = new Fixture(30);
        fixture.Order.SubscriptionId = "subscription";
        fixture.Provider.Results.Enqueue(new GatewayResult(false, "", "declined"));
        var request = fixture.Request(null, "pm_decline");
        Assert.Equal(400, (await fixture.Service.ChargeAsync(request, default)).StatusCode);

        fixture.Publisher.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Publisher.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReplay = fixture.Service.ChargeAsync(request, default);
        await fixture.Publisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(409, (await fixture.Service.ChargeAsync(request, default)).StatusCode);
        fixture.Publisher.Block.SetResult();

        Assert.Equal(400, (await firstReplay).StatusCode);
        Assert.Single(fixture.Provider.Calls);
        Assert.Single(await fixture.Payments.ListAsync());
        Assert.Equal(2, fixture.Publisher.Published.Count);
    }

    [Fact]
    public async Task Subscription_gift_balance_decline_without_provider_result_remains_terminal()
    {
        var fixture = new Fixture(30);
        fixture.Order.SubscriptionId = "subscription";
        var code = await fixture.Card(30);
        var card = (await fixture.Ledger.FindAsync(code, default))!;
        var request = fixture.Request(code, null) with { Method = "GiftCard" };
        await fixture.Attempts.TryCreateAsync(new PaymentAttempt
        {
            Id = fixture.Order.Id, Version = 1, Subscription = true, State = "Declined", EventPublished = true,
            OrderTotal = fixture.Order.Total, OrderCurrency = fixture.Order.Currency,
            InputUserId = request.UserId, InputMethod = request.Method, GiftCardId = card.Id,
            GiftCardAmount = 30, RequiresProvider = false
        });

        Assert.Equal(409, (await fixture.Service.ChargeAsync(request, default)).StatusCode);
        Assert.Empty(fixture.Provider.Calls);
        Assert.Empty(fixture.Publisher.Published);
    }

    [Fact]
    public async Task Concurrent_authorization_is_exclusive_and_unknown_result_replays_original_parameters()
    {
        var fixture = new Fixture(30);
        fixture.Provider.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.ThrowNext = true;
        var first = fixture.Service.ChargeAsync(fixture.Request(null, "pm_original"), default);
        await fixture.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await fixture.Service.ChargeAsync(fixture.Request(null, "pm_other"), default);
        Assert.Equal(409, second.StatusCode);
        fixture.Provider.Block.SetResult();
        await Assert.ThrowsAsync<HttpRequestException>(() => first);

        Assert.Equal(409, (await fixture.Service.ChargeAsync(fixture.Request(null, "pm_other"), default)).StatusCode);
        Assert.Single(fixture.Provider.Calls);
        Assert.Equal(201, (await fixture.Service.ChargeAsync(fixture.Request(null, "pm_original"), default)).StatusCode);
        Assert.Equal(2, fixture.Provider.Calls.Count);
        Assert.All(fixture.Provider.Calls, r => Assert.Equal("pm_original", r.PaymentMethodToken));
        Assert.Equal(fixture.Provider.Calls[0].IdempotencyKey, fixture.Provider.Calls[1].IdempotencyKey);
        Assert.Single(await fixture.Payments.ListAsync());
    }

    [Fact]
    public async Task A_stale_authorization_owner_cannot_record_or_publish_its_result()
    {
        var fixture = new Fixture(30);
        fixture.Provider.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = fixture.Service.ChargeAsync(fixture.Request(null, "pm_1"), default);
        await fixture.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var attempt = (await fixture.Attempts.GetAsync(fixture.Order.Id))!;
        var replacement = attempt.Copy();
        replacement.Owner = "new-owner";
        replacement.Revision++;
        Assert.True(await fixture.Attempts.TryReplaceAsync(a => a.Id == attempt.Id && a.Revision == attempt.Revision, replacement));
        fixture.Provider.Block.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
        Assert.Empty(await fixture.Payments.ListAsync());
        Assert.Empty(fixture.Publisher.Published);
    }

    [Fact]
    public async Task Captured_record_is_not_overwritten_after_refund()
    {
        var fixture = new Fixture(30);
        var request = fixture.Request(null, "pm_1");
        fixture.Publisher.FailNext = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ChargeAsync(request, default));
        var payment = Assert.Single(await fixture.Payments.ListAsync());
        payment.Status = PaymentStatus.Refunded;
        await fixture.Payments.UpsertAsync(payment);

        Assert.Equal(409, (await fixture.Service.ChargeAsync(request, default)).StatusCode);
        Assert.Equal(PaymentStatus.Refunded, (await fixture.Payments.GetAsync(payment.Id))!.Status);
        Assert.Empty(fixture.Publisher.Published);
    }

    [Fact]
    public async Task Recovery_does_not_replace_gift_record_refunded_during_split_write()
    {
        var fixture = new Fixture(80);
        var code = await fixture.Card(50);
        fixture.Payments.ProviderWriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Payments.BlockProviderWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = fixture.Service.ChargeAsync(fixture.Request(code, "pm_1"), default);
        await fixture.Payments.ProviderWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var gift = Assert.Single(await fixture.Payments.ListAsync());
        gift.Status = PaymentStatus.Refunded;
        await fixture.Payments.UpsertAsync(gift);
        fixture.Payments.BlockProviderWrite.SetResult();
        Assert.Equal(409, (await operation).StatusCode);

        Assert.Equal(PaymentStatus.Refunded, (await fixture.Payments.GetAsync(gift.Id))!.Status);
        Assert.Equal(2, (await fixture.Payments.ListAsync()).Count);
        Assert.Equal(409, (await fixture.Service.ChargeAsync(fixture.Request(code, "pm_1"), default)).StatusCode);
        Assert.Equal(PaymentStatus.Refunded, (await fixture.Payments.GetAsync(gift.Id))!.Status);
    }

    [Fact]
    public async Task Replay_data_never_stores_card_fields_even_without_card_number()
    {
        var fixture = new Fixture(30);
        fixture.Provider.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = fixture.Request(null, "pm_1") with { CardHolder = "Name", Expiry = "12/30", Cvv = "sensitive-cvv-marker" };
        var operation = fixture.Service.ChargeAsync(request, default);
        await fixture.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var attempt = Assert.Single(await fixture.Attempts.ListAsync());
        Assert.Null(attempt.ReplayRequest);
        Assert.DoesNotContain("sensitive-cvv-marker", attempt.ToBsonDocument().ToJson());
        fixture.Provider.Block.SetResult();
        Assert.Equal(201, (await operation).StatusCode);
        Assert.Equal(409, (await fixture.Service.ChargeAsync(request, default)).StatusCode);
    }

    [Fact]
    public async Task Mongo_roundtrip_preserves_provider_replay_parameters()
    {
        var fixture = new Fixture(30);
        fixture.Provider.ThrowNext = true;
        var request = fixture.Request(null, "pm_original") with { PaymentCustomerId = "cus_original" };
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Service.ChargeAsync(request, default));
        var saved = Assert.Single(await fixture.Attempts.ListAsync());
        var restored = BsonSerializer.Deserialize<PaymentAttempt>(saved.ToBson());
        Assert.Equal("pm_original", restored.ReplayRequest!.PaymentMethodToken);
        Assert.Equal("cus_original", restored.ReplayRequest.PaymentCustomerId);
        Assert.Equal(saved.ProviderPaymentId, restored.ProviderPaymentId);
    }

    [Fact]
    public async Task Background_recovery_replays_unknown_capture_after_order_cancellation()
    {
        var fixture = new Fixture(30);
        fixture.Provider.ThrowNext = true;
        var request = fixture.Request(null, "pm_original");
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Service.ChargeAsync(request, default));
        fixture.Order.Status = OrderStatus.Cancelled;

        await fixture.Recover();

        Assert.Equal(2, fixture.Provider.Calls.Count);
        Assert.All(fixture.Provider.Calls, r => Assert.Equal("pm_original", r.PaymentMethodToken));
        Assert.Single(await fixture.Payments.ListAsync());
        Assert.Single(fixture.Publisher.Published);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Old_or_undated_unknown_stripe_authorization_requires_manual_reconciliation(bool hasTimestamp)
    {
        var fixture = new Fixture(80);
        var code = await fixture.Card(50);
        var request = fixture.Request(code, "pm_original");
        fixture.Provider.ThrowNext = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Service.ChargeAsync(request, default));
        var current = (await fixture.Attempts.GetAsync(fixture.Order.Id))!;
        var expired = current.Copy();
        expired.AuthorizationStartedAt = hasTimestamp ? DateTime.UtcNow.AddHours(-23) : default;
        await fixture.Attempts.UpsertAsync(expired);

        Assert.Equal(503, (await fixture.Service.ChargeAsync(request, default)).StatusCode);
        Assert.Single(fixture.Provider.Calls);
        Assert.Equal(0, (await fixture.Ledger.FindAsync(code, default))!.Balance);
        Assert.Empty(await fixture.Payments.ListAsync());
    }

    [Fact]
    public async Task Background_recovery_compensates_cancelled_pre_authorization_debit()
    {
        var fixture = new Fixture(80);
        var code = await fixture.Card(50);
        var request = fixture.Request(code, "pm_1");
        var card = (await fixture.Ledger.FindAsync(code, default))!;
        var gift = new PaymentEntity
        {
            Id = Guid.NewGuid().ToString("N"), OrderId = fixture.Order.Id, Amount = 50,
            Method = PaymentMethod.GiftCard, ProviderReference = card.Id
        };
        var attempt = new PaymentAttempt
        {
            Id = fixture.Order.Id, Version = 1, GiftCardId = card.Id, GiftCardAmount = 50,
            GiftPaymentId = gift.Id, GiftPayment = gift, RequiresProvider = true,
            ProviderName = fixture.Provider.Name, ReplayRequest = request with { Amount = 30, GiftCardCode = null }
        };
        await fixture.Attempts.TryCreateAsync(attempt);
        Assert.True(await fixture.Ledger.RedeemAsync(card.Id, 50, fixture.Order.Id, gift.Id, default));
        fixture.Order.Status = OrderStatus.Cancelled;

        await fixture.Recover();

        Assert.Equal(50, (await fixture.Ledger.FindAsync(code, default))!.Balance);
        Assert.Empty(fixture.Provider.Calls);
        Assert.Equal("Compensated", (await fixture.Attempts.GetAsync(fixture.Order.Id))!.State);
    }

    private sealed class Fixture
    {
        public readonly OrderEntity Order;
        public readonly FaultingPayments Payments = new();
        public readonly TestProvider Provider = new();
        public readonly TestPublisher Publisher = new();
        public readonly GiftCardLedger Ledger;
        public readonly OrderPayments Service;
        public readonly InMemoryDocumentRepository<PaymentAttempt> Attempts = new(Guid.NewGuid().ToString());
        private readonly OrderClient _orders;

        public Fixture(decimal total)
        {
            Order = TestHosts.AwaitingPayment(total);
            Ledger = new GiftCardLedger(new InMemoryDocumentRepository<GiftCard>(Guid.NewGuid().ToString()));
            _orders = new OrderClient(new HttpClient(new LambdaHttpMessageHandler(_ => TestHosts.Json(Order))),
                new ConfigurationBuilder().Build(), NullLogger<OrderClient>.Instance);
            Service = new OrderPayments(Payments, Attempts, Ledger, Publisher, Provider, _orders);
        }

        public async Task<string> Card(decimal amount)
        {
            var code = GiftCardLedger.NewCode();
            await Ledger.IssueAsync(code, Order.UserId, amount, Order.Currency, "test", "", default);
            return code;
        }

        public PaymentRequest Request(string? code, string? token) =>
            new(Order.Id, Order.UserId, Order.Total, Order.Currency, "Card",
                null, null, null, null, token, code);

        public async Task Recover()
        {
            using var services = new ServiceCollection()
                .AddSingleton<IDocumentRepository<PaymentAttempt>>(Attempts)
                .AddSingleton(Service)
                .AddSingleton(_orders)
                .BuildServiceProvider();
            using var worker = new PaymentAttemptRecoveryService(
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<PaymentAttemptRecoveryService>.Instance);
            await worker.StartAsync(default);
            for (var i = 0; i < 100; i++)
            {
                if ((await Attempts.GetAsync(Order.Id))?.State != "Pending")
                    break;
                await Task.Delay(20);
            }
            await worker.StopAsync(default);
        }
    }

    private sealed class TestProvider : IPaymentProvider
    {
        public string Name => "stripe";
        public List<PaymentRequest> Calls { get; } = [];
        public Queue<GatewayResult> Results { get; } = [];
        public bool ThrowNext { get; set; }
        public TaskCompletionSource? Block { get; set; }
        public TaskCompletionSource? Entered { get; set; }

        public async Task<GatewayResult> AuthorizeAsync(PaymentRequest request, PaymentMethod method, CancellationToken ct = default)
        {
            Calls.Add(request);
            Entered?.TrySetResult();
            if (Block is not null)
                await Block.Task;
            if (ThrowNext)
            {
                ThrowNext = false;
                throw new HttpRequestException("Unknown outcome");
            }
            return Results.Count > 0 ? Results.Dequeue() : new GatewayResult(true, "card", "", "pi_test");
        }

        public Task<RefundResult> RefundAsync(PaymentEntity payment, CancellationToken ct = default) =>
            Task.FromResult(new RefundResult(true, ""));
    }

    private sealed class TestPublisher : IEventPublisher
    {
        public bool FailNext { get; set; }
        public List<object> Published { get; } = [];
        public TaskCompletionSource? Block { get; set; }
        public TaskCompletionSource? Entered { get; set; }
        public async Task PublishAsync<T>(string topic, string key, T payload, CancellationToken ct = default)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("Publish failed");
            }
            if (Block is not null)
            {
                Entered?.TrySetResult();
                await Block.Task;
            }
            Published.Add(payload!);
        }
    }

    private sealed class FaultingPayments : IDocumentRepository<PaymentEntity>
    {
        private readonly InMemoryDocumentRepository<PaymentEntity> _inner = new(Guid.NewGuid().ToString());
        public bool FailGiftWrite { get; set; }
        public bool FailProviderWrite { get; set; }
        public TaskCompletionSource? ProviderWriteEntered { get; set; }
        public TaskCompletionSource? BlockProviderWrite { get; set; }
        public Task<IReadOnlyList<PaymentEntity>> ListAsync(CancellationToken ct = default) => _inner.ListAsync(ct);
        public Task<PaymentEntity?> GetAsync(string id, CancellationToken ct = default) => _inner.GetAsync(id, ct);
        public Task<IReadOnlyList<PaymentEntity>> FindAsync(Expression<Func<PaymentEntity, bool>> predicate, CancellationToken ct = default) => _inner.FindAsync(predicate, ct);
        public Task<PaymentEntity> UpsertAsync(PaymentEntity entity, CancellationToken ct = default) => _inner.UpsertAsync(entity, ct);
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => _inner.DeleteAsync(id, ct);
        public Task<bool> TryReplaceAsync(Expression<Func<PaymentEntity, bool>> predicate, PaymentEntity entity, CancellationToken ct = default) => _inner.TryReplaceAsync(predicate, entity, ct);
        public async Task<bool> TryCreateAsync(PaymentEntity entity, CancellationToken ct = default)
        {
            if ((entity.Method == PaymentMethod.GiftCard && FailGiftWrite)
                || (entity.Method != PaymentMethod.GiftCard && FailProviderWrite))
            {
                FailGiftWrite = FailProviderWrite = false;
                throw new InvalidOperationException("Payment write failed");
            }
            if (entity.Method != PaymentMethod.GiftCard && BlockProviderWrite is not null)
            {
                ProviderWriteEntered?.TrySetResult();
                await BlockProviderWrite.Task;
            }
            return await _inner.TryCreateAsync(entity, ct);
        }
    }
}
