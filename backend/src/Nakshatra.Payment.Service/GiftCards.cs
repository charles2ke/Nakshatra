using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Payment.Service;

public enum GiftCardEntryKind
{
    /// <summary>The card was bought and loaded.</summary>
    Issued,
    /// <summary>Part of the balance paid for an order.</summary>
    Redeemed,
    /// <summary>A redemption undone because the rest of the order could not be charged.</summary>
    Reversed,
    /// <summary>A redemption returned because its order was cancelled, returned or refunded.</summary>
    Refunded
}

/// <summary>One movement on a gift card. Amounts are signed, so they always add up to the balance.</summary>
public class GiftCardEntry
{
    public GiftCardEntryKind Kind { get; set; }
    public decimal Amount { get; set; }
    public decimal BalanceAfter { get; set; }
    public string OrderId { get; set; } = string.Empty;
    /// <summary>The payment this entry belongs to; a payment is redeemed once and given back at most once.</summary>
    public string PaymentId { get; set; } = string.Empty;
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A stored-value card. The id is a hash of the code, so the code itself, which spends the balance, is only
/// known to whoever bought the card.
/// </summary>
public class GiftCard : IEntity
{
    public string Id { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string PurchaserUserId { get; set; } = string.Empty;
    public string Currency { get; set; } = "USD";
    public decimal InitialAmount { get; set; }
    public decimal Balance { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<GiftCardEntry> Entries { get; set; } = new();
    /// <summary>Charge that paid for the card, for reconciliation with the payment provider.</summary>
    [JsonIgnore]
    public string Provider { get; set; } = string.Empty;
    [JsonIgnore]
    public string ProviderReference { get; set; } = string.Empty;
    [JsonIgnore]
    public string PurchaseId { get; set; } = string.Empty;
    [JsonIgnore]
    public long Revision { get; set; }
}

public record GiftCardPurchaseRequest(
    string? UserId,
    decimal Amount,
    string? Currency,
    string? Method,
    string? CardNumber,
    string? CardHolder,
    string? Expiry,
    string? Cvv,
    string? PaymentMethodToken = null,
    string? PurchaseKey = null,
    bool RecoverOnly = false)
{
    // Records print every property; keep card data and tokens out of logs.
    public override string ToString() => nameof(GiftCardPurchaseRequest);
}

public record GiftCardBalanceRequest(string? Code)
{
    public override string ToString() => nameof(GiftCardBalanceRequest);
}

public static class GiftCardRules
{
    /// <summary>Smallest and largest card sold per currency.</summary>
    public static IReadOnlyDictionary<string, (decimal Min, decimal Max)> Limits { get; } = new Dictionary<string, (decimal, decimal)>
    {
        ["USD"] = (5, 1000),
        ["EUR"] = (5, 1000),
        ["GBP"] = (5, 1000),
        ["CAD"] = (5, 1000),
        ["AUD"] = (5, 1000),
        ["CNY"] = (50, 5000),
        ["INR"] = (100, 50000),
        ["JPY"] = (500, 100000)
    };

    public static string? Validate(decimal amount, string currency)
    {
        if (!Limits.TryGetValue(currency, out var limits))
        {
            return $"Gift cards are not sold in '{currency}'.";
        }

        if (amount < limits.Min || amount > limits.Max)
        {
            return $"Gift cards hold between {limits.Min:0} and {limits.Max:0} {currency}.";
        }

        return IsPayable(amount, currency) ? null : "The amount has too many decimals for its currency.";
    }

    /// <summary>True when the amount is a whole number of the currency's smallest unit.</summary>
    public static bool IsPayable(decimal amount, string currency) =>
        decimal.Round(amount, string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase) ? 0 : 2) == amount;
}

/// <summary>
/// The only place gift card balances change. Each change is a conditional write of the balance together with
/// its ledger entry, so concurrent redemptions can never spend the same money.
/// </summary>
public class GiftCardLedger(IDocumentRepository<GiftCard> repository)
{
    // No 0/O or 1/I, which are easily confused when a code is typed over.
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const int CodeLength = 16;

