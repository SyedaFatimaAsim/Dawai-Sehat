using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Data.Outbox;
using DawaiSehat.Reminder.Features.HandleReplies;
using DawaiSehat.Reminder.Features.ReceiveReplies;
using DawaiSehat.Reminder.Features.SendReminders;
using DawaiSehat.Reminder.Features.Retention;
using DawaiSehat.Reminder.Features.SyncSchedules;
using DawaiSehat.Reminder.Messaging;
using DawaiSehat.Reminder.Messaging.Interfaces;
using DawaiSehat.Reminder.Messaging.Senders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();
//builder.Services.AddSingleton<IWhatsappSender, FakeWhatsappSender>();
// ValidateOnStart: with UseFake=false the app refuses to start if a Meta setting is missing,
// instead of failing later with a puzzling 401 or 400 while a patient is waiting for a reminder.
builder.Services.AddOptions<WhatsappOptions>()
    .Bind(builder.Configuration.GetSection("WhatsApp"))
    .Validate(o => WhatsappOptions.Validate(o) is null,
        "When WhatsApp:UseFake is false, WhatsApp:Token, WhatsApp:PhoneNumberId, WhatsApp:VerifyToken and WhatsApp:AppSecret must all be set (use dotnet user-secrets).")
    .ValidateOnStart();
