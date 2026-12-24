using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>
/// Reception-generated manual password-reset links for patients. There is no
/// email sending: the receptionist generates a secret one-time link and hands
/// it to the patient personally. Scope is deliberately narrow — only a
/// patient account (never staff/admin) that has at least one appointment at
/// a clinic this receptionist actively staffs. The raw link is returned
/// exactly once; only its SHA-256 hash is stored, and a new link revokes
/// older live ones for the same user.
/// </summary>
[ApiController]
[Route("api/reception/patients")]
[Authorize(Roles = "Receptionist")]
public sealed class ReceptionPasswordResetController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private AuditService Audit => audit ?? AuditService.ForHttp(db, HttpContext);

    [HttpPost("{id:int}/password-reset-link")]
    public async Task<IActionResult> CreatePasswordResetLink(int id)
    {
        var clinicIds = await Mapping.ReceptionistClinicIds(db, Uid);
        // id is the PatientID. The patient must belong to an account, be a
        // patient-only account, and have an appointment at one of this
        // receptionist's clinics; anything else is a plain 404 (no probing).
        var patient = await db.Patients.AsNoTracking()
            .FirstOrDefaultAsync(p => p.PatientID == id && p.IsActive && p.OwnerUserID != null);
        if (patient?.OwnerUserID is not { } ownerId ||
            !await db.Appointments.AnyAsync(a => a.PatientID == id && clinicIds.Contains(a.ClinicID)))
            return NotFound(new { error = "المريض غير موجود", code = "patient_not_found" });
        var target = await db.Users.AsNoTracking()
            .Include(u => u.UserRoles)
            .FirstOrDefaultAsync(u => u.UserID == ownerId);
        if (target is null || !target.UserRoles.Any(ur => ur.RoleID == Lookup.RolePatient) ||
            target.UserRoles.Any(ur => ur.RoleID != Lookup.RolePatient))
            return NotFound(new { error = "المريض غير موجود", code = "patient_not_found" });
        if (!target.IsActive)
            return Conflict(new { error = "الحساب غير مفعّل؛ تواصل مع الإدارة لتفعيله أولًا", code = "user_inactive" });
        var now = DateTime.UtcNow;
        var (link, token) = await PasswordResetLinks.CreateAsync(db, ownerId, Uid, now);
        Audit.Record(AuditActions.PasswordResetLinkCreated, "User", ownerId.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = ownerId, ["patientId"] = id, ["method"] = "reception_link"
            });
        await db.SaveChangesAsync();
        return Ok(new { resetPath = $"/#resetPassword={token}", expiresAtUtc = link.ExpiresAtUtc });
    }
}
