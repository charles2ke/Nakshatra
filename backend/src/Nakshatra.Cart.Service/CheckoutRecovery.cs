using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using ShoppingCart = Nakshatra.Shared.Models.Cart;

namespace Nakshatra.Cart.Service;

public record StartCheckoutRequest(string? BuyNowProductId = null, int Quantity = 1)
{
    public const int MaxBuyNowQuantity = 100;
}

public enum CheckoutStatus
{
    /// <summary>Under way, or abandoned without the shopper having been told yet.</summary>
    Open,
    /// <summary>The shopper was reminded; a checkout is never followed up twice.</summary>
    Notified,
    /// <summary>Ordered, paid, cancelled or emptied: nothing left to recover.</summary>
    Closed
}

/// <summary>
/// A checkout that can be resumed. Before the order is placed there is one per shopper, keyed by user id;
/// a placed but unpaid order gets its own, keyed by order id.
/// </summary>
public class CheckoutSession : IEntity
{
    public string Id { get; set; } = string.Empty;
    /// <summary>Identifies this attempt; a new one starts when the shopper checks out something else.</summary>
    public string CheckoutId { get; set; } = Guid.NewGuid().ToString("N");
    public string UserId { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public bool BuyNow { get; set; }
    public List<CheckoutSessionItem> Items { get; set; } = new();
    public CheckoutStatus Status { get; set; } = CheckoutStatus.Open;
    public DateTime UpdatedAt { get; set; }
    public long Revision { get; set; }

    public bool HasSameItems(CheckoutSession other) => BuyNow == other.BuyNow && Lines(this).SequenceEqual(Lines(other));

    public CheckoutSession With(CheckoutStatus status) => new()
    {
        Id = Id,
        CheckoutId = CheckoutId,
        UserId = UserId,
        OrderId = OrderId,
        BuyNow = BuyNow,
        Items = Items,
        Status = status,
        UpdatedAt = UpdatedAt,
        Revision = Revision + 1
    };

    private static IEnumerable<(string, int)> Lines(CheckoutSession session) =>
        session.Items.OrderBy(i => i.ProductId, StringComparer.Ordinal).Select(i => (i.ProductId, i.Quantity));
}

public class CheckoutSessionItem
{
    public string ProductId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; }
}

public class CheckoutRecoveryOptions(IConfiguration configuration)
{
    /// <summary>How long a checkout has to be left alone before the shopper is reminded.</summary>
    public TimeSpan Delay { get; } = TimeSpan.FromMinutes(configuration.GetValue("CheckoutRecovery:DelayMinutes", 60d));

    public TimeSpan PollInterval { get; } = TimeSpan.FromSeconds(configuration.GetValue("CheckoutRecovery:PollSeconds", 60d));

    /// <summary>Address of the portal, for the link in the email.</summary>
    public string PortalUrl { get; } = (configuration["Portal:BaseUrl"] ?? "http://localhost:5173").TrimEnd('/');
}

