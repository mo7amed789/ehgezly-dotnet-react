using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EhGezly.Api.Services;

public sealed class EmailOptions
{
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "Disabled";
    public string FromAddress { get; set; } = "no-reply@ehgezly.local";
    public string FromName { get; set; } = "EhGezly";
    public string PublicBaseUrl { get; set; } = "http://localhost:5080";
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 587;
    public bool UseTls { get; set; } = true;
    public string? SmtpUsername { get; set; }
    public string? SmtpPassword { get; set; }
    public int TimeoutSeconds { get; set; } = 15;
    public int BatchSize { get; set; } = 10;
    public int PollIntervalSeconds { get; set; } = 10;
    public int MaxAttempts { get; set; } = 6;
    public int LeaseSeconds { get; set; } = 120;
    public DateTime? ActivationUtc { get; set; }
}

public sealed record EmailMessage(string To, string Subject, string HtmlBody, string TextBody, string? MessageId = null);
public sealed record EmailSendResult(bool Sent, string? ErrorCode = null);

public interface IEmailSender
{
    Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

public sealed class CaptureEmailStore
{
    private readonly object _gate = new();
    private readonly List<EmailMessage> _messages = [];
    public IReadOnlyList<EmailMessage> Messages { get { lock (_gate) return _messages.ToArray(); } }
    public void Add(EmailMessage message)
    {
        lock (_gate)
        {
            _messages.Add(message);
            while (_messages.Count > 200) _messages.RemoveAt(0); // bounded capture store
        }
    }
}

public sealed class CaptureEmailSender(CaptureEmailStore store) : IEmailSender
{
    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        store.Add(message);
        return Task.FromResult(new EmailSendResult(true));
    }
}

public sealed class DisabledEmailSender : IEmailSender
{
    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
        Task.FromResult(new EmailSendResult(false, "email_disabled"));
}

public sealed class SmtpEmailSender(IOptions<EmailOptions> options, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    private readonly EmailOptions _options = options.Value;

    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var host = string.IsNullOrWhiteSpace(_options.SmtpHost)
            ? Environment.GetEnvironmentVariable("EHGEZLY_SMTP_HOST") : _options.SmtpHost;
        var username = string.IsNullOrWhiteSpace(_options.SmtpUsername)
            ? Environment.GetEnvironmentVariable("EHGEZLY_SMTP_USERNAME") : _options.SmtpUsername;
        var password = string.IsNullOrWhiteSpace(_options.SmtpPassword)
            ? Environment.GetEnvironmentVariable("EHGEZLY_SMTP_PASSWORD") : _options.SmtpPassword;
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return new EmailSendResult(false, "smtp_not_configured");

        try
        {
        using var mail = new MailMessage
        {
            From = new MailAddress(_options.FromAddress, _options.FromName, Encoding.UTF8),
            Subject = message.Subject,
            Body = message.TextBody,
            IsBodyHtml = false,
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8
        };
        mail.To.Add(new MailAddress(message.To));
        if (!string.IsNullOrWhiteSpace(message.MessageId))
            mail.Headers["Message-ID"] = $"<{message.MessageId}>";
        var html = AlternateView.CreateAlternateViewFromString(message.HtmlBody, Encoding.UTF8, "text/html");
        var text = AlternateView.CreateAlternateViewFromString(message.TextBody, Encoding.UTF8, "text/plain");
        mail.AlternateViews.Add(text);
        mail.AlternateViews.Add(html);
        using var client = new SmtpClient(host, Math.Clamp(_options.SmtpPort, 1, 65535))
        {
            EnableSsl = _options.UseTls,
            Credentials = new NetworkCredential(username, password),
            Timeout = Math.Clamp(_options.TimeoutSeconds, 1, 120) * 1000
        };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 1, 120)));
            await client.SendMailAsync(mail, timeout.Token);
            return new EmailSendResult(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SmtpException ex)
        {
            logger.LogWarning("SMTP delivery failed with sanitized status {Status}", ex.StatusCode);
            var code = (int)ex.StatusCode;
            // 503/552 and 4xx are transient; auth failure is a config problem to
            // retry after fixing credentials, not a dead letter.
            if (code == 535) return new EmailSendResult(false, "smtp_auth_failed");
            var permanent = code is 550 or 551 or 553 or 554;
            return new EmailSendResult(false, permanent ? "smtp_rejected" : "smtp_provider_failure");
        }
        catch (OperationCanceledException)
        {
            return new EmailSendResult(false, "provider_failure");
        }
        catch (FormatException)
        {
            return new EmailSendResult(false, "smtp_address_invalid");
        }
    }
}

