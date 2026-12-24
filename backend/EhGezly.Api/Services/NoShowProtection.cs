using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// No-show protection settings (appsettings section "NoShowProtection"). Enabled defaults to
/// true: the patient UI for attendance confirmation ships with this backend. Disabling it
/// stops new confirmation deadlines, the booking gate, strike recording and the sweep;
/// already-recorded strikes stay readable/revocable.
/// </summary>
public sealed class NoShowProtectionOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Prompt the patient to confirm this many hours before the appointment.</summary>
    public int ConfirmWindowHours { get; set; } = 24;
    /// <summary>Confirmation deadline: this many hours before the appointment start.</summary>
    public int DeadlineHoursBefore { get; set; } = 3;
    /// <summary>Confirmed appointment becomes NoShow this many minutes after its start.</summary>
    public int AutoNoShowGraceMinutes { get; set; } = 45;
    public int StrikeExpiryDays { get; set; } = 90;
    /// <summary>Active points at/above which self-booking is restricted.</summary>
    public int RestrictPoints { get; set; } = 4;
    /// <summary>Restriction lasts this many days after the most recent strike.</summary>
    public int RestrictDays { get; set; } = 14;
    /// <summary>Active points at/above which self-booking is limited to one active booking.</summary>
    public int LimitedPoints { get; set; } = 2;
    /// <summary>Hard cap on future active self-bookings per account (calendar-hoarding guard).</summary>
    public int MaxActiveSelfBookings { get; set; } = 10;

    public static readonly NoShowProtectionOptions Default = new();

    public static void Validate(NoShowProtectionOptions o)
    {
        if (o.ConfirmWindowHours is < 1 or > 24 * 14)
            throw new InvalidOperationException("NoShowProtection:ConfirmWindowHours must be 1..336.");
        if (o.ConfirmWindowHours <= o.DeadlineHoursBefore)
            throw new InvalidOperationException(
                "NoShowProtection:ConfirmWindowHours must exceed DeadlineHoursBefore so patients are prompted before the deadline.");
        if (o.DeadlineHoursBefore is < 0 or > 24 * 7)
            throw new InvalidOperationException("NoShowProtection:DeadlineHoursBefore must be 0..168.");
        if (o.AutoNoShowGraceMinutes is < 0 or > 24 * 60)
            throw new InvalidOperationException("NoShowProtection:AutoNoShowGraceMinutes must be 0..1440.");
        if (o.StrikeExpiryDays is < 1 or > 3650)
            throw new InvalidOperationException("NoShowProtection:StrikeExpiryDays must be 1..3650.");
        if (o.RestrictPoints < 1 || o.LimitedPoints < 1 || o.LimitedPoints >= o.RestrictPoints)
            throw new InvalidOperationException(
                "NoShowProtection points must satisfy 1 <= LimitedPoints < RestrictPoints.");
        if (o.MaxActiveSelfBookings is < 1 or > 100)
            throw new InvalidOperationException("NoShowProtection:MaxActiveSelfBookings must be 1..100.");
        if (o.RestrictDays is < 1 or > 365)
            throw new InvalidOperationException("NoShowProtection:RestrictDays must be 1..365.");
    }
}

public sealed record NoShowStanding(int ActivePoints, DateTime? RestrictedUntilUtc, int? MaxActiveBookings);

public sealed record NoShowSweepResult(int Prompted, int AutoCancelled, int AutoNoShows);

/// <summary>
/// Central no-show protection logic: confirmation-deadline snapshots, the patient self-booking
/// gate, strike recording (single place, deduplicated by the unique AppointmentID index) and
/// the background sweep (prompt / auto-cancel unconfirmed unpaid / auto-no-show). Every sweep
/// mutation follows the ExpireHoldsAsync pattern: bounded batches, one transaction per
/// appointment, state re-checked inside the transaction, History + Notify + Audit +
/// FollowUpReconciler in the same commit.
/// </summary>
public static class NoShowProtection
{
    /// <summary>Configured options from DI, or defaults for direct-construction callers/tests.</summary>
    public static NoShowProtectionOptions OptionsFrom(IServiceProvider? services) =>
        services?.GetService(typeof(Microsoft.Extensions.Options.IOptions<NoShowProtectionOptions>))
            is Microsoft.Extensions.Options.IOptions<NoShowProtectionOptions> o
            ? o.Value : NoShowProtectionOptions.Default;

