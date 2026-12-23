using System.Security.Claims;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using EhGezly.Api.Data;
using EhGezly.Api.Hubs;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

if (args.Any(a => a.Equals("--bootstrap-admin", StringComparison.OrdinalIgnoreCase)))
{
    Environment.ExitCode = await EhGezly.Api.Services.AdminBootstrap.RunCliAsync();
    return;
}

var application = await EhGezlyApplication.BuildAsync(args);
await application.RunAsync();

public static class EhGezlyApplication
{
public static async Task<WebApplication> BuildAsync(string[] args,
    Action<WebApplicationBuilder>? configure = null, Action<IServiceCollection>? overrideServices = null)
{
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ApplicationName = typeof(EhGezlyApplication).Assembly.GetName().Name
});
configure?.Invoke(builder);
var isDevelopment = builder.Environment.IsDevelopment();
var demoMode = builder.Configuration.GetValue("DemoMode", false);
if (!isDevelopment && demoMode)
    throw new InvalidOperationException("DemoMode=true is not allowed outside Development.");

// Framework request/auth/exception diagnostics can include raw URLs or exception text.
// Suppress those categories; application logs below emit only allowlisted metadata.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Diagnostics", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Authentication", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Http.Connections", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.SignalR", LogLevel.None);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);

builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection("Email"));
builder.Services.AddSingleton<CaptureEmailStore>();
builder.Services.AddSingleton<PasswordResetService>();
builder.Services.AddSingleton(TimeProvider.System);
var paymentOptions = builder.Configuration.GetSection("Payments").Get<PaymentGatewayOptions>() ?? new PaymentGatewayOptions();
paymentOptions.OnlineEnabled = builder.Configuration.GetValue<bool?>("Payments:OnlineEnabled")
    ?? isDevelopment;
paymentOptions.Validate(isDevelopment);
builder.Services.Configure<PaymentGatewayOptions>(options =>
{
    builder.Configuration.GetSection("Payments").Bind(options);
    options.OnlineEnabled = paymentOptions.OnlineEnabled;
});
builder.Services.AddSingleton<IPaymentGateway, SimulatedPaymentGateway>();
builder.Services.AddScoped<PaymentGatewayResolver>();
builder.Services.AddScoped<PaymentService>();
builder.Services.AddScoped<PaymentReconciliationService>();
builder.Services.AddScoped<PaymentRefundService>();
builder.Services.AddScoped<ClinicPaymentPolicyService>();
builder.Services.AddScoped<QueueService>();
var emailEnabled = builder.Configuration.GetValue("Email:Enabled", false);
var emailProvider = builder.Configuration["Email:Provider"] ?? "Disabled";
var emailBaseUrl = builder.Configuration["Email:PublicBaseUrl"] ?? "";
var isCaptureProvider = emailProvider.Equals("Capture", StringComparison.OrdinalIgnoreCase);
var isSmtpProvider = emailProvider.Equals("Smtp", StringComparison.OrdinalIgnoreCase);
if (!isDevelopment && isCaptureProvider)
    throw new InvalidOperationException("Email:Provider=Capture is Development-only.");
if (!isDevelopment)
{
    if (!Uri.TryCreate(emailBaseUrl, UriKind.Absolute, out var publicBaseUri) ||
        publicBaseUri.Scheme != Uri.UriSchemeHttps ||
        publicBaseUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(publicBaseUri.Host, out var publicHostIp) && IPAddress.IsLoopback(publicHostIp)))
        throw new InvalidOperationException("Email:PublicBaseUrl must be an absolute HTTPS URL with a non-local host outside Development.");
}
if (emailEnabled && !isDevelopment && !isSmtpProvider)
    throw new InvalidOperationException("Enabled non-Development email delivery requires Email:Provider=Smtp.");
