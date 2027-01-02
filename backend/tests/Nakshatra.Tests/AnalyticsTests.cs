using System.Net;
using System.Text.Json;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using Nakshatra.Analytics.Service;
using AnalyticsService = Nakshatra.Analytics.Service.ServiceMarker;
using OrderEntity = Nakshatra.Shared.Models.Order;

namespace Nakshatra.Tests;

/// <summary>The analytics report is built from events alone. Vendor ids are unique per test, which isolates its data.</summary>
public class AnalyticsTests
{
    private readonly string _vendorId = $"vendor-{Guid.NewGuid():N}";

    [Fact]
    public async Task The_report_adds_up_sales_conversion_and_returns_from_events()
    {
        using var analytics = TestHosts.Create<AnalyticsService>();
        using var client = analytics.CreateClient();
        var bus = analytics.Services.GetRequiredService<InMemoryEventBus>();

        var delivered = Order("anna", "USD", 40, OrderStatus.Paid, OrderStatus.Delivered);
        var returned = Order("anna", "USD", 60, OrderStatus.Paid, OrderStatus.Delivered, OrderStatus.ReturnRequested, OrderStatus.Returned);
        var euros = Order("ben", "EUR", 25, OrderStatus.Paid);
        var unpaid = Order("cara", "USD", 99);
        async Task PublishAsync()
        {
            foreach (var order in new[] { delivered, returned, euros, unpaid })
            {
                await bus.PublishAsync(Topics.OrdersStatusChanged, order.Id, order);
            }

            // Late and repeated events do not take an order back.
            await bus.PublishAsync(Topics.OrdersCreated, delivered.Id, Order("anna", "USD", 40, delivered.Id));
            await bus.PublishAsync(Topics.OrdersStatusChanged, delivered.Id, delivered);
            var occurredAt = DateTime.UtcNow;
            await bus.PublishAsync(Topics.CartItemAdded, "dora", new { userId = "dora", productId = "p", Quantity = 1, vendorId = _vendorId, occurredAt });
            await bus.PublishAsync(Topics.CartItemAdded, "dora", new { userId = "dora", productId = "p", Quantity = 1, vendorId = _vendorId, occurredAt });
        }

        var report = await ReportAsync(client, PublishAsync, r => r.GetProperty("paidOrders").GetInt32() == 3 && r.GetProperty("shoppers").GetInt32() == 4);

        Assert.Equal(4, report.GetProperty("orders").GetInt32());
        Assert.Equal(0.5m, report.GetProperty("conversionRate").GetDecimal());
        Assert.Equal(0.5m, report.GetProperty("returnRate").GetDecimal());
        var dollars = report.GetProperty("sales").EnumerateArray().Single(s => s.GetProperty("currency").GetString() == "USD");
        Assert.Equal((100m, 60m, 40m), (Money(dollars, "gross"), Money(dollars, "refunded"), Money(dollars, "net")));
        Assert.Equal(30, dollars.GetProperty("daily").GetArrayLength());
        Assert.Equal(100m, dollars.GetProperty("daily").EnumerateArray().Sum(d => Money(d, "amount")));
        Assert.Equal(25m, Money(report.GetProperty("sales").EnumerateArray().Single(s => s.GetProperty("currency").GetString() == "EUR"), "net"));
        // Returned goods are not top sellers.
        Assert.Equal([25m, 40m], report.GetProperty("topProducts").EnumerateArray().Select(p => Money(p, "amount")).Order());
    }