// Validate directly inside Build(), so WebApplicationFactory reports the real missing setting instead of an
// ObjectDisposedException from trying to use the host after ValidateOnStart has failed during startup.
builder.Host.ConfigureServices((context, _) =>
{
    var options = context.Configuration.GetSection("WhatsApp").Get<WhatsappOptions>() ?? new WhatsappOptions();
    if (WhatsappOptions.Validate(options) is { } error)
        throw new InvalidOperationException(error);
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<WhatsappTemplates>();
// Readiness probe (/health/ready): checks the database connection only.
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database", tags: [Microsoft.Extensions.Hosting.Extensions.ReadyTag]);

// Each service has its own database (reminder_db). Aspire injects ConnectionStrings:reminder-db;
// when running without Aspire, set it with dotnet user-secrets (it contains a password).
builder.Services.AddDbContext<ReminderDbContext>((sp, options) =>
    options.UseNpgsql(sp.GetRequiredService<IConfiguration>().GetConnectionString("reminder-db")
        ?? throw new InvalidOperationException("ConnectionStrings:reminder-db is not set. Run through the AppHost, or use dotnet user-secrets.")));
builder.Services.AddScoped<IInboundMessageStore, PostgresInboundMessageStore>();
builder.Services.AddScoped<IReplyHandler, ReplyHandler>();
var scheduleSyncOn = builder.Services.AddScheduleSync(builder.Configuration);
// The dose reminder job (off without a database).
// The scheduler lock (Redis) must be registered before the scheduler. A malformed ConnectionStrings:redis stops the app here.
var schedulerLockOn = builder.Services.AddSchedulerLock(builder.Configuration);
var schedulerOn = builder.Services.AddReminderScheduler(builder.Configuration);
// Sends the DoseMissed and PatientUnwell events from the outbox table to Kafka (off without ConnectionStrings:kafka).
var outboxOn = builder.Services.AddOutboxPublisher(builder.Configuration);
// Deletes old rows (sent outbox rows, processed events, inbound messages). Off without a database or with Retention:Enabled=false.
builder.Services.AddRetention(builder.Configuration);
// Runs the reply handler again on stored patient messages it failed on (off without a database or with ReplyRetry:Enabled=false).
builder.Services.AddReplyRetry(builder.Configuration);

var useFake = builder.Configuration.GetValue("WhatsApp:UseFake", true);

if (useFake)
    builder.Services.AddSingleton<IWhatsappSender, FakeWhatsappSender>();
else
{
    builder.Services.AddHttpClient<IWhatsappSender, MetaWhatsappSender>((sp, client) =>
    {
        var opt = sp.GetRequiredService<IOptions<WhatsappOptions>>().Value;
        client.BaseAddress = new Uri($"https://graph.facebook.com/{opt.ApiVersion}/{opt.PhoneNumberId}/");
        // A hanging Meta call must not hold a scheduler tick or a webhook request for long (HttpClient default is 100 s).
        client.Timeout = TimeSpan.FromSeconds(10);
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", opt.Token);
    });
}

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapDefaultEndpoints(); // /health/live and /health/ready always; /health and /alive in Development (see ServiceDefaults)

app.UseHttpsRedirection();

app.MapGet("/", () => "Dawai Sehat is running");

// Manual-testing endpoints, unauthenticated: never expose them with real Meta in production.
// Remove or protect both once the scheduler exists.
if (app.Environment.IsDevelopment() || useFake)
{
    app.MapPost("/send-message", async (IWhatsappSender whatsappSender, string phoneNumber, string medicine) =>
    {
        var text = $"Assalam o Alaikum! {medicine} lene ka waqt ho gaya hai. Lene ke baad 'le li' likh dein.";
        await whatsappSender.SendMessageAsync(phoneNumber, text);
        return Results.Ok("Reminder sent");
    });

    app.MapPost("/send-template/dose-reminder", async (IWhatsappSender whatsappSender, WhatsappTemplates templates,
        string phoneNumber, string patientName, string medicines) =>
    {
        // [0-9] and \z, not \d and $: \d matches Urdu-script digits and $ accepts a trailing newline.
        if (!System.Text.RegularExpressions.Regex.IsMatch(phoneNumber, @"^92[0-9]{10}\z"))
            return Results.BadRequest("phoneNumber must be 92 followed by 10 digits.");

        TemplateMessage template;
        try
        {
            template = templates.DoseReminder(patientName, medicines);
        }
        catch (ArgumentException ex)
        {
            // Empty or too long patientName/medicines: short message only, no stack trace.
            return Results.BadRequest(ex.Message);
        }

        await whatsappSender.SendTemplateAsync(phoneNumber, template);
        return Results.Ok("Template sent");
    });
}

app.MapWebhook();

var hasDatabase = !string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("reminder-db"));
var migrateOnly = args.Contains("--migrate");

// --migrate is a one-shot deployment step. Without a database it must fail loudly, never fall through
// to starting the web server (a deploy script would hang waiting for it to exit).
if (!hasDatabase && (migrateOnly || !app.Environment.IsDevelopment()))
{
    throw new InvalidOperationException(
        "ConnectionStrings:reminder-db must be set (always for --migrate, and outside Development).");
}

if (!hasDatabase)
{
    app.Logger.LogWarning("ConnectionStrings:reminder-db is not set: saving webhook messages will fail. Run through the AppHost.");
}

if (!scheduleSyncOn)
{
    app.Logger.LogWarning("ConnectionStrings:kafka is not set: schedule changes from Care are NOT received. Run through the AppHost.");
}

if (schedulerOn && !schedulerLockOn)
{
    app.Logger.LogWarning("ConnectionStrings:redis is not set: the scheduler runs WITHOUT a lock, so only ONE Reminder instance may run. Run through the AppHost.");
}

if (!outboxOn)
{
    app.Logger.LogWarning("ConnectionStrings:kafka is not set: missed-dose and unwell events stay in the outbox table and are NOT sent. Run through the AppHost.");
}

// Migrations: `dotnet run -- --migrate` applies them and exits (the separate deployment step).
// In Development they are also applied at startup, so a fresh database just works.
// If the service starts in production BEFORE --migrate has run, webhook calls return 500 ("relation does not exist")
// and Meta retries; nothing is lost. See docs/deployment-handoff.md.
if (hasDatabase && (migrateOnly || app.Environment.IsDevelopment()))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<ReminderDbContext>().Database.MigrateAsync();
    if (migrateOnly) return;
}

app.Run();



// Makes Program visible to WebApplicationFactory in DawaiSehat.Reminder.Tests.
public partial class Program { }
