using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

public static class Money
{
    public static long Minor(decimal amount)
    {
        try
        {
            var cents = checked(amount * 100m);
            if (cents != decimal.Truncate(cents)) throw new ApiException(400, "invalid_money_precision");
            return checked((long)cents);
        }
        catch (OverflowException) { throw new ApiException(400, "invalid_money_amount"); }
    }
    public static decimal Major(long amount) => amount / 100m;
}

public sealed record FinancialSummary(long ConsultationAmountMinor, long RequiredOnlineAmountMinor,
    long GrossCapturedMinor, long ConfirmedRefundedMinor, long NetCapturedMinor, long OutstandingBalanceMinor,
    string Currency, string CollectionModel, string FinancialStatus, string BookingPaymentRequirement,
    bool HasCapturedFunds, bool FullyPaid);

public static class PaymentFinancials
{
    public static FinancialSummary Summary(Appointment a)
    {
        var terms = a.FinancialTerms;
        var total = terms?.ConsultationAmountMinor ?? Money.Minor(a.ConsultationPrice);
        var captured = a.Payments.Where(p => p.PaidAt != null ||
            p.PaymentStatusID is Lookup.PayPaid or Lookup.PayPartial or Lookup.PayRefunded).ToArray();
        var gross = captured.Sum(p => Money.Minor(p.Amount));
        var refunds = captured.Sum(p => Money.Minor(p.RefundedAmount));
        var net = checked(gross - refunds);
        var inactive = a.BookingStatusID is Lookup.Cancelled or Lookup.Rescheduled or Lookup.NoShow;
        // A post-service refund is not a new collectible consultation debt.
        var due = inactive || (a.BookingStatusID == Lookup.Completed && refunds > 0) ? 0 : Math.Max(0, total - net);
        var requirement = terms?.OnlineBooking == true ? terms.RequiredOnlineAmountMinor : 0;
        // Refunding a required deposit reopens the financial requirement; it never silently cancels a visit.
        var state = gross > 0 && refunds == gross ? "Refunded" : refunds > 0 ? "PartiallyRefunded" :
            net >= total && total > 0 ? "Paid" : net > 0 ? "PartiallyPaid" : "Unpaid";
        return new(total, terms?.RequiredOnlineAmountMinor ?? total, gross, refunds, net, due,
            terms?.Currency ?? "EGP", terms?.CollectionModel ?? PaymentModels.Full, state,
            requirement == 0 ? "NotRequired" : net >= requirement ? "Satisfied" : "Pending", net > 0,
            total > 0 && net >= total);
    }

    public static async Task<AppointmentFinancialTerms> TermsAsync(AppDbContext db, int clinicId, decimal price,
        bool online, CancellationToken ct = default)
    {
        var total = Money.Minor(price);
        if (total <= 0) throw new ApiException(400, "invalid_consultation_price");
        // B-24: tolerate duplicate active rows deterministically (highest version wins).
        var policy = await db.ClinicPaymentPolicies.Where(p => p.ClinicID == clinicId && p.IsActive)
            .OrderByDescending(p => p.Version).ThenByDescending(p => p.Id).FirstOrDefaultAsync(ct);
        if (policy is not null && ((online && !policy.OnlineBookingEnabled) || (!online && !policy.CashBookingEnabled)))
            throw new ApiException(400, "payment_method_disabled");
        var deposit = policy?.CollectionModel == PaymentModels.Deposit;
        if (policy?.CollectionModel == PaymentModels.Direct || policy?.DepositCalculationType == "Percentage")
            throw new ApiException(400, "payment_model_not_enabled");
        var required = deposit ? policy!.FixedDepositMinor : total;
        if (required <= 0 || required > total) throw new ApiException(400, "invalid_deposit_amount");
        return new AppointmentFinancialTerms
        {
            ConsultationAmountMinor = total, RequiredOnlineAmountMinor = required, OnlineBooking = online,
            Currency = policy?.Currency ?? "EGP", CollectionModel = policy?.CollectionModel ?? PaymentModels.Full,
            DepositCalculationType = deposit ? "FixedAmount" : "None", PaymentPolicyId = policy?.Id,
            PaymentPolicyVersion = policy?.Version ?? 0
        };
    }
}