    public static string NewCode()
    {
        var characters = RandomNumberGenerator.GetString(Alphabet, CodeLength);
        return "NKGC-" + string.Join('-', characters.Chunk(4).Select(group => new string(group)));
    }

    public static string IdFor(string code)
    {
        var normalized = new string(code.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public async Task<GiftCard> IssueAsync(
        string code, string userId, decimal amount, string currency, string provider, string providerReference, CancellationToken ct,
        string purchaseId = "")
    {
        var card = new GiftCard
        {
            Id = IdFor(code),
            Last4 = code[^4..],
            PurchaserUserId = userId,
            Currency = currency,
            InitialAmount = amount,
            Balance = amount,
            Provider = provider,
            ProviderReference = providerReference,
            PurchaseId = purchaseId,
            Entries = [new GiftCardEntry { Kind = GiftCardEntryKind.Issued, Amount = amount, BalanceAfter = amount }]
        };
        if (await repository.TryCreateAsync(card, ct))
        {
            return card;
        }

        var existing = await repository.GetAsync(card.Id, ct);
        return !string.IsNullOrEmpty(purchaseId) && existing?.PurchaseId == purchaseId
            ? existing
            : throw new InvalidOperationException("The gift card code is already in use.");
    }

    public Task<GiftCard?> FindAsync(string? code, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(code) ? Task.FromResult<GiftCard?>(null) : repository.GetAsync(IdFor(code), ct);

    public async Task<IReadOnlyList<GiftCard>> ListAsync(string userId, CancellationToken ct) =>
        (await repository.FindAsync(c => c.PurchaserUserId == userId, ct)).OrderByDescending(c => c.CreatedAt).ToList();

    /// <summary>Takes an amount off the card. False when the balance does not cover it.</summary>
    public Task<bool> RedeemAsync(string cardId, decimal amount, string orderId, string paymentId, CancellationToken ct) =>
        ChangeAsync(cardId, GiftCardEntryKind.Redeemed, -amount, orderId, paymentId, ct);

    /// <summary>Puts a redeemed amount back. Repeating it for the same payment changes nothing.</summary>
    public Task<bool> GiveBackAsync(
        string cardId, GiftCardEntryKind kind, decimal amount, string orderId, string paymentId, CancellationToken ct) =>
        ChangeAsync(cardId, kind, amount, orderId, paymentId, ct);

    private async Task<bool> ChangeAsync(
        string cardId, GiftCardEntryKind kind, decimal amount, string orderId, string paymentId, CancellationToken ct)
    {
        while (true)
        {
            var current = await repository.GetAsync(cardId, ct);
            if (current is null)
            {
                return false;
            }

            // A payment has at most one entry in each direction.
            if (current.Entries.Any(e => e.PaymentId == paymentId && Math.Sign(e.Amount) == Math.Sign(amount)))
            {
                return true;
            }

            var balance = current.Balance + amount;
            if (balance < 0)
            {
                return false;
            }

            var revision = current.Revision;
            var changed = new GiftCard
            {
                Id = current.Id,
                Last4 = current.Last4,
                PurchaserUserId = current.PurchaserUserId,
                Currency = current.Currency,
                InitialAmount = current.InitialAmount,
                Balance = balance,
                CreatedAt = current.CreatedAt,
                Provider = current.Provider,
                ProviderReference = current.ProviderReference,
                PurchaseId = current.PurchaseId,
                Revision = revision + 1,
                Entries =
                [
                    .. current.Entries,
                    new GiftCardEntry { Kind = kind, Amount = amount, BalanceAfter = balance, OrderId = orderId, PaymentId = paymentId }
                ]
            };
            if (await repository.TryReplaceAsync(c => c.Id == cardId && c.Revision == revision, changed, ct))
            {
                return true;
            }
        }
    }
}
