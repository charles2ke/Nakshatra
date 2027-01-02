using System.Globalization;
using System.Text.Json;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Notification.Service;

/// <summary>
/// Turns a domain event into a notification. Kept as pure logic so it is easy to unit test and to
/// extend with new topics.
/// </summary>
public static class NotificationComposer
{
    public static Notification? Compose(EventEnvelope envelope)
    {
        using var document = JsonDocument.Parse(envelope.Payload);
        var root = document.RootElement;

        return envelope.Topic switch
        {
            Topics.OrdersCreated => new Notification
            {
                UserId = GetString(root, "userId"),
                Title = "Order received",
                Body = $"We have received your order {envelope.Key} and are getting it ready.",
                Reference = envelope.Key,
                Topic = envelope.Topic,
                Channel = NotificationChannel.Email
            },
            Topics.OrdersStatusChanged => new Notification
            {
                UserId = GetString(root, "userId"),
                Title = $"Order {GetString(root, "status")}",
                Body = $"Order {envelope.Key} is now {GetString(root, "status")}.",
                Reference = envelope.Key,
                Topic = envelope.Topic
            },
            // Captured payments are confirmed over email; failures are urgent and time-sensitive, so
            // ComposePaymentNotification escalates them to SMS instead.
            Topics.PaymentsCompleted => ComposePaymentNotification(root, envelope),
            Topics.SupplyChainEventRecorded => new Notification
            {
                UserId = GetString(root, "userId"),
                Title = $"Shipment update: {GetString(root, "stage")}",
                Body = GetString(root, "description"),
                Reference = envelope.Key,
                Topic = envelope.Topic
            },
            // Low stock is an operational alert for vendors/ops tooling (Slack, Teams, a partner system),
            // so it is routed through the webhook dispatcher instead of the in-app feed.
            Topics.InventoryLow => new Notification
            {
                Audience = "Vendor",
                Title = "Low stock",
                Body = $"Product {envelope.Key} is below its reorder point. Suggested order: {GetNumber(root, "recommendedOrderQuantity")} unit(s).",
                Reference = envelope.Key,
                Topic = envelope.Topic,
                Channel = NotificationChannel.Webhook,
                Severity = NotificationSeverity.Warning
            },
            Topics.InventoryReplenishmentOrdered => new Notification
            {
                Audience = "Vendor",
                Title = "Replenishment ordered",
                Body = $"{GetNumber(root, "quantity")} unit(s) of {envelope.Key} are on the way.",
                Reference = envelope.Key,
                Topic = envelope.Topic
            },
            Topics.MediaTranscoded => new Notification
            {
                Audience = "Admin",
                Title = "Media ready",
                Body = $"Media asset {envelope.Key} finished transcoding with status {GetString(root, "status")}.",
                Reference = envelope.Key,
                Topic = envelope.Topic
            },
            // Shoppers opted in with "Notify me when available", so the alert goes to them by email.
            Topics.ProductsBackInStock => new Notification
            {
                UserId = GetString(root, "userId"),
                Title = "Back in stock",
                Body = $"{GetString(root, "productName")} is back in stock.",
                Reference = GetString(root, "productId"),
                Topic = envelope.Topic,
                Channel = NotificationChannel.Email
            },
            // Every wish-list item is watched for a lower price than when it was saved. The id comes from the
            // event, so a redelivered alert maps to the notification that already exists.
            Topics.WishListPriceDropped => new Notification
            {
                Id = GetString(root, "eventId") is { Length: > 0 } eventId ? eventId : Guid.NewGuid().ToString("N"),
                UserId = GetString(root, "userId"),
                Title = "Price drop",
                Body = $"{GetString(root, "productName")} from your wish list is now {GetMoney(root, "price")}, "
                    + $"down from {GetMoney(root, "priceWhenAdded")}.",
                Reference = GetString(root, "productId"),
                Topic = envelope.Topic,
                Channel = NotificationChannel.Email
            },
            // One reminder per checkout: the id comes from the event, like price drops. The reference is the
            // portal path that resumes the checkout, which the in-app feed turns into a link.
            Topics.CheckoutAbandoned => new Notification
            {
                Id = GetString(root, "eventId") is { Length: > 0 } checkoutEventId ? checkoutEventId : Guid.NewGuid().ToString("N"),
                UserId = GetString(root, "userId"),
                Title = "Your checkout is waiting",
                Body = $"You left {GetString(root, "summary")} in your checkout. Pick up where you left off: {GetString(root, "resumeUrl")}",
                Reference = GetString(root, "resumePath"),
                Topic = envelope.Topic,
                Channel = NotificationChannel.Email
            },
            Topics.SubscriptionPaused => new Notification
            {
                Id = GetString(root, "eventId") is { Length: > 0 } pausedEventId ? pausedEventId : Guid.NewGuid().ToString("N"),
                UserId = GetString(root, "userId"),
                Title = "Subscription paused",
                Body = $"Your subscription to {GetString(root, "productName")} could not be charged, so it is paused. Resume it to try again.",
                Reference = GetString(root, "subscriptionId"),
                Topic = envelope.Topic,
                Channel = NotificationChannel.Email,
                Severity = NotificationSeverity.Warning
            },
            _ => null
        };
    }

