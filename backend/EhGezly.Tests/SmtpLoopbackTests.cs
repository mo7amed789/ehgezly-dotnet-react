using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace EhGezly.Tests;

/// <summary>
/// Wire-level SMTP tests against an ephemeral loopback-only test server. They exercise the real
/// SmtpEmailSender through NotificationDeliveryService and the transactional outbox. No external
/// provider or real message is ever contacted.
/// </summary>
public sealed class SmtpLoopbackTests
{
    private const string SmtpPassword = "loopback-Smtp-Secret-9!";
    private const string ClinicalMarker = "STAGE1-CLINICAL-MARKER-لا-يرسل-بالبريد";

    [Fact]
    public async Task SenderSpeaksSmtpAndSubmitsMultipartMessageToLoopbackSink()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            var transcript = new StringBuilder();
            await writer.WriteLineAsync("220 loopback.test ready");
            var inData = false;
            while (true)
            {
                var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                if (line is null) break;
                transcript.AppendLine(line);
                if (inData)
                {
                    if (line == ".") { inData = false; await writer.WriteLineAsync("250 queued locally"); }
                    continue;
                }
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("250 loopback.test");
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("250 sender ok");
                else if (line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("250 recipient ok");
                else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase)) { inData = true; await writer.WriteLineAsync("354 end with dot"); }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase)) { await writer.WriteLineAsync("221 bye"); break; }
                else await writer.WriteLineAsync("250 ok");
            }
            return transcript.ToString();
        });

        try
        {
            var options = Options.Create(new EmailOptions
            {
                FromAddress = "no-reply@example.test", FromName = "EhGezly Test",
                SmtpHost = "127.0.0.1", SmtpPort = port, SmtpUsername = "synthetic-user",
                SmtpPassword = "synthetic-password", UseTls = false, TimeoutSeconds = 5
            });
            var sender = new SmtpEmailSender(options, NullLogger<SmtpEmailSender>.Instance);
            var result = await sender.SendAsync(new EmailMessage("patient@example.test", "Loopback subject",
                "<p>synthetic html</p>", "synthetic text body"), CancellationToken.None);
            Assert.True(result.Sent);
            var transcript = await server.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Contains("EHLO", transcript, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("MAIL FROM:<no-reply@example.test>", transcript, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("RCPT TO:<patient@example.test>", transcript, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Subject: Loopback subject", transcript);
            Assert.Contains("multipart/alternative", transcript, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("synthetic-password", transcript);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task OutboxThroughRealSmtp_DeliversArabicAndEnglishHtmlAndText_WithTrustedResetUrl_AndSanitizedLogs()
    {
        using var file = new FileTestDb();
        await using var server = new LoopbackSmtpServer("accept");
        var issued = DateTime.UtcNow;
        await using (var db = file.NewContext())
        {
            var user = await db.Users.SingleAsync(u => u.UserID == TestKit.PatientUserId);
            user.PasswordResetIssuedAtUtc = issued;
            await db.SaveChangesAsync();

            NotificationOutboxService.EnqueueEmail(db, TestKit.PatientUserId, "PasswordResetRequested", "password_reset",
                new { resetTokenRequested = true, issuedAtUtc = issued }, language: "ar", deduplicationKey: "stage1-reset-ar");
            NotificationOutboxService.EnqueueEmail(db, TestKit.PatientUserId, "PasswordResetRequested", "password_reset",
                new { resetTokenRequested = true, issuedAtUtc = issued }, language: "en", deduplicationKey: "stage1-reset-en");
            NotificationOutboxService.EnqueueEmail(db, TestKit.PatientUserId, "AppointmentBooked", "generic_notification",
                new { title = "Appointment confirmed", body = "Your cash appointment is confirmed.", appointmentId = 1 },
                language: "en", deduplicationKey: "stage1-book-en");
            NotificationOutboxService.EnqueueEmail(db, TestKit.PatientUserId, "AppointmentBooked", "generic_notification",
                new { title = "تم تأكيد الموعد", body = "تم تأكيد موعدك بالدفع النقدي." },
                language: "ar", deduplicationKey: "stage1-book-ar");
            await db.SaveChangesAsync();
        }

        var logs = new CapturingLogProvider();
        var options = new EmailOptions
        {
            Enabled = true, Provider = "Smtp", FromAddress = "no-reply@example.test", FromName = "EhGezly",
            PublicBaseUrl = "https://app.example.test", SmtpHost = "127.0.0.1", SmtpPort = server.Port,
            SmtpUsername = "loopback-user", SmtpPassword = SmtpPassword, UseTls = false,
            TimeoutSeconds = 5, BatchSize = 10
        };
        var sender = new SmtpEmailSender(Options.Create(options), new CapturingLogger<SmtpEmailSender>(logs));
        using (var harness = new OutboxHarness(file, options, sender, logs))
        {
            Assert.Equal(4, await harness.Worker.RunOnceAsync());
        }

        Assert.Equal(4, server.Messages.Count);
        await using (var db = file.NewContext())
        {
            var rows = await db.NotificationOutbox.AsNoTracking().ToListAsync();
            Assert.Equal(4, rows.Count);
            Assert.All(rows, r => Assert.Equal("Sent", r.Status));
            Assert.All(rows, r => Assert.DoesNotContain(ClinicalMarker, r.PayloadJson, StringComparison.Ordinal));
            Assert.All(rows, r => Assert.DoesNotContain("https://app.example.test/reset-password?token=", r.PayloadJson, StringComparison.OrdinalIgnoreCase));
            Assert.All(rows, r => Assert.DoesNotContain("reset-password?token=", r.PayloadJson, StringComparison.OrdinalIgnoreCase));
        }

        var decoded = server.Messages.Select(DecodeMime).ToList();
        foreach (var raw in server.Messages)
        {
            Assert.Contains("multipart/alternative", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(SmtpPassword, raw, StringComparison.Ordinal);
        }
        foreach (var body in decoded)
        {
            Assert.DoesNotContain(SmtpPassword, body, StringComparison.Ordinal);
            Assert.DoesNotContain(ClinicalMarker, body, StringComparison.Ordinal);
        }

        var arReset = decoded.Single(b => b.Contains("إعادة تعيين كلمة المرور", StringComparison.Ordinal) && b.Contains("dir=\"rtl\"", StringComparison.Ordinal));
        Assert.Contains("lang=\"ar\"", arReset, StringComparison.Ordinal);
        Assert.Contains("https://app.example.test/reset-password?token=", arReset, StringComparison.Ordinal);
        Assert.Contains("تنتهي صلاحيته خلال 30 دقيقة", arReset, StringComparison.Ordinal);
        Assert.Contains("مرحباً", arReset, StringComparison.Ordinal);

        var enReset = decoded.Single(b => b.Contains("Use this link to reset your password", StringComparison.Ordinal));
        Assert.Contains("dir=\"ltr\"", enReset, StringComparison.Ordinal);
        Assert.Contains("lang=\"en\"", enReset, StringComparison.Ordinal);
        Assert.Contains("https://app.example.test/reset-password?token=", enReset, StringComparison.Ordinal);

        Assert.Contains(decoded, b => b.Contains("Appointment confirmed", StringComparison.Ordinal) && b.Contains("Your cash appointment is confirmed.", StringComparison.Ordinal));
        Assert.Contains(decoded, b => b.Contains("تم تأكيد الموعد", StringComparison.Ordinal) && b.Contains("dir=\"rtl\"", StringComparison.Ordinal));

        var resetToken = Regex.Match(arReset, @"reset-password\?token=([A-Za-z0-9_\-\.%]+)").Groups[1].Value;
        Assert.True(resetToken.Length > 30);
        Assert.Equal(resetToken, Regex.Match(enReset, @"reset-password\?token=([A-Za-z0-9_\-\.%]+)").Groups[1].Value);
        var logText = string.Join("\n", logs.Lines);
        Assert.DoesNotContain(SmtpPassword, logText, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.UnescapeDataString(resetToken), logText, StringComparison.Ordinal);
        Assert.DoesNotContain(resetToken, logText, StringComparison.Ordinal);
        Assert.DoesNotContain(ClinicalMarker, logText, StringComparison.Ordinal);
        await using (var db = file.NewContext())
        {
            var payloads = string.Join("\n", await db.NotificationOutbox.AsNoTracking().Select(r => r.PayloadJson).ToListAsync());
            Assert.DoesNotContain(resetToken, payloads, StringComparison.Ordinal);
            Assert.DoesNotContain(Uri.UnescapeDataString(resetToken), payloads, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Sender_ClassifiesPermanentTransientAndTimeoutErrors_WithSanitizedLogs()
    {
        // Permanent 5xx rejection.
        await using (var server = new LoopbackSmtpServer("reject550"))
        {
            var logs = new CapturingLogProvider();
            var sender = MakeSender(server.Port, "permanent-secret-Pass!9", logs, timeoutSeconds: 5);
            var result = await sender.SendAsync(SampleMessage(), CancellationToken.None);
            Assert.False(result.Sent);
            Assert.Equal("smtp_rejected", result.ErrorCode);
            var logText = string.Join("\n", logs.Lines);
            Assert.Contains("SMTP delivery failed with sanitized status", logText, StringComparison.Ordinal);
            Assert.DoesNotContain("permanent-secret-Pass!9", logText, StringComparison.Ordinal);
            Assert.DoesNotContain("patient@example.test", logText, StringComparison.Ordinal);
            Assert.DoesNotContain("Synthetic body marker", logText, StringComparison.Ordinal);
        }

        // Transient 4xx rejection.
        await using (var server = new LoopbackSmtpServer("temp451"))
        {
            var logs = new CapturingLogProvider();
            var sender = MakeSender(server.Port, SmtpPassword, logs, timeoutSeconds: 5);
            var result = await sender.SendAsync(SampleMessage(), CancellationToken.None);
            Assert.False(result.Sent);
            Assert.Equal("smtp_provider_failure", result.ErrorCode);
            var logText = string.Join("\n", logs.Lines);
            Assert.DoesNotContain(SmtpPassword, logText, StringComparison.Ordinal);
            Assert.DoesNotContain("patient@example.test", logText, StringComparison.Ordinal);
        }

        // Timeout against a non-responsive loopback peer.
        await using (var server = new LoopbackSmtpServer("hang"))
        {
            var logs = new CapturingLogProvider();
            var sender = MakeSender(server.Port, SmtpPassword, logs, timeoutSeconds: 1);
            var stopwatch = Stopwatch.StartNew();
            var result = await sender.SendAsync(SampleMessage(), CancellationToken.None);
            stopwatch.Stop();
            Assert.False(result.Sent);
            Assert.Equal("smtp_provider_failure", result.ErrorCode);
            Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0.5, 8);
            Assert.DoesNotContain(SmtpPassword, string.Join("\n", logs.Lines), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Outbox_DeadLettersPermanentSmtpError_AndRetriesTransientAndTimeout()
    {
        async Task<(string Status, string? ErrorCode, int Attempts, string Logs)> RunAsync(string mode, int timeoutSeconds)
        {
            using var file = new FileTestDb();
            await using var server = new LoopbackSmtpServer(mode);
            await using (var db = file.NewContext())
            {
                NotificationOutboxService.EnqueueEmail(db, TestKit.PatientUserId, "AppointmentBooked", "generic_notification",
                    new { title = "Synthetic title", body = "Synthetic body marker" }, language: "en", deduplicationKey: $"stage1-{mode}");
                await db.SaveChangesAsync();
            }
            var logs = new CapturingLogProvider();
            var options = new EmailOptions
            {
                Enabled = true, Provider = "Smtp", FromAddress = "no-reply@example.test", FromName = "EhGezly",
                PublicBaseUrl = "https://app.example.test", SmtpHost = "127.0.0.1", SmtpPort = server.Port,
                SmtpUsername = "loopback-user", SmtpPassword = SmtpPassword, UseTls = false,
                TimeoutSeconds = timeoutSeconds, BatchSize = 1, PollIntervalSeconds = 1, LeaseSeconds = 10, MaxAttempts = 6
            };
            var sender = new SmtpEmailSender(Options.Create(options), new CapturingLogger<SmtpEmailSender>(logs));
            using (var harness = new OutboxHarness(file, options, sender, logs))
                Assert.Equal(1, await harness.Worker.RunOnceAsync());
            await using var verify = file.NewContext();
            var row = await verify.NotificationOutbox.AsNoTracking().SingleAsync();
            return (row.Status, row.LastErrorCode, row.AttemptCount, string.Join("\n", logs.Lines));
        }

        var permanent = await RunAsync("reject550", 5);
        Assert.Equal("DeadLetter", permanent.Status);
        Assert.Equal("smtp_rejected", permanent.ErrorCode);
        Assert.Equal(1, permanent.Attempts);
        Assert.DoesNotContain(SmtpPassword, permanent.Logs, StringComparison.Ordinal);

        var transient = await RunAsync("temp451", 5);
        Assert.Equal("Pending", transient.Status);
        Assert.Equal("smtp_provider_failure", transient.ErrorCode);
        Assert.Equal(1, transient.Attempts);
        Assert.DoesNotContain(SmtpPassword, transient.Logs, StringComparison.Ordinal);

        var timeout = await RunAsync("hang", 1);
        Assert.Equal("Pending", timeout.Status);
        Assert.Equal("provider_timeout", timeout.ErrorCode);
        Assert.Equal(1, timeout.Attempts);
        Assert.DoesNotContain(SmtpPassword, timeout.Logs, StringComparison.Ordinal);
    }

    private static EmailMessage SampleMessage() =>
        new("patient@example.test", "Synthetic subject", "<p>Synthetic html marker</p>", "Synthetic body marker");

    private static SmtpEmailSender MakeSender(int port, string password, CapturingLogProvider logs, int timeoutSeconds) =>
        new(Options.Create(new EmailOptions
        {
            FromAddress = "no-reply@example.test", FromName = "EhGezly", PublicBaseUrl = "https://app.example.test",
            SmtpHost = "127.0.0.1", SmtpPort = port, SmtpUsername = "loopback-user", SmtpPassword = password,
            UseTls = false, TimeoutSeconds = timeoutSeconds
        }), new CapturingLogger<SmtpEmailSender>(logs));

    private static string DecodeMime(string raw)
    {
        raw = raw.Replace("\r\n", "\n").Replace("\r", "\n");
        var output = new StringBuilder(raw);
        var headerEnd = raw.IndexOf("\n\n", StringComparison.Ordinal);
        if (headerEnd < 0) return raw;
        var boundary = Regex.Match(raw[..headerEnd], "boundary\\s*=\\s*\"?([^\";\\r\\n]+)\"?",
            RegexOptions.IgnoreCase).Groups[1].Value.Trim();
        if (string.IsNullOrEmpty(boundary)) return raw;
        foreach (var part in raw[(headerEnd + 2)..].Split("--" + boundary))
        {
            if (part.StartsWith("--", StringComparison.Ordinal)) continue;
            var partHeaderEnd = part.IndexOf("\n\n", StringComparison.Ordinal);
            if (partHeaderEnd < 0) continue;
            var partHeaders = part[..partHeaderEnd];
            var partBody = part[(partHeaderEnd + 2)..].TrimEnd('\r', '\n');
            var decoded = partBody;
            try
            {
                if (Regex.IsMatch(partHeaders, "Content-Transfer-Encoding:\\s*base64", RegexOptions.IgnoreCase))
                    decoded = Encoding.UTF8.GetString(Convert.FromBase64String(Regex.Replace(partBody, "\\s+", "")));
                else if (Regex.IsMatch(partHeaders, "Content-Transfer-Encoding:\\s*quoted-printable", RegexOptions.IgnoreCase))
                {
                    var qp = Regex.Replace(partBody, "=\\r?\\n", "");
                    var bytes = new List<byte>();
                    for (var i = 0; i < qp.Length; i++)
                    {
                        if (qp[i] == '=' && i + 2 < qp.Length && Uri.IsHexDigit(qp[i + 1]) && Uri.IsHexDigit(qp[i + 2]))
                        {
                            bytes.Add(Convert.ToByte(qp.Substring(i + 1, 2), 16));
                            i += 2;
                        }
                        else bytes.Add((byte)qp[i]);
                    }
                    decoded = Encoding.UTF8.GetString(bytes.ToArray());
                }
            }
            catch (FormatException) { /* keep raw on unexpected encoding */ }
            output.Append("\n===MIME-PART===\n").Append(decoded);
        }
        return output.ToString();
    }

    private sealed class OutboxHarness : IDisposable
    {
        private readonly ServiceProvider _provider;
        public NotificationDeliveryService Worker => _provider.GetRequiredService<NotificationDeliveryService>();

        public OutboxHarness(FileTestDb file, EmailOptions options, IEmailSender sender, ILoggerProvider? logs = null)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BackgroundJobs"] = "true", ["Email:Enabled"] = options.Enabled.ToString(),
                ["Email:Provider"] = "Smtp", ["Email:PublicBaseUrl"] = options.PublicBaseUrl,
                ["Email:BatchSize"] = options.BatchSize.ToString(),
                ["Email:PollIntervalSeconds"] = options.PollIntervalSeconds.ToString(),
                ["Email:LeaseSeconds"] = options.LeaseSeconds.ToString(),
                ["Email:MaxAttempts"] = options.MaxAttempts.ToString(),
                ["Jwt:Key"] = "test-only-signing-key-for-ehg ezly-unit-tests-0123456789-abcdefghijklmnopqrstuvwxyz"
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging(builder =>
            {
                builder.SetMinimumLevel(LogLevel.Warning);
                if (logs is not null) builder.AddProvider(logs);
            });
            services.AddSingleton<IConfiguration>(config);
            services.AddSingleton<IOptions<EmailOptions>>(Options.Create(options));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<PasswordResetService>();
            services.AddSingleton(sender);
            services.AddSingleton<IEmailSender>(sender);
            services.AddScoped<AppDbContext>(_ => new AppDbContext(file.Options));
            services.AddSingleton<NotificationDeliveryService>();
            _provider = services.BuildServiceProvider();
        }

        public void Dispose() => _provider.Dispose();
    }

    private sealed class CapturingLogProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new LineLogger(categoryName, Lines);
        public void Dispose() { }
    }

    private sealed class LineLogger(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)}");
    }

    private sealed class CapturingLogger<T>(CapturingLogProvider provider) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            provider.Lines.Enqueue($"{logLevel} {typeof(T).Name}: {formatter(state, exception)}");
    }

    /// <summary>Ephemeral loopback-only SMTP peer with selectable behaviour. Never opens a non-loopback socket.</summary>
    private sealed class LoopbackSmtpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<string> _messages = new();
        private readonly string _mode;

        public int Port { get; }
        public IReadOnlyList<string> Messages => _messages.ToArray();

        public LoopbackSmtpServer(string mode)
        {
            _mode = mode;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (Exception) { break; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true)
                    { NewLine = "\r\n", AutoFlush = true };
                    await writer.WriteLineAsync("220 loopback.test ready");
                    if (_mode == "hang")
                    {
                        try { await Task.Delay(Timeout.Infinite, _cts.Token); } catch (OperationCanceledException) { }
                        return;
                    }
                    var inData = false;
                    var data = new StringBuilder();
                    while (!_cts.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(_cts.Token);
                        if (line is null) break;
                        if (inData)
                        {
                            if (line == ".")
                            {
                                inData = false;
                                _messages.Enqueue(data.ToString());
                                data.Clear();
                                await writer.WriteLineAsync("250 queued locally");
                            }
                            else data.AppendLine(line);
                            continue;
                        }
                        if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase) ||
                            line.StartsWith("HELO", StringComparison.OrdinalIgnoreCase))
                            await writer.WriteLineAsync("250 loopback.test");
                        else if (line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))
                            await writer.WriteLineAsync("235 2.7.0 authenticated");
                        else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase))
                            await writer.WriteLineAsync("250 sender ok");
                        else if (line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                        {
                            if (_mode == "reject550") await writer.WriteLineAsync("550 5.1.1 mailbox unavailable");
                            else if (_mode == "temp451") await writer.WriteLineAsync("451 4.3.0 temporary local problem");
                            else await writer.WriteLineAsync("250 recipient ok");
                        }
                        else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                        {
                            inData = true;
                            await writer.WriteLineAsync("354 end with dot");
                        }
                        else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("221 bye");
                            break;
                        }
                        else await writer.WriteLineAsync("250 ok");
                    }
                }
                catch (Exception) { /* client timeout/disconnect: expected in failure tests */ }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
            await Task.Delay(50);
        }
    }
}
