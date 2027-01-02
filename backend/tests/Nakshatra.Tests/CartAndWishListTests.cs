using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Linq.Expressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Nakshatra.Cart.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Caching;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using CartEntity = Nakshatra.Shared.Models.Cart;
using CartService = Nakshatra.Cart.Service.ServiceMarker;
using CatalogService = Nakshatra.Catalog.Service.ServiceMarker;
using OrderEntity = Nakshatra.Shared.Models.Order;

namespace Nakshatra.Tests;

/// <summary>Save for later, wish lists and Buy Now.</summary>
public class CartAndWishListTests
{
    [Fact]
    public async Task Saved_items_survive_checkout_and_return_to_the_cart_at_the_current_price()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var catalog = new FakeCatalog(new Product { Id = "p-lamp", Name = "Lamp", Price = 42m, Stock = 3 });
        using var cartService = CartServiceOver(catalog);
        using var client = cartService.CreateClient();
        await cartService.Services.GetRequiredService<IDocumentRepository<CartEntity>>().UpsertAsync(new CartEntity
        {
            Id = userId,
            UserId = userId,
            Items =
            {
                new CartItem { ProductId = "p-lamp", Name = "Lamp", Price = 50m, Quantity = 2 },
                new CartItem { ProductId = "p-mug", Name = "Mug", Price = 9m, Quantity = 1 }
            }
        });

        var saved = await client.PostAsync($"/api/cart/{userId}/items/p-lamp/save-for-later", null);
        var checkedOut = await client.DeleteFromJsonAsync<CartEntity>($"/api/cart/{userId}", ServiceDefaults.JsonOptions);
        var moved = await client.PostAsync($"/api/cart/{userId}/saved/p-lamp/move-to-cart", null);
        var missing = await client.PostAsync($"/api/cart/{userId}/saved/p-lamp/move-to-cart", null);

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Empty(checkedOut!.Items);
        Assert.Equal("p-lamp", Assert.Single(checkedOut.SavedForLater).ProductId);
        var cart = await moved.Content.ReadFromJsonAsync<CartEntity>(ServiceDefaults.JsonOptions);
        Assert.Empty(cart!.SavedForLater);
        var line = Assert.Single(cart.Items);
        Assert.Equal((2, 42m), (line.Quantity, line.Price));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Wish_lists_show_live_prices_and_move_items_to_the_cart()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var kettle = new Product { Id = $"p-{Guid.NewGuid():N}", Name = "Kettle", Price = 50m, Currency = "USD", Stock = 4 };
        var catalog = new FakeCatalog(kettle);
        using var cartService = CartServiceOver(catalog);
        using var client = cartService.CreateClient();
        var wishList = $"/api/wishlist/{userId}";

        await client.PostAsJsonAsync($"{wishList}/items", new { productId = kettle.Id });
        var addedTwice = await client.PostAsJsonAsync($"{wishList}/items", new { productId = kettle.Id });
        var stored = await cartService.Services.GetRequiredService<IDocumentRepository<WishList>>().GetAsync(userId);
        Assert.Equal("USD", Assert.Single(stored!.Items).CurrencyWhenAdded);
        var unknown = await client.PostAsJsonAsync($"{wishList}/items", new { productId = "p-missing" });
        kettle.Price = 45m;
        var view = await client.GetFromJsonAsync<JsonElement>(wishList);
        catalog.Down = true;
        var duringOutage = await client.PostAsJsonAsync($"{wishList}/items", new { productId = "p-other" });
        catalog.Down = false;
        var moved = await client.PostAsync($"{wishList}/items/{kettle.Id}/move-to-cart", null);

