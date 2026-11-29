using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Catalog.Service;

/// <summary>
/// The in-memory store has no partial updates, so every change to a stored review (helpful votes, purchase
/// verification) edits a copy under one lock; otherwise one change could overwrite another. MongoDB uses
/// targeted updates instead.
/// </summary>
internal static class InMemoryReviewWrites
{
    private static readonly SemaphoreSlim Lock = new(1, 1);

    /// <summary>Stores the review when <paramref name="change"/> returns true; otherwise returns it unchanged.</summary>
    public static async Task<Review?> UpdateAsync(
        IDocumentRepository<Review> reviews, string reviewId, Func<Review, bool> change, CancellationToken ct)
    {
        await Lock.WaitAsync(ct);
        try
        {
            var current = await reviews.GetAsync(reviewId, ct);
            if (current is null) return null;
            var updated = Copy(current);
            return change(updated) ? await reviews.UpsertAsync(updated, ct) : current;
        }
        finally
        {
            Lock.Release();
        }
    }

    private static Review Copy(Review review) => new()
    {
        Id = review.Id,
        ProductId = review.ProductId,
        UserId = review.UserId,
        Title = review.Title,
        Body = review.Body,
        Rating = review.Rating,
        MediaIds = new List<string>(review.MediaIds),
        CreatedAt = review.CreatedAt,
        VerifiedPurchase = review.VerifiedPurchase,
        VerificationPending = review.VerificationPending,
        HelpfulVoterIds = new List<string>(review.HelpfulVoterIds),
        HelpfulCount = review.HelpfulCount
    };
}