    private static Notification ComposePaymentNotification(JsonElement root, EventEnvelope envelope)
    {
        var paymentId = GetPaymentString(root, "id", "Id");
        var status = GetPaymentStatus(root);
        var captured = status == nameof(PaymentStatus.Captured);
        return new Notification
        {
            // A payment may be published again, or later refunded under the same payment id.
            Id = !string.IsNullOrWhiteSpace(paymentId) && !string.IsNullOrWhiteSpace(status)
                ? $"payment:{paymentId.Length}:{paymentId}:{status}"
                : Guid.NewGuid().ToString("N"),
            UserId = GetPaymentString(root, "userId", "UserId"),
            Title = captured ? "Payment successful" : "Payment issue",
            Body = captured
                ? $"Your payment for order {envelope.Key} was captured."
                : $"Your payment for order {envelope.Key} did not go through.",
            Reference = envelope.Key,
            Topic = envelope.Topic,
            Channel = captured ? NotificationChannel.Email : NotificationChannel.Sms,
            Severity = captured ? NotificationSeverity.Info : NotificationSeverity.Warning
        };
    }

    private static string GetPaymentStatus(JsonElement root)
    {
        if (!root.TryGetProperty("status", out var value) && !root.TryGetProperty("Status", out value))
            return string.Empty;

        var status = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            _ => string.Empty
        };
        return Enum.TryParse<PaymentStatus>(status, true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed.ToString()
            : status;
    }

    private static string GetPaymentString(JsonElement root, string camelCase, string pascalCase)
    {
        var value = GetString(root, camelCase);
        return value.Length > 0 ? value : GetString(root, pascalCase);
    }

    private static string GetString(JsonElement root, string property)
        => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string GetNumber(JsonElement root, string property)
        => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.ToString()
            : "0";

    /// <summary>An amount with the event's currency code, e.g. "15000.00 INR".</summary>
    private static string GetMoney(JsonElement root, string property)
    {
        var amount = root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
            ? number
            : 0m;
        return $"{amount.ToString("0.00", CultureInfo.InvariantCulture)} {GetString(root, "currency")}".TrimEnd();
    }
}

/// <summary>
/// Subscribes to every notification-worthy topic and persists the resulting notifications.
/// Delivery to email/SMS providers is represented by a pluggable dispatcher.
/// </summary>
public class NotificationConsumer : BackgroundService
{
    private static readonly string[] SubscribedTopics =
    {
        Topics.OrdersCreated,
        Topics.OrdersStatusChanged,
        Topics.PaymentsCompleted,
        Topics.SupplyChainEventRecorded,
        Topics.InventoryLow,
        Topics.InventoryReplenishmentOrdered,
        Topics.MediaTranscoded,
        Topics.ProductsBackInStock,
        Topics.WishListPriceDropped,
        Topics.CheckoutAbandoned,
        Topics.SubscriptionPaused
    };

    private readonly IEventSubscriber _subscriber;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<NotificationConsumer> _logger;

    public NotificationConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<NotificationConsumer> logger)
    {
        _subscriber = subscriber;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(SubscribedTopics.Select(topic =>
            _subscriber.SubscribeAsync(topic, "notification-service", async (envelope, ct) =>
            {
                try
                {
                    var notification = NotificationComposer.Compose(envelope);
                    if (notification is null)
                    {
                        return;
                    }

                    using var scope = _serviceProvider.CreateScope();
                    var repo = scope.ServiceProvider.GetRequiredService<IDocumentRepository<Notification>>();
                    // Notifications with an event-derived id already exist when their event is redelivered;
                    // the shopper was told once, so the delivery is not repeated.
                    if (!await repo.TryCreateAsync(notification, ct))
                    {
                        return;
                    }

                    await scope.ServiceProvider.GetRequiredService<INotificationDispatcher>().DispatchAsync(notification, ct);
                }
                catch (JsonException ex)
                {
                    _logger.LogError(ex, "Could not parse the payload for topic {Topic}.", envelope.Topic);
                }
            }, stoppingToken)));
}

/// <summary>Delivers a notification over its channel.</summary>
public interface INotificationDispatcher
{
    /// <summary>Returns <c>true</c> when the notification was accepted by the delivery provider.</summary>
    Task<bool> DispatchAsync(Notification notification, CancellationToken ct = default);
}

/// <summary>
/// Fallback dispatcher used when no provider is configured for the channel, or when the provider
/// could not deliver. Delivery is logged without any personal data and the notification stays
/// available in the in-app feed.
/// </summary>
public class LoggingNotificationDispatcher : INotificationDispatcher
{
    private readonly ILogger<LoggingNotificationDispatcher> _logger;

    public LoggingNotificationDispatcher(ILogger<LoggingNotificationDispatcher> logger) => _logger = logger;

    public Task<bool> DispatchAsync(Notification notification, CancellationToken ct = default)
    {
        _logger.LogInformation(
            "Dispatched notification {NotificationId} for topic {Topic} (reference {Reference}).",
            notification.Id, notification.Topic, notification.Reference);
        return Task.FromResult(true);
    }
}