    [Theory]
    [InlineData(OrderStatus.Cancelled, false)]
    [InlineData(OrderStatus.Cancelled, true)]
    [InlineData(OrderStatus.Returned, false)]
    [InlineData(OrderStatus.Returned, true)]
    public async Task Concurrent_order_histories_preserve_payment_and_terminal_facts(OrderStatus terminal, bool terminalFirst)
    {
        using var analytics = TestHosts.Create<AnalyticsService>();
        var facts = analytics.Services.GetRequiredService<IDocumentRepository<OrderFact>>();
        var consumer = new TestOrderFactConsumer(
            analytics.Services.GetRequiredService<IEventSubscriber>(), analytics.Services);
        var paid = Order("anna", "USD", 40, OrderStatus.Paid);
        var reversed = Order("anna", "USD", 40, paid.Id, terminal);

        await consumer.HandleOrderAsync(terminalFirst ? reversed : paid);
        await consumer.HandleOrderAsync(terminalFirst ? paid : reversed);

        // A later longer branch and a stale repeated event must not erase either fact.
        var longer = Order("anna", "USD", 40, paid.Id, OrderStatus.Paid, OrderStatus.Delivered);
        await consumer.HandleOrderAsync(longer);
        await consumer.HandleOrderAsync(reversed);

        var fact = await facts.GetAsync(paid.Id);
        Assert.NotNull(fact);
        Assert.True(fact.Paid);
        Assert.True(fact.Refunded);
        Assert.True(fact.Delivered);
        Assert.Equal(terminal == OrderStatus.Returned, fact.Returned);
        Assert.Equal(longer.History.Count, fact.Version);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var report = AnalyticsReport.Build(today, today, _vendorId, [fact], []);
        var sales = Assert.Single(report.Sales);
        Assert.Equal(40m, sales.Gross);
        Assert.Equal(40m, sales.Refunded);
        Assert.Equal(0m, sales.Net);
        Assert.Empty(report.TopProducts);
    }

    [Fact]
    public async Task Concurrent_fact_updates_merge_with_legacy_facts()
    {
        using var analytics = TestHosts.Create<AnalyticsService>();
        var facts = new ConcurrentFactRepository();
        using var services = new ServiceCollection().AddSingleton<IDocumentRepository<OrderFact>>(facts).BuildServiceProvider();
        var consumer = new TestOrderFactConsumer(
            analytics.Services.GetRequiredService<IEventSubscriber>(), services);
        var paid = Order("anna", "USD", 40, OrderStatus.Paid);
        var cancelled = Order("anna", "USD", 40, paid.Id, OrderStatus.Cancelled);
        var legacy = OrderFact.From(Order("anna", "USD", 40, paid.Id));
        Assert.True(await facts.TryCreateAsync(legacy));

        await Task.WhenAll(consumer.HandleOrderAsync(paid), consumer.HandleOrderAsync(cancelled));

        var fact = await facts.GetAsync(paid.Id);
        Assert.NotNull(fact);
        Assert.True(fact.Paid);
        Assert.True(fact.Refunded);
        Assert.NotNull(fact.Revision);
    }

    [Fact]
    public async Task Cart_activity_uses_occurrence_day_and_ignores_legacy_events()
    {
        using var analytics = TestHosts.Create<AnalyticsService>();
        using var client = analytics.CreateClient();
        var bus = analytics.Services.GetRequiredService<InMemoryEventBus>();
        var activities = analytics.Services.GetRequiredService<IDocumentRepository<CartActivity>>();
        var user = $"user-{Guid.NewGuid():N}";
        var occurredAt = DateTimeOffset.UtcNow.AddDays(-2);

        async Task PublishAsync()
        {
            await bus.PublishAsync(Topics.CartItemAdded, user, new { userId = user, productId = "p", vendorId = _vendorId, occurredAt });
            await bus.PublishAsync(Topics.CartItemAdded, user, new { userId = user, productId = "legacy", vendorId = _vendorId });
        }

        var day = DateOnly.FromDateTime(occurredAt.UtcDateTime);
        for (var attempt = 0; ; attempt++)
        {
            await PublishAsync();
            if ((await activities.FindAsync(a => a.UserId == user)).Count > 0 || attempt == 100) break;
            await Task.Delay(50);
        }

        var recorded = await activities.FindAsync(a => a.UserId == user);
        var activity = Assert.Single(recorded);
        Assert.Equal(occurredAt.UtcDateTime.Date, activity.Day);
        using var report = JsonDocument.Parse(await client.GetStringAsync($"/api/analytics/report?vendorId={_vendorId}&from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}"));
        Assert.Equal(1, report.RootElement.GetProperty("shoppers").GetInt32());
    }

