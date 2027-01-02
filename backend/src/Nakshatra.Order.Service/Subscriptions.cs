using System.Text.Json.Serialization;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

public enum SubscriptionInterval
{
    Weekly,
    Monthly,
    Yearly
}

public enum SubscriptionStatus
{
    Active,
    /// <summary>Paused by the shopper, or because a renewal could not be charged.</summary>
    Paused,
    Cancelled
}

/// <summary>A product ordered and charged automatically at a fixed interval.</summary>
public class Subscription : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string UserId { get; set; } = string.Empty;
    public string ProductId { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public int Quantity { get; set; } = 1;
    public SubscriptionInterval Interval { get; set; }
    public SubscriptionStatus Status { get; set; } = SubscriptionStatus.Active;
    public decimal DiscountPercent { get; set; }
    public string ShippingAddress { get; set; } = string.Empty;
    public string? Currency { get; set; }
    public string? Country { get; set; }
    public string? Region { get; set; }
    /// <summary>Number of the current cycle. Together with the id it names the cycle's order.</summary>
    public int Cycle { get; set; } = 1;
    /// <summary>Renewals fall a whole number of intervals after this date, so month lengths never add up to a drift.</summary>
    public DateTime AnchorAt { get; set; }
    public DateTime NextBillingAt { get; set; }
    /// <summary>Order waiting to be charged; empty between renewals.</summary>
    public string PendingOrderId { get; set; } = string.Empty;
    public string LastOrderId { get; set; } = string.Empty;
    public string LastError { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    /// <summary>Saved payment method at the provider. It can be charged, so it is never returned.</summary>
    [JsonIgnore]
    public string PaymentMethodToken { get; set; } = string.Empty;
    [JsonIgnore]
    public string? PaymentCustomerId { get; set; }
    [JsonIgnore]
    public long Revision { get; set; }
    [JsonIgnore]
    public string PlacementClaimId { get; set; } = string.Empty;
    [JsonIgnore]
    public DateTime PlacementClaimAt { get; set; }

    public string CycleOrderId => $"{Id}-{Cycle}";

    /// <summary>All members are values or immutable, so a shallow copy is independent.</summary>
    public Subscription Copy() => (Subscription)MemberwiseClone();
}

public record CreateSubscriptionRequest(
    string? UserId,
    string? ProductId,
    int Quantity,
    SubscriptionInterval? Interval,
    string? ShippingAddress,
    string? PaymentMethodToken,
    string? PaymentCustomerId = null,
    string? Currency = null,
    string? Country = null,
    string? Region = null)
{
    // Records print every property; keep the payment token out of logs.
    public override string ToString() => nameof(CreateSubscriptionRequest);
}

public class SubscriptionOptions(IConfiguration configuration)
{
    public decimal DiscountPercent { get; } = Math.Clamp(configuration.GetValue("Subscriptions:DiscountPercent", 5m), 0m, 100m);

    public TimeSpan PollInterval { get; } = TimeSpan.FromSeconds(configuration.GetValue("Subscriptions:PollSeconds", 60d));

    /// <summary>How long a renewal may stay unpaid without an answer from the payment service.</summary>
    public TimeSpan PaymentTimeout { get; } = TimeSpan.FromHours(configuration.GetValue("Subscriptions:PaymentTimeoutHours", 24d));
}

/// <summary>
/// Places a subscription's orders and asks the payment service to charge them through
/// <c>subscriptions.payment-due</c>. Cycle order ids are deterministic and changes are conditional writes, so
/// several instances can run this at once without ordering a cycle twice.
/// </summary>
public class SubscriptionBilling(
    IDocumentRepository<Subscription> subscriptions,
    IDocumentRepository<Order> orders,
    IDocumentRepository<OrderCancellationWork> cancellationWork,
    OrderCheckout checkout,
    CatalogClient catalog,
    IEventPublisher publisher,
    SubscriptionOptions options)
{
    public const int MaxQuantity = 100;
    private static readonly TimeSpan OrderRetryDelay = TimeSpan.FromDays(1);

    public static DateTime AddIntervals(DateTime anchor, SubscriptionInterval interval, int count) => interval switch
    {
        SubscriptionInterval.Weekly => anchor.AddDays(7 * count),
        SubscriptionInterval.Monthly => anchor.AddMonths(count),
        _ => anchor.AddYears(count)
    };

    /// <summary>First renewal after <paramref name="now"/>. Missed ones are skipped, never billed in arrears.</summary>
    public static DateTime NextAfter(DateTime anchor, SubscriptionInterval interval, DateTime now)
    {
        var count = 1;
        while (AddIntervals(anchor, interval, count) <= now)
        {
            count++;
        }

        return AddIntervals(anchor, interval, count);
    }

    /// <summary>Starts a subscription with its first order. Nothing is kept when that order cannot be placed.</summary>
    public async Task<(Subscription? Subscription, Order? Order, CheckoutFailure? Failure)> StartAsync(
        CreateSubscriptionRequest request, DateTime now, CancellationToken ct)
    {
        var subscription = new Subscription
        {
            UserId = request.UserId!,
            ProductId = request.ProductId!,
            Quantity = request.Quantity,
            Interval = request.Interval!.Value,
            DiscountPercent = options.DiscountPercent,
            ShippingAddress = request.ShippingAddress!.Trim(),
            Currency = request.Currency,
            Country = request.Country,
            Region = request.Region,
            PaymentMethodToken = request.PaymentMethodToken!,
            PaymentCustomerId = request.PaymentCustomerId,
            CreatedAt = now,
            AnchorAt = now,
            NextBillingAt = NextAfter(now, request.Interval.Value, now)
        };
        subscription.PendingOrderId = subscription.CycleOrderId;
        subscription.PlacementClaimId = Guid.NewGuid().ToString("N");
        subscription.PlacementClaimAt = now;
        await subscriptions.TryCreateAsync(subscription, ct);

        Order? order = null;
        CheckoutFailure? failure = null;
        try
        {
            (order, failure) = await PlaceOrderAsync(subscription, ct);
        }
        finally
        {
            if (order is null)
            {
                await subscriptions.DeleteAsync(subscription.Id, CancellationToken.None);
            }
        }

        if (order is null)
        {
            return (null, null, failure);
        }

        subscription = await ChangeAsync(subscription.Id, s =>
        {
            s.ProductName = order.Items[0].Name;
            s.LastOrderId = order.Id;
            return true;
        }, CancellationToken.None) ?? subscription;
        await RequestPaymentAsync(subscription, order, CancellationToken.None);
        return (subscription, order, null);
    }

    /// <summary>Places due renewals and follows up the ones waiting for payment.</summary>
    public async Task RunAsync(DateTime now, ILogger logger, CancellationToken ct)
    {
        var due = await subscriptions.FindAsync(
            s => s.PendingOrderId != string.Empty || (s.Status == SubscriptionStatus.Active && s.NextBillingAt <= now), ct);
        foreach (var subscription in due)
        {
            try
            {
                if (subscription.PendingOrderId.Length > 0)
                {
                    if (await orders.GetAsync(subscription.PendingOrderId, ct) is not null)
                    {
                        await FollowUpAsync(subscription, now, ct);
                    }
                    else
                    {
                        var (claimed, current) = await TryClaimPlacementAsync(subscription, now, ct);
                        if (claimed)
                        {
                            await FollowUpAsync(current!, now, ct);
                        }
                    }
                }
                else
                {
                    await RenewAsync(subscription, now, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Subscription {SubscriptionId} could not be processed; it is retried later.", subscription.Id);
            }
        }
    }

    /// <summary>The renewal was paid, so the cycle is complete.</summary>
    public Task PaymentSucceededAsync(Order order, CancellationToken ct) =>
        ChangeAsync(order.SubscriptionId, s =>
        {
            if (s.PendingOrderId != order.Id)
            {
                return false;
            }

            s.PendingOrderId = string.Empty;
            s.PlacementClaimId = string.Empty;
            s.PlacementClaimAt = default;
            s.LastError = string.Empty;
            return true;
        }, ct);

    /// <summary>Gives the stock of an unpaid renewal back and stops billing until the shopper resumes.</summary>
    public async Task PaymentFailedAsync(Order order, string reason, CancellationToken ct)
    {
        await OrderCancellation.CancelAsync(
            orders, cancellationWork, publisher, catalog, order, $"Subscription payment failed: {reason}", ct);
        if (await subscriptions.GetAsync(order.SubscriptionId, ct) is not { } current || current.PendingOrderId != order.Id)
        {
            return;
        }

        // Published before the pending order is cleared: a crash in between repeats the event, which the
        // notification service recognises by its id.
        if (current.Status != SubscriptionStatus.Cancelled)
        {
            await publisher.PublishAsync(Topics.SubscriptionPaused, current.UserId, new
            {
                eventId = $"subscription-paused-{order.Id}",
                userId = current.UserId,
                productName = current.ProductName,
                subscriptionId = current.Id
            }, ct);
        }

        await ChangeAsync(current.Id, s =>
        {
            if (s.PendingOrderId != order.Id)
            {
                return false;
            }

            s.PendingOrderId = string.Empty;
            s.PlacementClaimId = string.Empty;
            s.PlacementClaimAt = default;
            s.LastError = reason;
            if (s.Status == SubscriptionStatus.Active)
            {
                s.Status = SubscriptionStatus.Paused;
            }

            return true;
        }, ct);
    }

    /// <summary>Pauses or cancels. An order that is already placed still goes ahead.</summary>
    public Task<Subscription?> StopAsync(string id, SubscriptionStatus status, CancellationToken ct) =>
        ChangeAsync(id, s =>
        {
            if (s.Status == SubscriptionStatus.Cancelled || s.Status == status)
            {
                return false;
            }

            s.Status = status;
            return true;
        }, ct);

    /// <summary>Resumes billing, at once when the renewal date passed during the pause or a charge had failed.</summary>
    public Task<Subscription?> ResumeAsync(string id, DateTime now, CancellationToken ct) =>
        ChangeAsync(id, s =>
        {
            if (s.Status != SubscriptionStatus.Paused)
            {
                return false;
            }

            // A delivery that could not be charged was cancelled, so resuming orders it again right away.
            if (s.PendingOrderId.Length == 0 && (s.NextBillingAt <= now || s.LastError.Length > 0))
            {
                s.AnchorAt = now;
                s.NextBillingAt = now;
            }

            s.Status = SubscriptionStatus.Active;
            s.LastError = string.Empty;
            return true;
        }, ct);

    private async Task RenewAsync(Subscription due, DateTime now, CancellationToken ct)
    {
        // Claiming the cycle first means only one instance continues, and a crash leaves a recoverable pending order.
        var (claimed, current) = await TryRenewAsync(due, now, ct);
        if (claimed)
        {
            await FollowUpAsync(current!, now, ct);
        }
    }

    private async Task FollowUpAsync(Subscription subscription, DateTime now, CancellationToken ct)
    {
        var order = await orders.GetAsync(subscription.PendingOrderId, ct);
        if (order is null)
        {
            (order, var failure) = await PlaceOrderAsync(subscription, ct);
            if (order is null)
            {
                await PostponeAsync(subscription, failure!.Error, now, ct);
                return;
            }

            await ChangeAsync(subscription.Id, s =>
            {
                s.ProductName = order.Items[0].Name;
                s.LastOrderId = order.Id;
                return true;
            }, ct);
        }

        switch (order.Status)
        {
            case OrderStatus.Created or OrderStatus.AwaitingPayment when order.CreatedAt + options.PaymentTimeout <= now:
                await PaymentFailedAsync(order, "The payment could not be confirmed.", ct);
                break;
            case OrderStatus.Created or OrderStatus.AwaitingPayment:
                await RequestPaymentAsync(subscription, order, ct);
                break;
            case OrderStatus.Cancelled when order.History.All(h => h.Status != OrderStatus.Paid)
                && order.History.Any(h => h.Status == OrderStatus.Cancelled && h.Note.StartsWith("Subscription payment failed", StringComparison.Ordinal)):
                // The cancellation was stored but pausing the subscription was interrupted.
                await PaymentFailedAsync(order, "The payment failed.", ct);
                break;
            default:
                // Paid, or cancelled by the shopper, who then only skips this delivery.
                await PaymentSucceededAsync(order, ct);
                break;
        }
    }

    /// <summary>Out of stock, or the catalog is down: the same cycle is tried again a day later.</summary>
    private Task PostponeAsync(Subscription subscription, string error, DateTime now, CancellationToken ct) =>
        ChangeAsync(subscription.Id, s =>
        {
            if (s.PendingOrderId != subscription.PendingOrderId)
            {
                return false;
            }
            if (subscription.PlacementClaimId.Length > 0
                && s.PlacementClaimId != subscription.PlacementClaimId)
            {
                return false;
            }

            s.PendingOrderId = string.Empty;
            s.PlacementClaimId = string.Empty;
            s.PlacementClaimAt = default;
            s.LastError = error;
            s.NextBillingAt = now + OrderRetryDelay;
            return true;
        }, ct);

    private Task<(Order? Order, CheckoutFailure? Failure)> PlaceOrderAsync(Subscription subscription, CancellationToken ct) =>
        checkout.PlaceAsync(
            new CreateOrderRequest(
                subscription.UserId,
                [new CreateOrderLine(subscription.ProductId, subscription.Quantity)],
                subscription.ShippingAddress,
                // The cart has nothing to do with it and must be left alone.
                BuyNow: true,
                Currency: subscription.Currency,
                Country: subscription.Country,
                Region: subscription.Region),
            new SubscriptionOrder(subscription.Id, subscription.PendingOrderId, subscription.DiscountPercent),
            ct);

    /// <summary>Read by the payment service as its own <c>SubscriptionPaymentDue</c>, so the names must match it.</summary>
    private Task RequestPaymentAsync(Subscription subscription, Order order, CancellationToken ct) =>
        publisher.PublishAsync(Topics.SubscriptionPaymentDue, order.Id, new
        {
            OrderId = order.Id,
            order.UserId,
            Amount = order.Total,
            order.Currency,
            Method = nameof(PaymentMethod.Card),
            subscription.PaymentMethodToken,
            subscription.PaymentCustomerId
        }, ct);

    private static readonly TimeSpan PlacementClaimLease = TimeSpan.FromMinutes(5);

    private async Task<(bool Claimed, Subscription? Subscription)> TryRenewAsync(
        Subscription due, DateTime now, CancellationToken ct)
    {
        while (await subscriptions.GetAsync(due.Id, ct) is { } current)
        {
        if (current.Status != SubscriptionStatus.Active
            || current.PendingOrderId.Length > 0
            || current.NextBillingAt > now)
        {
            return (false, null);
        }

        var next = current.Copy();
        next.Cycle++;
        next.PendingOrderId = next.CycleOrderId;
        next.NextBillingAt = NextAfter(next.AnchorAt, next.Interval, now);
        next.PlacementClaimId = Guid.NewGuid().ToString("N");
        next.PlacementClaimAt = now;
        next.Revision = current.Revision + 1;

        if (await subscriptions.TryReplaceAsync(s => s.Id == due.Id && s.Revision == current.Revision, next, ct))
        {
            return (true, next);
        }
        }

        return (false, null);
    }

    private async Task<(bool Claimed, Subscription? Subscription)> TryClaimPlacementAsync(
        Subscription subscription, DateTime now, CancellationToken ct)
    {
        while (await subscriptions.GetAsync(subscription.Id, ct) is { } current)
        {
        if (current.Status != SubscriptionStatus.Active
            || current.PendingOrderId != subscription.PendingOrderId)
        {
            return (false, null);
        }

        if (current.PlacementClaimId.Length > 0
            && current.PlacementClaimAt != default
            && current.PlacementClaimAt + PlacementClaimLease > now)
        {
            return (false, null);
        }

        var next = current.Copy();
        next.PlacementClaimId = Guid.NewGuid().ToString("N");
        next.PlacementClaimAt = now;
        next.Revision = current.Revision + 1;

        if (await subscriptions.TryReplaceAsync(s => s.Id == subscription.Id && s.Revision == current.Revision, next, ct))
        {
            return (true, next);
        }
        }

        return (false, null);
    }

    /// <summary>Applies a change unless it declines, retrying on concurrent writes. Returns the current document.</summary>
    private async Task<Subscription?> ChangeAsync(string id, Func<Subscription, bool> change, CancellationToken ct)
    {
        while (await subscriptions.GetAsync(id, ct) is { } current)
        {
            var next = current.Copy();
            if (!change(next))
            {
                return current;
            }

            var revision = current.Revision;
            next.Revision = revision + 1;
            if (await subscriptions.TryReplaceAsync(s => s.Id == id && s.Revision == revision, next, ct))
            {
                return next;
            }
        }

        return null;
    }
}

/// <summary>Runs subscription billing on a timer.</summary>
public class SubscriptionWorker(
    IServiceProvider serviceProvider,
    SubscriptionOptions options,
    ILogger<SubscriptionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.PollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = serviceProvider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SubscriptionBilling>().RunAsync(DateTime.UtcNow, logger, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Subscription billing failed.");
            }
        }
    }
}

public static class SubscriptionEndpoints
{
    public static void MapSubscriptions(this WebApplication app)
    {
        app.MapGet("/api/subscriptions/options", (SubscriptionOptions options) => Results.Ok(new { options.DiscountPercent }));

        app.MapPost("/api/subscriptions", async (CreateSubscriptionRequest request, SubscriptionBilling billing, CancellationToken ct) =>
        {
            if (Validate(request) is { } error)
            {
                return Results.BadRequest(new { error });
            }

            var (subscription, order, failure) = await billing.StartAsync(request, DateTime.UtcNow, ct);
            return subscription is null
                ? failure!.ToResult()
                : Results.Created($"/api/subscriptions/user/{subscription.UserId}", new { subscription, order });
        });

        app.MapGet("/api/subscriptions/user/{userId}", async (string userId, IDocumentRepository<Subscription> repo, CancellationToken ct) =>
            Results.Ok((await repo.FindAsync(s => s.UserId == userId, ct)).OrderByDescending(s => s.CreatedAt).ToList()));

        app.MapPost("/api/subscriptions/{id}/pause", async (string id, SubscriptionBilling billing, CancellationToken ct) =>
            ToResult(await billing.StopAsync(id, SubscriptionStatus.Paused, ct), SubscriptionStatus.Paused));

        app.MapPost("/api/subscriptions/{id}/resume", async (string id, SubscriptionBilling billing, CancellationToken ct) =>
            ToResult(await billing.ResumeAsync(id, DateTime.UtcNow, ct), SubscriptionStatus.Active));

        app.MapPost("/api/subscriptions/{id}/cancel", async (string id, SubscriptionBilling billing, CancellationToken ct) =>
            ToResult(await billing.StopAsync(id, SubscriptionStatus.Cancelled, ct), SubscriptionStatus.Cancelled));
    }

    private static IResult ToResult(Subscription? subscription, SubscriptionStatus expected)
    {
        if (subscription is null)
        {
            return Results.NotFound();
        }

        return subscription.Status == expected
            ? Results.Ok(subscription)
            : Results.Conflict(new { error = "Cancelled subscriptions cannot be changed." });
    }

    private static string? Validate(CreateSubscriptionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.UserId) || string.IsNullOrWhiteSpace(request.ProductId))
        {
            return "A subscription requires a user and a product.";
        }

        if (request.Quantity is < 1 or > SubscriptionBilling.MaxQuantity)
        {
            return $"The quantity must be between 1 and {SubscriptionBilling.MaxQuantity}.";
        }

        if (request.Interval is not { } interval || !Enum.IsDefined(interval))
        {
            return "Choose a weekly, monthly or yearly interval.";
        }

        if (string.IsNullOrWhiteSpace(request.ShippingAddress))
        {
            return "A shipping address is required.";
        }

        if ((request.Country?.Length ?? 0) > 100 || (request.Region?.Length ?? 0) > 100)
        {
            return "The country and region must be at most 100 characters.";
        }

        return string.IsNullOrWhiteSpace(request.PaymentMethodToken)
            ? "A saved payment method is required; send its token, never the card number."
            : null;
    }
}
