using System.Text.Json.Serialization;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Analytics.Service;

/// <summary>What the reports need to know about an order.</summary>
public class OrderFact : IEntity
{
    public string Id { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    /// <summary>Length of the order history this was taken from; an order only ever gains entries.</summary>
    public int Version { get; set; }
    public bool Paid { get; set; }
    public bool Delivered { get; set; }
    public bool Returned { get; set; }
    /// <summary>Paid for, but the money went back because the order was cancelled or returned.</summary>
    public bool Refunded { get; set; }
    public List<OrderFactLine> Lines { get; set; } = new();

    public static OrderFact From(Order order)
    {
        bool Reached(OrderStatus status) => order.Status == status || order.History.Any(h => h.Status == status);
        var paid = Reached(OrderStatus.Paid) || order.HasShipped();
        return new OrderFact
        {
            Id = order.Id,
            UserId = order.UserId,
            Currency = order.Currency,
            CreatedAt = order.CreatedAt,
            Version = order.History.Count,
            Paid = paid,
            Delivered = Reached(OrderStatus.Delivered),
            Returned = Reached(OrderStatus.ReturnRequested) || Reached(OrderStatus.Returned),
            Refunded = paid && order.Status is (OrderStatus.Cancelled or OrderStatus.Returned),
            Lines = order.Items.Select(i => new OrderFactLine
            {
                ProductId = i.ProductId,
                Name = i.Name,
                VendorId = i.VendorId ?? string.Empty,
                Quantity = i.Quantity,
                Amount = i.Price * i.Quantity
            }).ToList()
        };
    }
}

public class OrderFactLine
{
    public string ProductId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string VendorId { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>A shopper put a product in the cart on a given day.</summary>
public class CartActivity : IEntity
{
    public string Id { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string VendorId { get; set; } = string.Empty;
    public DateTime Day { get; set; }
}

/// <summary>Keeps the order facts current, whatever order the two order topics are delivered in.</summary>
public abstract class OrderFactConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger logger)
    : EventConsumerBackgroundService(subscriber, serviceProvider, logger)
{
    protected override string ConsumerGroup => "analytics-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        if (envelope.As<Order>() is not { Id.Length: > 0 } order)
        {
            return;
        }

        var facts = scopedServices.GetRequiredService<IDocumentRepository<OrderFact>>();
        var fact = OrderFact.From(order);
        if (!await facts.TryCreateAsync(fact, ct))
        {
            var (id, version) = (fact.Id, fact.Version);
            await facts.TryReplaceAsync(f => f.Id == id && f.Version < version, fact, ct);
        }
    }
}

public class OrderCreatedConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<OrderCreatedConsumer> logger)
    : OrderFactConsumer(subscriber, serviceProvider, logger)
{
    protected override string Topic => Topics.OrdersCreated;
}

public class OrderStatusConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<OrderStatusConsumer> logger)
    : OrderFactConsumer(subscriber, serviceProvider, logger)
{
    protected override string Topic => Topics.OrdersStatusChanged;
}

public class CartActivityConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<CartActivityConsumer> logger)
    : EventConsumerBackgroundService(subscriber, serviceProvider, logger)
{
    protected override string Topic => Topics.CartItemAdded;

    protected override string ConsumerGroup => "analytics-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        if (envelope.As<CartItemAdded>() is not { UserId.Length: > 0, ProductId.Length: > 0, OccurredAt: not null } added)
        {
            return;
        }

        var day = added.OccurredAt.Value.UtcDateTime.Date;
        await scopedServices.GetRequiredService<IDocumentRepository<CartActivity>>().TryCreateAsync(new CartActivity
        {
            Id = $"{added.UserId}|{added.ProductId}|{day:yyyyMMdd}",
            UserId = added.UserId,
            VendorId = added.VendorId ?? string.Empty,
            Day = day
        }, ct);
    }

    private sealed record CartItemAdded(
        [property: JsonPropertyName("userId")] string? UserId,
        [property: JsonPropertyName("productId")] string? ProductId,
        [property: JsonPropertyName("vendorId")] string? VendorId,
        [property: JsonPropertyName("occurredAt")] DateTimeOffset? OccurredAt);
}
