using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Payment.Service;

/// <summary>Rechecks captured payments even if an order event arrived before the capture or was lost.</summary>
public class RefundOnLateCaptureConsumer(IServiceScopeFactory scopes, ILogger<RefundOnLateCaptureConsumer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                await ReconcileAsync(scope.ServiceProvider, logger, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not scan captured payments for cancelled orders.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public static async Task ReconcileAsync(IServiceProvider services, ILogger logger, CancellationToken ct = default)
    {
        var payments = services.GetRequiredService<IDocumentRepository<Shared.Models.Payment>>();
        var orders = services.GetRequiredService<OrderClient>();
        var publisher = services.GetRequiredService<IEventPublisher>();
        var provider = services.GetRequiredService<IPaymentProvider>();
        var giftCards = services.GetRequiredService<GiftCardLedger>();
        // Equality excludes legacy Mongo documents without the acknowledgement field.
        var captures = await payments.FindAsync(p => p.Status == PaymentStatus.Captured
            || (p.Status == PaymentStatus.Refunded && p.RefundEventPublished == false), ct);

        foreach (var payment in captures)
        {
            try
            {
                if (payment.Status == PaymentStatus.Refunded)
                {
                    await PaymentRefunds.PublishRefundAsync(payment, payments, publisher, ct);
                    continue;
                }
                var lookup = await orders.LookupOrderAsync(payment.OrderId, ct);
                if (lookup.Order is not { Status: OrderStatus.Cancelled or OrderStatus.Returned })
                {
                    continue;
                }

                var outcome = await PaymentRefunds.RefundAsync(payment, payments, publisher, provider, giftCards, ct);
                if (outcome.Status is not (RefundStatus.Refunded or RefundStatus.NotRefundable))
                {
                    logger.LogWarning("Payment {PaymentId} for order {OrderId} could not be refunded: {Reason}",
                        payment.Id, LogSanitizer.Sanitize(payment.OrderId), outcome.Error);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not reconcile payment {PaymentId} for order {OrderId}.",
                    payment.Id, LogSanitizer.Sanitize(payment.OrderId));
            }
        }
    }
}
