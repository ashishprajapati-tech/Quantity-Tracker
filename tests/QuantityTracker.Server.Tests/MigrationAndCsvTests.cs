using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Infrastructure;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Tests;

public class MigrationTests
{
    /// <summary>
    /// An existing desktop database (schema at InitialCreate, with production-like rows) is upgraded in place by the server:
    /// nothing is lost, every legacy row gets an FCFS sequence equal to its old serial number, and new entries continue after it.
    /// </summary>
    [Fact]
    public async Task Existing_desktop_database_is_upgraded_without_losing_or_renumbering_data()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "qt-migrate-" + Guid.NewGuid().ToString("N"));
        var dbPath = AppPaths.Create(dataDir, simulation: false).DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

        var legacyGuids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        await using (var db = new AppDbContextFactory(dbPath).CreateDbContext())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261218130604_InitialCreate");
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO Operators (Id, EmployeeCode, Name, Location, IsActive, CreatedAt, UpdatedAt) VALUES (1, 'E100', 'Legacy Op', 'Line 1', 1, '2026-12-01 08:00:00', '2026-12-01 08:00:00');");
            // serials 1, 2 and 5 (3 and 4 were purged by retention): the gap must be kept, not renumbered
            long[] ids = [1, 2, 5];
            for (var i = 0; i < 3; i++)
            {
                await db.Database.ExecuteSqlRawAsync(
                    "INSERT INTO Submissions (Id, SubmissionGuid, OperatorId, OperatorNameSnapshot, OperatorCodeSnapshot, LogicalDeviceIdSnapshot, LocationSnapshot, Quantity, SubmittedAtUtc, Status, ProcessedAtUtc, ProcessedBy, CreatedAtUtc, Source) " +
                    "VALUES ({0}, {1}, 1, 'Legacy Op', 'E100', 'D-01', 'Line 1', {2}, '2026-12-01 09:00:00', {3}, {4}, {5}, '2026-12-01 09:00:00', 'Hardware');",
                    ids[i], legacyGuids[i].ToString().ToUpperInvariant(), 10 * (i + 1), i == 0 ? "Done" : "Pending",
                    i == 0 ? "2026-12-01 10:00:00" : null!, i == 0 ? "supervisor" : null!);
            }
        }
        SqliteConnection.ClearAllPools();

        await using var host = new ServerHost(dataDir);
        try
        {
            var ops = await host.SeedAsync(1, rooms: 1);
            var all = await host.AllSubmissionsAsync();
            Assert.Equal([1L, 2L, 5L], all.Select(s => s.FcfsSequence));
            Assert.Equal([1L, 2L, 5L], all.Select(s => s.Id));
            Assert.Equal(legacyGuids, all.Select(s => s.SubmissionGuid));
            Assert.Equal([10, 20, 30], all.Select(s => s.Quantity));
            Assert.All(all, s => Assert.Equal(SubmissionSourceType.Desktop, s.SourceType));
            Assert.Equal(SubmissionStatus.Done, all[0].Status);
            Assert.Equal("supervisor", all[0].ProcessedBy);
            Assert.Equal("Legacy Op", (await host.QueryAsync(db => db.Operators.SingleAsync(o => o.Id == 1))).Name);

            // new web entries continue after the highest legacy number
            var op = await host.LoginAsync(ops[0]);
            var receipt = await op.SubmitAsync(7);
            Assert.Equal(6, receipt.Sequence);

            // the admin queue shows legacy pending rows and the new one in FCFS order
            var admin = await host.AdminAsync();
            var snapshot = await admin.GetAsync<QueueSnapshotDto>("/api/admin/queue");
            Assert.Equal([2L, 5L, 6L], snapshot.Items.Select(i => i.Sequence));
            Assert.Equal(6, snapshot.LastSequence);
        }
        finally
        {
            await host.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dataDir, true); } catch { /* best effort */ }
        }
    }
}

