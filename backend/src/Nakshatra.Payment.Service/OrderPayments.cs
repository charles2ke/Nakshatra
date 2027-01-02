using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Payment.Service;

public record ChargeOutcome(int StatusCode, object Body)
{
    public static ChargeOutcome Error(int statusCode, string error) => new(statusCode, new { error });
}

/// <summary>
/// Pays for an order, with a gift card, a payment method or both, and streams the result on
/// <c>payments.completed</c>. Shared by the payment endpoint and automatic subscription charges.
/// </summary>
public class OrderPayments(
    IDocumentRepository<Shared.Models.Payment> payments,
    IDocumentRepository<PaymentAttempt> attempts,
    GiftCardLedger giftCards,
    IEventPublisher publisher,
    IPaymentProvider provider,
    OrderClient orders)
{
    /// <summary>Provider name of payments made from a gift card; their provider reference is the card id.</summary>
    public const string GiftCardProvider = "giftcard";

    public async Task<ChargeOutcome> ChargeAsync(PaymentRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.OrderId))
        {
            return ChargeOutcome.Error(StatusCodes.Status400BadRequest, "An order id is required.");
        }

        if (!Enum.TryParse<PaymentMethod>(request.Method, ignoreCase: true, out var method))
        {
            return ChargeOutcome.Error(StatusCodes.Status400BadRequest, $"Unsupported payment method '{request.Method}'.");
        }

        // Subscription declines are final for this order; repeat delivery must republish the same result.
        // Other existing attempts must be recovered before checking the order or remaining gift balance.
        var existing = await attempts.GetAsync(request.OrderId, ct);
        if (existing is not null && !(existing.State == "Declined" && existing.EventPublished && !existing.Subscription))
        {
            if (existing.Version == 1 && !MatchesAttempt(existing, request))
                return ChargeOutcome.Error(StatusCodes.Status409Conflict, "A different payment attempt already exists for this order.");
            return await RunAttemptAsync(existing.Id, existing.AttemptId, null, ct);
        }

        // The order service decides what is owed; never charge for an order that cannot be verified.
        var lookup = await orders.LookupOrderAsync(request.OrderId, ct);
        if (lookup.Status == OrderLookupStatus.Unavailable)
        {
            return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The order could not be verified right now. Please try again.");
        }

        if (lookup.Order is not { } order)
        {
            return ChargeOutcome.Error(StatusCodes.Status404NotFound, "Order was not found.");
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "This order was cancelled.");
        }

        if (order.Status is not (OrderStatus.Created or OrderStatus.AwaitingPayment)
            || (await payments.FindAsync(p => p.OrderId == order.Id && p.Status == PaymentStatus.Captured, ct)).Count > 0)
        {
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "This order has already been paid.");
        }

        if (request.Amount != order.Total)
        {
            return ChargeOutcome.Error(StatusCodes.Status400BadRequest, $"The payment amount must equal the order total of {order.Total} {order.Currency}.");
        }

        if (!string.IsNullOrWhiteSpace(request.Currency) && !string.Equals(request.Currency, order.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return ChargeOutcome.Error(StatusCodes.Status400BadRequest, $"The payment currency must be {order.Currency}.");
        }

        var (giftCard, giftCardAmount, rejected) = await CheckGiftCardAsync(request, order, ct);
        if (rejected is not null)
        {
            return rejected;
        }

        var remainder = order.Total - giftCardAmount;
        if (method == PaymentMethod.GiftCard && (giftCard is null || remainder > 0))
        {
            return ChargeOutcome.Error(StatusCodes.Status400BadRequest, giftCard is null
                ? "A gift card code is required."
                : "The gift card does not cover this order. Choose another payment method for the rest.");
        }

        Shared.Models.Payment? giftPayment = null;
        if (giftCard is not null)
        {
            giftPayment = NewPayment(order, giftCardAmount, PaymentMethod.GiftCard);
            giftPayment.Status = PaymentStatus.Captured;
            giftPayment.MaskedInstrument = $"Gift card ****{giftCard.Last4}";
            giftPayment.Provider = GiftCardProvider;
            giftPayment.ProviderReference = giftCard.Id;
        }

        var providerPaymentId = Guid.NewGuid().ToString("N");
        var replay = request.CardNumber is null && request.CardHolder is null
            && request.Expiry is null && request.Cvv is null
            ? request with { Amount = remainder, Currency = order.Currency, GiftCardCode = null, GiftCardAmount = null,
                CardNumber = null, CardHolder = null, Expiry = null, Cvv = null }
            : null;
        var intended = new PaymentAttempt
        {
            Id = order.Id,
            Version = 1,
            GiftCardId = giftCard?.Id ?? string.Empty,
            GiftCardAmount = giftCardAmount,
            GiftPaymentId = giftPayment?.Id ?? string.Empty,
            ProviderPaymentId = providerPaymentId,
            RequiresProvider = giftPayment is null || remainder > 0,
            Subscription = order.SubscriptionId.Length > 0,
            OrderUserId = order.UserId,
            ProviderName = provider.Name,
            OrderTotal = order.Total,
            OrderCurrency = order.Currency,
            InputUserId = request.UserId,
            InputMethod = method.ToString(),
            GiftPayment = giftPayment,
            ReplayRequest = replay
        };

        if (existing is null)
        {
            if (!await attempts.TryCreateAsync(intended, ct))
            {
                var winner = await attempts.GetAsync(order.Id, ct);
                if (winner is null || winner.Version != 1 || !MatchesAttempt(winner, request))
                    return ChargeOutcome.Error(StatusCodes.Status409Conflict, "A different payment attempt already exists for this order.");
                return await RunAttemptAsync(order.Id, winner.AttemptId, null, ct);
            }
        }
        else
        {
            intended.Revision = existing.Revision + 1;
            var revision = existing.Revision;
            var now = DateTime.UtcNow;
            if (!await attempts.TryReplaceAsync(a => a.Id == order.Id && a.Revision == revision
                && a.State == "Declined" && a.EventPublished && !a.Subscription
                && (a.Owner == "" || a.LeaseUntil <= now), intended, ct))
            {
                return ChargeOutcome.Error(StatusCodes.Status409Conflict, "A payment attempt is already in progress.");
            }
        }

        return await RunAttemptAsync(order.Id, intended.AttemptId,
            request with { Amount = remainder, Currency = order.Currency, GiftCardCode = null, GiftCardAmount = null }, ct);
    }

    internal async Task<ChargeOutcome> RunAttemptAsync(string id, string expectedAttemptId, PaymentRequest? initialRequest, CancellationToken ct)
    {
        var current = await attempts.GetAsync(id, ct);
        if (current is null)
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "The payment attempt is no longer available.");
        if (current.Version != 1)
            return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "A previous payment attempt requires reconciliation.");
        if (current.AttemptId != expectedAttemptId)
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "The payment attempt has changed.");
        if (current.Owner.Length > 0 && current.LeaseUntil > DateTime.UtcNow)
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "A payment attempt is already in progress.");

        var owner = Guid.NewGuid().ToString("N");
        var claimed = current.Copy();
        claimed.Owner = owner;
        claimed.LeaseUntil = DateTime.UtcNow.AddMinutes(2);
        claimed.Revision++;
        var revision = current.Revision;
        if (!await attempts.TryReplaceAsync(a => a.Id == id && a.Revision == revision, claimed, ct))
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "A payment attempt is already in progress.");

        try
        {
            return await ProcessAttemptAsync(claimed, initialRequest);
        }
        finally
        {
            var latest = await attempts.GetAsync(id, CancellationToken.None);
            if (latest?.Owner == owner)
            {
                var released = latest.Copy();
                released.Owner = "";
                released.LeaseUntil = default;
                released.Revision++;
                var lastRevision = latest.Revision;
                await attempts.TryReplaceAsync(a => a.Id == id && a.Revision == lastRevision && a.Owner == owner,
                    released, CancellationToken.None);
            }
        }
    }

    private async Task<ChargeOutcome> ProcessAttemptAsync(PaymentAttempt attempt, PaymentRequest? initialRequest)
    {
        var ct = CancellationToken.None;
        var gift = attempt.GiftPayment;
        var request = attempt.ReplayRequest ?? initialRequest;
        if (attempt.State == "Compensated")
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "This order was cancelled.");
        if (attempt.State == "Declined" && attempt.ProviderPayment is null)
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "The gift card balance changed and no longer covers this amount.");
        if (attempt.State == "Pending" && attempt.RequiresProvider && attempt.ProviderName != provider.Name)
            return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The original payment provider is unavailable for reconciliation.");
        if (attempt.State == "Pending" && !attempt.AuthorizationStarted)
        {
            var rejected = await VerifyBeforeAuthorizationAsync(attempt);
            if (rejected is not null) return rejected;
        }
        if (attempt.State == "Pending" && attempt.RequiresProvider && request is null)
            return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The original payment requires manual reconciliation.");
        // Stripe may prune idempotency keys after 24 hours; old unknown authorizations
        // must be reconciled manually rather than risk a second charge.
        if (attempt.State == "Pending" && attempt.AuthorizationStarted && provider.Name == "stripe"
            && (attempt.AuthorizationStartedAt == default
                || DateTime.UtcNow - attempt.AuthorizationStartedAt >= TimeSpan.FromHours(23)))
            return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The provider authorization requires manual reconciliation.");
        if (gift is not null && !attempt.GiftCardDebited)
        {
            await EnsureOwnedAsync(attempt);
            if (!await giftCards.RedeemAsync(attempt.GiftCardId, attempt.GiftCardAmount, attempt.Id, gift.Id, ct))
            {
                var failed = attempt.Copy();
                failed.State = "Declined";
                failed.EventPublished = true;
                await SaveAsync(attempt, failed);
                return ChargeOutcome.Error(StatusCodes.Status409Conflict, "The gift card balance changed and no longer covers this amount.");
            }

            var debited = attempt.Copy();
            debited.GiftCardDebited = true;
            attempt = await SaveAsync(attempt, debited);
        }
        if (attempt.State == "Pending" && !attempt.AuthorizationStarted && gift is not null)
        {
            var rejected = await VerifyBeforeAuthorizationAsync(attempt);
            if (rejected is not null) return rejected;
        }

        // A missing replay request means raw card details were supplied. Never persist them or retry
        // an interrupted authorization without a provider-supported, durable instrument token.
        if (attempt.ProviderPayment is null && attempt.State == "Pending" && attempt.RequiresProvider)
        {
            if (request is null || (attempt.AuthorizationStarted && attempt.ReplayRequest is null))
                return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The original payment requires manual reconciliation.");
            if (attempt.AuthorizationStarted && provider.Name is not ("stripe" or "simulated"))
                return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The provider authorization requires manual reconciliation.");
            var started = attempt.Copy();
            if (!started.AuthorizationStarted)
                started.AuthorizationStartedAt = DateTime.UtcNow;
            started.AuthorizationStarted = true;
            attempt = await SaveAsync(attempt, started);
            await EnsureOwnedAsync(attempt);
            if (provider.Name == "stripe" && DateTime.UtcNow - attempt.AuthorizationStartedAt >= TimeSpan.FromHours(23))
                return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The provider authorization requires manual reconciliation.");
            var result = await provider.AuthorizeAsync(request with { IdempotencyKey = attempt.ProviderPaymentId },
                Enum.Parse<PaymentMethod>(request.Method, true), ct);
            var payment = new Shared.Models.Payment
            {
                Id = attempt.ProviderPaymentId, OrderId = attempt.Id, UserId = attempt.OrderUserId,
                Amount = request.Amount, Currency = request.Currency!, Method = Enum.Parse<PaymentMethod>(request.Method, true),
                MaskedInstrument = result.MaskedInstrument,
                Status = result.Approved ? PaymentStatus.Captured : PaymentStatus.Failed,
                FailureReason = result.FailureReason, Provider = provider.Name, ProviderReference = result.ProviderReference
            };
            var resolved = attempt.Copy();
            resolved.ProviderPayment = payment;
            resolved.State = result.Approved ? "Succeeded" : "Declined";
            attempt = await SaveAsync(attempt, resolved);
        }
        else if (attempt.State == "Pending" && !attempt.RequiresProvider)
        {
            var succeeded = attempt.Copy();
            succeeded.State = "Succeeded";
            attempt = await SaveAsync(attempt, succeeded);
        }

        if (attempt.State == "Pending")
            return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The original payment requires manual reconciliation.");

        if (attempt.State == "Declined" && gift is not null && attempt.GiftCardDebited)
        {
            await EnsureOwnedAsync(attempt);
            if (!await giftCards.GiveBackAsync(attempt.GiftCardId, GiftCardEntryKind.Reversed, gift.Amount, attempt.Id, gift.Id, ct))
                throw new InvalidOperationException("The gift card reversal could not be completed.");
        }
        if (attempt.State == "Succeeded" && gift is not null && !attempt.GiftPaymentRecorded)
        {
            await EnsureOwnedAsync(attempt);
            await RecordAsync(gift);
            var recorded = attempt.Copy();
            recorded.GiftPaymentRecorded = true;
            attempt = await SaveAsync(attempt, recorded);
        }
        if (attempt.ProviderPayment is { } providerPayment && !attempt.ProviderPaymentRecorded)
        {
            await EnsureOwnedAsync(attempt);
            await RecordAsync(providerPayment);
            var recorded = attempt.Copy();
            recorded.ProviderPaymentRecorded = true;
            attempt = await SaveAsync(attempt, recorded);
        }

        var completed = attempt.ProviderPayment ?? gift!;
        if (attempt.State == "Succeeded" && gift is not null
            && (await payments.GetAsync(gift.Id, ct)) is { Status: not PaymentStatus.Captured })
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "A payment instrument is no longer captured.");
        var stored = await payments.GetAsync(completed.Id, ct);
        if (stored is not null && stored.Status != completed.Status)
            return new ChargeOutcome(StatusCodes.Status409Conflict, stored);
        // Repeated delivery uses the same payment id; consumers must tolerate duplicate events.
        await EnsureOwnedAsync(attempt);
        await publisher.PublishAsync(Topics.PaymentsCompleted, attempt.Id, completed, ct);
        if (!attempt.EventPublished)
        {
            var published = attempt.Copy();
            published.EventPublished = true;
            attempt = await SaveAsync(attempt, published);
        }
        return new ChargeOutcome(completed.Status == PaymentStatus.Failed
            ? StatusCodes.Status400BadRequest : StatusCodes.Status201Created, completed);
    }

    private static bool MatchesAttempt(PaymentAttempt attempt, PaymentRequest request)
    {
        if (attempt.OrderTotal != request.Amount || attempt.InputUserId != request.UserId
            || !string.Equals(attempt.InputMethod, request.Method, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(request.Currency)
                && !string.Equals(attempt.OrderCurrency, request.Currency, StringComparison.OrdinalIgnoreCase))
            || attempt.GiftCardId != (string.IsNullOrWhiteSpace(request.GiftCardCode) ? "" : GiftCardLedger.IdFor(request.GiftCardCode))
            || (request.GiftCardAmount is not null && request.GiftCardAmount != attempt.GiftCardAmount))
            return false;
        if (!attempt.RequiresProvider)
            return true;
        var replay = attempt.ReplayRequest;
        return replay is not null && request.CardNumber is null && request.CardHolder is null
            && request.Expiry is null && request.Cvv is null
            && replay.PaymentMethodToken == request.PaymentMethodToken
            && replay.PaymentCustomerId == request.PaymentCustomerId;
    }

    private async Task<ChargeOutcome?> VerifyBeforeAuthorizationAsync(PaymentAttempt attempt)
    {
        var ct = CancellationToken.None;
        var lookup = await orders.LookupOrderAsync(attempt.Id, ct);
        if (lookup.Status != OrderLookupStatus.Found)
            return ChargeOutcome.Error(StatusCodes.Status503ServiceUnavailable, "The order could not be verified right now.");
        if (lookup.Order!.Status is OrderStatus.Created or OrderStatus.AwaitingPayment)
            return null;

        var gift = attempt.GiftPayment;
        await EnsureOwnedAsync(attempt);
        if (gift is not null
            && await giftCards.RedeemAsync(attempt.GiftCardId, attempt.GiftCardAmount, attempt.Id, gift.Id, ct)
            && !await giftCards.GiveBackAsync(attempt.GiftCardId, GiftCardEntryKind.Reversed, gift.Amount, attempt.Id, gift.Id, ct))
            throw new InvalidOperationException("The gift card reversal could not be completed.");
        var compensated = attempt.Copy();
        compensated.State = "Compensated";
        compensated.EventPublished = true;
        await SaveAsync(attempt, compensated);
        return ChargeOutcome.Error(StatusCodes.Status409Conflict, "This order cannot be charged.");
    }

    private async Task EnsureOwnedAsync(PaymentAttempt attempt)
    {
        var current = await attempts.GetAsync(attempt.Id, CancellationToken.None);
        if (current is null || current.Revision != attempt.Revision || current.Owner != attempt.Owner
            || current.LeaseUntil <= DateTime.UtcNow)
            throw new InvalidOperationException("The payment attempt lease was lost.");
    }

    private async Task RecordAsync(Shared.Models.Payment payment)
    {
        // Never overwrite a record already refunded by cancellation.
        await payments.TryCreateAsync(new Shared.Models.Payment
        {
            Id = payment.Id, OrderId = payment.OrderId, UserId = payment.UserId,
            Amount = payment.Amount, Currency = payment.Currency, Status = payment.Status,
            Method = payment.Method, MaskedInstrument = payment.MaskedInstrument,
            FailureReason = payment.FailureReason, Provider = payment.Provider,
            ProviderReference = payment.ProviderReference, CreatedAt = payment.CreatedAt
        }, CancellationToken.None);
    }

    private async Task<PaymentAttempt> SaveAsync(PaymentAttempt current, PaymentAttempt next)
    {
        next.Revision = current.Revision + 1;
        var revision = current.Revision;
        var owner = current.Owner;
        if (!await attempts.TryReplaceAsync(a => a.Id == current.Id && a.Revision == revision && a.Owner == owner,
            next, CancellationToken.None))
            throw new InvalidOperationException("The payment attempt lease was lost.");
        return next;
    }

    private async Task<(GiftCard? Card, decimal Amount, ChargeOutcome? Rejected)> CheckGiftCardAsync(PaymentRequest request, Order order, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.GiftCardCode))
        {
            return (null, 0, null);
        }

        var card = await giftCards.FindAsync(request.GiftCardCode, ct);
        if (card is null)
        {
            return (null, 0, ChargeOutcome.Error(StatusCodes.Status404NotFound, "Gift card was not found."));
        }

        if (!string.Equals(card.Currency, order.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return (null, 0, ChargeOutcome.Error(
                StatusCodes.Status400BadRequest, $"This gift card can only pay for orders in {card.Currency}."));
        }

        var amount = request.GiftCardAmount ?? Math.Min(card.Balance, order.Total);
        if (card.Balance <= 0 || amount > card.Balance)
        {
            return (null, 0, ChargeOutcome.Error(StatusCodes.Status409Conflict, $"The gift card balance is {card.Balance} {card.Currency}."));
        }

        return amount <= 0 || amount > order.Total || !GiftCardRules.IsPayable(amount, order.Currency)
            ? (null, 0, ChargeOutcome.Error(
                StatusCodes.Status400BadRequest, "The gift card amount must be more than zero and at most the order total."))
            : (card, amount, null);
    }

    private static Shared.Models.Payment NewPayment(Order order, decimal amount, PaymentMethod method) => new()
    {
        OrderId = order.Id,
        UserId = order.UserId,
        Amount = amount,
        Currency = order.Currency,
        Method = method
    };

}

