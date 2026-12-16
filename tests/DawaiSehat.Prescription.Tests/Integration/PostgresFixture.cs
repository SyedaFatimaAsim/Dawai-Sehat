using DawaiSehat.Prescription.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace DawaiSehat.Prescription.Tests.Integration;

/// <summary>
/// Starts ONE throwaway PostgreSQL container (Docker must be running) for all integration tests of the
/// "postgres" collection. The image has the pgvector extension (plain postgres does not), pg_trgm comes with PostgreSQL.
/// Every test gets its own fresh database inside the container.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("pgvector/pgvector:pg17").Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>Creates an empty database and returns its connection string (migrations NOT applied).</summary>
    public async Task<string> CreateEmptyDatabaseAsync()
    {
        var name = "t_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await command.ExecuteNonQueryAsync();

        // No connection pool: finished tests must not keep idle connections (PostgreSQL allows 100).
        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name, Pooling = false }.ConnectionString;
    }

    /// <summary>Creates a database with all migrations applied, the same way a real deployment does.</summary>
    public async Task<string> CreateMigratedDatabaseAsync()
    {
        var connectionString = await CreateEmptyDatabaseAsync();
        await using var db = CreateContext(connectionString);
        await db.Database.MigrateAsync();
        return connectionString;
    }

    public static PrescriptionDbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder<PrescriptionDbContext>().UseNpgsql(connectionString, o => o.UseVector()).Options);
}

[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;
