using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Nakshatra.Cart.Service;
using Nakshatra.Notification.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;
using CartService = Nakshatra.Cart.Service.ServiceMarker;
using CatalogService = Nakshatra.Catalog.Service.ServiceMarker;
using OrderEntity = Nakshatra.Shared.Models.Order;

namespace Nakshatra.Tests;

/// <summary>Abandoned checkouts: one reminder each, and none once the order completes.</summary>
public class CheckoutRecoveryTests : IDisposable
{
    private readonly CapturingPublisher _publisher = new();
    private readonly string _userId = $"user-{Guid.NewGuid():N}";
    private readonly WebApplicationFactory<CatalogService> _catalog = TestHosts.Create<CatalogService>();
    private readonly WebApplicationFactory<CartService> _cart;
    private readonly HttpClient _client;

    public CheckoutRecoveryTests()
    {
        _cart = TestHosts.Create<CartService>(services =>
        {
            services.Route<CatalogClient>(() => _catalog.Server.CreateHandler());
            services.Route<RecommendationClient>(() => new LambdaHttpMessageHandler(_ => TestHosts.Json(Array.Empty<Product>())));
            services.AddSingleton<IEventPublisher>(_publisher);
        });
        _client = _cart.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _cart.Dispose();
        _catalog.Dispose();
    }

