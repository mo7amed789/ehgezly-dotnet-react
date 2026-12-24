using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

public sealed record FollowUpSlot(int SessionId, DateOnly Date, int StartMinutes, int DurationMinutes);

/// <summary>
/// Round 7B real-slot preview and shared follow-up booking path used by doctor, receptionist
/// and patient entry points. Every path books through the same transactional BookingEngine,
/// requires the exact follow-up doctor/clinic, and flips the follow-up to Scheduled with a
/// conditional update so concurrent callers cannot both win the same recommendation.
/// </summary>
public static class FollowUpBooking
{
    private static bool Overlaps(TimeOnly time, int duration, int startMinutes, int slotDuration)
    {
        var s = time.Hour * 60 + time.Minute;
        return s < startMinutes + slotDuration && s + duration > startMinutes;
    }

    public static async Task<List<FollowUpSlot>> AvailableSlotsAsync(AppDbContext db, TimeProvider clock,
        CareFollowUp followUp, int days = 14, int maxSlots = 40)
    {
        var nowCairo = CairoTime.FromUtc(clock.GetUtcNow().UtcDateTime);
        var today = DateOnly.FromDateTime(nowCairo);
        var nowMinutes = nowCairo.Hour * 60 + nowCairo.Minute;
        var dueLocal = CairoTime.FromUtc(followUp.DueAtUtc);
        var dueDate = DateOnly.FromDateTime(dueLocal);
        var dueMinutes = dueLocal.Hour * 60 + dueLocal.Minute;
        var fromDate = dueDate < today ? today : dueDate;
        var toDate = fromDate.AddDays(Math.Clamp(days, 1, 31));

        var sessions = await db.DoctorSessions
            .Include(s => s.DoctorClinic)
            .Where(s => s.IsActive && s.IsBookable && s.DoctorID == followUp.DoctorId && s.ClinicID == followUp.ClinicId &&
                s.SessionDate >= fromDate && s.SessionDate <= toDate &&
                s.DoctorClinic.IsActive && s.DoctorClinic.Clinic.IsActive && s.DoctorClinic.Doctor.IsActive)
            .OrderBy(s => s.SessionDate).ThenBy(s => s.StartTime).ToListAsync();
        if (sessions.Count == 0) return new();
        var sessionIds = sessions.Select(s => s.SessionID).ToList();
        var occupying = Lookup.Occupying;
        // B-31: mirror BookingEngine exactly — doctor overlap across every clinic,
        // patient overlap, session capacity, and doctor+clinic daily cap.
        var appointments = await db.Appointments
            .Where(a => occupying.Contains(a.BookingStatusID) &&
                a.AppointmentDate >= fromDate && a.AppointmentDate <= toDate &&
                (a.DoctorID == followUp.DoctorId || a.PatientID == followUp.PatientId))
            .Select(a => new { a.SessionID, a.DoctorID, a.ClinicID, a.PatientID, a.AppointmentDate, a.AppointmentTime, a.DurationMinutes })
            .ToListAsync();
        var dayCounts = appointments
            .Where(a => a.DoctorID == followUp.DoctorId && a.ClinicID == followUp.ClinicId)
            .GroupBy(a => a.AppointmentDate).ToDictionary(g => g.Key, g => g.Count());

        var slots = new List<FollowUpSlot>();
        foreach (var session in sessions)
        {
            var duration = session.DoctorClinic.ConsultationDurationMinutes;
            if (duration is < 5 or > 240) continue;
            var sessionAppointments = appointments.Where(a => a.SessionID == session.SessionID).ToList();
            if (session.MaxPatients.HasValue && sessionAppointments.Count >= session.MaxPatients.Value) continue;
            if (session.DoctorClinic.MaxPatientsPerDay.HasValue &&
                dayCounts.GetValueOrDefault(session.SessionDate) >= session.DoctorClinic.MaxPatientsPerDay.Value) continue;
            var start = session.StartTime.Hour * 60 + session.StartTime.Minute;
            var end = session.EndTime.Hour * 60 + session.EndTime.Minute;
            for (var m = start; m + duration <= end; m += duration)
            {
                if (session.SessionDate == today && m <= nowMinutes) continue;
                if (session.SessionDate == dueDate && m < dueMinutes) continue;
                if (appointments.Any(a => a.DoctorID == followUp.DoctorId &&
                        a.AppointmentDate == session.SessionDate &&
                        Overlaps(a.AppointmentTime, a.DurationMinutes, m, duration))) continue;
                if (appointments.Any(a => a.PatientID == followUp.PatientId && a.AppointmentDate == session.SessionDate &&
                        Overlaps(a.AppointmentTime, a.DurationMinutes, m, duration))) continue;
                slots.Add(new FollowUpSlot(session.SessionID, session.SessionDate, m, duration));
                if (slots.Count >= maxSlots) return slots;
            }
        }
        return slots;
    }

