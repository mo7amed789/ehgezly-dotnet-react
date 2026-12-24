using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace EhGezly.Api.Controllers;

[ApiController]
[Route("api/appointments")]
[Authorize]
public class AppointmentsController(AppDbContext db, AuditService? audit = null, PaymentService? paymentService = null,
    TimeProvider? clock = null, IQueueUpdatePublisher? realtime = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private NoShowProtectionOptions Protection =>
        NoShowProtection.OptionsFrom(HttpContext?.RequestServices);
    private DateTime NowUtc => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);
    private bool OnlinePaymentsEnabled =>
        HttpContext?.RequestServices?.GetService<Microsoft.Extensions.Options.IOptions<PaymentGatewayOptions>>()?.Value.OnlineEnabled ?? false; // B-42 fail closed

    [HttpGet]
    public async Task<IActionResult> List()
    {
        var q = await Mapping.ScopedAppointments(db, User);
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        var list = await q.AsNoTracking()
            .OrderByDescending(a => a.AppointmentDate).ThenByDescending(a => a.AppointmentTime)
            .Skip(skip).Take(take).ToListAsync();
        return Ok(list.Select(Mapping.AppointmentDto));
    }

    /// Core booking: transactional overlap/capacity guard (mirrors usp_BookAppointment),
    /// price + duration snapshot, per-session queue number, history + notification.
    private Task<Appointment> BookCoreAsync(
        int sessionId, int startMinutes, int patientId, int bookedByUserId,
        int? rescheduledFromId = null, string? visitReason = null, bool onlineHold = false,
        string? idempotencyKey = null, bool enforceNoShowGate = false) =>
        BookingEngine.BookCoreAsync(db, clock, sessionId, startMinutes, patientId, bookedByUserId,
            rescheduledFromId, visitReason, onlineHold, idempotencyKey,
            noShowOptions: Protection, enforceNoShowGate: enforceNoShowGate);

    [HttpPost]
    [Authorize]
    public async Task<IActionResult> Book(BookDto dto)
    {
        // Role gate with a machine-readable code (was a bare 403 from the
        // Roles attribute, which the UI could only show as a generic
        // "no permission" at confirm time). Patients book for themselves,
        // reception books walk-ins; doctor/admin accounts cannot book.
        if (!User.IsInRole("Patient") && !User.IsInRole("Receptionist"))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "الحجز متاح من حساب مريض فقط؛ سجّل الدخول بحساب مريض لحجز موعد، أو من حساب الاستقبال للحجز المباشر داخل العيادة",
                code = "booking_role_not_allowed"
            });
        // B-30: payment method whitelist — unknown strings are not silently cash.
        if (!string.IsNullOrWhiteSpace(dto.PaymentMethod) &&
            !dto.PaymentMethod.Equals("Cash", StringComparison.OrdinalIgnoreCase) &&
            !dto.PaymentMethod.Equals("Online", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "طريقة دفع غير صالحة", code = "invalid_payment_method" });
        var onlineHold = string.Equals(dto.PaymentMethod, "Online", StringComparison.OrdinalIgnoreCase);
        // Booking idempotency (contracts): replay returns the existing appointment.
        var idempotencyKey = string.IsNullOrWhiteSpace(dto.IdempotencyKey) ? null : dto.IdempotencyKey.Trim();
        if (idempotencyKey is not null)
        {
            var existing = await db.WithDetails().AsNoTracking().FirstOrDefaultAsync(a =>
                a.BookedByUserID == Uid && a.IdempotencyKey == idempotencyKey);
            if (existing is not null)
            {
                // N-10: same key + different payload is a conflict, not a replay.
                if (!BookingReplayMatches(existing, dto))
                    return Conflict(new { error = "مفتاح التكرار مستخدم لحجز مختلف", code = "idempotency_conflict" });
                return Ok(Mapping.AppointmentDto(existing));
            }
        }
        if (onlineHold && !OnlinePaymentsEnabled)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "online_payments_disabled" });
        if (onlineHold && !User.IsInRole("Patient"))
            return BadRequest(new { error = "الحجز المؤقت بالدفع أونلاين متاح للمريض فقط؛ سجّل الحضور المباشر نقداً" });

        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            // B-30: cap concurrent unpaid holds per owner (hold-abuse). The count
            // runs INSIDE the booking transaction after touching the user row
            // (N-06 pattern): the touch acquires SQLite's write lock first, so
            // parallel hold requests from the same account serialize and each
            // re-counts committed holds instead of racing check-then-act past 3.
            if (onlineHold)
            {
                await db.Users.Where(u => u.UserID == Uid)
                    .ExecuteUpdateAsync(set => set.SetProperty(u => u.UpdatedAt, u => u.UpdatedAt));
                var nowUtc = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                var activeHolds = await db.Appointments.CountAsync(a =>
                    a.BookedByUserID == Uid && a.BookingStatusID == Lookup.Pending &&
                    a.HoldExpiresAt != null && a.HoldExpiresAt > nowUtc);
                if (activeHolds >= 3)
                {
                    await tx.RollbackAsync();
                    return Conflict(new { error = "لديك حجوزات مؤقتة غير مدفوعة كثيرة؛ أكمل الدفع أو انتظر انتهاءها", code = "too_many_holds" });
                }
            }
            int patientId;
            if (User.IsInRole("Patient"))
            {
                if (dto.PatientID is null)
                    return BadRequest(new { error = "اختر المريض" });
                var patient = await db.Patients.FirstOrDefaultAsync(p =>
                    p.PatientID == dto.PatientID && p.OwnerUserID == Uid && p.IsActive);
                if (patient is null)
                    return BadRequest(new { error = "المريض غير تابع لحسابك" });
                patientId = patient.PatientID;
            }
            else // Receptionist walk-in, scoped to assigned clinics
            {
                var session = await db.DoctorSessions
                    .FirstOrDefaultAsync(s => s.SessionID == dto.SessionID);
                if (session is null) return NotFound(new { error = "الجلسة غير موجودة" });
                var clinicIds = await Mapping.ReceptionistClinicIds(db, Uid);
                if (!clinicIds.Contains(session.ClinicID))
                    return StatusCode(403, new { error = "هذه العيادة ليست ضمن العيادات المسندة إليك", code = "reception_clinic_not_assigned" });
                if (string.IsNullOrWhiteSpace(dto.WalkInName)
                    || string.IsNullOrWhiteSpace(dto.WalkInPhone))
                    return BadRequest(new { error = "اسم المريض ورقم الهاتف مطلوبان للحجز المباشر" });
                var walkInPhone = IdentityNormalize.Phone(dto.WalkInPhone);
                if (walkInPhone is null)
                    return BadRequest(new { error = "رقم هاتف المريض غير صالح", code = "invalid_phone" });
                // B-30: reuse the walk-in patient row for the same normalized phone
                // instead of minting a new patient on every visit.
                var walkIn = await db.Patients.FirstOrDefaultAsync(p =>
                    p.OwnerUserID == null && p.Phone == walkInPhone && p.IsActive);
                if (walkIn is not null && !string.Equals(
                        string.Join(' ', walkIn.FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries)),
                        string.Join(' ', dto.WalkInName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)),
                        StringComparison.OrdinalIgnoreCase))
                    return Conflict(new { error = "رقم الهاتف مسجل باسم مريض مختلف؛ تحقق من الاسم والرقم قبل الحجز", code = "walk_in_identity_mismatch" });
                if (walkIn is null)
                {
                    walkIn = new Patient
                    {
                        OwnerUserID = null, FullName = dto.WalkInName.Trim(),
                        RelationshipType = "Other", Phone = walkInPhone
                    };
                    db.Patients.Add(walkIn);
                    await db.SaveChangesAsync();
                }
                patientId = walkIn.PatientID;
            }

            var appointment = await BookCoreAsync(
                dto.SessionID, dto.StartMinutes, patientId, Uid, visitReason: dto.VisitReason,
                onlineHold: onlineHold, idempotencyKey: idempotencyKey,
                enforceNoShowGate: User.IsInRole("Patient"));

            var patientRow = await db.Patients.FindAsync(patientId);
            if (onlineHold)
            {
                db.Payments.Add(new Payment
                {
                    AppointmentID = appointment.AppointmentID,
                    PaymentMethodID = Lookup.MethodOnline,
                    PaymentStatusID = Lookup.PayPending,
                    Amount = Money.Major(appointment.FinancialTerms!.RequiredOnlineAmountMinor),
                    Purpose = appointment.FinancialTerms.CollectionModel == PaymentModels.Deposit ? PaymentModels.BookingDeposit : PaymentModels.FullPayment,
                    TransactionReference = $"HOLD-{appointment.AppointmentID}"
                });
                Mapping.Notify(db, patientRow?.OwnerUserID, "حجز مؤقت — أكمل الدفع",
                    $"موعدك رقم {appointment.AppointmentID} محجوز مؤقتاً لمدة {SchedulingService.OnlineHoldMinutes} دقيقة. أكمل الدفع أونلاين لتأكيده.",
                    appointment.AppointmentID);
            }
            else
            {
                Mapping.Notify(db, patientRow?.OwnerUserID, "تم تأكيد الحجز",
                    $"تم تأكيد حجزك رقم {appointment.AppointmentID}، ورقمك في الدور {appointment.QueueNumber}.",
                    appointment.AppointmentID);
            }
            // Audit row is written inside the same transaction as the booking/walk-in.
            if (User.IsInRole("Receptionist"))
            {
                Audit.Record(AuditActions.WalkInCreated, "Appointment", appointment.AppointmentID.ToString(),
                    AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["appointmentId"] = appointment.AppointmentID,
                        ["sessionId"] = appointment.SessionID,
                        ["doctorId"] = appointment.DoctorID,
                        ["clinicId"] = appointment.ClinicID,
                    });
            }
            else
            {
                Audit.Record(AuditActions.AppointmentCreated, "Appointment", appointment.AppointmentID.ToString(),
                    AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["appointmentId"] = appointment.AppointmentID,
                        ["sessionId"] = appointment.SessionID,
                        ["doctorId"] = appointment.DoctorID,
                        ["clinicId"] = appointment.ClinicID,
                        ["method"] = onlineHold ? "Online" : "Cash",
                        ["newStatus"] = onlineHold ? "Pending" : "Confirmed",
                    });
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();

            var full = await db.WithDetails()
                .FirstAsync(a => a.AppointmentID == appointment.AppointmentID);
            return Ok(Mapping.AppointmentDto(full));
        }
        catch (ApiException ex)
        {
            await tx.RollbackAsync();
            return StatusCode(ex.Status, new { error = ex.Message, code = ex.Code });
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex) || DbErrors.IsTransientConflict(ex))
        {
            await tx.RollbackAsync();
            db.ChangeTracker.Clear();
            if (idempotencyKey is not null)
            {
                var existing = await db.WithDetails().AsNoTracking().FirstOrDefaultAsync(a =>
                    a.BookedByUserID == Uid && a.IdempotencyKey == idempotencyKey);
                if (existing is not null)
                {
                    // N-10: fingerprint check on the race-resolved replay too.
                    if (!BookingReplayMatches(existing, dto))
                        return Conflict(new { error = "مفتاح التكرار مستخدم لحجز مختلف", code = "idempotency_conflict" });
                    return Ok(Mapping.AppointmentDto(existing));
                }
            }
            return Conflict(new { error = "هذا الموعد تم حجزه للتو، اختر موعداً آخر" });
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            // Write-lock wait exceeded busy_timeout under heavy concurrency: a
            // retryable conflict, never a 500 and never a capacity overshoot.
            await tx.RollbackAsync();
            return Conflict(new { error = "عملية حجز متزامنة؛ أعد المحاولة", code = "booking_busy_retry" });
        }
    }

    /// N-10 payload fingerprint for booking idempotency: the stored appointment
    /// must be the booking this payload describes. PaymentMethod is deliberately
    /// excluded — an online hold that has since been paid/confirmed no longer
    /// shows its original method, so it cannot be fingerprinted after the fact.
    private static bool BookingReplayMatches(Appointment existing, BookDto dto)
    {
        if (existing.SessionID != dto.SessionID) return false;
        if (existing.AppointmentTime.Hour * 60 + existing.AppointmentTime.Minute != dto.StartMinutes)
            return false;
        if (dto.PatientID is { } patientId && existing.PatientID != patientId) return false;
        if (!string.IsNullOrWhiteSpace(dto.WalkInPhone))
        {
            var phone = IdentityNormalize.Phone(dto.WalkInPhone);
            if (phone is null || existing.Patient.Phone != phone) return false;
        }
        var reason = string.IsNullOrWhiteSpace(dto.VisitReason) ? null : dto.VisitReason.Trim();
        var storedReason = string.IsNullOrWhiteSpace(existing.VisitReason) ? null : existing.VisitReason.Trim();
        return string.Equals(reason, storedReason, StringComparison.Ordinal);
    }

    private async Task<Appointment?> FindScopedAsync(int id)
    {
        var q = await Mapping.ScopedAppointments(db, User);
        return await q.FirstOrDefaultAsync(a => a.AppointmentID == id);
    }

    // N-01: per-action scopes for sensitive mutations (union scope is read-only).
    private Task<Appointment?> FindOwnerAsync(int id) =>
        Mapping.OwnerAppointments(db, User).FirstOrDefaultAsync(a => a.AppointmentID == id);

    private async Task<Appointment?> FindClinicStaffAsync(int id)
    {
        var q = await Mapping.ClinicStaffAppointments(db, User);
        return await q.FirstOrDefaultAsync(a => a.AppointmentID == id);
    }

    private Task<Appointment?> FindDoctorAsync(int id) =>
        Mapping.DoctorAppointments(db, User).FirstOrDefaultAsync(a => a.AppointmentID == id);

    /// <summary>
    /// Attendance confirmation by the patient OWNER only. Idempotent: replaying a successful
    /// confirmation returns the same state. First confirmation after the deadline, or on a
    /// non-Confirmed/Pending or past appointment, is 409.
    /// </summary>
    [HttpPost("{id:int}/confirm-attendance")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> ConfirmAttendance(int id)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var a = await FindOwnerAsync(id);
        if (a is null) { await tx.RollbackAsync(); return NotFound(new { error = "الحجز غير متاح" }); }
        if (a.AttendanceConfirmedAtUtc is not null)
        {
            await tx.RollbackAsync();
            return Ok(Mapping.AppointmentDto(a));
        }
        var now = NowUtc;
        var startUtc = NoShowProtection.StartUtc(a);
        if (a.BookingStatusID is not (Lookup.Confirmed or Lookup.Pending) || startUtc <= now ||
            (a.AttendanceConfirmationDeadlineUtc is { } deadline && now > deadline))
        {
            await tx.RollbackAsync();
            return Conflict(new
            {
                error = "انتهت مهلة تأكيد الحضور أو الحجز غير قابل للتأكيد الآن",
                code = "attendance_confirmation_closed"
            });
        }
        a.AttendanceConfirmedAtUtc = now;
        a.AttendanceConfirmedByUserID = Uid;
        a.UpdatedAt = now;
        Audit.Record(AuditActions.AppointmentAttendanceConfirmed, "Appointment",
            a.AppointmentID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?> { ["appointmentId"] = a.AppointmentID });
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync();
            db.ChangeTracker.Clear();
            var fresh = await FindOwnerAsync(id);
            if (fresh?.AttendanceConfirmedAtUtc is not null)
                return Ok(Mapping.AppointmentDto(fresh));
            return Conflict(new { error = "عملية متزامنة؛ أعد المحاولة", code = "attendance_confirmation_conflict" });
        }
        return Ok(Mapping.AppointmentDto(a));
    }

    /// <summary>Current patient's no-show standing for the booking UI.</summary>
    [HttpGet("no-show-standing")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> NoShowStanding()
    {
        var standing = await NoShowProtection.StandingAsync(db, Protection, Uid, NowUtc);
        return Ok(new
        {
            activePoints = standing.ActivePoints,
            restrictedUntilUtc = standing.RestrictedUntilUtc,
            maxActiveBookings = standing.MaxActiveBookings
        });
    }

    [HttpPost("/api/doctor-workspace/follow-ups/{followUpId:int}/book")]
    [Authorize(Roles = "Doctor")]
    public async Task<IActionResult> BookFollowUp(int followUpId, DoctorFollowUpBookingDto dto)
    {
        var doctorId = await db.Doctors.Where(d => d.UserID == Uid && d.IsActive)
            .Select(d => (int?)d.DoctorID).SingleOrDefaultAsync();
        var followUp = doctorId is null ? null : await db.CareFollowUps
            .SingleOrDefaultAsync(f => f.Id == followUpId && f.DoctorId == doctorId &&
                f.Clinic.IsActive && f.Patient.IsActive &&
                db.DoctorClinics.Any(dc => dc.DoctorID == f.DoctorId && dc.ClinicID == f.ClinicId &&
                    dc.IsActive && dc.Doctor.IsActive));
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        if (!FollowUpStates.Schedulable.Contains(followUp.Status, StringComparer.Ordinal) ||
            followUp.BookedAppointmentId is not null)
            return Conflict(new { error = "follow_up_not_schedulable" });
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            var appointment = await FollowUpBooking.BookInTransactionAsync(db, clock ?? TimeProvider.System,
                Audit, followUp, dto.SessionId, dto.StartMinutes, Uid, noShowOptions: Protection);
            await tx.CommitAsync();
            return Ok(new { followUpId = followUp.Id, status = followUp.Status, bookedAppointmentId = appointment.AppointmentID,
                dueAtUtc = followUp.DueAtUtc });
        }
        catch (ApiException ex)
        {
            await tx.RollbackAsync();
            return StatusCode(ex.Status, new { error = ex.Message });
        }
        catch (Exception ex) when (ex is DbUpdateException ||
            (ex is SqliteException sqlite && sqlite.SqliteErrorCode is 5 or 6 or 517))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "appointment_slot_conflict" });
        }
    }

    [HttpPost("{id:int}/status")]
    public async Task<IActionResult> ChangeStatus(int id, StatusDto dto)
    {
        var a = await FindScopedAsync(id);
        if (a is null) return NotFound(new { error = "الحجز غير متاح" });

        // Receptionist check-in is the single entry point for appointment -> queue integration.
        if (dto.Status == "CheckedIn" && User.IsInRole("Receptionist"))
        {
            // N-01: staff of THIS clinic only; owning the booking (Patient role)
            // or being its doctor does not authorize check-in.
            if (await FindClinicStaffAsync(id) is null)
                return NotFound(new { error = "الحجز غير متاح" });
            try
            {
                var entry = await new QueueService(db, clock ?? TimeProvider.System, realtime, Protection).CheckInAsync(id, Audit);
                return Ok(new { appointmentId = id, status = "CheckedIn", ticketNumber = entry.TicketNumber,
                    queueEntryId = entry.Id, queueStatus = entry.SessionQueueId });
            }
            catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
        }

        // Keep the existing doctor appointment controls usable, but make queue state authoritative.
        if ((dto.Status is "InConsultation" or "Completed") && User.IsInRole("Doctor"))
        {
            // N-01: the appointment's own doctor only; a Doctor+Patient must not
            // start/complete their own consultation through the patient branch.
            if (await FindDoctorAsync(id) is null)
                return NotFound(new { error = "الحجز غير متاح" });
            var entry = await db.QueueEntries.Include(x => x.SessionQueue)
                .ThenInclude(x => x.DoctorSession).SingleOrDefaultAsync(x => x.AppointmentId == id);
            if (entry is null) return Conflict(new { error = "appointment_has_no_queue_ticket" });
            var queue = new QueueService(db, clock ?? TimeProvider.System, realtime, Protection);
            try
            {
                if (dto.Status == "InConsultation")
                {
                    if (entry.Status == ClinicQueueStates.Waiting)
                    {
                        var called = await queue.CallNextAsync(entry.SessionQueue.DoctorSessionId, Audit, id);
                        entry = called;
                    }
                    await queue.TransitionAsync(entry.Id, "start", Audit);
                }
                else
                {
                    await queue.TransitionAsync(entry.Id, "complete", Audit);
                }
                db.ChangeTracker.Clear();
                var fresh = await FindScopedAsync(id);
                return Ok(Mapping.AppointmentDto(fresh ?? a));
            }
            catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
        }

        // B-04: begin the write transaction first, clear the tracker, and re-read
        // state + payment facts inside it — never decide on a pre-transaction read.
        int? queueSessionIdToPublish = null; // N-08
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        a = await FindScopedAsync(id);
        if (a is null) { await tx.RollbackAsync(); return NotFound(new { error = "الحجز غير متاح" }); }
        // B-28: effective role from the account's relationship to THIS appointment.
        var clinicIds = User.IsInRole("Receptionist") ? await Mapping.ReceptionistClinicIds(db, Uid) : new List<int>();
        var role = User.IsInRole("PlatformAdmin") ? "PlatformAdmin"
            : a.Patient.OwnerUserID == Uid && User.IsInRole("Patient") ? "Patient"
            : clinicIds.Contains(a.ClinicID) ? "Receptionist"
            : User.IsInRole("Doctor") ? "Doctor" : "Patient";
                var current = Lookup.StatusName(a.BookingStatusID);
        // Use the injected clock (not wall time) so transitions are
        // deterministic under test and consistent with strike recording.
        var cairoNow = CairoTime.FromUtc(NowUtc);
        var today = DateOnly.FromDateTime(cairoNow);
        var nowMinutes = cairoNow.Hour * 60 + cairoNow.Minute;
        var startMinutes = a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute;
        var isFuture = a.AppointmentDate > today
            || (a.AppointmentDate == today && startMinutes > nowMinutes);
        // Paid or partially refunded = money still held. Fully refunded frees the booking.
        var paid = a.Payments.Any(p => p.PaymentStatusID is Lookup.PayPaid or Lookup.PayPartial);

        var allowed = (role, current, dto.Status) switch
        {
            ("Patient", "Pending", "Cancelled") => isFuture && !paid,
            ("Patient", "Confirmed", "Cancelled") => isFuture && !paid,
            ("Receptionist", "Pending", "Cancelled") => !paid,
            ("Receptionist", "Confirmed", "CheckedIn") => false,
            ("Receptionist", "Confirmed", "Cancelled") => !paid,
            ("Receptionist", "CheckedIn", "Cancelled") => !paid,
            ("Receptionist", "Confirmed", "NoShow") => a.AppointmentDate < today ||
                (a.AppointmentDate == today && startMinutes < nowMinutes),
            // Doctor consultation transitions are handled by the persistent queue engine only.
            ("Doctor", "CheckedIn", "InConsultation") => false,
            ("Doctor", "InConsultation", "Completed") => false,
            _ => false
        };
        if (!allowed)
        {
            var hint = dto.Status == "Cancelled" && paid
                ? "الحجز المدفوع يحتاج إجراء استرداد قبل الإلغاء"
                : "هذا الإجراء غير مسموح الآن";
            await tx.RollbackAsync();
            return BadRequest(new { error = hint });
        }

        var newStatus = dto.Status switch
        {
            "CheckedIn" => Lookup.CheckedIn,
            "InConsultation" => Lookup.InConsultation,
            "Completed" => Lookup.Completed,
            "Cancelled" => Lookup.Cancelled,
            "NoShow" => Lookup.NoShow,
            _ => 0
        };
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        a.BookingStatusID = newStatus;
        a.UpdatedAt = now;
        if (newStatus is Lookup.Cancelled or Lookup.NoShow)
            await FollowUpReconciler.ReconcileAppointmentAsync(db, a.AppointmentID,
                newStatus == Lookup.Cancelled ? FollowUpReconciler.CancelledKind : FollowUpReconciler.NoShowKind,
                now, Audit);
        // No-show strikes (central recording, owner account, deduplicated by appointment):
        // patient late-cancel inside the deadline window = 1; manual NoShow = 2.
        // Receptionist/admin cancellations never strike the patient.
        if (newStatus == Lookup.NoShow)
            await NoShowProtection.RecordStrikeAsync(db, Protection, a,
                NoShowStrikeKinds.NoShow, NoShowProtection.NoShowPoints, now, Audit);
        else if (newStatus == Lookup.Cancelled && role == "Patient")
        {
            var startUtc = NoShowProtection.StartUtc(a);
            if (startUtc > now &&
                startUtc - now < TimeSpan.FromHours(Protection.DeadlineHoursBefore))
                await NoShowProtection.RecordStrikeAsync(db, Protection, a,
                    NoShowStrikeKinds.LateCancel, NoShowProtection.LateCancelPoints, now, Audit);
        }
        if (newStatus == Lookup.Cancelled)
        {
            a.HoldExpiresAt = null;
            foreach (var p in a.Payments.Where(p => p.PaymentStatusID == Lookup.PayPending))
            {
                p.PaymentStatusID = Lookup.PayCancelled;
                p.UpdatedAt = now;
            }
            var queueEntry = await db.QueueEntries.Include(x => x.SessionQueue)
                .SingleOrDefaultAsync(x => x.AppointmentId == a.AppointmentID &&
                    (x.Status == ClinicQueueStates.Waiting || x.Status == ClinicQueueStates.Called ||
                     x.Status == ClinicQueueStates.Skipped));
            if (queueEntry is not null)
            {
                queueEntry.Status = ClinicQueueStates.Cancelled;
                queueEntry.Version++;
                queueEntry.SessionQueue.Version++;
                // N-08: staff/display screens must drop the cancelled ticket.
                queueSessionIdToPublish = queueEntry.SessionQueue.DoctorSessionId;
            }
        }
        Mapping.History(db, a.AppointmentID, newStatus, Uid, dto.Reason);
        Mapping.Notify(db, a.Patient.OwnerUserID, "تحديث الحجز",
            $"حجزك رقم {a.AppointmentID}: {dto.Status}.", a.AppointmentID);
        var auditAction = newStatus switch
        {
            Lookup.CheckedIn => AuditActions.AppointmentCheckedIn,
            Lookup.InConsultation => AuditActions.AppointmentInConsultation,
            Lookup.Completed => AuditActions.AppointmentCompleted,
            Lookup.Cancelled => AuditActions.AppointmentCancelled,
            Lookup.NoShow => AuditActions.AppointmentNoShow,
            _ => null
        };
        if (auditAction is not null)
            Audit.Record(auditAction, "Appointment", a.AppointmentID.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["appointmentId"] = a.AppointmentID,
                    ["previousStatus"] = current,
                    ["newStatus"] = dto.Status,
                });
        // Status change + history + notification + audit commit together.
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "appointment_state_concurrency_conflict" });
        }
        // N-08: post-commit, best-effort realtime (same contract as QueueService).
        if (queueSessionIdToPublish is { } publishSessionId)
        {
            try { realtime?.Publish(publishSessionId); }
            catch { /* clients reconcile via REST snapshots */ }
        }
        return Ok(Mapping.AppointmentDto(a));
    }

    /// <summary>Receptionist cash collection (idempotent: a second attempt returns 409).</summary>
    [HttpPost("{id:int}/pay")]
    [Authorize(Roles = "Receptionist")]
    public async Task<IActionResult> PayCash(int id)
    {
        try
        {
            // Acquire SQLite's write transaction before reading payment state; concurrent callers
            // must observe the committed result, including its audit row.
            await using var tx = await db.Database.BeginTransactionAsync();
            db.ChangeTracker.Clear();
            // N-01: cash collection is clinic-staff-only; a Receptionist+Patient
            // must not settle their own booking at a clinic they do not staff.
            var a = await FindClinicStaffAsync(id);
            if (a is null) return NotFound(new { error = "الحجز غير متاح" });
            if (!Lookup.Occupying.Contains(a.BookingStatusID)
                && a.BookingStatusID != Lookup.Completed)
                return BadRequest(new { error = "الدفع غير مسموح لهذا الحجز" });
            // B-33: an expired hold is not revived by cash; expire and require rebooking.
            var nowCheck = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            if (a.BookingStatusID == Lookup.Pending &&
                (a.HoldExpiresAt is null || a.HoldExpiresAt <= nowCheck))
            {
                await tx.RollbackAsync();
                await SchedulingService.ExpireHoldsAsync(db, "pay_cash_expired", clock);
                return Conflict(new { error = "انتهت مهلة الحجز المؤقت وتم تحرير الموعد، يرجى الحجز من جديد", code = "hold_expired" });
            }
            var financial = PaymentFinancials.Summary(a);
            if (financial.OutstandingBalanceMinor <= 0)
            {
                // B-33: idempotent replay returns the settled state, not an error.
                await tx.RollbackAsync();
                db.ChangeTracker.Clear();
                var settled = await db.WithDetails().AsNoTracking().FirstAsync(x => x.AppointmentID == id);
                return Ok(Mapping.AppointmentDto(settled));
            }
            if (a.ConsultationPrice <= 0)
                return BadRequest(new { error = "لا يوجد مبلغ مستحق" });

            var now = DateTime.UtcNow;
            // Cash collected at the desk supersedes an online hold that was never paid.
            foreach (var p in a.Payments.Where(p => p.PaymentStatusID == Lookup.PayPending))
            {
                p.PaymentStatusID = Lookup.PayCancelled;
                p.UpdatedAt = now;
            }
            if (a.BookingStatusID == Lookup.Pending)
            {
                a.BookingStatusID = Lookup.Confirmed;
                a.HoldExpiresAt = null;
                Mapping.History(db, a.AppointmentID, Lookup.Confirmed, Uid, "Cash paid (converted pending hold)");
            }

            var payment = new Payment
            {
                AppointmentID = a.AppointmentID,
                PaymentMethodID = Lookup.MethodCash,
                PaymentStatusID = Lookup.PayPaid,
                Amount = Money.Major(financial.OutstandingBalanceMinor),
                Purpose = financial.HasCapturedFunds && a.FinancialTerms?.CollectionModel == PaymentModels.Deposit
                    ? PaymentModels.ClinicBalance : PaymentModels.FullPayment,
                PaidAt = now
            };
            db.Payments.Add(payment);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex))
            {
                await tx.RollbackAsync();
                return Conflict(new { error = "تم الدفع بالفعل" });
            }
            // N-04: notify after the payment has an id, keyed by it, so a second
            // legitimate cash collection (e.g. clinic balance) emails again while
            // a retry of this collection dedupes. Still inside the transaction.
            Mapping.Notify(db, a.Patient.OwnerUserID, "تم استلام الدفع",
                $"تم استلام الدفع النقدي لحجزك رقم {a.AppointmentID}.", a.AppointmentID,
                eventKey: $"cash-payment:{payment.PaymentID}");
        // Audit insert shares the transaction: if it fails, the cash payment is rolled back.
            Audit.Record(AuditActions.PaymentCashConfirmed, "Payment", payment.PaymentID.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["paymentId"] = payment.PaymentID,
                    ["appointmentId"] = a.AppointmentID,
                    ["amount"] = payment.Amount,
                    ["method"] = "Cash",
                    ["paymentStatus"] = "Paid",
                });
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex))
            {
                await tx.RollbackAsync();
                return Conflict(new { error = "عملية دفع متزامنة؛ أعد المحاولة" });
            }
            await tx.CommitAsync();

            var full = await db.WithDetails().FirstAsync(x => x.AppointmentID == id);
            return Ok(Mapping.AppointmentDto(full));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return Conflict(new { error = "عملية دفع متزامنة؛ أعد المحاولة" });
        }
    }

    /// <summary>
    /// Simulated online payment (V2.1 payment gateway placeholder). Idempotent:
    /// replaying the same IdempotencyKey returns the current appointment state without charging twice.
    /// A Pending appointment must be paid before HoldExpiresAt or its slot is released.
    /// </summary>
    [HttpPost("{id:int}/pay-online")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> PayOnline(int id, PayOnlineDto? dto, CancellationToken ct = default)
    {
        if (!OnlinePaymentsEnabled)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "online_payments_disabled" });
        // B-42: no simulated-gateway fallback construction; DI must supply the service.
        if (paymentService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "online_payments_disabled" });
        // B-30: client idempotency key is required.
        if (string.IsNullOrWhiteSpace(dto?.IdempotencyKey) || dto.IdempotencyKey.Trim().Length < 8)
            return BadRequest(new { error = "مفتاح التكرار مطلوب", code = "idempotency_key_required" });
        var service = paymentService;
        try
        {
            // Concurrent duplicates with the same key race the idempotency/active-checkout
            // uniqueness and SQLite write lock. The winner commits one mutation; retrying
            // resolves losers through the idempotent replay path (200, no second audit).
            for (var tryNo = 1; ; tryNo++)
            {
                try
                {
                    // Keep expiry side-effects and legacy response semantics; no gateway call has happened yet.
                    // N-01: owner-only (CreateCheckoutAsync also enforces ownership).
                    var scoped = await FindOwnerAsync(id);
                    if (scoped is null) return NotFound(new { error = "الحجز غير متاح" });
                    if (scoped.BookingStatusID == Lookup.Pending && (scoped.HoldExpiresAt is null || scoped.HoldExpiresAt <= (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime))
                    {
                        await SchedulingService.ExpireHoldsAsync(db, "payment_attempt", clock);
                        return Conflict(new { error = "انتهت مهلة الدفع وتم تحرير الموعد، يرجى الحجز من جديد" });
                    }
                    var key = dto!.IdempotencyKey!.Trim();
                    var attempt = await service.CreateCheckoutAsync(id, Uid, key, ct, Audit);
                    await service.SimulateAsync(attempt, Audit);
                    db.ChangeTracker.Clear();
                    var full = await db.WithDetails().FirstAsync(x => x.AppointmentID == id);
                    return Ok(Mapping.AppointmentDto(full));
                }
                catch (Exception ex) when (tryNo < 8 && IsTransientPaymentConflict(ex))
                {
                    db.ChangeTracker.Clear();
                    await Task.Delay(25 * tryNo, ct);
                }
            }
        }
        catch (ApiException ex)
        {
            // B-30: never leak raw internal codes like checkout_already_active.
            var message = ex.Message switch
            {
                "idempotency_conflict" => "مفتاح التكرار مستخدم لطلب آخر",
                "checkout_already_active" or "checkout_busy_retry" or "payment_event_busy_retry"
                    or "checkout_not_pending" => "عملية دفع جارية بالفعل؛ أعد المحاولة بعد لحظات",
                _ => ex.Message
            };
            return StatusCode(ex.Status, new { error = message });
        }
    }

    private static bool IsTransientPaymentConflict(Exception ex) => ex switch
    {
        ApiException { Message: "checkout_busy_retry" } => true,
        ApiException { Message: "payment_event_busy_retry" } => true,
        ApiException { Message: "checkout_not_pending" } => true,
        ApiException { Message: "checkout_already_active" } => true,
        DbUpdateException dbe => DbErrors.IsTransientConflict(dbe) || DbErrors.IsUniqueViolation(dbe),
        SqliteException s => s.SqliteErrorCode is 5 or 6,
        _ => false,
    };

    [HttpPost("{id:int}/review")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> Review(int id, ReviewDto dto)
    {
        // N-01: owner-only; being the visit's doctor does not authorize a review.
        var a = await FindOwnerAsync(id);
        if (a is null) return NotFound(new { error = "الحجز غير متاح" });
        if (a.BookingStatusID != Lookup.Completed)
            return BadRequest(new { error = "التقييم متاح بعد اكتمال الزيارة" });
        if (a.Review is not null)
            return Conflict(new { error = "تم تقييم هذه الزيارة بالفعل" });
        db.Reviews.Add(new Review
        {
            AppointmentID = id, Rating = (byte)dto.Rating,
            Comment = dto.Comment?.Trim()
        });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            return Conflict(new { error = "تم تقييم هذه الزيارة بالفعل" });
        }
        var full = await db.WithDetails().FirstAsync(x => x.AppointmentID == id);
        return Ok(Mapping.AppointmentDto(full));
    }

    /// Atomic reschedule: create replacement linked via RescheduledFromAppointmentId,
    /// mark the original Rescheduled (frees its slot). Paid appointments are blocked
    /// until a refund/credit workflow is completed.
    [HttpPost("{id:int}/reschedule")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> Reschedule(int id, RescheduleDto dto)
    {
        // B-04: transaction first, tracker cleared, state re-read inside.
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        // N-01: owner-only; being the appointment's doctor does not authorize it.
        var original = await FindOwnerAsync(id);
        if (original is null) return NotFound(new { error = "الحجز غير متاح" });
        if (original.BookingStatusID != Lookup.Confirmed)
            return BadRequest(new { error = "إعادة الجدولة متاحة للحجوزات المؤكدة فقط" });
        if (original.Payments.Any(p => p.PaymentStatusID is Lookup.PayPaid or Lookup.PayPartial))
            return BadRequest(new { error = "الحجز المدفوع يحتاج إجراء استرداد قبل إعادة الجدولة" });
        var cairoNow = CairoTime.FromUtc(NowUtc);
        var today = DateOnly.FromDateTime(cairoNow);
        var startMinutes = original.AppointmentTime.Hour * 60 + original.AppointmentTime.Minute;
        if (original.AppointmentDate < today
            || (original.AppointmentDate == today &&
                startMinutes <= cairoNow.Hour * 60 + cairoNow.Minute))
            return BadRequest(new { error = "لا يمكن إعادة جدولة حجز ماضٍ" });

        try
        {
            // Free the original slot first so the patient-overlap check passes
            // when moving within the same time window.
            var nowUtc = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var startUtc = NoShowProtection.StartUtc(original);
            if (startUtc > nowUtc && startUtc - nowUtc < TimeSpan.FromHours(Protection.DeadlineHoursBefore))
                await NoShowProtection.RecordStrikeAsync(db, Protection, original,
                    NoShowStrikeKinds.LateCancel, NoShowProtection.LateCancelPoints, nowUtc, Audit);
            original.BookingStatusID = Lookup.Rescheduled;
            original.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();

            var replacement = await BookCoreAsync(
                dto.SessionID, dto.StartMinutes, original.PatientID, Uid,
                rescheduledFromId: original.AppointmentID,
                visitReason: original.VisitReason); // reschedule exempt from gate: same booking moves
            // B-06: follow-up linked to the original moves to the replacement.
            await FollowUpReconciler.RelinkRescheduledAsync(db, original.AppointmentID, replacement,
                (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, Audit);
            Mapping.History(db, original.AppointmentID, Lookup.Rescheduled, Uid,
                $"Rescheduled to #{replacement.AppointmentID}");
            Mapping.Notify(db, original.Patient.OwnerUserID, "تمت إعادة الجدولة",
                $"تم نقل حجزك إلى رقم {replacement.AppointmentID}، ورقمك في الدور {replacement.QueueNumber}.",
                replacement.AppointmentID);
            // Reschedule (original + replacement) and its audit record commit atomically.
            Audit.Record(AuditActions.AppointmentRescheduled, "Appointment", original.AppointmentID.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["appointmentId"] = original.AppointmentID,
                    ["newAppointmentId"] = replacement.AppointmentID,
                    ["previousStatus"] = "Confirmed",
                    ["newStatus"] = "Rescheduled",
                    ["sessionId"] = replacement.SessionID,
                });
            await db.SaveChangesAsync();
            await tx.CommitAsync();

            var full = await db.WithDetails()
                .FirstAsync(a => a.AppointmentID == replacement.AppointmentID);
            return Ok(Mapping.AppointmentDto(full));
        }
        catch (ApiException ex)
        {
            await tx.RollbackAsync();
            return StatusCode(ex.Status, new { error = ex.Message });
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex) || DbErrors.IsTransientConflict(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "هذا الموعد تم حجزه للتو، اختر موعداً آخر" });
        }
    }
}

public sealed record DoctorFollowUpBookingDto(int SessionId, int StartMinutes);
