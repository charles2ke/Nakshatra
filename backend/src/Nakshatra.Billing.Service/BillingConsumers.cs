using System.Globalization;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

/// <summary>
/// Raises a draft invoice as soon as an order is streamed on <c>orders.created</c>.
/// </summary>
public class OrderStreamConsumer : EventConsumerBackgroundService
{
    public OrderStreamConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<OrderStreamConsumer> logger)
        : base(subscriber, serviceProvider, logger)
    {
    }

    protected override string Topic => Topics.OrdersCreated;

    protected override string ConsumerGroup => "billing-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        var order = envelope.As<Order>();
        if (order is null)
        {
            return;
        }

        var repo = scopedServices.GetRequiredService<IDocumentRepository<Invoice>>();
        await InvoiceFactory.EnsureInvoiceAsync(repo, order, ct);
    }
}

/// <summary>
/// Marks the invoice as paid when the payment service reports a captured payment.
/// </summary>
public class PaymentStreamConsumer : EventConsumerBackgroundService
{
    public PaymentStreamConsumer(IEventSubscriber subscriber, IServiceProvider serviceProvider, ILogger<PaymentStreamConsumer> logger)
        : base(subscriber, serviceProvider, logger)
    {
    }

    protected override string Topic => Topics.PaymentsCompleted;

    protected override string ConsumerGroup => "billing-service";

    protected override async Task HandleAsync(EventEnvelope envelope, IServiceProvider scopedServices, CancellationToken ct)
    {
        var payment = envelope.As<Payment>();
        if (payment is null)
        {
            return;
        }

        var repo = scopedServices.GetRequiredService<IDocumentRepository<Invoice>>();
        var invoice = (await repo.FindAsync(i => i.OrderId == payment.OrderId, ct)).FirstOrDefault();

        if (invoice is null)
        {
            var order = await scopedServices.GetRequiredService<OrderClient>().GetOrderAsync(payment.OrderId, ct);
            if (order is null)
            {
                return;
            }

            invoice = await InvoiceFactory.EnsureInvoiceAsync(repo, order, ct);
        }

        invoice.Paid = payment.Status == PaymentStatus.Captured;
        await repo.UpsertAsync(invoice, ct);
    }
}

public static class InvoiceFactory
{
    public static async Task<Invoice> EnsureInvoiceAsync(IDocumentRepository<Invoice> repo, Order order, CancellationToken ct = default)
    {
        var existing = (await repo.FindAsync(i => i.OrderId == order.Id, ct)).FirstOrDefault();
        if (existing is not null)
        {
            return existing;
        }

        var lines = order.Items
            .Select(i => new InvoiceLine { Description = $"{i.Name} x{i.Quantity}{DescribeConversion(i)}", Amount = i.Price * i.Quantity })
            .ToList();
        if (order.Discount > 0)
        {
            var description = !string.IsNullOrWhiteSpace(order.CouponCode) ? $"Discount ({order.CouponCode})"
                : string.IsNullOrWhiteSpace(order.SubscriptionId) ? "Discount" : "Subscription discount";
            lines.Add(new InvoiceLine { Description = description, Amount = -order.Discount });
        }

        if (order.ShippingFee > 0)
        {
            lines.Add(new InvoiceLine { Description = $"Shipping ({order.DeliverySpeed})", Amount = order.ShippingFee });
        }

        if (order.GiftWrapFee > 0)
        {
            lines.Add(new InvoiceLine { Description = "Gift wrap", Amount = order.GiftWrapFee });
        }

        if (order.TaxLines.Count == 0)
        {
            lines.Add(new InvoiceLine { Description = "Tax", Amount = order.Tax });
        }

        lines.AddRange(order.TaxLines.Select(tax => new InvoiceLine { Description = DescribeTax(tax), Amount = tax.Amount }));

        var invoice = new Invoice
        {
            OrderId = order.Id,
            UserId = order.UserId,
            Currency = order.Currency,
            Subtotal = order.Subtotal,
            Tax = order.Tax,
            Total = order.Total,
            Lines = lines,
            TaxLines = order.TaxLines,
            TaxCountry = order.TaxCountry,
            TaxRegion = order.TaxRegion
        };

        await repo.UpsertAsync(invoice, ct);
        return invoice;
    }

    private static string DescribeConversion(CartItem item) =>
        item is { OriginalPrice: { } price, ExchangeRate: { } rate }
            ? string.Create(CultureInfo.InvariantCulture, $" ({price:0.00} {item.OriginalCurrency} each at {rate:0.######})")
            : string.Empty;

    /// <summary>The default rate has no jurisdiction and keeps its plain "Tax" line.</summary>
    private static string DescribeTax(TaxLine tax) =>
        tax.Jurisdiction.Length == 0
            ? tax.Name
            : string.Create(CultureInfo.InvariantCulture, $"{tax.Name} {tax.Rate * 100:0.###}% ({tax.Jurisdiction})");
}
