using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>
/// Privacy-safe receptionist follow-up queue. Responses contain scheduling identifiers only:
/// followUpId, clinicId, doctorId, doctorName, patientId, patientName, patientPhone,
/// recommendedAtUtc, status, linkedAppointmentId. Case titles, summaries, notes, addenda,
/// milestones and follow-up reasons are never selected or returned.
/// </summary>
[ApiController]
[Route("api/reception/follow-ups")]
[Authorize(Roles = "Receptionist")]
public sealed class ReceptionFollowUpsController(AppDbContext db, TimeProvider clock, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private NoShowProtectionOptions Protection => NoShowProtection.OptionsFrom(HttpContext?.RequestServices);
    private AuditService Audit => audit ?? AuditService.ForHttp(db, HttpContext);
    private static bool IsBusy(Exception ex) =>
        DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex);

    private Task<List<int>> ClinicIdsAsync() => Mapping.ReceptionistClinicIds(db, Uid);

    private static IQueryable<CareFollowUp> Scoped(AppDbContext db, List<int> clinicIds) =>
        db.CareFollowUps.Where(f => clinicIds.Contains(f.ClinicId) && f.Clinic.IsActive && f.Patient.IsActive &&
            db.DoctorClinics.Any(dc => dc.DoctorID == f.DoctorId && dc.ClinicID == f.ClinicId &&
                dc.IsActive && dc.Doctor.IsActive && dc.Clinic.IsActive));

    [HttpGet]
    public async Task<IActionResult> Queue(int? clinicId = null, int? skip = null, int? take = null)
    {
        var clinicIds = await ClinicIdsAsync();
        if (clinicId is int requested && !clinicIds.Contains(requested))
            return NotFound(new { error = "clinic_not_found" });
        var query = Scoped(db, clinicIds)
            .Where(f => f.Status == FollowUpStates.NeedsScheduling ||
                        f.Status == FollowUpStates.NeedsRescheduling ||
                        f.Status == FollowUpStates.MissedAppointment);
        if (clinicId is int cid) query = query.Where(f => f.ClinicId == cid);
        var total = await query.CountAsync();
        var (pageSkip, pageTake) = Pagination.From(HttpContext); _ = skip; _ = take;
        Pagination.SetTotal(HttpContext, total);
        var rows = await query
            .OrderBy(f => f.DueAtUtc).ThenBy(f => f.Id).Skip(pageSkip).Take(pageTake)
            .Select(f => new
            {
                followUpId = f.Id, clinicId = f.ClinicId, doctorId = f.DoctorId,
                patientId = f.PatientId, patientName = f.Patient.FullName, patientPhone = f.Patient.Phone,
                recommendedAtUtc = DateTime.SpecifyKind(f.RecommendedDueAtUtc ?? f.DueAtUtc, DateTimeKind.Utc),
                status = f.Status, linkedAppointmentId = f.BookedAppointmentId
            }).ToListAsync();
        var doctorIds = rows.Select(r => r.doctorId).Distinct().ToList();
        var doctorNames = await db.Doctors.Where(d => doctorIds.Contains(d.DoctorID))
            .Select(d => new { d.DoctorID, d.User.FullName })
            .ToDictionaryAsync(x => x.DoctorID, x => x.FullName);
        var auditEntry = Audit.Record(AuditActions.PiiListViewed, "CareFollowUp", "reception-queue", AuditOutcomes.Success,
            new Dictionary<string, object?> { ["count"] = rows.Count });
        await Audit.TrySaveStandaloneAsync(auditEntry);
        // Explicit projection: scheduling identifiers only, never clinical content.
        return Ok(rows.Select(r => new
        {
            followUpId = r.followUpId, clinicId = r.clinicId, doctorId = r.doctorId,
            doctorName = doctorNames.GetValueOrDefault(r.doctorId, ""), patientId = r.patientId,
            patientName = r.patientName,
            // B-41: bulk list masks phone (last 3 digits); full number via audited detail paths.
            patientPhone = string.IsNullOrWhiteSpace(r.patientPhone) || r.patientPhone.Length <= 3
                ? r.patientPhone : "***" + r.patientPhone[^3..],
            recommendedAtUtc = r.recommendedAtUtc,
            status = r.status, linkedAppointmentId = r.linkedAppointmentId
        }).ToList());
    }

    [HttpGet("{followUpId:int}/slots")]
    public async Task<IActionResult> Slots(int followUpId, int days = 14)
    {
        if (days is < 1 or > 31) return BadRequest(new { error = "days_invalid" });
        var clinicIds = await ClinicIdsAsync();
        var followUp = await Scoped(db, clinicIds).SingleOrDefaultAsync(f => f.Id == followUpId);
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        if (!FollowUpStates.Schedulable.Contains(followUp.Status, StringComparer.Ordinal) ||
            followUp.BookedAppointmentId is not null)
            return Conflict(new { error = "follow_up_not_schedulable" });
        var slots = await FollowUpBooking.AvailableSlotsAsync(db, clock, followUp, days);
        return Ok(new
        {
            followUpId = followUp.Id,
            slots = slots.Select(s => new
            {
                sessionId = s.SessionId, date = s.Date.ToString("yyyy-MM-dd"), startMinutes = s.StartMinutes,
                durationMinutes = s.DurationMinutes
            }).ToList()
        });
    }

    [HttpPost("{followUpId:int}/book")]
    public async Task<IActionResult> Book(int followUpId, DoctorFollowUpBookingDto dto)
    {
        var clinicIds = await ClinicIdsAsync();
        var followUp = await Scoped(db, clinicIds).SingleOrDefaultAsync(f => f.Id == followUpId);
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        if (!FollowUpStates.Schedulable.Contains(followUp.Status, StringComparer.Ordinal) ||
            followUp.BookedAppointmentId is not null)
            return Conflict(new { error = "follow_up_not_schedulable" });
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            db.ChangeTracker.Clear();
            followUp = await db.CareFollowUps.SingleOrDefaultAsync(f => f.Id == followUpId)
                ?? throw new ApiException(404, "follow_up_not_found");
            if (!FollowUpStates.Schedulable.Contains(followUp.Status, StringComparer.Ordinal) &&
                followUp.Status != FollowUpStates.MissedAppointment || followUp.BookedAppointmentId is not null)
                throw new ApiException(409, "follow_up_not_schedulable");
            var appointment = await FollowUpBooking.BookInTransactionAsync(db, clock, Audit, followUp,
                dto.SessionId, dto.StartMinutes, Uid, "Cash", noShowOptions: Protection);
            await tx.CommitAsync();
            return Ok(new
            {
                followUpId = followUp.Id, status = followUp.Status,
                linkedAppointmentId = appointment.AppointmentID
            });
        }
        catch (ApiException ex)
        {
            await tx.RollbackAsync();
            return StatusCode(ex.Status, new { error = ex.Message, code = ex.Code });
        }
        catch (Exception ex) when (IsBusy(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "appointment_slot_conflict" });
        }
    }
}

