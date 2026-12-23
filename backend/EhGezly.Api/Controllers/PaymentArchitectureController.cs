using System.ComponentModel.DataAnnotations;
using EhGezly.Api.Data;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

public sealed class CheckoutInput
{
    [Range(1, int.MaxValue)] public int AppointmentId { get; set; }
    [Required, StringLength(100, MinimumLength = 8)] public string IdempotencyKey { get; set; } = "";
}

[ApiController, Route("api/payments"), Authorize(Roles = "Patient")]
public sealed class PatientPaymentsController(AppDbContext db, PaymentService payments) : ControllerBase
{
    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout(CheckoutInput input, CancellationToken ct)
    {
        try
        {
            var attempt = await payments.CreateCheckoutAsync(input.AppointmentId, CurrentUser.Id(User), input.IdempotencyKey, ct,
                AuditService.ForHttp(db, HttpContext));
            return Ok(View(attempt));
        }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }

    [HttpGet("attempts/{id:long}")]
    public async Task<IActionResult> Status(long id, CancellationToken ct)
    {
        var attempt = await (from p in db.PaymentAttempts join a in db.Appointments on p.AppointmentID equals a.AppointmentID
            where p.Id == id && a.Patient.OwnerUserID == CurrentUser.Id(User) select p).SingleOrDefaultAsync(ct);
        return attempt is null ? NotFound() : Ok(View(attempt));
    }

    // Low-9: patient view hides provider/failure/reconciliation internals.
    private static object View(Models.PaymentAttempt a) => new
    {
        attemptId = a.Id, a.AppointmentID, a.Status, a.Purpose, a.AmountMinor, a.Currency,
        checkoutUrl = (string?)null, a.ExpiresAtUtc
    };
}

[ApiController, Route("api/admin/clinics/{clinicId:int}/payment-policy"), Authorize(Roles = "PlatformAdmin")]
public sealed class ClinicPaymentPoliciesController(AppDbContext db, ClinicPaymentPolicyService policies) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(int clinicId)
    {
        if (!await db.Clinics.AnyAsync(c => c.ClinicID == clinicId))
            return NotFound(new { error = "clinic_not_found" });
        var (skip, take) = Pagination.From(HttpContext);
        var q = db.ClinicPaymentPolicies.AsNoTracking().Where(x => x.ClinicID == clinicId);
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        var rows = await q.OrderByDescending(x => x.Version).Skip(skip).Take(take)
            .Select(x => new
            {
                id = x.Id, clinicId = x.ClinicID, collectionModel = x.CollectionModel,
                depositCalculationType = x.DepositCalculationType, fixedDepositMinor = x.FixedDepositMinor,
                currency = x.Currency, cashBookingEnabled = x.CashBookingEnabled,
                onlineBookingEnabled = x.OnlineBookingEnabled, version = x.Version, isActive = x.IsActive
            }).ToListAsync();
        return Ok(rows);
    }

    [HttpPost]
    public async Task<IActionResult> Create(int clinicId, PaymentPolicyInput input, CancellationToken ct)
    {
        try { return Ok(await policies.CreateAsync(clinicId, input, AuditService.ForHttp(db, HttpContext), ct)); }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }
}