    [Fact]
    public async Task An_abandoned_cart_checkout_is_followed_up_once()
    {
        var product = await AddToCartAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await StartCheckoutAsync()).StatusCode);

        await NotifyAsync(DateTime.UtcNow.AddMinutes(30));
        Assert.Empty(Reminders());

        await NotifyAsync(DateTime.UtcNow.AddMinutes(61));
        await NotifyAsync(DateTime.UtcNow.AddDays(1));
        var reminder = Assert.Single(Reminders());
        Assert.Contains(product.Name, reminder.GetProperty("summary").GetString());
        Assert.Equal("/checkout", reminder.GetProperty("resumePath").GetString());

        // Coming back to the same checkout and then placing its order does not earn a second one.
        await StartCheckoutAsync();
        var order = NewOrder(product);
        await RecoverAsync(r => r.OrderPlacedAsync(order, DateTime.UtcNow, CancellationToken.None));
        await NotifyAsync(DateTime.UtcNow.AddDays(2));
        Assert.Single(Reminders());
    }

    [Fact]
    public async Task Unpaid_orders_are_followed_up_with_a_link_to_the_order()
    {
        var order = NewOrder(await AddToCartAsync());
        await StartCheckoutAsync();
        await RecoverAsync(r => r.OrderPlacedAsync(order, DateTime.UtcNow, CancellationToken.None));

        await NotifyAsync(DateTime.UtcNow.AddHours(2));

        Assert.Equal($"/checkout?order={order.Id}", Assert.Single(Reminders()).GetProperty("resumePath").GetString());
    }

    [Theory]
    [InlineData(OrderStatus.Paid)]
    [InlineData(OrderStatus.Cancelled)]
    public async Task Completed_orders_are_not_followed_up_even_when_events_arrive_out_of_order(OrderStatus status)
    {
        var product = await AddToCartAsync();
        var (inOrder, reversed) = (NewOrder(product), NewOrder(product));
        await StartCheckoutAsync();

        await RecoverAsync(r => r.OrderPlacedAsync(inOrder, DateTime.UtcNow, CancellationToken.None));
        inOrder.Status = reversed.Status = status;
        await RecoverAsync(r => r.OrderSettledAsync(inOrder, DateTime.UtcNow, CancellationToken.None));
        await RecoverAsync(r => r.OrderSettledAsync(reversed, DateTime.UtcNow, CancellationToken.None));
        await RecoverAsync(r => r.OrderPlacedAsync(reversed, DateTime.UtcNow, CancellationToken.None));

        await NotifyAsync(DateTime.UtcNow.AddDays(1));
        Assert.Empty(Reminders());
    }

    [Fact]
    public async Task Order_events_reach_the_follow_up()
    {
        var order = NewOrder(await AddToCartAsync());
        var bus = _cart.Services.GetRequiredService<InMemoryEventBus>();
        await StartCheckoutAsync();
        var sessions = _cart.Services.GetRequiredService<IDocumentRepository<CheckoutSession>>();
        // Repeated because consumers subscribe in the background and could miss the first round.
        for (var attempt = 0; attempt < 100 && (await sessions.GetAsync(_userId))!.Status != CheckoutStatus.Closed; attempt++)
        {
            order.Status = OrderStatus.AwaitingPayment;
            await bus.PublishAsync(Topics.OrdersCreated, order.Id, order);
            order.Status = OrderStatus.Paid;
            await bus.PublishAsync(Topics.OrdersStatusChanged, order.Id, order);
            await Task.Delay(50);
        }

        await NotifyAsync(DateTime.UtcNow.AddDays(1));
        Assert.Empty(Reminders());
    }

    [Fact]
    public async Task An_order_without_items_does_not_hold_up_the_other_reminders()
    {
        await RecoverAsync(r => r.OrderPlacedAsync(
            new OrderEntity { UserId = _userId, Status = OrderStatus.AwaitingPayment }, DateTime.UtcNow, CancellationToken.None));
        await AddToCartAsync();
        await StartCheckoutAsync();

        await NotifyAsync(DateTime.UtcNow.AddDays(1));

        Assert.Single(Reminders());
    }

    [Fact]
    public async Task Buy_now_checkouts_resume_the_product_and_emptied_carts_are_left_alone()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await StartCheckoutAsync()).StatusCode);

        var product = await AddToCartAsync();
        await StartCheckoutAsync();
        (await _client.DeleteAsync($"/api/cart/{_userId}/items/{product.Id}")).EnsureSuccessStatusCode();
        await NotifyAsync(DateTime.UtcNow.AddDays(1));
        Assert.Empty(Reminders());

        await _client.PostAsJsonAsync($"/api/cart/{_userId}/checkout", new { buyNowProductId = product.Id, quantity = 2 });
        await NotifyAsync(DateTime.UtcNow.AddDays(1));
        Assert.Equal($"/checkout?buyNow={product.Id}&qty=2", Assert.Single(Reminders()).GetProperty("resumePath").GetString());
    }

    [Fact]
    public void The_reminder_is_an_email_whose_id_makes_redelivery_harmless()
    {
        var payload = JsonSerializer.Serialize(new
        {
            eventId = "checkout-abandoned-1", userId = "u-1", summary = "Lamp", resumePath = "/checkout", resumeUrl = "https://shop.example/checkout"
        });

        var notification = NotificationComposer.Compose(new EventEnvelope(Topics.CheckoutAbandoned, "u-1", payload))!;

        Assert.Equal(("checkout-abandoned-1", "u-1", NotificationChannel.Email), (notification.Id, notification.UserId, notification.Channel));
        Assert.Contains("https://shop.example/checkout", notification.Body);
        Assert.Equal("/checkout", notification.Reference);
    }

    private async Task<Product> AddToCartAsync()
    {
        using var catalogClient = _catalog.CreateClient();
        var created = await catalogClient.PostAsJsonAsync("/api/products", new Product
        {
            Name = $"Recovery {Guid.NewGuid():N}", Category = "Electronics", Price = 10, Stock = 5, VendorId = SeedData.VendorAuroraId
        }, ServiceDefaults.JsonOptions);
        var product = (await created.Content.ReadFromJsonAsync<Product>(ServiceDefaults.JsonOptions))!;
        (await _client.PostAsJsonAsync($"/api/cart/{_userId}/items", new { productId = product.Id, quantity = 1 })).EnsureSuccessStatusCode();
        return product;
    }

    private Task<HttpResponseMessage> StartCheckoutAsync() => _client.PostAsJsonAsync($"/api/cart/{_userId}/checkout", new { });

    private OrderEntity NewOrder(Product product) => new()
    {
        UserId = _userId,
        Status = OrderStatus.AwaitingPayment,
        Items = [new CartItem { ProductId = product.Id, Name = product.Name, Price = product.Price, Quantity = 1 }]
    };

    private Task NotifyAsync(DateTime now) => RecoverAsync(r => r.NotifyAbandonedAsync(now, CancellationToken.None));

    private async Task RecoverAsync(Func<CheckoutRecovery, Task> action)
    {
        using var scope = _cart.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<CheckoutRecovery>());
    }

    // Sessions of other tests share the in-memory store, so only this shopper's reminders count.
    private List<JsonElement> Reminders() => _publisher.Events
        .Where(e => e.Topic == Topics.CheckoutAbandoned && e.Key == _userId)
        .Select(e => e.Payload)
        .ToList();
}