/// <summary>
/// Privacy-safe patient follow-up portal. Responses contain only followUpId, clinicId, clinicName,
/// doctorId, doctorName, recommendedAtUtc, status and linkedAppointmentId. Booking uses the real
/// booking engine with cash-only semantics and transactional concurrency protection.
/// </summary>
[ApiController]
[Route("api/patients/me/follow-ups")]
[Authorize(Roles = "Patient")]
public sealed class PatientFollowUpsController(AppDbContext db, TimeProvider clock, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private NoShowProtectionOptions Protection => NoShowProtection.OptionsFrom(HttpContext?.RequestServices);
    private AuditService Audit => audit ?? AuditService.ForHttp(db, HttpContext);
    private static bool IsBusy(Exception ex) =>
        DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex);

    private static IQueryable<CareFollowUp> Scoped(AppDbContext db, int uid) =>
        db.CareFollowUps.Where(f => f.Patient.OwnerUserID == uid && f.Patient.IsActive && f.Clinic.IsActive &&
            db.DoctorClinics.Any(dc => dc.DoctorID == f.DoctorId && dc.ClinicID == f.ClinicId &&
                dc.IsActive && dc.Doctor.IsActive && dc.Clinic.IsActive));

    [HttpGet]
    public async Task<IActionResult> Mine()
    {
        var rows = await Scoped(db, Uid)
            .Where(f => f.Status == FollowUpStates.NeedsScheduling ||
                        f.Status == FollowUpStates.NeedsRescheduling || f.Status == FollowUpStates.Scheduled ||
                        f.Status == FollowUpStates.MissedAppointment)
            .OrderBy(f => f.DueAtUtc).ThenBy(f => f.Id).Take(100)
            .Select(f => new
            {
                followUpId = f.Id, clinicId = f.ClinicId, clinicName = f.Clinic.Name,
                doctorId = f.DoctorId,
                recommendedAtUtc = DateTime.SpecifyKind(f.RecommendedDueAtUtc ?? f.DueAtUtc, DateTimeKind.Utc),
                status = f.Status, linkedAppointmentId = f.BookedAppointmentId
            }).ToListAsync();
        var doctorIds = rows.Select(r => r.doctorId).Distinct().ToList();
        var doctorNames = await db.Doctors.Where(d => doctorIds.Contains(d.DoctorID))
            .Select(d => new { d.DoctorID, d.User.FullName })
            .ToDictionaryAsync(x => x.DoctorID, x => x.FullName);
        // Explicit projection: follow-up scheduling fields only, never clinical content.
        return Ok(rows.Select(r => new
        {
            followUpId = r.followUpId, clinicId = r.clinicId, clinicName = r.clinicName, doctorId = r.doctorId,
            doctorName = doctorNames.GetValueOrDefault(r.doctorId, ""), recommendedAtUtc = r.recommendedAtUtc,
            status = r.status, linkedAppointmentId = r.linkedAppointmentId
        }).ToList());
    }

    [HttpGet("{followUpId:int}/slots")]
    public async Task<IActionResult> Slots(int followUpId, int days = 14)
    {
        if (days is < 1 or > 31) return BadRequest(new { error = "days_invalid" });
        var followUp = await Scoped(db, Uid).SingleOrDefaultAsync(f => f.Id == followUpId);
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        if (followUp.Status is not (FollowUpStates.NeedsScheduling or FollowUpStates.NeedsRescheduling or FollowUpStates.MissedAppointment) ||
            followUp.BookedAppointmentId is not null)
            return Conflict(new { error = "follow_up_not_schedulable" });
        var slots = await FollowUpBooking.AvailableSlotsAsync(db, clock, followUp, days);
        return Ok(new
        {
            followUpId = followUp.Id,
            slots = slots.Select(s => new
            {
                sessionId = s.SessionId, date = s.Date.ToString("yyyy-MM-dd"), startMinutes = s.StartMinutes,
                durationMinutes = s.DurationMinutes
            }).ToList()
        });
    }

    [HttpPost("{followUpId:int}/book")]
    public async Task<IActionResult> Book(int followUpId, DoctorFollowUpBookingDto dto)
    {
        var followUp = await Scoped(db, Uid).SingleOrDefaultAsync(f => f.Id == followUpId);
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        if (followUp.Status is not (FollowUpStates.NeedsScheduling or FollowUpStates.NeedsRescheduling or FollowUpStates.MissedAppointment) ||
            followUp.BookedAppointmentId is not null)
            return Conflict(new { error = "follow_up_not_schedulable" });
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            db.ChangeTracker.Clear();
            followUp = await db.CareFollowUps.SingleOrDefaultAsync(f => f.Id == followUpId)
                ?? throw new ApiException(404, "follow_up_not_found");
            if (!FollowUpStates.Schedulable.Contains(followUp.Status, StringComparer.Ordinal) &&
                followUp.Status != FollowUpStates.MissedAppointment || followUp.BookedAppointmentId is not null)
                throw new ApiException(409, "follow_up_not_schedulable");
            // Follow-up booking is clinician-recommended care (like rescheduling), so it is
            // exempt from the no-show self-booking gate; the confirmation deadline still applies.
            var appointment = await FollowUpBooking.BookInTransactionAsync(db, clock, Audit, followUp,
                dto.SessionId, dto.StartMinutes, Uid, "Cash", noShowOptions: Protection);
            await tx.CommitAsync();
            return Ok(new
            {
                followUpId = followUp.Id, status = followUp.Status,
                linkedAppointmentId = appointment.AppointmentID
            });
        }
        catch (ApiException ex)
        {
            await tx.RollbackAsync();
            return StatusCode(ex.Status, new { error = ex.Message, code = ex.Code });
        }
        catch (Exception ex) when (IsBusy(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "appointment_slot_conflict" });
        }
    }
}
