using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Services;

/// <summary>
/// Online backups use the SQLite backup API through the write queue, so the copy is transactionally consistent.
/// A restore is staged and applied at the next start-up, before any connection is opened.
/// </summary>
public sealed class BackupService(AppPaths paths, AppDbContextFactory factory, DbWriteQueue queue, ILogger<BackupService> logger)
{
    public Task<string> BackupAsync(string? directory, CancellationToken ct = default)
    {
        var dir = string.IsNullOrWhiteSpace(directory) ? paths.BackupDir : directory;
        Directory.CreateDirectory(dir);
        var name = Path.GetFileNameWithoutExtension(paths.DatabasePath);
        var dest = Path.Combine(dir, $"{name}_{DateTime.Now:yyyyMMdd-HHmmss}.db");
        return queue.EnqueueAsync((_, _) =>
        {
            using (var src = new SqliteConnection(factory.ConnectionString))
            using (var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dest, Pooling = false }.ToString()))
            {
                src.Open();
                dst.Open();
                src.BackupDatabase(dst);
            }
            logger.LogInformation("Database backed up to {Path}", dest);
            return Task.FromResult(dest);
        }, ct);
    }

    /// <summary>Validates a backup file and stages it to replace the live database at the next start.</summary>
    public async Task StageRestoreAsync(string backupFile, CancellationToken ct = default)
    {
        if (!File.Exists(backupFile)) throw new DomainValidationException("Backup file not found.");
        try
        {
            var probe = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = backupFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString())
                .Options;
            await using var db = new AppDbContext(probe);
            _ = await db.Submissions.CountAsync(ct);
            _ = await db.Devices.CountAsync(ct);
        }
        catch (Exception ex)
        {
            throw new DomainValidationException($"The selected file is not a valid Quantity Tracker database: {ex.Message}");
        }
        File.Copy(backupFile, paths.PendingRestorePath, overwrite: true);
        logger.LogWarning("Restore staged from {Path}; it will be applied at next start", backupFile);
    }

    /// <summary>Call at start-up before the database is opened. The current database is kept as a pre-restore backup.</summary>
    public static string? ApplyPendingRestore(AppPaths paths)
    {
        if (!File.Exists(paths.PendingRestorePath)) return null;
        SqliteConnection.ClearAllPools();
        var keep = Path.Combine(paths.BackupDir, $"pre-restore_{DateTime.Now:yyyyMMdd-HHmmss}.db");
        if (File.Exists(paths.DatabasePath))
        {
            File.Move(paths.DatabasePath, keep);
            foreach (var suffix in new[] { "-wal", "-shm" })
                if (File.Exists(paths.DatabasePath + suffix)) File.Move(paths.DatabasePath + suffix, keep + suffix);
        }
        File.Move(paths.PendingRestorePath, paths.DatabasePath);
        return keep;
    }
}

/// <summary>Purges processed (accepted or rejected) submissions and old device events past the configured retention period.</summary>
public sealed class RetentionService(DbWriteQueue queue, ISettingsService settings, IClock clock, ILogger<RetentionService> logger)
{
    public async Task<int> ApplyAsync(CancellationToken ct = default)
    {
        var days = settings.Current.RetentionDays;
        if (days <= 0) return 0;
        var cutoff = clock.UtcNow.AddDays(-days);
        var removed = await queue.EnqueueAsync(async (db, c) =>
        {
            var n = await db.Submissions.Where(s => s.Status != SubmissionStatus.Pending && s.SubmittedAtUtc < cutoff).ExecuteDeleteAsync(c);
            await db.DeviceEvents.Where(e => e.TimestampUtc < cutoff).ExecuteDeleteAsync(c);
            return n;
        }, ct);
        if (removed > 0) logger.LogInformation("Retention: purged {Count} processed submissions older than {Days} days", removed, days);
        return removed;
    }
}