    /// <summary>
    /// Books a real slot for the follow-up inside the caller's already-open transaction.
    /// Throws ApiException (404/409/400) on scope/availability failure; callers roll back.
    /// </summary>
    public static async Task<Appointment> BookInTransactionAsync(AppDbContext db, TimeProvider clock,
        AuditService audit, CareFollowUp followUp, int sessionId, int startMinutes, int actorUserId,
        string method = "Cash", NoShowProtectionOptions? noShowOptions = null,
        bool enforceNoShowGate = false)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var session = await BookingEngine.RequireFollowUpSessionAsync(db, followUp, sessionId, startMinutes);
        var appointment = await BookingEngine.BookCoreAsync(db, clock, sessionId, startMinutes,
            followUp.PatientId, actorUserId, noShowOptions: noShowOptions,
            enforceNoShowGate: enforceNoShowGate);
        var previous = followUp.Status;
        // B-35: the clinician's recommended due instant is immutable; DueAtUtc tracks
        // the booked instant. Backfill RecommendedDueAtUtc once from the original due.
        var recommended = followUp.RecommendedDueAtUtc ?? followUp.DueAtUtc;
        var newDue = CairoTime.ToUtc(session.SessionDate, new TimeOnly(startMinutes / 60, startMinutes % 60));
        var updated = await db.CareFollowUps
            .Where(f => f.Id == followUp.Id && f.BookedAppointmentId == null &&
                (f.Status == FollowUpStates.NeedsScheduling || f.Status == FollowUpStates.NeedsRescheduling ||
                 f.Status == FollowUpStates.MissedAppointment))
            .ExecuteUpdateAsync(s => s
                .SetProperty(f => f.BookedAppointmentId, appointment.AppointmentID)
                .SetProperty(f => f.DueAtUtc, newDue)
                .SetProperty(f => f.RecommendedDueAtUtc, recommended)
                .SetProperty(f => f.Status, FollowUpStates.Scheduled)
                .SetProperty(f => f.UpdatedAtUtc, now));
        if (updated != 1) throw new ApiException(409, "follow_up_not_schedulable");
        // Mark unchanged first so EF's original values match the conditional update, then apply
        // the same values to the tracked entity; SaveChanges persists the identical row values.
        db.Entry(followUp).State = EntityState.Unchanged;
        followUp.BookedAppointmentId = appointment.AppointmentID;
        followUp.DueAtUtc = newDue;
        followUp.RecommendedDueAtUtc = recommended;
        followUp.Status = FollowUpStates.Scheduled;
        followUp.UpdatedAtUtc = now;
        db.CareFollowUpEvents.Add(new CareFollowUpEvent
        {
            CareFollowUpId = followUp.Id, EventType = "Booked", FromStatus = previous,
            ToStatus = FollowUpStates.Scheduled, AppointmentId = appointment.AppointmentID,
            ActorUserId = actorUserId, CreatedAtUtc = now
        });
        // B-35: patient is notified whoever booked (doctor/receptionist/patient).
        var ownerId = await db.Patients.Where(p => p.PatientID == followUp.PatientId)
            .Select(p => p.OwnerUserID).FirstOrDefaultAsync();
        Mapping.Notify(db, ownerId, "تم حجز موعد المتابعة",
            $"تم حجز موعد المتابعة رقم {appointment.AppointmentID}، ورقمك في الدور {appointment.QueueNumber}.",
            appointment.AppointmentID);
        audit.Record(AuditActions.FollowUpBooked, "CareFollowUp", followUp.Id.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["followUpId"] = followUp.Id, ["appointmentId"] = appointment.AppointmentID,
                ["clinicId"] = followUp.ClinicId, ["previousStatus"] = previous,
                ["newStatus"] = FollowUpStates.Scheduled, ["method"] = method
            });
        await db.SaveChangesAsync();
        return appointment;
    }
}
