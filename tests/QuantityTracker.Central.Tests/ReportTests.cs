using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuantityTracker.CentralClient;
using QuantityTracker.Core.Models;
using QuantityTracker.Infrastructure.Central;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Central.Tests;

/// <summary>
/// Stage 6, WP09: scoped reports and CSV (US09): an admin's report and CSV hold only their own rooms' rows; and the one-time
/// import of entries a PC recorded before it joined.
/// </summary>
[Collection(PostgresCollection.Name)]
public class ReportTests(PostgresFixture pg)
{
    private const string IndiaAdmin = "india@qtc.test";
    private const string Mumbai1Admin = "m1@qtc.test";

    private sealed record World(CentralHost Host, int Mumbai1, int Mumbai2, int Dubai1, int GlobalGroup, TestStation Mumbai, TestStation Mumbai2Pc, TestStation Dubai);

    /// <summary>One global trade group with Mumbai 1, Mumbai 2 and Dubai 1; a PC in each room; four entries.</summary>
    private async Task<World> WorldAsync()
    {
        var host = await CentralHost.StartAsync(pg);
        var g = new CentralApi(host.Global());
        var india = await g.CreateRegionAsync(new RegionInput("India", "India", "Asia/Kolkata"));
        var uae = await g.CreateRegionAsync(new RegionInput("UAE", "UAE", "Asia/Dubai"));
        var m1 = await g.CreateRoomAsync(new RoomInput(india.Id, "Mumbai 1"));
        var m2 = await g.CreateRoomAsync(new RoomInput(india.Id, "Mumbai 2"));
        var d1 = await g.CreateRoomAsync(new RoomInput(uae.Id, "Dubai 1"));
        var group = await g.CreateTradeGroupAsync(new TradeGroupInput("Global floor", TradeGroupScope.AllRegions, null, null, null, "Asia/Kolkata"));
        foreach (var r in new[] { m1, m2, d1 }) await g.AssignRoomAsync(r.Id, group.Id);
        await g.CreateUserAsync(new UserInput(IndiaAdmin, "India", Role.Region, india.Id, null));
        await g.CreateUserAsync(new UserInput(Mumbai1Admin, "M1", Role.Room, null, m1.Id));

        var mumbai = await host.RegisterStationAsync(host.Global(), m1.Id, "MUM1-PC1");
        var mumbai2 = await host.RegisterStationAsync(host.Global(), m2.Id, "MUM2-PC1");
        var dubai = await host.RegisterStationAsync(host.Global(), d1.Id, "DXB1-PC1");
        var typed = new DateTime(2026, 12, 21, 6, 0, 0, 123, 456, DateTimeKind.Utc);
        await mumbai.SendAsync(LiveClients.Entry(10, "NP-1", "Asha", typed), LiveClients.Entry(5, "NP-2", "=SUM(A1)", typed.AddSeconds(1)));
        await mumbai2.SendAsync(LiveClients.Entry(3, "NP-7", "Ravi, Jr.", typed.AddSeconds(2)));
        await dubai.SendAsync(LiveClients.Entry(7, "NP-9", "Omar", typed.AddSeconds(3)));
        return new World(host, m1.Id, m2.Id, d1.Id, group.Id, mumbai, mumbai2, dubai);
    }

    [Fact]
    public async Task Each_admin_reports_only_their_own_rooms()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;

        var all = await new CentralApi(w.Host.Global()).ReportEntriesAsync(w.GlobalGroup);
        Assert.Equal(["Mumbai 1", "Mumbai 1", "Mumbai 2", "Dubai 1"], all.Select(r => r.Room));
        Assert.Equal([1L, 2L, 3L, 4L], all.Select(r => r.Sequence!.Value));
        var first = all[0];
        Assert.Equal(("Live", "Global floor", "India", "MUM1-PC1", "NP-1", "Asha", 10, "Pending"),
            (first.Source, first.TradeGroup, first.Region, first.StationPc, first.NumpadId, first.OperatorName, first.Quantity, first.Status));
        Assert.NotNull(first.ArrivedAtUtc);

        var india = await new CentralApi(w.Host.As(IndiaAdmin)).ReportEntriesAsync(w.GlobalGroup);
        Assert.Equal(["Mumbai 1", "Mumbai 1", "Mumbai 2"], india.Select(r => r.Room));
        Assert.DoesNotContain(india, r => r.Region == "UAE" || r.OperatorName == "Omar");

