using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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
    private PaymentRefundService RefundService => _refundService ??= new PaymentRefundService(db,
        new PaymentGatewayResolver(new SimulatedPaymentGateway(),
            Microsoft.Extensions.Options.Options.Create(new PaymentGatewayOptions())), TimeProvider.System);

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
        var list = await Query().OrderByDescending(p => p.PaymentID).Take(500).ToListAsync();
        IEnumerable<Payment> filtered = list;
        if (!string.IsNullOrWhiteSpace(status))
        {
            var s = status.Trim();
            filtered = filtered.Where(p => string.Equals(
                Lookup.PaymentStatusName(p.PaymentStatusID), s, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            filtered = filtered.Where(p =>
                (p.Appointment?.Patient?.FullName ?? "").Contains(term)
                || (p.Appointment?.DoctorClinic?.Doctor?.User?.FullName ?? "").Contains(term)
                || (p.Appointment?.DoctorClinic?.Clinic?.Name ?? "").Contains(term)
                || (p.TransactionReference ?? "").Contains(term));
        }
        var rows = filtered.ToList();
        var ids = rows.Select(p => p.PaymentID).ToList();
        var reservations = await db.PaymentRefundRequests.Where(r => ids.Contains(r.PaymentID) &&
            (r.Status == "RefundPending" || r.Status == "Unknown" || r.Status == "ProviderConfirmed"))
            .GroupBy(r => r.PaymentID).Select(g => new { PaymentId = g.Key, Amount = g.Sum(r => r.AmountMinor) })
            .ToDictionaryAsync(r => r.PaymentId, r => r.Amount);
        return Ok(new
        {
            summary = new
            {
                count = rows.Count,
                grossCollected = rows.Where(p => p.PaidAt != null).Sum(p => p.Amount),
                refundedTotal = rows.Sum(p => p.RefundedAmount),
                netCollected = rows.Where(p => p.PaidAt != null).Sum(p => p.Amount - p.RefundedAmount),
                pending = rows.Where(p => p.PaymentStatusID == Lookup.PayPending).Sum(p => p.Amount)
            },
            payments = rows.Select(p => PaymentDto(p, reservedMinor: reservations.GetValueOrDefault(p.PaymentID)))
        });
    }

    [HttpPost("{id:int}/refund")]
    public async Task<IActionResult> Refund(int id, RefundDto dto, CancellationToken ct = default)
    {
        try
        {
            var result = await RefundService.RefundAsync(id, dto.Amount, dto.IdempotencyKey, dto.Reason,
                CurrentUser.Id(User), Audit, ct);
            return Ok(new { payment = PaymentDto(result.Payment), replayed = result.Replayed });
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
}
