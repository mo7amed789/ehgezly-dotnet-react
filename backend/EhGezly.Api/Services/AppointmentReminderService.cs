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
    private static TimeZoneInfo CairoZone => LoadCairoZone();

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
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, CairoZone));
        var appointments = await db.Appointments
            .Include(a => a.Patient)
            .Where(a => a.BookingStatusID == Lookup.Confirmed && a.Patient.OwnerUserID != null &&
                        a.AppointmentDate >= today && a.AppointmentDate <= today.AddDays(2))
            .OrderBy(a => a.AppointmentID).ToListAsync(ct);
        foreach (var appointment in appointments)
        {
            var local = appointment.AppointmentDate.ToDateTime(appointment.AppointmentTime);
            if (CairoZone.IsInvalidTime(local) || CairoZone.IsAmbiguousTime(local)) continue;
            var appointmentUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), CairoZone);
            var until = appointmentUtc - now;
            foreach (var offset in ReminderOffsets)
            {
                if (until > offset || until <= offset - TimeSpan.FromMinutes(15)) continue;
                var key = $"appointment:{appointment.AppointmentID}:reminder:{(int)offset.TotalHours}h";
                var language = await db.NotificationPreferences.Where(p => p.UserID == appointment.Patient.OwnerUserID)
                    .Select(p => p.PreferredLanguage).FirstOrDefaultAsync(ct) ?? "ar";
                var enabled = await db.NotificationPreferences.Where(p => p.UserID == appointment.Patient.OwnerUserID)
                    .Select(p => (bool?)p.EmailRemindersEnabled).FirstOrDefaultAsync(ct) ?? true;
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
        await db.SaveChangesAsync(ct);
        return added;
    }

    private static TimeZoneInfo LoadCairoZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"); }
        catch
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Egypt Standard Time");
        }
    }
}