public sealed record PaymentPolicyInput(string CollectionModel, string DepositCalculationType,
    long FixedDepositMinor, string Currency, bool CashBookingEnabled, bool OnlineBookingEnabled,
    int? DepositPercentageBasisPoints = null);

public sealed class ClinicPaymentPolicyService(AppDbContext db)
{
    public async Task<ClinicPaymentPolicy> CreateAsync(int clinicId, PaymentPolicyInput input, AuditService audit,
        CancellationToken ct = default)
    {
        if (input.CollectionModel != PaymentModels.Deposit || input.DepositCalculationType != "FixedAmount" ||
            input.DepositPercentageBasisPoints is not null || input.Currency != "EGP" || input.FixedDepositMinor <= 0 ||
            input.FixedDepositMinor > 100_000_000 || (!input.CashBookingEnabled && !input.OnlineBookingEnabled))
            throw new ApiException(400, "invalid_payment_policy");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Clinics.AnyAsync(c => c.ClinicID == clinicId && c.IsActive, ct)) throw new ApiException(404, "clinic_not_found");
        var prices = await db.DoctorClinics.Where(d => d.ClinicID == clinicId && d.IsActive).Select(d => d.ConsultationPrice).ToListAsync(ct);
        if (prices.Any(p => Money.Minor(p) < input.FixedDepositMinor)) throw new ApiException(400, "deposit_exceeds_consultation");
        var policies = await db.ClinicPaymentPolicies.Where(p => p.ClinicID == clinicId).ToListAsync(ct);
        foreach (var previous in policies.Where(p => p.IsActive)) previous.IsActive = false;
        await db.SaveChangesAsync(ct); // Release filtered active uniqueness inside the same transaction.
        var policy = new ClinicPaymentPolicy
        {
            ClinicID = clinicId, CollectionModel = input.CollectionModel, DepositCalculationType = input.DepositCalculationType,
            FixedDepositMinor = input.FixedDepositMinor, Currency = input.Currency, CashBookingEnabled = input.CashBookingEnabled,
            OnlineBookingEnabled = input.OnlineBookingEnabled, Version = policies.Select(p => p.Version).DefaultIfEmpty().Max() + 1
        };
        db.ClinicPaymentPolicies.Add(policy);
        audit.Record("payment.policy_created", "Clinic", clinicId.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?> { ["clinicId"] = clinicId, ["amount"] = Money.Major(policy.FixedDepositMinor) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return policy;
    }
}

public sealed record RefundOperationResult(Payment Payment, bool Replayed);

/// <summary>
/// Refunds reserve an amount before the gateway boundary. The reservation is released on a
/// explicitly rejected request only. Unknown/confirmed-but-unfinalized results retain capacity.
/// </summary>
public sealed class PaymentRefundService(AppDbContext db, PaymentGatewayResolver gateways, TimeProvider clock,
    ILogger<PaymentRefundService>? logger = null)
{
    public async Task<RefundOperationResult> RefundAsync(int paymentId, decimal amount, string? suppliedKey,
        string? reason, int actorUserId, AuditService audit, CancellationToken ct = default)
    {
        // B-12: idempotency key is REQUIRED (min 8); no legacy GUID fallback.
        var key = string.IsNullOrWhiteSpace(suppliedKey) ? null : suppliedKey.Trim();
        if (key is null || key.Length < 8)
            throw new ApiException(400, "idempotency_key_required");
        if (key.Length > 100 ||
            !System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Za-z0-9_.:-]+$"))
            throw new ApiException(400, "invalid_idempotency_key");
        if (reason is { Length: > 300 }) throw new ApiException(400, "invalid_refund_reason");
        // Idempotency keys are scoped to the acting admin (stored "u{userId}:"
        // prefix; columns are 200 chars, client key <= 100): one admin cannot
        // burn/replay another admin's key. Legacy unscoped rows still replay,
        // but only for the same payment (and, for completed refunds, the same
        // creating admin when recorded).
        var scopedKey = $"u{actorUserId}:{key}";
        var amountMinor = Money.Minor(amount);
        if (amountMinor <= 0) throw new ApiException(400, "invalid_refund_amount");

        PaymentRefundRequest request;
        var created = false;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            db.ChangeTracker.Clear();
            // B-13: acquire the SQLite write lock up-front (touch the payment row)
            // so reserve-check + insert serialize against concurrent refunds.
            await db.Payments.Where(x => x.PaymentID == paymentId)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.UpdatedAt, clock.GetUtcNow().UtcDateTime), ct);
            {
                var completed = await db.PaymentRefunds.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.IdempotencyKey == scopedKey, ct)
                    ?? await db.PaymentRefunds.AsNoTracking().SingleOrDefaultAsync(
                        x => x.IdempotencyKey == key && x.PaymentID == paymentId &&
                             (x.CreatedByUserID == null || x.CreatedByUserID == actorUserId), ct);
                if (completed is not null)
                {
                    if (completed.PaymentID != paymentId || Money.Minor(completed.Amount) != amountMinor ||
                        (!string.IsNullOrWhiteSpace(reason) && !string.IsNullOrWhiteSpace(completed.Reason) &&
                         !string.Equals(completed.Reason.Trim(), reason.Trim(), StringComparison.Ordinal)))
                        throw new ApiException(409, "refund_idempotency_conflict");
                    var replayPayment = await RefundPaymentQuery().SingleAsync(x => x.PaymentID == paymentId, ct);
                    return new(replayPayment, true);
                }

