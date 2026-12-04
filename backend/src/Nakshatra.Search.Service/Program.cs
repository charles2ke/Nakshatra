using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Models;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNakshatraInfrastructure(builder.Configuration);
builder.Services.AddHttpClient<CatalogClient>();

var app = builder.Build();
app.UseNakshatraDefaults("search-service");

// Full text-ish product search over name, description, category and tags, with storefront filters
// (rating, availability, deals) and sort orders.
app.MapGet("/api/search", async (
    string? q,
    string? category,
    decimal? minPrice,
    decimal? maxPrice,
    double? minRating,
    bool? inStock,
    bool? deals,
    string? sort,
    int? page,
    int? pageSize,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    var sortOrder = string.IsNullOrWhiteSpace(sort) ? "relevance" : sort.Trim().ToLowerInvariant();
    if (!SortOrders.Contains(sortOrder))
    {
        return Results.BadRequest(new { error = $"Unknown sort '{sort}'. Use one of: {string.Join(", ", SortOrders)}." });
    }

    if (minRating is < 0 or > 5)
    {
        return Results.BadRequest(new { error = "minRating must be between 0 and 5." });
    }

    var currentPage = Math.Max(page ?? 1, 1);
    var size = Math.Clamp(pageSize ?? 12, 1, 100);

    var products = await catalog.GetProductsAsync(ct);
    var filters = new SearchFilters(q, category, minPrice, maxPrice, minRating, inStock == true, deals == true);
    var matches = Sort(products.Where(p => Filter(p, filters)), q, sortOrder).ToList();

    return Results.Ok(new
    {
        items = matches.Skip((currentPage - 1) * size).Take(size).ToList(),
        total = matches.Count,
        page = currentPage,
        pageSize = size,
        sort = sortOrder,
        facets = Facets(products, filters)
    });
});

// Type-ahead suggestions for the search box.
app.MapGet("/api/search/suggest", async (string? q, CatalogClient catalog, CancellationToken ct) =>
{
    var products = await catalog.GetProductsAsync(ct);
    if (string.IsNullOrWhiteSpace(q))
    {
        return Results.Ok(products.Select(p => p.Name).Take(5).ToList());
    }

    var suggestions = products
        .SelectMany(p => new[] { p.Name, p.Category }.Concat(p.Tags))
        .Where(term => !string.IsNullOrWhiteSpace(term) && term.Contains(q, StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(8)
        .ToList();

    return Results.Ok(suggestions);
});

app.Run();

static bool Filter(Product p, SearchFilters f)
    => Matches(p, f.Q, f.Category, f.MinPrice, f.MaxPrice)
       && (f.MinRating is null || p.AverageRating >= f.MinRating)
       && (!f.InStock || p.Stock > 0)
       && (!f.Deals || p.IsOnDeal());

// Each facet counts the products that match every other active filter, so a shopper sees what choosing
// another value would return instead of only the value already chosen.
static SearchFacets Facets(IReadOnlyList<Product> products, SearchFilters filters)
{
    List<Product> Matching(SearchFilters others) => products.Where(p => Filter(p, others)).ToList();

    var categories = Matching(filters with { Category = null })
        .Where(p => !string.IsNullOrWhiteSpace(p.Category))
        .GroupBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
        .Select(g => new FacetValue<string>(g.Key, g.Count()))
        .OrderByDescending(f => f.Count)
        .ThenBy(f => f.Value, StringComparer.OrdinalIgnoreCase)
        .ToList();
    var rated = Matching(filters with { MinRating = null });

    return new SearchFacets(
        categories,
        RatingFacets.Select(stars => new FacetValue<int>(stars, rated.Count(p => p.AverageRating >= stars))).ToList(),
        Matching(filters with { InStock = false }).Count(p => p.Stock > 0),
        Matching(filters with { Deals = false }).Count(p => p.IsOnDeal()));
}

static IEnumerable<Product> Sort(IEnumerable<Product> products, string? q, string sortOrder) => sortOrder switch
{
    "price-asc" => products.OrderBy(p => p.Price).ThenBy(p => p.Name),
    "price-desc" => products.OrderByDescending(p => p.Price).ThenBy(p => p.Name),
    "rating" => products.OrderByDescending(p => p.AverageRating).ThenByDescending(p => p.ReviewCount).ThenBy(p => p.Name),
    "newest" => products.OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Name),
    _ => products.OrderByDescending(p => Score(p, q)).ThenBy(p => p.Name)
};

static bool Matches(Product product, string? q, string? category, decimal? minPrice, decimal? maxPrice)
{
    if (!string.IsNullOrWhiteSpace(category) && !string.Equals(product.Category, category, StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    if (minPrice is not null && product.Price < minPrice)
    {
        return false;
    }

    if (maxPrice is not null && product.Price > maxPrice)
    {
        return false;
    }

    return string.IsNullOrWhiteSpace(q) || Score(product, q) > 0;
}

static int Score(Product product, string? q)
{
    if (string.IsNullOrWhiteSpace(q))
    {
        return 0;
    }

    var terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var score = 0;
    foreach (var term in terms)
    {
        if (product.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            score += 5;
        }

        if (product.Tags.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase)))
        {
            score += 3;
        }

        if (product.Category.Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            score += 2;
        }

        if (product.Description.Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            score += 1;
        }
    }

    return score;
}

public partial class Program
{
    private static readonly string[] SortOrders = ["relevance", "price-asc", "price-desc", "rating", "newest"];
    private static readonly int[] RatingFacets = [4, 3, 2, 1];
}

public sealed record SearchFilters(
    string? Q, string? Category, decimal? MinPrice, decimal? MaxPrice, double? MinRating, bool InStock, bool Deals);

public sealed record FacetValue<T>(T Value, int Count);

/// <summary>Result counts per refinement: by category, per minimum star rating, in stock and on deal.</summary>
public sealed record SearchFacets(
    IReadOnlyList<FacetValue<string>> Categories, IReadOnlyList<FacetValue<int>> Ratings, int InStock, int Deals);