if (emailEnabled && emailProvider.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Email:Enabled=true requires an explicit email provider.");
if (emailEnabled && isSmtpProvider &&
    (demoMode || builder.Configuration.GetValue<DateTime?>("Email:ActivationUtc") is null))
    throw new InvalidOperationException("SMTP activation requires DemoMode=false and a reviewed Email:ActivationUtc boundary.");
if (emailEnabled && isSmtpProvider && !isDevelopment)
{
    var smtpHost = builder.Configuration["Email:SmtpHost"] ?? Environment.GetEnvironmentVariable("EHGEZLY_SMTP_HOST");
    var smtpUser = builder.Configuration["Email:SmtpUsername"] ?? Environment.GetEnvironmentVariable("EHGEZLY_SMTP_USERNAME");
    var smtpPassword = builder.Configuration["Email:SmtpPassword"] ?? Environment.GetEnvironmentVariable("EHGEZLY_SMTP_PASSWORD");
    var fromAddress = builder.Configuration["Email:FromAddress"];
    var useTls = builder.Configuration.GetValue("Email:UseTls", true);
    var smtpPort = builder.Configuration.GetValue("Email:SmtpPort", 587);
    var smtpTimeout = builder.Configuration.GetValue("Email:TimeoutSeconds", 15);
    var loopbackHost = string.Equals(smtpHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(smtpHost, out var smtpIp) && IPAddress.IsLoopback(smtpIp));
    var allowLocalPlain = builder.Configuration.GetValue("Email:AllowInsecureLocalSmtp", false) && loopbackHost;
    if (string.IsNullOrWhiteSpace(smtpHost) || string.IsNullOrWhiteSpace(smtpUser) ||
        string.IsNullOrWhiteSpace(smtpPassword) || string.IsNullOrWhiteSpace(fromAddress) ||
        !System.Net.Mail.MailAddress.TryCreate(fromAddress, out _) || smtpPort is < 1 or > 65535 ||
        smtpTimeout is < 1 or > 120 || (!useTls && !allowLocalPlain) ||
        LooksPlaceholder(smtpUser) || LooksPlaceholder(smtpPassword))
        throw new InvalidOperationException("Enabled SMTP delivery requires valid host/port/credentials/from-address, TLS for non-loopback hosts, and non-placeholder secrets.");
}
if (isSmtpProvider)
    builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
else if (isCaptureProvider && isDevelopment)
    builder.Services.AddSingleton<IEmailSender, CaptureEmailSender>();
else
    builder.Services.AddSingleton<IEmailSender, DisabledEmailSender>();

// Persist Data Protection keys across restarts. The directory must be writable only by the
// service account and included in encrypted, access-controlled backups.
var keysDirectory = builder.Configuration["DataProtection:KeysDirectory"] ??
    Path.Combine(builder.Environment.ContentRootPath, "data-protection-keys");
Directory.CreateDirectory(keysDirectory);
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
    .SetApplicationName("EhGezly");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 2 * 1024 * 1024);

// SQLite is the validated Round 3 migration provider. SQL Server requires its own baseline.
var provider = builder.Configuration["Database:Provider"] ?? "Sqlite";
var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? "Data Source=ehgezly.db";
builder.Services.AddDbContext<AppDbContext>(options =>
{
    if (string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase))
        options.UseSqlServer(connectionString);
    else
        options.UseSqlite(connectionString).AddInterceptors(new SqlitePragmaInterceptor());
});

builder.Services.AddOptions<QueueWaitEstimateOptions>()
    .Bind(builder.Configuration.GetSection("Queue:WaitEstimate"))
    .Validate(value => { QueueWaitEstimateService.Validate(value); return true; },
        "Invalid Queue:WaitEstimate configuration.")
    .ValidateOnStart();
builder.Services.AddScoped<QueueWaitEstimateService>();
builder.Services.AddOptions<QueueDisplayOptions>()
    .Bind(builder.Configuration.GetSection("Queue:Display"))
    .Validate(value => { QueueDisplayOptions.Validate(value); return true; },
        "Invalid Queue:Display configuration.")
    .ValidateOnStart();
builder.Services.AddSingleton<QueueDisplayConnections>();
builder.Services.AddScoped<QueueDisplayService>();

// Fail fast outside Development if the JWT signing key is missing, the committed dev
// default, or too short to be safe (HMAC-SHA256 wants >= 32 bytes = 256 bits).
if (!isDevelopment)
{
    var configuredKey = builder.Configuration["Jwt:Key"];
    if (IsWeakJwtKey(configuredKey))
        throw new InvalidOperationException(
            "Jwt:Key is missing, is a placeholder/development default, is too short, or has too little variety. Use a strong non-placeholder secret of at least 32 characters outside Development.");
}

