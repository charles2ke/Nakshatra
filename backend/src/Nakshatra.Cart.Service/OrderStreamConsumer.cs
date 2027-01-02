using System.Text.Json;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Cart.Service;

/// <summary>
/// Takes the ordered quantities out of the customer's cart when an order is streamed on
/// <c>orders.created</c>. Anything added to the cart after checkout started is kept, and
/// "Buy Now" orders, which bypass the cart, leave it untouched.
/// </summary>
public class OrderStreamConsumer : EventConsumerBackgroundService
{
    public OrderStreamConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<OrderStreamConsumer> logger)
        : base(subscriber, serviceProvider, logger)
    {
    }

    protected override string Topic => Topics.OrdersCreated;

    protected override string ConsumerGroup => "cart-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        var order = envelope.As<Order>();
        if (order is null || string.IsNullOrWhiteSpace(order.UserId))
        {
            return;
        }

        if (!order.BuyNow)
        {
            // Order.Id has a generated default, so require an identity actually present in the event.
            using var payload = JsonDocument.Parse(envelope.Payload);
            if (!payload.RootElement.TryGetProperty(nameof(Order.Id), out var id)
                || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
                throw new InvalidOperationException("An order id is required for cart cleanup.");

            var repo = scopedServices.GetRequiredService<IDocumentRepository<Nakshatra.Shared.Models.Cart>>();
            await ShoppingState.ChangeCartAsync(repo, order.UserId, true, cart =>
            {
                if (cart.AppliedOrders.Contains(order.Id)) return StateChange.Unchanged;
                foreach (var line in order.Items)
                {
                    var item = cart.Items.FirstOrDefault(i => i.ProductId == line.ProductId);
                    if (item is null) continue;
                    item.Quantity -= line.Quantity;
                    if (item.Quantity <= 0) cart.Items.Remove(item);
                }
                cart.AppliedOrders.Add(order.Id);
                return StateChange.Changed;
            }, ct);
        }

        await scopedServices.GetRequiredService<CheckoutRecovery>().OrderPlacedAsync(order, DateTime.UtcNow, ct);
    }
}
