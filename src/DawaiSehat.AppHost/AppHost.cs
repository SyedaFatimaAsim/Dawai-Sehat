var builder = DistributedApplication.CreateBuilder(args);

// One PostgreSQL server for the whole system, one database per service (architecture.md section 7).
// reminder_db and care_db exist so far; prescription_db is added by the task that needs it.
var postgres = builder.AddPostgres("postgres")
    .WithImageTag("17")  // same major version as docs/deployment-handoff.md
    .WithDataVolume();   // keeps the data when the container restarts

// Aspire resource names allow only hyphens, so the resource is "reminder-db"; the real database is "reminder_db".
var reminderDb = postgres.AddDatabase("reminder-db", "reminder_db");
var careDb = postgres.AddDatabase("care-db", "care_db");

// One Kafka broker for the events between services (architecture.md section 4.2). Services get its address as
// ConnectionStrings:kafka (the bootstrap servers). Topics are created on first use locally; names: docs/deployment-handoff.md.
var kafka = builder.AddKafka("kafka");

// WithReference gives the service its connection string (ConnectionStrings:reminder-db).
// WaitFor starts the service only after the database is ready.
builder.AddDotnetProject("reminder", "../DawaiSehat.Reminder/DawaiSehat.Reminder.csproj")
    .WithReference(reminderDb)
    .WithReference(kafka) // Reminder reads the Care topics (schedule sync)
    .WaitFor(reminderDb)
    .WaitFor(kafka);

// Care's address: launchSettings.json says http://localhost:5070. Aspire normally takes the port of a launch profile for the
// endpoint it shows, but this was not checked (the AppHost was not started). Not forced with WithHttpEndpoint: a second endpoint
// named "http" would clash with the profile one. Check the address in the Aspire dashboard.
// Care also needs Jwt:SigningKey, which is a secret: set it with `dotnet user-secrets` in src/DawaiSehat.Care.
// Jwt:Issuer, Jwt:Audience and Jwt:ExpiresMinutes are not secret: they come from appsettings.Development.json.
builder.AddDotnetProject("care", "../DawaiSehat.Care/DawaiSehat.Care.csproj")
    .WithReference(careDb)
    .WithReference(kafka)
    .WaitFor(careDb)
    .WaitFor(kafka);

builder.Build().Run();