var jwtKey = builder.Configuration["Jwt:Key"]
    ?? throw new InvalidOperationException("Jwt:Key is not configured");
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    // Round 6E: purpose-specific waiting-room display scheme (opaque egdisp_ tokens only).
    .AddScheme<AuthenticationSchemeOptions, QueueDisplayAuthenticationHandler>(
        QueueDisplayAuthentication.Scheme, _ => { })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "EhGezly",
            ValidAudience = builder.Configuration["Jwt:Audience"] ?? "EhGezly",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
        };
        // Deactivating a user takes effect immediately, not when their JWT expires.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                // Browsers cannot set Authorization headers on WebSocket/SSE handshakes;
                // the SignalR client sends the JWT as access_token on the hub path only.
                var accessToken = ctx.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken) &&
                    ctx.HttpContext.Request.Path.StartsWithSegments("/hubs/queue"))
                    ctx.Token = accessToken;
                return Task.CompletedTask;
            },
            OnTokenValidated = async ctx =>
            {
                var db = ctx.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                var id = int.TryParse(ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : 0;
                var active = await db.Users.Where(u => u.UserID == id).Select(u => (bool?)u.IsActive).FirstOrDefaultAsync();
                if (active != true) ctx.Fail("Account is inactive");
            }
        };
    });
builder.Services.AddAuthorization();
// Fixed-window rate limit for credential endpoints: 10 requests / 5 minutes per client IP.
// Applied with [EnableRateLimiting("auth")] on login, forgot-password and reset-password.
// Rejections are audited (sanitized, throttled per IP+endpoint to avoid 429-loop log spam).
var rateLimitAuditSeen = new Dictionary<string, DateTime>();
builder.Services.AddRateLimiter(options =>
{
    // Defaults are the production values (10 requests / 5 minutes per IP); overridable by config for test harnesses.
    var authPermitLimit = builder.Configuration.GetValue("RateLimit:Auth:PermitLimit", 10);
    var authWindowSeconds = builder.Configuration.GetValue("RateLimit:Auth:WindowSeconds", 300);
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        factory: _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = authPermitLimit,
            Window = TimeSpan.FromSeconds(authWindowSeconds),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("public-contact", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("RateLimit:PublicContact:PermitLimit", 5),
            Window = TimeSpan.FromSeconds(builder.Configuration.GetValue("RateLimit:PublicContact:WindowSeconds", 300)),
            QueueLimit = 0, AutoReplenishment = true
        }));
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (ctx, ct) =>
    {
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            ctx.HttpContext.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await ctx.HttpContext.Response.WriteAsJsonAsync(new { error = "rate_limited" }, ct);
        try
        {
            var http = ctx.HttpContext;
            var path = (http.Request.Path.Value ?? "").ToLowerInvariant();
            if (path.StartsWith("/api/auth/", StringComparison.Ordinal))
            {
                var endpoint = path switch
                {
                    "/api/auth/login" => "login",
                    "/api/auth/forgot-password" => "forgot_password",
                    "/api/auth/reset-password" => "reset_password",
                    "/api/auth/register" => "register",
                    _ => "auth"
                };
                var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var now = DateTime.UtcNow;
                var throttleKey = $"{ip}:{endpoint}";
                // One audit row per IP+endpoint per minute: enough to detect abuse, never polling spam.
                bool record;
                lock (rateLimitAuditSeen)
                {
                    foreach (var stale in rateLimitAuditSeen.Where(x => now - x.Value >= TimeSpan.FromMinutes(1)).Select(x => x.Key).ToArray())
                        rateLimitAuditSeen.Remove(stale);
                    record = !rateLimitAuditSeen.ContainsKey(throttleKey);
                    // Bounded memory even during many distinct-IP rejections.
                    if (rateLimitAuditSeen.Count >= 4096) rateLimitAuditSeen.Remove(rateLimitAuditSeen.MinBy(x => x.Value).Key);
                    if (record) rateLimitAuditSeen[throttleKey] = now;
                }
                if (record)
                {
                    using var scope = http.RequestServices.CreateScope();
                    var auditDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var auditLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Audit");
                    var audit = new AuditService(auditDb, http.User, http.TraceIdentifier, ip, auditLogger);
                    var entry = audit.RecordAnonymous(AuditActions.RateLimited, "AuthEndpoint", endpoint,
                        AuditOutcomes.Denied,
                        new Dictionary<string, object?> { ["endpoint"] = endpoint, ["errorCode"] = "rate_limited" });
                    await audit.TrySaveStandaloneAsync(entry);
                }
            }
        }
        catch (Exception ex)
        {
            // Never silent: a failure to record the rate-limit audit event is logged as an error.
            ctx.HttpContext.RequestServices.GetService<ILoggerFactory>()?
                .CreateLogger("Audit").LogError("Rate-limit audit write failed ({ExceptionType})", ex.GetType().Name);
        }
    };
});
// In-process timer that releases expired pending-payment holds (Hangfire stand-in).
builder.Services.AddHostedService<HoldExpiryService>();
// Daily rolling sync so the generated +30 day session window keeps advancing.
builder.Services.AddHostedService<SessionSyncHostedService>();
// Durable email delivery is disabled unless Email:Enabled=true. It never runs when BackgroundJobs=false.
builder.Services.AddSingleton<NotificationDeliveryService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NotificationDeliveryService>());
builder.Services.AddHostedService<AppointmentReminderService>();
// Round 6B: authenticated queue realtime (single-instance in-process fan-out; DB stays authoritative).
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = false;
    options.MaximumReceiveMessageSize = 32 * 1024;
});
builder.Services.AddSingleton<QueueUpdatePublisher>();
builder.Services.AddSingleton<IQueueUpdatePublisher>(sp => sp.GetRequiredService<QueueUpdatePublisher>());
builder.Services.AddHostedService<QueueRealtimeDispatcher>();
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Eh Gezly API — احجزلي",
        Version = "v1",
        Description = "Enterprise medical booking platform (V2.1 database design)."
    });
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization", Type = SecuritySchemeType.Http,
        Scheme = "bearer", BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste the JWT returned by /api/auth/login"
    });
    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        { new OpenApiSecuritySchemeReference("Bearer", document), new List<string>() }
    });
});
var configuredOrigins = (builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
    .Select(x => x.TrimEnd('/')).ToArray();
if (!isDevelopment && (configuredOrigins.Length == 0 || configuredOrigins.Any(x =>
    !Uri.TryCreate(x, UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
    origin.GetLeftPart(UriPartial.Authority) != x || x.Contains('*'))))
    throw new InvalidOperationException("Cors:AllowedOrigins must contain explicit HTTPS origins outside Development.");
builder.Services.AddCors(options => options.AddPolicy("app", policy =>
{
    var origins = isDevelopment
        ? (configuredOrigins.Length > 0 ? configuredOrigins : ["http://localhost:5173", "http://127.0.0.1:5173"])
        : configuredOrigins;
    if (origins.Length > 0) policy.WithOrigins(origins);
    else if (!isDevelopment)
        throw new InvalidOperationException("Cors:AllowedOrigins must contain at least one explicit production origin.");
    policy.WithHeaders("Authorization", "Content-Type", "Accept", "X-Requested-With", "X-SignalR-User-Agent")
        .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS").AllowCredentials();
}));

var trustedProxyStrings = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
var trustedNetworkStrings = builder.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [];
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = builder.Configuration.GetValue("ForwardedHeaders:ForwardLimit", 1);
    options.RequireHeaderSymmetry = true;
    // Trust only explicitly configured proxies/networks; never rely on framework loopback defaults.
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
    foreach (var text in trustedProxyStrings)
        if (IPAddress.TryParse(text, out var ip)) options.KnownProxies.Add(ip);
        else throw new InvalidOperationException("ForwardedHeaders:KnownProxies contains an invalid IP address.");
    foreach (var text in trustedNetworkStrings)
        if (System.Net.IPNetwork.TryParse(text, out var network)) options.KnownIPNetworks.Add(network);
        else throw new InvalidOperationException("ForwardedHeaders:KnownNetworks contains an invalid network.");
});

