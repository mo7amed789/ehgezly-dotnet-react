using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace EhGezly.Tests;

public sealed class Round41ReliabilityTests
{
    [Fact]
    public async Task ActivationBoundary_HoldsHistoricalPendingAndProcessingRows()
    {
        using var file = new FileTestDb();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var store = new CaptureEmailStore();
        await AddIntent(file, "Booking", "generic_notification", clock.UtcDateTime);
        await using (var db = file.NewContext())
        {
            var row = await db.NotificationOutbox.SingleAsync();
            row.CreatedAtUtc = clock.UtcDateTime.AddDays(-1);
            await db.SaveChangesAsync();
        }
        using var harness = new WorkerHarness(file, new EmailOptions { Enabled = true, ActivationUtc = clock.UtcDateTime }, new CaptureEmailSender(store), clock);
        Assert.Equal(0, await harness.Worker.RunOnceAsync());
        await using (var db = file.NewContext())
        {
            var row = await db.NotificationOutbox.SingleAsync();
            row.Status = "Processing";
            row.LeaseId = "abandoned";
            row.LeaseExpiresAtUtc = clock.UtcDateTime.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await harness.Worker.RunOnceAsync());
        Assert.Empty(store.Messages);
    }

    [Fact]
    public async Task BlockedDelivery_AllowsDatabaseWrites_AndCancellationReleasesClaim()
    {
        using var file = new FileTestDb();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await AddIntent(file, "Booking", "generic_notification");
        using var harness = new WorkerHarness(file, new EmailOptions { Enabled = true, BatchSize = 1 },
            new BlockingSender(entered, release, new CaptureEmailStore()));
        using var cancel = new CancellationTokenSource();
        var run = harness.Worker.RunOnceAsync(cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await using var db = file.NewContext();
            Assert.Equal("Processing", (await db.NotificationOutbox.SingleAsync()).Status);
            db.NotificationPreferences.Add(new NotificationPreference { UserID = TestKit.PatientUserId });
            await db.SaveChangesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { cancel.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        await using var verify = file.NewContext();
        var row = await verify.NotificationOutbox.SingleAsync();
        Assert.Equal("Pending", row.Status);
        Assert.Null(row.LeaseId);
    }

    [Fact]
    public async Task NotificationOwnershipAndCursorPagination_AreScopedAndStable()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        for (var i = 0; i < 3; i++) db.Notifications.Add(new Notification { UserID = TestKit.PatientUserId, Title = "Synthetic", Body = "Synthetic" });
        var foreign = new Notification { UserID = TestKit.AdminUserId, Title = "Synthetic", Body = "Synthetic" };
        db.Notifications.Add(foreign);
        await db.SaveChangesAsync();
        var portal = TestKit.As(new EhGezly.Api.Controllers.PortalController(db), TestKit.PatientUserId, "Patient");
        var first = await TestKit.Result(await portal.Notifications(2));
        Assert.Equal(2, first.Body!.Value.GetArrayLength());
        var cursor = first.Body.Value[1].GetProperty("id").GetInt32();
        var next = await TestKit.Result(await portal.Notifications(2, cursor));
        Assert.Equal(1, next.Body!.Value.GetArrayLength());
        Assert.Equal(400, (await TestKit.Result(await portal.Notifications(0))).Status);
        Assert.Equal(404, (await TestKit.Result(await portal.ReadOne(foreign.NotificationID))).Status);
        await portal.ReadAll();
        Assert.False(foreign.IsRead);
        Assert.Equal(0, (await TestKit.Result(await portal.UnreadCount())).Body!.Value.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task HostedWorker_DeliversOnceAndStopsCleanly()
    {
        using var file = new FileTestDb();
        var store = new CaptureEmailStore();
        await AddIntent(file, "Booking", "generic_notification");
        using var harness = new WorkerHarness(file, new EmailOptions
        {
            Enabled = true, BatchSize = 1, PollIntervalSeconds = 1, LeaseSeconds = 10
        }, new CaptureEmailSender(store));

        await harness.Worker.StartAsync(CancellationToken.None);
        await Eventually(() => store.Messages.Count == 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await harness.Worker.StopAsync(timeout.Token);

        await using var db = file.NewContext();
        var row = await db.NotificationOutbox.SingleAsync();
        Assert.Equal("Sent", row.Status);
        Assert.NotNull(row.SentAtUtc);
        Assert.Null(row.LeaseId);
        Assert.Single(store.Messages);
        await harness.Worker.RunOnceAsync();
        Assert.Single(store.Messages);
    }

    [Fact]
    public async Task DisabledConfiguration_DoesNotRunWorker()
    {
        using var file = new FileTestDb();
        var store = new CaptureEmailStore();
        await AddIntent(file, "Booking", "generic_notification");
        using var harness = new WorkerHarness(file, new EmailOptions { Enabled = false }, new CaptureEmailSender(store));

        Assert.Equal(0, await harness.Worker.RunOnceAsync());
        await using var db = file.NewContext();
        Assert.Equal("Pending", (await db.NotificationOutbox.SingleAsync()).Status);
        Assert.Empty(store.Messages);
    }

    [Fact]
    public async Task TransientFailuresRetryWithDelayThenSend()
    {
        using var file = new FileTestDb();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var store = new CaptureEmailStore();
        var sender = new SequenceSender(store,
            new EmailSendResult(false, "provider_secret_should_not_persist"), new EmailSendResult(true));
        await AddIntent(file, "Booking", "generic_notification", clock.UtcDateTime);
        using var harness = new WorkerHarness(file, new EmailOptions { Enabled = true, BatchSize = 1 }, sender, clock);

        await harness.Worker.RunOnceAsync();
        await using (var db = file.NewContext())
        {
            var row = await db.NotificationOutbox.SingleAsync();
            Assert.Equal("Pending", row.Status);
            Assert.Equal(1, row.AttemptCount);
            Assert.Equal("provider_failure", row.LastErrorCode);
            Assert.True(row.AvailableAtUtc > clock.UtcDateTime);
            Assert.DoesNotContain("secret", row.LastErrorCode!, StringComparison.OrdinalIgnoreCase);
            // Backoff has jitter since Round 8: 60s base x 0.8-1.2 = 48-72s.
            Assert.InRange(row.AvailableAtUtc, clock.UtcDateTime.AddSeconds(48), clock.UtcDateTime.AddSeconds(72));
        }
        Assert.Equal(0, await harness.Worker.RunOnceAsync());
        clock.Advance(TimeSpan.FromSeconds(47));
        Assert.Equal(0, await harness.Worker.RunOnceAsync());
        clock.Advance(TimeSpan.FromSeconds(26));
        await harness.Worker.RunOnceAsync();
        await using var verify = file.NewContext();
        Assert.Equal("Sent", (await verify.NotificationOutbox.SingleAsync()).Status);
        Assert.Equal(2, sender.Attempts);
        Assert.Single(store.Messages);
    }

    [Fact]
    public async Task PermanentFailure_DeadLettersWithoutRetry()
    {
        using var file = new FileTestDb();
        var sender = new SequenceSender(new CaptureEmailStore(), new EmailSendResult(false, "smtp_address_invalid"));
        await AddIntent(file, "Booking", "generic_notification");
        using var harness = new WorkerHarness(file, new EmailOptions { Enabled = true, BatchSize = 1 }, sender);

        await harness.Worker.RunOnceAsync();
        await using var db = file.NewContext();
        var row = await db.NotificationOutbox.SingleAsync();
        Assert.Equal("DeadLetter", row.Status);
        Assert.Equal("smtp_address_invalid", row.LastErrorCode);
        Assert.Equal(1, sender.Attempts);
    }

    [Fact]
    public async Task MaximumAttempts_DeadLettersAndLeavesOtherMessagesMoving()
    {
        using var file = new FileTestDb();
        var sender = new SequenceSender(new CaptureEmailStore(),
            new EmailSendResult(false, "provider_failure"), new EmailSendResult(false, "provider_failure"),
            new EmailSendResult(false, "provider_failure"), new EmailSendResult(true));
        await AddIntent(file, "Booking", "generic_notification");
        using var harness = new WorkerHarness(file, new EmailOptions { Enabled = true, BatchSize = 1, MaxAttempts = 3 }, sender);

        for (var i = 0; i < 3; i++)
        {
            await harness.Worker.RunOnceAsync();
            await using var db = file.NewContext();
            var pending = await db.NotificationOutbox.Where(x => x.Status == "Pending").ToListAsync();
            foreach (var row in pending) row.AvailableAtUtc = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        await using (var db = file.NewContext())
            Assert.Contains(await db.NotificationOutbox.ToListAsync(), x => x.Status == "DeadLetter");
        await AddIntent(file, "Booking", "generic_notification", DateTime.UtcNow.AddSeconds(-1), "second");
        await harness.Worker.RunOnceAsync();
        await using var verify = file.NewContext();
        Assert.Contains(await verify.NotificationOutbox.ToListAsync(), x => x.Status == "Sent");
    }

    [Fact]
    public async Task ConcurrentWorkers_ClaimOneIntentOnlyOnce()
    {
        using var file = new FileTestDb();
        var store = new CaptureEmailStore();
        await AddIntent(file, "Booking", "generic_notification");
        using var first = new WorkerHarness(file, new EmailOptions { Enabled = true, BatchSize = 1 }, new CaptureEmailSender(store));
        using var second = new WorkerHarness(file, new EmailOptions { Enabled = true, BatchSize = 1 }, new CaptureEmailSender(store));

        await Task.WhenAll(first.Worker.RunOnceAsync(), second.Worker.RunOnceAsync());
        Assert.Single(store.Messages);
        await using var db = file.NewContext();
        Assert.Equal("Sent", (await db.NotificationOutbox.SingleAsync()).Status);
    }

    [Fact]
    public async Task ExpiredLeaseRecovery_RejectsStaleWorkerCompletion()
    {
        using var file = new FileTestDb();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleSender = new BlockingSender(entered, release, new CaptureEmailStore());
        var currentStore = new CaptureEmailStore();
        await AddIntent(file, "Booking", "generic_notification", clock.UtcDateTime);
        using var stale = new WorkerHarness(file, new EmailOptions { Enabled = true, BatchSize = 1, LeaseSeconds = 10 }, staleSender, clock);
        using var current = new WorkerHarness(file, new EmailOptions { Enabled = true, BatchSize = 1, LeaseSeconds = 10 }, new CaptureEmailSender(currentStore), clock);

        var staleRun = stale.Worker.RunOnceAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await using (var db = file.NewContext())
        {
            var row = await db.NotificationOutbox.SingleAsync();
            row.LeaseExpiresAtUtc = clock.UtcDateTime.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        await current.Worker.RunOnceAsync();
        release.SetResult();
        await staleRun;

        await using var verify = file.NewContext();
        var final = await verify.NotificationOutbox.SingleAsync();
        Assert.Equal("Sent", final.Status);
        Assert.Single(currentStore.Messages);
    }

    [Fact]
    public async Task Restart_PreservesPendingAndDoesNotReplaySent()
    {
        using var file = new FileTestDb();
        var store = new CaptureEmailStore();
        await AddIntent(file, "Booking", "generic_notification");
        using (var first = new WorkerHarness(file, new EmailOptions { Enabled = true }, new CaptureEmailSender(store)))
            await first.Worker.RunOnceAsync();
        using (var second = new WorkerHarness(file, new EmailOptions { Enabled = true }, new CaptureEmailSender(store)))
            await second.Worker.RunOnceAsync();
        Assert.Single(store.Messages);
        await using var db = file.NewContext();
        Assert.Equal("Sent", (await db.NotificationOutbox.SingleAsync()).Status);
    }

    [Fact]
    public async Task PasswordResetCaptureEmail_ChangesPasswordAndIsSingleUse()
    {
        using var file = new FileTestDb();
        var store = new CaptureEmailStore();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var options = new EmailOptions { Enabled = true, PublicBaseUrl = "https://reset.example.test" };
        var user = (await file.NewContext().Users.SingleAsync(x => x.UserID == TestKit.PatientUserId));
        var issued = PasswordResetService.NormalizeIssuedAtUtc(clock.UtcDateTime);
        user.PasswordResetIssuedAtUtc = issued;
        await using (var db = file.NewContext())
        {
            var target = await db.Users.SingleAsync(x => x.UserID == TestKit.PatientUserId);
            target.PasswordResetIssuedAtUtc = issued;
            NotificationOutboxService.EnqueueEmail(db, target.UserID, "PasswordResetRequested", "password_reset",
                new { userId = target.UserID, issuedAtUtc = issued, expiresAtUtc = issued.AddMinutes(30) }, "en",
                $"password-reset:{target.UserID}:{issued.Ticks}", issued);
            await db.SaveChangesAsync();
            var persisted = await db.Users.Where(x => x.UserID == target.UserID).Select(x => x.PasswordResetIssuedAtUtc).SingleAsync();
            Assert.True(persisted.HasValue && persisted.Value.Ticks == issued.Ticks,
                $"issued={issued.Ticks} persisted={(persisted?.Ticks.ToString() ?? "null")}");
            var payload = await db.NotificationOutbox.Select(x => x.PayloadJson).SingleAsync();
            using var parsed = System.Text.Json.JsonDocument.Parse(payload);
            var parsedIssued = parsed.RootElement.GetProperty("issuedAtUtc").GetDateTime();
            Assert.Equal(issued.Ticks, parsedIssued.Ticks);
        }
        await using (var renderDb = file.NewContext())
        {
            var item = await renderDb.NotificationOutbox.SingleAsync();
            var loadedIssued = await renderDb.Users.Where(x => x.UserID == TestKit.PatientUserId)
                .Select(x => x.PasswordResetIssuedAtUtc).SingleAsync();
            using var payloadDoc = System.Text.Json.JsonDocument.Parse(item.PayloadJson);
            var payloadIssued = payloadDoc.RootElement.GetProperty("issuedAtUtc").GetDateTime();
            Assert.True(loadedIssued.HasValue &&
                PasswordResetService.NormalizeIssuedAtUtc(loadedIssued.Value) == PasswordResetService.NormalizeIssuedAtUtc(payloadIssued),
                $"loaded={loadedIssued?.Ticks} payload={payloadIssued.Ticks} loadedKind={loadedIssued?.Kind} payloadKind={payloadIssued.Kind}");
            var rendered = await EmailTemplateRenderer.RenderAsync(renderDb, item,
                new PasswordResetService(TestKit.Config(), clock), options, CancellationToken.None, clock);
            Assert.True(rendered.Message is not null, $"render error={rendered.ErrorCode} payload={item.PayloadJson}");
        }
        using var harness = new WorkerHarness(file, options, new CaptureEmailSender(store), clock);
        await harness.Worker.RunOnceAsync();
        await using (var state = file.NewContext())
        {
            var row = await state.NotificationOutbox.SingleAsync();
            Assert.True(store.Messages.Count == 1, $"delivery status={row.Status} error={row.LastErrorCode} attempts={row.AttemptCount}");
        }
        var message = Assert.Single(store.Messages);
        Assert.Contains("https://reset.example.test/reset-password#token=", message.TextBody, StringComparison.Ordinal);
        var token = Regex.Match(message.TextBody, @"https://reset\.example\.test/reset-password#token=(\S+)").Groups[1].Value;
        Assert.NotEmpty(token);

        await using var resetDb = file.NewContext();
        var tokenCheck = await new PasswordResetService(TestKit.Config(), clock).ValidateAsync(resetDb, token);
        Assert.True(tokenCheck.User is not null, $"parts={token.Split('.').Length} lengths={string.Join(',', token.Split('.').Select(x => x.Length))} error={tokenCheck.Error}");
        var auth = TestKit.Auth(resetDb);
        var first = await TestKit.Result(await auth.ResetPassword(new ResetPasswordDto { Token = token, NewPassword = "NewPassword!123" }));
        Assert.True(first.Status == 200, first.Body?.ToString());
        var second = await TestKit.Result(await auth.ResetPassword(new ResetPasswordDto { Token = token, NewPassword = "AnotherPassword!123" }));
        Assert.Equal(400, second.Status);
        Assert.Equal("Sent", (await resetDb.NotificationOutbox.SingleAsync()).Status);
    }

    [Fact]
    public async Task ReminderBecomesSuppressedAfterCancellationOrOptOut()
    {
        using var file = new FileTestDb();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var store = new CaptureEmailStore();
        int appointmentId;
        await using (var db = file.NewContext())
        {
            var patient = await db.Patients.FirstAsync();
            patient.OwnerUserID = TestKit.PatientUserId;
            var session = await db.DoctorSessions.FirstAsync();
            var appointment = new Appointment
            {
                DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = patient.PatientID,
                BookedByUserID = TestKit.PatientUserId, BookingStatusID = Lookup.Confirmed,
                AppointmentDate = session.SessionDate, AppointmentTime = session.StartTime,
                DurationMinutes = 30, ConsultationPrice = 100, SessionID = session.SessionID
            };
            db.Appointments.Add(appointment);
            await db.SaveChangesAsync();
            appointmentId = appointment.AppointmentID;
            db.NotificationOutbox.Add(new NotificationOutbox
            {
                RecipientUserID = TestKit.PatientUserId, EventType = "AppointmentReminder", TemplateKey = "generic_notification",
                Language = "en", PayloadJson = $"{{\"title\":\"Reminder\",\"body\":\"Appointment\",\"appointmentId\":{appointmentId}}}",
                AvailableAtUtc = clock.UtcDateTime
            });
            await db.SaveChangesAsync();
            appointment.BookingStatusID = Lookup.Cancelled;
            db.NotificationPreferences.Add(new NotificationPreference { UserID = TestKit.PatientUserId, EmailRemindersEnabled = false });
            await db.SaveChangesAsync();
        }
        using var harness = new WorkerHarness(file, new EmailOptions { Enabled = true }, new CaptureEmailSender(store), clock);
        await harness.Worker.RunOnceAsync();
        await using var verify = file.NewContext();
        var row = await verify.NotificationOutbox.SingleAsync();
        Assert.Equal("Suppressed", row.Status);
        Assert.Equal("reminder_not_eligible", row.LastErrorCode);
        Assert.Empty(store.Messages);
    }

    private static async Task AddIntent(FileTestDb file, string eventType, string template, DateTime? available = null, string? key = null)
    {
        await using var db = file.NewContext();
        db.NotificationOutbox.Add(new NotificationOutbox
        {
            RecipientUserID = TestKit.PatientUserId, EventType = eventType, TemplateKey = template, Language = "en",
            PayloadJson = "{\"title\":\"Test\",\"body\":\"Body\"}", AvailableAtUtc = available ?? DateTime.UtcNow,
            DeduplicationKey = key
        });
        await db.SaveChangesAsync();
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 60; i++)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        Assert.True(condition(), "condition was not reached");
    }

    private sealed class WorkerHarness : IDisposable
    {
        private readonly ServiceProvider _provider;
        public NotificationDeliveryService Worker => _provider.GetRequiredService<NotificationDeliveryService>();

        public WorkerHarness(FileTestDb file, EmailOptions options, IEmailSender sender, TimeProvider? clock = null)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BackgroundJobs"] = "true", ["Email:Enabled"] = options.Enabled.ToString(),
                ["Email:Provider"] = "Capture", ["Email:PublicBaseUrl"] = options.PublicBaseUrl,
                ["Email:BatchSize"] = options.BatchSize.ToString(), ["Email:PollIntervalSeconds"] = options.PollIntervalSeconds.ToString(),
                ["Email:LeaseSeconds"] = options.LeaseSeconds.ToString(), ["Email:MaxAttempts"] = options.MaxAttempts.ToString()
                , ["Jwt:Key"] = "test-only-signing-key-for-ehg ezly-unit-tests-0123456789-abcdefghijklmnopqrstuvwxyz"
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
            services.AddSingleton<IConfiguration>(config);
            services.AddSingleton<IOptions<EmailOptions>>(Options.Create(options));
            services.AddSingleton(clock ?? TimeProvider.System);
            services.AddSingleton<PasswordResetService>();
            services.AddSingleton(sender);
            services.AddSingleton<IEmailSender>(sender);
            services.AddScoped<AppDbContext>(_ => new AppDbContext(file.Options));
            services.AddSingleton<NotificationDeliveryService>();
            _provider = services.BuildServiceProvider();
        }

        public void Dispose() => _provider.Dispose();
    }

    private sealed class ManualClock(DateTimeOffset current) : TimeProvider
    {
        private DateTimeOffset _current = current;
        public override DateTimeOffset GetUtcNow() => _current;
        public DateTime UtcDateTime => _current.UtcDateTime;
        public void Advance(TimeSpan amount) => _current = _current.Add(amount);
    }

    private sealed class SequenceSender(CaptureEmailStore store, params EmailSendResult[] results) : IEmailSender
    {
        private int _index;
        public int Attempts => _index;
        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var index = Interlocked.Increment(ref _index) - 1;
            var result = index < results.Length ? results[index] : new EmailSendResult(true);
            if (result.Sent) store.Add(message);
            return Task.FromResult(result);
        }
    }

    private sealed class BlockingSender(
        TaskCompletionSource entered, TaskCompletionSource release, CaptureEmailStore store) : IEmailSender
    {
        public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            entered.SetResult();
            await release.Task.WaitAsync(cancellationToken);
            store.Add(message);
            return new EmailSendResult(true);
        }
    }
}
