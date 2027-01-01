using Nakshatra.Shared.Http;
using Nakshatra.Shared;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Payment.Service;

/// <summary>Retries durable payment work independently of event-handler redelivery.</summary>
public sealed class PaymentAttemptRecoveryService(
    IServiceScopeFactory scopes, ILogger<PaymentAttemptRecoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var services = scope.ServiceProvider;
                var repository = services.GetRequiredService<IDocumentRepository<PaymentAttempt>>();
                var payments = services.GetRequiredService<OrderPayments>();
                var orders = services.GetRequiredService<OrderClient>();
                foreach (var attempt in await repository.ListAsync(stoppingToken))
                {
                    if (attempt.Version != 1 || (attempt.Owner.Length > 0 && attempt.LeaseUntil > DateTime.UtcNow))
                        continue;
                    if (attempt.State == "Pending" && attempt.RequiresProvider && attempt.ReplayRequest is null
                        && (attempt.AuthorizationStarted || attempt.CreatedAt > DateTime.UtcNow.AddMinutes(-2)))
                        continue;
                    if (attempt.EventPublished)
                    {
                        if (attempt.State == "Declined" && !attempt.Subscription)
                            continue;
                        var lookup = await orders.LookupOrderAsync(attempt.Id, stoppingToken);
                        if (lookup.Order is null || lookup.Order.Status is not (OrderStatus.Created or OrderStatus.AwaitingPayment))
                            continue;
                    }

                    try
                    {
                        await payments.RunAttemptAsync(attempt.Id, attempt.AttemptId, null, stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Payment attempt recovery failed for order {OrderId}.", LogSanitizer.Sanitize(attempt.Id));
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Payment attempt recovery scan failed.");
            }
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }
}
