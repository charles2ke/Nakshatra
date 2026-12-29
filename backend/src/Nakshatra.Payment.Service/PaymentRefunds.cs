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
    public static async Task<RefundOutcome> RefundAsync(
        Shared.Models.Payment payment,
        IDocumentRepository<Shared.Models.Payment> repo,
        IEventPublisher publisher,
        IPaymentProvider provider,
        GiftCardLedger giftCards,
        CancellationToken ct = default)
    {
        if (payment.Status != PaymentStatus.Captured)
        {
            return new RefundOutcome(RefundStatus.NotRefundable, "Only captured payments can be refunded.");
        }

        if (payment.Provider == OrderPayments.GiftCardProvider)
        {
            return await giftCards.GiveBackAsync(
                payment.ProviderReference, GiftCardEntryKind.Refunded, payment.Amount, payment.OrderId, payment.Id, ct)
                ? await CompleteAsync(payment, repo, publisher, ct)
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

        return await CompleteAsync(payment, repo, publisher, ct);
    }

    private static async Task<RefundOutcome> CompleteAsync(
        Shared.Models.Payment payment, IDocumentRepository<Shared.Models.Payment> repo, IEventPublisher publisher, CancellationToken ct)
    {
        payment.Status = PaymentStatus.Refunded;
        await repo.UpsertAsync(payment, ct);
        await publisher.PublishAsync(Topics.PaymentsCompleted, payment.OrderId, payment, ct);
        return new RefundOutcome(RefundStatus.Refunded);
    }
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
