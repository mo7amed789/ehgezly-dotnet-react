using System.Security.Claims;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using EhGezly.Api.Data;
using EhGezly.Api.Hubs;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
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
if (demoMode)
{
    // B-17: demo logins grant PlatformAdmin; never expose them beyond loopback.
    var urls = builder.Configuration["Urls"] ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "";
    foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (!Uri.TryCreate(url.Replace("*", "0.0.0.0").Replace("+", "0.0.0.0"), UriKind.Absolute, out var uri) ||
            !(uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
              (IPAddress.TryParse(uri.Host, out var hostIp) && IPAddress.IsLoopback(hostIp))))
            throw new InvalidOperationException("DemoMode=true requires loopback-only URLs (B-17).");
    }
}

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
var keysDirectory = Path.GetFullPath(builder.Configuration["DataProtection:KeysDirectory"] ??
    Path.Combine(builder.Environment.ContentRootPath, "data-protection-keys"));
var webRootFull = Path.GetFullPath(builder.Environment.WebRootPath ??
    Path.Combine(builder.Environment.ContentRootPath, "wwwroot"));
if (keysDirectory.Equals(webRootFull, StringComparison.OrdinalIgnoreCase) ||
    keysDirectory.StartsWith(webRootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("DataProtection:KeysDirectory must not be inside the web root.");
Directory.CreateDirectory(keysDirectory);
if (!OperatingSystem.IsWindows())
{
    try { File.SetUnixFileMode(keysDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    catch { /* best effort; deployment ACLs remain authoritative */ }
}
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
    .SetApplicationName("EhGezly");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 2 * 1024 * 1024);

// B-25 + SQLite-only decision: unknown providers fail fast instead of silently
// falling back to a relative-path SQLite file.
var provider = builder.Configuration["Database:Provider"] ?? "Sqlite";
if (!string.Equals(provider, "Sqlite", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException(
        $"Database:Provider '{provider}' is not supported; this build is SQLite-only.");
var connectionString = builder.Configuration.GetConnectionString("Default");
if (string.IsNullOrWhiteSpace(connectionString))
{
    if (!isDevelopment)
        throw new InvalidOperationException("ConnectionStrings:Default must be configured explicitly outside Development.");
    connectionString = "Data Source=ehgezly.db";
}
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(connectionString).AddInterceptors(new SqlitePragmaInterceptor()));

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

// B-20: >=64-byte base64 key or >=64-char high-entropy key; placeholders rejected in
// every environment. Empty key is allowed only for Development+DemoMode, where an
// ephemeral per-run key is generated (sessions die on restart).
var ephemeralJwtKey = false;
if (string.IsNullOrWhiteSpace(builder.Configuration["Jwt:Key"]))
{
    if (!(isDevelopment && demoMode))
        throw new InvalidOperationException(
            "Jwt:Key is not configured. Set a strong secret (>=64 random bytes, base64) via environment/secret store.");
    builder.Configuration["Jwt:Key"] = AuthCookies.EphemeralKey();
    ephemeralJwtKey = true;
}
else if (!AuthCookies.IsStrongKey(builder.Configuration["Jwt:Key"]))
{
    throw new InvalidOperationException(
        "Jwt:Key is a placeholder or too weak. Use >=64 random bytes (base64) or a >=64-character high-entropy secret.");
}
var jwtKeyBytes = AuthCookies.JwtKeyBytes(builder.Configuration);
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
            IssuerSigningKey = new SymmetricSecurityKey(jwtKeyBytes),
            ClockSkew = TimeSpan.FromMinutes(1),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
        };
        // Deactivating a user takes effect immediately, not when their JWT expires.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                // Cookie transport (contracts): no access_token query acceptance anywhere
                // (B-20/B-37). Bearer header still works for non-browser clients.
                if (string.IsNullOrEmpty(ctx.Request.Headers.Authorization.ToString()) &&
                    ctx.Request.Cookies.TryGetValue(AuthCookies.CookieName, out var cookieToken) &&
                    !string.IsNullOrEmpty(cookieToken))
                    ctx.Token = cookieToken;
                return Task.CompletedTask;
            },
            OnTokenValidated = async ctx =>
            {
                // B-02: deactivation and security-stamp rotation revoke tokens immediately.
                var db = ctx.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                var id = int.TryParse(ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ? uid : 0;
                var row = await db.Users.Where(u => u.UserID == id)
                    .Select(u => new { u.IsActive, u.SecurityStamp }).FirstOrDefaultAsync();
                var stamp = ctx.Principal?.FindFirstValue("sst");
                if (row is null || !row.IsActive ||
                    string.IsNullOrEmpty(stamp) ||
                    !string.Equals(stamp, row.SecurityStamp, StringComparison.Ordinal))
                    ctx.Fail("Session revoked");
            }
        };
    });
