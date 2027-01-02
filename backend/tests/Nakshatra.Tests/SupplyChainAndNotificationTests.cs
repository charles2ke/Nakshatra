using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Nakshatra.Notification.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;

namespace Nakshatra.Tests;

/// <summary>
/// The notification host is shared across the class. The in-process event bus keeps its handlers in
/// static state, so booting the service twice would deliver every event to both hosts.
/// </summary>
public class NotificationHostFixture : IDisposable
{
    private readonly WebApplicationFactory<Nakshatra.Notification.Service.ServiceMarker> _factory = new();

    public NotificationHostFixture() => Client = _factory.CreateClient();

    public HttpClient Client { get; }

    public void Dispose()
    {
        Client.Dispose();
        _factory.Dispose();
        GC.SuppressFinalize(this);
    }
}

public class SupplyChainAndNotificationTests : IClassFixture<NotificationHostFixture>
{
    private readonly NotificationHostFixture _notifications;

    public SupplyChainAndNotificationTests(NotificationHostFixture notifications) => _notifications = notifications;

    private static HttpClient CreateClient<TMarker>() where TMarker : class
        => new WebApplicationFactory<TMarker>().CreateClient();

    [Fact]
    public async Task Supply_chain_records_a_checkpoint_and_builds_a_timeline()
    {
        using var client = CreateClient<Nakshatra.SupplyChain.Service.ServiceMarker>();
        var reference = $"order-{Guid.NewGuid():N}";

        var first = await client.PostAsJsonAsync($"/api/supplychain/traces/{reference}/events", new
        {
            stage = "Packed",
            description = "Packed at the fulfillment centre",
            location = "FC-1",
            userId = "user-shopper"
        }, ServiceDefaults.JsonOptions);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        await client.PostAsJsonAsync($"/api/supplychain/traces/{reference}/events", new
        {
            stage = "InTransit",
            description = "Left the hub",
            location = "Hub-9"
        }, ServiceDefaults.JsonOptions);

        var trace = await client.GetFromJsonAsync<JsonElement>($"/api/supplychain/traces/{reference}", ServiceDefaults.JsonOptions);

        Assert.Equal("InTransit", trace.GetProperty("currentStage").GetString());
        Assert.Equal(2, trace.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public async Task Supply_chain_rejects_an_unknown_stage()
    {
        using var client = CreateClient<Nakshatra.SupplyChain.Service.ServiceMarker>();

        var response = await client.PostAsJsonAsync("/api/supplychain/traces/order-1/events", new { stage = "Teleported" }, ServiceDefaults.JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Supply_chain_returns_not_found_for_an_unknown_reference()
    {
        using var client = CreateClient<Nakshatra.SupplyChain.Service.ServiceMarker>();

        var response = await client.GetAsync($"/api/supplychain/traces/missing-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void Composer_maps_an_order_event_to_a_customer_notification()
    {
        var envelope = new EventEnvelope(
            Topics.OrdersStatusChanged,
            "order-42",
            JsonSerializer.Serialize(new { userId = "user-1", status = "Shipped" }));

        var notification = NotificationComposer.Compose(envelope);

        Assert.NotNull(notification);
        Assert.Equal("user-1", notification!.UserId);
        Assert.Contains("Shipped", notification.Title, StringComparison.Ordinal);
        Assert.False(notification.Read);
    }

    [Fact]
    public void Composer_flags_a_failed_payment_as_a_warning()
    {
        var envelope = new EventEnvelope(
            Topics.PaymentsCompleted,
            "order-42",
            JsonSerializer.Serialize(new { userId = "user-1", status = "Declined" }));

        var notification = NotificationComposer.Compose(envelope);

        Assert.Equal(NotificationSeverity.Warning, notification!.Severity);
    }

    [Fact]
    public void Composer_uses_payment_identity_and_status_for_replays()
    {
        var payment = new Nakshatra.Shared.Models.Payment { Id = "payment-1", OrderId = "order-1", UserId = "user-1", Status = PaymentStatus.Captured };
        var actualEvent = new EventEnvelope(Topics.PaymentsCompleted, payment.OrderId, JsonSerializer.Serialize(payment));
        var equivalentEvent = new EventEnvelope(Topics.PaymentsCompleted, payment.OrderId,
            JsonSerializer.Serialize(new { id = payment.Id, userId = payment.UserId, status = "Captured" }));

        var captured = NotificationComposer.Compose(actualEvent)!;
        var replay = NotificationComposer.Compose(equivalentEvent)!;
        payment.Status = PaymentStatus.Refunded;
        var refund = NotificationComposer.Compose(actualEvent with { Payload = JsonSerializer.Serialize(payment) })!;
        payment.Id = "payment-2";
        payment.Status = PaymentStatus.Captured;
        var anotherPayment = NotificationComposer.Compose(actualEvent with { Payload = JsonSerializer.Serialize(payment) })!;

        Assert.Equal(captured.Id, replay.Id);
        Assert.NotEqual(captured.Id, refund.Id);
        Assert.NotEqual(captured.Id, anotherPayment.Id);
        Assert.Equal(("user-1", NotificationChannel.Email, NotificationSeverity.Info),
            (captured.UserId, captured.Channel, captured.Severity));
    }

    [Fact]
    public void Composer_does_not_deduplicate_payments_without_identity_or_status()
    {
        foreach (var payload in new[] { """{"status":"Captured"}""", """{"id":"payment-1"}""" })
        {
            var envelope = new EventEnvelope(Topics.PaymentsCompleted, "order-1", payload);
            Assert.NotEqual(NotificationComposer.Compose(envelope)!.Id, NotificationComposer.Compose(envelope)!.Id);
        }
    }

    [Fact]
    public void Composer_targets_vendors_for_low_stock()
    {
        var envelope = new EventEnvelope(
            Topics.InventoryLow,
            "prod-chair",
            JsonSerializer.Serialize(new { productId = "prod-chair", recommendedOrderQuantity = 120 }));

        var notification = NotificationComposer.Compose(envelope);

        Assert.Equal("Vendor", notification!.Audience);
        Assert.Contains("120", notification.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Composer_ignores_topics_it_does_not_handle()
    {
        var envelope = new EventEnvelope(Topics.CartItemAdded, "cart-1", "{}");

        Assert.Null(NotificationComposer.Compose(envelope));
    }

    [Fact]
    public void Composer_emails_back_in_stock_alerts_to_the_subscriber()
    {
        var envelope = new EventEnvelope(
            Topics.ProductsBackInStock,
            "prod-lamp",
            JsonSerializer.Serialize(new { productId = "prod-lamp", productName = "Desk Lamp", userId = "user-1", stock = 3 }));

        var notification = NotificationComposer.Compose(envelope);

        Assert.Equal(("user-1", "prod-lamp", NotificationChannel.Email), (notification!.UserId, notification.Reference, notification.Channel));
        Assert.Contains("Desk Lamp", notification.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Supply_chain_tracks_returns_and_the_promised_delivery_date()
    {
        using var supplyChain = TestHosts.Create<Nakshatra.SupplyChain.Service.ServiceMarker>();
        using var client = supplyChain.CreateClient();
        var events = supplyChain.Services.GetRequiredService<IEventPublisher>();
        var promised = new DateTime(2030, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var order = new Nakshatra.Shared.Models.Order
        {
            UserId = $"user-{Guid.NewGuid():N}",
            EstimatedDelivery = promised,
            Items = { new Nakshatra.Shared.Models.CartItem { ProductId = "p-1", Quantity = 1 } }
        };

        await events.PublishAsync(Topics.OrdersCreated, order.Id, order);
        order.Status = Nakshatra.Shared.Models.OrderStatus.ReturnRequested;
        await events.PublishAsync(Topics.OrdersStatusChanged, order.Id, order);
        order.Status = Nakshatra.Shared.Models.OrderStatus.Returned;
        await events.PublishAsync(Topics.OrdersStatusChanged, order.Id, order);
        var trace = await client.GetFromJsonAsync<JsonElement>($"/api/supplychain/traces/{order.Id}", ServiceDefaults.JsonOptions);

        Assert.Equal(promised, trace.GetProperty("estimatedDelivery").GetDateTime());
        Assert.Equal("Returned", trace.GetProperty("currentStage").GetString());
        Assert.Equal(
            new[] { "OrderPlaced", "ReturnRequested", "Returned" },
            trace.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("stage").GetString()));
    }

    [Fact]
    public async Task Notifications_can_be_listed_and_marked_read()
    {
        var client = _notifications.Client;
        var userId = $"user-{Guid.NewGuid():N}";

        var envelope = new EventEnvelope(
            Topics.OrdersCreated,
            "order-77",
            JsonSerializer.Serialize(new { userId }));

        var delivered = await client.PostAsJsonAsync("/internal/events", envelope, ServiceDefaults.JsonOptions);
        Assert.True(delivered.IsSuccessStatusCode);

        // The consumer handles the event asynchronously.
        JsonElement feed = default;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            feed = await client.GetFromJsonAsync<JsonElement>($"/api/notifications?userId={userId}", ServiceDefaults.JsonOptions);
            if (feed.GetProperty("items").GetArrayLength() > 0)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.Equal(1, feed.GetProperty("unreadCount").GetInt32());
        var id = feed.GetProperty("items")[0].GetProperty("id").GetString();

        var read = await client.PostAsJsonAsync($"/api/notifications/{id}/read", new { }, ServiceDefaults.JsonOptions);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        var after = await client.GetFromJsonAsync<JsonElement>($"/api/notifications?userId={userId}&unreadOnly=true", ServiceDefaults.JsonOptions);
        Assert.Equal(0, after.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_wish_list_price_drop_notifies_the_shopper_once_even_when_the_alert_is_redelivered()
    {
        var client = _notifications.Client;
        var userId = $"user-{Guid.NewGuid():N}";
        var eventId = Guid.NewGuid().ToString("N");
        var envelope = new EventEnvelope(
            Topics.WishListPriceDropped,
            userId,
            JsonSerializer.Serialize(new
            {
                eventId,
                userId,
                productId = "prod-saree",
                productName = "Silk saree",
                price = 2499m,
                priceWhenAdded = 2999m,
                currency = "INR"
            }));

        // Redelivery is harmless, so the alert is resent until the consumer has subscribed, then once more.
        var items = Array.Empty<JsonElement>();
        for (var attempt = 0; attempt < 40 && items.Length == 0; attempt++)
        {
            (await client.PostAsJsonAsync("/internal/events", envelope, ServiceDefaults.JsonOptions)).EnsureSuccessStatusCode();
            items = (await client.GetFromJsonAsync<JsonElement>($"/api/notifications?userId={userId}", ServiceDefaults.JsonOptions))
                .GetProperty("items").EnumerateArray().ToArray();
            if (items.Length == 0) await Task.Delay(50);
        }
        (await client.PostAsJsonAsync("/internal/events", envelope, ServiceDefaults.JsonOptions)).EnsureSuccessStatusCode();

        var feed = await client.GetFromJsonAsync<JsonElement>($"/api/notifications?userId={userId}", ServiceDefaults.JsonOptions);
        var notification = Assert.Single(feed.GetProperty("items").EnumerateArray());
        Assert.Equal(
            (eventId, "Price drop", "Silk saree from your wish list is now 2499.00 INR, down from 2999.00 INR.", "prod-saree", "Email"),
            (notification.GetProperty("id").GetString(), notification.GetProperty("title").GetString(), notification.GetProperty("body").GetString(),
                notification.GetProperty("reference").GetString(), notification.GetProperty("channel").GetString()));
    }

    [Fact]
    public async Task Replayed_payment_preserves_the_read_notification_and_distinct_payments_are_not_suppressed()
    {
        var client = _notifications.Client;
        var userId = $"user-{Guid.NewGuid():N}";
        var payment = new Nakshatra.Shared.Models.Payment { UserId = userId, OrderId = $"order-{Guid.NewGuid():N}", Status = PaymentStatus.Captured };
        var envelope = new EventEnvelope(Topics.PaymentsCompleted, payment.OrderId, JsonSerializer.Serialize(payment));

        var items = Array.Empty<JsonElement>();
        for (var attempt = 0; attempt < 40 && items.Length == 0; attempt++)
        {
            (await client.PostAsJsonAsync("/internal/events", envelope, ServiceDefaults.JsonOptions)).EnsureSuccessStatusCode();
            items = (await client.GetFromJsonAsync<JsonElement>($"/api/notifications?userId={userId}", ServiceDefaults.JsonOptions))
                .GetProperty("items").EnumerateArray().ToArray();
            if (items.Length == 0) await Task.Delay(50);
        }
        var first = Assert.Single(items);
        var id = first.GetProperty("id").GetString();
        (await client.PostAsJsonAsync($"/api/notifications/{Uri.EscapeDataString(id!)}/read", new { }, ServiceDefaults.JsonOptions))
            .EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/internal/events", envelope, ServiceDefaults.JsonOptions)).EnsureSuccessStatusCode();

        var afterReplay = await client.GetFromJsonAsync<JsonElement>($"/api/notifications?userId={userId}", ServiceDefaults.JsonOptions);
        Assert.Equal(0, afterReplay.GetProperty("unreadCount").GetInt32());
        Assert.True(Assert.Single(afterReplay.GetProperty("items").EnumerateArray()).GetProperty("read").GetBoolean());

        payment.Status = PaymentStatus.Refunded;
        (await client.PostAsJsonAsync("/internal/events", envelope with { Payload = JsonSerializer.Serialize(payment) }, ServiceDefaults.JsonOptions))
            .EnsureSuccessStatusCode();
        payment.Id = Guid.NewGuid().ToString("N");
        payment.Status = PaymentStatus.Failed;
        (await client.PostAsJsonAsync("/internal/events", envelope with { Payload = JsonSerializer.Serialize(payment) }, ServiceDefaults.JsonOptions))
            .EnsureSuccessStatusCode();
        var feed = await client.GetFromJsonAsync<JsonElement>($"/api/notifications?userId={userId}", ServiceDefaults.JsonOptions);
        Assert.Equal(3, feed.GetProperty("items").GetArrayLength());
        Assert.Equal(2, feed.GetProperty("unreadCount").GetInt32());
    }

    [Fact]
    public async Task Marking_an_unknown_notification_read_returns_not_found()
    {
        var client = _notifications.Client;

        var response = await client.PostAsJsonAsync($"/api/notifications/{Guid.NewGuid():N}/read", new { }, ServiceDefaults.JsonOptions);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
