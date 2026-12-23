using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace EhGezly.Api.Services;

public sealed class PaymentService(AppDbContext db, PaymentGatewayResolver gateways, TimeProvider clock)
{
    public async Task<PaymentAttempt> CreateCheckoutAsync(int appointmentId, int userId, string key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 100 || !System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Za-z0-9_.:-]+$"))
            throw new ApiException(400, "invalid_idempotency_key");
        var gateway = gateways.Resolve();
        PaymentAttempt attempt;
        try
        {
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var a = await db.WithDetails().SingleOrDefaultAsync(x => x.AppointmentID == appointmentId && x.Patient.OwnerUserID == userId, ct)
                    ?? throw new ApiException(404, "appointment_not_found");
                var previous = await db.PaymentAttempts.SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct);
                if (previous is not null)
                {
                    if (previous.AppointmentID != appointmentId || previous.Provider != gateway.Provider)
                        throw new ApiException(409, "idempotency_conflict");
                    return previous; // Never blindly initialize an interrupted checkout a second time.
                }
                var now = clock.GetUtcNow().UtcDateTime;
                var f = PaymentFinancials.Summary(a);
                var deposit = a.FinancialTerms?.CollectionModel == PaymentModels.Deposit;
                if (a.BookingStatusID == Lookup.Pending && (a.HoldExpiresAt is null || a.HoldExpiresAt <= now))
                    throw new ApiException(409, "payment_hold_expired");
                // Retain legacy ability to pay a confirmed cash booking online; deposit checkout requires an active hold.
                if ((deposit && a.BookingStatusID != Lookup.Pending) ||
                    (!deposit && a.BookingStatusID is not (Lookup.Pending or Lookup.Confirmed)) || f.HasCapturedFunds)
                    throw new ApiException(409, "appointment_not_payable");
                if (await db.PaymentAttempts.AnyAsync(x => x.AppointmentID == appointmentId &&
                    (x.Status == "Created" || x.Status == "Pending" || x.Status == "RequiresReconciliation"), ct))
                    throw new ApiException(409, "checkout_already_active");
                var amount = deposit ? f.RequiredOnlineAmountMinor : f.ConsultationAmountMinor;
                if (amount <= 0) throw new ApiException(400, "invalid_payment_amount");
                attempt = new PaymentAttempt
                {
                    AppointmentID = appointmentId, Provider = gateway.Provider, IdempotencyKey = key,
                    MerchantReference = $"EHG-{Guid.NewGuid():N}", AmountMinor = amount, Currency = f.Currency,
                    Purpose = deposit ? PaymentModels.BookingDeposit : PaymentModels.FullPayment,
                    CreatedAtUtc = now, UpdatedAtUtc = now, ExpiresAtUtc = a.HoldExpiresAt ?? now.AddMinutes(15)
                };
                db.PaymentAttempts.Add(attempt);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
        }
        catch (DbUpdateException)
        {
            // Another independent request may have won the idempotency or active-obligation
            // uniqueness race. Resolve the committed row instead of leaking a 500.
            db.ChangeTracker.Clear();
            var previous = await db.PaymentAttempts.SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct);
            if (previous is not null)
            {
                if (previous.AppointmentID != appointmentId || previous.Provider != gateway.Provider)
                    throw new ApiException(409, "idempotency_conflict");
                return previous;
            }
            if (await db.PaymentAttempts.AnyAsync(x => x.AppointmentID == appointmentId &&
                (x.Status == "Created" || x.Status == "Pending" || x.Status == "RequiresReconciliation"), ct))
                throw new ApiException(409, "checkout_already_active");
            throw;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            throw new ApiException(409, "checkout_busy_retry");
        }
        // External adapters must use the stable merchant reference for recovery. No write lock here.
        GatewayCheckoutResult result;
        try
        {
            result = await gateway.CreateCheckoutAsync(new(attempt.MerchantReference, attempt.AmountMinor,
                attempt.Currency, attempt.ExpiresAtUtc), ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await db.PaymentAttempts.Where(x => x.Id == attempt.Id && x.Status == "Created")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "RequiresReconciliation")
                    .SetProperty(x => x.ReconciliationStatus, "PendingReview")
                    .SetProperty(x => x.FailureCode, "checkout_outcome_unknown"), CancellationToken.None);
            db.ChangeTracker.Clear();
            throw new ApiException(503, "checkout_outcome_unknown");
        }
        if (result.Status != "Pending" || string.IsNullOrWhiteSpace(result.OrderReference) || result.OrderReference.Length > 160 || result.CheckoutUrl is not null)
            throw new ApiException(503, "unsupported_checkout_result");
        await db.PaymentAttempts.Where(x => x.Id == attempt.Id && x.Status == "Created")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Pending")
                .SetProperty(x => x.ProviderOrderReference, result.OrderReference)
                .SetProperty(x => x.UpdatedAtUtc, clock.GetUtcNow().UtcDateTime), ct);
        db.ChangeTracker.Clear();
        return await db.PaymentAttempts.SingleAsync(x => x.Id == attempt.Id, ct);
    }

    public async Task SimulateAsync(PaymentAttempt attempt, AuditService audit, CancellationToken ct = default)
    {
        var gateway = gateways.Resolve();
        if (gateway.Provider != "Simulated" || attempt.Provider != "Simulated") throw new ApiException(409, "simulation_not_enabled");
        if (attempt.Status == "Succeeded") return;
        if (attempt.Status != "Pending" || attempt.ProviderOrderReference is null) throw new ApiException(409, "checkout_not_pending");
        var verified = await gateway.ConfirmSimulationAsync(new(attempt.MerchantReference, attempt.AmountMinor, attempt.Currency,
            attempt.ExpiresAtUtc), attempt.ProviderOrderReference, ct);
        await new PaymentReconciliationService(db, clock).ApplyAsync(verified, audit, ct);
    }
}

