using System.Security.Cryptography;
using System.Text;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Payment.Service;

// Neither the recovery capability, the spendable code, nor payment credentials are stored here.
public class GiftCardPurchaseIntent : IEntity
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "";
    public string Method { get; set; } = "";
    public string Provider { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public bool HasCardNumber { get; set; }
    public bool RetryableWithToken { get; set; }
    public string Status { get; set; } = "Pending";
    public string ProviderReference { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class GiftCardPurchases(IDocumentRepository<GiftCardPurchaseIntent> intents, GiftCardLedger cards, IPaymentProvider provider)
{
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsTokenOnly(GiftCardPurchaseRequest request) =>
        !string.IsNullOrWhiteSpace(request.PaymentMethodToken)
        && string.IsNullOrWhiteSpace(request.CardNumber)
        && string.IsNullOrWhiteSpace(request.CardHolder)
        && string.IsNullOrWhiteSpace(request.Expiry)
        && string.IsNullOrWhiteSpace(request.Cvv);

    // A client-generated 256-bit capability can reconstruct the code without storing it server-side.
    private static string CodeFor(string key)
    {
        const string alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes("gift-card-code:" + key));
        var bits = 0;
        var accumulator = 0;
        var result = new StringBuilder(16);
        foreach (var b in digest)
        {
            accumulator = (accumulator << 8) | b;
            bits += 8;
            while (bits >= 5 && result.Length < 16)
            {
                bits -= 5;
                result.Append(alphabet[(accumulator >> bits) & 31]);
            }
            if (result.Length == 16) break;
        }
        var code = result.ToString();
        return $"NKGC-{code[..4]}-{code[4..8]}-{code[8..12]}-{code[12..]}";
    }

    public async Task<(int Status, object Body)> BuyAsync(GiftCardPurchaseRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.UserId))
            return (400, new { error = "A user is required." });
        var currency = string.IsNullOrWhiteSpace(request.Currency) ? "USD" : request.Currency.Trim().ToUpperInvariant();
        if (GiftCardRules.Validate(request.Amount, currency) is { } invalid)
            return (400, new { error = invalid });
        if (!Enum.TryParse<PaymentMethod>(request.Method, true, out var method) || !Enum.IsDefined(method) || method == PaymentMethod.GiftCard)
            return (400, new { error = "Unsupported payment method." });
        if (request.PurchaseKey is not { Length: 64 } key || !key.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return (400, new { error = "A 256-bit lowercase hexadecimal purchase key is required." });

        var id = Hash("gift-card-purchase:" + key);
        var intent = await intents.GetAsync(id, ct);
        var ownsOneShot = false;
        if (intent is null && request.RecoverOnly)
            return (404, new { error = "Purchase not found." });
        if (intent is null)
        {
            var retryable = IsTokenOnly(request) && provider is IReplaySafeGiftCardPaymentProvider;
            var candidate = new GiftCardPurchaseIntent
            {
                Id = id, UserId = request.UserId, Amount = request.Amount, Currency = currency,
                Method = method.ToString(), Provider = provider.Name,
                TokenHash = Hash("gift-card-token:" + (request.PaymentMethodToken ?? "")),
                HasCardNumber = !string.IsNullOrWhiteSpace(request.CardNumber),
                RetryableWithToken = retryable,
                Status = retryable ? "Pending" : "InFlight"
            };
            ownsOneShot = await intents.TryCreateAsync(candidate, ct) && !retryable;
            intent = await intents.GetAsync(id, ct) ?? throw new InvalidOperationException("Purchase intent was not saved.");
        }

        if (intent.UserId != request.UserId || intent.Amount != request.Amount || intent.Currency != currency || intent.Method != method.ToString())
            return (409, new { error = "The purchase key belongs to a different purchase." });
        if (intent.Status == "Declined")
            return (400, new { error = "The payment was declined. Start a new purchase." });
        if (intent.Status == "Pending" || ownsOneShot)
        {
            if (request.RecoverOnly)
                return (409, new { error = "Purchase needs a payment retry." });
            // Legacy pending records and non-tokenized attempts cannot safely be replayed.
            if (!ownsOneShot && (!intent.RetryableWithToken || !IsTokenOnly(request) || provider is not IReplaySafeGiftCardPaymentProvider))
                return (409, new { error = "This payment requires manual reconciliation; contact support." });
            if (intent.Provider != provider.Name)
                return (409, new { error = "The original payment provider is unavailable; contact support." });
            if (intent.TokenHash != Hash("gift-card-token:" + (request.PaymentMethodToken ?? ""))
                || intent.HasCardNumber != !string.IsNullOrWhiteSpace(request.CardNumber))
                return (409, new { error = "Retry with the original payment method." });
            // Stripe may discard idempotency records after 24 hours; never risk a second charge.
            if (DateTime.UtcNow - intent.CreatedAt >= TimeSpan.FromHours(23))
                return (409, new { error = "This payment requires manual reconciliation; contact support." });

            var charge = new PaymentRequest(
                $"giftcard-{id}", intent.UserId, intent.Amount, intent.Currency, intent.Method,
                intent.RetryableWithToken ? null : request.CardNumber,
                intent.RetryableWithToken ? null : request.CardHolder,
                intent.RetryableWithToken ? null : request.Expiry,
                intent.RetryableWithToken ? null : request.Cvv,
                request.PaymentMethodToken)
                { IdempotencyKey = $"giftcard-{id}" };
            var result = await provider.AuthorizeAsync(charge, method, ct);
            var updated = new GiftCardPurchaseIntent
            {
                Id = intent.Id, UserId = intent.UserId, Amount = intent.Amount, Currency = intent.Currency,
                Method = intent.Method, Provider = intent.Provider, TokenHash = intent.TokenHash,
                HasCardNumber = intent.HasCardNumber,
                RetryableWithToken = intent.RetryableWithToken,
                CreatedAt = intent.CreatedAt, Status = result.Approved ? "Captured" : "Declined",
                ProviderReference = result.ProviderReference
            };
            var expectedStatus = ownsOneShot ? "InFlight" : "Pending";
            await intents.TryReplaceAsync(i => i.Id == id && i.Status == expectedStatus, updated, CancellationToken.None);
            intent = await intents.GetAsync(id, CancellationToken.None) ?? throw new InvalidOperationException("Purchase intent was lost.");
            if (intent.Status == "Declined")
                return (400, new { error = "The payment was declined. Start a new purchase." });
        }

        if (intent.Status != "Captured")
            return (409, new { error = "Purchase requires manual reconciliation; contact support." });
        var code = CodeFor(key);
        var card = await cards.IssueAsync(code, intent.UserId, intent.Amount, intent.Currency, intent.Provider,
            intent.ProviderReference, CancellationToken.None, intent.Id);
        return (201, new { code, card });
    }
}
