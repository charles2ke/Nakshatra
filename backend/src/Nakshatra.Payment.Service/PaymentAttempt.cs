using Nakshatra.Shared.Models;

namespace Nakshatra.Payment.Service;

public class PaymentAttempt : IEntity
{
    public string Id { get; set; } = string.Empty;
    public string GiftCardId { get; set; } = string.Empty;
    public decimal GiftCardAmount { get; set; }
    public string GiftPaymentId { get; set; } = string.Empty;
    public bool GiftCardDebited { get; set; }
    public bool GiftPaymentRecorded { get; set; }
    public string ProviderPaymentId { get; set; } = string.Empty;
    public bool ProviderPaymentRecorded { get; set; }
}
