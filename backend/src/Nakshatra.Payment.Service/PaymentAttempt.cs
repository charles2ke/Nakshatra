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
    public int Version { get; set; }
    public string AttemptId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public long Revision { get; set; }
    public string Owner { get; set; } = string.Empty;
    public DateTime LeaseUntil { get; set; }
    public string State { get; set; } = "Pending";
    public bool AuthorizationStarted { get; set; }
    public DateTime AuthorizationStartedAt { get; set; }
    public bool EventPublished { get; set; }
    public bool RequiresProvider { get; set; }
    public bool Subscription { get; set; }
    public string OrderUserId { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }
    public string OrderCurrency { get; set; } = string.Empty;
    public string InputUserId { get; set; } = string.Empty;
    public string InputMethod { get; set; } = string.Empty;
    public Shared.Models.Payment? GiftPayment { get; set; }
    public Shared.Models.Payment? ProviderPayment { get; set; }
    public PaymentRequest? ReplayRequest { get; set; }

    public PaymentAttempt Copy() => (PaymentAttempt)MemberwiseClone();
}