public class CsvExportTests
{
    // Scenario 20: CSV export matches the database exactly
    [Fact]
    public async Task Csv_export_matches_the_database_row_for_row_and_is_safe_to_open()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(3, rooms: 2);
        var svc = host.Get<AdminService>();
        // hostile/awkward display names: commas, quotes, a formula
        var tricky = await svc.CreateOperatorAsync(new SaveOperatorRequest("099", "=HYPERLINK(\"http://x\"),\"Q\"", ops[0].RoomId), "seed");
        var pin = await svc.IssuePinAsync(tricky.Id, "seed");
        var trickyOp = new SeededOperator(tricky.Id, "099", pin.Pin, ops[0].RoomCode, ops[0].RoomId, tricky.Name);

        var clients = new List<OperatorClient>();
        foreach (var o in ops.Append(trickyOp)) clients.Add(await host.LoginAsync(o));
        var rnd = new Random(3);
        for (var i = 0; i < 40; i++) await clients[i % clients.Count].SubmitAsync(rnd.Next(1, 9999));

        var admin = await host.AdminAsync();
        var rows = await host.AllSubmissionsAsync();
        foreach (var s in rows.Where(s => s.FcfsSequence % 3 == 0))
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/admin/submissions/{s.Id}/done", new { })).StatusCode);
        rows = await host.AllSubmissionsAsync();

        var res = await admin.Http.GetAsync("/api/admin/submissions/export.csv");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/csv", res.Content.Headers.ContentType!.MediaType);
        var bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        var table = Csv.Parse(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));

        Assert.Equal(["FCFS Sequence", "Operator ID", "Operator Name", "Room", "Quantity", "Submission Date", "Submission Time", "Status", "Accepted / Rejected At", "Accepted / Rejected By", "Source", "Request ID", "Trade ID", "Trade"], table[0]);
        var data = table.Skip(1).ToList();
        Assert.Equal(rows.Count, data.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var s = rows[i];
            var r = data[i];
            var local = s.CreatedAtUtc.ToLocalTime();
            Assert.Equal(s.FcfsSequence.ToString(CultureInfo.InvariantCulture), r[0]);
            Assert.Equal(s.OperatorCodeSnapshot, r[1]);
            Assert.Equal(s.OperatorId == tricky.Id ? "'" + s.OperatorNameSnapshot : s.OperatorNameSnapshot, r[2]);
            Assert.Equal(s.LocationSnapshot, r[3]);
            Assert.Equal(s.Quantity.ToString(CultureInfo.InvariantCulture), r[4]);
            Assert.Equal(local.ToString("yyyy-MM-dd"), r[5]);
            Assert.Equal(local.ToString("HH:mm:ss"), r[6]);
            Assert.Matches(@"^\d{2}:\d{2}:\d{2}$", r[6]);
            Assert.Equal(s.Status == SubmissionStatus.Done ? "Accepted" : "Pending", r[7]);
            Assert.Equal(s.ProcessedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "", r[8]);
            Assert.Equal(s.ProcessedBy ?? "", r[9]);
            Assert.Equal("Web", r[10]);
            Assert.Equal(s.SubmissionGuid.ToString(), r[11]);
            Assert.Equal(s.TradeId?.ToString(CultureInfo.InvariantCulture) ?? "", r[12]);
            Assert.Equal("Test trade", r[13]);
        }
        Assert.Equal(rows.Sum(s => (long)s.Quantity), data.Sum(r => long.Parse(r[4], CultureInfo.InvariantCulture)));

        // filters apply to the export too
        var pendingOnly = Csv.Parse(Encoding.UTF8.GetString((await admin.Http.GetByteArrayAsync("/api/admin/submissions/export.csv?status=Pending"))[3..]));
        Assert.Equal(rows.Count(s => s.Status == SubmissionStatus.Pending), pendingOnly.Count - 1);
        Assert.All(pendingOnly.Skip(1), r => Assert.Equal("Pending", r[7]));
        var oneOp = Csv.Parse(Encoding.UTF8.GetString((await admin.Http.GetByteArrayAsync($"/api/admin/submissions/export.csv?operatorId={ops[1].Id}"))[3..]));
        Assert.Equal(rows.Count(s => s.OperatorId == ops[1].Id), oneOp.Count - 1);
    }
}

/// <summary>Minimal RFC 4180 parser for verifying exports.</summary>
internal static class Csv
{
    public static List<string[]> Parse(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                row.Add(cell.ToString()); cell.Clear();
                rows.Add([.. row]); row.Clear();
                i++;
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add([.. row]); }
        return rows;
    }
}
