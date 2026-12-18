using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace QuantityTracker.Infrastructure.Data;

/// <summary>Creates contexts for one SQLite database file.</summary>
public sealed class AppDbContextFactory : IDbContextFactory<AppDbContext>
{
    private readonly DbContextOptions<AppDbContext> _options;

    public AppDbContextFactory(string databasePath, params IInterceptor[] extraInterceptors)
    {
        DatabasePath = databasePath;
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            DefaultTimeout = 30,
            Pooling = true,
        }.ToString();
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(ConnectionString)
            .AddInterceptors(new SqlitePragmaInterceptor())
            .AddInterceptors(extraInterceptors)
            .Options;
    }

    public string DatabasePath { get; }
    public string ConnectionString { get; }

    public AppDbContext CreateDbContext() => new(_options);
}

/// <summary>Used by `dotnet ef migrations add`.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args) =>
        new AppDbContextFactory(Path.Combine(Path.GetTempPath(), "quantitytracker-design.db")).CreateDbContext();
}

/// <summary>Durability settings applied to every connection.</summary>
public sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
{
    private const string Pragmas = "PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = Pragmas;
        cmd.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = Pragmas;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}

public static class DatabaseInitializer
{
    /// <summary>Applies EF Core migrations and enables WAL journaling (concurrent readers while the writer commits).</summary>
    public static async Task InitializeAsync(AppDbContextFactory factory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(factory.DatabasePath)!);
        await using var db = factory.CreateDbContext();
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
    }
}
