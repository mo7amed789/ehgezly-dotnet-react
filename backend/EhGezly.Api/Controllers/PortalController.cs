using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

[ApiController]
[Authorize]
public class PortalController(AppDbContext db, AuditService? audit = null, TimeProvider? clock = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);
    private DateTime NowUtc => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    internal static readonly string[] FamilyRelationships =
        { "Son", "Daughter", "Father", "Mother", "Spouse", "Brother", "Sister" };

    // ---- Family members (patient) ----
    [HttpGet("/api/patients/mine")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> MyPatients()
    {
        var (skip, take) = Pagination.From(HttpContext);
        var query = db.Patients.AsNoTracking().Where(p => p.OwnerUserID == Uid && p.IsActive);
        Pagination.SetTotal(HttpContext, await query.CountAsync());
        return Ok(await query
        .OrderBy(p => p.PatientID).Skip(skip).Take(take)
        .Select(p => new
        {
            id = p.PatientID, fullName = p.FullName,
            relationshipType = p.RelationshipType, phone = p.Phone
        }).ToListAsync());
    }

    // Patient-facing history. Draft doctor notes are deliberately excluded; only finalized
    // consultation notes are visible to the patient or account owner.
    [HttpGet("/api/patients/history")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> MyHistory(int? patientId = null)
    {
        var patients = await db.Patients
            .Where(p => p.OwnerUserID == Uid && p.IsActive)
            .OrderBy(p => p.PatientID)
            .Select(p => new
            {
                id = p.PatientID, fullName = p.FullName,
                relationshipType = p.RelationshipType, phone = p.Phone
            }).ToListAsync();

        var selected = patientId is null
            ? patients.FirstOrDefault()
            : patients.FirstOrDefault(p => p.id == patientId.Value);
        if (patientId is not null && selected is null)
            return NotFound(new { error = "patient_not_found" });
        if (selected is null)
            return Ok(new { patients, patient = (object?)null, encounters = Array.Empty<object>(), notes = Array.Empty<object>(), followUps = Array.Empty<object>() });

        var encounters = await db.Appointments
            .Where(a => a.PatientID == selected.id && a.Patient.OwnerUserID == Uid &&
                        a.BookingStatusID == Lookup.Completed)
            .Include(a => a.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(a => a.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .OrderByDescending(a => a.AppointmentDate).ThenByDescending(a => a.AppointmentTime)
            .Take(100).ToListAsync();

        var notes = await db.ClinicalNotes
            .Where(n => n.PatientId == selected.id && n.Status == ClinicalNoteStates.Finalized &&
                        n.Appointment.Patient.OwnerUserID == Uid)
            .Include(n => n.Addenda)
            .OrderByDescending(n => n.CreatedAtUtc)
            .Take(100).ToListAsync();

        var followUps = await db.CareFollowUps
            .Where(f => f.PatientId == selected.id && f.Patient.OwnerUserID == Uid)
            .Include(f => f.Clinic)
            .OrderByDescending(f => f.DueAtUtc)
            .Take(100).ToListAsync();
        var doctorIds = followUps.Select(f => f.DoctorId).Distinct().ToList();
        var doctorNames = await db.Doctors.Where(d => doctorIds.Contains(d.DoctorID))
            .Include(d => d.User)
            .ToDictionaryAsync(d => d.DoctorID, d => d.User.FullName);

        return Ok(new
        {
            patients,
            patient = selected,
            encounters = encounters.Select(a => new
            {
                appointmentId = a.AppointmentID,
                date = a.AppointmentDate.ToString("yyyy-MM-dd"),
                startMinutes = a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute,
                doctorName = a.DoctorClinic.Doctor.User.FullName,
                clinicName = a.DoctorClinic.Clinic.Name,
                latitude = a.DoctorClinic.Clinic.Latitude,
                longitude = a.DoctorClinic.Clinic.Longitude,
                reason = a.VisitReason,
                status = Lookup.StatusName(a.BookingStatusID)
            }),
            notes = notes.Select(n => new
            {
                appointmentId = n.AppointmentId,
                body = n.Body,
                finalizedAtUtc = DateTime.SpecifyKind(n.FinalizedAtUtc ?? n.UpdatedAtUtc, DateTimeKind.Utc),
                addenda = n.Addenda.OrderBy(a => a.CreatedAtUtc).Select(a => new
                {
                    body = a.Body,
                    createdAtUtc = DateTime.SpecifyKind(a.CreatedAtUtc, DateTimeKind.Utc)
                })
            }),
            followUps = followUps.Select(f => new
            {
                id = f.Id,
                dueAtUtc = DateTime.SpecifyKind(f.DueAtUtc, DateTimeKind.Utc),
                plan = f.Plan,
                status = f.Status,
                doctorName = doctorNames.GetValueOrDefault(f.DoctorId, ""),
                clinicName = f.Clinic.Name,
                latitude = f.Clinic.Latitude,
                longitude = f.Clinic.Longitude,
                bookedAppointmentId = f.BookedAppointmentId
            })
        });
    }

    [HttpPost("/api/patients/family")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> AddFamily(FamilyMemberDto dto)
    {
        if (!FamilyRelationships.Contains(dto.RelationshipType))
            return BadRequest(new { error = "نوع قرابة غير صالح", code = "invalid_relationship" });
        string? phone = null;
        if (!string.IsNullOrWhiteSpace(dto.Phone))
        {
            phone = IdentityNormalize.Phone(dto.Phone);
            if (phone is null)
                return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        }
        // Low-4: family size cap, enforced inside a transaction after touching
        // the owner row (N-06 pattern) so parallel adds serialize on SQLite's
        // write lock and re-count instead of racing check-then-insert past 20.
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Users.Where(u => u.UserID == Uid)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.UpdatedAt, u => u.UpdatedAt));
        if (await db.Patients.CountAsync(p => p.OwnerUserID == Uid && p.IsActive) >= 20)
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "وصلت للحد الأقصى لأفراد العائلة", code = "family_limit" });
        }
        var patient = new Patient
        {
            OwnerUserID = Uid, FullName = dto.FullName.Trim(),
            RelationshipType = dto.RelationshipType, Phone = phone
        };
        db.Patients.Add(patient);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            id = patient.PatientID, fullName = patient.FullName,
            relationshipType = patient.RelationshipType, phone = patient.Phone
        });
    }

    /// <summary>Edit a family member (owner only). The Self profile is edited via PUT /api/me
    /// and can neither be re-related nor removed through the family endpoints.</summary>
    [HttpPut("/api/patients/family/{patientId:int}")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> UpdateFamily(int patientId, FamilyMemberDto dto)
    {
        if (!FamilyRelationships.Contains(dto.RelationshipType))
            return BadRequest(new { error = "نوع قرابة غير صالح", code = "invalid_relationship" });
        string? phone = null;
        if (!string.IsNullOrWhiteSpace(dto.Phone))
        {
            phone = IdentityNormalize.Phone(dto.Phone);
            if (phone is null)
                return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        }
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var patient = await db.Patients.FirstOrDefaultAsync(p =>
            p.PatientID == patientId && p.OwnerUserID == Uid && p.IsActive);
        if (patient is null) { await tx.RollbackAsync(); return NotFound(new { error = "patient_not_found" }); }
        if (patient.RelationshipType == "Self")
        {
            await tx.RollbackAsync();
            return BadRequest(new { error = "الملف الشخصي يُعدَّل من إعدادات الحساب", code = "self_patient_protected" });
        }
        var changed = new List<string>();
        var fullName = dto.FullName.Trim();
        if (patient.FullName != fullName) changed.Add("fullName");
        if (patient.RelationshipType != dto.RelationshipType) changed.Add("relationshipType");
        if (patient.Phone != phone) changed.Add("phone");
        patient.FullName = fullName;
        patient.RelationshipType = dto.RelationshipType;
        patient.Phone = phone;
        patient.UpdatedAt = NowUtc;
        Audit.Record(AuditActions.FamilyMemberUpdated, "Patient", patient.PatientID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["patientId"] = patient.PatientID,
                ["targetUserId"] = Uid,
                ["changedFields"] = changed.Count == 0 ? "none" : string.Join(":", changed),
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            id = patient.PatientID, fullName = patient.FullName,
            relationshipType = patient.RelationshipType, phone = patient.Phone
        });
    }

    /// <summary>
    /// Remove a family member (owner only). With any clinical/booking history the row is
    /// deactivated (history preserved); with no references at all it is hard-deleted.
    /// A future occupying booking blocks removal until it is cancelled/completed.
    /// </summary>
    [HttpDelete("/api/patients/family/{patientId:int}")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> DeleteFamily(int patientId)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var patient = await db.Patients.FirstOrDefaultAsync(p =>
            p.PatientID == patientId && p.OwnerUserID == Uid);
        if (patient is null) { await tx.RollbackAsync(); return NotFound(new { error = "patient_not_found" }); }
        if (patient.RelationshipType == "Self")
        {
            await tx.RollbackAsync();
            return BadRequest(new { error = "لا يمكن حذف الملف الشخصي", code = "self_patient_protected" });
        }
        if (!patient.IsActive)
        {
            await tx.RollbackAsync();
            return Ok(new { id = patient.PatientID, isActive = false, deleted = false });
        }
        var nowCairo = CairoTime.FromUtc(NowUtc);
        var today = DateOnly.FromDateTime(nowCairo);
        var nowMinutes = nowCairo.Hour * 60 + nowCairo.Minute;
        var futureBookings = await db.Appointments.AsNoTracking()
            .Where(a => a.PatientID == patientId &&
                        Lookup.Occupying.Contains(a.BookingStatusID) &&
                        a.AppointmentDate >= today)
            .Select(a => new { a.AppointmentDate, a.AppointmentTime }).ToListAsync();
        if (futureBookings.Any(a => a.AppointmentDate > today ||
                a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute > nowMinutes))
        {
            await tx.RollbackAsync();
            return Conflict(new
            {
                error = "لدى فرد العائلة حجز مستقبلي قائم؛ ألغه أولاً",
                code = "family_member_has_future_bookings"
            });
        }
        var hasHistory =
            await db.Appointments.AnyAsync(a => a.PatientID == patientId) ||
            await db.ClinicalNotes.AnyAsync(n => n.PatientId == patientId) ||
            await db.CareCases.AnyAsync(c => c.PatientId == patientId) ||
            await db.CareFollowUps.AnyAsync(f => f.PatientId == patientId) ||
            await db.NoShowStrikes.AnyAsync(s => s.PatientID == patientId);
        var deleted = false;
        if (hasHistory)
        {
            patient.IsActive = false;
            patient.UpdatedAt = NowUtc;
        }
        else
        {
            db.Patients.Remove(patient);
            deleted = true;
        }
        Audit.Record(deleted ? AuditActions.FamilyMemberDeleted : AuditActions.FamilyMemberDeactivated,
            "Patient", patientId.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["patientId"] = patientId,
                ["targetUserId"] = Uid,
                ["isActive"] = false,
            });
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException)
        {
            // Unexpected reference (FK): fall back to safe deactivation in a fresh transaction.
            await tx.RollbackAsync();
            db.ChangeTracker.Clear();
            await using var tx2 = await db.Database.BeginTransactionAsync();
            var row = await db.Patients.FirstOrDefaultAsync(p =>
                p.PatientID == patientId && p.OwnerUserID == Uid);
            if (row is null) { await tx2.RollbackAsync(); return NotFound(new { error = "patient_not_found" }); }
            row.IsActive = false;
            row.UpdatedAt = NowUtc;
            Audit.Record(AuditActions.FamilyMemberDeactivated, "Patient", patientId.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["patientId"] = patientId, ["targetUserId"] = Uid, ["isActive"] = false,
                });
            await db.SaveChangesAsync();
            await tx2.CommitAsync();
            return Ok(new { id = patientId, isActive = false, deleted = false });
        }
        return Ok(new { id = patientId, isActive = false, deleted });
    }

    // ---- Notifications ----
    [HttpGet("/api/notifications")]
    public async Task<IActionResult> Notifications(int pageSize = 100, int? beforeId = null)
    {
        if (pageSize < 1 || pageSize > 100 || beforeId <= 0)
            return BadRequest(new { error = "invalid_pagination" });
        return Ok(await db.Notifications
        .Where(n => n.UserID == Uid)
        .Where(n => beforeId == null || n.NotificationID < beforeId)
        .OrderByDescending(n => n.NotificationID).Take(pageSize)
        .Select(n => new
        {
            id = n.NotificationID, title = n.Title, body = n.Body,
            isRead = n.IsRead, createdAt = n.CreatedAt,
            relatedAppointmentId = n.RelatedAppointmentID
        }).ToListAsync());
    }

    [HttpPost("/api/notifications/read-all")]
    public async Task<IActionResult> ReadAll()
    {
        var updated = await db.Notifications
            .Where(n => n.UserID == Uid && !n.IsRead)
            .ExecuteUpdateAsync(set => set
                .SetProperty(n => n.IsRead, true)
                .SetProperty(n => n.ReadAt, DateTime.UtcNow));
        return Ok(new { updated });
    }

    [HttpGet("/api/notifications/unread-count")]
    public async Task<IActionResult> UnreadCount() =>
        Ok(new { count = await db.Notifications.CountAsync(n => n.UserID == Uid && !n.IsRead) });

    [HttpPost("/api/notifications/{id:int}/read")]
    public async Task<IActionResult> ReadOne(int id)
    {
        var notification = await db.Notifications.FirstOrDefaultAsync(n => n.NotificationID == id && n.UserID == Uid);
        if (notification is null) return NotFound(new { error = "الإشعار غير موجود" });
        if (!notification.IsRead)
        {
            notification.IsRead = true;
            notification.ReadAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        return Ok(new { id = notification.NotificationID, isRead = true });
    }

    [HttpGet("/api/notifications/preferences")]
    public async Task<IActionResult> NotificationPreferences()
    {
        var preference = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserID == Uid);
        return Ok(new { preferredLanguage = preference?.PreferredLanguage ?? "ar" });
    }

    [HttpPut("/api/notifications/preferences")]
    public async Task<IActionResult> UpdateNotificationPreferences(NotificationPreferenceDto dto)
    {
        var language = (dto.PreferredLanguage ?? "").Trim().ToLowerInvariant();
        if (language is not ("ar" or "en")) return BadRequest(new { error = "language must be ar or en" });
        var preference = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserID == Uid);
        if (preference is null)
        {
            preference = new NotificationPreference { UserID = Uid };
            db.NotificationPreferences.Add(preference);
        }
        preference.PreferredLanguage = language;
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            // B-24: concurrent first-write; apply to the winner's row.
            db.ChangeTracker.Clear();
            await db.NotificationPreferences.Where(p => p.UserID == Uid)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.PreferredLanguage, language));
        }
        return Ok(new { preferredLanguage = preference.PreferredLanguage });
    }

    // ---- Sessions (doctor: own, receptionist: assigned clinics, admin: all) ----
    [HttpGet("/api/sessions")]
    [Authorize(Roles = "Doctor,Receptionist,PlatformAdmin")]
    public async Task<IActionResult> Sessions()
    {
        var today = CairoTime.Today;
        var q = db.DoctorSessions
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .Where(s => s.IsActive && s.SessionDate >= today);
        if (!User.IsInRole("PlatformAdmin"))
        {
            // B-28: union of doctor-own and receptionist-clinic scopes.
            var isDoctor = User.IsInRole("Doctor");
            var clinicIds = User.IsInRole("Receptionist")
                ? await Mapping.ReceptionistClinicIds(db, Uid) : new List<int>();
            q = q.Where(s => (isDoctor && s.DoctorClinic.Doctor.UserID == Uid) ||
                             clinicIds.Contains(s.ClinicID));
        }
        var (skip, take) = Pagination.From(HttpContext, defaultTake: 300);
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        var sessions = await q.AsNoTracking().OrderBy(s => s.SessionDate).ThenBy(s => s.StartTime)
            .Skip(skip).Take(take).ToListAsync();
        var ids = sessions.Select(s => s.SessionID).ToList();
        var counts = await db.Appointments
            .Where(a => ids.Contains(a.SessionID) && Lookup.Occupying.Contains(a.BookingStatusID))
            .GroupBy(a => a.SessionID)
            .Select(g => new { SessionID = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SessionID, x => x.Count);
        return Ok(sessions.Select(s => new
        {
            sessionId = s.SessionID, doctorId = s.DoctorID, clinicId = s.ClinicID,
            doctorName = s.DoctorClinic.Doctor.User.FullName,
            clinicName = s.DoctorClinic.Clinic.Name,
            date = s.SessionDate.ToString("yyyy-MM-dd"),
            startMinutes = s.StartTime.Hour * 60 + s.StartTime.Minute,
            endMinutes = s.EndTime.Hour * 60 + s.EndTime.Minute,
            capacity = s.MaxPatients,
            bookedCount = counts.GetValueOrDefault(s.SessionID),
            isBookable = s.IsBookable,
            source = s.SourceExceptionID is not null ? "extra" : s.ScheduleID is not null ? "schedule" : "manual"
        }));
    }
}

