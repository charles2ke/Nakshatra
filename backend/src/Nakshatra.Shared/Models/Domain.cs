using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace Nakshatra.Shared.Models;

public interface IEntity
{
    string Id { get; set; }
}

public enum Persona
{
    Customer,
    Vendor,
    Admin,
    FulfillmentAgent
}

public class User : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    /// <summary>E.164 phone number used for SMS notifications; empty when the user has not shared one.</summary>
    public string Phone { get; set; } = string.Empty;
    public Persona Persona { get; set; } = Persona.Customer;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Vendor : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public double Rating { get; set; }
    public bool Active { get; set; } = true;
}

public class Product : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string Currency { get; set; } = "USD";
    public int Stock { get; set; }
    public string VendorId { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    /// <summary>Was-price shown struck through; the product is on deal while it is above <see cref="Price"/>.</summary>
    public decimal? ListPrice { get; set; }
    /// <summary>Mean star rating of the product's reviews, maintained by the catalog service.</summary>
    public double AverageRating { get; set; }
    public int ReviewCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UnixEpoch;
    [JsonIgnore]
    public Dictionary<string, int> StockReleaseOperations { get; set; } = new();
    [JsonIgnore]
    public long BackInStockVersion { get; set; }
    [JsonIgnore]
    public string? BackInStockProductName { get; set; }
    [JsonIgnore]
    public int BackInStockQuantity { get; set; }

    public bool IsOnDeal() => ListPrice is { } listPrice && listPrice > Price;
}

public class CartItem
{
    public string ProductId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    /// <summary>ISO 4217 code of <see cref="Price"/>, taken from the product.</summary>
    public string? Currency { get; set; }
    public int Quantity { get; set; }
    /// <summary>Vendor selling the product; null on lines stored before it was recorded.</summary>
    public string? VendorId { get; set; }
    /// <summary>Catalog price before it was converted to the order's currency; null when it was not converted.</summary>
    public decimal? OriginalPrice { get; set; }
    public string? OriginalCurrency { get; set; }
    /// <summary>Units of <see cref="Currency"/> per unit of <see cref="OriginalCurrency"/> used for the conversion.</summary>
    public decimal? ExchangeRate { get; set; }
}

/// <summary>One tax charged on an order, with everything an invoice has to show for it.</summary>
public class TaxLine
{
    /// <summary>Name of the tax, e.g. "VAT" or "CGST".</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Where the tax applies, e.g. "DE" or "US-WA"; empty for the default rate.</summary>
    public string Jurisdiction { get; set; } = string.Empty;
    /// <summary>Rate as a fraction, e.g. 0.19.</summary>
    public decimal Rate { get; set; }
    public decimal TaxableAmount { get; set; }
    public decimal Amount { get; set; }
}

