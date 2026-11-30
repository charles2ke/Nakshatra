using MongoDB.Driver;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Catalog.Service;

/// <summary>
/// Finishes the Verified Purchase check for reviews posted while the order service could not be reached,
/// so an outage delays the badge instead of denying it.
/// </summary>
public sealed class ReviewVerifier(IDocumentRepository<Review> reviews, IServiceScopeFactory scopes, IServiceProvider services)
{
    private readonly IMongoDatabase? database = reviews is MongoDocumentRepository<Review> ? services.GetService<IMongoDatabase>() : null;

    public async Task ProcessAsync(CancellationToken ct)
    {
        var pending = await reviews.FindAsync(r => r.VerificationPending, ct);
        if (pending.Count == 0) return;

        // Typed HTTP clients are transient, so resolve one per pass instead of holding it in this singleton.
        using var scope = scopes.CreateScope();
        var orders = scope.ServiceProvider.GetRequiredService<OrderClient>();
        foreach (var review in pending)
        {
            var verified = await CatalogRules.IsVerifiedPurchaseAsync(orders, review.UserId, review.ProductId, ct);
            if (verified is null) break;
            await CompleteAsync(review.Id, verified.Value, ct);
        }
    }

    // Only the verification fields change, so a helpful vote recorded meanwhile is kept.
    private async Task CompleteAsync(string reviewId, bool verified, CancellationToken ct)
    {
        if (database is not null)
        {
            await database.GetCollection<Review>(ServiceDefaults.CollectionNameFor(typeof(Review))).UpdateOneAsync(
                r => r.Id == reviewId && r.VerificationPending,
                Builders<Review>.Update.Set(r => r.VerifiedPurchase, verified).Set(r => r.VerificationPending, false),
                cancellationToken: ct);
            return;
        }

        await InMemoryReviewWrites.UpdateAsync(reviews, reviewId, review =>
        {
            if (!review.VerificationPending) return false;
            review.VerifiedPurchase = verified;
            review.VerificationPending = false;
            return true;
        }, ct);
    }
}

public sealed class ReviewVerificationRetryService(ReviewVerifier verifier, ILogger<ReviewVerificationRetryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try { await verifier.ProcessAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Could not finish pending Verified Purchase checks."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
