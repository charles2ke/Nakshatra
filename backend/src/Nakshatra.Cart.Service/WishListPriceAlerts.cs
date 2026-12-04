using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Cart.Service;

/// <summary>The <c>products.price-dropped</c> payload published by the catalog.</summary>
public record ProductPriceDrop(string EventId, string ProductId, string ProductName, decimal PreviousPrice, decimal Price, string Currency);

/// <summary>
/// Alerts every shopper whose wish list holds a product at a higher price than it now costs.
/// </summary>
public static class WishListPriceAlerts
{
    /// <summary>Publishes one <c>wishlist.price-dropped</c> event per shopper to alert and returns how many were published.</summary>
    public static async Task<int> PublishAsync(
        ProductPriceDrop drop, IDocumentRepository<WishList> wishLists, CatalogClient catalog, IEventPublisher publisher, CancellationToken ct)
    {
        // The event only triggers the check. A redelivered or out-of-order event whose price is no longer
        // current is skipped, so shoppers are never told about a price they cannot get.
        var lookup = await catalog.LookupProductAsync(drop.ProductId, ct);
        if (lookup.Status == ProductLookupStatus.NotFound) return 0;
        var productName = drop.ProductName;
        if (lookup.Product is { } live)
        {
            if (live.Price != drop.Price || !string.Equals(live.Currency, drop.Currency, StringComparison.OrdinalIgnoreCase)) return 0;
            productName = live.Name;
        }

        var productId = drop.ProductId;
        var lists = await wishLists.FindAsync(list => list.Items.Any(item => item.ProductId == productId), ct);
        var published = 0;
        foreach (var list in lists)
        {
            var item = list.Items.FirstOrDefault(i => i.ProductId == productId);
            if (item is null || string.IsNullOrWhiteSpace(item.CurrencyWhenAdded)
                || !string.Equals(item.CurrencyWhenAdded, drop.Currency, StringComparison.OrdinalIgnoreCase)
                || drop.Price >= item.PriceWhenAdded) continue;
            await publisher.PublishAsync(Topics.WishListPriceDropped, list.UserId, new
            {
                eventId = AlertId(drop.EventId, list.UserId),
                userId = list.UserId,
                productId,
                productName,
                price = drop.Price,
                priceWhenAdded = item.PriceWhenAdded,
                currency = drop.Currency
            }, ct);
            published++;
        }

        return published;
    }

    /// <summary>The same drop always gives a shopper the same alert id, so redelivery cannot notify twice.</summary>
    public static string AlertId(string dropEventId, string userId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{dropEventId}\n{userId}"))).ToLowerInvariant();
}

/// <summary>Consumes catalog price drops and alerts the shoppers who wish-listed the product.</summary>
public class WishListPriceDropConsumer : EventConsumerBackgroundService
{
    public WishListPriceDropConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<WishListPriceDropConsumer> logger)
        : base(subscriber, serviceProvider, logger)
    {
    }

    protected override string Topic => Topics.ProductsPriceDropped;

    protected override string ConsumerGroup => "cart-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        var drop = JsonSerializer.Deserialize<ProductPriceDrop>(envelope.Payload, ServiceDefaults.JsonOptions);
        if (drop is null || string.IsNullOrWhiteSpace(drop.ProductId) || string.IsNullOrWhiteSpace(drop.EventId)) return;

        await WishListPriceAlerts.PublishAsync(
            drop,
            scopedServices.GetRequiredService<IDocumentRepository<WishList>>(),
            scopedServices.GetRequiredService<CatalogClient>(),
            scopedServices.GetRequiredService<IEventPublisher>(),
            ct);
    }
}
