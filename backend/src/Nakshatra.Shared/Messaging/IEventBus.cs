using System.Text.Json;

namespace Nakshatra.Shared.Messaging;

public static class Topics
{
    public const string OrdersCreated = "orders.created";
    public const string OrdersStatusChanged = "orders.status-changed";
    public const string PaymentsCompleted = "payments.completed";
    public const string CartItemAdded = "cart.item-added";
    public const string MediaUploaded = "media.uploaded";
    public const string MediaTranscoded = "media.transcoded";
    public const string InventoryLow = "inventory.low";
    public const string InventoryAdjusted = "inventory.adjusted";
    public const string InventoryReplenishmentOrdered = "inventory.replenishment-ordered";
    public const string SupplyChainEventRecorded = "supplychain.event-recorded";
    public const string NotificationRequested = "notifications.requested";
    public const string ProductsBackInStock = "products.back-in-stock";
    public const string ProductsPriceDropped = "products.price-dropped";
    public const string WishListPriceDropped = "wishlist.price-dropped";
    public const string CheckoutAbandoned = "checkout.abandoned";
    public const string SubscriptionPaymentDue = "subscriptions.payment-due";
    public const string SubscriptionPaused = "subscriptions.paused";
}

public record EventEnvelope(string Topic, string Key, string Payload)
{
    public T? As<T>() => JsonSerializer.Deserialize<T>(Payload);
}

/// <summary>Publishes domain events to the streaming platform (Kafka).</summary>
public interface IEventPublisher
{
    Task PublishAsync<T>(string topic, string key, T payload, CancellationToken ct = default);
}

/// <summary>Consumes domain events from the streaming platform (Kafka).</summary>
public interface IEventSubscriber
{
    /// <summary>
    /// Subscribes to a topic. Kafka implementations block for the lifetime of <paramref name="ct"/>,
    /// so callers should invoke this from a background service.
    /// </summary>
    Task SubscribeAsync(string topic, string consumerGroup, Func<EventEnvelope, CancellationToken, Task> handler, CancellationToken ct);
}
