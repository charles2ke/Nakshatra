using Nakshatra.Shared;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Payment.Service;

public enum RefundStatus
{
    Refunded,
    NotRefundable,
    ProviderMismatch,
    ProviderFailed
}

public record RefundOutcome(RefundStatus Status, string Error = "");

/// <summary>Refund path shared by the refund endpoint and automatic refunds of cancelled orders.</summary>
public static class PaymentRefunds
{
    private static readonly SemaphoreSlim[] RefundLocks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static async Task<RefundOutcome> RefundAsync(
        Shared.Models.Payment payment,
        IDocumentRepository<Shared.Models.Payment> repo,
        IEventPublisher publisher,
        IPaymentProvider provider,
        GiftCardLedger giftCards,
        CancellationToken ct = default)
    {
        var gate = RefundLocks[(int)((uint)StringComparer.Ordinal.GetHashCode(payment.Id) % (uint)RefundLocks.Length)];
        await gate.WaitAsync(ct);
        Shared.Models.Payment? publishedPayment = null;
        RefundOutcome outcome;
        try
        {
            var current = await repo.GetAsync(payment.Id, ct);
            if (current is null)
            {
                return new RefundOutcome(RefundStatus.NotRefundable, "The payment no longer exists.");
            }

            outcome = await RefundCoreAsync(current, repo, provider, giftCards, ct);
            if (outcome.Status == RefundStatus.Refunded)
            {
                payment.Status = PaymentStatus.Refunded;
                current.Status = PaymentStatus.Refunded;
                publishedPayment = current;
            }
        }
        finally
        {
            gate.Release();
        }
        if (publishedPayment is not null)
        {
            await PublishRefundAsync(publishedPayment, repo, publisher, ct);
        }
        return outcome;
    }

    public static async Task PublishRefundAsync(
        Shared.Models.Payment payment, IDocumentRepository<Shared.Models.Payment> repo,
        IEventPublisher publisher, CancellationToken ct = default)
    {
        if (payment.Status != PaymentStatus.Refunded || payment.RefundEventPublished)
        {
            return;
        }
        await publisher.PublishAsync(Topics.PaymentsCompleted, payment.OrderId, payment, ct);
        var published = CopyRefund(payment);
        published.RefundEventPublished = true;
        await repo.TryReplaceAsync(p => p.Id == payment.Id && p.Status == PaymentStatus.Refunded
            && !p.RefundEventPublished, published, ct);
    }

    private static async Task<RefundOutcome> RefundCoreAsync(
        Shared.Models.Payment payment,
        IDocumentRepository<Shared.Models.Payment> repo,
        IPaymentProvider provider,
        GiftCardLedger giftCards,
        CancellationToken ct)
    {
        if (payment.Status != PaymentStatus.Captured)
        {
            return new RefundOutcome(RefundStatus.NotRefundable, "Only captured payments can be refunded.");
        }

        if (payment.Provider == OrderPayments.GiftCardProvider)
        {
            return await giftCards.GiveBackAsync(
                payment.ProviderReference, GiftCardEntryKind.Refunded, payment.Amount, payment.OrderId, payment.Id, ct)
                ? await CompleteAsync(payment, repo, ct)
                : new RefundOutcome(RefundStatus.ProviderFailed, "The gift card no longer exists.");
        }

        if (!string.IsNullOrWhiteSpace(payment.Provider) && !string.Equals(payment.Provider, provider.Name, StringComparison.OrdinalIgnoreCase))
        {
            return new RefundOutcome(
                RefundStatus.ProviderMismatch,
                $"This payment was processed by '{payment.Provider}', but the '{provider.Name}' provider is currently configured. Configure the original provider to process this refund.");
        }

        var refund = await provider.RefundAsync(payment, ct);
        if (!refund.Succeeded)
        {
            return new RefundOutcome(RefundStatus.ProviderFailed, refund.FailureReason);
        }

        return await CompleteAsync(payment, repo, ct);
    }

    private static async Task<RefundOutcome> CompleteAsync(
        Shared.Models.Payment payment, IDocumentRepository<Shared.Models.Payment> repo, CancellationToken ct)
    {
        var refunded = CopyRefund(payment);
        if (!await repo.TryReplaceAsync(p => p.Id == payment.Id && p.Status == PaymentStatus.Captured, refunded, ct)
            && (await repo.GetAsync(payment.Id, ct))?.Status != PaymentStatus.Refunded)
        {
            throw new InvalidOperationException($"Refunded payment '{payment.Id}' could not be recorded.");
        }
        return new RefundOutcome(RefundStatus.Refunded);
    }

    private static Shared.Models.Payment CopyRefund(Shared.Models.Payment payment) => new()
    {
        Id = payment.Id, OrderId = payment.OrderId, UserId = payment.UserId,
        Amount = payment.Amount, Currency = payment.Currency, Status = PaymentStatus.Refunded,
        Method = payment.Method, MaskedInstrument = payment.MaskedInstrument,
        FailureReason = payment.FailureReason, Provider = payment.Provider,
        ProviderReference = payment.ProviderReference, CreatedAt = payment.CreatedAt
    };
}

/// <summary>
/// Refunds captured payments automatically when an order is cancelled or a return is completed on
/// <c>orders.status-changed</c>. Refunds that cannot be processed automatically are logged for manual follow-up.
/// </summary>
public class RefundOnCancellationConsumer : EventConsumerBackgroundService
{
    private readonly ILogger<RefundOnCancellationConsumer> _logger;

    public RefundOnCancellationConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<RefundOnCancellationConsumer> logger)
        : base(subscriber, serviceProvider, logger)
    {
        _logger = logger;
    }

    protected override string Topic => Topics.OrdersStatusChanged;

    protected override string ConsumerGroup => "payment-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        var order = envelope.As<Order>();
        if (order is not { Status: OrderStatus.Cancelled or OrderStatus.Returned })
        {
            return;
        }

        var repo = scopedServices.GetRequiredService<IDocumentRepository<Shared.Models.Payment>>();
        var publisher = scopedServices.GetRequiredService<IEventPublisher>();
        var provider = scopedServices.GetRequiredService<IPaymentProvider>();
        var giftCards = scopedServices.GetRequiredService<GiftCardLedger>();

        foreach (var payment in await repo.FindAsync(p => p.OrderId == order.Id && p.Status == PaymentStatus.Captured, ct))
        {
            var outcome = await PaymentRefunds.RefundAsync(payment, repo, publisher, provider, giftCards, ct);
            if (outcome.Status != RefundStatus.Refunded)
            {
                _logger.LogWarning(
                    "Payment {PaymentId} for {Status} order {OrderId} was not refunded automatically: {Reason}",
                    payment.Id, order.Status, LogSanitizer.Sanitize(order.Id), outcome.Error);
            }
        }
    }
}
