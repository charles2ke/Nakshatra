using Nakshatra.Cart.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNakshatraInfrastructure(builder.Configuration);
builder.Services.AddHttpClient<CatalogClient>();
builder.Services.AddHttpClient<RecommendationClient>();
builder.Services.AddHostedService<OrderStreamConsumer>();
builder.Services.AddHostedService<WishListPriceDropConsumer>();
builder.Services.AddSingleton<CheckoutRecoveryOptions>();
builder.Services.AddScoped<CheckoutRecovery>();
builder.Services.AddHostedService<CheckoutStatusConsumer>();
builder.Services.AddHostedService<AbandonedCheckoutWorker>();

var app = builder.Build();
app.UseNakshatraDefaults("cart-service");

app.MapGet("/api/cart/{userId}", async (string userId, IDocumentRepository<Cart> repo, CatalogClient catalog, CancellationToken ct) =>
    Results.Ok(await ShoppingState.LoadCartAsync(repo, catalog, userId, ct)));

// Adding an item returns the updated cart together with "also purchased" recommendations.
app.MapPost("/api/cart/{userId}/items", async (
    string userId,
    AddCartItemRequest request,
    IDocumentRepository<Cart> repo,
    CatalogClient catalog,
    RecommendationClient recommendations,
    IEventPublisher publisher,
    CancellationToken ct) =>
{
    if (request.Quantity <= 0)
    {
        return Results.BadRequest(new { error = "Quantity must be greater than zero." });
    }

    var product = await catalog.GetProductAsync(request.ProductId, ct);
    if (product is null)
    {
        return Results.NotFound(new { error = $"Product '{request.ProductId}' was not found." });
    }

    var (cart, _) = await ShoppingState.ChangeCartAsync(repo, userId, true, cart =>
    {
        CartLines.Add(cart.Items, product.Id, product.Name, product.Price, product.Currency, request.Quantity, product.VendorId);
        return StateChange.Changed;
    }, ct);
    await publisher.PublishAsync(Topics.CartItemAdded, userId, new { userId, productId = product.Id, request.Quantity, vendorId = product.VendorId, occurredAt = DateTime.UtcNow }, ct);

    var alsoPurchased = (await recommendations.GetAlsoPurchasedAsync(product.Id, 4, ct))
        .Where(p => cart!.Items.All(i => i.ProductId != p.Id))
        .ToList();

    return Results.Ok(new { cart, recommendations = alsoPurchased });
});

