using Microsoft.AspNetCore.Mvc;
using Nakshatra.Recommendation.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNakshatraInfrastructure(builder.Configuration);
builder.Services.AddHttpClient<CatalogClient>();
builder.Services.AddHostedService<OrderStreamConsumer>();

var app = builder.Build();
app.UseNakshatraDefaults("recommendation-service");

// "Customers who bought this also purchased ..." – co-purchase counts first, then a
// same-category fallback so a cold graph still returns useful suggestions.
app.MapGet("/api/recommendations/also-purchased/{productId}", async (
    string productId,
    int? limit,
    IDocumentRepository<CoPurchaseGraph> repo,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    var take = Math.Clamp(limit ?? 4, 1, 20);
    var products = await catalog.GetProductsAsync(ct);
    var byId = products.ToDictionary(p => p.Id);

    var graph = await repo.GetAsync(productId, ct);
    var ranked = graph is null
        ? new List<Product>()
        : graph.Counts
            .OrderByDescending(kv => kv.Value)
            .Select(kv => byId.TryGetValue(kv.Key, out var product) ? product : null)
            .Where(p => p is not null)
            .Select(p => p!)
            .Take(take)
            .ToList();

    if (ranked.Count < take && byId.TryGetValue(productId, out var seed))
    {
        var fallback = products
            .Where(p => p.Id != productId && !ranked.Any(r => r.Id == p.Id))
            .OrderByDescending(p => p.Category == seed.Category)
            .ThenByDescending(p => p.Tags.Intersect(seed.Tags, StringComparer.OrdinalIgnoreCase).Count())
            .ThenBy(p => p.Name)
            .Take(take - ranked.Count);
        ranked.AddRange(fallback);
    }

    return Results.Ok(ranked);
});

// "Inspired by your browsing history": products bought together with the recently viewed ones (the most
// recent view counts most), then in-stock products sharing their categories or tags. Viewed products are
// never suggested back.
app.MapGet("/api/recommendations/for-you", async (
    [FromQuery] string[]? viewed,
    int? limit,
    IDocumentRepository<CoPurchaseGraph> repo,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    var take = Math.Clamp(limit ?? 8, 1, 20);
    var seeds = (viewed ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Take(MaxViewed).ToList();
    if (seeds.Count == 0)
    {
        return Results.Ok(Array.Empty<Product>());
    }

    var catalogProducts = await catalog.GetProductsAsync(ct);
    var products = catalogProducts.Where(p => p.Stock > 0).ToList();
    var byId = products.ToDictionary(p => p.Id);
    var scores = new Dictionary<string, double>();
    for (var i = 0; i < seeds.Count; i++)
    {
        var graph = await repo.GetAsync(seeds[i], ct);
        foreach (var (id, count) in graph?.Counts ?? [])
        {
            if (!seeds.Contains(id) && byId.ContainsKey(id))
            {
                scores[id] = scores.GetValueOrDefault(id) + count / (double)(i + 1);
            }
        }
    }

    var ranked = scores
        .OrderByDescending(kv => kv.Value)
        .ThenBy(kv => byId[kv.Key].Name, StringComparer.OrdinalIgnoreCase)
        .Select(kv => byId[kv.Key])
        .Take(take)
        .ToList();

    if (ranked.Count < take)
    {
        var viewedProducts = catalogProducts.Where(p => seeds.Contains(p.Id)).ToList();
        var categories = viewedProducts.Select(p => p.Category).Where(c => !string.IsNullOrWhiteSpace(c)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tags = viewedProducts.SelectMany(p => p.Tags).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ranked.AddRange(products
            .Where(p => !seeds.Contains(p.Id) && ranked.All(r => r.Id != p.Id))
            .Select(p => (Product: p, SameCategory: categories.Contains(p.Category), SharedTags: p.Tags.Count(tags.Contains)))
            .Where(c => c.SameCategory || c.SharedTags > 0)
            .OrderByDescending(c => c.SameCategory)
            .ThenByDescending(c => c.SharedTags)
            .ThenByDescending(c => c.Product.AverageRating)
            .ThenBy(c => c.Product.Name, StringComparer.OrdinalIgnoreCase)
            .Take(take - ranked.Count)
            .Select(c => c.Product));
    }

    return Results.Ok(ranked);
});

// Lets the cart service replay a basket so co-purchase data improves before checkout.
app.MapPost("/api/recommendations/basket", async (
    BasketSignal signal,
    IDocumentRepository<CoPurchaseGraph> repo,
    CancellationToken ct) =>
{
    var productIds = signal.ProductIds.Distinct().ToList();
    if (productIds.Count > 1)
    {
        await CoPurchaseUpdater.ApplyOrderAsync(repo, productIds, ct);
    }

    return Results.Accepted();
});

await SeedCoPurchaseAsync(app.Services);
app.Run();

// Bootstraps the graph with a few historical baskets so demo recommendations are meaningful.
static async Task SeedCoPurchaseAsync(IServiceProvider services)
{
    var repo = services.GetRequiredService<IDocumentRepository<CoPurchaseGraph>>();
    if ((await repo.ListAsync()).Count > 0)
    {
        return;
    }

    var historicalBaskets = new[]
    {
        new[] { "prod-headphones", "prod-case" },
        new[] { "prod-headphones", "prod-earbuds" },
        new[] { "prod-headphones", "prod-case", "prod-mug" },
        new[] { "prod-lamp", "prod-chair" },
        new[] { "prod-chair", "prod-mug" }
    };

    foreach (var basket in historicalBaskets)
    {
        await CoPurchaseUpdater.ApplyOrderAsync(repo, basket);
    }
}

public record BasketSignal(List<string> ProductIds);

public partial class Program
{
    /// <summary>Only the most recent views are considered, which also bounds the graph reads per request.</summary>
    private const int MaxViewed = 10;
}
