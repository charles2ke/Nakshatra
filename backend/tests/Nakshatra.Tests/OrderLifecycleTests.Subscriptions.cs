using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using CatalogService = Nakshatra.Catalog.Service.ServiceMarker;
using OrderEntity = Nakshatra.Shared.Models.Order;
using OrderService = Nakshatra.Order.Service.ServiceMarker;
using PaymentService = Nakshatra.Payment.Service.ServiceMarker;

namespace Nakshatra.Tests;

/// <summary>Subscriptions: first order, automatic charges, renewals, failed charges, pausing and resuming.</summary>
public partial class OrderLifecycleTests
{
    [Fact]
    public async Task Subscriptions_order_and_charge_at_once_and_again_every_interval()
    {
        await using var shop = await SubscriptionShop.CreateAsync(stock: 10);
        var subscription = await shop.SubscribeAsync("4242424242424242");
        var id = subscription.GetProperty("id").GetString()!;

        await shop.PaidAsync(1);
        var first = Assert.Single(await shop.OrdersAsync());
        Assert.Equal((95m, 5m, id), (first.Subtotal - first.Discount, first.Discount, first.SubscriptionId));

        // Nothing is due yet; a month later one renewal is, however often billing runs.
        await shop.RunBillingAsync(DateTime.UtcNow.AddDays(20));
        Assert.Single(await shop.OrdersAsync());
        var due = DateTime.UtcNow.AddMonths(1).AddMinutes(1);
        await shop.RunBillingAsync(due);
        await shop.RunBillingAsync(due);
        await shop.PaidAsync(2);
        await shop.RunBillingAsync(due);
        Assert.Equal(2, (await shop.OrdersAsync()).Count);
        Assert.Equal(8, (await GetProductAsync(shop.Catalog, shop.Product.Id)).Stock);

        var stored = await shop.SubscriptionAsync(id);
        Assert.Equal("Active", stored.GetProperty("status").GetString());
        Assert.True(stored.GetProperty("nextBillingAt").GetDateTime() > due);
        // The saved card can be charged, so its token never leaves the service.
        Assert.DoesNotContain("simcard", stored.GetRawText());
    }

