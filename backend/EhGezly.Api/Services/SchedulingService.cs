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

        var schedules = await db.DoctorSchedules.Where(s => s.IsActive)
            .OrderBy(s => s.ScheduleID).ToListAsync(); // B-32 deterministic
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

                // B-31: subtract every block interval; a midday block splits the
                // session into morning + afternoon instead of truncating the day.
                var segments = new List<(TimeOnly Start, TimeOnly End)> { (sch.StartTime, sch.EndTime) };
                if (exceptionsByDay.TryGetValue((sch.DoctorID, sch.ClinicID, date), out var dayExceptions))
                {
                    foreach (var ex in dayExceptions.Where(e => !e.IsAvailable))
                    {
                        if (ex.StartTime is null || ex.EndTime is null) { segments.Clear(); break; }
                        segments = Subtract(segments, ex.StartTime.Value, ex.EndTime.Value);
                        if (segments.Count == 0) break;
                    }
                }
                // B-36: capacity derives from consultation duration (what BookCore sells),
                // not the possibly-different slot duration.
                var duration = dc.ConsultationDurationMinutes is >= 5 and <= 240
                    ? dc.ConsultationDurationMinutes : 30;
                foreach (var (start, end) in segments)
                {
                    var slotCount = (int)((end - start).TotalMinutes / duration);
                    if (slotCount <= 0) continue;
                    var capacity = sch.MaxPatients is int cap && cap > 0 ? Math.Min(cap, slotCount) : slotCount;
                    // B-32: first schedule wins a key collision deterministically.
                    desired.TryAdd((sch.DoctorID, sch.ClinicID, date, start), new DesiredSession(
                        sch.DoctorID, sch.ClinicID, date, start, end, capacity, sch.ScheduleID));
                }
            }
        }

        // Extra shifts: available exceptions with explicit hours generate an extra session,
        // unless a block covers them or the doctor already has a desired session then (B-31).
        foreach (var ex in exceptions.OrderBy(e => e.ExceptionID))
        {
            if (!ex.IsAvailable || ex.StartTime is null || ex.EndTime is null) continue;
            if (!assignmentByKey.TryGetValue((ex.DoctorID, ex.ClinicID), out var dc)) continue;
            var segments = new List<(TimeOnly Start, TimeOnly End)> { (ex.StartTime.Value, ex.EndTime.Value) };
            if (exceptionsByDay.TryGetValue((ex.DoctorID, ex.ClinicID, ex.ExceptionDate), out var sameDay))
            {
                foreach (var block in sameDay.Where(e => !e.IsAvailable))
                {
                    if (block.StartTime is null || block.EndTime is null) { segments.Clear(); break; }
                    segments = Subtract(segments, block.StartTime.Value, block.EndTime.Value);
                }
            }
            var duration = dc.ConsultationDurationMinutes is >= 5 and <= 240
                ? dc.ConsultationDurationMinutes : 30;
            foreach (var (start, end) in segments)
            {
                if (end <= start) continue;
                var overlapsDesired = desired.Values.Any(d => d.DoctorID == ex.DoctorID &&
                    d.Date == ex.ExceptionDate && d.Start < end && start < d.End);
                if (overlapsDesired) continue;
                var capacity = (int)((end - start).TotalMinutes / duration);
                if (capacity <= 0) continue;
                desired.TryAdd((ex.DoctorID, ex.ClinicID, ex.ExceptionDate, start),
                    new DesiredSession(ex.DoctorID, ex.ClinicID, ex.ExceptionDate, start, end, capacity, null));
            }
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
                // B-32: a manually deactivated session is not silently reactivated;
                // B-05: desired sessions are bookable again.
                if (session.IsActive && !session.IsBookable)
                {
                    session.IsBookable = true;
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

            // No longer generated. Schedule-managed with no bookings: remove.
            // With bookings: keep the row/history but stop selling seats (B-05).
            // Manual sessions (ScheduleID null) are explicit and stay bookable.
            if (session.ScheduleID is not null && session.IsActive && !bookedSessionIds.Contains(session.SessionID))
            {
                db.DoctorSessions.Remove(session);
                removed++;
                continue;
            }
            if (session.ScheduleID is not null && session.IsBookable)
            {
                session.IsBookable = false;
                session.UpdatedAt = now;
                updated++;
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
                IsBookable = true,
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

    private static List<(TimeOnly Start, TimeOnly End)> Subtract(
        List<(TimeOnly Start, TimeOnly End)> segments, TimeOnly blockStart, TimeOnly blockEnd)
    {
        var result = new List<(TimeOnly, TimeOnly)>();
        foreach (var (start, end) in segments)
        {
            if (blockEnd <= start || blockStart >= end) { result.Add((start, end)); continue; }
            if (blockStart > start) result.Add((start, blockStart));
            if (blockEnd < end) result.Add((blockEnd, end));
        }
        return result;
    }

    /// <summary>Cancel pending-payment holds past HoldExpiresAt and release their slots.
    /// B-07: bounded batches of 200, each hold isolated in its own transaction so one
    /// poison row cannot freeze every expiry; failures are counted and skipped.</summary>
    public static async Task<int> ExpireHoldsAsync(AppDbContext db, string trigger = "hold_expiry", TimeProvider? clock = null)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (db.Database.CurrentTransaction is not null)
        {
            // Caller owns the transaction: still bound the batch.
            var ids = await ExpiredHoldIdsAsync(db, now);
            var done = 0;
            foreach (var id in ids) if (await ExpireOneAsync(db, id, now, trigger)) done++;
            return done;
        }
        var total = 0;
        for (var batch = 0; batch < 50; batch++)
        {
            var ids = await ExpiredHoldIdsAsync(db, now);
            if (ids.Count == 0) break;
            var progressed = false;
            foreach (var id in ids)
            {
                try
                {
                    await using var tx = await db.Database.BeginTransactionAsync();
                    if (await ExpireOneAsync(db, id, now, trigger))
                    {
                        await tx.CommitAsync();
                        total++;
                        progressed = true;
                    }
                    else await tx.RollbackAsync();
                }
                catch (Exception ex)
                {
                    // Isolate the poison row; next poll retries it, others proceed.
                    // N-14: at least leave a sanitized trace (id + type only) so a
                    // permanently failing hold is visible instead of silent.
                    Console.Error.WriteLine(
                        $"WARNING: hold expiry failed for appointment {id} ({ex.GetType().Name}); will retry next poll.");
                    db.ChangeTracker.Clear();
                }
            }
            if (!progressed) break; // only poison rows remain; do not spin
        }
        return total;
    }

    private static Task<List<int>> ExpiredHoldIdsAsync(AppDbContext db, DateTime now) =>
        db.Appointments.AsNoTracking()
            .Where(a => a.BookingStatusID == Lookup.Pending
                        && a.HoldExpiresAt != null && a.HoldExpiresAt <= now)
            .OrderBy(a => a.HoldExpiresAt).ThenBy(a => a.AppointmentID)
            .Select(a => a.AppointmentID).Take(200).ToListAsync();

    private static async Task<bool> ExpireOneAsync(AppDbContext db, int appointmentId, DateTime now, string trigger)
    {
        db.ChangeTracker.Clear();
        var a = await db.Appointments.Include(x => x.Patient).Include(x => x.Payments)
            .FirstOrDefaultAsync(x => x.AppointmentID == appointmentId &&
                x.BookingStatusID == Lookup.Pending && x.HoldExpiresAt != null && x.HoldExpiresAt <= now);
        if (a is null) return false;
        var audit = new AuditService(db, user: null);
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
        audit.RecordSystem(AuditActions.AppointmentHoldExpired, "Appointment", a.AppointmentID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["appointmentId"] = a.AppointmentID,
                ["previousStatus"] = "Pending",
                ["newStatus"] = "Cancelled",
                ["trigger"] = trigger,
            });
        await db.SaveChangesAsync();
        return true;
    }

    private sealed record DesiredSession(
        int DoctorID, int ClinicID, DateOnly Date, TimeOnly Start, TimeOnly End, int Capacity, int? ScheduleID);
}