public static class EmailTemplateRenderer
{
    public static async Task<(EmailMessage? Message, string? ErrorCode)> RenderAsync(
        AppDbContext db, NotificationOutbox item, PasswordResetService resets, EmailOptions options,
        CancellationToken cancellationToken, TimeProvider? clock = null)
    {
        var user = item.RecipientUserID is null
            ? null
            : await db.Users.FirstOrDefaultAsync(x => x.UserID == item.RecipientUserID.Value, cancellationToken);
        if (user is null || !user.IsActive || string.IsNullOrWhiteSpace(user.Email))
            return (null, "recipient_unavailable");

        try
        {
            using var payload = JsonDocument.Parse(item.PayloadJson);
            if (item.TemplateKey == "password_reset")
            {
                if (!payload.RootElement.TryGetProperty("issuedAtUtc", out var issuedJson) ||
                    !issuedJson.TryGetDateTime(out var issuedAt) || user.PasswordResetIssuedAtUtc is null ||
                    PasswordResetService.NormalizeIssuedAtUtc(user.PasswordResetIssuedAtUtc.Value) !=
                    PasswordResetService.NormalizeIssuedAtUtc(issuedAt))
                    return (null, "reset_superseded");
                var expires = resets.ExpiresAtUtc(issuedAt);
                if ((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime >= expires) return (null, "reset_expired");
                var token = resets.CreateToken(user, issuedAt);
                var url = resets.BuildResetUrl(token, item.Language, options.PublicBaseUrl);
                var english = item.Language == "en";
                var subject = english ? "Reset your EhGezly password" : "إعادة تعيين كلمة مرور احجزلي";
                 var text = english
                    ? $"Hello {user.FullName},\n\nUse this link to reset your password. It expires in 30 minutes:\n{url}\n\nIf you did not request this, ignore this message."
                    : $"مرحباً {user.FullName}،\n\nاستخدم هذا الرابط لإعادة تعيين كلمة المرور. تنتهي صلاحيته خلال 30 دقيقة:\n{url}\n\nإذا لم تطلب ذلك، فتجاهل هذه الرسالة.";
                return (new EmailMessage(user.Email, subject, Html(subject, text, english), text,
                    $"ehgezly-outbox-{item.Id}@ehgezly.local"), null);
            }

            if (item.TemplateKey == "email_verification")
            {
                if (user.EmailConfirmed) return (null, "recipient_unavailable");
                if (!payload.RootElement.TryGetProperty("issuedAtUtc", out var vIssuedJson) ||
                    !vIssuedJson.TryGetDateTime(out var vIssuedAt) || user.EmailVerificationIssuedAtUtc is null ||
                    PasswordResetService.NormalizeIssuedAtUtc(user.EmailVerificationIssuedAtUtc.Value) !=
                    PasswordResetService.NormalizeIssuedAtUtc(vIssuedAt))
                    return (null, "reset_superseded");
                var vToken = resets.CreateEmailVerificationToken(user, vIssuedAt);
                var vUrl = $"{options.PublicBaseUrl.TrimEnd('/')}/verify-email#token={Uri.EscapeDataString(vToken)}";
                var vEnglish = item.Language == "en";
                var vSubject = vEnglish ? "Verify your EhGezly email" : "تأكيد بريدك الإلكتروني في احجزلي";
                var vText = vEnglish
                    ? $"Hello {user.FullName},\n\nVerify your email using this link (valid 24 hours):\n{vUrl}"
                    : $"مرحباً {user.FullName}،\n\nأكّد بريدك الإلكتروني من هذا الرابط (صالح 24 ساعة):\n{vUrl}";
                return (new EmailMessage(user.Email, vSubject, Html(vSubject, vText, vEnglish), vText,
                    $"ehgezly-outbox-{item.Id}@ehgezly.local"), null);
            }

            var title = payload.RootElement.TryGetProperty("title", out var titleJson) ? titleJson.GetString() : null;
            var body = payload.RootElement.TryGetProperty("body", out var bodyJson) ? bodyJson.GetString() : null;
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(body) || body.Length > 20000)
                return (null, "notification_payload_invalid");
            // Subject header injection guard: strip CRLF/control, cap length.
            var cleanSubject = new string(title.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (cleanSubject.Length == 0) return (null, "notification_payload_invalid");
            if (cleanSubject.Length > 200) cleanSubject = cleanSubject[..200];
            var genericText = $"{cleanSubject}\n\n{body}";
            return (new EmailMessage(user.Email, cleanSubject, Html(cleanSubject, body, item.Language == "en"), genericText,
                $"ehgezly-outbox-{item.Id}@ehgezly.local"), null);
        }
        catch (JsonException)
        {
            return (null, "notification_payload_invalid");
        }
    }

    private static string Html(string subject, string body, bool english)
    {
        var direction = english ? "ltr" : "rtl";
        return $"<!doctype html><html lang=\"{(english ? "en" : "ar")}\" dir=\"{direction}\"><meta charset=\"utf-8\"><body style=\"font-family:Arial,sans-serif;direction:{direction}\"><h2>{WebUtility.HtmlEncode(subject)}</h2><p>{WebUtility.HtmlEncode(body).Replace("\n", "<br>")}</p></body></html>";
    }
}

public sealed class NotificationDeliveryService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    IOptions<EmailOptions> options,
    ILogger<NotificationDeliveryService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _lastSuccessTicks;
    private volatile string? _lastErrorCode;
    private long _lastAttemptTicks;
    private long _lastIterationTicks;
    private static DateTime? FromTicks(long ticks) =>
        ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
    private long _sentCount;
    private long _retryCount;
    private long _attemptCount;
    public DateTime? LastSuccessUtc => FromTicks(Interlocked.Read(ref _lastSuccessTicks));
    public string? LastErrorCode => _lastErrorCode;
    public DateTime? LastAttemptUtc => FromTicks(Interlocked.Read(ref _lastAttemptTicks));
    public long AttemptCount => Interlocked.Read(ref _attemptCount);
    public long SentCount => Interlocked.Read(ref _sentCount);
    public long RetryCount => Interlocked.Read(ref _retryCount);
    public DateTime? LastIterationUtc => FromTicks(Interlocked.Read(ref _lastIterationTicks));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("BackgroundJobs", true) || !options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _lastErrorCode = "worker_error";
                logger.LogError("Notification delivery worker iteration failed ({ExceptionType})", ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(options.Value.PollIntervalSeconds, 1, 300)), _clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
    }

    /// <summary>Runs one delivery batch. This is also used by disposable integration fixtures.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        if (!configuration.GetValue("BackgroundJobs", true) || !options.Value.Enabled) return 0;
        // Rows created before activation must not sit invisible Pending forever.
        if (options.Value.ActivationUtc is DateTime activation)
        {
            using var sweepScope = scopes.CreateScope();
            var sweepDb = sweepScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await sweepDb.NotificationOutbox
                .Where(x => x.Status == "Pending" && x.CreatedAtUtc < activation)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, "Suppressed")
                    .SetProperty(x => x.LastErrorCode, "pre_activation"), ct);
        }
        var batch = Math.Clamp(options.Value.BatchSize, 1, 100);
        var claims = new List<(long Id, string LeaseId)>();
        for (var i = 0; i < batch && !ct.IsCancellationRequested; i++)
        {
            var claim = await ClaimAsync(ct);
            if (claim is null) break;
            claims.Add(claim.Value);
        }
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(claims.Select(async claim =>
        {
            await gate.WaitAsync(ct);
            try
            {
                try { await DispatchAsync(claim.Id, claim.LeaseId, ct); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await CompleteTerminalAsync(db, claim.Id, claim.LeaseId, "DeadLetter", "notification_payload_invalid", CancellationToken.None);
                }
            }
            finally { gate.Release(); }
        }));
        var delivered = claims.Count;
        Interlocked.Exchange(ref _lastIterationTicks, _clock.GetUtcNow().UtcDateTime.Ticks);
        return delivered;
    }

    private async Task<(long Id, string LeaseId)?> ClaimAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        var item = await db.NotificationOutbox
            .Where(x => options.Value.ActivationUtc == null || x.CreatedAtUtc >= options.Value.ActivationUtc)
            .Where(x => (x.Status == "Pending" && x.AvailableAtUtc <= now) ||
                        (x.Status == "Processing" && x.LeaseExpiresAtUtc != null && x.LeaseExpiresAtUtc <= now))
            .OrderBy(x => x.AvailableAtUtc).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        // Skip exhausted rows within the batch instead of head-of-line blocking.
        for (var guard = 0; item is not null &&
             item.AttemptCount >= Math.Clamp(options.Value.MaxAttempts, 1, 20) && guard < 50; guard++)
        {
            item.Status = "DeadLetter";
            item.LastErrorCode = "attempts_exhausted";
            item.LeaseId = null;
            item.LeaseExpiresAtUtc = null;
            await db.SaveChangesAsync(ct);
            item = await db.NotificationOutbox
                .Where(x => options.Value.ActivationUtc == null || x.CreatedAtUtc >= options.Value.ActivationUtc)
                .Where(x => (x.Status == "Pending" && x.AvailableAtUtc <= now) ||
                            (x.Status == "Processing" && x.LeaseExpiresAtUtc != null && x.LeaseExpiresAtUtc <= now))
                .OrderBy(x => x.AvailableAtUtc).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        }
        if (item is null) { await tx.CommitAsync(ct); return null; }
        var lease = Guid.NewGuid().ToString("N");
        item.Status = "Processing";
        item.LeaseId = lease;
        item.LeaseExpiresAtUtc = now.AddSeconds(Math.Clamp(options.Value.LeaseSeconds, 10, 900));
        item.AttemptCount++;
        item.LastAttemptAtUtc = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (item.Id, lease);
    }

    private async Task DispatchAsync(long id, string leaseId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<IEmailSender>();
        var item = await db.NotificationOutbox.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null || item.Status != "Processing" || item.LeaseId != leaseId) return;
        var resets = scope.ServiceProvider.GetRequiredService<PasswordResetService>();
        using var earlyRenewCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var earlyRenew = RenewLeaseAsync(id, leaseId, earlyRenewCts.Token);
        string? suppressed;
        (EmailMessage? Message, string? ErrorCode) rendered;
        try
        {
            suppressed = await SuppressionReasonAsync(db, item, ct);
            rendered = suppressed is null
                ? await EmailTemplateRenderer.RenderAsync(db, item, resets, options.Value, ct, _clock)
                : (null, null);
        }
        finally
        {
            earlyRenewCts.Cancel();
            try { await earlyRenew; } catch (OperationCanceledException) { }
        }
        if (suppressed is not null)
        {
            await CompleteTerminalAsync(db, item.Id, leaseId, "Suppressed", suppressed, ct);
            return;
        }
        if (rendered.Message is null)
        {
            await CompleteFailureAsync(db, item, leaseId, rendered.ErrorCode ?? "render_failed", permanent: true, ct);
            return;
        }
        EmailSendResult result;
        using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 1, 120)), _clock);
        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sendTimeout.Token);
        using var renewCts = CancellationTokenSource.CreateLinkedTokenSource(sendCts.Token);
        var renewTask = RenewLeaseAsync(id, leaseId, renewCts.Token);
        try { result = await sender.SendAsync(rendered.Message, sendCts.Token).WaitAsync(sendCts.Token); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ReleaseClaimAsync(id, leaseId);
            throw;
        }
        catch (OperationCanceledException) { result = new EmailSendResult(false, "provider_timeout"); }
        catch { result = new EmailSendResult(false, "provider_failure"); }
        finally
        {
            renewCts.Cancel();
            try { await renewTask; } catch (OperationCanceledException) { }
        }
        Interlocked.Increment(ref _attemptCount);
        Interlocked.Exchange(ref _lastAttemptTicks, _clock.GetUtcNow().UtcDateTime.Ticks);
        if (result.Sent)
        {
            // SMTP already accepted: completion must not be cancelled into a resend.
            var completed = await CompleteSentAsync(db, id, leaseId, CancellationToken.None);
            if (completed)
            {
                Interlocked.Exchange(ref _lastSuccessTicks, _clock.GetUtcNow().UtcDateTime.Ticks);
                _lastErrorCode = null;
                Interlocked.Increment(ref _sentCount);
            }
            return;
        }
        var errorCode = SanitizeErrorCode(result.ErrorCode);
        await CompleteFailureAsync(db, item, leaseId, errorCode, IsPermanent(errorCode), ct);
    }

    private async Task CompleteFailureAsync(AppDbContext db, NotificationOutbox item, string leaseId,
        string errorCode, bool permanent, CancellationToken ct)
    {
        var max = Math.Clamp(options.Value.MaxAttempts, 1, 20);
        // Disabled/unconfigured email is an operator state, not a delivery
        // failure: pause 15 minutes without consuming an attempt.
        var configPaused = errorCode is "email_disabled" or "smtp_not_configured" or "smtp_auth_failed";
        var terminal = !configPaused && (permanent || item.AttemptCount >= max);
        var baseDelay = configPaused ? 900
            : new[] { 60, 300, 900, 3600, 21600 }[Math.Min(Math.Max(item.AttemptCount - 1, 0), 4)];
        var delay = (int)(baseDelay * (0.8 + Random.Shared.NextDouble() * 0.4)); // jitter
        var now = _clock.GetUtcNow().UtcDateTime;
        var query = db.NotificationOutbox.Where(x => x.Id == item.Id && x.Status == "Processing" && x.LeaseId == leaseId);
        int affected;
        if (terminal)
        {
            affected = await query.ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, "DeadLetter")
                .SetProperty(x => x.LastErrorCode, SanitizeErrorCode(errorCode))
                .SetProperty(x => x.LeaseId, (string?)null)
                .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null), ct);
        }
        else
        {
            affected = configPaused
                ? await query.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, "Pending")
                    .SetProperty(x => x.LastErrorCode, SanitizeErrorCode(errorCode))
                    .SetProperty(x => x.LeaseId, (string?)null)
                    .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null)
                    .SetProperty(x => x.AttemptCount, x => x.AttemptCount > 0 ? x.AttemptCount - 1 : 0)
                    .SetProperty(x => x.AvailableAtUtc, now.AddSeconds(delay)), ct)
                : await query.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, "Pending")
                    .SetProperty(x => x.LastErrorCode, SanitizeErrorCode(errorCode))
                    .SetProperty(x => x.LeaseId, (string?)null)
                    .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null)
                    .SetProperty(x => x.AvailableAtUtc, now.AddSeconds(delay)), ct);
        }
        if (affected > 0)
        {
            _lastErrorCode = SanitizeErrorCode(errorCode);
            if (!terminal) Interlocked.Increment(ref _retryCount);
        }
    }

    private async Task<bool> CompleteSentAsync(AppDbContext db, long id, string leaseId, CancellationToken ct)
    {
        var affected = await db.NotificationOutbox.Where(x => x.Id == id && x.Status == "Processing" && x.LeaseId == leaseId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, "Sent")
                .SetProperty(x => x.SentAtUtc, _clock.GetUtcNow().UtcDateTime)
                .SetProperty(x => x.LeaseId, (string?)null)
                .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null)
                .SetProperty(x => x.LastErrorCode, (string?)null), ct);
        return affected == 1;
    }

    private async Task CompleteTerminalAsync(AppDbContext db, long id, string leaseId, string status, string code, CancellationToken ct)
    {
        await db.NotificationOutbox.Where(x => x.Id == id && x.Status == "Processing" && x.LeaseId == leaseId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, status)
                .SetProperty(x => x.LastErrorCode, SanitizeErrorCode(code))
                .SetProperty(x => x.LeaseId, (string?)null)
                .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null), ct);
    }

    private async Task ReleaseClaimAsync(long id, string leaseId)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.NotificationOutbox.Where(x => x.Id == id && x.Status == "Processing" && x.LeaseId == leaseId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, "Pending")
                .SetProperty(x => x.AvailableAtUtc, _clock.GetUtcNow().UtcDateTime)
                .SetProperty(x => x.LastErrorCode, "worker_cancelled")
                .SetProperty(x => x.AttemptCount, x => x.AttemptCount > 0 ? x.AttemptCount - 1 : 0)
                .SetProperty(x => x.LeaseId, (string?)null)
                .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null));
    }

    private async Task RenewLeaseAsync(long id, string leaseId, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, Math.Clamp(options.Value.LeaseSeconds, 10, 900) / 3));
        try
        {
            while (true)
            {
                await Task.Delay(interval, _clock, ct);
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.NotificationOutbox.Where(x => x.Id == id && x.Status == "Processing" && x.LeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LeaseExpiresAtUtc,
                        _clock.GetUtcNow().UtcDateTime.AddSeconds(Math.Clamp(options.Value.LeaseSeconds, 10, 900))), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<string?> SuppressionReasonAsync(AppDbContext db, NotificationOutbox item, CancellationToken ct)
    {
        if (item.EventType == "AppointmentReminder")
        {
            using var payload = JsonDocument.Parse(item.PayloadJson);
            if (!payload.RootElement.TryGetProperty("appointmentId", out var idJson) || !idJson.TryGetInt32(out var id))
                return "reminder_payload_invalid";
            var eligible = await db.Appointments.Where(a => a.AppointmentID == id &&
                a.BookingStatusID == Lookup.Confirmed && a.Patient.OwnerUserID == item.RecipientUserID)
                .Select(a => new { a.AppointmentID }).AnyAsync(ct);
            if (!eligible) return "reminder_not_eligible";
            if (!payload.RootElement.TryGetProperty("appointmentUtc", out var occurrenceJson) ||
                !occurrenceJson.TryGetDateTime(out var occurrence) ||
                !payload.RootElement.TryGetProperty("offsetHours", out var offsetJson) ||
                !offsetJson.TryGetInt32(out var offset) || offset is not (2 or 24))
                return "reminder_not_eligible";
            var appointment = await db.Appointments.SingleAsync(a => a.AppointmentID == id, ct);
            var zone = CairoZone();
            var local = appointment.AppointmentDate.ToDateTime(appointment.AppointmentTime);
            if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) return "reminder_not_eligible";
            var currentOccurrence = TimeZoneInfo.ConvertTimeToUtc(local, zone);
            var now = _clock.GetUtcNow().UtcDateTime;
            var due = occurrence.AddHours(-offset);
            if (currentOccurrence != occurrence || now < due || now >= due.AddHours(2) || now >= occurrence)
                return "reminder_not_eligible";
            var enabled = await db.NotificationPreferences.Where(p => p.UserID == item.RecipientUserID)
                .Select(p => (bool?)p.EmailRemindersEnabled).FirstOrDefaultAsync(ct) ?? true;
            return eligible && enabled ? null : "reminder_not_eligible";
        }
        if (item.EventType == "InAppNotification")
        {
            var enabled = await db.NotificationPreferences.Where(p => p.UserID == item.RecipientUserID)
                .Select(p => (bool?)p.EmailUpdatesEnabled).FirstOrDefaultAsync(ct) ?? true;
            return enabled ? null : "updates_disabled";
        }
        return null;
    }

    private static string SanitizeErrorCode(string? code) => code switch
    {
        "email_disabled" or "smtp_not_configured" or "smtp_provider_failure" or "smtp_address_invalid" or
        "recipient_unavailable" or "reset_superseded" or "reset_expired" or "notification_payload_invalid" or
        "reminder_payload_invalid" or "reminder_not_eligible" or "updates_disabled" or "provider_failure" or
        "worker_cancelled" or "provider_timeout" or "attempts_exhausted" or "smtp_rejected" or
        "smtp_auth_failed" or "pre_activation" => code,
        _ => "provider_failure"
    };

    private static bool IsPermanent(string code) => code is
        "smtp_address_invalid" or "recipient_unavailable" or "reset_superseded" or "reset_expired" or
        "notification_payload_invalid" or "reminder_payload_invalid" or "reminder_not_eligible" or
        "updates_disabled" or "smtp_rejected";

    private static TimeZoneInfo CairoZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"); }
        catch
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Egypt Standard Time"); }
            catch { return TimeZoneInfo.CreateCustomTimeZone("CairoFallback", TimeSpan.FromHours(2), "Cairo", "Cairo"); }
        }
    }
}
