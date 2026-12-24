using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>
/// The signed-in doctor's own public photo. There is deliberately no doctor
/// id in the route: identity comes from the token, so a doctor can only ever
/// change their own photo (editing another doctor's photo stays an admin
/// action). Storage is a public https URL only — the project has no safe
/// upload pipeline, and the server never fetches the URL (shape-checked by
/// <see cref="SafeImageUrl"/>). Null/empty clears it; the frontend then
/// shows an initials avatar. No generated/stock photo is ever seeded.
/// </summary>
[ApiController]
[Route("api/doctor/profile")]
[Authorize(Roles = "Doctor")]
public class DoctorProfileController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);

    private async Task<Doctor?> ApprovedDoctorAsync() =>
        await db.Doctors.Include(d => d.User)
            .FirstOrDefaultAsync(d => d.UserID == Uid && d.IsActive && d.User.IsActive &&
                d.ApprovalStatus == DoctorApprovalStatuses.Approved);

    private IActionResult NotApproved() => StatusCode(StatusCodes.Status403Forbidden,
        new { error = "حساب الطبيب غير مفعّل أو لم تتم الموافقة عليه بعد", code = "doctor_not_approved" });

    [HttpGet]
    public async Task<IActionResult> Mine()
    {
        var doctor = await ApprovedDoctorAsync();
        if (doctor is null) return NotApproved();
        return Ok(new
        {
            doctorId = doctor.DoctorID,
            doctorName = doctor.User.FullName,
            photoUrl = doctor.PhotoUrl
        });
    }

    [HttpPut("photo")]
    public async Task<IActionResult> UpdatePhoto(UpdateDoctorPhotoDto dto)
    {
        var photoUrl = string.IsNullOrWhiteSpace(dto.PhotoUrl) ? null : dto.PhotoUrl.Trim();
        if (photoUrl is not null && !SafeImageUrl.IsSafePublicHttps(photoUrl))
            return BadRequest(new
            {
                error = "رابط صورة الطبيب غير صالح: يلزم رابط https عام (بدون روابط داخلية أو ملفات svg/تنفيذية)",
                code = "invalid_photo_url"
            });
        var doctor = await ApprovedDoctorAsync();
        if (doctor is null) return NotApproved();
        await using var tx = await db.Database.BeginTransactionAsync();
        doctor.PhotoUrl = photoUrl;
        doctor.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.DoctorUpdated, "Doctor", doctor.DoctorID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctor.DoctorID,
                ["targetUserId"] = doctor.UserID,
                ["targetRole"] = "Doctor",
                ["changedFields"] = "photoUrl"
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { doctorId = doctor.DoctorID, photoUrl = doctor.PhotoUrl });
    }
}