// Schema is owned by EF Core migrations; seed data runs only after the schema is verified current.
// Development applies pending migrations on startup by default; all other environments require an
// explicit migration (Database:MigrateOnStartup=false) and fail fast when migrations are pending.
var migrateOnStartup = builder.Configuration.GetValue<bool?>("Database:MigrateOnStartup")
    ?? isDevelopment;
var seedDemoData = demoMode && isDevelopment;

overrideServices?.Invoke(builder.Services);
var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var applied = await DatabaseMigrator.InitializeAsync(db, migrateOnStartup, seedDemoData);
    if (applied.Length > 0)
    {
        var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseMigrator");
        log.LogInformation("Applied pending EF Core migration(s): {Migrations}", string.Join(", ", applied));
    }

    // Optional one-time, idempotent startup bootstrap. Credentials are read only from process environment.
    if (builder.Configuration.GetValue("AdminBootstrap:Enabled", false))
    {
        if (isDevelopment)
            throw new InvalidOperationException("AdminBootstrap is not intended for Development.");
        var result = await AdminBootstrap.EnsureAdminAsync(db,
            Environment.GetEnvironmentVariable("EHGEZLY_BOOTSTRAP_ADMIN_EMAIL"),
            Environment.GetEnvironmentVariable("EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD"),
            Environment.GetEnvironmentVariable("EHGEZLY_BOOTSTRAP_ADMIN_NAME"),
            Environment.GetEnvironmentVariable("EHGEZLY_BOOTSTRAP_ADMIN_PHONE"));
        if (result.Created)
            scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("AdminBootstrap")
                .LogWarning("Initial PlatformAdmin account provisioned; remove bootstrap environment variables and disable AdminBootstrap.");
    }
}

