using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>Admin payment ledger + refunds with amount validation and idempotency keys.</summary>
[ApiController]
[Route("api/admin/payments")]
[Authorize(Roles = "PlatformAdmin")]
public class AdminPaymentsController(AppDbContext db, AuditService? audit = null, PaymentRefundService? refundService = null) : ControllerBase
{
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);
    private PaymentRefundService? _refundService = refundService;
    // B-42: no simulated fallback construction; DI supplies the service or refunds 503.
    private PaymentRefundService? RefundService => _refundService;

    private static object PaymentDto(Payment p, bool includeRefunds = true, long reservedMinor = 0)
    {
        var a = p.Appointment;
        var refundable = p.PaymentStatusID is Lookup.PayPaid or Lookup.PayPartial
            ? Math.Max(0m, p.Amount - p.RefundedAmount - Money.Major(reservedMinor))
            : 0m;
        return new
        {
            paymentId = p.PaymentID,
            appointmentId = p.AppointmentID,
            patientName = a?.Patient?.FullName,
            doctorName = a?.DoctorClinic?.Doctor?.User?.FullName,
            clinicName = a?.DoctorClinic?.Clinic?.Name,
            date = a?.AppointmentDate.ToString("yyyy-MM-dd"),
            startMinutes = a is null ? 0 : a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute,
            appointmentStatus = a is null ? null : Lookup.StatusName(a.BookingStatusID),
            method = p.PaymentMethod?.MethodName,
            purpose = p.Purpose,
            status = Lookup.PaymentStatusName(p.PaymentStatusID),
            amount = p.Amount,
            refundedAmount = p.RefundedAmount,
            pendingRefundAmount = Money.Major(reservedMinor),
            refundableAmount = refundable,
            paidAt = p.PaidAt,
            transactionReference = p.TransactionReference,
            createdAt = p.CreatedAt,
            refunds = includeRefunds
                ? p.Refunds.OrderBy(r => r.RefundID).Select(r => new
                {
                    refundId = r.RefundID,
                    amount = r.Amount,
                    reason = r.Reason,
                    createdAt = r.CreatedAt
                })
                : null
        };
    }

    private IQueryable<Payment> Query() => db.Payments
        .Include(p => p.PaymentMethod)
        .Include(p => p.Refunds)
        .Include(p => p.Appointment).ThenInclude(a => a.Patient)
        .Include(p => p.Appointment).ThenInclude(a => a.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
        .Include(p => p.Appointment).ThenInclude(a => a.DoctorClinic).ThenInclude(dc => dc.Clinic);

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] string? search)
    {
        // B-29: filter/search/aggregate in SQL over the full set; paginate last.
        var q = db.Payments.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var statusId = Enumerable.Range(1, 6).Cast<int?>()
                .FirstOrDefault(i => string.Equals(Lookup.PaymentStatusName(i!.Value),
                    status.Trim(), StringComparison.OrdinalIgnoreCase));
            q = statusId is null ? q.Where(p => false) : q.Where(p => p.PaymentStatusID == statusId.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim()[..Math.Min(100, search.Trim().Length)];
            q = q.Where(p => p.Appointment.Patient.FullName.Contains(term)
                || p.Appointment.DoctorClinic.Doctor.User.FullName.Contains(term)
                || p.Appointment.DoctorClinic.Clinic.Name.Contains(term)
                || (p.TransactionReference != null && p.TransactionReference.Contains(term)));
        }
        var summary = new
        {
            count = await q.CountAsync(),
            grossCollected = await q.Where(p => p.PaidAt != null).SumAsync(p => (decimal?)p.Amount) ?? 0m,
            refundedTotal = await q.SumAsync(p => (decimal?)p.RefundedAmount) ?? 0m,
            netCollected = await q.Where(p => p.PaidAt != null)
                .SumAsync(p => (decimal?)(p.Amount - p.RefundedAmount)) ?? 0m,
            pending = await q.Where(p => p.PaymentStatusID == Lookup.PayPending)
                .SumAsync(p => (decimal?)p.Amount) ?? 0m
        };
        var (skip, take) = Pagination.From(HttpContext, defaultTake: 500);
        Pagination.SetTotal(HttpContext, summary.count);
        var pageIds = await q.OrderByDescending(p => p.PaymentID)
            .Skip(skip).Take(take).Select(p => p.PaymentID).ToListAsync();
        var rows = await Query().AsNoTracking().Where(p => pageIds.Contains(p.PaymentID))
            .OrderByDescending(p => p.PaymentID).ToListAsync();
        var ids = rows.Select(p => p.PaymentID).ToList();
        var reservations = await db.PaymentRefundRequests.AsNoTracking()
            .Where(r => ids.Contains(r.PaymentID) &&
            (r.Status == "RefundPending" || r.Status == "Unknown" || r.Status == "ProviderConfirmed"))
            .GroupBy(r => r.PaymentID).Select(g => new { PaymentId = g.Key, Amount = g.Sum(r => r.AmountMinor) })
            .ToDictionaryAsync(r => r.PaymentId, r => r.Amount);
        // B-41: bulk payment/PII list reads are audited.
        var entry = Audit.Record(AuditActions.PaymentListViewed, "Payment", null, AuditOutcomes.Success,
            new Dictionary<string, object?> { ["count"] = rows.Count });
        await Audit.TrySaveStandaloneAsync(entry);
        return Ok(new
        {
            summary,
            payments = rows.Select(p => PaymentDto(p, reservedMinor: reservations.GetValueOrDefault(p.PaymentID)))
        });
    }

    /// <summary>
    /// N-05: resolve a RequiresReconciliation checkout attempt so the patient can
    /// check out again (the attempt otherwise blocks new checkouts indefinitely
    /// and no sweep clears it, because money may have been captured).
    /// PlatformAdmin only (controller-level). The admin asserts they verified
    /// with the provider that no capture stands (or it was refunded externally);
    /// the attempt is marked Failed/admin_resolved with an audit row in the same
    /// transaction. Safety net: if a Succeeded provider event for this attempt
    /// arrives afterwards, reconciliation moves it back to
    /// RequiresReconciliation (succeeded_after_terminal) instead of settling.
    /// Idempotent: resolving an already admin-resolved attempt returns 200.
    /// </summary>
    /// Attempts stuck in RequiresReconciliation, newest first — the discovery
    /// list for the resolve action below (ids only, no patient PII).
    [HttpGet("attempts/reconciliation")]
    public async Task<IActionResult> ReconciliationAttempts()
    {
        var (skip, take) = Pagination.From(HttpContext);
        var q = db.PaymentAttempts.AsNoTracking()
            .Where(x => x.Status == "RequiresReconciliation");
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        var rows = await q.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip(skip).Take(take)
            .Select(x => new
            {
                attemptId = x.Id, appointmentId = x.AppointmentID, purpose = x.Purpose,
                provider = x.Provider, amountMinor = x.AmountMinor, currency = x.Currency,
                status = x.Status, failureCode = x.FailureCode,
                createdAtUtc = x.CreatedAtUtc, expiresAtUtc = x.ExpiresAtUtc,
            }).ToListAsync();
        return Ok(rows);
    }

    [HttpPost("attempts/{attemptId:long}/resolve")]
    public async Task<IActionResult> ResolveReconciliation(long attemptId, ResolveReconciliationDto? dto)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var attempt = await db.PaymentAttempts.SingleOrDefaultAsync(x => x.Id == attemptId);
        if (attempt is null)
        {
            await tx.RollbackAsync();
            return NotFound(new { error = "محاولة الدفع غير موجودة", code = "payment_attempt_not_found" });
        }
        if (attempt.Status == "Failed" && attempt.FailureCode == "admin_resolved")
        {
            await tx.RollbackAsync();
            return Ok(new { attemptId = attempt.Id, status = attempt.Status, replayed = true });
        }
        if (attempt.Status != "RequiresReconciliation")
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "محاولة الدفع ليست قيد التسوية", code = "attempt_not_in_reconciliation" });
        }
        var now = DateTime.UtcNow;
        attempt.Status = "Failed";
        // "Clear" is the only non-pending value the DB check constraint allows
        // (CK_PaymentAttempts_Reconciliation: Clear|PendingReview); the previous
        // "Resolved" value violated it and made every resolve fail with a 500.
        attempt.ReconciliationStatus = "Clear";
        attempt.FailureCode = "admin_resolved";
        attempt.ResolveReason = string.IsNullOrWhiteSpace(dto?.Reason) ? null : dto.Reason.Trim();
        attempt.ResolvedByUserId = CurrentUser.Id(User);
        attempt.CompletedAtUtc ??= now;
        attempt.UpdatedAtUtc = now;
        Audit.Record(AuditActions.PaymentReconciliationResolved, "PaymentAttempt", attempt.Id.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["appointmentId"] = attempt.AppointmentID,
                ["amount"] = Money.Major(attempt.AmountMinor),
                ["newStatus"] = "Failed",
            });
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "عملية متزامنة؛ أعد المحاولة", code = "reconciliation_resolve_conflict" });
        }
        return Ok(new { attemptId = attempt.Id, status = attempt.Status, replayed = false });
    }

    [HttpPost("{id:int}/refund")]
    public async Task<IActionResult> Refund(int id, RefundDto dto, CancellationToken ct = default)
    {
        if (RefundService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "refunds_unavailable" });
        // B-12: required idempotency key at the boundary.
        if (string.IsNullOrWhiteSpace(dto.IdempotencyKey) || dto.IdempotencyKey.Trim().Length < 8)
            return BadRequest(new { error = "مفتاح التكرار مطلوب", code = "idempotency_key_required" });
        try
        {
            // Concurrent duplicates with the same key race the reservation uniqueness and
            // SQLite write lock. Retrying resolves losers through the refund replay path
            // (200, no second refund/audit); the last error is rethrown unchanged.
            for (var tryNo = 1; ; tryNo++)
            {
                try
                {
                    var result = await RefundService.RefundAsync(id, dto.Amount, dto.IdempotencyKey, dto.Reason,
                        CurrentUser.Id(User), Audit, ct);
                    return Ok(new { payment = PaymentDto(result.Payment), replayed = result.Replayed });
                }
                catch (Exception ex) when (tryNo < 8 && IsTransientRefundConflict(ex))
                {
                    db.ChangeTracker.Clear();
                    await Task.Delay(25 * tryNo, ct);
                }
            }
        }
        catch (ApiException ex)
        {
            var message = ex.Message switch
            {
                "payment_not_found" => "الدفعة غير موجودة",
                "payment_not_refundable" => "لا يمكن استرداد دفعة غير مدفوعة أو مستردة بالكامل",
                "refund_exceeds_remaining" => "المبلغ المطلوب استرداده يتجاوز المتبقي القابل للاسترداد",
                "refund_idempotency_conflict" => "مفتاح التكرار مستخدم لاسترداد آخر",
                "invalid_refund_amount" => "مبلغ الاسترداد غير صالح",
                _ => ex.Message
            };
            return StatusCode(ex.Status, new { error = message });
        }
    }

    private static bool IsTransientRefundConflict(Exception ex) => ex switch
    {
        ApiException { Message: "refund_outcome_unknown" } => true,
        DbUpdateException dbe => DbErrors.IsUniqueViolation(dbe) || DbErrors.IsTransientConflict(dbe),
        SqliteException s => s.SqliteErrorCode is 5 or 6,
        _ => false,
    };
}
