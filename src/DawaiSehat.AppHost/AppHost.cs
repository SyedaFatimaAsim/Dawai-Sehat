var builder = DistributedApplication.CreateBuilder(args);

// One PostgreSQL server for the whole system, one database per service (architecture.md section 7).
// reminder_db, care_db and prescription_db exist so far.
// The image is pgvector/pgvector (the official postgres image plus the pgvector extension, which Prescription needs).
// Tag pg17 = PostgreSQL 17, the same major version as before and as docs/deployment-handoff.md, with the same data folder
// (/var/lib/postgresql/data), so an existing data volume keeps working. The first start pulls the new image.
var postgres = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector")
    .WithImageTag("pg17")
    .WithDataVolume();   // keeps the data when the container restarts

// Aspire resource names allow only hyphens, so the resource is "reminder-db"; the real database is "reminder_db".
var reminderDb = postgres.AddDatabase("reminder-db", "reminder_db");
var careDb = postgres.AddDatabase("care-db", "care_db");
var prescriptionDb = postgres.AddDatabase("prescription-db", "prescription_db");

// One Kafka broker for the events between services (architecture.md section 4.2). Services get its address as
// ConnectionStrings:kafka (the bootstrap servers). Topics are created on first use locally; names: docs/deployment-handoff.md.
var kafka = builder.AddKafka("kafka");

// Redis, for the Reminder scheduler lock only (ADR 003): with several Reminder instances only one runs a tick. Reminder gets it as
// ConnectionStrings:redis. Not used for anything else yet (no cache, no rate-limit counters). If Redis is down Reminder still works (fail-open).
var redis = builder.AddRedis("redis");

// WithReference gives the service its connection string (ConnectionStrings:reminder-db).
// WaitFor starts the service only after the database is ready.
builder.AddDotnetProject("reminder", "../DawaiSehat.Reminder/DawaiSehat.Reminder.csproj")
    .WithReference(reminderDb)
    .WithReference(kafka) // Reminder reads the Care topics (schedule sync)
    .WithReference(redis) // scheduler lock
    .WaitFor(reminderDb)
    .WaitFor(kafka)
    .WaitFor(redis);

// Care's address: launchSettings.json says http://localhost:5070. Aspire normally takes the port of a launch profile for the
// endpoint it shows, but this was not checked (the AppHost was not started). Not forced with WithHttpEndpoint: a second endpoint
// named "http" would clash with the profile one. Check the address in the Aspire dashboard.
// Care also needs Jwt:SigningKey, which is a secret: set it with `dotnet user-secrets` in src/DawaiSehat.Care.
// Jwt:Issuer, Jwt:Audience and Jwt:ExpiresMinutes are not secret: they come from appsettings.Development.json.
// RateLimiting__*__ = 0 switches the Care rate limits off for local runs ONLY: the e2e test and demos sign up and log in many
// times from one address. appsettings.json keeps the strict production numbers. To try the limits, remove these four lines.
builder.AddDotnetProject("care", "../DawaiSehat.Care/DawaiSehat.Care.csproj")
    .WithEnvironment("RateLimiting__Login__PerMinute", "0")
    .WithEnvironment("RateLimiting__Signup__PerHour", "0")
    .WithEnvironment("RateLimiting__Writes__PerMinute", "0")
    .WithEnvironment("RateLimiting__Reads__PerMinute", "0")
    .WithReference(careDb)
    .WithReference(kafka)
    .WaitFor(careDb)
    .WaitFor(kafka);

// Prescription's address: http://localhost:5071 (launchSettings.json, same note as for Care above).
// It needs the same Jwt:SigningKey as Care (user-secrets in src/DawaiSehat.Prescription), because it only checks Care's tokens.
// No Kafka yet: the skeleton does not send or read events.
builder.AddDotnetProject("prescription", "../DawaiSehat.Prescription/DawaiSehat.Prescription.csproj")
    .WithReference(prescriptionDb)
    .WaitFor(prescriptionDb);

builder.Build().Run();