app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self' ws: wss:; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
        if (!isDevelopment && context.Request.IsHttps)
            headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        return Task.CompletedTask;
    });
    await next();
});
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var exception = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("UnhandledException")
        .LogError("Unhandled request exception {ExceptionType} correlation {CorrelationId}",
            exception?.GetType().Name ?? "Unknown", context.TraceIdentifier);
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    context.Response.ContentType = "application/json";
    await context.Response.WriteAsJsonAsync(new { error = "internal_error", correlationId = context.TraceIdentifier });
}));
app.UseCors("app");
if (isDevelopment)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Lightweight liveness/readiness probe: 200 {"status":"ok","db":"ok","utc":...} or 503 degraded.
app.MapGet("/api/health", async (AppDbContext db) =>
{
    bool dbOk;
    try
    {
        dbOk = await db.Database.CanConnectAsync();
    }
    catch
    {
        dbOk = false;
    }
    var utc = DateTime.UtcNow.ToString("O");
    var lastSync = SchedulingService.LastSyncUtc?.ToString("O");
    return dbOk
        ? Results.Ok(new { status = "ok", db = "ok", utc, lastSessionSyncUtc = lastSync })
        : Results.Json(new { status = "degraded", db = "error", utc, lastSessionSyncUtc = lastSync },
            statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();

app.MapGet("/api/admin/notification-delivery", async (AppDbContext db, NotificationDeliveryService delivery,
    IOptions<EmailOptions> email, IConfiguration config) =>
{
    var now = DateTime.UtcNow;
    var pending = await db.NotificationOutbox.CountAsync(x => x.Status == "Pending");
    var processing = await db.NotificationOutbox.CountAsync(x => x.Status == "Processing");
    var deadLetter = await db.NotificationOutbox.CountAsync(x => x.Status == "DeadLetter");
    var oldest = await db.NotificationOutbox.Where(x => x.Status == "Pending")
        .OrderBy(x => x.CreatedAtUtc).Select(x => (DateTime?)x.CreatedAtUtc).FirstOrDefaultAsync();
    return Results.Ok(new
    {
        pending, processing, deadLetter,
        oldestPendingAgeSeconds = oldest is null ? (double?)null : Math.Max(0, (now - oldest.Value).TotalSeconds),
        lastSuccessfulDeliveryUtc = delivery.LastSuccessUtc,
        lastErrorCode = delivery.LastErrorCode,
        lastAttemptUtc = delivery.LastAttemptUtc,
        attempts = delivery.AttemptCount,
        delivered = delivery.SentCount,
        retries = delivery.RetryCount,
        lastSuccessfulIterationUtc = delivery.LastIterationUtc,
        emailEnabled = email.Value.Enabled,
        backgroundJobsEnabled = config.GetValue("BackgroundJobs", true)
    });
}).RequireAuthorization(policy => policy.RequireRole("PlatformAdmin"));

// Serve the built React app from wwwroot (after `npm run build` copies dist there),
// so a single `dotnet run` serves API + frontend. /api misses stay JSON 404s.
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();
app.MapHub<QueueHub>("/hubs/queue");
app.MapFallback(async context =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsJsonAsync(new { error = "Not found" });
        return;
    }
    var index = Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html");
    if (File.Exists(index))
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(index);
    }
    else
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsync(
            "Eh Gezly API is running. Build the frontend (npm run build) or use npm run dev. Swagger: /swagger");
    }
});

return app;
}

private static bool LooksPlaceholder(string? value)
{
    if (string.IsNullOrWhiteSpace(value)) return true;
    var upper = value.ToUpperInvariant();
    return upper.Contains("REPLACE") || upper.Contains("CHANGE-ME") || upper.Contains("CHANGE_ME") ||
        upper.Contains("CHANGEME") || upper.Contains("PLACEHOLDER") || upper.Contains("DEV-ONLY") ||
        upper.Contains("EXAMPLE") || upper.Contains("YOUR_SECRET") || upper.Contains("YOUR-SECRET");
}

private static bool IsWeakJwtKey(string? key)
{
    if (string.IsNullOrWhiteSpace(key) || key.Length < 32 || LooksPlaceholder(key)) return true;
    return key.Distinct().Count() < 8;
}
}
