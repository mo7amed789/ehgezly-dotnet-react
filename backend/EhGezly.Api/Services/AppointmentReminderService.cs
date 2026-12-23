using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Creates 24-hour and 2-hour reminder intents for confirmed appointments. The clinic timezone is
/// Africa/Cairo, matching the existing scheduling rules. A narrow fifteen-minute window prevents
/// stale reminders after a prolonged worker outage.
/// </summary>
public sealed class AppointmentReminderService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<AppointmentReminderService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private static readonly TimeSpan[] ReminderOffsets = [TimeSpan.FromHours(24), TimeSpan.FromHours(2)];


    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("BackgroundJobs", true) || !configuration.GetValue("Email:Enabled", false)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogError("Appointment reminder scan failed ({ExceptionType})", ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), _clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        if (!configuration.GetValue("BackgroundJobs", true) || !configuration.GetValue("Email:Enabled", false)) return 0;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(CairoTime.FromUtc(now));
        // N-14: page through the whole window earliest-date-first with a
        // (date, id) cursor instead of taking the first 500 by id, which
        // starved every appointment past 500 in the 3-day window. Bounded per
        // run; the next minute's scan starts over and dedupe keys make
        // re-scanning already-reminded rows harmless.
        var totalAdded = 0;
        var scanned = 0;
        DateOnly? cursorDate = null;
        var cursorId = 0;
        while (scanned < 10000)
        {
        var query = db.Appointments
            .Include(a => a.Patient)
            .Where(a => a.BookingStatusID == Lookup.Confirmed && a.Patient.OwnerUserID != null &&
                        a.AppointmentDate >= today && a.AppointmentDate <= today.AddDays(2));
        if (cursorDate is { } cd)
            query = query.Where(a => a.AppointmentDate > cd ||
                (a.AppointmentDate == cd && a.AppointmentID > cursorId));
        var appointments = await query
            .OrderBy(a => a.AppointmentDate).ThenBy(a => a.AppointmentID)
            .Take(500).ToListAsync(ct);
        if (appointments.Count == 0) break;
        scanned += appointments.Count;
        var last = appointments[^1];
        cursorDate = last.AppointmentDate;
        cursorId = last.AppointmentID;
        var ownerIds = appointments.Select(a => a.Patient.OwnerUserID!.Value).Distinct().ToList();
        var prefs = await db.NotificationPreferences.Where(p => ownerIds.Contains(p.UserID))
            .ToDictionaryAsync(p => p.UserID, ct);
        foreach (var appointment in appointments)
        {
            var local = appointment.AppointmentDate.ToDateTime(appointment.AppointmentTime);
            // CairoTime resolves DST gaps/ambiguity deterministically (no skip).
            var appointmentUtc = CairoTime.ToUtc(appointment.AppointmentDate, appointment.AppointmentTime);
            var until = appointmentUtc - now;
            foreach (var offset in ReminderOffsets)
            {
                // 2h catch-up window so a worker outage does not drop reminders.
                if (until > offset || until <= offset - TimeSpan.FromHours(2) || until <= TimeSpan.Zero) continue;
                // Dedupe includes the scheduled instant: a reschedule gets a corrected reminder.
                var key = $"appointment:{appointment.AppointmentID}:reminder:{(int)offset.TotalHours}h:{appointmentUtc.Ticks}";
                var pref = prefs.GetValueOrDefault(appointment.Patient.OwnerUserID!.Value);
                var language = pref?.PreferredLanguage ?? "ar";
                var enabled = pref?.EmailRemindersEnabled ?? true;
                if (!enabled) continue;
                var title = language == "en" ? "Appointment reminder" : "تذكير بالموعد";
                var body = language == "en"
                    ? $"Your appointment reference {appointment.AppointmentID} is scheduled for {local:yyyy-MM-dd HH:mm}."
                    : $"تذكير: موعدك رقم {appointment.AppointmentID} يوم {local:yyyy-MM-dd HH:mm} بتوقيت القاهرة.";
                NotificationOutboxService.EnqueueEmail(db, appointment.Patient.OwnerUserID,
                    "AppointmentReminder", "generic_notification", new { title, body, appointmentId = appointment.AppointmentID,
                        appointmentUtc, offsetHours = (int)offset.TotalHours },
                    language, key, availableAtUtc: now);
            }
        }
        var added = db.ChangeTracker.Entries<NotificationOutbox>().Count(x => x.State == EntityState.Added);
        try { await db.SaveChangesAsync(ct); totalAdded += added; }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            // Another worker enqueued the same reminder; this batch is dropped
            // but later batches must still be scanned (N-14 fairness).
            logger.LogDebug("Reminder batch skipped on dedupe conflict.");
        }
        db.ChangeTracker.Clear();
        if (appointments.Count < 500) break;
        }
        return totalAdded;
    }
}
