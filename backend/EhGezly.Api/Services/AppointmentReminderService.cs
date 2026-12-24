using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Creates 24-hour and 2-hour in-app reminder notifications for confirmed
/// appointments (this product sends no email; reminders are internal only).
/// The clinic timezone is Africa/Cairo, matching the existing scheduling
/// rules. A narrow catch-up window prevents stale reminders after a
/// prolonged worker outage, and an identical existing notification for the
/// same appointment/offset is the dedupe guard (the offset is part of the
/// body text, so a reschedule produces a corrected reminder).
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
        if (!configuration.GetValue("BackgroundJobs", true)) return;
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
        if (!configuration.GetValue("BackgroundJobs", true)) return 0;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(CairoTime.FromUtc(now));
        // Page through the whole window earliest-date-first with a (date, id)
        // cursor instead of taking the first 500 by id, which starved every
        // appointment past 500 in the 3-day window. Bounded per run; the next
        // minute's scan starts over and the dedupe check makes re-scanning
        // already-reminded rows harmless.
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
            var languages = await db.NotificationPreferences.Where(p => ownerIds.Contains(p.UserID))
                .ToDictionaryAsync(p => p.UserID, p => p.PreferredLanguage, ct);
            var appointmentIds = appointments.Select(a => a.AppointmentID).ToList();
            var existing = (await db.Notifications.AsNoTracking()
                .Where(n => n.RelatedAppointmentID != null && appointmentIds.Contains(n.RelatedAppointmentID.Value))
                .Select(n => new { n.UserID, n.RelatedAppointmentID, n.Title, n.Body })
                .ToListAsync(ct))
                .Select(n => (n.UserID, n.RelatedAppointmentID, n.Title, n.Body)).ToHashSet();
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
                    var ownerId = appointment.Patient.OwnerUserID!.Value;
                    var language = languages.GetValueOrDefault(ownerId) ?? "ar";
                    var hours = (int)offset.TotalHours;
                    var title = language == "en" ? "Appointment reminder" : "تذكير بالموعد";
                    var body = language == "en"
                        ? $"Your appointment reference {appointment.AppointmentID} is scheduled for {local:yyyy-MM-dd HH:mm} ({hours}h reminder)."
                        : $"تذكير: موعدك رقم {appointment.AppointmentID} يوم {local:yyyy-MM-dd HH:mm} بتوقيت القاهرة (قبل الموعد بـ{hours} ساعة).";
                    if (!existing.Add((ownerId, appointment.AppointmentID, title, body))) continue;
                    db.Notifications.Add(new Notification
                    {
                        UserID = ownerId, Title = title, Body = body,
                        RelatedAppointmentID = appointment.AppointmentID
                    });
                    totalAdded++;
                }
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            if (appointments.Count < 500) break;
        }
        return totalAdded;
    }
}
