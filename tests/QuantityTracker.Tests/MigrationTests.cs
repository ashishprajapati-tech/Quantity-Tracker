using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using QuantityTracker.Core.Models;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Tests;

/// <summary>Upgrading a database from the named-trades version (Draft / Running / Closed) to the always-open trade flow.</summary>
public class MigrationTests
{
    [Fact]
    public async Task Legacy_trades_are_converted_and_no_entry_is_lost()
    {
        var path = Path.Combine(Path.GetTempPath(), $"qt-mig-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new AppDbContextFactory(path);
            await using (var db = factory.CreateDbContext())
            {
                await db.GetService<IMigrator>().MigrateAsync("20261220035249_Trades");
                await db.Database.ExecuteSqlRawAsync("""
                    INSERT INTO Trades (Id, Name, Status, FieldsJson, CreatedAtUtc, CreatedBy, StartedAtUtc, StartedBy, ClosedAtUtc, ClosedBy) VALUES
                      (1, 'Closed lot',  'Closed',  '[]', '2026-12-20 08:00:00', 'ann', '2026-12-20 08:05:00', 'ann', '2026-12-20 09:30:15', 'bob'),
                      (2, 'Empty draft', 'Draft',   '[]', '2026-12-20 10:00:00', 'ann', NULL, NULL, NULL, NULL),
                      (3, 'Running lot', 'Running', '[{{"Label":"Buyer","Value":"Acme"}}]', '2026-12-21 06:00:00', 'ann', '2026-12-21 06:10:00', 'cid', NULL, NULL);
                    INSERT INTO Submissions (SubmissionGuid, FcfsSequence, Quantity, Status, Source, SourceType, OperatorNameSnapshot, LogicalDeviceIdSnapshot,
                                             SubmittedAtUtc, CreatedAtUtc, ProcessedAtUtc, ProcessedBy, TradeId) VALUES
                      ('7d4f1a52-0000-0000-0000-000000000001', 1, 10, 'Done',    'Hardware', 'Usb', 'A', 'USB-01', '2026-12-20 08:10:00', '2026-12-20 08:10:00', '2026-12-20 09:00:00', 'bob', 1),
                      ('7d4f1a52-0000-0000-0000-000000000002', 2, 20, 'Pending', 'Hardware', 'Usb', 'A', 'USB-01', '2026-12-20 08:20:00', '2026-12-20 08:20:00', NULL, NULL, 1),
                      ('7d4f1a52-0000-0000-0000-000000000003', 3, 30, 'Pending', 'Hardware', 'Usb', 'B', 'USB-02', '2026-12-21 06:20:00', '2026-12-21 06:20:00', NULL, NULL, 3),
                      ('7d4f1a52-0000-0000-0000-000000000004', 4, 40, 'Done',    'Hardware', 'Usb', 'B', 'USB-02', '2026-12-19 07:00:00', '2026-12-19 07:00:00', '2026-12-19 08:00:00', 'ann', NULL);
                    """);
            }

            await DatabaseInitializer.InitializeAsync(factory);

            await using var after = factory.CreateDbContext();
            var trades = await after.Trades.AsNoTracking().OrderBy(t => t.Id).ToListAsync();
            Assert.Equal([1, 3], trades.Select(t => t.Id)); // the empty draft is gone

            var closed = trades[0];
            Assert.Equal(("Closed lot", TradeStatus.Submitted, "bob"), (closed.Name, closed.Status, closed.SubmittedBy));
            Assert.Equal(new DateTime(2026, 12, 20, 9, 30, 15), closed.SubmittedAtUtc);
            Assert.Equal(new DateTime(2026, 12, 20, 8, 5, 0), closed.OpenedAtUtc);

            var running = trades[1];
            Assert.Equal(("Running lot", TradeStatus.Open), (running.Name, running.Status));
            Assert.Null(running.SubmittedAtUtc);
            Assert.Equal(new DateTime(2026, 12, 21, 6, 10, 0), running.OpenedAtUtc);

            var entries = await after.Submissions.AsNoTracking().OrderBy(s => s.FcfsSequence).ToListAsync();
            Assert.Equal([10, 20, 30, 40], entries.Select(s => s.Quantity));
            Assert.Equal([SubmissionStatus.Done, SubmissionStatus.Pending, SubmissionStatus.Pending, SubmissionStatus.Done], entries.Select(s => s.Status));
            Assert.Equal([(int?)1, 1, 3, null], entries.Select(s => s.TradeId));

            // still at most one open trade
            after.Trades.Add(new Trade { Name = "second open", Status = TradeStatus.Open, NamingKey = "x", OpenedAtUtc = DateTime.UtcNow });
            await Assert.ThrowsAsync<DbUpdateException>(() => after.SaveChangesAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                try { File.Delete(f); } catch { /* best effort */ }
        }
    }
}
