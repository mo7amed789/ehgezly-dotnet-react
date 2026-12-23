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
    [Required, StringLength(100, MinimumLength = 1)] public string IdempotencyKey { get; set; } = "";
}

[ApiController, Route("api/payments"), Authorize(Roles = "Patient")]
public sealed class PatientPaymentsController(AppDbContext db, PaymentService payments) : ControllerBase
{
    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout(CheckoutInput input, CancellationToken ct)
    {
        try
        {
            var attempt = await payments.CreateCheckoutAsync(input.AppointmentId, CurrentUser.Id(User), input.IdempotencyKey, ct);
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

    private static object View(Models.PaymentAttempt a) => new
    {
        attemptId = a.Id, a.AppointmentID, a.Provider, a.Status, a.Purpose, a.AmountMinor, a.Currency,
        checkoutUrl = (string?)null, a.ExpiresAtUtc, a.ReconciliationStatus, a.FailureCode
    };
}

[ApiController, Route("api/admin/clinics/{clinicId:int}/payment-policy"), Authorize(Roles = "PlatformAdmin")]
public sealed class ClinicPaymentPoliciesController(AppDbContext db, ClinicPaymentPolicyService policies) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(int clinicId) => Ok(await db.ClinicPaymentPolicies.AsNoTracking()
        .Where(x => x.ClinicID == clinicId).OrderByDescending(x => x.Version).ToListAsync());

    [HttpPost]
    public async Task<IActionResult> Create(int clinicId, PaymentPolicyInput input, CancellationToken ct)
    {
        try { return Ok(await policies.CreateAsync(clinicId, input, AuditService.ForHttp(db, HttpContext), ct)); }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }
}
