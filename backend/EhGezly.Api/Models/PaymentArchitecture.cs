namespace EhGezly.Api.Models;

public static class PaymentModels
{
    public const string Full = "PlatformFullAmount", Direct = "ClinicDirect", Deposit = "BookingDeposit";
    public const string FullPayment = "FullPayment", BookingDeposit = "BookingDeposit", ClinicBalance = "ClinicBalance";
}

public sealed class ClinicPaymentPolicy
{
    public long Id { get; set; }
    public int ClinicID { get; set; }
    public string CollectionModel { get; set; } = PaymentModels.Deposit;
    public string DepositCalculationType { get; set; } = "FixedAmount";
    public long FixedDepositMinor { get; set; }
    public int? DepositPercentageBasisPoints { get; set; }
    public string Currency { get; set; } = "EGP";
    public bool CashBookingEnabled { get; set; } = true;
    public bool OnlineBookingEnabled { get; set; } = true;
    public int Version { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Immutable price/policy agreement; no independently stored outstanding balance.</summary>
public sealed class AppointmentFinancialTerms
{
    public int AppointmentID { get; set; }
    public long ConsultationAmountMinor { get; set; }
    public long RequiredOnlineAmountMinor { get; set; }
    public bool OnlineBooking { get; set; }
    public string Currency { get; set; } = "EGP";
    public string CollectionModel { get; set; } = PaymentModels.Full;
    public string DepositCalculationType { get; set; } = "None";
    public long? PaymentPolicyId { get; set; }
    public int PaymentPolicyVersion { get; set; }
}

public sealed class PaymentAttempt
{
    public long Id { get; set; }
    public int AppointmentID { get; set; }
    public int? PaymentID { get; set; }
    public string Purpose { get; set; } = PaymentModels.FullPayment;
    public string Provider { get; set; } = "Simulated";
    public string? ProviderOrderReference { get; set; }
    public string? ProviderTransactionReference { get; set; }
    public string MerchantReference { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = "EGP";
    public string Status { get; set; } = "Created";
    public string ReconciliationStatus { get; set; } = "Clear";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? FailureCode { get; set; }
    /// Acting user who created the checkout (idempotency keys stay scoped by
    /// the stored u{userId}: prefix; this column makes ownership explicit).
    public int? ActorUserId { get; set; }
    /// Admin reason recorded when a RequiresReconciliation attempt is resolved.
    public string? ResolveReason { get; set; }
    public int? ResolvedByUserId { get; set; }
}

/// <summary>Normalized trusted event metadata only; never unrestricted provider payloads.</summary>
public sealed class PaymentProviderEvent
{
    public long Id { get; set; }
    public string Provider { get; set; } = "";
    public string ProviderEventReference { get; set; } = "";
    public string ProviderTransactionReference { get; set; } = "";
    public string MerchantReference { get; set; } = "";
    public string ProviderOrderReference { get; set; } = "";
    public long? PaymentAttemptId { get; set; }
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = "EGP";
    public string EventType { get; set; } = "";
    public string ProcessingStatus { get; set; } = "Received";
    public DateTime ReceivedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessedAtUtc { get; set; }
    public string? FailureCode { get; set; }
}

public sealed class PaymentRefundRequest
{
    public long Id { get; set; }
    public int PaymentID { get; set; }
    public int? RefundID { get; set; }
    public string Provider { get; set; } = "Simulated";
    public string IdempotencyKey { get; set; } = "";
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = "EGP";
    public string Status { get; set; } = "RefundPending";
    public string? ProviderRefundReference { get; set; }
    public string? FailureCode { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Set immediately before the gateway refund call so recovery can distinguish
    /// "reserved, never sent" from "sent, outcome unknown".</summary>
    public DateTime? GatewayRequestSentAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    /// Acting admin who requested the refund (see PaymentAttempt.ActorUserId).
    public int? ActorUserId { get; set; }
}