    public const int LateCancelPoints = 1;
    public const int NoShowPoints = 2;
    private const int BatchSize = 200;

    public static DateTime StartUtc(Appointment a) => CairoTime.ToUtc(a.AppointmentDate, a.AppointmentTime);

    /// <summary>
    /// Booking-time deadline snapshot. Null (exempt / implicitly confirmed) when protection is
    /// disabled, the patient has no owner account (walk-in), or the booking is made inside the
    /// deadline window (start - now &lt;= DeadlineHoursBefore).
    /// </summary>
    public static DateTime? DeadlineFor(NoShowProtectionOptions options, int? ownerUserId,
        DateOnly date, TimeOnly time, DateTime nowUtc)
    {
        if (!options.Enabled || ownerUserId is null) return null;
        var startUtc = CairoTime.ToUtc(date, time);
        if (startUtc - nowUtc <= TimeSpan.FromHours(options.DeadlineHoursBefore)) return null;
        return startUtc.AddHours(-options.DeadlineHoursBefore);
    }

    /// <summary>Active (unrevoked, unexpired) points + derived restriction for one owner account.</summary>
    public static async Task<NoShowStanding> StandingAsync(AppDbContext db,
        NoShowProtectionOptions options, int userId, DateTime nowUtc)
    {
        var strikes = await db.NoShowStrikes.AsNoTracking()
            .Where(s => s.UserID == userId && s.RevokedAtUtc == null && s.ExpiresAtUtc > nowUtc)
            .Select(s => new { s.Points, s.CreatedAtUtc }).ToListAsync();
        var points = strikes.Sum(s => s.Points);
        DateTime? restrictedUntil = null;
        if (points >= options.RestrictPoints && strikes.Count > 0)
        {
            var until = strikes.Max(s => s.CreatedAtUtc).AddDays(options.RestrictDays);
            if (until > nowUtc) restrictedUntil = DateTime.SpecifyKind(until, DateTimeKind.Utc);
        }
        int? maxActive = restrictedUntil is not null ? 0
            : points >= options.LimitedPoints ? 1
            : null;
        return new NoShowStanding(points, restrictedUntil, maxActive);
    }

