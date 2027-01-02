using Nakshatra.Shared.Http;
using Nakshatra.Shared.Messaging;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

/// <summary>Why a checkout was turned down, in the shape the endpoints return it.</summary>
public record CheckoutFailure(int StatusCode, object Body, string Error)
{
    public static CheckoutFailure BadRequest(string error) => new(StatusCodes.Status400BadRequest, new { error }, error);

    public static CheckoutFailure Unavailable(string error) => new(StatusCodes.Status503ServiceUnavailable, new { error }, error);

    public IResult ToResult() => Results.Json(Body, statusCode: StatusCode);
}

public record PricedCheckout(
    List<CartItem> Items,
    CheckoutMoney Money,
    CouponEvaluation? Coupon,
    DeliverySpeed Speed,
    PriceBreakdown Price,
    IReadOnlyList<DeliveryOption> DeliveryOptions,
    decimal FreeShippingThreshold);

/// <summary>The subscription cycle an order is placed for. The order id is derived from it, so a cycle is only ordered once.</summary>
public record SubscriptionOrder(string SubscriptionId, string OrderId, decimal DiscountPercent);

/// <summary>
/// Prices and places orders. Quotes, shopper orders and subscription renewals all go through here, so what a
/// shopper is quoted is what they are charged.
/// </summary>
public class OrderCheckout(
    IDocumentRepository<Order> orders,
    IDocumentRepository<Coupon> coupons,
    CatalogClient catalog,
    CurrencyConverter converter,
    OrderPricing pricing,
    IEventPublisher publisher)
{
    public async Task<(PricedCheckout? Priced, CheckoutFailure? Failure)> PriceAsync(
        CreateOrderRequest request, DateTime now, CancellationToken ct, decimal subscriptionDiscountPercent = 0)
    {
        var (items, money, failure) = await PriceLinesAsync(request.Items, request.Currency, ct);
        if (money is null)
        {
            return (null, failure);
        }

        var subtotal = items.Sum(i => i.Price * i.Quantity);
        var coupon = string.IsNullOrWhiteSpace(request.CouponCode)
            ? null
            : await Coupons.EvaluateAsync(coupons, Coupons.Normalize(request.CouponCode), subtotal, money, ct);
        var discount = subscriptionDiscountPercent > 0
            ? Math.Round(subtotal * subscriptionDiscountPercent / 100m, money.Decimals)
            : coupon?.Discount ?? 0m;
        var speed = request.DeliverySpeed ?? DeliverySpeed.Standard;
        var price = pricing.Price(subtotal, discount, speed, request.GiftWrap, money, request.Country, request.Region, now);
        return (new PricedCheckout(
            items, money, coupon, speed, price,
            pricing.Options(subtotal - discount, money, now),
            money.FromBase(pricing.FreeShippingThreshold)), null);
    }

    public async Task<(Order? Order, CheckoutFailure? Failure)> PlaceAsync(
        CreateOrderRequest request, SubscriptionOrder? subscription, CancellationToken ct)
    {
        if (subscription is not null && await orders.GetAsync(subscription.OrderId, ct) is { } alreadyPlaced)
        {
            return (alreadyPlaced, null);
        }

        var createdAt = DateTime.UtcNow;
        var (priced, failure) = await PriceAsync(request, createdAt, ct, subscription?.DiscountPercent ?? 0);
        if (priced is null)
        {
            return (null, failure);
        }

        if (priced.Coupon is { Applied: false } rejected)
        {
            return (null, CheckoutFailure.BadRequest(rejected.Error!));
        }

        var price = priced.Price;
        var order = new Order
        {
            UserId = request.UserId!,
            Items = priced.Items,
            Currency = priced.Money.Currency,
            ShippingAddress = request.ShippingAddress ?? string.Empty,
            CreatedAt = createdAt,
            DeliverySpeed = priced.Speed,
            GiftWrap = request.GiftWrap,
            GiftMessage = request.GiftMessage?.Trim() ?? string.Empty,
            BuyNow = request.BuyNow,
            Subtotal = price.Subtotal,
            Discount = price.Discount,
            CouponCode = priced.Coupon?.Code ?? string.Empty,
            ShippingFee = price.ShippingFee,
            GiftWrapFee = price.GiftWrapFee,
            Tax = price.Tax,
            TaxLines = price.Taxes.Lines.ToList(),
            TaxCountry = price.Taxes.Country,
            TaxRegion = price.Taxes.Region,
            Total = price.Total,
            EstimatedDelivery = price.EstimatedDelivery,
            Status = OrderStatus.AwaitingPayment
        };
        if (subscription is not null)
        {
            order.Id = subscription.OrderId;
            order.SubscriptionId = subscription.SubscriptionId;
        }

        order.History.Add(new OrderStatusChange { Status = OrderStatus.Created, Note = "Order created." });
        order.History.Add(new OrderStatusChange { Status = OrderStatus.AwaitingPayment, Note = "Awaiting payment authorization." });

        // Reserve before persisting so an order is never accepted for stock that does not exist.
        var reserved = new List<CartItem>();
        foreach (var item in order.Items)
        {
            var reservation = await catalog.ReserveStockAsync(item.ProductId, item.Quantity, ct);
            if (!reservation.Succeeded)
            {
                await catalog.ReleaseStockAsync(reserved);
                return (null, Describe(reservation, item));
            }

            reserved.Add(item);
        }

        bool created;
        try
        {
            created = await orders.TryCreateAsync(order, ct);
        }
        catch
        {
            await catalog.ReleaseStockAsync(reserved);
            throw;
        }

        if (!created)
        {
            // Another instance placed this subscription cycle in the meantime.
            await catalog.ReleaseStockAsync(reserved);
            return (await orders.GetAsync(order.Id, ct), null);
        }

        await publisher.PublishAsync(Topics.OrdersCreated, order.Id, order, ct);
        return (order, null);
    }

    private static CheckoutFailure Describe(StockReservationResult reservation, CartItem item)
    {
        switch (reservation.Status)
        {
            case StockReservationStatus.InsufficientStock:
                var error = reservation.Available > 0
                    ? $"Only {reservation.Available} of '{item.Name}' left in stock."
                    : $"'{item.Name}' is out of stock.";
                return new CheckoutFailure(StatusCodes.Status409Conflict, new { error, productId = item.ProductId, available = reservation.Available }, error);
            case StockReservationStatus.ProductNotFound:
                return CheckoutFailure.BadRequest($"Product '{item.ProductId}' was not found.");
            default:
                return CheckoutFailure.Unavailable("Stock could not be reserved right now. Please try again.");
        }
    }

    /// <summary>
    /// Prices each line from the catalog; the client's prices are never trusted. Lines are charged in one
    /// currency: theirs when they all share it, otherwise the one the shopper chose, converting the others.
    /// </summary>
    private async Task<(List<CartItem> Items, CheckoutMoney? Money, CheckoutFailure? Failure)> PriceLinesAsync(
        List<CreateOrderLine> lines, string? requestedCurrency, CancellationToken ct)
    {
        var items = new List<CartItem>();
        foreach (var line in lines)
        {
            var lookup = await catalog.LookupProductAsync(line.ProductId, ct);
            if (lookup.Status == ProductLookupStatus.Unavailable)
            {
                return (items, null, CheckoutFailure.Unavailable("The catalog could not be reached right now. Please try again."));
            }

            if (lookup.Product is not { } product)
            {
                return (items, null, CheckoutFailure.BadRequest($"Product '{line.ProductId}' was not found."));
            }

            if (CurrencyConverter.DecimalsOf(product.Currency) == 0 && product.Price != decimal.Truncate(product.Price))
            {
                return (items, null, CheckoutFailure.BadRequest(
                    $"Product '{product.Id}' has a fractional price in zero-decimal currency '{product.Currency}'."));
            }

            items.Add(new CartItem
            {
                ProductId = product.Id,
                Name = product.Name,
                Price = product.Price,
                Currency = product.Currency,
                Quantity = line.Quantity,
                VendorId = product.VendorId
            });
        }

        var currencies = items.Select(i => i.Currency ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var chosen = requestedCurrency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(chosen))
        {
            return currencies.Count > 1
                ? (items, null, CheckoutFailure.BadRequest(
                    $"Items priced in different currencies ({string.Join(", ", currencies)}) cannot be ordered together without choosing a currency to pay in."))
                : (items, CheckoutMoney.Unconverted(currencies[0]), null);
        }

        if (currencies.Count == 1 && string.Equals(currencies[0], chosen, StringComparison.OrdinalIgnoreCase))
        {
            return (items, CheckoutMoney.Unconverted(currencies[0]), null);
        }

        if (currencies.Append(chosen).FirstOrDefault(c => !converter.Supports(c)) is { } unsupported)
        {
            return (items, null, CheckoutFailure.BadRequest($"Prices cannot be converted: there is no exchange rate for '{unsupported}'."));
        }

        foreach (var item in items)
        {
            converter.Convert(item, chosen);
        }

        return (items, converter.MoneyFor(chosen), null);
    }
}
