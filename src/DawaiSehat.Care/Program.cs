using DawaiSehat.Care;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Data.Outbox;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Adherence;
using DawaiSehat.Care.Features.Alerts;
using DawaiSehat.Care.Features.Retention;
using DawaiSehat.Care.Features.Auth;
using DawaiSehat.Care.Features.Medications;
using DawaiSehat.Care.Features.Patients;
using DawaiSehat.Care.Features.Today;
using DawaiSehat.Care.Messaging;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

builder.Services.AddOpenApi();
builder.Services.AddDashboardCors(); // only used when Cors:AllowedOrigins is set (see below)
builder.Services.AddSingleton(TimeProvider.System);

// ValidateOnStart: a missing or short signing key stops the app at start, instead of failing at the first login.
builder.Services.AddOptions<JwtOptions>()
    .Bind(builder.Configuration.GetSection("Jwt"))
    .ValidateOnStart();
// WHY also check here: ValidateOnStart only fails when app.Run() starts the host, which happens on the entry-point
// thread AFTER builder.Build() has already handed the host to WebApplicationFactory. In tests the factory thread
// can then read the host's services after the failed start has disposed them (ObjectDisposedException instead of the
// real error). This callback runs inside Build() with the final configuration, so it fails first, every time.
builder.Host.ConfigureServices((context, _) =>
{
    var jwt = context.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
    if (JwtOptions.Validate(jwt) is { } error) throw new InvalidOperationException(error);

    // Patients default to Asia/Karachi. A Linux image without tzdata cannot resolve it: better to stop at start
    // with a clear message than to return 400 "invalid time zone" to every caregiver.
    if (TimeZones.CheckDefaultResolves() is { } zoneError) throw new InvalidOperationException(zoneError);

    // Same reason as the Jwt check: with WhatsApp:UseFake=false a missing Meta setting must fail inside Build().
    var whatsapp = context.Configuration.GetSection("WhatsApp").Get<WhatsappOptions>() ?? new WhatsappOptions();
    if (WhatsappOptions.Validate(whatsapp) is { } whatsappError) throw new InvalidOperationException(whatsappError);

    // Same reason: a negative rate-limit number or an unreadable proxy address must stop the start with a clear message.
    var limits = context.Configuration.GetSection(RateLimitingOptions.SectionName).Get<RateLimitingOptions>() ?? new RateLimitingOptions();
    if (RateLimitingOptions.Validate(limits) is { } limitError) throw new InvalidOperationException(limitError);
    if (ForwardedHeadersSetup.IsConfigured(context.Configuration)) ForwardedHeadersSetup.BuildOptions(context.Configuration);
});
builder.Services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>(); // the rules, with a clear message
builder.Services.AddSingleton<JwtTokenFactory>();

// Readiness probe (/health/ready): checks the database connection only.
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database", tags: [Microsoft.Extensions.Hosting.Extensions.ReadyTag]);

// Each service has its own database (care_db). Aspire injects ConnectionStrings:care-db;
// without Aspire, set it with dotnet user-secrets (it contains a password).
builder.Services.AddDbContext<CareDbContext>((sp, options) =>
    options.UseNpgsql(sp.GetRequiredService<IConfiguration>().GetConnectionString("care-db")
        ?? throw new InvalidOperationException("ConnectionStrings:care-db is not set. Run through the AppHost, or use dotnet user-secrets.")));

// Identity Core = password hashing, password rules and lockout, without roles or login pages.
builder.Services.AddIdentityCore<Caregiver>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 8;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireNonAlphanumeric = false;
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<CareDbContext>();

