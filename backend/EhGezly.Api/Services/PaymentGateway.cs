using Microsoft.Extensions.Options;

namespace EhGezly.Api.Services;

public sealed class PaymentGatewayOptions
{
    public string Provider { get; set; } = "Simulated";
    public string Currency { get; set; } = "EGP";
    public bool AllowSimulatedOutsideDevelopment { get; set; }
    public bool OnlineEnabled { get; set; }

    public void Validate(bool development)
    {
        if (Currency != "EGP") throw new InvalidOperationException("Only EGP is supported in Round 5A.");
        if (Provider.Equals("Simulated", StringComparison.OrdinalIgnoreCase))
        {
            if (!development && OnlineEnabled)
                throw new InvalidOperationException("Online payments cannot use the simulated provider outside Development.");
            if (!development && AllowSimulatedOutsideDevelopment)
                throw new InvalidOperationException("AllowSimulatedOutsideDevelopment is not a production payment safety gate.");
            return;
        }
        if (Provider.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            Provider.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            if (OnlineEnabled)
                throw new InvalidOperationException("OnlineEnabled requires a configured real payment provider.");
            return;
        }
        throw new InvalidOperationException("Payment provider is not implemented; no simulation fallback is allowed.");
    }
}

public sealed record GatewayCheckoutRequest(string MerchantReference, long AmountMinor, string Currency, DateTime ExpiresAtUtc);
public sealed record GatewayCheckoutResult(string Status, string? OrderReference, string? CheckoutUrl = null);
public sealed record GatewayRefundRequest(string MerchantReference, string TransactionReference, long AmountMinor, string Currency);
public sealed record GatewayRefundResult(string Status, string? RefundReference, string? FailureCode = null);
public sealed record VerifiedPaymentEvent(string Provider, string EventReference, string TransactionReference,
    string MerchantReference, string OrderReference, string Type, long AmountMinor, string Currency);

/// <summary>Normalized boundary. Round 5B adapters must verify authentic provider events before producing these DTOs.</summary>
public interface IPaymentGateway
{
    string Provider { get; }
    Task<GatewayCheckoutResult> CreateCheckoutAsync(GatewayCheckoutRequest request, CancellationToken ct);
    Task<GatewayCheckoutResult> RetrievePaymentAsync(string merchantReference, CancellationToken ct);
    Task<GatewayRefundResult> RequestRefundAsync(GatewayRefundRequest request, CancellationToken ct);
    Task<GatewayRefundResult> RetrieveRefundAsync(string merchantReference, CancellationToken ct);
    Task<VerifiedPaymentEvent> ConfirmSimulationAsync(GatewayCheckoutRequest request, string orderReference, CancellationToken ct);
}

/// <summary>No network access, no card input, deterministic references. Never registered as a real gateway.</summary>
public sealed class SimulatedPaymentGateway : IPaymentGateway
{
    public string Provider => "Simulated";
    public Task<GatewayCheckoutResult> CreateCheckoutAsync(GatewayCheckoutRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new GatewayCheckoutResult("Pending", $"SIM-ORDER-{request.MerchantReference}"));
    }
    public Task<GatewayCheckoutResult> RetrievePaymentAsync(string merchantReference, CancellationToken ct) =>
        Task.FromResult(new GatewayCheckoutResult("Pending", $"SIM-ORDER-{merchantReference}"));
    public Task<GatewayRefundResult> RequestRefundAsync(GatewayRefundRequest request, CancellationToken ct) =>
        Task.FromResult(new GatewayRefundResult("Refunded", $"SIM-REFUND-{request.MerchantReference}"));
    public Task<GatewayRefundResult> RetrieveRefundAsync(string merchantReference, CancellationToken ct) =>
        Task.FromResult(new GatewayRefundResult("Refunded", $"SIM-REFUND-{merchantReference}"));
    public Task<VerifiedPaymentEvent> ConfirmSimulationAsync(GatewayCheckoutRequest request, string orderReference, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new VerifiedPaymentEvent(Provider, $"SIM-EVENT-{request.MerchantReference}",
            $"SIM-TXN-{request.MerchantReference}", request.MerchantReference, orderReference, "Succeeded", request.AmountMinor, request.Currency));
    }
}

public sealed class PaymentGatewayResolver(IPaymentGateway gateway, IOptions<PaymentGatewayOptions> options)
{
    public IPaymentGateway Resolve() => gateway.Provider == options.Value.Provider ? gateway :
        throw new InvalidOperationException("Configured payment provider is unavailable.");
}