builder.Services.AddAuthorization(options =>
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
// Fixed-window rate limit for credential endpoints: 10 requests / 5 minutes per client IP.
// Applied with [EnableRateLimiting("auth")] on login, forgot-password and reset-password.
// Rejections are audited (sanitized, throttled per IP+endpoint to avoid 429-loop log spam).
var rateLimitAuditSeen = new Dictionary<string, DateTime>();
builder.Services.AddRateLimiter(options =>
{
    // B-03: partition by subnet (IPv6 /64) so address rotation inside a prefix
    // does not mint fresh buckets; per-account lockout lives in AuthController.
    static string PartitionKey(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null) return "unknown";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var bytes = ip.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return new IPAddress(bytes).ToString() + "/64";
        }
        return ip.ToString();
    }
    static int ClampLimit(int value, int fallback) => value is >= 1 and <= 100000 ? value : fallback;
    static int ClampWindow(int value, int fallback) => value is >= 1 and <= 86400 ? value : fallback;

    // B-22: global limiter for every endpoint (health/static get their own treatment).
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.Request.Path.StartsWithSegments("/api/health")
            ? RateLimitPartition.GetNoLimiter("health")
            : RateLimitPartition.GetSlidingWindowLimiter(PartitionKey(context), _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = ClampLimit(builder.Configuration.GetValue("RateLimit:Global:PermitLimit", 600), 600),
                Window = TimeSpan.FromSeconds(ClampWindow(builder.Configuration.GetValue("RateLimit:Global:WindowSeconds", 60), 60)),
                SegmentsPerWindow = 6, QueueLimit = 0, AutoReplenishment = true
            }));
    var authPermitLimit = ClampLimit(builder.Configuration.GetValue("RateLimit:Auth:PermitLimit", 10), 10);
    var authWindowSeconds = ClampWindow(builder.Configuration.GetValue("RateLimit:Auth:WindowSeconds", 300), 300);
    // Low-6: sliding window, so 2x bursts across a fixed-window boundary are impossible.
    options.AddPolicy("auth", context => RateLimitPartition.GetSlidingWindowLimiter(
        partitionKey: PartitionKey(context),
        factory: _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = authPermitLimit,
            Window = TimeSpan.FromSeconds(authWindowSeconds),
            SegmentsPerWindow = 5,
            QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("public-contact", context => RateLimitPartition.GetSlidingWindowLimiter(
        PartitionKey(context),
        _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = ClampLimit(builder.Configuration.GetValue("RateLimit:PublicContact:PermitLimit", 5), 5),
            Window = TimeSpan.FromSeconds(ClampWindow(builder.Configuration.GetValue("RateLimit:PublicContact:WindowSeconds", 300), 300)),
            SegmentsPerWindow = 5, QueueLimit = 0, AutoReplenishment = true
        }));
    // B-37: pairing-code guessing and display snapshot polling get tight limits.
    options.AddPolicy("display-pair", context => RateLimitPartition.GetSlidingWindowLimiter(
        PartitionKey(context),
        _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = ClampLimit(builder.Configuration.GetValue("RateLimit:DisplayPair:PermitLimit", 10), 10),
            Window = TimeSpan.FromSeconds(ClampWindow(builder.Configuration.GetValue("RateLimit:DisplayPair:WindowSeconds", 300), 300)),
            SegmentsPerWindow = 5, QueueLimit = 0, AutoReplenishment = true
        }));
    options.AddPolicy("health", context => RateLimitPartition.GetFixedWindowLimiter(
        PartitionKey(context),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = ClampLimit(builder.Configuration.GetValue("RateLimit:Health:PermitLimit", 120), 120),
            Window = TimeSpan.FromSeconds(60), QueueLimit = 0, AutoReplenishment = true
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
builder.Services.AddSingleton<QueueConnectionRegistry>();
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
    policy.WithHeaders("Authorization", "Content-Type", "Accept", "X-Requested-With", "X-SignalR-User-Agent", "X-EhGezly-Client", "X-Auth-Mode")
        .WithExposedHeaders("X-Total-Count", "Retry-After")
        .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS").AllowCredentials();
}));

var trustedProxyStrings = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
var trustedNetworkStrings = builder.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [];
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = Math.Clamp(builder.Configuration.GetValue("ForwardedHeaders:ForwardLimit", 1), 1, 5);
    options.RequireHeaderSymmetry = true;
    // Trust only explicitly configured proxies/networks; never rely on framework loopback defaults.
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
    foreach (var text in trustedProxyStrings)
        if (IPAddress.TryParse(text, out var ip)) options.KnownProxies.Add(ip);
        else throw new InvalidOperationException("ForwardedHeaders:KnownProxies contains an invalid IP address.");
    foreach (var text in trustedNetworkStrings)
    {
        if (!System.Net.IPNetwork.TryParse(text, out var network))
            throw new InvalidOperationException("ForwardedHeaders:KnownNetworks contains an invalid network.");
        // B-21: an over-broad trusted network lets anyone spoof X-Forwarded-For.
        var minPrefix = network.BaseAddress.AddressFamily ==
            System.Net.Sockets.AddressFamily.InterNetworkV6 ? 32 : 8;
        if (network.PrefixLength < minPrefix)
            throw new InvalidOperationException(
                "ForwardedHeaders:KnownNetworks is too broad; trust only your proxy subnet.");
        options.KnownIPNetworks.Add(network);
    }
});

