using DawaiSehat.Prescription;
using DawaiSehat.Prescription.Data;
using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Catalog;
using DawaiSehat.Prescription.Features.Embeddings;
using DawaiSehat.Prescription.Features.Extraction;
using DawaiSehat.Prescription.Features.Matching;
using DawaiSehat.Prescription.Features.Prescriptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

builder.Services.AddOpenApi();
builder.Services.AddDashboardCors(); // only used when Cors:AllowedOrigins is set

// Embeddings for the medicine catalog: fake (Embeddings:UseFake), Gemini (Gemini:ApiKey) or none. Never fails at start.
builder.Services.AddEmbeddings(builder.Configuration, builder.Environment);
builder.Services.AddScoped<CatalogSeeder>();

// Prescription photo reader: fake (PrescriptionReader:UseFake), Gemini (Gemini:ApiKey) or none. Never fails at start (UseFake in Production does).
builder.Services.AddPrescriptionReader(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(TimeProvider.System);
// Catalog matching of the read medicines (RAG): Gemini or spelling-only, see MatchingSetup.
builder.Services.AddMedicineMatching(builder.Configuration);

// ValidateOnStart: a missing or short signing key stops the app at start, instead of failing at the first request.
builder.Services.AddOptions<JwtOptions>()
    .Bind(builder.Configuration.GetSection("Jwt"))
    .ValidateOnStart();
// Also checked inside Build(), so the real error is thrown first (same reason as in Care: WebApplicationFactory in tests).
builder.Host.ConfigureServices((context, _) =>
{
    var jwt = context.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
    if (JwtOptions.Validate(jwt) is { } error) throw new InvalidOperationException(error);
});
builder.Services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>();

// Readiness probe (/health/ready): checks the database connection only.
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database", tags: [Microsoft.Extensions.Hosting.Extensions.ReadyTag]);

// Own database (prescription_db). Aspire injects ConnectionStrings:prescription-db;
// without Aspire, set it with dotnet user-secrets (it contains a password).
builder.Services.AddDbContext<PrescriptionDbContext>((sp, options) =>
    options.UseNpgsql(
        sp.GetRequiredService<IConfiguration>().GetConnectionString("prescription-db")
            ?? throw new InvalidOperationException("ConnectionStrings:prescription-db is not set. Run through the AppHost, or use dotnet user-secrets."),
        npgsql => npgsql.UseVector()));

// This service only CHECKS tokens that Care issued. The settings are read when the first request arrives.
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>>((bearer, jwt) =>
    {
        bearer.MapInboundClaims = false; // keep the claim name "sub"
        bearer.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Value.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Value.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = JwtOptions.SigningKeyFor(jwt.Value),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30), // same as Care
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        };
    });
builder.Services.AddAuthorization();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapDefaultEndpoints(); // /health/live and /health/ready always; /health and /alive in Development

// CORS before authentication: a browser preflight (OPTIONS) carries no token.
if (CorsSetup.AllowedOrigins(app.Configuration).Length > 0)
{
    app.UseCors(CorsSetup.PolicyName);
}

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", () => "Dawai Sehat Prescription is running");
app.MapPrescriptions();

var hasDatabase = !string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("prescription-db"));
var migrateOnly = args.Contains("--migrate");
var seedOnly = args.Contains("--seed-catalog");

if (migrateOnly && seedOnly)
{
    Console.Error.WriteLine(SeedCommand.BothFlagsMessage);
    Environment.ExitCode = 1;
    return;
}

// --migrate and --seed-catalog are one-shot deployment steps: without a database they fail loudly instead of starting the web server.
DatabaseStartup.EnsureConnectionString(hasDatabase, migrateOnly || seedOnly, app.Environment.IsDevelopment());

if (!hasDatabase)
{
    app.Logger.LogWarning("ConnectionStrings:prescription-db is not set: /prescriptions will fail. Run through the AppHost.");
}

// `dotnet run -- --migrate` applies migrations and exits. In Development they are also applied at start.
if (hasDatabase && (migrateOnly || app.Environment.IsDevelopment()))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<PrescriptionDbContext>().Database.MigrateAsync();
    if (migrateOnly) return;
}

// `dotnet run -- --seed-catalog` fills medicine_catalog from the built-in CSV and exits. It does NOT migrate: run --migrate first.
if (seedOnly)
{
    using var scope = app.Services.CreateScope();
    Environment.ExitCode = await SeedCommand.RunAsync(scope.ServiceProvider.GetRequiredService<CatalogSeeder>(), Console.Error, app.Logger);
    return;
}

app.Run();

// Makes Program visible to WebApplicationFactory in DawaiSehat.Prescription.Tests.
public partial class Program { }