/// <summary>Tracks checkouts and follows up the abandoned ones, once each.</summary>
public class CheckoutRecovery(
    IDocumentRepository<CheckoutSession> sessions,
    IDocumentRepository<ShoppingCart> carts,
    IEventPublisher publisher,
    CheckoutRecoveryOptions options)
{
    public async Task StartAsync(string userId, IReadOnlyList<CartItem> items, bool buyNow, DateTime now, CancellationToken ct)
    {
        while (true)
        {
            var started = new CheckoutSession { Id = userId, UserId = userId, BuyNow = buyNow, Items = Snapshot(items), UpdatedAt = now };
            var current = await sessions.GetAsync(userId, ct);
            if (current is null)
            {
                if (await sessions.TryCreateAsync(started, ct))
                {
                    return;
                }

                continue;
            }

            if (current.Status != CheckoutStatus.Closed && current.HasSameItems(started))
            {
                // Coming back restarts the wait, but a shopper who was already reminded is left alone.
                if (current.Status == CheckoutStatus.Notified)
                {
                    return;
                }

                started.CheckoutId = current.CheckoutId;
            }

            started.Revision = current.Revision + 1;
            if (await ReplaceAsync(current, started, ct))
            {
                return;
            }
        }
    }

    /// <summary>The order replaces the checkout it came from: what is left to recover is its payment.</summary>
    public async Task OrderPlacedAsync(Order order, DateTime now, CancellationToken ct)
    {
        // Subscription orders are charged automatically and have their own notifications.
        if (order.SubscriptionId.Length > 0)
        {
            return;
        }

        var session = new CheckoutSession
        {
            Id = SessionId(order.Id),
            UserId = order.UserId,
            OrderId = order.Id,
            BuyNow = order.BuyNow,
            Items = Snapshot(order.Items),
            UpdatedAt = now
        };

        // Carrying the attempt over keeps it to one reminder, whichever side of the order it is sent on.
        var checkout = await sessions.GetAsync(order.UserId, ct);
        if (checkout is not null && checkout.Status != CheckoutStatus.Closed && checkout.HasSameItems(session))
        {
            session.CheckoutId = checkout.CheckoutId;
            session.Status = checkout.Status;
        }

        // Exists already when the payment event overtook this one, or when this one is redelivered.
        await sessions.TryCreateAsync(session, ct);
        if (checkout is not null && session.CheckoutId == checkout.CheckoutId)
        {
            await CloseAsync(checkout.Id, checkout.CheckoutId, ct);
        }
    }

    /// <summary>Paid and cancelled orders have nothing left to recover.</summary>
    public async Task OrderSettledAsync(Order order, DateTime now, CancellationToken ct)
    {
        var settled = new CheckoutSession
        {
            Id = SessionId(order.Id),
            UserId = order.UserId,
            OrderId = order.Id,
            Status = CheckoutStatus.Closed,
            UpdatedAt = now
        };
        if (!await sessions.TryCreateAsync(settled, ct))
        {
            await CloseAsync(settled.Id, null, ct);
        }
    }

    /// <summary>Reminds shoppers of every checkout left alone for at least the configured delay.</summary>
    public async Task NotifyAbandonedAsync(DateTime now, CancellationToken ct)
    {
        var cutoff = now - options.Delay;
        foreach (var session in await sessions.FindAsync(s => s.Status == CheckoutStatus.Open && s.UpdatedAt <= cutoff, ct))
        {
            await NotifyAsync(session, ct);
        }
    }

    private async Task NotifyAsync(CheckoutSession session, CancellationToken ct)
    {
        var items = session.Items;
        if (session.OrderId.Length == 0 && !session.BuyNow)
        {
            // The cart can have changed since; the link leads to what is in it now.
            items = Snapshot((await carts.GetAsync(session.UserId, ct))?.Items ?? []);
            if (items.Count == 0)
            {
                await ReplaceAsync(session, session.With(CheckoutStatus.Closed), ct);
                return;
            }
        }

        // Published before it is marked, so a crash in between repeats the event rather than losing it;
        // the notification service ignores an event id it has already delivered.
        var path = ResumePath(session);
        await publisher.PublishAsync(Topics.CheckoutAbandoned, session.UserId, new
        {
            eventId = $"checkout-abandoned-{session.CheckoutId}",
            userId = session.UserId,
            orderId = session.OrderId,
            summary = Summarize(items),
            resumePath = path,
            resumeUrl = options.PortalUrl + path
        }, ct);
        await ReplaceAsync(session, session.With(CheckoutStatus.Notified), ct);
    }

    private static string ResumePath(CheckoutSession session)
    {
        if (session.OrderId.Length > 0)
        {
            return $"/checkout?order={Uri.EscapeDataString(session.OrderId)}";
        }

        return session.BuyNow
            ? $"/checkout?buyNow={Uri.EscapeDataString(session.Items[0].ProductId)}&qty={session.Items[0].Quantity}"
            : "/checkout";
    }

    private static string Summarize(List<CheckoutSessionItem> items) => items.Count switch
    {
        1 => items[0].Name,
        2 => $"{items[0].Name} and {items[1].Name}",
        _ => $"{items[0].Name} and {items.Count - 1} other items"
    };

    private static List<CheckoutSessionItem> Snapshot(IEnumerable<CartItem> items) =>
        items.Select(i => new CheckoutSessionItem { ProductId = i.ProductId, Name = i.Name, Quantity = i.Quantity }).ToList();

    private static string SessionId(string orderId) => $"order:{orderId}";

    /// <summary>Closes a session, or only a specific attempt when a checkout id is given.</summary>
    private async Task CloseAsync(string id, string? checkoutId, CancellationToken ct)
    {
        while (await sessions.GetAsync(id, ct) is { } current
            && current.Status != CheckoutStatus.Closed
            && (checkoutId is null || current.CheckoutId == checkoutId))
        {
            if (await ReplaceAsync(current, current.With(CheckoutStatus.Closed), ct))
            {
                return;
            }
        }
    }

    private Task<bool> ReplaceAsync(CheckoutSession current, CheckoutSession next, CancellationToken ct)
    {
        var (id, revision) = (current.Id, current.Revision);
        return sessions.TryReplaceAsync(s => s.Id == id && s.Revision == revision, next, ct);
    }
}

/// <summary>Stops the follow-up once an order is paid for or cancelled.</summary>
public class CheckoutStatusConsumer : EventConsumerBackgroundService
{
    public CheckoutStatusConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<CheckoutStatusConsumer> logger)
        : base(subscriber, serviceProvider, logger)
    {
    }

    protected override string Topic => Topics.OrdersStatusChanged;

    protected override string ConsumerGroup => "cart-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        if (envelope.As<Order>() is { } order && order.Status is not (OrderStatus.Created or OrderStatus.AwaitingPayment))
        {
            await scopedServices.GetRequiredService<CheckoutRecovery>().OrderSettledAsync(order, DateTime.UtcNow, ct);
        }
    }
}

/// <summary>Looks for abandoned checkouts on a timer.</summary>
public class AbandonedCheckoutWorker(
    IServiceProvider serviceProvider,
    CheckoutRecoveryOptions options,
    ILogger<AbandonedCheckoutWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.PollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = serviceProvider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<CheckoutRecovery>().NotifyAbandonedAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not follow up abandoned checkouts.");
            }
        }
    }
}