// Schema is owned by EF Core migrations; seed data runs only after the schema is verified current.
// Development applies pending migrations on startup by default; all other environments require an
// explicit migration (Database:MigrateOnStartup=false) and fail fast when migrations are pending.
var migrateOnStartup = builder.Configuration.GetValue<bool?>("Database:MigrateOnStartup")
    ?? isDevelopment;
var seedDemoData = demoMode && isDevelopment &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Demo:Password"]);

overrideServices?.Invoke(builder.Services);
var app = builder.Build();

if (ephemeralJwtKey)
    app.Logger.LogWarning("Jwt:Key empty in Development+DemoMode: using an ephemeral per-run signing key; sessions die on restart.");
if (demoMode && isDevelopment && string.IsNullOrWhiteSpace(builder.Configuration["Demo:Password"]))
    app.Logger.LogWarning("Demo:Password not configured: demo users are not seeded.");
if (!isDevelopment && trustedProxyStrings.Length == 0 && trustedNetworkStrings.Length == 0)
    app.Logger.LogWarning("No ForwardedHeaders KnownProxies/KnownNetworks configured: behind a proxy, rate limiting and audit IPs will see the proxy address. Configure the proxy subnet explicitly.");

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var applied = await DatabaseMigrator.InitializeAsync(db, migrateOnStartup, seedDemoData,
        configuration: builder.Configuration, isDevelopment: isDevelopment);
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
// B-21: HTTPS enforcement is config-gated (TLS terminates at Kestrel or the proxy).
// Set Https:RequireHttps=true when Kestrel serves TLS directly or the proxy passes
// X-Forwarded-Proto; HSTS follows outside Development.
var requireHttps = builder.Configuration.GetValue("Https:RequireHttps", false);
if (requireHttps && !isDevelopment) app.UseHttpsRedirection();
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        // B-26: reset links carry the token in the fragment; never leak a referrer there.
        headers["Referrer-Policy"] = context.Request.Path.StartsWithSegments("/reset-password")
            ? "no-referrer" : "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        // Low-7: connect-src 'self' (same-origin ws/wss included); https: images for doctor photos.
        headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob: https:; font-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
        if (context.Request.Path.StartsWithSegments("/api") ||
            context.Request.Path.StartsWithSegments("/hubs"))
        {
            // B-26: authenticated API responses must never be cached by browsers/proxies.
            headers["Cache-Control"] = "no-store";
            headers["Pragma"] = "no-cache";
        }
        if (!isDevelopment && (context.Request.IsHttps || requireHttps) &&
            builder.Configuration.GetValue("Https:EnableHsts", true))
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
    context.Response.ContentType = "application/json";
    if (exception is ApiException api)
    {
        context.Response.StatusCode = api.Status;
        await context.Response.WriteAsJsonAsync(new { error = api.Message, correlationId = context.TraceIdentifier });
        return;
    }
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new { error = "internal_error", correlationId = context.TraceIdentifier });
}));
app.UseCors("app");
if (isDevelopment)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
// Static frontend must be anonymous: FallbackPolicy would 401 every asset otherwise.
app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/api") &&
                   !ctx.Request.Path.StartsWithSegments("/hubs"),
    branch => { branch.UseDefaultFiles(); branch.UseStaticFiles(); });
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var isApi = path.StartsWithSegments("/api");
    // N-02: the gate covers SignalR negotiate/connect too — a temporary-password
    // account must not take staff queue subscriptions before changing it.
    // Display-token principals carry no "mcp" claim and are unaffected.
    var isHub = path.StartsWithSegments("/hubs");
    if ((isApi || isHub) && context.User.Identity?.IsAuthenticated == true)
    {
        // MustChangePassword gate (contracts): only me/change-password/logout.
        if (context.User.FindFirst("mcp")?.Value == "1" &&
            !path.Equals("/api/me", StringComparison.OrdinalIgnoreCase) &&
            !path.Equals("/api/auth/change-password", StringComparison.OrdinalIgnoreCase) &&
            !path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "password_change_required", code = "password_change_required" });
            return;
        }
        if (!isApi) { await next(); return; } // CSRF header rule below is API-only
        // CSRF: cookie-authenticated mutations must carry the client header;
        // Bearer requests are exempt (no ambient credential).
        var mutating = context.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE";
        var hasBearer = !string.IsNullOrEmpty(context.Request.Headers.Authorization.ToString());
        var hasCookie = context.Request.Cookies.ContainsKey(AuthCookies.CookieName);
        if (mutating && !hasBearer && hasCookie &&
            string.IsNullOrWhiteSpace(context.Request.Headers[AuthCookies.CsrfHeader].ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "csrf_header_required", code = "csrf_header_required" });
            return;
        }
    }
    await next();
});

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
    return dbOk
        ? Results.Ok(new { status = "ok" })
        : Results.Json(new { status = "degraded" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous().RequireRateLimiting("health");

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
        await context.Response.WriteAsync(isDevelopment
            ? "Eh Gezly API is running. Build the frontend (npm run build) or use npm run dev. Swagger: /swagger"
            : "Not found");
    }
}).AllowAnonymous();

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

}