        var room = await new CentralApi(w.Host.As(Mumbai1Admin)).ReportEntriesAsync();
        Assert.Equal(["Mumbai 1", "Mumbai 1"], room.Select(r => r.Room));
        // Asking for another room gives nothing, not an error that confirms it exists.
        Assert.Empty(await new CentralApi(w.Host.As(Mumbai1Admin)).ReportEntriesAsync(roomId: w.Dubai1));

        // A period filter on arrival time.
        var now = w.Host.Clock.GetUtcNow().UtcDateTime;
        Assert.Equal(3, (await new CentralApi(w.Host.As(IndiaAdmin)).ReportEntriesAsync(fromUtc: now.AddMinutes(-1), toUtc: now.AddMinutes(1))).Count);
        Assert.Empty(await new CentralApi(w.Host.As(IndiaAdmin)).ReportEntriesAsync(fromUtc: now.AddMinutes(1)));
    }

    [Fact]
    public async Task The_csv_carries_only_in_scope_rows_with_times_in_the_chosen_zone()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;

        var bytes = await new CentralApi(w.Host.As(IndiaAdmin)).ReportCsvAsync("Asia/Kolkata", w.GlobalGroup);
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]); // Excel opens it as UTF-8
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("Source,Sequence,Trade group,Trade,Region,Room,Station PC,Numpad,Operator,Quantity,Typed (Asia/Kolkata)", lines[0]);
        Assert.Equal(4, lines.Length); // header + Mumbai's three rows
        var text = string.Join('\n', lines);
        Assert.DoesNotContain("Dubai", text);
        Assert.DoesNotContain("Omar", text);
        Assert.DoesNotContain("DXB1", text);

        // 06:00:00.123456 UTC is 11:30:00.123456 in India, to the microsecond.
        Assert.Contains(",2026-12-21 11:30:00.123456,", lines[1]);
        Assert.Contains(",2026-12-21 06:00:00.123456,", lines[1]);
        // A name that looks like a formula is kept as text; a comma is quoted.
        Assert.Contains(",'=SUM(A1),", lines[2]);
        Assert.Contains(",\"Ravi, Jr.\",", lines[3]);

        var bad = await w.Host.As(IndiaAdmin).GetAsync("/api/reports/entries.csv?zone=Mars/Olympus");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task The_trade_report_counts_only_the_viewers_rooms()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        await using var a = await w.Host.StationHubAsync(w.Mumbai);
        await using var b = await w.Host.StationHubAsync(w.Mumbai2Pc);
        await using var c = await w.Host.StationHubAsync(w.Dubai);
        var g = new CentralApi(w.Host.Global());
        var open = (await g.TradeGroupsAsync()).Single().OpenTrade!;
        var submitted = await g.SubmitAsync(w.GlobalGroup, open.Id);

        var mine = await new CentralApi(w.Host.As(IndiaAdmin)).ReportTradesAsync();
        Assert.Equal([submitted.OpenTrade.Name, open.Name], mine.Select(t => t.Name));
        var first = mine[1];
        Assert.Equal(("Submitted", 3, 18L, CentralHost.GlobalEmail), (first.Status, first.Count, first.Quantity, first.SubmittedBy));
        Assert.Equal((4, 25L), (submitted.Submitted.Count, submitted.Submitted.Quantity)); // the trade itself counts every room

        var rows = await new CentralApi(w.Host.As(IndiaAdmin)).ReportEntriesAsync(tradeId: open.Id);
        Assert.All(rows, r => Assert.Equal("Accepted", r.Status));
    }

    [Fact]
    public async Task A_pc_imports_its_earlier_entries_once_and_reports_keep_them_apart()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var typed = new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);
        var batch = Enumerable.Range(1, 3).Select(i => new ImportInput(Guid.NewGuid(), i, "T-261130-01", $"NP-{i}", "Asha", i * 100, typed.AddMinutes(i),
            i == 3 ? "Pending" : "Accepted")).ToList();

        var first = await w.Mumbai.Http.PostAsync<ImportResult>("/station/import", batch);
        Assert.Equal(new ImportResult(3, 0), first);
        var again = await w.Mumbai.Http.PostAsync<ImportResult>("/station/import", batch.Take(2).Append(batch[2] with { Quantity = 999 }).ToList());
        Assert.Equal(new ImportResult(0, 3), again); // nothing counted twice, nothing overwritten

        var india = new CentralApi(w.Host.As(IndiaAdmin));
        Assert.DoesNotContain(await india.ReportEntriesAsync(), r => r.Source == "Imported"); // only when asked for
        var withImported = await india.ReportEntriesAsync(includeImported: true);
        var imported = withImported.Where(r => r.Source == "Imported").ToList();
        Assert.Equal([100, 200, 300], imported.Select(r => r.Quantity));
        Assert.All(imported, r => Assert.Equal(("Mumbai 1", "MUM1-PC1", "T-261130-01", (long?)null, (DateTime?)null), (r.Room, r.StationPc, r.Trade, r.Sequence, r.ArrivedAtUtc)));
        Assert.Equal(["Accepted", "Accepted", "Pending"], imported.Select(r => r.Status));
        Assert.DoesNotContain(await india.ReportEntriesAsync(tradeGroupId: w.GlobalGroup, includeImported: true), r => r.Source == "Imported");
        Assert.Empty((await new CentralApi(w.Host.As(Mumbai1Admin)).ReportEntriesAsync(includeImported: true, roomId: w.Mumbai2)).Where(r => r.Source == "Imported"));

        // Only a station sends an import; it goes to its own room. Bad input is refused whole.
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Host.Global().PostRawAsync("/station/import", batch)).StatusCode);
        var bad = batch.Select(i => i with { SubmissionGuid = Guid.NewGuid(), Quantity = 0 }).ToList();
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Mumbai.Http.PostRawAsync("/station/import", bad)).StatusCode);

        var audit = await new CentralApi(w.Host.Global()).AuditAsync(take: 500);
        Assert.Single(audit, a => a.Action == "import.batch");
    }

    [Fact]
    public async Task The_desktop_sends_only_entries_from_before_it_was_a_station()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var dir = Directory.CreateTempSubdirectory("qt-import-").FullName;
        try
        {
            var factory = new AppDbContextFactory(Path.Combine(dir, "qt.db"));
            await DatabaseInitializer.InitializeAsync(factory);
            var config = new StationConfigStore(Path.Combine(dir, "station.json"), new ReversingProtector());
            config.Save(w.Host.Server.BaseAddress.ToString(), w.Dubai.Id, w.Dubai1, "Dubai 1", w.Dubai.Key, DateTime.UtcNow);

            var typed = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
            await using (var db = factory.CreateDbContext())
            {
                var trade = new Trade { Name = "T-261101-01", Status = TradeStatus.Submitted, OpenedAtUtc = typed, NamingKey = "k" };
                db.Trades.Add(trade);
                await db.SaveChangesAsync();
                var seq = await db.Submissions.MaxAsync(s => (long?)s.FcfsSequence) ?? 0;
                for (var i = 1; i <= 1203; i++)
                    db.Submissions.Add(new Submission
                    {
                        SubmissionGuid = Guid.NewGuid(), OperatorNameSnapshot = "Fatima", LogicalDeviceIdSnapshot = "USB-01", Quantity = 1,
                        SubmittedAtUtc = typed.AddSeconds(i), CreatedAtUtc = typed, FcfsSequence = seq + i, TradeId = trade.Id,
                        Status = i % 2 == 0 ? SubmissionStatus.Done : SubmissionStatus.Pending,
                        // The last three were typed after the PC joined: they go through the live outbox, not the import.
                        CentralState = i > 1200 ? CentralSyncState.Synced : null,
                    });
                await db.SaveChangesAsync();
            }

            var importer = new EarlierEntriesImporter(factory, config) { Http = w.Host.CreateClient() };
            Assert.Equal(1200, await importer.CountAsync());
            var progress = new List<(int Done, int Total)>();
            var result = await importer.ImportAsync(new Progress(progress));
            Assert.Equal(new ImportResult(1200, 0), result);
            Assert.Equal([(500, 1200), (1000, 1200), (1200, 1200)], progress);
            Assert.Equal(new ImportResult(0, 1200), await importer.ImportAsync()); // run again: nothing added

            var stored = await w.Host.WithDbAsync(db => db.ImportedEntries.Where(e => e.RoomId == w.Dubai1).ToListAsync());
            Assert.Equal(1200, stored.Count);
            Assert.All(stored, e => Assert.Equal(("DXB1-PC1", "T-261101-01", "Fatima"), (e.PcName, e.TradeName, e.OperatorName)));
            Assert.Equal(600, stored.Count(e => e.Status == "Accepted"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { /* temp folder; cleaned later */ }
        }
    }

    /// <summary>Records progress on the calling thread (System.Progress posts to the thread pool, out of order).</summary>
    private sealed class Progress(List<(int, int)> into) : IProgress<(int Done, int Total)>
    {
        public void Report((int Done, int Total) value) => into.Add(value);
    }
}