                request = await db.PaymentRefundRequests.SingleOrDefaultAsync(x => x.IdempotencyKey == scopedKey, ct)
                    ?? await db.PaymentRefundRequests.SingleOrDefaultAsync(
                        x => x.IdempotencyKey == key && x.PaymentID == paymentId, ct)
                    ?? new PaymentRefundRequest();
                if (request.Id != 0 && (request.PaymentID != paymentId || request.AmountMinor != amountMinor))
                    throw new ApiException(409, "refund_idempotency_conflict");
            }
            var payment = await RefundPaymentQuery().SingleOrDefaultAsync(x => x.PaymentID == paymentId, ct)
                ?? throw new ApiException(404, "payment_not_found");
            if (payment.PaymentStatusID is not (Lookup.PayPaid or Lookup.PayPartial))
                throw new ApiException(400, "payment_not_refundable");
            if (amountMinor <= 0) throw new ApiException(400, "invalid_refund_amount");

            var confirmedRefunded = Money.Minor(payment.RefundedAmount);
            var reserved = await db.PaymentRefundRequests
                .Where(x => x.PaymentID == paymentId &&
                    (x.Status == "RefundPending" || x.Status == "Unknown" || x.Status == "ProviderConfirmed") && x.Id != request.Id)
                .SumAsync(x => (long?)x.AmountMinor, ct) ?? 0;
            if (confirmedRefunded + reserved + amountMinor > Money.Minor(payment.Amount))
                throw new ApiException(400, "refund_exceeds_remaining");

            var now = clock.GetUtcNow().UtcDateTime;
            if (request.Id == 0)
            {
                request.PaymentID = paymentId;
                // B-42: refund through the capturing provider; only desk cash is internal.
                var captureProvider = await db.PaymentAttempts.AsNoTracking()
                    .Where(x => x.PaymentID == paymentId && x.Status == "Succeeded")
                    .OrderByDescending(x => x.Id).Select(x => x.Provider).FirstOrDefaultAsync(ct);
                request.Provider = payment.PaymentMethodID == Lookup.MethodCash
                    ? "InternalCash" : captureProvider ?? gateways.Resolve().Provider;
                request.IdempotencyKey = scopedKey;
                request.ActorUserId = actorUserId;
                request.AmountMinor = amountMinor;
                request.Currency = "EGP";
                request.Status = "RefundPending";
                request.CreatedAtUtc = now;
                db.PaymentRefundRequests.Add(request);
                created = true;
            }
            else if (request.Status == "Refunded")
            {
                var replayPayment = await RefundPaymentQuery().SingleAsync(x => x.PaymentID == paymentId, ct);
                return new(replayPayment, true);
            }
            else if (request.Status == "Failed")
            {
                throw new ApiException(409, "refund_previously_failed");
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        GatewayRefundResult result;
        if (request.Status == "ProviderConfirmed")
        {
            result = new GatewayRefundResult("Refunded", request.ProviderRefundReference);
        }
        else if (request.Provider == "InternalCash")
        {
            result = new GatewayRefundResult("Refunded", $"CASH-REFUND-{request.Id}");
        }
        else
        {
            try
            {
                var payment = await RefundPaymentQuery().SingleAsync(x => x.PaymentID == paymentId, ct);
                var gateway = gateways.Resolve();
                // An unknown result may have reached the provider. Recovery must query the
                // original stable refund reference instead of creating another refund request.
                // B-43: GatewayRequestSentAtUtc distinguishes never-sent (safe to
                // request with the same merchant reference) from sent-but-unknown
                // (retrieve only, never re-request).
                if (!created && request.GatewayRequestSentAtUtc is not null)
                {
                    result = await gateway.RetrieveRefundAsync($"REFUND-{request.Id}", ct);
                }
                else
                {
                    await db.PaymentRefundRequests.Where(x => x.Id == request.Id)
                        .ExecuteUpdateAsync(x => x.SetProperty(r => r.GatewayRequestSentAtUtc,
                            clock.GetUtcNow().UtcDateTime), ct);
                    result = await gateway.RequestRefundAsync(new(
                        $"REFUND-{request.Id}", payment.TransactionReference ?? $"PAYMENT-{paymentId}",
                        request.AmountMinor, request.Currency), ct);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await MarkUnknownAsync(request.Id, "refund_outcome_unknown");
                throw new ApiException(503, "refund_outcome_unknown");
            }
        }

        // Preserve a confirmed provider outcome independently of local ledger/audit/notification
        // finalization. A retry uses this exact evidence, never a new external refund request.
        if (result.Status == "Refunded" && !string.IsNullOrWhiteSpace(result.RefundReference) &&
            result.RefundReference.Length <= 160 &&
            System.Text.RegularExpressions.Regex.IsMatch(result.RefundReference, "^[A-Za-z0-9_.:-]+$"))
        {
            // B-43: never revive a Failed request written by a concurrent duplicate.
            await db.PaymentRefundRequests.Where(x => x.Id == request.Id &&
                    (x.Status == "RefundPending" || x.Status == "Unknown"))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "ProviderConfirmed")
                    .SetProperty(x => x.ProviderRefundReference, result.RefundReference), ct);
        }
        else if (result.Status != "Failed")
        {
            await MarkUnknownAsync(request.Id, "refund_outcome_unknown");
            throw new ApiException(503, "refund_outcome_unknown");
        }

        await using var finalize = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        request = await db.PaymentRefundRequests.SingleAsync(x => x.Id == request.Id, ct);
        if (request.Status == "Refunded")
        {
            var replayPayment = await RefundPaymentQuery().SingleAsync(x => x.PaymentID == paymentId, ct);
            return new(replayPayment, true);
        }
        var finalPayment = await RefundPaymentQuery().SingleAsync(x => x.PaymentID == paymentId, ct);
        if (result.Status != "Refunded" || string.IsNullOrWhiteSpace(result.RefundReference))
        {
            request.Status = "Failed";
            request.FailureCode = "provider_rejected";
            request.CompletedAtUtc = clock.GetUtcNow().UtcDateTime;
            audit.Record(AuditActions.PaymentRefundFailed, "PaymentRefundRequest", request.Id.ToString(), AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["paymentId"] = paymentId, ["amount"] = amount });
            await db.SaveChangesAsync(ct);
            await finalize.CommitAsync(ct);
            throw new ApiException(502, "refund_failed");
        }
        // B-43: re-check the cap inside the finalize transaction.
        if (Money.Minor(finalPayment.RefundedAmount) + request.AmountMinor > Money.Minor(finalPayment.Amount))
        {
            request.Status = "Unknown";
            request.FailureCode = "refund_exceeds_cap_reconciliation";
            audit.Record(AuditActions.PaymentReconciliationRequired, "PaymentRefundRequest",
                request.Id.ToString(), AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["paymentId"] = paymentId, ["amount"] = amount });
            await db.SaveChangesAsync(ct);
            await finalize.CommitAsync(ct);
            throw new ApiException(409, "refund_exceeds_remaining");
        }
        request.Status = "Refunded";
        request.ProviderRefundReference = result.RefundReference;
        request.CompletedAtUtc = clock.GetUtcNow().UtcDateTime;
        finalPayment.RefundedAmount += Money.Major(request.AmountMinor);
        finalPayment.PaymentStatusID = finalPayment.RefundedAmount >= finalPayment.Amount ? Lookup.PayRefunded : Lookup.PayPartial;
        finalPayment.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        var refund = new PaymentRefund
        {
            PaymentID = finalPayment.PaymentID,
            Amount = Money.Major(request.AmountMinor),
            IdempotencyKey = scopedKey,
            CreatedByUserID = actorUserId,
            Reason = reason?.Trim(),
            CreatedAt = clock.GetUtcNow().UtcDateTime
        };
        db.PaymentRefunds.Add(refund);
        // N-04: keyed by the refund request, so each partial refund notifies once
        // (even for a repeated amount) and a finalize retry dedupes.
        Mapping.Notify(db, finalPayment.Appointment.Patient.OwnerUserID, "تم استرداد مبلغ",
            $"تم استرداد {refund.Amount:0.##} ج.م من دفعة حجزك رقم {finalPayment.AppointmentID}.", finalPayment.AppointmentID,
            eventKey: $"refund-request:{request.Id}");
        var isFull = finalPayment.PaymentStatusID == Lookup.PayRefunded;
        await db.SaveChangesAsync(ct);
        request.RefundID = refund.RefundID;
        audit.Record(isFull ? AuditActions.PaymentRefundFull : AuditActions.PaymentRefundPartial,
            "Payment", finalPayment.PaymentID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["paymentId"] = finalPayment.PaymentID, ["appointmentId"] = finalPayment.AppointmentID,
                ["refundId"] = refund.RefundID, ["refundType"] = isFull ? "Full" : "Partial",
                ["amount"] = refund.Amount, ["refundedAmount"] = finalPayment.RefundedAmount,
                ["paymentStatus"] = Lookup.PaymentStatusName(finalPayment.PaymentStatusID),
            });
        await db.SaveChangesAsync(ct);
        await finalize.CommitAsync(ct);
        return new(finalPayment, false);
    }

    private IQueryable<Payment> RefundPaymentQuery() => db.Payments
        .Include(x => x.Refunds)
        .Include(x => x.PaymentMethod)
        .Include(x => x.Appointment).ThenInclude(x => x.Patient)
        .Include(x => x.Appointment).ThenInclude(x => x.DoctorClinic).ThenInclude(x => x.Doctor).ThenInclude(x => x.User)
        .Include(x => x.Appointment).ThenInclude(x => x.DoctorClinic).ThenInclude(x => x.Clinic);

    private async Task MarkUnknownAsync(long requestId, string code)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.ChangeTracker.Clear();
            var request = await db.PaymentRefundRequests.SingleAsync(x => x.Id == requestId);
            if (request.Status == "RefundPending")
            {
                // Unknown means the provider result is indeterminate. Keep the amount reserved
                // until reconciliation proves that no refund occurred.
                request.Status = "Unknown";
                request.FailureCode = code;
                request.CompletedAtUtc = null;
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            }
        }
        catch (Exception ex)
        {
            // Low-9: never silent; reservation remains visible for reconciliation.
            logger?.LogError("MarkUnknown failed for refund request {RequestId} ({ExceptionType})",
                requestId, ex.GetType().Name);
        }
    }
}
