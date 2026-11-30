using MongoDB.Driver;
using Nakshatra.Shared;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Catalog.Service;

public sealed class HelpfulVotes(IDocumentRepository<Review> reviews, IServiceProvider services)
{
    private readonly IMongoDatabase? database = services.GetService<IMongoDatabase>();

    public async Task<Review?> RecordAsync(string productId, string reviewId, string userId, CancellationToken ct)
    {
        if (database is not null)
        {
            var collection = database.GetCollection<Review>(ServiceDefaults.CollectionNameFor(typeof(Review)));
            var filter = Builders<Review>.Filter;
            var updated = await collection.FindOneAndUpdateAsync(
                filter.Eq(r => r.Id, reviewId) &
                filter.Eq(r => r.ProductId, productId) &
                filter.Ne(r => r.UserId, userId) &
                filter.Not(filter.AnyEq(r => r.HelpfulVoterIds, userId)),
                Builders<Review>.Update.AddToSet(r => r.HelpfulVoterIds, userId).Inc(r => r.HelpfulCount, 1),
                new FindOneAndUpdateOptions<Review> { ReturnDocument = ReturnDocument.After },
                ct);
            return updated ?? await reviews.GetAsync(reviewId, ct);
        }

        return await InMemoryReviewWrites.UpdateAsync(reviews, reviewId, review =>
        {
            if (review.ProductId != productId || review.UserId == userId || review.HelpfulVoterIds.Contains(userId))
            {
                return false;
            }

            review.HelpfulVoterIds.Add(userId);
            review.HelpfulCount = review.HelpfulVoterIds.Count;
            return true;
        }, ct);
    }
}