public sealed class PaymentReconciliationService(AppDbContext db, TimeProvider clock)
{
    public async Task<PaymentProviderEvent> ApplyAsync(VerifiedPaymentEvent incoming, AuditService audit, CancellationToken ct = default)
    {
        foreach (var reference in new[] { incoming.Provider, incoming.EventReference, incoming.TransactionReference,
            incoming.MerchantReference, incoming.OrderReference, incoming.Type, incoming.Currency })
            if (string.IsNullOrWhiteSpace(reference) || reference.Length > 160 ||
                !System.Text.RegularExpressions.Regex.IsMatch(reference, "^[A-Za-z0-9_.:-]+$"))
                throw new ApiException(400, "invalid_normalized_event");
        // Receipt is durable before business finalization. A failed audit/notification write must
        // roll back settlement, not erase evidence that the provider reported an outcome.
        await using (var receipt = await db.Database.BeginTransactionAsync(ct))
        {
            db.ChangeTracker.Clear();
            var existing = await db.PaymentProviderEvents.SingleOrDefaultAsync(x => x.Provider == incoming.Provider &&
                x.ProviderEventReference == incoming.EventReference, ct);
            if (existing is null)
            {
                db.PaymentProviderEvents.Add(new PaymentProviderEvent
                {
                    Provider = incoming.Provider, ProviderEventReference = incoming.EventReference,
                    ProviderTransactionReference = incoming.TransactionReference, MerchantReference = incoming.MerchantReference,
                    ProviderOrderReference = incoming.OrderReference, AmountMinor = incoming.AmountMinor,
                    Currency = incoming.Currency, EventType = incoming.Type, ReceivedAtUtc = clock.GetUtcNow().UtcDateTime
                });
                await db.SaveChangesAsync(ct);
            }
            await receipt.CommitAsync(ct);
        }
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Read after the SQLite write lock, never use a caller's stale tracked appointment/attempt.
            db.ChangeTracker.Clear();
            var replay = await db.PaymentProviderEvents.SingleOrDefaultAsync(x => x.Provider == incoming.Provider &&
                x.ProviderEventReference == incoming.EventReference, ct);
            if (replay is not null)
            {
                if (replay.MerchantReference != incoming.MerchantReference || replay.AmountMinor != incoming.AmountMinor ||
                    replay.Currency != incoming.Currency || replay.EventType != incoming.Type ||
                    replay.ProviderTransactionReference != incoming.TransactionReference || replay.ProviderOrderReference != incoming.OrderReference)
                    throw new ApiException(409, "event_replay_conflict");
                if (replay.ProcessingStatus != "Received") return replay;
            }
            var now = clock.GetUtcNow().UtcDateTime;
            var e = replay!;
            var attempt = await db.PaymentAttempts.SingleOrDefaultAsync(x => x.MerchantReference == incoming.MerchantReference, ct);
            e.PaymentAttemptId = attempt?.Id;
            var failure = attempt is null ? "unknown_reference" : attempt.Provider != incoming.Provider ? "provider_mismatch" :
                attempt.ProviderOrderReference != incoming.OrderReference ? "order_reference_mismatch" :
                attempt.AmountMinor != incoming.AmountMinor ? "amount_mismatch" : attempt.Currency != incoming.Currency ? "currency_mismatch" :
                attempt.ProviderTransactionReference is not null && attempt.ProviderTransactionReference != incoming.TransactionReference ? "transaction_reference_mismatch" :
                incoming.Type is not ("Succeeded" or "Failed" or "Cancelled" or "Pending") ? "unknown_event_type" : null;
            if (attempt is not null && (failure is null or "transaction_reference_mismatch") && await db.PaymentAttempts.AnyAsync(x => x.Id != attempt.Id && x.Provider == incoming.Provider &&
                x.ProviderTransactionReference == incoming.TransactionReference, ct)) failure = "transaction_reference_reused";
            if (failure is not null)
            {
                // A second reported successful charge is evidence requiring review even if its
                // transaction reference conflicts with an already settled attempt.
                e.ProcessingStatus = incoming.Type == "Succeeded" && failure == "transaction_reference_mismatch"
                    ? "RequiresReconciliation" : "Rejected";
                e.FailureCode = failure;
            }
            else if (attempt!.Status == "Succeeded" || attempt.ReconciliationStatus == "PendingReview")
            {
                e.ProcessingStatus = "Ignored"; // A late failure must never downgrade success/evidence of funds.
            }
            else if (incoming.Type != "Succeeded")
            {
                if (incoming.Type != "Pending" || attempt.Status is "Created" or "Pending") attempt.Status = incoming.Type;
                attempt.UpdatedAtUtc = now;
                e.ProcessingStatus = "Processed";
            }
            else
            {
                var a = await db.WithDetails().SingleAsync(x => x.AppointmentID == attempt.AppointmentID, ct);
                var f = PaymentFinancials.Summary(a);
                var deposit = attempt.Purpose == PaymentModels.BookingDeposit;
                var eligible = (a.BookingStatusID == Lookup.Pending && a.HoldExpiresAt > now && attempt.ExpiresAtUtc > now) ||
                    (!deposit && a.BookingStatusID == Lookup.Confirmed && attempt.ExpiresAtUtc > now);
                attempt.ProviderTransactionReference = incoming.TransactionReference;
                attempt.CompletedAtUtc = now;
                attempt.UpdatedAtUtc = now;
                if (!eligible || f.HasCapturedFunds || incoming.AmountMinor > f.OutstandingBalanceMinor)
                {
                    attempt.Status = "RequiresReconciliation";
                    attempt.ReconciliationStatus = "PendingReview";
                    attempt.FailureCode = "unexpected_capture";
                    e.ProcessingStatus = "RequiresReconciliation";
                    e.FailureCode = "unexpected_capture";
                    audit.RecordSystem("payment.reconciliation_required", "PaymentAttempt", attempt.Id.ToString(), AuditOutcomes.Failure,
                        new Dictionary<string, object?> { ["appointmentId"] = a.AppointmentID, ["amount"] = Money.Major(attempt.AmountMinor) });
                }
                else
                {
                    // Historical pending placeholders are not counted as captured ledger entries.
                    var payment = a.Payments.FirstOrDefault(x => x.PaymentStatusID == Lookup.PayPending && x.PaymentMethodID == Lookup.MethodOnline);
                    if (payment is null)
                    {
                        payment = new Payment { AppointmentID = a.AppointmentID, PaymentMethodID = Lookup.MethodOnline };
                        db.Payments.Add(payment);
                    }
                    payment.Purpose = attempt.Purpose;
                    payment.Amount = Money.Major(attempt.AmountMinor);
                    payment.PaymentStatusID = Lookup.PayPaid;
                    payment.PaidAt = now;
                    payment.UpdatedAt = now;
                    payment.TransactionReference = attempt.IdempotencyKey; // Existing API reference/replay compatibility.
                    if (a.BookingStatusID == Lookup.Pending)
                    {
                        a.BookingStatusID = Lookup.Confirmed;
                        a.HoldExpiresAt = null;
                        Mapping.History(db, a.AppointmentID, Lookup.Confirmed, null, "Payment requirement satisfied");
                    }
                    a.UpdatedAt = now;
                    attempt.Status = "Succeeded";
                    Mapping.Notify(db, a.Patient.OwnerUserID, "تم الدفع أونلاين",
                        $"تم استلام {payment.Amount:0.##} ج.م لحجزك رقم {a.AppointmentID}.", a.AppointmentID);
                    await db.SaveChangesAsync(ct);
                    attempt.PaymentID = payment.PaymentID;
                    audit.Record(AuditActions.PaymentOnlineSucceeded, "Payment", payment.PaymentID.ToString(), AuditOutcomes.Success,
                        new Dictionary<string, object?> { ["paymentId"] = payment.PaymentID, ["appointmentId"] = a.AppointmentID,
                            ["amount"] = payment.Amount, ["method"] = "Online", ["paymentStatus"] = "Paid" });
                    e.ProcessingStatus = "Processed";
                }
            }
            e.ProcessedAtUtc = now;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return e;
        }
        catch (DbUpdateException)
        {
            // Same normalized provider event can arrive concurrently. The unique inbox key makes
            // the committed winner authoritative; return it as an idempotent replay.
            db.ChangeTracker.Clear();
            var replay = await db.PaymentProviderEvents.SingleOrDefaultAsync(x => x.Provider == incoming.Provider &&
                x.ProviderEventReference == incoming.EventReference, ct);
            if (replay is not null)
            {
                if (replay.MerchantReference != incoming.MerchantReference || replay.AmountMinor != incoming.AmountMinor ||
                    replay.Currency != incoming.Currency || replay.EventType != incoming.Type ||
                    replay.ProviderTransactionReference != incoming.TransactionReference || replay.ProviderOrderReference != incoming.OrderReference)
                    throw new ApiException(409, "event_replay_conflict");
                if (replay.ProcessingStatus != "Received") return replay;
            }
            throw;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            throw new ApiException(409, "payment_event_busy_retry");
        }
    }
}
