using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Nakshatra.Recommendation.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Caching;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using RecommendationService = Nakshatra.Recommendation.Service.ServiceMarker;

namespace Nakshatra.Tests;

/// <summary>"Inspired by your browsing history" recommendations.</summary>
public class ForYouRecommendationTests
{
    [Fact]
    public async Task Products_bought_with_recent_views_rank_first_and_viewed_or_sold_out_products_are_never_suggested()
    {
        var run = Guid.NewGuid().ToString("N");
        string Id(string name) => $"{name}-{run}";
        using var recommendations = RecommendationServiceOver(
            Kitchen(Id("kettle"), "Kettle"), Kitchen(Id("teapot"), "Teapot"), Kitchen(Id("mug"), "Mug"),
            Kitchen(Id("spoon"), "Spoon"), Kitchen(Id("saucer"), "Saucer"), Kitchen(Id("tray"), "Tray"),
            Kitchen(Id("cosy"), "Tea cosy", stock: 0),
            new Product { Id = Id("tent"), Name = "Tent", Category = "Outdoor", Stock = 4 });
        var graph = recommendations.Services.GetRequiredService<IDocumentRepository<CoPurchaseGraph>>();
        await graph.UpsertAsync(new CoPurchaseGraph
        {
            Id = Id("kettle"),
            Counts = { [Id("mug")] = 1, [Id("spoon")] = 1, [Id("cosy")] = 3, [Id("teapot")] = 1 }
        });
        await graph.UpsertAsync(new CoPurchaseGraph { Id = Id("teapot"), Counts = { [Id("mug")] = 1, [Id("saucer")] = 1, [Id("kettle")] = 1 } });
        using var client = recommendations.CreateClient();

        // The kettle was viewed most recently, so its co-purchases outweigh the teapot's.
        var suggested = await client.GetFromJsonAsync<List<Product>>(
            $"/api/recommendations/for-you?viewed={Id("kettle")}&viewed={Id("teapot")}", ServiceDefaults.JsonOptions);

        Assert.Equal(new[] { "mug", "spoon", "saucer", "tray" }.Select(Id), suggested!.Select(p => p.Id));
    }

    [Fact]
    public async Task Without_purchase_history_only_in_stock_products_sharing_a_category_or_tag_are_suggested()
    {
        var run = Guid.NewGuid().ToString("N");
        string Id(string name) => $"{name}-{run}";
        using var recommendations = RecommendationServiceOver(
            new Product { Id = Id("lamp"), Name = "Lamp", Category = "Home", Tags = { "brass" }, Stock = 1 },
            new Product { Id = Id("rug"), Name = "Rug", Category = "Home", AverageRating = 4.8, Stock = 2 },
            new Product { Id = Id("vase"), Name = "Vase", Category = "home", AverageRating = 3.0, Stock = 2 },
            new Product { Id = Id("bell"), Name = "Bell", Category = "Gifts", Tags = { "Brass" }, AverageRating = 5, Stock = 2 },
            new Product { Id = Id("sofa"), Name = "Sofa", Category = "Home", AverageRating = 5, Stock = 0 },
            new Product { Id = Id("drill"), Name = "Drill", Category = "Tools", AverageRating = 5, Stock = 9 });
        using var client = recommendations.CreateClient();

        var suggested = await client.GetFromJsonAsync<List<Product>>(
            $"/api/recommendations/for-you?viewed={Id("lamp")}", ServiceDefaults.JsonOptions);
        var limited = await client.GetFromJsonAsync<List<Product>>(
            $"/api/recommendations/for-you?viewed={Id("lamp")}&limit=1", ServiceDefaults.JsonOptions);
        var nothingViewed = await client.GetFromJsonAsync<List<Product>>("/api/recommendations/for-you", ServiceDefaults.JsonOptions);

        Assert.Equal(new[] { "rug", "vase", "bell" }.Select(Id), suggested!.Select(p => p.Id));
        Assert.Equal(Id("rug"), Assert.Single(limited!).Id);
        Assert.Empty(nothingViewed!);
    }

    private static Product Kitchen(string id, string name, int stock = 5)
        => new() { Id = id, Name = name, Category = "Kitchen", Stock = stock };

    private static WebApplicationFactory<RecommendationService> RecommendationServiceOver(params Product[] products)
        => TestHosts.Create<RecommendationService>(services =>
        {
            services.AddSingleton<ICacheService, PassThroughCache>();
            services.Route<CatalogClient>(() => new LambdaHttpMessageHandler(_ => TestHosts.Json(products)));
        });
}