        Assert.Equal(1, (await addedTwice.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, duringOutage.StatusCode);
        var entry = Assert.Single(view.GetProperty("items").EnumerateArray());
        Assert.Equal(50m, entry.GetProperty("priceWhenAdded").GetDecimal());
        Assert.Equal(45m, entry.GetProperty("price").GetDecimal());
        Assert.True(entry.GetProperty("priceDropped").GetBoolean());
        var result = await moved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, result.GetProperty("wishList").GetProperty("items").GetArrayLength());
        var line = Assert.Single(result.GetProperty("cart").GetProperty("items").EnumerateArray());
        Assert.Equal(45m, line.GetProperty("price").GetDecimal());
    }

    [Theory]
    [InlineData("USD", true)]
    [InlineData("usd", true)]
    [InlineData("INR", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    public async Task Wish_list_price_drops_require_a_known_matching_saved_currency(string? savedCurrency, bool expectedDrop)
    {
        var product = new Product { Id = $"p-{Guid.NewGuid():N}", Name = "Kettle", Price = 90m, Currency = "USD" };
        var document = new WishListItem
        {
            ProductId = product.Id, PriceWhenAdded = 5000m, CurrencyWhenAdded = savedCurrency
        }.ToBsonDocument();
        if (savedCurrency is null) document.Remove("CurrencyWhenAdded");
        var item = BsonSerializer.Deserialize<WishListItem>(document);
        Assert.Equal(savedCurrency, item.CurrencyWhenAdded);
        var list = new WishList { Id = $"user-{Guid.NewGuid():N}", Items = { item } };
        var repository = new InMemoryDocumentRepository<WishList>($"wishlists-{Guid.NewGuid():N}");
        await repository.UpsertAsync(list);
        await ShoppingState.ChangeWishListAsync(repository, list.Id, false, current =>
        {
            current.Items[0].Name = product.Name;
            return StateChange.Changed;
        }, CancellationToken.None);
        list = (await repository.GetAsync(list.Id))!;
        Assert.Equal(savedCurrency, Assert.Single(list.Items).CurrencyWhenAdded);
        var catalog = CatalogClientOver(new FakeCatalog(product));

        var view = await CartLines.ToViewAsync(list, catalog, CancellationToken.None);

        Assert.Equal(expectedDrop, Assert.Single(view.Items).PriceDropped);
        Assert.Equal(savedCurrency, item.CurrencyWhenAdded);
    }

    [Fact]
    public async Task Cart_lines_keep_their_product_currency_and_a_mixed_cart_has_no_single_currency()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var saree = new Product { Id = $"p-{Guid.NewGuid():N}", Name = "Saree", Price = 2999m, Currency = "INR", Stock = 3 };
        var lamp = new Product { Id = $"p-{Guid.NewGuid():N}", Name = "Lamp", Price = 42m, Stock = 3 };
        var catalog = new FakeCatalog(saree, lamp);
        using var cartService = CartServiceOver(catalog);
        using var client = cartService.CreateClient();

        var added = await client.PostAsJsonAsync($"/api/cart/{userId}/items", new { productId = saree.Id, quantity = 1 });
        var saved = await client.PostAsync($"/api/cart/{userId}/items/{saree.Id}/save-for-later", null);
        await client.PostAsJsonAsync($"/api/cart/{userId}/items", new { productId = lamp.Id, quantity = 1 });
        catalog.Down = true;
        var moved = await client.PostAsync($"/api/cart/{userId}/saved/{saree.Id}/move-to-cart", null);

        var addedCart = (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cart");
        Assert.Equal(("INR", "INR"), (addedCart.GetProperty("currency").GetString(), addedCart.GetProperty("items")[0].GetProperty("currency").GetString()));
        var savedCart = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, savedCart.GetProperty("currency").ValueKind);
        Assert.Equal("INR", savedCart.GetProperty("savedForLater")[0].GetProperty("currency").GetString());
        var mixed = await moved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, mixed.GetProperty("currency").ValueKind);
        Assert.Equal(
            new (string?, string?)[] { (lamp.Id, "USD"), (saree.Id, "INR") },
            mixed.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("productId").GetString(), i.GetProperty("currency").GetString())));
    }

    [Fact]
    public async Task Legacy_cart_currencies_are_backfilled_without_repricing()
    {
        var repository = new InMemoryDocumentRepository<CartEntity>($"legacy-carts-{Guid.NewGuid():N}");
        await ExerciseLegacyCurrenciesAsync(repository, async cart =>
        {
            var document = cart.ToBsonDocument();
            document["Items"][0].AsBsonDocument.Remove("Currency");
            document["SavedForLater"][0].AsBsonDocument.Remove("Currency");
            await repository.UpsertAsync(BsonSerializer.Deserialize<CartEntity>(document));
        });
    }

    [DiscoveryTests.MongoFact]
    public async Task Mongo_legacy_cart_currencies_are_backfilled_without_repricing()
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable("NAKSHATRA_TEST_MONGO"));
        var name = $"nakshatra_currency_{Guid.NewGuid():N}";
        var database = client.GetDatabase(name);
        try
        {
            var repository = new MongoDocumentRepository<CartEntity>(database, "carts");
            await ExerciseLegacyCurrenciesAsync(repository, async cart =>
            {
                var document = cart.ToBsonDocument();
                document["Items"][0].AsBsonDocument.Remove("Currency");
                document["SavedForLater"][0].AsBsonDocument.Remove("Currency");
                await database.GetCollection<BsonDocument>("carts").InsertOneAsync(document);
            });
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    private static async Task ExerciseLegacyCurrenciesAsync(IDocumentRepository<CartEntity> repository, Func<CartEntity, Task> insertLegacy)
    {
        var user = $"user-{Guid.NewGuid():N}";
        var saree = new Product { Id = "legacy-saree", Name = "Saree", Price = 5000m, Currency = "INR" };
        var lamp = new Product { Id = "legacy-lamp", Name = "Lamp", Price = 100m, Currency = "EUR" };
        var catalog = new FakeCatalog(saree, lamp) { Down = true };
        await insertLegacy(new CartEntity
        {
            Id = user, UserId = user,
            Items = { new CartItem { ProductId = saree.Id, Name = saree.Name, Price = 2999m, Quantity = 1, Currency = "INR" },
                      new CartItem { ProductId = "known", Price = 10m, Quantity = 1, Currency = "USD" } },
            SavedForLater = { new CartItem { ProductId = lamp.Id, Name = lamp.Name, Price = 42m, Quantity = 2, Currency = "EUR" } }
        });
        using var host = TestHosts.Create<CartService>(services =>
        {
            services.AddSingleton<ICacheService, PassThroughCache>();
            services.Route<CatalogClient>(() => new LambdaHttpMessageHandler(catalog.Respond));
            services.AddSingleton(repository);
        });
        using var http = host.CreateClient();

        var unavailable = await http.GetFromJsonAsync<CartEntity>($"/api/cart/{user}", ServiceDefaults.JsonOptions);
        Assert.Null(unavailable!.Items[0].Currency);
        Assert.Null(unavailable.SavedForLater[0].Currency);
        Assert.Null(unavailable.Currency);
        Assert.Null((await repository.GetAsync(user))!.Items[0].Currency);

        var movedResponse = await http.PostAsync($"/api/cart/{user}/saved/{lamp.Id}/move-to-cart", null);
        movedResponse.EnsureSuccessStatusCode();
        var moved = await movedResponse.Content.ReadFromJsonAsync<CartEntity>(ServiceDefaults.JsonOptions);
        Assert.Null(moved!.Items.Single(i => i.ProductId == lamp.Id).Currency);
        Assert.Null(moved.Currency);
        (await http.PostAsync($"/api/cart/{user}/items/{lamp.Id}/save-for-later", null)).EnsureSuccessStatusCode();

        catalog.Down = false;
        var restored = await http.GetFromJsonAsync<CartEntity>($"/api/cart/{user}", ServiceDefaults.JsonOptions);
        Assert.Equal(("INR", 2999m), (restored!.Items[0].Currency, restored.Items[0].Price));
        Assert.Equal(("EUR", 42m), (restored.SavedForLater[0].Currency, restored.SavedForLater[0].Price));
        Assert.Equal("USD", restored.Items[1].Currency);
        Assert.Null(restored.Currency);
        var stored = await repository.GetAsync(user);
        Assert.Equal("INR", stored!.Items[0].Currency);
        Assert.Equal("EUR", stored.SavedForLater[0].Currency);

        catalog.Down = true;
        var persisted = await http.GetFromJsonAsync<CartEntity>($"/api/cart/{user}", ServiceDefaults.JsonOptions);
        Assert.Equal("INR", persisted!.Items[0].Currency);
        Assert.Equal("EUR", persisted.SavedForLater[0].Currency);
    }

    [Fact]
    public async Task Out_of_stock_wish_list_items_stay_on_the_list_instead_of_moving_to_the_cart()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var kettle = new Product { Id = $"p-{Guid.NewGuid():N}", Name = "Kettle", Price = 50m, Currency = "EUR", Stock = 1 };
        var catalog = new FakeCatalog(kettle);
        using var cartService = CartServiceOver(catalog);
        using var client = cartService.CreateClient();
        var wishList = $"/api/wishlist/{userId}";
        await client.PostAsJsonAsync($"{wishList}/items", new { productId = kettle.Id });

        kettle.Stock = 0;
        var soldOut = await client.PostAsync($"{wishList}/items/{kettle.Id}/move-to-cart", null);
        var listAfterSoldOut = await client.GetFromJsonAsync<JsonElement>(wishList);
        var cartAfterSoldOut = await client.GetFromJsonAsync<JsonElement>($"/api/cart/{userId}");
        kettle.Stock = 2;
        var restocked = await client.PostAsync($"{wishList}/items/{kettle.Id}/move-to-cart", null);

        Assert.Equal(HttpStatusCode.Conflict, soldOut.StatusCode);
        Assert.Equal("'Kettle' is out of stock.", (await soldOut.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(1, listAfterSoldOut.GetProperty("items").GetArrayLength());
        Assert.Equal(0, cartAfterSoldOut.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, restocked.StatusCode);
        var line = Assert.Single((await restocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cart").GetProperty("items").EnumerateArray());
        Assert.Equal((kettle.Id, "EUR", 1), (line.GetProperty("productId").GetString(), line.GetProperty("currency").GetString(), line.GetProperty("quantity").GetInt32()));
    }

    [Fact]
    public async Task Buy_now_orders_leave_the_cart_untouched()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        using var cartService = TestHosts.Create<CartService>();
        var carts = cartService.Services.GetRequiredService<IDocumentRepository<CartEntity>>();
        await carts.UpsertAsync(new CartEntity { Id = userId, UserId = userId, Items = { new CartItem { ProductId = "p-in-cart", Quantity = 1 } } });

        await cartService.Services.GetRequiredService<IEventPublisher>().PublishAsync(Topics.OrdersCreated, "order", new OrderEntity
        {
            UserId = userId,
            BuyNow = true,
            Items = { new CartItem { ProductId = "p-in-cart", Quantity = 1 } }
        });

        Assert.Equal("p-in-cart", Assert.Single((await carts.GetAsync(userId))!.Items).ProductId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Order_cart_cleanup_precedes_failing_recovery_bookkeeping(bool buyNow)
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var carts = new InMemoryDocumentRepository<CartEntity>($"carts-{Guid.NewGuid():N}");
        var sessions = new FaultingRepository<CheckoutSession>(
            new InMemoryDocumentRepository<CheckoutSession>($"sessions-{Guid.NewGuid():N}")) { FailBefore = true };
        await carts.UpsertAsync(new CartEntity
        {
            Id = userId, UserId = userId,
            Items = { new CartItem { ProductId = "ordered", Quantity = 3 }, new CartItem { ProductId = "other", Quantity = 1 } },
            SavedForLater = { new CartItem { ProductId = "saved", Quantity = 1 } }
        });
        using var services = OrderConsumerServices(carts, sessions);
        var order = new OrderEntity
        {
            UserId = userId, BuyNow = buyNow,
            Items = { new CartItem { ProductId = "ordered", Quantity = 1 } }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => new TestOrderConsumer(services).ConsumeAsync(order));

        var cart = (await carts.GetAsync(userId))!;
        Assert.Equal(buyNow ? 3 : 2, cart.Items.Single(i => i.ProductId == "ordered").Quantity);
        Assert.Equal(1, cart.Items.Single(i => i.ProductId == "other").Quantity);
        Assert.Equal("saved", Assert.Single(cart.SavedForLater).ProductId);

        await ShoppingState.ChangeCartAsync(carts, userId, false, current =>
        {
            current.Items.Single(i => i.ProductId == "ordered").Quantity++;
            return StateChange.Changed;
        }, CancellationToken.None);
        await new TestOrderConsumer(services).ConsumeAsync(order);
        cart = (await carts.GetAsync(userId))!;
        Assert.Equal(buyNow ? 4 : 3, cart.Items.Single(i => i.ProductId == "ordered").Quantity);
        Assert.Equal(buyNow ? Array.Empty<string>() : new[] { order.Id }, cart.AppliedOrders);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Order_recovery_is_recorded_for_buy_now_and_missing_carts(bool buyNow, bool createCart)
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var carts = new InMemoryDocumentRepository<CartEntity>($"carts-{Guid.NewGuid():N}");
        var sessions = new InMemoryDocumentRepository<CheckoutSession>($"sessions-{Guid.NewGuid():N}");
        if (createCart)
            await carts.UpsertAsync(new CartEntity { Id = userId, UserId = userId, Items = { new CartItem { ProductId = "ordered", Quantity = 1 } } });
        using var services = OrderConsumerServices(carts, sessions);
        var order = new OrderEntity
        {
            Id = $"order-{Guid.NewGuid():N}", UserId = userId, BuyNow = buyNow,
            Items = { new CartItem { ProductId = "ordered", Quantity = 1 } }
        };

        await new TestOrderConsumer(services).ConsumeAsync(order);

        Assert.Equal(order.Id, (await sessions.GetAsync($"order:{order.Id}"))!.OrderId);
        if (createCart) Assert.Single((await carts.GetAsync(userId))!.Items);
        else
        {
            var cart = (await carts.GetAsync(userId))!;
            Assert.Empty(cart.Items);
            Assert.Equal(new[] { order.Id }, cart.AppliedOrders);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Order_receipt_prevents_replay_after_cart_was_missing_or_empty(bool missing)
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var carts = new InMemoryDocumentRepository<CartEntity>($"carts-{Guid.NewGuid():N}");
        var sessions = new InMemoryDocumentRepository<CheckoutSession>($"sessions-{Guid.NewGuid():N}");
        if (!missing) await carts.UpsertAsync(new CartEntity { Id = userId, UserId = userId });
        using var services = OrderConsumerServices(carts, sessions);
        var order = new OrderEntity { UserId = userId, Items = { new CartItem { ProductId = "ordered", Quantity = 1 } } };
        var consumer = new TestOrderConsumer(services);

        await consumer.ConsumeAsync(order);
        await ShoppingState.ChangeCartAsync(carts, userId, true, cart =>
        {
            cart.Items.Add(new CartItem { ProductId = "ordered", Quantity = 2 });
            return StateChange.Changed;
        }, CancellationToken.None);
        await consumer.ConsumeAsync(order);

        var result = (await carts.GetAsync(userId))!;
        Assert.Equal(2, Assert.Single(result.Items).Quantity);
        Assert.Equal(new[] { order.Id }, result.AppliedOrders);
    }

    [Fact]
    public async Task Concurrent_order_replays_subtract_once_and_other_orders_still_apply()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var carts = new FaultingRepository<CartEntity>(new InMemoryDocumentRepository<CartEntity>($"carts-{Guid.NewGuid():N}"));
        var sessions = new InMemoryDocumentRepository<CheckoutSession>($"sessions-{Guid.NewGuid():N}");
        await carts.UpsertAsync(new CartEntity
        {
            Id = userId, UserId = userId,
            Items = { new CartItem { ProductId = "ordered", Quantity = 5 } }
        });
        using var services = OrderConsumerServices(carts, sessions);
        var order = new OrderEntity { UserId = userId, Items = { new CartItem { ProductId = "ordered", Quantity = 1 } } };
        var consumer = new TestOrderConsumer(services);
        carts.SynchronizeNextTwoWrites();

        await Task.WhenAll(consumer.ConsumeAsync(order), consumer.ConsumeAsync(order));
        var next = new OrderEntity { UserId = userId, Items = { new CartItem { ProductId = "ordered", Quantity = 2 } } };
        await consumer.ConsumeAsync(next);

        var result = (await carts.GetAsync(userId))!;
        Assert.Equal(2, Assert.Single(result.Items).Quantity);
        Assert.Equal(new[] { order.Id, next.Id }, result.AppliedOrders);
    }

    [Fact]
    public async Task Concurrent_order_replays_create_one_receipt_when_cart_is_missing()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var carts = new FaultingRepository<CartEntity>(new InMemoryDocumentRepository<CartEntity>($"carts-{Guid.NewGuid():N}"));
        var sessions = new InMemoryDocumentRepository<CheckoutSession>($"sessions-{Guid.NewGuid():N}");
        using var services = OrderConsumerServices(carts, sessions);
        var order = new OrderEntity { UserId = userId, Items = { new CartItem { ProductId = "ordered", Quantity = 1 } } };
        var consumer = new TestOrderConsumer(services);
        carts.SynchronizeNextTwoWrites();

        await Task.WhenAll(consumer.ConsumeAsync(order), consumer.ConsumeAsync(order));
        await ShoppingState.ChangeCartAsync(carts, userId, true, cart =>
        {
            cart.Items.Add(new CartItem { ProductId = "ordered", Quantity = 1 });
            return StateChange.Changed;
        }, CancellationToken.None);
        await consumer.ConsumeAsync(order);

        var result = (await carts.GetAsync(userId))!;
        Assert.Equal(1, Assert.Single(result.Items).Quantity);
        Assert.Equal(new[] { order.Id }, result.AppliedOrders);
    }

    [Fact]
    public async Task Order_replay_after_ambiguous_cart_write_does_not_subtract_again()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var carts = new FaultingRepository<CartEntity>(new InMemoryDocumentRepository<CartEntity>($"carts-{Guid.NewGuid():N}"));
        var sessions = new InMemoryDocumentRepository<CheckoutSession>($"sessions-{Guid.NewGuid():N}");
        await carts.UpsertAsync(new CartEntity
        {
            Id = userId, UserId = userId,
            Items = { new CartItem { ProductId = "ordered", Quantity = 3 } }
        });
        using var services = OrderConsumerServices(carts, sessions);
        var order = new OrderEntity { UserId = userId, Items = { new CartItem { ProductId = "ordered", Quantity = 1 } } };
        var consumer = new TestOrderConsumer(services);
        carts.FailAfter = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.ConsumeAsync(order));
        await consumer.ConsumeAsync(order);

        var result = (await carts.GetAsync(userId))!;
        Assert.Equal(2, Assert.Single(result.Items).Quantity);
        Assert.Equal(new[] { order.Id }, result.AppliedOrders);
    }

    [Fact]
    public void Order_receipts_are_persisted_in_bson_but_not_exposed_in_json()
    {
        var cart = new CartEntity { Id = "user", AppliedOrders = { "order" } };
        var persisted = BsonSerializer.Deserialize<CartEntity>(cart.ToBsonDocument());
        var legacy = cart.ToBsonDocument();
        legacy.Remove("AppliedOrders");

        Assert.Equal(new[] { "order" }, persisted.AppliedOrders);
        Assert.Empty(BsonSerializer.Deserialize<CartEntity>(legacy).AppliedOrders);
        Assert.DoesNotContain("AppliedOrders", JsonSerializer.Serialize(cart));
    }

    [Theory]
    [InlineData("""{"UserId":"user"}""")]
    [InlineData("""{"Id":"","UserId":"user"}""")]
    public async Task Order_without_stable_identity_does_not_change_cart(string payload)
    {
        var carts = new InMemoryDocumentRepository<CartEntity>($"carts-{Guid.NewGuid():N}");
        var sessions = new InMemoryDocumentRepository<CheckoutSession>($"sessions-{Guid.NewGuid():N}");
        await carts.UpsertAsync(new CartEntity
        {
            Id = "user", UserId = "user", Items = { new CartItem { ProductId = "ordered", Quantity = 1 } }
        });
        using var services = OrderConsumerServices(carts, sessions);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new TestOrderConsumer(services).ConsumePayloadAsync(payload));

        var cart = (await carts.GetAsync("user"))!;
        Assert.Equal(1, Assert.Single(cart.Items).Quantity);
        Assert.Empty(cart.AppliedOrders);
    }

    private static ServiceProvider OrderConsumerServices(IDocumentRepository<CartEntity> carts, IDocumentRepository<CheckoutSession> sessions)
        => new ServiceCollection()
            .AddSingleton(carts)
            .AddSingleton(new CheckoutRecovery(sessions, carts, new CapturingPublisher(), new CheckoutRecoveryOptions(new ConfigurationBuilder().Build())))
            .BuildServiceProvider();

    private sealed class TestOrderConsumer : Nakshatra.Cart.Service.OrderStreamConsumer
    {
        private readonly IServiceProvider _services;

        public TestOrderConsumer(IServiceProvider services)
            : base(null!, services, NullLogger<Nakshatra.Cart.Service.OrderStreamConsumer>.Instance) => _services = services;

        public Task ConsumeAsync(OrderEntity order) =>
            HandleAsync(new EventEnvelope(Topics.OrdersCreated, order.Id, JsonSerializer.Serialize(order)), _services, CancellationToken.None);

        public Task ConsumePayloadAsync(string payload) =>
            HandleAsync(new EventEnvelope(Topics.OrdersCreated, "order", payload), _services, CancellationToken.None);
    }

    [Fact]
    public async Task Bulk_add_puts_a_whole_bundle_in_the_cart_in_one_change()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var events = new CapturingPublisher();
        var catalog = new FakeCatalog(
            new Product { Id = "p-tea", Name = "Tea", Price = 6m, Currency = "INR", Stock = 5 },
            new Product { Id = "p-cup", Name = "Cup", Price = 9m, Currency = "INR", Stock = 2 });
        using var cartService = CartServiceOver(catalog, events);
        using var client = cartService.CreateClient();
        await cartService.Services.GetRequiredService<IDocumentRepository<CartEntity>>().UpsertAsync(new CartEntity
        {
            Id = userId,
            UserId = userId,
            Items = { new CartItem { ProductId = "p-tea", Name = "Tea", Price = 5m, Currency = "INR", Quantity = 1 } }
        });

        var response = await BulkAddAsync(client, userId, ("p-tea", 1), ("p-cup", 2));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cart = await response.Content.ReadFromJsonAsync<CartEntity>(ServiceDefaults.JsonOptions);
        Assert.Equal(new[] { ("p-tea", 2, 6m), ("p-cup", 2, 9m) }, cart!.Items.Select(i => (i.ProductId, i.Quantity, i.Price)));
        Assert.Equal(
            new[] { ("p-tea", 1), ("p-cup", 2) },
            events.Events.Where(e => e.Topic == Topics.CartItemAdded && e.Key == userId)
                .Select(e => (e.Payload.GetProperty("productId").GetString()!, e.Payload.GetProperty("Quantity").GetInt32())));
    }

    public static TheoryData<string> InvalidBundles => new()
    {
        "{}",
        """{"items":[]}""",
        """{"items":[null]}""",
        """{"items":[{"productId":" ","quantity":1}]}""",
        """{"items":[{"productId":"p-tea","quantity":0}]}""",
        """{"items":[{"productId":"p-tea","quantity":1},{"productId":"p-tea","quantity":2}]}""",
        JsonSerializer.Serialize(new { items = Enumerable.Range(0, 11).Select(i => new { productId = $"p-{i}", quantity = 1 }) })
    };

    [Theory]
    [MemberData(nameof(InvalidBundles))]
    public async Task Bulk_add_rejects_empty_oversized_repeated_or_invalid_bundles(string body)
    {
        var userId = $"user-{Guid.NewGuid():N}";
        using var cartService = CartServiceOver(new FakeCatalog(new Product { Id = "p-tea", Name = "Tea", Price = 6m, Stock = 5 }));
        using var client = cartService.CreateClient();

        var response = await client.PostAsync($"/api/cart/{userId}/items/bulk", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await cartService.Services.GetRequiredService<IDocumentRepository<CartEntity>>().GetAsync(userId));
    }

    [Fact]
    public async Task Bulk_add_changes_nothing_unless_every_product_can_be_added()
    {
        var userId = $"user-{Guid.NewGuid():N}";
        var catalog = new FakeCatalog(
            new Product { Id = "p-tea", Name = "Tea", Price = 6m, Stock = 5 },
            new Product { Id = "p-urn", Name = "Urn", Price = 60m, Stock = 0 });
        using var cartService = CartServiceOver(catalog);
        using var client = cartService.CreateClient();

        var soldOut = await BulkAddAsync(client, userId, ("p-tea", 1), ("p-urn", 1));
        var unknown = await BulkAddAsync(client, userId, ("p-tea", 1), ("p-gone", 1));
        catalog.Down = true;
        var unreachable = await BulkAddAsync(client, userId, ("p-tea", 1));

        Assert.Equal(HttpStatusCode.Conflict, soldOut.StatusCode);
        Assert.Equal("p-urn", (await soldOut.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("productId").GetString());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("p-gone", (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("productId").GetString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unreachable.StatusCode);
        Assert.Null(await cartService.Services.GetRequiredService<IDocumentRepository<CartEntity>>().GetAsync(userId));
    }

    [Fact]
    public Task Price_alerts_go_to_shoppers_who_saved_at_a_higher_price_once_per_drop_and_only_while_current()
        => ExercisePriceAlertsAsync(new InMemoryDocumentRepository<WishList>($"wishlists-{Guid.NewGuid():N}"));

    [DiscoveryTests.MongoFact]
    public async Task Mongo_price_alerts_find_every_wish_list_holding_the_product()
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable("NAKSHATRA_TEST_MONGO"));
        var name = $"nakshatra_price_alerts_{Guid.NewGuid():N}";
        try
        {
            await ExercisePriceAlertsAsync(new MongoDocumentRepository<WishList>(client.GetDatabase(name), "wishlists"));
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    private static async Task ExercisePriceAlertsAsync(IDocumentRepository<WishList> wishLists)
    {
        var rug = new Product { Id = "p-rug", Name = "Wool rug", Price = 40m, Currency = "INR", Stock = 2 };
        var catalog = new FakeCatalog(rug);
        var events = new CapturingPublisher();
        foreach (var (userId, productId, priceWhenAdded, currencyWhenAdded) in new[]
                 { ("saved-high", "p-rug", 50m, "inr"), ("saved-low", "p-rug", 35m, "INR"),
                   ("saved-same", "p-rug", 40m, "INR"), ("other", "p-vase", 90m, "INR"),
                   ("currency-changed", "p-rug", 5000m, "USD"), ("legacy", "p-rug", 5000m, (string?)null),
                   ("empty-currency", "p-rug", 5000m, ""), ("blank-currency", "p-rug", 5000m, " ") })
        {
            await wishLists.UpsertAsync(new WishList
            {
                Id = userId,
                UserId = userId,
                Items =
                {
                    new WishListItem { ProductId = $"p-lamp-{userId}", Name = "Lamp", PriceWhenAdded = 10m },
                    new WishListItem { ProductId = productId, Name = productId, PriceWhenAdded = priceWhenAdded, CurrencyWhenAdded = currencyWhenAdded }
                }
            });
        }
        var drop = new ProductPriceDrop("drop-1", "p-rug", "Rug", 50m, 40m, "INR");
        Task<int> AlertAsync(ProductPriceDrop d) => WishListPriceAlerts.PublishAsync(d, wishLists, CatalogClientOver(catalog), events, CancellationToken.None);

        var delivered = await AlertAsync(drop);
        var redelivered = await AlertAsync(drop);
        var otherCurrency = await AlertAsync(drop with { EventId = "drop-2", Currency = "USD" });
        rug.Price = 38m;
        var superseded = await AlertAsync(drop);
        var deleted = await AlertAsync(drop with { ProductId = "p-gone" });
        catalog.Down = true;
        var unverified = await AlertAsync(drop with { EventId = "drop-3", Price = 30m });

        Assert.Equal((1, 1, 0, 0, 0, 3), (delivered, redelivered, otherCurrency, superseded, deleted, unverified));
        var alerts = events.Events;
        Assert.All(alerts, alert => Assert.Equal(Topics.WishListPriceDropped, alert.Topic));
        Assert.Equal(new[] { "saved-high", "saved-high" }, alerts.Take(2).Select(alert => alert.Key));
        Assert.Equal(WishListPriceAlerts.AlertId("drop-1", "saved-high"), alerts[0].Payload.GetProperty("eventId").GetString());
        Assert.Equal(alerts[0].Payload.GetRawText(), alerts[1].Payload.GetRawText());
        Assert.Equal(
            ("saved-high", "p-rug", "Wool rug", 40m, 50m, "INR"),
            (alerts[0].Payload.GetProperty("userId").GetString(), alerts[0].Payload.GetProperty("productId").GetString(),
                alerts[0].Payload.GetProperty("productName").GetString(), alerts[0].Payload.GetProperty("price").GetDecimal(),
                alerts[0].Payload.GetProperty("priceWhenAdded").GetDecimal(), alerts[0].Payload.GetProperty("currency").GetString()));
        Assert.Equal(new[] { "saved-high", "saved-low", "saved-same" }, alerts.Skip(2).Select(alert => alert.Key).Order());
        Assert.All(alerts.Skip(2), alert => Assert.Equal("Rug", alert.Payload.GetProperty("productName").GetString()));
    }

    [Fact]
    public async Task A_catalog_price_cut_alerts_each_shopper_who_saved_the_product_at_a_higher_price()
    {
        var events = new CapturingPublisher();
        using var catalog = TestHosts.Create<CatalogService>(services =>
            services.Route<OrderClient>(() => new StubHttpMessageHandler(HttpStatusCode.OK, "[]")));
        using var catalogClient = catalog.CreateClient();
        using var cartService = TestHosts.Create<CartService>(services =>
        {
            services.AddSingleton<ICacheService, PassThroughCache>();
            services.AddSingleton<IEventPublisher>(events);
            services.Route<CatalogClient>(() => catalog.Server.CreateHandler());
        });
        using var client = cartService.CreateClient();
        var created = await catalogClient.PostAsJsonAsync("/api/products", new Product
        {
            Name = "Brass lamp",
            Price = 80m,
            Currency = "INR",
            Stock = 5,
            VendorId = SeedData.VendorAuroraId
        }, ServiceDefaults.JsonOptions);
        var lamp = (await created.Content.ReadFromJsonAsync<Product>(ServiceDefaults.JsonOptions))!;
        var early = $"user-{Guid.NewGuid():N}";
        var late = $"user-{Guid.NewGuid():N}";
        async Task SaveAsync(string userId)
            => (await client.PostAsJsonAsync($"/api/wishlist/{userId}/items", new { productId = lamp.Id })).EnsureSuccessStatusCode();
        async Task RepriceAsync(decimal price)
        {
            lamp.Price = price;
            (await catalogClient.PutAsJsonAsync($"/api/products/{lamp.Id}", lamp, ServiceDefaults.JsonOptions)).EnsureSuccessStatusCode();
        }

        await SaveAsync(early);
        await RepriceAsync(60m);
        await SaveAsync(late);
        await RepriceAsync(70m);
        await RepriceAsync(50m);

        Assert.Equal(
            new[] { (early, 60m, 80m), (early, 50m, 80m), (late, 50m, 60m) },
            events.Events
                .Where(e => e.Topic == Topics.WishListPriceDropped)
                .Select(e => (e.Key, e.Payload.GetProperty("price").GetDecimal(), e.Payload.GetProperty("priceWhenAdded").GetDecimal()))
                .OrderByDescending(alert => alert.Item2)
                .ThenByDescending(alert => alert.Item3));
    }

    [Fact]
    public async Task In_memory_moves_survive_failures_concurrency_and_readding()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await ExerciseMoveRecoveryAsync(
            new InMemoryDocumentRepository<CartEntity>($"carts-{suffix}"),
            new InMemoryDocumentRepository<WishList>($"wishlists-{suffix}"));
    }

    [DiscoveryTests.MongoFact]
    public async Task Mongo_moves_survive_failures_concurrency_and_readding()
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable("NAKSHATRA_TEST_MONGO"));
        var name = $"nakshatra_cart_{Guid.NewGuid():N}";
        var database = client.GetDatabase(name);
        try
        {
            var carts = new MongoDocumentRepository<CartEntity>(database, "carts");
            var lists = new MongoDocumentRepository<WishList>(database, "wishlists");
            await ExerciseMoveRecoveryAsync(carts, lists);
            var user = $"legacy-{Guid.NewGuid():N}";
            await carts.UpsertAsync(new CartEntity { Id = user, UserId = user });
            await lists.UpsertAsync(new WishList
            {
                Id = user, UserId = user,
                Items = { new WishListItem { ProductId = "legacy-product" } }
            });
            var filter = Builders<BsonDocument>.Filter.Eq("_id", user);
            await database.GetCollection<BsonDocument>("carts").UpdateOneAsync(filter, Builders<BsonDocument>.Update.Unset("Revision").Unset("AppliedWishListMoves"));
            await database.GetCollection<BsonDocument>("wishlists").UpdateOneAsync(filter, Builders<BsonDocument>.Update.Unset("Revision").Unset("Items.0.EntryId"));
            using var host = TestHosts.Create<CartService>(services =>
            {
                services.AddSingleton<ICacheService, PassThroughCache>();
                services.Route<CatalogClient>(() => new LambdaHttpMessageHandler(
                    new FakeCatalog(new Product { Id = "legacy-product", Name = "Legacy", Price = 1m, Stock = 5 }).Respond));
                services.AddSingleton<IDocumentRepository<CartEntity>>(carts);
                services.AddSingleton<IDocumentRepository<WishList>>(lists);
            });
            using var http = host.CreateClient();
            (await http.PostAsync($"/api/wishlist/{user}/items/legacy-product/move-to-cart", null)).EnsureSuccessStatusCode();
            Assert.Equal(1, Assert.Single((await carts.GetAsync(user))!.Items).Quantity);
            Assert.Empty((await lists.GetAsync(user))!.Items);
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    private static async Task ExerciseMoveRecoveryAsync(
        IDocumentRepository<CartEntity> cartStore, IDocumentRepository<WishList> wishStore)
    {
        var cartFault = new FaultingRepository<CartEntity>(cartStore);
        var wishFault = new FaultingRepository<WishList>(wishStore);
        var product = new Product { Id = "recovery-product", Name = "Product", Price = 12m, Stock = 10 };
        var otherProduct = new Product { Id = "recovery-other", Name = "Other", Price = 8m, Stock = 10 };
        var catalog = new FakeCatalog(product, otherProduct);
        using var host = TestHosts.Create<CartService>(services =>
        {
            services.AddSingleton<ICacheService, PassThroughCache>();
            services.Route<CatalogClient>(() => new LambdaHttpMessageHandler(catalog.Respond));
            services.AddSingleton<IDocumentRepository<CartEntity>>(cartFault);
            services.AddSingleton<IDocumentRepository<WishList>>(wishFault);
        });
        using var client = host.CreateClient();

        foreach (var fault in new[] { "cart-after", "wish-before", "wish-after" })
        {
            var user = $"user-{Guid.NewGuid():N}";
            var path = $"/api/wishlist/{user}/items/{product.Id}/move-to-cart";
            await cartStore.UpsertAsync(new CartEntity
            {
                Id = user, UserId = user,
                Items = { new CartItem { ProductId = product.Id, Quantity = 3 } }
            });
            (await client.PostAsJsonAsync($"/api/wishlist/{user}/items", new { productId = product.Id })).EnsureSuccessStatusCode();
            if (fault == "cart-after") cartFault.FailAfter = true;
            if (fault == "wish-before") wishFault.FailBefore = true;
            if (fault == "wish-after") wishFault.FailAfter = true;
            try { await client.PostAsync(path, null); } catch (HttpRequestException) { } catch (InvalidOperationException) { }
            Assert.False(cartFault.FailAfter);
            Assert.False(wishFault.FailBefore);
            Assert.False(wishFault.FailAfter);
            if (fault == "cart-after") catalog.Down = true;
            var retry = await client.PostAsync(path, null);
            catalog.Down = false;
            Assert.Contains(retry.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound });
            Assert.Equal(4, Assert.Single((await cartStore.GetAsync(user))!.Items).Quantity);
            Assert.Empty((await wishStore.GetAsync(user))!.Items);

            // A new entry for the same product is a new move, not a retry.
            (await client.PostAsJsonAsync($"/api/wishlist/{user}/items", new { productId = product.Id })).EnsureSuccessStatusCode();
            (await client.PostAsync(path, null)).EnsureSuccessStatusCode();
            Assert.Equal(5, Assert.Single((await cartStore.GetAsync(user))!.Items).Quantity);
        }

        var concurrentUser = $"user-{Guid.NewGuid():N}";
        var url = $"/api/wishlist/{concurrentUser}/items/{product.Id}/move-to-cart";
        (await client.PostAsJsonAsync($"/api/wishlist/{concurrentUser}/items", new { productId = product.Id })).EnsureSuccessStatusCode();
        cartFault.SynchronizeNextTwoWrites();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.PostAsync(url, null)));
        Assert.Equal(1, Assert.Single((await cartStore.GetAsync(concurrentUser))!.Items).Quantity);
        Assert.Empty((await wishStore.GetAsync(concurrentUser))!.Items);

        var mixedUser = $"user-{Guid.NewGuid():N}";
        await client.PostAsJsonAsync($"/api/wishlist/{mixedUser}/items", new { productId = product.Id });
        await client.PostAsJsonAsync($"/api/wishlist/{mixedUser}/items", new { productId = otherProduct.Id });
        cartFault.SynchronizeNextTwoWrites();
        await Task.WhenAll(
            client.PostAsync($"/api/wishlist/{mixedUser}/items/{product.Id}/move-to-cart", null),
            client.PostAsync($"/api/wishlist/{mixedUser}/items/{otherProduct.Id}/move-to-cart", null));
        var mixed = (await cartStore.GetAsync(mixedUser))!;
        Assert.Equal(2, mixed.Items.Count);
        Assert.All(mixed.Items, item => Assert.Equal(1, item.Quantity));
        Assert.Empty((await wishStore.GetAsync(mixedUser))!.Items);

        var legacyUser = $"user-{Guid.NewGuid():N}";
        await wishStore.UpsertAsync(new WishList
        {
            Id = legacyUser, UserId = legacyUser,
            Items = { new WishListItem { ProductId = product.Id } }
        });
        (await client.PostAsync($"/api/wishlist/{legacyUser}/items/{product.Id}/move-to-cart", null)).EnsureSuccessStatusCode();
        Assert.Equal(1, Assert.Single((await cartStore.GetAsync(legacyUser))!.Items).Quantity);
    }

    private sealed class FaultingRepository<T>(IDocumentRepository<T> inner) : IDocumentRepository<T> where T : class, IEntity
    {
        public bool FailBefore { get; set; }
        public bool FailAfter { get; set; }
        private TaskCompletionSource? _writeGate;
        private int _writeCount;
        public void SynchronizeNextTwoWrites()
        {
            _writeCount = 0;
            _writeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public Task<T?> GetAsync(string id, CancellationToken ct = default) => inner.GetAsync(id, ct);
        public Task<IReadOnlyList<T>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);
        public Task<IReadOnlyList<T>> FindAsync(Expression<Func<T, bool>> predicate, CancellationToken ct = default) => inner.FindAsync(predicate, ct);
        public Task<T> UpsertAsync(T entity, CancellationToken ct = default) => inner.UpsertAsync(entity, ct);
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => inner.DeleteAsync(id, ct);
        public Task<bool> TryCreateAsync(T entity, CancellationToken ct = default) => Write(() => inner.TryCreateAsync(entity, ct));
        public Task<bool> TryReplaceAsync(Expression<Func<T, bool>> predicate, T entity, CancellationToken ct = default)
            => Write(() => inner.TryReplaceAsync(predicate, entity, ct));

        private async Task<bool> Write(Func<Task<bool>> write)
        {
            var gate = _writeGate;
            if (gate is not null)
            {
                if (Interlocked.Increment(ref _writeCount) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            if (FailBefore) { FailBefore = false; throw new InvalidOperationException("Injected before write."); }
            var result = await write();
            if (FailAfter) { FailAfter = false; throw new InvalidOperationException("Injected after write."); }
            return result;
        }
    }

    private static WebApplicationFactory<CartService> CartServiceOver(FakeCatalog catalog, IEventPublisher? events = null)
        => TestHosts.Create<CartService>(services =>
        {
            services.AddSingleton<ICacheService, PassThroughCache>();
            services.Route<CatalogClient>(() => new LambdaHttpMessageHandler(catalog.Respond));
            if (events is not null) services.AddSingleton(events);
        });

    private static CatalogClient CatalogClientOver(FakeCatalog catalog)
        => new(new HttpClient(new LambdaHttpMessageHandler(catalog.Respond)), new PassThroughCache(),
            new ConfigurationBuilder().Build(), NullLogger<CatalogClient>.Instance);

    private static Task<HttpResponseMessage> BulkAddAsync(HttpClient client, string userId, params (string ProductId, int Quantity)[] lines)
        => client.PostAsJsonAsync($"/api/cart/{userId}/items/bulk", new { items = lines.Select(l => new { productId = l.ProductId, quantity = l.Quantity }) });

    /// <summary>A catalog whose products and availability the test can change between calls.</summary>
    private sealed class FakeCatalog(params Product[] products)
    {
        public bool Down { get; set; }

        public HttpResponseMessage Respond(HttpRequestMessage request)
        {
            if (Down)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/products")
            {
                return TestHosts.Json(products);
            }

            var product = products.FirstOrDefault(p => path == $"/api/products/{p.Id}");
            return product is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : TestHosts.Json(product);
        }
    }
}