public class Cart : IEntity
{
    // The cart id is the owning user id so a user has exactly one active cart.
    public string Id { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public List<CartItem> Items { get; set; } = new();
    /// <summary>Items set aside to buy later; they are not part of the subtotal or the checkout.</summary>
    public List<CartItem> SavedForLater { get; set; } = new();
    [JsonIgnore]
    public long? Revision { get; set; }
    [JsonIgnore]
    public List<string> AppliedWishListMoves { get; set; } = new();
    [JsonIgnore]
    public List<string> AppliedOrders { get; set; } = new();
    [BsonIgnore]
    public decimal Subtotal => Items.Sum(i => i.Price * i.Quantity);
    /// <summary>
    /// Currency of <see cref="Subtotal"/>; null when the cart is empty or its lines are priced in
    /// different or unknown currencies, which need a chosen currency at checkout.
    /// </summary>
    [BsonIgnore]
    public string? Currency =>
        Items.Count > 0 && Items.All(i => !string.IsNullOrWhiteSpace(i.Currency))
        && Items.Select(i => i.Currency).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? Items[0].Currency : null;
}

public class WishListItem
{
    public string ProductId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>Price when the item was added, so a later price drop can be pointed out.</summary>
    public decimal PriceWhenAdded { get; set; }
    /// <summary>Currency of the saved price; null for legacy entries whose currency is unknown.</summary>
    public string? CurrencyWhenAdded { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;
    [JsonIgnore]
    public string EntryId { get; set; } = string.Empty;
}

public class WishList : IEntity
{
    // The wish list id is the owning user id so a user has exactly one list.
    public string Id { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public List<WishListItem> Items { get; set; } = new();
    [JsonIgnore]
    public long? Revision { get; set; }
}

/// <summary>A saved shipping address in a customer's address book.</summary>
public class Address : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string UserId { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Line1 { get; set; } = string.Empty;
    public string Line2 { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string PostalCode { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

// New values are appended so statuses already stored as numbers keep their meaning.
public enum OrderStatus
{
    Created,
    AwaitingPayment,
    Paid,
    Packed,
    Shipped,
    Delivered,
    Cancelled,
    /// <summary>The customer asked to return a delivered order.</summary>
    ReturnRequested,
    /// <summary>The returned goods were received, restocked and refunded.</summary>
    Returned
}

public enum DeliverySpeed
{
    Standard,
    Expedited,
    OneDay
}

public class OrderStatusChange
{
    public OrderStatus Status { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string Note { get; set; } = string.Empty;
}

public class Order : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string UserId { get; set; } = string.Empty;
    public List<CartItem> Items { get; set; } = new();
    public decimal Subtotal { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "USD";
    public OrderStatus Status { get; set; } = OrderStatus.Created;
    public string ShippingAddress { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<OrderStatusChange> History { get; set; } = new();
    /// <summary>Coupon discount taken off the subtotal before tax.</summary>
    public decimal Discount { get; set; }
    public string CouponCode { get; set; } = string.Empty;
    public DeliverySpeed DeliverySpeed { get; set; } = DeliverySpeed.Standard;
    public decimal ShippingFee { get; set; }
    public DateTime? EstimatedDelivery { get; set; }
    public bool GiftWrap { get; set; }
    public decimal GiftWrapFee { get; set; }
    public string GiftMessage { get; set; } = string.Empty;
    /// <summary>Placed with "Buy Now", bypassing the cart, so the cart must be left untouched.</summary>
    public bool BuyNow { get; set; }
    public string ReturnReason { get; set; } = string.Empty;
    /// <summary>Itemised taxes; they add up to <see cref="Tax"/>. Empty on orders placed before itemisation.</summary>
    public List<TaxLine> TaxLines { get; set; } = new();
    /// <summary>Destination the taxes were calculated for (ISO 3166 country code and region), empty for the default rate.</summary>
    public string TaxCountry { get; set; } = string.Empty;
    public string TaxRegion { get; set; } = string.Empty;
    /// <summary>Subscription that placed the order; empty for orders placed by the shopper.</summary>
    public string SubscriptionId { get; set; } = string.Empty;

    /// <summary>True once the goods have left the warehouse, after which cancelling must not restock them.</summary>
    public bool HasShipped() =>
        Status is OrderStatus.Shipped or OrderStatus.Delivered
        || History.Any(h => h.Status is OrderStatus.Shipped or OrderStatus.Delivered);
}

public enum ShipmentStatus
{
    Pending,
    Packed,
    Shipped,
    Delivered,
    /// <summary>The order was cancelled before the shipment left the warehouse.</summary>
    Cancelled
}

public class Shipment : IEntity
{
    // The shipment id is the order id it fulfills.
    public string Id { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public ShipmentStatus Status { get; set; } = ShipmentStatus.Pending;
    public string Carrier { get; set; } = "Nakshatra Logistics";
    public string TrackingNumber { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public enum PaymentStatus
{
    Authorized,
    Captured,
    Failed,
    Refunded
}

public enum PaymentMethod
{
    Card,
    UPI,
    NetBanking,
    /// <summary>Paid from a gift card balance.</summary>
    GiftCard
}

public class Payment : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OrderId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "USD";
    public PaymentStatus Status { get; set; }
    /// <summary>Durable acknowledgement of the refunded completion event; false until publication succeeds.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RefundEventPublished { get; set; }
    public PaymentMethod Method { get; set; }
    public string MaskedInstrument { get; set; } = string.Empty;
    public string FailureReason { get; set; } = string.Empty;
    /// <summary>Payment service provider that handled the charge (for example <c>stripe</c>).</summary>
    public string Provider { get; set; } = string.Empty;
    /// <summary>Identifier of the charge at the provider, used for refunds and reconciliation.</summary>
    public string ProviderReference { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class InvoiceLine
{
    public string Description { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}

public class Invoice : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OrderId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public List<InvoiceLine> Lines { get; set; } = new();
    public decimal Subtotal { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "USD";
    public DateTime IssuedAt { get; set; } = DateTime.UtcNow;
    public bool Paid { get; set; }
    public List<TaxLine> TaxLines { get; set; } = new();
    public string TaxCountry { get; set; } = string.Empty;
    public string TaxRegion { get; set; } = string.Empty;
}

public enum MediaOwnerType
{
    Product,
    Review
}

public enum MediaKind
{
    Image,
    Video
}

public enum MediaStatus
{
    Pending,
    Processing,
    Ready,
    Failed
}

public class MediaRendition
{
    /// <summary>Rendition name, e.g. "thumbnail", "web", "hls-720p".</summary>
    public string Name { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public long SizeBytes { get; set; }
}

/// <summary>An uploaded product or review image/video and its transcoded renditions.</summary>
public class MediaAsset : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public MediaOwnerType OwnerType { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public string OriginalFileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public MediaKind Kind { get; set; }
    public long SizeBytes { get; set; }
    /// <summary>Storage key of the uploaded original; never a client supplied path.</summary>
    public string StorageKey { get; set; } = string.Empty;
    public MediaStatus Status { get; set; } = MediaStatus.Pending;
    public List<MediaRendition> Renditions { get; set; } = new();
    public string Error { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Customer review for a product, optionally carrying transcoded media.</summary>
public class Review : IEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProductId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public int Rating { get; set; }
    public List<string> MediaIds { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Set by the catalog when the reviewer has a paid order containing the product.</summary>
    public bool VerifiedPurchase { get; set; }
    /// <summary>
    /// True while the order service could not be reached to decide <see cref="VerifiedPurchase"/>.
    /// The catalog keeps retrying the check in the background.
    /// </summary>
    public bool VerificationPending { get; set; }
    /// <summary>Shoppers who found the review helpful. Never serialized to clients, so votes stay private.</summary>
    [JsonIgnore]
    public List<string> HelpfulVoterIds { get; set; } = new();
    public int HelpfulCount { get; set; }
}
