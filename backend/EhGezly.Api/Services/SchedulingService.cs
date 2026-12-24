using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

public record SessionSyncResult(int Added, int Updated, int Adopted, int Removed, int Kept,
    int Notified = 0);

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
                    new DesiredSession(ex.DoctorID, ex.ClinicID, ex.ExceptionDate, start, end, capacity, null, ex.ExceptionID));
            }
        }

        var existing = await db.DoctorSessions
            .Where(s => s.SessionDate >= today && s.SessionDate <= last)
            .OrderBy(s => s.SessionID)
            .ToListAsync();
        // Only occupying bookings keep a session alive; cancelled/no-show
        // history must not pin a dead session open.
        var bookedCounts = await db.Appointments
            .Where(a => a.AppointmentDate >= today && Lookup.Occupying.Contains(a.BookingStatusID))
            .GroupBy(a => a.SessionID)
            .Select(g => new { SessionID = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SessionID, x => x.Count);
        var bookedSessionIds = bookedCounts.Keys.ToHashSet();

        int added = 0, updated = 0, adopted = 0, removed = 0, kept = 0;
        var now = DateTime.UtcNow;
        // Sessions whose shrink/closure lands on existing bookings: their owners
        // get one in-app notification per affected booking (see NotifySessionChangeAsync).
        var notifyCandidates = new List<(int SessionId, string Kind, TimeOnly? NewEnd, int? CapacityLimit)>();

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
                // Shrinking the schedule stops new sales at the new limit
                // even when bookings exist: existing bookings are honoured
                // (capacity never drops below the occupying count), but the
                // old longer end / larger capacity no longer sells.
                var occupying = bookedCounts.GetValueOrDefault(session.SessionID);
                var targetCapacity = Math.Max(want.Capacity, occupying);
                if (hasBookings && want.End < session.EndTime)
                    notifyCandidates.Add((session.SessionID, "end", want.End, null));
                else if (hasBookings && want.Capacity < occupying)
                    notifyCandidates.Add((session.SessionID, "capacity", null, want.Capacity));
                if (session.EndTime != want.End)
                {
                    session.EndTime = want.End;
                    dirty = true;
                }
                if (session.MaxPatients != targetCapacity)
                {
                    session.MaxPatients = targetCapacity;
                    dirty = true;
                }
                if (session.SourceExceptionID != want.SourceExceptionID)
                {
                    session.SourceExceptionID = want.SourceExceptionID;
                    dirty = true;
                }
                if (session.ScheduleID is not null && want.ScheduleID is null)
                {
                    // no-op: keep the link only when it still belongs to a schedule
                }
                // B-32: a manually deactivated session is not silently reactivated;
                // B-05: desired sessions are bookable again.
                if (session.IsActive && !session.IsBookable && session.ClosedByAdminAtUtc is null)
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
            // Manual sessions (ScheduleID null, legacy rows — the create endpoint
            // is gone) stay bookable UNLESS a later day-off/block exception covers
            // them: then they close like managed ones instead of selling seats
            // inside the doctor's leave.
            var managed = session.ScheduleID is not null || session.SourceExceptionID is not null;
            if (managed && session.IsActive && !bookedSessionIds.Contains(session.SessionID))
            {
                db.DoctorSessions.Remove(session);
                removed++;
                continue;
            }
            var blockedNow = !managed && session.IsActive &&
                exceptionsByDay.TryGetValue((session.DoctorID, session.ClinicID, session.SessionDate),
                    out var dayBlocks) &&
                dayBlocks.Any(e => !e.IsAvailable &&
                    (e.StartTime is null ||
                     (e.StartTime < session.EndTime && session.StartTime < e.EndTime)));
            if ((managed || blockedNow) && session.IsBookable)
            {
                session.IsBookable = false;
                session.UpdatedAt = now;
                updated++;
                if (bookedSessionIds.Contains(session.SessionID))
                    notifyCandidates.Add((session.SessionID, "closed", null, null));
            }
            else if (!managed && session.IsActive && !session.IsBookable && !blockedNow &&
                     session.ClosedByAdminAtUtc is null)
            {
                // The leave that closed this legacy manual session was removed:
                // reopen it (an admin closure, ClosedByAdminAtUtc, never reopens).
                session.IsBookable = true;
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
                SourceExceptionID = want.SourceExceptionID,
                IsActive = true,
                IsBookable = true,
                CreatedAt = now
            });
            added++;
        }

        var notified = 0;
        foreach (var candidate in notifyCandidates)
            notified += await NotifySessionChangeAsync(db, candidate.SessionId, candidate.Kind,
                candidate.NewEnd, candidate.CapacityLimit);

        if (added + updated + adopted + removed + notified > 0)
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
                        ["count"] = notified,
                    });
            await db.SaveChangesAsync();
        }
        Interlocked.Exchange(ref _lastSyncTicks, DateTime.UtcNow.Ticks);
        return new SessionSyncResult(added, updated, adopted, removed, kept, notified);
    }

    public const string SessionChangeTitle = "تنبيه: تغيّر في جلسة موعدك";

    /// <summary>
    /// Notify the owner of every FUTURE occupying booking affected by a session
    /// shrink/closure, exactly once per booking per distinct change state.
    /// Kinds: "closed" (session no longer sells / day off over it), "end"
    /// (session now ends at NewEnd; bookings finishing after it are affected),
    /// "capacity" (only CapacityLimit patients now fit; bookings beyond that,
    /// in time order, are affected). Existing bookings are never cancelled by
    /// this — the patient is told to confirm/reschedule with the clinic.
    /// Dedupe is by (appointment, title, deterministic body): repeated syncs
    /// with the same state add nothing, a further shrink (different body)
    /// notifies again. Walk-ins without an owner account cannot be notified
    /// in-app (reception must call them). Rows are added to the caller's
    /// context/transaction, not saved here. Returns notifications added.
    /// </summary>
    public static async Task<int> NotifySessionChangeAsync(AppDbContext db, int sessionId,
        string kind, TimeOnly? newEnd = null, int? capacityLimit = null)
    {
        var today = CairoTime.Today;
        var nowMinutes = CairoTime.NowMinutes;
        var bookings = await db.Appointments.AsNoTracking()
            .Where(a => a.SessionID == sessionId && Lookup.Occupying.Contains(a.BookingStatusID))
            .Include(a => a.Patient)
            .Include(a => a.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(a => a.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .OrderBy(a => a.AppointmentTime).ThenBy(a => a.QueueNumber)
            .ToListAsync();
        bool IsFuture(Appointment a) => a.AppointmentDate > today ||
            (a.AppointmentDate == today &&
             a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute > nowMinutes);
        var affected = kind switch
        {
            "end" when newEnd is { } end => bookings.Where(a => IsFuture(a) &&
                a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute + a.DurationMinutes >
                end.Hour * 60 + end.Minute).ToList(),
            "capacity" when capacityLimit is { } limit =>
                bookings.Skip(Math.Max(0, limit)).Where(IsFuture).ToList(),
            _ => bookings.Where(IsFuture).ToList(),
        };
        if (affected.Count == 0) return 0;

        var detail = kind switch
        {
            "end" => $"أصبحت الجلسة تنتهي الساعة {newEnd:HH:mm} وقد يقع موعدك خارجها.",
            "capacity" => "قُلّص عدد مرضى الجلسة وقد يتأثر موعدك.",
            _ => "أُغلقت الجلسة وقد يتأثر موعدك.",
        };
        string BodyFor(Appointment a) =>
            $"تغيّر جدول جلسة حجزك رقم {a.AppointmentID} بتاريخ {a.AppointmentDate:yyyy-MM-dd} " +
            $"لدى د. {a.DoctorClinic.Doctor.User.FullName} في {a.DoctorClinic.Clinic.Name}. {detail} " +
            "تواصل مع العيادة لتأكيد موعدك أو إعادة جدولته.";

        var state = kind switch
        {
            "end" => $"end-{newEnd:HHmm}",
            "capacity" => $"capacity-{capacityLimit}",
            _ => "closed",
        };
        var eventKey = $"session-change:{sessionId}:{state}";
        var ids = affected.Select(a => a.AppointmentID).ToList();
        // Dedupe by EventKey; legacy rows written before EventKey existed are
        // matched by their deterministic body so an upgrade never re-notifies.
        var already = (await db.Notifications.AsNoTracking()
                .Where(n => n.Title == SessionChangeTitle && n.RelatedAppointmentID != null &&
                            ids.Contains(n.RelatedAppointmentID.Value) &&
                            (n.EventKey == eventKey || n.EventKey == null))
                .Select(n => new { n.RelatedAppointmentID, n.Body, n.EventKey }).ToListAsync())
            .Select(n => (n.RelatedAppointmentID!.Value, n.EventKey ?? n.Body)).ToHashSet();
        foreach (var local in db.Notifications.Local.Where(n =>
                     n.Title == SessionChangeTitle && n.RelatedAppointmentID is not null))
            already.Add((local.RelatedAppointmentID!.Value, local.EventKey ?? local.Body));
        var added = 0;
        foreach (var a in affected)
        {
            if (a.Patient.OwnerUserID is null) continue; // walk-in: no in-app channel
            var body = BodyFor(a);
            if (already.Contains((a.AppointmentID, eventKey)) ||
                already.Contains((a.AppointmentID, body))) continue; // once per booking+state
            already.Add((a.AppointmentID, eventKey));
            Mapping.Notify(db, a.Patient.OwnerUserID, SessionChangeTitle, body,
                a.AppointmentID, eventKey: eventKey);
            added++;
        }
        return added;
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
        int DoctorID, int ClinicID, DateOnly Date, TimeOnly Start, TimeOnly End, int Capacity, int? ScheduleID,
        int? SourceExceptionID = null);
}
