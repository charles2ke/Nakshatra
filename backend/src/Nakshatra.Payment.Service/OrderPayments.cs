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

        var providerPaymentId = $"provider-{order.Id}";
        var intended = new PaymentAttempt
        {
            Id = order.Id,
            GiftCardId = giftCard?.Id ?? string.Empty,
            GiftCardAmount = giftCardAmount,
            GiftPaymentId = giftPayment?.Id ?? string.Empty,
            ProviderPaymentId = providerPaymentId
        };

        var attempt = await attempts.GetAsync(order.Id, ct);
        if (attempt is null)
        {
            if (!await attempts.TryCreateAsync(intended, ct))
            {
                attempt = await attempts.GetAsync(order.Id, ct);
            }
            else
            {
                attempt = intended;
            }
        }
        if (attempt is null
            || attempt.GiftCardId != intended.GiftCardId
            || attempt.GiftCardAmount != intended.GiftCardAmount)
        {
            return ChargeOutcome.Error(StatusCodes.Status409Conflict, "This order already has a payment attempt in progress or has been paid.");
        }
        if (giftPayment is not null && attempt.GiftPaymentId.Length > 0)
        {
            giftPayment.Id = attempt.GiftPaymentId;
        }

        // The gift card goes first: it can always be given back, while a card charge would need a refund.
        if (giftPayment is not null)
        {
            if (!attempt.GiftCardDebited)
            {
                if (!await giftCards.RedeemAsync(giftCard!.Id, giftCardAmount, order.Id, giftPayment.Id, CancellationToken.None))
                {
                    await attempts.DeleteAsync(order.Id, CancellationToken.None);
                    return ChargeOutcome.Error(StatusCodes.Status409Conflict, "The gift card balance changed and no longer covers this amount.");
                }
                attempt.GiftCardDebited = true;
                await attempts.UpsertAsync(attempt, CancellationToken.None);
            }
        }

        Shared.Models.Payment? payment = null;
        if (giftPayment is null || remainder > 0)
        {
            GatewayResult result;
            try
            {
                result = await provider.AuthorizeAsync(
                    request with { Amount = remainder, Currency = order.Currency, GiftCardCode = null, GiftCardAmount = null }, method, ct);
            }
            catch
            {
                await ReverseAsync(giftPayment);
                throw;
            }

            payment = NewPayment(order, remainder, method);
            payment.Id = attempt.ProviderPaymentId;
            payment.MaskedInstrument = result.MaskedInstrument;
            payment.Status = result.Approved ? PaymentStatus.Captured : PaymentStatus.Failed;
            payment.FailureReason = result.FailureReason;
            payment.Provider = provider.Name;
            payment.ProviderReference = result.ProviderReference;
            if (!result.Approved)
            {
                await ReverseAsync(giftPayment);
                giftPayment = null;
            }
        }

        // Money has moved, so the shopper going away must not stop it from being recorded.
        if (giftPayment is not null)
        {
            if (!attempt.GiftPaymentRecorded)
            {
                await payments.UpsertAsync(giftPayment, CancellationToken.None);
                attempt.GiftPaymentRecorded = true;
                await attempts.UpsertAsync(attempt, CancellationToken.None);
            }
        }

        if (payment is not null)
        {
            if (!attempt.ProviderPaymentRecorded)
            {
                await payments.UpsertAsync(payment, CancellationToken.None);
                attempt.ProviderPaymentRecorded = true;
                await attempts.UpsertAsync(attempt, CancellationToken.None);
            }
        }

        // One event per order, even when two instruments paid for it.
        var completed = payment ?? giftPayment!;
        await publisher.PublishAsync(Topics.PaymentsCompleted, order.Id, completed, CancellationToken.None);
        if (completed.Status == PaymentStatus.Failed)
        {
            await attempts.DeleteAsync(order.Id, CancellationToken.None);
            return new ChargeOutcome(StatusCodes.Status400BadRequest, completed);
        }

        return new ChargeOutcome(StatusCodes.Status201Created, completed);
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

    private async Task ReverseAsync(Shared.Models.Payment? giftPayment)
    {
        if (giftPayment is not null)
        {
            await giftCards.GiveBackAsync(
                giftPayment.ProviderReference, GiftCardEntryKind.Reversed, giftPayment.Amount, giftPayment.OrderId, giftPayment.Id, CancellationToken.None);
        }
    }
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
