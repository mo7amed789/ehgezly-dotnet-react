using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>Notifications are in-app only: there is no email/outbox anymore.</summary>
public class Round4NotificationTests
{
    [Fact]
    public async Task Notify_CreatesInAppNotificationOnly()
    {
        using var t = new TestDb();
        Mapping.Notify(t.Db, PatientUserId, "Booking", "Booking reference 123");
        await t.Db.SaveChangesAsync();
        var item = Assert.Single(await t.Db.Notifications.ToListAsync());
        Assert.Equal(PatientUserId, item.UserID);
        Assert.Contains("Booking reference 123", item.Body);
    }

    [Fact]
    public async Task Notification_RollsBackWithBusinessTransaction()
    {
        using var t = new TestDb();
        await using (var tx = await t.Db.Database.BeginTransactionAsync())
        {
            Mapping.Notify(t.Db, PatientUserId, "Booking", "Temporary");
            await t.Db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        t.Db.ChangeTracker.Clear();
        Assert.Empty(await t.Db.Notifications.ToListAsync());
    }

    [Fact]
    public async Task NotificationOwnershipAndCursorPagination_AreScopedAndStable()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        for (var i = 0; i < 3; i++) db.Notifications.Add(new Notification { UserID = PatientUserId, Title = "Synthetic", Body = "Synthetic" });
        var foreign = new Notification { UserID = AdminUserId, Title = "Synthetic", Body = "Synthetic" };
        db.Notifications.Add(foreign);
        await db.SaveChangesAsync();
        var portal = As(new EhGezly.Api.Controllers.PortalController(db), PatientUserId, "Patient");
        var first = await Result(await portal.Notifications(2));
        Assert.Equal(2, first.Body!.Value.GetArrayLength());
        var cursor = first.Body.Value[1].GetProperty("id").GetInt32();
        var next = await Result(await portal.Notifications(2, cursor));
        Assert.Equal(1, next.Body!.Value.GetArrayLength());
        Assert.Equal(400, (await Result(await portal.Notifications(0))).Status);
        Assert.Equal(404, (await Result(await portal.ReadOne(foreign.NotificationID))).Status);
        await portal.ReadAll();
        Assert.False(foreign.IsRead);
        Assert.Equal(0, (await Result(await portal.UnreadCount())).Body!.Value.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task AppointmentReminder_CreatesInAppNotificationOncePerOffset()
    {
        using var file = new FileTestDb();
        var now = DateTime.UtcNow;
        // Confirmed appointment ~23h ahead (inside the 24h reminder window).
        var local = CairoTime.FromUtc(now.AddHours(23));
        int appointmentId;
        await using (var db = file.NewContext())
        {
            var session = await db.DoctorSessions.FirstAsync();
            var appointment = new Appointment
            {
                DoctorID = session.DoctorID, ClinicID = session.ClinicID,
                PatientID = PatientSelfId, BookedByUserID = PatientUserId,
                BookingStatusID = Lookup.Confirmed,
                AppointmentDate = DateOnly.FromDateTime(local),
                AppointmentTime = TimeOnly.FromDateTime(local),
                DurationMinutes = 30, ConsultationPrice = 100, SessionID = session.SessionID
            };
            db.Appointments.Add(appointment);
            await db.SaveChangesAsync();
            appointmentId = appointment.AppointmentID;
        }
        var services = new ServiceCollection()
            .AddDbContext<EhGezly.Api.Data.AppDbContext>(o => o.UseSqlite($"Data Source={file.Path}"))
            .BuildServiceProvider();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["BackgroundJobs"] = "true" }).Build();
        var reminders = new AppointmentReminderService(
            services.GetRequiredService<IServiceScopeFactory>(), config,
            NullLogger<AppointmentReminderService>.Instance,
            new TestUtcClock(new DateTimeOffset(now, TimeSpan.Zero)));
        await reminders.RunOnceAsync();
        await reminders.RunOnceAsync(); // deduped, no second copy
        await using var check = file.NewContext();
        var reminder = Assert.Single(await check.Notifications
            .Where(n => n.RelatedAppointmentID == appointmentId).ToListAsync());
        Assert.Equal(PatientUserId, reminder.UserID);
    }
}
