using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Server-computed next free slot per doctor-clinic assignment for the public directory.
/// Mirrors BookingEngine exactly: only active+bookable sessions inside the next 30 days,
/// slot grid aligned to the session start by consultation duration, session capacity,
/// doctor+clinic daily cap, and doctor overlap across every clinic. Unavailable schedule
/// exceptions additionally block slots (sessions normally already reflect them after sync;
/// the overlay also covers manual sessions created inside a blocked interval). Patient
/// overlap is not applicable to the anonymous directory.
/// </summary>
public static class NextAvailable
{
    public sealed record Assignment(int DoctorId, int ClinicId, int DurationMinutes, int? MaxPatientsPerDay);

    /// <returns>Earliest free slot (Cairo wall clock with offset) per assignment key, or null.</returns>
    public static async Task<Dictionary<(int DoctorId, int ClinicId), DateTimeOffset?>>
        ComputeAsync(AppDbContext db, IReadOnlyCollection<Assignment> assignments, TimeProvider? clock = null)
    {
        var result = assignments.ToDictionary(a => (a.DoctorId, a.ClinicId), _ => (DateTimeOffset?)null);
        if (assignments.Count == 0) return result;

        var nowCairo = CairoTime.FromUtc((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        var today = DateOnly.FromDateTime(nowCairo);
        var nowMinutes = nowCairo.Hour * 60 + nowCairo.Minute;
        var until = today.AddDays(30);
        var doctorIds = assignments.Select(a => a.DoctorId).Distinct().ToList();
        var keys = assignments.Select(a => (a.DoctorId, a.ClinicId)).ToHashSet();

        var sessions = await db.DoctorSessions.AsNoTracking()
            .Where(s => doctorIds.Contains(s.DoctorID) && s.IsActive && s.IsBookable &&
                        s.SessionDate >= today && s.SessionDate <= until &&
                        s.DoctorClinic.IsActive && s.DoctorClinic.Doctor.IsActive &&
                        s.DoctorClinic.Doctor.User.IsActive && s.DoctorClinic.Clinic.IsActive)
            .OrderBy(s => s.SessionDate).ThenBy(s => s.StartTime)
            .Select(s => new { s.SessionID, s.DoctorID, s.ClinicID, s.SessionDate, s.StartTime, s.EndTime, s.MaxPatients })
            .ToListAsync();
        sessions = sessions.Where(s => keys.Contains((s.DoctorID, s.ClinicID))).ToList();
        if (sessions.Count == 0) return result;

        var occupying = await db.Appointments.AsNoTracking()
            .Where(a => doctorIds.Contains(a.DoctorID) &&
                        Lookup.Occupying.Contains(a.BookingStatusID) &&
                        a.AppointmentDate >= today && a.AppointmentDate <= until)
            .Select(a => new { a.SessionID, a.DoctorID, a.ClinicID, a.AppointmentDate, a.AppointmentTime, a.DurationMinutes })
            .ToListAsync();
        var sessionCounts = occupying.GroupBy(a => a.SessionID).ToDictionary(g => g.Key, g => g.Count());
        var dayCounts = occupying.GroupBy(a => (a.DoctorID, a.ClinicID, a.AppointmentDate))
            .ToDictionary(g => g.Key, g => g.Count());
        var doctorDay = occupying.GroupBy(a => (a.DoctorID, a.AppointmentDate))
            .ToDictionary(g => g.Key, g => g.ToList());

        var blocks = await db.DoctorScheduleExceptions.AsNoTracking()
            .Where(e => doctorIds.Contains(e.DoctorID) && !e.IsAvailable &&
                        e.ExceptionDate >= today && e.ExceptionDate <= until)
            .Select(e => new { e.DoctorID, e.ClinicID, e.ExceptionDate, e.StartTime, e.EndTime })
            .ToListAsync();
        var blocksByKey = blocks.Where(b => keys.Contains((b.DoctorID, b.ClinicID)))
            .GroupBy(b => (b.DoctorID, b.ClinicID, b.ExceptionDate))
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var assignment in assignments)
        {
            var duration = assignment.DurationMinutes;
            if (duration is < 5 or > 240) continue;
            foreach (var session in sessions.Where(s =>
                         s.DoctorID == assignment.DoctorId && s.ClinicID == assignment.ClinicId))
            {
                if (session.MaxPatients.HasValue &&
                    sessionCounts.GetValueOrDefault(session.SessionID) >= session.MaxPatients.Value)
                    continue;
                if (assignment.MaxPatientsPerDay.HasValue &&
                    dayCounts.GetValueOrDefault((assignment.DoctorId, assignment.ClinicId, session.SessionDate))
                        >= assignment.MaxPatientsPerDay.Value)
                    continue;
                var start = session.StartTime.Hour * 60 + session.StartTime.Minute;
                var end = session.EndTime.Hour * 60 + session.EndTime.Minute;
                var dayBlocks = blocksByKey.GetValueOrDefault(
                    (assignment.DoctorId, assignment.ClinicId, session.SessionDate));
                var busy = doctorDay.GetValueOrDefault((assignment.DoctorId, session.SessionDate));
                for (var m = start; m + duration <= end; m += duration)
                {
                    if (session.SessionDate == today && m <= nowMinutes) continue;
                    if (dayBlocks is not null && dayBlocks.Any(b =>
                            b.StartTime is null || b.EndTime is null ||
                            (b.StartTime.Value.Hour * 60 + b.StartTime.Value.Minute < m + duration &&
                             m < b.EndTime.Value.Hour * 60 + b.EndTime.Value.Minute)))
                        continue;
                    if (busy is not null && busy.Any(a =>
                        {
                            var s = a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute;
                            return s < m + duration && s + a.DurationMinutes > m;
                        }))
                        continue;
                    result[(assignment.DoctorId, assignment.ClinicId)] =
                        CairoTime.ToOffset(session.SessionDate, new TimeOnly(m / 60, m % 60));
                    break;
                }
                if (result[(assignment.DoctorId, assignment.ClinicId)] is not null) break;
            }
        }
        return result;
    }

    /// <summary>ISO 8601 Cairo local time, e.g. 2026-12-24T09:00:00+02:00.</summary>
    public static string? Iso(DateTimeOffset? value) =>
        value?.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
}