    /// <summary>
    /// Patient self-booking gate (receptionist/doctor/reschedule paths never call this).
    /// Restricted: active points &gt;= RestrictPoints and the latest strike is inside
    /// RestrictDays. Limited: &gt;= LimitedPoints allows one future occupying booking.
    /// </summary>
    public static async Task EnforceBookingGateAsync(AppDbContext db, NoShowProtectionOptions options,
        int ownerUserId, DateTime nowUtc)
    {
        if (!options.Enabled) return;
        // Serialize concurrent self-bookings for this owner (N-06 pattern): touching the user
        // row first acquires SQLite's write lock inside the caller's transaction, so the
        // limited-points active-booking count below cannot race a parallel booking.
        if (db.Database.CurrentTransaction is not null)
            await db.Users.Where(u => u.UserID == ownerUserId)
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.UpdatedAt, u => u.UpdatedAt));
        var standing = await StandingAsync(db, options, ownerUserId, nowUtc);
        if (standing.RestrictedUntilUtc is not null)
            throw new ApiException(403,
                "الحجز الذاتي موقوف مؤقتاً بسبب تكرار عدم الحضور؛ تواصل مع العيادة للحجز",
                "no_show_booking_restricted");
        var nowCairo = CairoTime.FromUtc(nowUtc);
        var today = DateOnly.FromDateTime(nowCairo);
        var nowMinutes = nowCairo.Hour * 60 + nowCairo.Minute;
        var future = await db.Appointments.AsNoTracking()
            .Where(a => a.Patient.OwnerUserID == ownerUserId &&
                        Lookup.Occupying.Contains(a.BookingStatusID) &&
                        a.AppointmentDate >= today)
            .Select(a => new { a.AppointmentDate, a.AppointmentTime }).ToListAsync();
        var activeCount = future.Count(a => a.AppointmentDate > today ||
            a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute > nowMinutes);
        var cap = standing.ActivePoints >= options.LimitedPoints ? 1 : options.MaxActiveSelfBookings;
        if (activeCount >= cap)
            throw new ApiException(409,
                "لديك حجوزات مستقبلية قائمة كثيرة؛ أكملها أو ألغِ بعضها قبل حجز موعد آخر",
                "too_many_active_bookings");
    }

    /// <summary>
    /// Records a strike on the patient OWNER account (never BookedBy). No-op when protection is
    /// disabled, the patient is a walk-in without an owner, or a strike already exists for this
    /// appointment (checked in the tracker and the database; the unique index is the final
    /// guard). The row is added to the caller's context/transaction, not saved here.
    /// </summary>
    public static async Task<bool> RecordStrikeAsync(AppDbContext db, NoShowProtectionOptions options,
        Appointment appointment, string kind, int points, DateTime nowUtc, AuditService? audit = null)
    {
        if (!options.Enabled || points <= 0) return false;
        var ownerId = appointment.Patient?.OwnerUserID
            ?? await db.Patients.Where(p => p.PatientID == appointment.PatientID)
                .Select(p => p.OwnerUserID).FirstOrDefaultAsync();
        if (ownerId is null) return false;
        if (db.NoShowStrikes.Local.Any(s => s.AppointmentID == appointment.AppointmentID)) return false;
        if (await db.NoShowStrikes.AnyAsync(s => s.AppointmentID == appointment.AppointmentID)) return false;
        var strike = new NoShowStrike
        {
            UserID = ownerId.Value,
            PatientID = appointment.PatientID,
            AppointmentID = appointment.AppointmentID,
            Kind = kind,
            Points = points,
            CreatedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc.AddDays(options.StrikeExpiryDays),
        };
        db.NoShowStrikes.Add(strike);
        audit?.Record(AuditActions.NoShowStrikeRecorded, "NoShowStrike", appointment.AppointmentID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["appointmentId"] = appointment.AppointmentID,
                ["patientId"] = appointment.PatientID,
                ["targetUserId"] = ownerId.Value,
                ["points"] = points,
                ["newStatus"] = kind,
            });
        return true;
    }

    // ------------------------------------------------------------------ sweep

    /// <summary>One full sweep pass. Safe to call repeatedly; each appointment is isolated.</summary>
    public static async Task<NoShowSweepResult> RunSweepAsync(AppDbContext db,
        NoShowProtectionOptions options, TimeProvider clock,
        IQueueUpdatePublisher? realtime = null, CancellationToken ct = default)
    {
        if (!options.Enabled) return new NoShowSweepResult(0, 0, 0);
        var now = clock.GetUtcNow().UtcDateTime;
        var prompted = await SweepBatchAsync(db, ct, () => PromptCandidateIdsAsync(db, options, now),
            id => PromptOneAsync(db, options, id, now));
        // Auto-cancel before auto-no-show: an unconfirmed unpaid booking whose deadline passed
        // is a 1-point auto-cancel even if the start time has also passed during downtime.
        var autoCancelled = await SweepBatchAsync(db, ct, () => AutoCancelCandidateIdsAsync(db, now),
            id => AutoCancelOneAsync(db, options, id, now, realtime));
        var autoNoShows = await SweepBatchAsync(db, ct, () => AutoNoShowCandidateIdsAsync(db, options, now),
            id => AutoNoShowOneAsync(db, options, id, now, realtime));
        return new NoShowSweepResult(prompted, autoCancelled, autoNoShows);
    }

    private static async Task<int> SweepBatchAsync(AppDbContext db, CancellationToken ct,
        Func<Task<List<int>>> candidateIds, Func<int, Task<bool>> processOne)
    {
        var total = 0;
        for (var batch = 0; batch < 50 && !ct.IsCancellationRequested; batch++)
        {
            var ids = await candidateIds();
            if (ids.Count == 0) break;
            var progressed = false;
            foreach (var id in ids)
            {
                try
                {
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    if (await processOne(id))
                    {
                        await tx.CommitAsync(ct);
                        total++;
                        progressed = true;
                    }
                    else await tx.RollbackAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // Isolate the poison row; the next poll retries it, others proceed.
                    Console.Error.WriteLine(
                        $"WARNING: no-show protection failed for appointment {id} ({ex.GetType().Name}); will retry next poll.");
                    db.ChangeTracker.Clear();
                }
            }
            if (!progressed) break; // only poison/ineligible rows remain; do not spin
        }
        return total;
    }

    private static bool HasCapturedFunds(Appointment a) =>
        a.Payments.Any(p => p.PaymentStatusID is Lookup.PayPaid or Lookup.PayPartial);

    // ---- prompt (internal notification, once, inside the confirm window) ----
    private static Task<List<int>> PromptCandidateIdsAsync(AppDbContext db,
        NoShowProtectionOptions options, DateTime now)
    {
        // Prompt at start-ConfirmWindowHours; deadline = start-DeadlineHoursBefore, so the
        // prompt instant is deadline - (ConfirmWindow - Deadline). Bookings made inside the
        // confirm window prompt on the first sweep after booking.
        var promptLead = TimeSpan.FromHours(Math.Max(0,
            options.ConfirmWindowHours - options.DeadlineHoursBefore));
        var horizon = now + promptLead;
        return db.Appointments.AsNoTracking()
            .Where(a => a.BookingStatusID == Lookup.Confirmed &&
                        a.AttendanceConfirmationDeadlineUtc != null &&
                        a.AttendanceConfirmationDeadlineUtc > now &&
                        a.AttendanceConfirmationDeadlineUtc <= horizon &&
                        a.AttendanceConfirmedAtUtc == null &&
                        a.AttendanceConfirmationPromptedAtUtc == null &&
                        a.Patient.OwnerUserID != null)
            .OrderBy(a => a.AttendanceConfirmationDeadlineUtc).ThenBy(a => a.AppointmentID)
            .Select(a => a.AppointmentID).Take(BatchSize).ToListAsync();
    }

    private static async Task<bool> PromptOneAsync(AppDbContext db, NoShowProtectionOptions options,
        int appointmentId, DateTime now)
    {
        db.ChangeTracker.Clear();
        var a = await db.Appointments.Include(x => x.Patient).Include(x => x.Payments)
            .FirstOrDefaultAsync(x => x.AppointmentID == appointmentId);
        if (a is null || a.BookingStatusID != Lookup.Confirmed ||
            a.AttendanceConfirmationDeadlineUtc is not { } deadline || deadline <= now ||
            a.AttendanceConfirmedAtUtc is not null ||
            a.AttendanceConfirmationPromptedAtUtc is not null ||
            a.Patient.OwnerUserID is null || HasCapturedFunds(a))
            return false;
        a.AttendanceConfirmationPromptedAtUtc = now;
        a.UpdatedAt = now;
        var deadlineCairo = CairoTime.FromUtc(deadline);
        Mapping.Notify(db, a.Patient.OwnerUserID, "أكّد حضورك",
            $"يرجى تأكيد حضورك للحجز رقم {a.AppointmentID} قبل {deadlineCairo:yyyy-MM-dd HH:mm} بتوقيت القاهرة، وإلا سيُلغى الحجز تلقائياً.",
            a.AppointmentID, eventKey: $"attendance-confirm:{a.AppointmentID}");
        new AuditService(db, user: null).RecordSystem(AuditActions.AttendanceConfirmationPrompted,
            "Appointment", a.AppointmentID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?> { ["appointmentId"] = a.AppointmentID, ["trigger"] = "no_show_protection" });
        await db.SaveChangesAsync();
        return true;
    }

    // ---- auto-cancel unconfirmed unpaid after the deadline ----
    private static Task<List<int>> AutoCancelCandidateIdsAsync(AppDbContext db, DateTime now) =>
        db.Appointments.AsNoTracking()
            .Where(a => a.BookingStatusID == Lookup.Confirmed &&
                        a.AttendanceConfirmationDeadlineUtc != null &&
                        a.AttendanceConfirmationDeadlineUtc <= now &&
                        a.AttendanceConfirmedAtUtc == null)
            .OrderBy(a => a.AttendanceConfirmationDeadlineUtc).ThenBy(a => a.AppointmentID)
            .Select(a => a.AppointmentID).Take(BatchSize).ToListAsync();

    private static async Task<bool> AutoCancelOneAsync(AppDbContext db, NoShowProtectionOptions options,
        int appointmentId, DateTime now, IQueueUpdatePublisher? realtime)
    {
        db.ChangeTracker.Clear();
        var a = await db.Appointments.Include(x => x.Patient).Include(x => x.Payments)
            .FirstOrDefaultAsync(x => x.AppointmentID == appointmentId);
        // Paid bookings are never auto-cancelled; CheckedIn is not Confirmed, so it is exempt;
        // a null deadline (implicitly confirmed) never reaches here.
        if (a is null || a.BookingStatusID != Lookup.Confirmed ||
            a.AttendanceConfirmationDeadlineUtc is not { } deadline || deadline > now ||
            a.AttendanceConfirmedAtUtc is not null || HasCapturedFunds(a))
            return false;
        var audit = new AuditService(db, user: null);
        a.BookingStatusID = Lookup.Cancelled;
        a.HoldExpiresAt = null;
        a.UpdatedAt = now;
        foreach (var p in a.Payments.Where(p => p.PaymentStatusID == Lookup.PayPending))
        {
            p.PaymentStatusID = Lookup.PayCancelled;
            p.UpdatedAt = now;
        }
        var publishSessionId = await CancelQueueEntryAsync(db, a.AppointmentID);
        Mapping.History(db, a.AppointmentID, Lookup.Cancelled, null,
            "Auto-cancelled: attendance not confirmed by deadline");
        await FollowUpReconciler.ReconcileAppointmentAsync(db, a.AppointmentID,
            FollowUpReconciler.CancelledKind, now, audit);
        await RecordStrikeAsync(db, options, a, NoShowStrikeKinds.AutoCancelUnconfirmed,
            LateCancelPoints, now, audit);
        Mapping.Notify(db, a.Patient.OwnerUserID, "أُلغي حجزك لعدم تأكيد الحضور",
            $"أُلغي الحجز رقم {a.AppointmentID} تلقائياً لأن الحضور لم يُؤكَّد قبل الموعد النهائي.",
            a.AppointmentID, eventKey: $"attendance-auto-cancel:{a.AppointmentID}");
        audit.RecordSystem(AuditActions.AppointmentAutoCancelled, "Appointment",
            a.AppointmentID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["appointmentId"] = a.AppointmentID,
                ["previousStatus"] = "Confirmed",
                ["newStatus"] = "Cancelled",
                ["trigger"] = "no_show_protection",
            });
        await db.SaveChangesAsync();
        Publish(realtime, publishSessionId);
        return true;
    }

    // ---- auto-no-show Confirmed after start + grace ----
    private static async Task<List<int>> AutoNoShowCandidateIdsAsync(AppDbContext db,
        NoShowProtectionOptions options, DateTime now)
    {
        // Coarse date bound in SQL (Cairo today), exact start+grace check per row inside the tx.
        var today = DateOnly.FromDateTime(CairoTime.FromUtc(now));
        var ids = await db.Appointments.AsNoTracking()
            .Where(a => a.BookingStatusID == Lookup.Confirmed && a.AppointmentDate <= today)
            .OrderBy(a => a.AppointmentDate).ThenBy(a => a.AppointmentTime).ThenBy(a => a.AppointmentID)
            .Select(a => new { a.AppointmentID, a.AppointmentDate, a.AppointmentTime })
            .Take(BatchSize * 5).ToListAsync();
        return ids
            .Where(x => CairoTime.ToUtc(x.AppointmentDate, x.AppointmentTime)
                            .AddMinutes(options.AutoNoShowGraceMinutes) <= now)
            .Select(x => x.AppointmentID).Take(BatchSize).ToList();
    }

    private static async Task<bool> AutoNoShowOneAsync(AppDbContext db, NoShowProtectionOptions options,
        int appointmentId, DateTime now, IQueueUpdatePublisher? realtime)
    {
        db.ChangeTracker.Clear();
        var a = await db.Appointments.Include(x => x.Patient).Include(x => x.Payments)
            .FirstOrDefaultAsync(x => x.AppointmentID == appointmentId);
        if (a is null || a.BookingStatusID != Lookup.Confirmed) return false;
        if (StartUtc(a).AddMinutes(options.AutoNoShowGraceMinutes) > now) return false;
        // Unconfirmed unpaid rows belong to the auto-cancel phase (1 point), never upgraded to
        // a 2-point no-show just because that batch has not reached them yet.
        if (a.AttendanceConfirmationDeadlineUtc is { } deadline && deadline <= now &&
            a.AttendanceConfirmedAtUtc is null && !HasCapturedFunds(a))
            return false;
        var audit = new AuditService(db, user: null);
        a.BookingStatusID = Lookup.NoShow;
        a.UpdatedAt = now;
        var publishSessionId = await CancelQueueEntryAsync(db, a.AppointmentID);
        Mapping.History(db, a.AppointmentID, Lookup.NoShow, null, "Auto no-show after grace period");
        await FollowUpReconciler.ReconcileAppointmentAsync(db, a.AppointmentID,
            FollowUpReconciler.NoShowKind, now, audit);
        await RecordStrikeAsync(db, options, a, NoShowStrikeKinds.AutoNoShow, NoShowPoints, now, audit);
        Mapping.Notify(db, a.Patient.OwnerUserID, "سُجّل عدم حضور",
            $"سُجّل عدم حضورك للحجز رقم {a.AppointmentID}.", a.AppointmentID,
            eventKey: $"attendance-auto-noshow:{a.AppointmentID}");
        audit.RecordSystem(AuditActions.AppointmentAutoNoShow, "Appointment",
            a.AppointmentID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["appointmentId"] = a.AppointmentID,
                ["previousStatus"] = "Confirmed",
                ["newStatus"] = "NoShow",
                ["trigger"] = "no_show_protection",
            });
        await db.SaveChangesAsync();
        Publish(realtime, publishSessionId);
        return true;
    }

    private static async Task<int?> CancelQueueEntryAsync(AppDbContext db, int appointmentId)
    {
        var entry = await db.QueueEntries.Include(x => x.SessionQueue)
            .SingleOrDefaultAsync(x => x.AppointmentId == appointmentId &&
                (x.Status == ClinicQueueStates.Waiting || x.Status == ClinicQueueStates.Called ||
                 x.Status == ClinicQueueStates.Skipped));
        if (entry is null) return null;
        entry.Status = ClinicQueueStates.Cancelled;
        entry.Version++;
        entry.SessionQueue.Version++;
        return entry.SessionQueue.DoctorSessionId;
    }

    private static void Publish(IQueueUpdatePublisher? realtime, int? sessionId)
    {
        if (sessionId is not { } id) return;
        try { realtime?.Publish(id); }
        catch { /* post-commit best-effort; clients reconcile via REST snapshots */ }
    }
}

