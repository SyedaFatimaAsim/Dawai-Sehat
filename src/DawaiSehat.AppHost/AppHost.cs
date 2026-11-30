var builder = DistributedApplication.CreateBuilder(args);

// One PostgreSQL server for the whole system, one database per service (architecture.md section 7).
// reminder_db and care_db exist so far; prescription_db is added by the task that needs it.
var postgres = builder.AddPostgres("postgres")
    .WithImageTag("17")  // same major version as docs/deployment-handoff.md
    .WithDataVolume();   // keeps the data when the container restarts

// Aspire resource names allow only hyphens, so the resource is "reminder-db"; the real database is "reminder_db".
var reminderDb = postgres.AddDatabase("reminder-db", "reminder_db");
var careDb = postgres.AddDatabase("care-db", "care_db");

// WithReference gives the service its connection string (ConnectionStrings:reminder-db).
// WaitFor starts the service only after the database is ready.
builder.AddDotnetProject("reminder", "../DawaiSehat.Reminder/DawaiSehat.Reminder.csproj")
    .WithReference(reminderDb)
    .WaitFor(reminderDb);

// Care also needs Jwt:SigningKey, which is a secret: set it with `dotnet user-secrets` in src/DawaiSehat.Care.
// Jwt:Issuer, Jwt:Audience and Jwt:ExpiresMinutes are not secret: they come from appsettings.Development.json.
builder.AddDotnetProject("care", "../DawaiSehat.Care/DawaiSehat.Care.csproj")
    .WithReference(careDb)
    .WaitFor(careDb);

builder.Build().Run();