/// <summary>What the order service asks to be charged for a subscription order.</summary>
public record SubscriptionPaymentDue(
    string OrderId,
    string UserId,
    decimal Amount,
    string Currency,
    string Method,
    string? PaymentMethodToken,
    string? PaymentCustomerId)
{
    // Keeps the payment token out of logs.
    public override string ToString() => $"{nameof(SubscriptionPaymentDue)} {OrderId}";
}

/// <summary>
/// Charges subscription orders without the shopper present. The order service repeats the event until the
/// order is paid or cancelled; an order is only ever charged once.
/// </summary>
public class SubscriptionPaymentConsumer : EventConsumerBackgroundService
{
    private readonly ILogger<SubscriptionPaymentConsumer> _logger;

    public SubscriptionPaymentConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<SubscriptionPaymentConsumer> logger)
        : base(subscriber, serviceProvider, logger)
    {
        _logger = logger;
    }

    protected override string Topic => Topics.SubscriptionPaymentDue;

    protected override string ConsumerGroup => "payment-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        if (envelope.As<SubscriptionPaymentDue>() is not { } due)
        {
            return;
        }

        var request = new PaymentRequest(due.OrderId, due.UserId, due.Amount, due.Currency, due.Method, null, null, null, null, due.PaymentMethodToken)
        {
            PaymentCustomerId = due.PaymentCustomerId
        };
        var outcome = await scopedServices.GetRequiredService<OrderPayments>().ChargeAsync(request, ct);
        if (outcome.StatusCode != StatusCodes.Status201Created)
        {
            _logger.LogWarning(
                "Subscription order {OrderId} was not charged (status {StatusCode}).", LogSanitizer.Sanitize(due.OrderId), outcome.StatusCode);
        }
    }
}