/// <summary>
/// Periodic no-show protection sweep. Respects BackgroundJobs (kill switch, re-read live) and
/// NoShowProtection:Enabled; prompts are in-app notifications only (no email).
/// </summary>
public sealed class NoShowProtectionService(
    IServiceScopeFactory scopes,
    IConfiguration config,
    Microsoft.Extensions.Options.IOptions<NoShowProtectionOptions> options,
    ILogger<NoShowProtectionService> logger,
    TimeProvider? clock = null,
    IQueueUpdatePublisher? realtime = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private DateTime _lastFailureAuditUtc = DateTime.MinValue;
    private string? _lastFailureCode;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (config.GetValue("BackgroundJobs", true) && options.Value.Enabled)
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var result = await NoShowProtection.RunSweepAsync(
                        db, options.Value, _clock, realtime, stoppingToken);
                    if (result.Prompted + result.AutoCancelled + result.AutoNoShows > 0)
                        logger.LogInformation(
                            "No-show protection sweep: prompted {Prompted}, auto-cancelled {AutoCancelled}, auto-no-show {AutoNoShows}",
                            result.Prompted, result.AutoCancelled, result.AutoNoShows);
                    _lastFailureCode = null;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("No-show protection sweep failed ({ExceptionType})", ex.GetType().Name);
                    await RecordFailureAsync(ex);
                }
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(
                    config.GetValue("NoShowProtection:IntervalSeconds", 60), 10, 3600)),
                    _clock, stoppingToken);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RecordFailureAsync(Exception ex)
    {
        var code = HoldExpiryService.SanitizeErrorCode(ex);
        var now = DateTime.UtcNow;
        if (code == _lastFailureCode && now - _lastFailureAuditUtc < TimeSpan.FromMinutes(5)) return;
        _lastFailureCode = code;
        _lastFailureAuditUtc = now;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var audit = new AuditService(db, user: null, logger: logger);
            var entry = audit.RecordSystem(AuditActions.NoShowProtectionFailed, "BackgroundJob",
                "no_show_protection_sweep", AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["job"] = "no_show_protection_sweep", ["errorCode"] = code });
            await audit.TrySaveStandaloneAsync(entry);
        }
        catch (Exception auditEx)
        {
            logger.LogError("Background failure audit write failed for no-show protection ({ExceptionType})",
                auditEx.GetType().Name);
        }
    }
}