    [Fact]
    public async Task A_failed_subscription_charge_cancels_the_order_and_pauses_until_resumed()
    {
        await using var shop = await SubscriptionShop.CreateAsync(stock: 10);
        // This test card can be saved but not charged.
        var id = (await shop.SubscribeAsync("4000000000000341")).GetProperty("id").GetString()!;

        await Eventually(async () =>
        {
            await shop.RunBillingAsync(DateTime.UtcNow);
            return (await shop.SubscriptionAsync(id)).GetProperty("status").GetString() == "Paused";
        });
        Assert.Equal(OrderStatus.Cancelled, Assert.Single(await shop.OrdersAsync()).Status);
        Assert.Equal(10, (await GetProductAsync(shop.Catalog, shop.Product.Id)).Stock);
        Assert.False(string.IsNullOrEmpty((await shop.SubscriptionAsync(id)).GetProperty("lastError").GetString()));

        // Paused subscriptions are not billed, even after the renewal date.
        await shop.RunBillingAsync(DateTime.UtcNow.AddMonths(3));
        Assert.Single(await shop.OrdersAsync());

        // Resuming tries again right away.
        (await shop.Orders.PostAsync($"/api/subscriptions/{id}/resume", null)).EnsureSuccessStatusCode();
        await shop.RunBillingAsync(DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(2, (await shop.OrdersAsync()).Count);
    }

    [Fact]
    public async Task Pausing_and_cancelling_stop_renewals_and_missed_ones_are_not_billed_in_arrears()
    {
        await using var shop = await SubscriptionShop.CreateAsync(stock: 10);
        var id = (await shop.SubscribeAsync("4242424242424242")).GetProperty("id").GetString()!;
        await shop.PaidAsync(1);

        // Down for half a year: one order, not six.
        await shop.RunBillingAsync(DateTime.UtcNow.AddMonths(6).AddDays(1));
        await shop.PaidAsync(2);
        await shop.RunBillingAsync(DateTime.UtcNow.AddMonths(6).AddDays(1));
        Assert.Equal(2, (await shop.OrdersAsync()).Count);

        (await shop.Orders.PostAsync($"/api/subscriptions/{id}/pause", null)).EnsureSuccessStatusCode();
        await shop.RunBillingAsync(DateTime.UtcNow.AddYears(1));
        (await shop.Orders.PostAsync($"/api/subscriptions/{id}/cancel", null)).EnsureSuccessStatusCode();
        await shop.RunBillingAsync(DateTime.UtcNow.AddYears(1));
        Assert.Equal(2, (await shop.OrdersAsync()).Count);
        Assert.Equal(HttpStatusCode.Conflict, (await shop.Orders.PostAsync($"/api/subscriptions/{id}/resume", null)).StatusCode);
    }

    [Fact]
    public async Task A_subscription_needs_stock_and_a_payment_token_and_renewals_wait_for_stock()
    {
        await using var shop = await SubscriptionShop.CreateAsync(stock: 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await shop.PostSubscriptionAsync(token: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await shop.PostSubscriptionAsync("simcard_4242_x", quantity: 2)).StatusCode);
        Assert.Equal("[]", await shop.Orders.GetStringAsync($"/api/subscriptions/user/{shop.UserId}"));

        var id = (await shop.SubscribeAsync("4242424242424242")).GetProperty("id").GetString()!;
        await shop.PaidAsync(1);
        var due = DateTime.UtcNow.AddMonths(1).AddMinutes(1);
        await shop.RunBillingAsync(due);

        var waiting = await shop.SubscriptionAsync(id);
        Assert.Equal("Active", waiting.GetProperty("status").GetString());
        Assert.Contains("out of stock", waiting.GetProperty("lastError").GetString());
        Assert.Equal(due.AddDays(1), waiting.GetProperty("nextBillingAt").GetDateTime());
    }

    [Fact]
    public async Task Paused_unplaced_subscription_cycle_is_not_claimed_or_placed()
    {
        await using var shop = await SubscriptionShop.CreateAsync(stock: 2);
        var id = await shop.AddUnplacedAsync(SubscriptionStatus.Paused, DateTime.UtcNow.AddMinutes(-6));

        await shop.RunBillingAsync(DateTime.UtcNow);

        Assert.Empty(await shop.OrdersAsync());
        Assert.Equal(2, (await GetProductAsync(shop.Catalog, shop.Product.Id)).Stock);
        var subscription = await shop.SubscriptionAsync(id);
        Assert.Equal("Paused", subscription.GetProperty("status").GetString());
        Assert.Equal($"{id}-1", subscription.GetProperty("pendingOrderId").GetString());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(30)]
    public async Task Resuming_a_pending_renewal_preserves_its_billing_schedule(int daysUntilNextBilling)
    {
        await using var shop = await SubscriptionShop.CreateAsync(stock: 1);
        using var scope = shop.Services.CreateScope();
        var subscriptions = scope.ServiceProvider.GetRequiredService<IDocumentRepository<Subscription>>();
        var billing = scope.ServiceProvider.GetRequiredService<SubscriptionBilling>();
        var now = DateTime.UtcNow;
        var subscription = new Subscription
        {
            UserId = shop.UserId, Status = SubscriptionStatus.Paused,
            PendingOrderId = $"order-{Guid.NewGuid():N}", LastError = "Previously out of stock",
            AnchorAt = now.AddMonths(-1), NextBillingAt = now.AddDays(daysUntilNextBilling)
        };
        await subscriptions.UpsertAsync(subscription);

        var resumed = await billing.ResumeAsync(subscription.Id, now, CancellationToken.None);
        Assert.NotNull(resumed);
        Assert.Equal(SubscriptionStatus.Active, resumed.Status);
        Assert.Equal(subscription.AnchorAt, resumed.AnchorAt);
        Assert.Equal(subscription.NextBillingAt, resumed.NextBillingAt);
        Assert.Equal(subscription.PendingOrderId, resumed.PendingOrderId);
        await billing.PaymentSucceededAsync(new OrderEntity { Id = subscription.PendingOrderId, SubscriptionId = subscription.Id }, CancellationToken.None);
        var settled = (await subscriptions.GetAsync(subscription.Id))!;
        Assert.Equal(subscription.NextBillingAt, settled.NextBillingAt);
        Assert.Empty(settled.PendingOrderId);
    }

    [Fact]
    public async Task A_charge_without_an_answer_is_given_up_after_the_payment_timeout()
    {
        await using var shop = await SubscriptionShop.CreateAsync(stock: 1);
        var id = await shop.AddUnansweredAsync(DateTime.UtcNow.AddHours(-25));

        await shop.RunBillingAsync(DateTime.UtcNow, paymentTimeoutHours: 24);

        Assert.Equal("Paused", (await shop.SubscriptionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(OrderStatus.Cancelled, Assert.Single(await shop.OrdersAsync()).Status);
    }

    [Fact]
    public void Monthly_renewals_keep_the_day_of_the_month_they_started_on()
    {
        var start = new DateTime(2026, 1, 31, 12, 0, 0, DateTimeKind.Utc);
        var february = SubscriptionBilling.NextAfter(start, SubscriptionInterval.Monthly, start);
        Assert.Equal(new DateTime(2026, 2, 28, 12, 0, 0, DateTimeKind.Utc), february);
        Assert.Equal(new DateTime(2026, 3, 31, 12, 0, 0, DateTimeKind.Utc), SubscriptionBilling.NextAfter(start, SubscriptionInterval.Monthly, february));
    }

    /// <summary>Catalog, order and payment hosts wired to each other, with one product and one subscriber.</summary>
    private sealed class SubscriptionShop : IAsyncDisposable
    {
        private readonly WebApplicationFactory<CatalogService> _catalogHost = TestHosts.Create<CatalogService>();
        private readonly WebApplicationFactory<OrderService> _orderHost;
        private readonly WebApplicationFactory<PaymentService> _paymentHost;

        private SubscriptionShop()
        {
            _orderHost = OrderServiceUsing(_catalogHost);
            _paymentHost = TestHosts.Create<PaymentService>(s => s.Route<OrderClient>(() => _orderHost.Server.CreateHandler()));
            Catalog = _catalogHost.CreateClient();
            Orders = _orderHost.CreateClient();
            Payments = _paymentHost.CreateClient();
        }

        public HttpClient Catalog { get; }
        public HttpClient Orders { get; }
        public HttpClient Payments { get; }
        public IServiceProvider Services => _orderHost.Services;
        public Product Product { get; private set; } = new();
        public string UserId { get; } = $"user-{Guid.NewGuid():N}";

        public static async Task<SubscriptionShop> CreateAsync(int stock)
        {
            var shop = new SubscriptionShop();
            shop.Product = await CreateProductAsync(shop.Catalog, stock);
            return shop;
        }

        public Task<HttpResponseMessage> PostSubscriptionAsync(string? token, int quantity = 1) =>
            Orders.PostAsJsonAsync("/api/subscriptions", new
            {
                userId = UserId, productId = Product.Id, quantity, interval = "Monthly", shippingAddress = "1 Test Street", paymentMethodToken = token
            });

        public async Task<JsonElement> SubscribeAsync(string cardNumber)
        {
            var saved = await Payments.PostAsJsonAsync("/api/payments/methods", new { cardNumber, cardHolder = "Asha", expiry = "12/34", cvv = "123" });
            saved.EnsureSuccessStatusCode();
            var response = await PostSubscriptionAsync((await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        }

        public async Task<List<OrderEntity>> OrdersAsync() =>
            (await Orders.GetFromJsonAsync<List<OrderEntity>>($"/api/orders/user/{UserId}", ServiceDefaults.JsonOptions))!;

        public async Task<JsonElement> SubscriptionAsync(string id) =>
            (await Orders.GetFromJsonAsync<JsonElement>($"/api/subscriptions/user/{UserId}")).EnumerateArray()
                .Single(s => s.GetProperty("id").GetString() == id);

        /// <summary>
        /// Runs billing as if it were <paramref name="now"/>, for this shopper only: the in-memory store is shared
        /// by every test, and moving the clock would renew the others' subscriptions too. Orders are stamped with
        /// the real time, so the payment timeout is out of the way unless a test asks for it.
        /// </summary>
        public async Task RunBillingAsync(DateTime now, int paymentTimeoutHours = 1_000_000)
        {
            using var scope = _orderHost.Services.CreateScope();
            var services = scope.ServiceProvider;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection([new("Subscriptions:PaymentTimeoutHours", paymentTimeoutHours.ToString())])
                .Build();
            var billing = ActivatorUtilities.CreateInstance<SubscriptionBilling>(
                services,
                new OneShoppersSubscriptions(services.GetRequiredService<IDocumentRepository<Subscription>>(), UserId),
                new SubscriptionOptions(configuration));
            await billing.RunAsync(now, NullLogger.Instance, CancellationToken.None);
        }

        /// <summary>
        /// Waits until that many orders are paid and the subscription is ready for its next renewal. Billing runs
        /// meanwhile, as its worker does, because consumers subscribe in the background and can miss an event.
        /// </summary>
        public Task PaidAsync(int count) => Eventually(async () =>
        {
            await RunBillingAsync(DateTime.UtcNow);
            return (await OrdersAsync()).Count(o => o.Status == OrderStatus.Paid) == count
                && (await Orders.GetFromJsonAsync<JsonElement>($"/api/subscriptions/user/{UserId}")).EnumerateArray()
                    .All(s => s.GetProperty("pendingOrderId").GetString() == string.Empty);
        });

        /// <summary>Stores a subscription whose order has been waiting for a payment answer since <paramref name="since"/>.</summary>
        public async Task<string> AddUnansweredAsync(DateTime since)
        {
            var subscription = new Subscription { UserId = UserId, ProductId = Product.Id, NextBillingAt = since.AddMonths(1), AnchorAt = since };
            subscription.PendingOrderId = subscription.CycleOrderId;
            await _orderHost.Services.GetRequiredService<IDocumentRepository<Subscription>>().UpsertAsync(subscription);
            await _orderHost.Services.GetRequiredService<IDocumentRepository<OrderEntity>>().UpsertAsync(new OrderEntity
            {
                Id = subscription.PendingOrderId, UserId = UserId, SubscriptionId = subscription.Id, CreatedAt = since, Status = OrderStatus.AwaitingPayment
            });
            return subscription.Id;
        }

        public async Task<string> AddUnplacedAsync(SubscriptionStatus status, DateTime claimAt)
        {
            var subscription = new Subscription
            {
                UserId = UserId,
                ProductId = Product.Id,
                Status = status,
                NextBillingAt = claimAt,
                AnchorAt = claimAt,
                PlacementClaimId = Guid.NewGuid().ToString("N"),
                PlacementClaimAt = claimAt
            };
            subscription.PendingOrderId = subscription.CycleOrderId;
            await _orderHost.Services.GetRequiredService<IDocumentRepository<Subscription>>().UpsertAsync(subscription);
            return subscription.Id;
        }

        public async ValueTask DisposeAsync()
        {
            await _paymentHost.DisposeAsync();
            await _orderHost.DisposeAsync();
            await _catalogHost.DisposeAsync();
        }
    }

    private sealed class OneShoppersSubscriptions(IDocumentRepository<Subscription> inner, string userId) : IDocumentRepository<Subscription>
    {
        public async Task<IReadOnlyList<Subscription>> FindAsync(
            System.Linq.Expressions.Expression<Func<Subscription, bool>> predicate, CancellationToken ct = default) =>
            (await inner.FindAsync(predicate, ct)).Where(s => s.UserId == userId).ToList();

        public Task<IReadOnlyList<Subscription>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);

        public Task<Subscription?> GetAsync(string id, CancellationToken ct = default) => inner.GetAsync(id, ct);

        public Task<Subscription> UpsertAsync(Subscription entity, CancellationToken ct = default) => inner.UpsertAsync(entity, ct);

        public Task<bool> TryCreateAsync(Subscription entity, CancellationToken ct = default) => inner.TryCreateAsync(entity, ct);

        public Task<bool> TryReplaceAsync(
            System.Linq.Expressions.Expression<Func<Subscription, bool>> predicate, Subscription entity, CancellationToken ct = default) =>
            inner.TryReplaceAsync(predicate, entity, ct);

        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => inner.DeleteAsync(id, ct);
    }
}
