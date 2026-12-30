using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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