// "Frequently bought together": adds a bundle in one cart write, so either every product is added or none is.
app.MapPost("/api/cart/{userId}/items/bulk", async (
    string userId,
    BulkAddCartItemsRequest request,
    IDocumentRepository<Cart> repo,
    CatalogClient catalog,
    IEventPublisher publisher,
    CancellationToken ct) =>
{
    var lines = request.Items ?? [];
    if (lines.Count == 0 || lines.Count > BulkAddCartItemsRequest.MaxItems)
    {
        return Results.BadRequest(new { error = $"Add between 1 and {BulkAddCartItemsRequest.MaxItems} products at a time." });
    }

    if (lines.Any(line => line is null || string.IsNullOrWhiteSpace(line.ProductId) || line.Quantity <= 0))
    {
        return Results.BadRequest(new { error = "Every product needs an id and a quantity greater than zero." });
    }

    if (lines.Select(line => line.ProductId).Distinct().Count() != lines.Count)
    {
        return Results.BadRequest(new { error = "Each product can only be listed once." });
    }

    var lookups = await Task.WhenAll(lines.Select(line => catalog.LookupProductAsync(line.ProductId, ct)));
    if (lookups.Any(lookup => lookup.Status == ProductLookupStatus.Unavailable))
    {
        return Results.Json(new { error = "The catalog could not be reached right now. Please try again." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var missing = Array.FindIndex(lookups, lookup => lookup.Product is null);
    if (missing >= 0)
    {
        return Results.NotFound(new { error = $"Product '{lines[missing].ProductId}' was not found.", productId = lines[missing].ProductId });
    }

    var bundle = lines.Select((line, i) => (Product: lookups[i].Product!, line.Quantity)).ToList();
    if (bundle.FirstOrDefault(line => line.Product.Stock <= 0).Product is { } soldOut)
    {
        return Results.Conflict(new { error = $"'{soldOut.Name}' is out of stock.", productId = soldOut.Id, available = 0 });
    }

    var (cart, _) = await ShoppingState.ChangeCartAsync(repo, userId, true, cart =>
    {
        foreach (var (product, quantity) in bundle)
        {
            CartLines.Add(cart.Items, product.Id, product.Name, product.Price, product.Currency, quantity, product.VendorId);
        }
        return StateChange.Changed;
    }, ct);
    var occurredAt = DateTime.UtcNow;
    foreach (var (product, quantity) in bundle)
    {
        await publisher.PublishAsync(Topics.CartItemAdded, userId, new { userId, productId = product.Id, Quantity = quantity, vendorId = product.VendorId, occurredAt }, ct);
    }

    return Results.Ok(cart);
});

app.MapPut("/api/cart/{userId}/items/{productId}", async (
    string userId,
    string productId,
    AddCartItemRequest request,
    IDocumentRepository<Cart> repo,
    CancellationToken ct) =>
{
    var (cart, _) = await ShoppingState.ChangeCartAsync(repo, userId, false, cart =>
    {
        var item = cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item is null) return StateChange.Missing;
        if (request.Quantity <= 0) cart.Items.Remove(item);
        else item.Quantity = request.Quantity;
        return StateChange.Changed;
    }, ct);
    if (cart is null) return Results.NotFound();
    return Results.Ok(cart);
});

app.MapDelete("/api/cart/{userId}/items/{productId}", async (
    string userId,
    string productId,
    IDocumentRepository<Cart> repo,
    CancellationToken ct) =>
{
    var (cart, _) = await ShoppingState.ChangeCartAsync(repo, userId, false, cart =>
    {
        cart.Items.RemoveAll(i => i.ProductId == productId);
        return StateChange.Changed;
    }, ct);
    if (cart is null) return Results.NotFound();
    return Results.Ok(cart);
});

// Empties the cart for checkout; items saved for later stay saved.
app.MapDelete("/api/cart/{userId}", async (string userId, IDocumentRepository<Cart> repo, CancellationToken ct) =>
{
    var (cart, _) = await ShoppingState.ChangeCartAsync(repo, userId, true, cart =>
    {
        cart.Items.Clear();
        return StateChange.Changed;
    }, ct);
    return Results.Ok(cart);
});

// "Save for later" moves a line out of the cart without losing it.
app.MapPost("/api/cart/{userId}/items/{productId}/save-for-later", async (
    string userId,
    string productId,
    IDocumentRepository<Cart> repo,
    CancellationToken ct) =>
{
    var (cart, _) = await ShoppingState.ChangeCartAsync(repo, userId, false, cart =>
    {
        var item = cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item is null) return StateChange.Missing;
        cart.Items.Remove(item);
        CartLines.Add(cart.SavedForLater, item.ProductId, item.Name, item.Price, item.Currency, item.Quantity, item.VendorId);
        return StateChange.Changed;
    }, ct);
    if (cart is null) return Results.NotFound();
    return Results.Ok(cart);
});

app.MapPost("/api/cart/{userId}/saved/{productId}/move-to-cart", async (
    string userId,
    string productId,
    IDocumentRepository<Cart> repo,
    CatalogClient catalog,
    IEventPublisher publisher,
    CancellationToken ct) =>
{
    // The price may have changed while the item was set aside; keep the saved price if the catalog is down.
    var lookup = await catalog.LookupProductAsync(productId, ct);
    if (lookup.Status == ProductLookupStatus.NotFound)
    {
        return Results.NotFound(new { error = $"Product '{productId}' is no longer available." });
    }

    var quantity = 0;
    string? vendorId = null;
    var (cart, _) = await ShoppingState.ChangeCartAsync(repo, userId, false, cart =>
    {
        var saved = cart.SavedForLater.FirstOrDefault(i => i.ProductId == productId);
        if (saved is null) return StateChange.Missing;
        quantity = saved.Quantity;
        vendorId = lookup.Product?.VendorId ?? saved.VendorId;
        cart.SavedForLater.Remove(saved);
        CartLines.Add(cart.Items, productId, lookup.Product?.Name ?? saved.Name, lookup.Product?.Price ?? saved.Price,
            lookup.Product?.Currency ?? saved.Currency, quantity, vendorId);
        return StateChange.Changed;
    }, ct);
    if (cart is null) return Results.NotFound();
    await publisher.PublishAsync(Topics.CartItemAdded, userId, new { userId, productId, Quantity = quantity, vendorId, occurredAt = DateTime.UtcNow }, ct);
    return Results.Ok(cart);
});

app.MapDelete("/api/cart/{userId}/saved/{productId}", async (
    string userId,
    string productId,
    IDocumentRepository<Cart> repo,
    CancellationToken ct) =>
{
    var (cart, _) = await ShoppingState.ChangeCartAsync(repo, userId, false, cart =>
    {
        cart.SavedForLater.RemoveAll(i => i.ProductId == productId);
        return StateChange.Changed;
    }, ct);
    if (cart is null) return Results.NotFound();
    return Results.Ok(cart);
});

// The portal reports an opened checkout, so an abandoned one can be followed up with a link back to it.
app.MapPost("/api/cart/{userId}/checkout", async (
    string userId,
    StartCheckoutRequest request,
    CheckoutRecovery recovery,
    IDocumentRepository<Cart> repo,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    var buyNow = !string.IsNullOrWhiteSpace(request.BuyNowProductId);
    List<CartItem> items;
    if (buyNow)
    {
        if (request.Quantity is < 1 or > StartCheckoutRequest.MaxBuyNowQuantity)
        {
            return Results.BadRequest(new { error = $"The quantity must be between 1 and {StartCheckoutRequest.MaxBuyNowQuantity}." });
        }

        var product = await catalog.GetProductAsync(request.BuyNowProductId!, ct);
        items = product is null ? [] : [new CartItem { ProductId = product.Id, Name = product.Name, Quantity = request.Quantity }];
    }
    else
    {
        items = (await repo.GetAsync(userId, ct))?.Items ?? [];
    }

    if (items.Count == 0)
    {
        return Results.BadRequest(new { error = "There is nothing to check out." });
    }

    await recovery.StartAsync(userId, items, buyNow, DateTime.UtcNow, ct);
    return Results.NoContent();
});

// Wish lists. Each user has one list, keyed by user id, shown with live prices and stock.
app.MapGet("/api/wishlist/{userId}", async (string userId, IDocumentRepository<WishList> repo, CatalogClient catalog, CancellationToken ct) =>
{
    var list = await repo.GetAsync(userId, ct) ?? new WishList { Id = userId, UserId = userId };
    return Results.Ok(await CartLines.ToViewAsync(list, catalog, ct));
});

app.MapPost("/api/wishlist/{userId}/items", async (
    string userId,
    WishListItemRequest request,
    IDocumentRepository<WishList> repo,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.ProductId))
    {
        return Results.BadRequest(new { error = "A product id is required." });
    }

    var lookup = await catalog.LookupProductAsync(request.ProductId, ct);
    if (lookup.Status == ProductLookupStatus.Unavailable)
    {
        return Results.Json(new { error = "The catalog could not be reached right now. Please try again." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    if (lookup.Product is not { } product)
    {
        return Results.NotFound(new { error = $"Product '{request.ProductId}' was not found." });
    }

    var list = await ShoppingState.ChangeWishListAsync(repo, userId, true, list =>
    {
        if (list.Items.Any(i => i.ProductId == product.Id)) return StateChange.Unchanged;
        list.Items.Add(new WishListItem { ProductId = product.Id, Name = product.Name, PriceWhenAdded = product.Price, CurrencyWhenAdded = product.Currency, EntryId = Guid.NewGuid().ToString("N") });
        return StateChange.Changed;
    }, ct);

    return Results.Ok(await CartLines.ToViewAsync(list!, catalog, ct));
});

app.MapDelete("/api/wishlist/{userId}/items/{productId}", async (
    string userId,
    string productId,
    IDocumentRepository<WishList> repo,
    CatalogClient catalog,
    CancellationToken ct) =>
{
    var list = await ShoppingState.ChangeWishListAsync(repo, userId, false, list =>
    {
        list.Items.RemoveAll(i => i.ProductId == productId);
        return StateChange.Changed;
    }, ct);
    if (list is null)
    {
        return Results.NotFound();
    }

    return Results.Ok(await CartLines.ToViewAsync(list, catalog, ct));
});

app.MapPost("/api/wishlist/{userId}/items/{productId}/move-to-cart", async (
    string userId,
    string productId,
    IDocumentRepository<WishList> wishLists,
    IDocumentRepository<Cart> carts,
    CatalogClient catalog,
    IEventPublisher publisher,
    CancellationToken ct) =>
{
    // Assign legacy entries an identity with a conditional write before creating a receipt.
    var list = await ShoppingState.ChangeWishListAsync(wishLists, userId, false, current =>
    {
        var item = current.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item is null) return StateChange.Missing;
        if (!string.IsNullOrEmpty(item.EntryId)) return StateChange.Unchanged;
        item.EntryId = Guid.NewGuid().ToString("N");
        return StateChange.Changed;
    }, ct);
    var entry = list?.Items.FirstOrDefault(i => i.ProductId == productId);
    if (entry is null) return Results.NotFound();
    var moveId = entry.EntryId;
    var cart = await carts.GetAsync(userId, ct);
    var added = false;
    if (cart is null || !cart.AppliedWishListMoves.Contains(moveId))
    {
        var lookup = await catalog.LookupProductAsync(productId, ct);
        if (lookup.Status == ProductLookupStatus.Unavailable)
            return Results.Json(new { error = "The catalog could not be reached right now. Please try again." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        if (lookup.Product is not { } product)
            return Results.NotFound(new { error = $"Product '{productId}' is no longer available." });
        // The wish list disables the button for out-of-stock items, but the stock may have changed since it loaded.
        if (product.Stock <= 0)
            return Results.Conflict(new { error = $"'{product.Name}' is out of stock.", productId = product.Id, available = 0 });

        (cart, added) = await ShoppingState.ChangeCartAsync(carts, userId, true, current =>
        {
            if (current.AppliedWishListMoves.Contains(moveId)) return StateChange.Unchanged;
            CartLines.Add(current.Items, product.Id, product.Name, product.Price, product.Currency, 1, product.VendorId);
            current.AppliedWishListMoves.Add(moveId);
            return StateChange.Changed;
        }, ct);
    }
    list = await ShoppingState.ChangeWishListAsync(wishLists, userId, false, current =>
    {
        var removed = current.Items.RemoveAll(i => i.EntryId == moveId);
        return removed == 0 ? StateChange.Unchanged : StateChange.Changed;
    }, ct) ?? new WishList { Id = userId, UserId = userId };
    if (added)
        await publisher.PublishAsync(Topics.CartItemAdded, userId, new { userId, productId, Quantity = 1, vendorId = cart!.Items.FirstOrDefault(i => i.ProductId == productId)?.VendorId, occurredAt = DateTime.UtcNow }, ct);

    return Results.Ok(new { wishList = await CartLines.ToViewAsync(list, catalog, ct), cart });
});

app.Run();

public record AddCartItemRequest(string ProductId, int Quantity);

public record BulkAddCartItemsRequest(List<AddCartItemRequest>? Items)
{
    /// <summary>Keeps one request from fanning out into an unbounded number of catalog lookups.</summary>
    public const int MaxItems = 10;
}

public partial class Program;