[ApiController]
[Route("api/admin")]
[Authorize(Roles = "PlatformAdmin")]
public class AdminController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);

    [HttpPost("clinics")]
    public async Task<IActionResult> AddClinic(ClinicDto dto)
    {
        if (!ClinicCoordinates.IsValid(dto.Latitude, dto.Longitude))
            return BadRequest(new { error = ClinicCoordinates.ErrorMessage, code = ClinicCoordinates.ErrorCode });
        // Photos are part of the create flow: validate the whole set before
        // creating anything, so one bad photo rejects the request atomically.
        if (ClinicPhotos.ValidateSet(dto.Photos) is { } photoError)
            return BadRequest(new { error = photoError.Error, code = photoError.Code });
        var clinic = new Clinic
        {
            Name = dto.Name.Trim(), Address = dto.Address.Trim(),
            Phone = string.IsNullOrWhiteSpace(dto.Phone) ? null : dto.Phone.Trim(),
            Email = string.IsNullOrWhiteSpace(dto.Email) ? null : dto.Email.Trim().ToLowerInvariant(),
            Latitude = dto.Latitude, Longitude = dto.Longitude
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Clinics.Add(clinic);
        await db.SaveChangesAsync();
        if (dto.Photos is { Count: > 0 })
            ClinicPhotos.AddSet(db, clinic.ClinicID, dto.Photos);
        Audit.Record(AuditActions.ClinicCreated, "Clinic", clinic.ClinicID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["clinicId"] = clinic.ClinicID,
                ["photoCount"] = dto.Photos?.Count ?? 0
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            id = clinic.ClinicID, name = clinic.Name, address = clinic.Address,
            latitude = clinic.Latitude, longitude = clinic.Longitude,
            photos = await ClinicPhotos.ListAsync(db, clinic.ClinicID)
        });
    }

    [HttpPost("specializations")]
    public async Task<IActionResult> AddSpecialization(SpecializationDto dto)
    {
        var name = dto.Name.Trim();
        if (await db.Specializations.AnyAsync(s => s.Name == name))
            return Conflict(new { error = "التخصص موجود بالفعل" });
        var spec = new Specialization { Name = name };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Specializations.Add(spec);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(); db.ChangeTracker.Clear();
            return Conflict(new { error = "التخصص موجود بالفعل" });
        }
        Audit.Record(AuditActions.SpecializationCreated, "Specialization", spec.SpecializationID.ToString(),
            AuditOutcomes.Success);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { id = spec.SpecializationID, name = spec.Name });
    }

    [HttpPost("doctors")]
    public async Task<IActionResult> AddDoctor(DoctorDto dto)
    {
        var email = IdentityNormalize.Email(dto.Email);
        var phone = IdentityNormalize.Phone(dto.Phone);
        if (phone is null) return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        if (string.IsNullOrWhiteSpace(dto.Password))
            return BadRequest(new { error = "كلمة المرور مطلوبة", code = "password_required" });
        if (PasswordPolicy.Validate(dto.Password, email) is { } policyError)
            return BadRequest(new { error = "كلمة المرور ضعيفة أو شائعة", code = policyError });
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == email || u.NormalizedPhone == phone))
            return Conflict(new { error = "البريد الإلكتروني أو رقم الهاتف مسجل بالفعل", code = "identity_conflict" });
        if (!await db.Specializations.AnyAsync(s => s.SpecializationID == dto.SpecializationID && s.IsActive))
            return BadRequest(new { error = "تخصص غير صالح" });
        if (!await db.Clinics.AnyAsync(c => c.ClinicID == dto.ClinicID && c.IsActive))
            return BadRequest(new { error = "عيادة غير صالحة" });
        var photoUrl = string.IsNullOrWhiteSpace(dto.PhotoUrl) ? null : dto.PhotoUrl.Trim();
        if (photoUrl is not null && !SafeImageUrl.IsSafePublicHttps(photoUrl))
            return BadRequest(new
            {
                error = "رابط صورة الطبيب غير صالح: يلزم رابط https عام (بدون روابط داخلية أو ملفات svg/تنفيذية)",
                code = "invalid_photo_url"
            });

        var user = new User
        {
            FullName = dto.FullName.Trim(), Email = email, Phone = phone,
            NormalizedEmail = email, NormalizedPhone = phone,
            SecurityStamp = AuthCookies.NewStamp(), MustChangePassword = true
        };
        user.PasswordHash = new PasswordHasher<User>().HashPassword(user, dto.Password!);
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleDoctor });
        var doctor = new Doctor
        {
            User = user, SpecializationID = dto.SpecializationID,
            Subtitle = dto.Subtitle?.Trim(), PhotoUrl = photoUrl
        };
        doctor.DoctorClinics.Add(new DoctorClinic
        {
            ClinicID = dto.ClinicID, ConsultationPrice = dto.Price,
            ConsultationDurationMinutes = dto.DurationMinutes
        });
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Doctors.Add(doctor);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(); db.ChangeTracker.Clear();
            return Conflict(new { error = "البريد الإلكتروني أو رقم الهاتف مسجل بالفعل", code = "identity_conflict" });
        }
        Audit.Record(AuditActions.DoctorCreated, "Doctor", doctor.DoctorID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctor.DoctorID,
                ["targetUserId"] = user.UserID,
                ["targetRole"] = "Doctor",
                ["clinicId"] = dto.ClinicID,
            });
        await db.SaveChangesAsync();
        // New doctor-clinic link gets the default schedule (previously a Seed side effect),
        // then sessions are generated inside the same transaction (B-48).
        await SchedulingService.EnsureDefaultSchedulesAsync(db, doctor.DoctorClinics.First());
        await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { doctorId = doctor.DoctorID, doctorName = user.FullName, photoUrl = doctor.PhotoUrl });
    }

    [HttpPost("assignments")]
    public async Task<IActionResult> AddAssignment(AssignmentDto dto)
    {
        if (!await db.Doctors.AnyAsync(d => d.DoctorID == dto.DoctorID && d.IsActive && d.User.IsActive))
            return BadRequest(new { error = "طبيب غير صالح" });
        if (!await db.Clinics.AnyAsync(c => c.ClinicID == dto.ClinicID && c.IsActive))
            return BadRequest(new { error = "عيادة غير صالحة" });
        if (await db.DoctorClinics.AnyAsync(dc =>
                dc.DoctorID == dto.DoctorID && dc.ClinicID == dto.ClinicID))
            return Conflict(new { error = "الطبيب مرتبط بهذه العيادة بالفعل" });
        await using var tx = await db.Database.BeginTransactionAsync();
        var assignment = new DoctorClinic
        {
            DoctorID = dto.DoctorID, ClinicID = dto.ClinicID,
            ConsultationPrice = dto.Price, ConsultationDurationMinutes = dto.DurationMinutes
        };
        db.DoctorClinics.Add(assignment);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(); db.ChangeTracker.Clear();
            return Conflict(new { error = "الطبيب مرتبط بهذه العيادة بالفعل" });
        }
        Audit.Record(AuditActions.AssignmentCreated, "DoctorClinic", $"{dto.DoctorID}:{dto.ClinicID}",
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = dto.DoctorID,
                ["clinicId"] = dto.ClinicID,
                ["isActive"] = true,
            });
        await db.SaveChangesAsync();
        await SchedulingService.EnsureDefaultSchedulesAsync(db, assignment);
        await SchedulingService.SyncSessionsAsync(db); // B-48: inside the same transaction
        await tx.CommitAsync();
        return Ok(new { ok = true });
    }

    /// Supervision only: close a session to new bookings (existing bookings
    /// are kept, their owners are notified in-app once, and reception handles
    /// rescheduling). Sessions are generated from the doctor's own schedule;
    /// there is deliberately no manual session-create endpoint.
    [HttpPost("sessions/{id:int}/close")]
    public async Task<IActionResult> CloseSession(int id)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var session = await db.DoctorSessions.FirstOrDefaultAsync(s => s.SessionID == id);
        if (session is null)
        {
            await tx.RollbackAsync();
            return NotFound(new { error = "الجلسة غير موجودة" });
        }
        var booked = await db.Appointments.CountAsync(a =>
            a.SessionID == id && Lookup.Occupying.Contains(a.BookingStatusID));
        var wasBookable = session.IsBookable;
        session.IsBookable = false;
        session.ClosedByAdminAtUtc = DateTime.UtcNow;
        session.UpdatedAt = DateTime.UtcNow;
        // Notify only on the open->closed transition; the dedupe inside also
        // makes a repeat close (or a prior sync closure notice) a no-op.
        var notified = wasBookable
            ? await SchedulingService.NotifySessionChangeAsync(db, id, "closed")
            : 0;
        Audit.Record(AuditActions.SessionClosed, "DoctorSession", session.SessionID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["sessionId"] = session.SessionID, ["doctorId"] = session.DoctorID,
                ["clinicId"] = session.ClinicID, ["count"] = booked
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { ok = true, bookedCount = booked, notifiedCount = notified });
    }

    [HttpGet("reports")]
    public async Task<IActionResult> Reports([FromQuery] string? from = null, [FromQuery] string? to = null)
    {
        // B-29: bounded window (default -90d..+90d so paid future bookings count) + SQL aggregation, no N+1,
        // no load-everything-then-scan. Money sums use minor-unit-safe decimals in SQL.
        var today = CairoTime.Today;
        var fromDate = DateOnly.TryParseExact(from, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var f) ? f : today.AddDays(-90);
        var toDate = DateOnly.TryParseExact(to, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var t) ? t : today.AddDays(90);
        if (toDate < fromDate) (fromDate, toDate) = (toDate, fromDate);
        if (toDate.DayNumber - fromDate.DayNumber > 366) fromDate = toDate.AddDays(-366);

        var appts = db.Appointments.AsNoTracking()
            .Where(a => a.AppointmentDate >= fromDate && a.AppointmentDate <= toDate);
        var apptIds = appts.Select(a => a.AppointmentID);
        var settled = db.Payments.AsNoTracking()
            .Where(p => p.PaidAt != null && apptIds.Contains(p.AppointmentID));

        var byStatusRows = await appts.GroupBy(a => a.BookingStatusID)
            .Select(g => new { StatusId = g.Key, Count = g.Count() }).ToListAsync();
        var byStatus = Enumerable.Range(1, 8).Select(id => new
        {
            status = Lookup.StatusName(id),
            count = byStatusRows.FirstOrDefault(r => r.StatusId == id)?.Count ?? 0
        }).ToList();

        var grossCaptured = await settled.SumAsync(p => (decimal?)p.Amount) ?? 0m;
        var confirmedRefunded = await settled.SumAsync(p => (decimal?)p.RefundedAmount) ?? 0m;
        var onlineDeposits = await settled.Where(p => p.Purpose == PaymentModels.BookingDeposit)
            .SumAsync(p => (decimal?)p.Amount) ?? 0m;
        var cashCollected = await settled.Where(p => p.PaymentMethodID == Lookup.MethodCash)
            .SumAsync(p => (decimal?)p.Amount) ?? 0m;
        var cashRefunded = await settled.Where(p => p.PaymentMethodID == Lookup.MethodCash)
            .SumAsync(p => (decimal?)p.RefundedAmount) ?? 0m;
        var paidCount = await appts.CountAsync(a => a.Payments.Any(p =>
            p.PaymentStatusID == Lookup.PayPaid || p.PaymentStatusID == Lookup.PayPartial));
        var consultationValueMinor = await db.AppointmentFinancialTerms.AsNoTracking()
            .Where(x => apptIds.Contains(x.AppointmentID))
            .SumAsync(x => (long?)x.ConsultationAmountMinor) ?? 0L;
        var consultationValueFallback = await appts
            .Where(a => !db.AppointmentFinancialTerms.Any(x => x.AppointmentID == a.AppointmentID))
            .SumAsync(a => (decimal?)a.ConsultationPrice) ?? 0m;
        var pendingReservationsMinor = await db.PaymentRefundRequests.AsNoTracking()
            .Where(r => r.Status == "RefundPending" || r.Status == "Unknown" || r.Status == "ProviderConfirmed")
            .SumAsync(r => (long?)r.AmountMinor) ?? 0L;
        var reconciliationExceptions = await db.PaymentAttempts.AsNoTracking()
            .CountAsync(a => a.Status == "RequiresReconciliation" || a.ReconciliationStatus == "PendingReview");
        reconciliationExceptions += await db.PaymentProviderEvents.AsNoTracking()
            .CountAsync(e => (e.ProcessingStatus == "RequiresReconciliation" || e.ProcessingStatus == "Rejected") &&
                !db.PaymentAttempts.Any(a => a.Id == e.PaymentAttemptId &&
                    (a.Status == "RequiresReconciliation" || a.ReconciliationStatus == "PendingReview")));

        // Per-clinic + outstanding via one grouped projection each (bounded by clinics/appointments in window).
        var clinicRows = await appts.GroupBy(a => a.ClinicID)
            .Select(g => new { ClinicId = g.Key, Count = g.Count(),
                Completed = g.Count(a => a.BookingStatusID == Lookup.Completed) }).ToListAsync();
        var clinicRevenue = await settled
            .GroupBy(p => p.Appointment.ClinicID)
            .Select(g => new { ClinicId = g.Key, Net = g.Sum(p => p.Amount - p.RefundedAmount) })
            .ToListAsync();
        var clinics = await db.Clinics.AsNoTracking().OrderBy(c => c.ClinicID)
            .Select(c => new { c.ClinicID, c.Name, c.IsActive }).ToListAsync();

        // Outstanding balances: per-appointment net in one grouped query, terms in one query.
        var netByAppt = await settled.GroupBy(p => p.AppointmentID)
            .Select(g => new { AppointmentId = g.Key, Net = g.Sum(p => p.Amount - p.RefundedAmount),
                Refunded = g.Sum(p => p.RefundedAmount) })
            .ToDictionaryAsync(x => x.AppointmentId);
        var termsByAppt = await db.AppointmentFinancialTerms.AsNoTracking()
            .Where(x => apptIds.Contains(x.AppointmentID))
            .ToDictionaryAsync(x => x.AppointmentID, x => x.ConsultationAmountMinor);
        var apptRows = await appts
            .Select(a => new { a.AppointmentID, a.BookingStatusID, a.ConsultationPrice }).ToListAsync();
        decimal Outstanding() => apptRows.Sum(a =>
        {
            var total = termsByAppt.TryGetValue(a.AppointmentID, out var minor)
                ? minor / 100m : a.ConsultationPrice;
            var net = netByAppt.TryGetValue(a.AppointmentID, out var n) ? n.Net : 0m;
            var refunded = netByAppt.TryGetValue(a.AppointmentID, out var r) ? r.Refunded : 0m;
            return a.BookingStatusID is Lookup.Cancelled or Lookup.Rescheduled or Lookup.NoShow ||
                (a.BookingStatusID == Lookup.Completed && refunded > 0)
                ? 0m : Math.Max(0m, total - net);
        });

        return Ok(new
        {
            from = fromDate.ToString("yyyy-MM-dd"),
            to = toDate.ToString("yyyy-MM-dd"),
            totalAppointments = apptRows.Count,
            totalDoctors = await db.Doctors.CountAsync(d => d.IsActive),
            totalClinics = clinics.Count(c => c.IsActive),
            totalPatients = await db.Patients.CountAsync(),
            totalUsers = await db.Users.CountAsync(),
            consultationValue = consultationValueMinor / 100m + consultationValueFallback,
            revenue = grossCaptured - confirmedRefunded,
            grossRevenue = grossCaptured,
            refundedTotal = confirmedRefunded,
            grossCapturedFunds = grossCaptured,
            confirmedRefundedFunds = confirmedRefunded,
            netCapturedFunds = grossCaptured - confirmedRefunded,
            onlineDeposits,
            cashCollected,
            cashNetCollected = cashCollected - cashRefunded,
            pendingRefundReservations = pendingReservationsMinor / 100m,
            reconciliationExceptions,
            outstandingClinicBalances = Outstanding(),
            paidCount,
            pendingHolds = byStatusRows.FirstOrDefault(r => r.StatusId == Lookup.Pending)?.Count ?? 0,
            fullyRefundedCancelledCount = apptRows.Count(a =>
                a.BookingStatusID == Lookup.Cancelled &&
                netByAppt.TryGetValue(a.AppointmentID, out var n) && n.Net <= 0),
            byStatus,
            byClinic = clinics.Select(c => new
            {
                clinicId = c.ClinicID, clinicName = c.Name,
                appointments = clinicRows.FirstOrDefault(r => r.ClinicId == c.ClinicID)?.Count ?? 0,
                completed = clinicRows.FirstOrDefault(r => r.ClinicId == c.ClinicID)?.Completed ?? 0,
                revenue = clinicRevenue.FirstOrDefault(r => r.ClinicId == c.ClinicID)?.Net ?? 0m
            })
        });
    }

    /// <summary>
    /// CSV export of the admin report (PlatformAdmin only, controller-level):
    /// one aggregate row per clinic plus a TOTAL row. No patient/doctor PII —
    /// clinic name is the only free-text field and it is formula-escaped.
    /// Window: ?from=yyyy-MM-dd&amp;to=yyyy-MM-dd (default today-90..today+90,
    /// max 366 days; invalid/reversed/oversized windows are explicit 400s,
    /// never silently clamped). UTF-8 with BOM so Arabic opens correctly in
    /// Excel. The export is audited (report.exported, row count only).
    /// </summary>
    [HttpGet("reports/export.csv")]
    public async Task<IActionResult> ExportReportsCsv([FromQuery] string? from = null,
        [FromQuery] string? to = null)
    {
        var today = CairoTime.Today;
        DateOnly fromDate, toDate;
        if (from is null) fromDate = today.AddDays(-90);
        else if (!DateOnly.TryParseExact(from, "yyyy-MM-dd",
                     System.Globalization.CultureInfo.InvariantCulture,
                     System.Globalization.DateTimeStyles.None, out fromDate))
            return BadRequest(new { error = "تاريخ البداية غير صالح (yyyy-MM-dd)", code = "invalid_date_range" });
        if (to is null) toDate = today.AddDays(90);
        else if (!DateOnly.TryParseExact(to, "yyyy-MM-dd",
                     System.Globalization.CultureInfo.InvariantCulture,
                     System.Globalization.DateTimeStyles.None, out toDate))
            return BadRequest(new { error = "تاريخ النهاية غير صالح (yyyy-MM-dd)", code = "invalid_date_range" });
        if (toDate < fromDate)
            return BadRequest(new { error = "تاريخ النهاية قبل تاريخ البداية", code = "invalid_date_range" });
        if (toDate.DayNumber - fromDate.DayNumber > 366)
            return BadRequest(new { error = "نافذة التقرير أكبر من 366 يوماً", code = "report_window_too_large" });

        var appts = db.Appointments.AsNoTracking()
            .Where(a => a.AppointmentDate >= fromDate && a.AppointmentDate <= toDate);
        var clinicRows = await appts.GroupBy(a => a.ClinicID)
            .Select(g => new
            {
                ClinicId = g.Key,
                Appointments = g.Count(),
                Completed = g.Count(a => a.BookingStatusID == Lookup.Completed),
                Cancelled = g.Count(a => a.BookingStatusID == Lookup.Cancelled),
                NoShow = g.Count(a => a.BookingStatusID == Lookup.NoShow),
                PendingHolds = g.Count(a => a.BookingStatusID == Lookup.Pending),
                Paid = g.Count(a => a.Payments.Any(p =>
                    p.PaymentStatusID == Lookup.PayPaid || p.PaymentStatusID == Lookup.PayPartial)),
            }).ToListAsync();
        var apptIds = appts.Select(a => a.AppointmentID);
        var clinicMoney = await db.Payments.AsNoTracking()
            .Where(p => p.PaidAt != null && apptIds.Contains(p.AppointmentID))
            .GroupBy(p => p.Appointment.ClinicID)
            .Select(g => new
            {
                ClinicId = g.Key,
                Gross = g.Sum(p => p.Amount),
                Refunded = g.Sum(p => p.RefundedAmount),
            }).ToListAsync();
        var clinics = await db.Clinics.AsNoTracking().OrderBy(c => c.ClinicID)
            .Select(c => new { c.ClinicID, c.Name }).ToListAsync();

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string Money(decimal v) => v.ToString("0.00", inv);
        var sb = new System.Text.StringBuilder();
        sb.Append("clinic_id,clinic_name,appointments,completed,cancelled,no_show,pending_holds,paid_count,gross_captured,refunded,net_revenue\r\n");
        long tAppts = 0, tCompleted = 0, tCancelled = 0, tNoShow = 0, tPending = 0, tPaid = 0;
        decimal tGross = 0m, tRefunded = 0m;
        foreach (var clinic in clinics)
        {
            var r = clinicRows.FirstOrDefault(x => x.ClinicId == clinic.ClinicID);
            var m = clinicMoney.FirstOrDefault(x => x.ClinicId == clinic.ClinicID);
            var gross = m?.Gross ?? 0m;
            var refunded = m?.Refunded ?? 0m;
            tAppts += r?.Appointments ?? 0;
            tCompleted += r?.Completed ?? 0;
            tCancelled += r?.Cancelled ?? 0;
            tNoShow += r?.NoShow ?? 0;
            tPending += r?.PendingHolds ?? 0;
            tPaid += r?.Paid ?? 0;
            tGross += gross;
            tRefunded += refunded;
            sb.Append(clinic.ClinicID.ToString(inv)).Append(',')
              .Append(CsvExport.TextField(clinic.Name)).Append(',')
              .Append((r?.Appointments ?? 0).ToString(inv)).Append(',')
              .Append((r?.Completed ?? 0).ToString(inv)).Append(',')
              .Append((r?.Cancelled ?? 0).ToString(inv)).Append(',')
              .Append((r?.NoShow ?? 0).ToString(inv)).Append(',')
              .Append((r?.PendingHolds ?? 0).ToString(inv)).Append(',')
              .Append((r?.Paid ?? 0).ToString(inv)).Append(',')
              .Append(Money(gross)).Append(',')
              .Append(Money(refunded)).Append(',')
              .Append(Money(gross - refunded)).Append("\r\n");
        }
        sb.Append(',').Append(CsvExport.TextField("الإجمالي")).Append(',')
          .Append(tAppts.ToString(inv)).Append(',')
          .Append(tCompleted.ToString(inv)).Append(',')
          .Append(tCancelled.ToString(inv)).Append(',')
          .Append(tNoShow.ToString(inv)).Append(',')
          .Append(tPending.ToString(inv)).Append(',')
          .Append(tPaid.ToString(inv)).Append(',')
          .Append(Money(tGross)).Append(',')
          .Append(Money(tRefunded)).Append(',')
          .Append(Money(tGross - tRefunded)).Append("\r\n");

        var entry = Audit.Record(AuditActions.ReportExported, "Report", null, AuditOutcomes.Success,
            new Dictionary<string, object?> { ["count"] = clinics.Count, ["date"] = fromDate });
        await Audit.TrySaveStandaloneAsync(entry);

        // UTF-8 BOM: Excel otherwise guesses a legacy codepage and Arabic breaks.
        var bytes = System.Text.Encoding.UTF8.GetPreamble()
            .Concat(System.Text.Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv; charset=utf-8",
            $"ehgezly-report-{fromDate:yyyyMMdd}-{toDate:yyyyMMdd}.csv");
    }

}
