using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

/// <summary>Applies a status transition and streams the change to Kafka.</summary>
public static class OrderStatusUpdater
{
    public static async Task<Order> ApplyAsync(
        IDocumentRepository<Order> repo,
        IEventPublisher publisher,
        Order order,
        OrderStatus status,
        string note,
        CancellationToken ct = default)
    {
        if (order.Status != status)
        {
            order.Status = status;
            order.History.Add(new OrderStatusChange { Status = status, Note = note });
            await repo.UpsertAsync(order, ct);
            await publisher.PublishAsync(Topics.OrdersStatusChanged, order.Id, order, ct);
        }

        return order;
    }

    public static async Task<bool> ApplyPaymentStatusAsync(
        IDocumentRepository<Order> repo, IEventPublisher publisher, Order order,
        OrderStatus status, string note, CancellationToken ct = default)
    {
        var previousStatus = order.Status;
        if (previousStatus is not (OrderStatus.Created or OrderStatus.AwaitingPayment))
        {
            return false;
        }

        if (previousStatus == status)
        {
            return true;
        }

        var changed = OrderSnapshot.Copy(order);
        changed.Status = status;
        changed.History.Add(new OrderStatusChange { Status = status, Note = note });
        if (!await repo.TryReplaceAsync(o => o.Id == order.Id && o.Status == previousStatus, changed, ct))
        {
            return false;
        }

        await publisher.PublishAsync(Topics.OrdersStatusChanged, changed.Id, changed, ct);
        return true;
    }
}

/// <summary>
/// Moves an order to <see cref="OrderStatus.Paid"/> when the payment service reports a captured
/// payment on the <c>payments.completed</c> stream, and cancels it when the payment is refunded
/// (unless the refund is for a return, which is only noted in the order history).
/// </summary>
public class PaymentStreamConsumer : EventConsumerBackgroundService
{
    public PaymentStreamConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<PaymentStreamConsumer> logger)
        : base(subscriber, serviceProvider, logger)
    {
    }

    protected override string Topic => Topics.PaymentsCompleted;

    protected override string ConsumerGroup => "order-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        var payment = envelope.As<Payment>();
        if (payment is null)
        {
            return;
        }

        var repo = scopedServices.GetRequiredService<IDocumentRepository<Order>>();
        var cancellationWorkRepo = scopedServices.GetRequiredService<IDocumentRepository<OrderCancellationWork>>();
        var publisher = scopedServices.GetRequiredService<IEventPublisher>();
        var order = await repo.GetAsync(payment.OrderId, ct);
        if (order is null)
        {
            return;
        }

        if (payment.Status == PaymentStatus.Refunded)
        {
            // Returns are refunded by design; the refund must not turn a returned order into a cancelled one.
            if (OrderReturns.IsInReturn(order))
            {
                await OrderReturns.RecordRefundAsync(repo, order, payment.Id, ct);
                return;
            }

            var catalog = scopedServices.GetRequiredService<CatalogClient>();
            await OrderCancellation.CancelAsync(repo, cancellationWorkRepo, publisher, catalog, order, $"Payment {payment.Id} refunded.", ct);
            return;
        }

        // Late or duplicate payment events must not move an order backwards, e.g. a failed retry
        // arriving after a successful capture, or any payment event for a cancelled order.
        if (order.Status is not (OrderStatus.Created or OrderStatus.AwaitingPayment))
        {
            return;
        }

        // Nobody is there to retry a failed renewal, so it is cancelled and the subscription paused.
        var billing = scopedServices.GetRequiredService<SubscriptionBilling>();
        if (order.SubscriptionId.Length > 0 && payment.Status == PaymentStatus.Failed)
        {
            await billing.PaymentFailedAsync(order, payment.FailureReason, ct);
            return;
        }

        var (status, note) = payment.Status switch
        {
            PaymentStatus.Captured => (OrderStatus.Paid, $"Payment {payment.Id} captured."),
            PaymentStatus.Authorized => (OrderStatus.AwaitingPayment, $"Payment {payment.Id} authorized."),
            _ => (OrderStatus.AwaitingPayment, $"Payment {payment.Id} failed: {payment.FailureReason}")
        };

        var updated = await OrderStatusUpdater.ApplyPaymentStatusAsync(repo, publisher, order, status, note, ct);
        if (updated && order.SubscriptionId.Length > 0 && status == OrderStatus.Paid)
        {
            await billing.PaymentSucceededAsync(order, ct);
        }
    }

}