// The JWT settings are read through IOptions when the first request arrives (not here), so tests and
// deployments can set them after this line runs.
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>>((bearer, jwt) =>
    {
        bearer.MapInboundClaims = false; // keep the claim name "sub" instead of a long Microsoft name
        bearer.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Value.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Value.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = JwtTokenFactory.SigningKey(jwt.Value),
            ValidateLifetime = true,
            // The default skew is 5 minutes, so a token would live 5 minutes longer than Jwt:ExpiresMinutes.
            ClockSkew = TimeSpan.FromSeconds(30),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddCareRateLimiting(); // fixed-window limits; the numbers are in the RateLimiting section

// The outbox publisher sends saved events to Kafka. Without ConnectionStrings:kafka it stays off and the app still runs.
var publisherOn = builder.Services.AddOutboxPublisher(builder.Configuration);

// Reads missed-dose and unwell events from Reminder (topic doses) and alerts the caregiver. Off without ConnectionStrings:kafka.
builder.Services.AddCareWhatsapp(builder.Configuration);
var alertsOn = builder.Services.AddAlerts(builder.Configuration);

// Deletes old rows (sent outbox rows, processed events, dose status, alerts). Off without a database or with Retention:Enabled=false.
builder.Services.AddRetention(builder.Configuration);

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapDefaultEndpoints(); // /health/live and /health/ready always; /health and /alive in Development (see ServiceDefaults)

// Real client address behind the load balancer, from X-Forwarded-For, but only from configured proxies. First, so the
// rate limiter sees the real address. Not added at all without a configured proxy (an empty list would trust everyone).
if (ForwardedHeadersSetup.IsConfigured(app.Configuration))
{
    app.UseForwardedHeaders(ForwardedHeadersSetup.BuildOptions(app.Configuration));
}

// CORS only when origins are configured. Before UseHttpsRedirection and authentication: a browser preflight (OPTIONS)
// carries no token and must be answered before the token check, and must not be redirected.
if (CorsSetup.AllowedOrigins(app.Configuration).Length > 0)
{
    app.UseCors(CorsSetup.PolicyName);
}

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseRateLimiter(); // after authentication: the caregiver id (JWT sub) is known; login and signup are limited by IP
app.UseAuthorization();

app.MapGet("/", () => "Dawai Sehat Care is running");
app.MapAuth();
app.MapPatients();
app.MapMedications();
app.MapAlerts();
app.MapToday();
app.MapAdherence();

var hasDatabase = !string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("care-db"));
var migrateOnly = args.Contains("--migrate");

// --migrate is a one-shot deployment step. Without a database it must fail loudly, never fall through
// to starting the web server (a deploy script would hang waiting for it to exit).
DatabaseStartup.EnsureConnectionString(hasDatabase, migrateOnly, app.Environment.IsDevelopment());

if (!publisherOn)
{
    app.Logger.LogWarning("ConnectionStrings:kafka is not set: events stay in the outbox and are NOT sent to Kafka. Run through the AppHost.");
}

if (!alertsOn)
{
    app.Logger.LogWarning("ConnectionStrings:kafka is not set: missed-dose and unwell events from Reminder are NOT received, so no caregiver alerts are made. Run through the AppHost.");
}

// Behind the load balancer without a known proxy every user would share one login bucket (see docs/deployment-handoff.md).
if (app.Environment.IsProduction() && !ForwardedHeadersSetup.IsConfigured(app.Configuration))
{
    app.Logger.LogWarning("ForwardedHeaders:KnownProxies and KnownNetworks are both empty: the client address is the direct caller. Behind a load balancer all users then share one login and signup limit. Set the balancer's address.");
}

if (!hasDatabase)
{
    app.Logger.LogWarning("ConnectionStrings:care-db is not set: signup and login will fail. Run through the AppHost.");
}

// Migrations: `dotnet run -- --migrate` applies them and exits (the separate deployment step).
// In Development they are also applied at startup, so a fresh database just works.
// If the service starts in production BEFORE --migrate has run, signup and login return 500 ("relation does not exist"),
// like Reminder. Run --migrate first. See docs/deployment-handoff.md.
if (hasDatabase && (migrateOnly || app.Environment.IsDevelopment()))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<CareDbContext>().Database.MigrateAsync();
    if (migrateOnly) return;
}

app.Run();

// Makes Program visible to WebApplicationFactory in DawaiSehat.Care.Tests.
public partial class Program { }
