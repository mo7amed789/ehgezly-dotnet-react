using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Shared transactional booking core used by every booking entry point (patient, receptionist,
/// doctor follow-up booking, wrap-up immediate booking). It performs the same overlap, capacity,
/// price snapshot and queue-number checks as the original Round 2 booking engine.
/// </summary>
public static class BookingEngine
{
    public static async Task<Appointment> BookCoreAsync(AppDbContext db, TimeProvider? clock,
        int sessionId, int startMinutes, int patientId, int bookedByUserId,
        int? rescheduledFromId = null, string? visitReason = null, bool onlineHold = false,
        string? idempotencyKey = null)
    {
        var session = await db.DoctorSessions
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Clinic)
            // B-05: IsBookable is separate from existence; a session whose schedule
            // was removed / day blocked keeps old bookings but sells no new seats.
            .FirstOrDefaultAsync(s => s.SessionID == sessionId && s.IsActive && s.IsBookable)
            ?? throw new ApiException(404, "الجلسة غير موجودة");
        var assignment = session.DoctorClinic;
        if (!assignment.IsActive) throw new ApiException(400, "الطبيب غير مرتبط بهذه العيادة حالياً");
        if (!assignment.Doctor.IsActive || !assignment.Clinic.IsActive || !assignment.Doctor.User.IsActive)
            throw new ApiException(404, "الجلسة غير موجودة");
        if (!await db.Patients.AnyAsync(p => p.PatientID == patientId && p.IsActive))
            throw new ApiException(404, "المريض غير موجود");

        var duration = assignment.ConsultationDurationMinutes;
        // B-36: defensive guard — zero/negative duration must never reach modulo.
        if (duration is < 5 or > 240)
            throw new ApiException(400, "مدة الكشف غير صالحة؛ راجع إعدادات الطبيب");
        if (startMinutes is < 0 or > 1439)
            throw new ApiException(400, "موعد غير صالح داخل هذه الجلسة");
        var sessionStart = session.StartTime.Hour * 60 + session.StartTime.Minute;
        var sessionEnd = session.EndTime.Hour * 60 + session.EndTime.Minute;
        var endMinutes = startMinutes + duration;

        if (startMinutes < sessionStart || endMinutes > sessionEnd
            || (startMinutes - sessionStart) % duration != 0)
            throw new ApiException(400, "موعد غير صالح داخل هذه الجلسة");

        var nowCairo = CairoTime.FromUtc((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        var today = DateOnly.FromDateTime(nowCairo);
        var nowMinutes = nowCairo.Hour * 60 + nowCairo.Minute;
        if (session.SessionDate < today
            || (session.SessionDate == today && startMinutes <= nowMinutes))
            throw new ApiException(400, "لا يمكن حجز موعد في الماضي");

        // Doctor + patient overlap on that date (occupying statuses only)
        var dayAppointments = await db.Appointments
            .Where(a => a.AppointmentDate == session.SessionDate
                        && Lookup.Occupying.Contains(a.BookingStatusID)
                        && (a.DoctorID == session.DoctorID || a.PatientID == patientId))
            .Select(a => new { a.DoctorID, a.PatientID, a.AppointmentTime, a.DurationMinutes })
            .ToListAsync();
        bool Overlaps(int doctorId, int patient, TimeOnly time, int minutes)
        {
            int s = time.Hour * 60 + time.Minute;
            return s < endMinutes && s + minutes > startMinutes;
        }
        if (dayAppointments.Any(a => a.DoctorID == session.DoctorID &&
                Overlaps(a.DoctorID, a.PatientID, a.AppointmentTime, a.DurationMinutes)))
            throw new ApiException(409, "الطبيب لديه حجز متداخل في هذا الوقت");
        if (dayAppointments.Any(a => a.PatientID == patientId &&
                Overlaps(a.DoctorID, a.PatientID, a.AppointmentTime, a.DurationMinutes)))
            throw new ApiException(409, "المريض لديه حجز متداخل في هذا الوقت");

        var sessionCount = await db.Appointments.CountAsync(a =>
            a.SessionID == sessionId && Lookup.Occupying.Contains(a.BookingStatusID));
        if (session.MaxPatients.HasValue && sessionCount >= session.MaxPatients.Value)
            throw new ApiException(409, "اكتمل عدد الحجوزات في هذه الجلسة");

        if (assignment.MaxPatientsPerDay.HasValue)
        {
            var dayCount = await db.Appointments.CountAsync(a =>
                a.DoctorID == session.DoctorID && a.ClinicID == session.ClinicID
                && a.AppointmentDate == session.SessionDate
                && Lookup.Occupying.Contains(a.BookingStatusID));
            if (dayCount >= assignment.MaxPatientsPerDay.Value)
                throw new ApiException(409, "اكتمل الحد اليومي لهذا الطبيب في هذه العيادة");
        }

        var queue = (await db.Appointments
            .Where(a => a.SessionID == sessionId)
            .MaxAsync(a => (int?)a.QueueNumber) ?? 0) + 1;

        var status = onlineHold ? Lookup.Pending : Lookup.Confirmed; // online hold = Pending + HoldExpiresAt
        var terms = await PaymentFinancials.TermsAsync(db, session.ClinicID, assignment.ConsultationPrice, onlineHold);
        var appointment = new Appointment
        {
            DoctorID = session.DoctorID,
            ClinicID = session.ClinicID,
            PatientID = patientId,
            BookedByUserID = bookedByUserId,
            BookingStatusID = status,
            AppointmentDate = session.SessionDate,
            AppointmentTime = new TimeOnly(startMinutes / 60, startMinutes % 60),
            DurationMinutes = duration,
            ConsultationPrice = assignment.ConsultationPrice,
            FinancialTerms = terms,
            QueueNumber = queue,
            SessionID = sessionId,
            RescheduledFromAppointmentID = rescheduledFromId,
            IdempotencyKey = idempotencyKey,
            VisitReason = visitReason,
            HoldExpiresAt = onlineHold ? (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.AddMinutes(SchedulingService.OnlineHoldMinutes) : null
        };
        db.Appointments.Add(appointment);
        await db.SaveChangesAsync(); // get ID inside the transaction
        Mapping.History(db, appointment.AppointmentID, status, bookedByUserId, onlineHold ? "Created (online hold)" : "Created");
        return appointment;
    }

    /// <summary>Validates a follow-up booking slot belongs to the exact doctor/clinic and is not before due.</summary>
    public static async Task<DoctorSession> RequireFollowUpSessionAsync(AppDbContext db, CareFollowUp followUp,
        int sessionId, int startMinutes)
    {
        var session = await db.DoctorSessions.Include(s => s.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .SingleOrDefaultAsync(s => s.SessionID == sessionId && s.IsActive && s.IsBookable &&
                s.DoctorID == followUp.DoctorId && s.ClinicID == followUp.ClinicId &&
                s.DoctorClinic.IsActive && s.DoctorClinic.Clinic.IsActive &&
                s.DoctorClinic.Doctor.IsActive);
        var dueLocal = CairoTime.FromUtc(followUp.DueAtUtc);
        if (session is null || session.SessionDate < DateOnly.FromDateTime(dueLocal) ||
            (session.SessionDate == DateOnly.FromDateTime(dueLocal) &&
             startMinutes < dueLocal.Hour * 60 + dueLocal.Minute))
            throw new ApiException(404, "available_session_not_found");
        return session;
    }
}
