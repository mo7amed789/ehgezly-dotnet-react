using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

public record SessionSyncResult(int Added, int Updated, int Adopted, int Removed, int Kept);

/// <summary>
/// Schedule-driven session generation and pending-payment hold expiry (V2.1 rules).
/// DoctorSchedules are the recurring weekly pattern, DoctorScheduleExceptions override a
/// single date (day off, partial block, or an extra shift), and DoctorSessions are the
/// concrete bookable shifts generated from them.
/// </summary>
public static class SchedulingService
{
    public const int DefaultDaysAhead = 30;
    public const int OnlineHoldMinutes = 15;

    private static long _lastSyncTicks;

    /// <summary>UTC time of the most recent successful SyncSessionsAsync (null before the first one).</summary>
    public static DateTime? LastSyncUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastSyncTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Reconcile generated DoctorSessions for today..today+daysAhead-1 against the active
    /// schedules and exceptions. Idempotent: existing sessions are reused, sessions that
    /// already have bookings are never removed or shortened, managed sessions that are no
    /// longer generated and have no bookings are removed.
    /// </summary>
    public static async Task<SessionSyncResult> SyncSessionsAsync(AppDbContext db, int daysAhead = DefaultDaysAhead,
        AuditService? audit = null, string? trigger = null)
    {
        var today = CairoTime.Today;
        var last = today.AddDays(Math.Max(1, daysAhead) - 1);

        var assignments = await db.DoctorClinics
            .Where(dc => dc.IsActive && dc.Doctor.IsActive && dc.Clinic.IsActive)
            .ToListAsync();
        var assignmentByKey = assignments.ToDictionary(a => (a.DoctorID, a.ClinicID));

        var schedules = await db.DoctorSchedules.Where(s => s.IsActive).ToListAsync();
        var exceptions = await db.DoctorScheduleExceptions
            .Where(e => e.ExceptionDate >= today && e.ExceptionDate <= last)
            .ToListAsync();
        var exceptionsByDay = exceptions
            .GroupBy(e => (e.DoctorID, e.ClinicID, e.ExceptionDate))
            .ToDictionary(g => g.Key, g => g.ToList());

        // Desired sessions keyed by doctor+clinic+date+start
        var desired = new Dictionary<(int DoctorID, int ClinicID, DateOnly Date, TimeOnly Start), DesiredSession>();

        foreach (var sch in schedules)
        {
            if (!assignmentByKey.TryGetValue((sch.DoctorID, sch.ClinicID), out var dc)) continue;
            if (sch.EndTime <= sch.StartTime) continue;

            for (var offset = 0; offset < daysAhead; offset++)
            {
                var date = today.AddDays(offset);
                if ((int)date.DayOfWeek != sch.DayOfWeek) continue;

                var start = sch.StartTime;
                var end = sch.EndTime;
                var blocked = false;

                if (exceptionsByDay.TryGetValue((sch.DoctorID, sch.ClinicID, date), out var dayExceptions))
                {
                    foreach (var ex in dayExceptions.Where(e => !e.IsAvailable))
                    {
                        if (ex.StartTime is null || ex.EndTime is null)
                        {
                            blocked = true; // whole day off
                            break;
                        }
                        var exStart = ex.StartTime.Value;
                        var exEnd = ex.EndTime.Value;
                        if (exStart <= start && exEnd >= end) { blocked = true; break; }
                        if (exStart > start && exStart < end) end = exStart;
                        if (exEnd > start && exEnd < end) start = exEnd;
                    }
                }
                if (blocked || end <= start) continue;

                var slot = sch.SlotDurationMinutes > 0 ? sch.SlotDurationMinutes : dc.ConsultationDurationMinutes;
                var slotCount = Math.Max(1, (int)((end - start).TotalMinutes / Math.Max(1, slot)));
                // A configured cap can lower capacity, but a partial-day block reduces the slots available.
                var capacity = sch.MaxPatients is int cap && cap > 0 ? Math.Min(cap, slotCount) : slotCount;
                desired[(sch.DoctorID, sch.ClinicID, date, start)] = new DesiredSession(
                    sch.DoctorID, sch.ClinicID, date, start, end, capacity, sch.ScheduleID);
            }
        }

        // Extra shifts: available exceptions with explicit hours generate an extra session.
        foreach (var ex in exceptions)
        {
            if (!ex.IsAvailable || ex.StartTime is null || ex.EndTime is null) continue;
            if (!assignmentByKey.TryGetValue((ex.DoctorID, ex.ClinicID), out var dc)) continue;
            var start = ex.StartTime.Value;
            var end = ex.EndTime.Value;
            if (end <= start) continue;
            var slot = Math.Max(1, dc.ConsultationDurationMinutes);
            var capacity = Math.Max(1, (int)((end - start).TotalMinutes / slot));
            var key = (ex.DoctorID, ex.ClinicID, ex.ExceptionDate, start);
            if (!desired.ContainsKey(key))
                desired[key] = new DesiredSession(ex.DoctorID, ex.ClinicID, ex.ExceptionDate, start, end, capacity, null);
        }

        var existing = await db.DoctorSessions
            .Where(s => s.SessionDate >= today && s.SessionDate <= last)
            .OrderBy(s => s.SessionID)
            .ToListAsync();
        var bookedSessionIds = (await db.Appointments
                .Where(a => a.AppointmentDate >= today)
                .Select(a => a.SessionID)
                .Distinct()
                .ToListAsync())
            .ToHashSet();

        int added = 0, updated = 0, adopted = 0, removed = 0, kept = 0;
        var now = DateTime.UtcNow;

        foreach (var session in existing)
        {
            var key = (session.DoctorID, session.ClinicID, session.SessionDate, session.StartTime);
            if (desired.TryGetValue(key, out var want))
            {
                desired.Remove(key);
                var hasBookings = bookedSessionIds.Contains(session.SessionID);
                var dirty = false;

                // Adopt legacy/manual rows that now match a schedule.
                if (want.ScheduleID is not null && session.ScheduleID != want.ScheduleID && !hasBookings)
                {
                    session.ScheduleID = want.ScheduleID;
                    adopted++;
                    dirty = true;
                }
                if (!hasBookings)
                {
                    if (session.EndTime != want.End)
                    {
                        session.EndTime = want.End;
                        dirty = true;
                    }
                    if (session.MaxPatients != want.Capacity)
                    {
                        session.MaxPatients = want.Capacity;
                        dirty = true;
                    }
                }
                if (session.ScheduleID is not null && want.ScheduleID is null)
                {
                    // no-op: keep the link only when it still belongs to a schedule
                }
                if (!session.IsActive)
                {
                    session.IsActive = true;
                    dirty = true;
                }
                if (dirty)
                {
                    session.UpdatedAt = now;
                    updated++;
                }
                kept++;
                continue;
            }

            // No longer generated. Never touch a session that has bookings or is manual.
            if (session.ScheduleID is not null && session.IsActive && !bookedSessionIds.Contains(session.SessionID))
            {
                db.DoctorSessions.Remove(session);
                removed++;
                continue;
            }
            kept++;
        }

        foreach (var want in desired.Values)
        {
            db.DoctorSessions.Add(new DoctorSession
            {
                DoctorID = want.DoctorID,
                ClinicID = want.ClinicID,
                SessionDate = want.Date,
                StartTime = want.Start,
                EndTime = want.End,
                MaxPatients = want.Capacity,
                ScheduleID = want.ScheduleID,
                IsActive = true,
                CreatedAt = now
            });
            added++;
        }

        if (added + updated + adopted + removed > 0)
        {
            // Optional atomic summary (used by the scheduled background sync); quiet ticks write nothing.
            if (audit is not null && trigger is not null)
                audit.RecordSystem(AuditActions.SessionsSynced, "DoctorSession", null, AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["trigger"] = trigger,
                        ["added"] = added,
                        ["updated"] = updated,
                        ["adopted"] = adopted,
                        ["removed"] = removed,
                        ["kept"] = kept,
                    });
            await db.SaveChangesAsync();
        }
        Interlocked.Exchange(ref _lastSyncTicks, DateTime.UtcNow.Ticks);
        return new SessionSyncResult(added, updated, adopted, removed, kept);
    }

    /// <summary>Create the default 9:00–21:00 daily schedule for a doctor-clinic link when none exists.</summary>
    public static async Task<int> EnsureDefaultSchedulesAsync(AppDbContext db, DoctorClinic dc)
    {
        if (await db.DoctorSchedules.AnyAsync(s => s.DoctorID == dc.DoctorID && s.ClinicID == dc.ClinicID))
            return 0;
        var duration = dc.ConsultationDurationMinutes > 0 ? dc.ConsultationDurationMinutes : 30;
        var start = new TimeOnly(9, 0);
        var end = new TimeOnly(21, 0);
        var capacity = (int)((end - start).TotalMinutes / duration);
        for (byte day = 0; day < 7; day++)
        {
            db.DoctorSchedules.Add(new DoctorSchedule
            {
                DoctorID = dc.DoctorID,
                ClinicID = dc.ClinicID,
                DayOfWeek = day,
                StartTime = start,
                EndTime = end,
                SlotDurationMinutes = duration,
                MaxPatients = capacity,
                IsActive = true
            });
        }
        await db.SaveChangesAsync();
        return 7;
    }

    /// <summary>Cancel pending-payment holds past HoldExpiresAt and release their slots.</summary>
    public static async Task<int> ExpireHoldsAsync(AppDbContext db, string trigger = "hold_expiry", TimeProvider? clock = null)
    {
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync() : null;
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var holds = await db.Appointments
            .Include(a => a.Patient)
            .Include(a => a.Payments)
            .Where(a => a.BookingStatusID == Lookup.Pending
                        && a.HoldExpiresAt != null && a.HoldExpiresAt <= now)
            .ToListAsync();
        if (holds.Count == 0) return 0;

        var audit = new AuditService(db, user: null);
        foreach (var a in holds)
        {
            a.BookingStatusID = Lookup.Cancelled;
            a.HoldExpiresAt = null;
            a.UpdatedAt = now;
            foreach (var p in a.Payments.Where(p => p.PaymentStatusID == Lookup.PayPending))
            {
                p.PaymentStatusID = Lookup.PayCancelled;
                p.UpdatedAt = now;
            }
            Mapping.History(db, a.AppointmentID, Lookup.Cancelled, null, "Hold expired");
            await FollowUpReconciler.ReconcileAppointmentAsync(db, a.AppointmentID,
                FollowUpReconciler.CancelledKind, now, audit);
            Mapping.Notify(db, a.Patient.OwnerUserID, "انتهت مهلة الدفع",
                $"انتهت مهلة دفع الحجز رقم {a.AppointmentID} وتم تحرير الموعد.", a.AppointmentID);
            // System-actor audit entry shares the same SaveChanges/transaction as the expiry.
            audit.RecordSystem(AuditActions.AppointmentHoldExpired, "Appointment", a.AppointmentID.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["appointmentId"] = a.AppointmentID,
                    ["previousStatus"] = "Pending",
                    ["newStatus"] = "Cancelled",
                    ["trigger"] = trigger,
                });
        }
        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
        return holds.Count;
    }

    private sealed record DesiredSession(
        int DoctorID, int ClinicID, DateOnly Date, TimeOnly Start, TimeOnly End, int Capacity, int? ScheduleID);
}