    [Fact]
    public async Task Vendors_only_see_their_own_lines_of_a_shared_order()
    {
        using var analytics = TestHosts.Create<AnalyticsService>();
        using var client = analytics.CreateClient();
        var order = Order("anna", "USD", 40, OrderStatus.Paid);
        order.Items.Add(new CartItem { ProductId = "other", Name = "Other", Price = 500, Quantity = 1, VendorId = "someone-else" });
        var bus = analytics.Services.GetRequiredService<InMemoryEventBus>();

        var report = await ReportAsync(
            client, () => bus.PublishAsync(Topics.OrdersCreated, order.Id, order), r => r.GetProperty("orders").GetInt32() == 1);

        Assert.Equal(40m, Money(report.GetProperty("sales")[0], "gross"));
        Assert.Equal(1, report.GetProperty("topProducts").GetArrayLength());
    }

    [Theory]
    [InlineData("from=2026-02-01&to=2026-01-01")]
    [InlineData("from=2020-01-01&to=2026-01-01")]
    [InlineData("from=yesterday")]
    public async Task Invalid_periods_are_refused(string query)
    {
        using var analytics = TestHosts.Create<AnalyticsService>();
        using var client = analytics.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/analytics/report?{query}")).StatusCode);
    }

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();

    private sealed class TestOrderFactConsumer : OrderFactConsumer
    {
        private readonly IServiceProvider _services;

        public TestOrderFactConsumer(IEventSubscriber subscriber, IServiceProvider services)
            : base(subscriber, services, NullLogger.Instance) => _services = services;

        protected override string Topic => Topics.OrdersStatusChanged;

        public Task HandleOrderAsync(OrderEntity order)
            => HandleAsync(new EventEnvelope(Topic, order.Id, JsonSerializer.Serialize(order)), _services, CancellationToken.None);
    }

    private sealed class ConcurrentFactRepository : IDocumentRepository<OrderFact>
    {
        private readonly InMemoryDocumentRepository<OrderFact> _inner = new(Guid.NewGuid().ToString("N"));
        private readonly TaskCompletionSource _bothReplacing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _replacements;

        public Task<IReadOnlyList<OrderFact>> ListAsync(CancellationToken ct = default) => _inner.ListAsync(ct);
        public Task<OrderFact?> GetAsync(string id, CancellationToken ct = default) => _inner.GetAsync(id, ct);
        public Task<IReadOnlyList<OrderFact>> FindAsync(Expression<Func<OrderFact, bool>> predicate, CancellationToken ct = default)
            => _inner.FindAsync(predicate, ct);
        public Task<OrderFact> UpsertAsync(OrderFact fact, CancellationToken ct = default) => _inner.UpsertAsync(fact, ct);
        public Task<bool> TryCreateAsync(OrderFact fact, CancellationToken ct = default) => _inner.TryCreateAsync(fact, ct);
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => _inner.DeleteAsync(id, ct);

        public async Task<bool> TryReplaceAsync(Expression<Func<OrderFact, bool>> predicate, OrderFact fact, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _replacements) == 2) _bothReplacing.TrySetResult();
            await _bothReplacing.Task.WaitAsync(ct);
            return await _inner.TryReplaceAsync(predicate, fact, ct);
        }
    }

    private OrderEntity Order(string user, string currency, decimal price, params OrderStatus[] reached)
        => Order(user, currency, price, Guid.NewGuid().ToString("N"), reached);

    private OrderEntity Order(string user, string currency, decimal price, string id, params OrderStatus[] reached)
    {
        var statuses = new[] { OrderStatus.Created, OrderStatus.AwaitingPayment }.Concat(reached).ToList();
        return new OrderEntity
        {
            Id = id,
            UserId = user,
            Currency = currency,
            Status = statuses[^1],
            History = statuses.Select(s => new OrderStatusChange { Status = s }).ToList(),
            Items = [new CartItem { ProductId = $"p-{price}", Name = $"Product {price}", Price = price, Quantity = 1, VendorId = _vendorId }]
        };
    }

    /// <summary>Publishes until the report is ready: consumers subscribe in the background, and repeated events are harmless.</summary>
    private async Task<JsonElement> ReportAsync(HttpClient client, Func<Task> publish, Func<JsonElement, bool> ready)
    {
        for (var attempt = 0; ; attempt++)
        {
            await publish();
            using var document = JsonDocument.Parse(await client.GetStringAsync($"/api/analytics/report?vendorId={_vendorId}"));
            if (ready(document.RootElement) || attempt == 100)
            {
                return document.RootElement.Clone();
            }

            await Task.Delay(50);
        }
    }
}
