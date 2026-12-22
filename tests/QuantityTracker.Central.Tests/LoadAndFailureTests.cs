using System.Diagnostics;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Security;
using QuantityTracker.CentralClient;
using QuantityTracker.StationSync;
using Xunit.Abstractions;

namespace QuantityTracker.Central.Tests;

/// <summary>
/// Stage 6, WP10: load and failure. Every room typing at once into one trade group; Submit pressed while entries pour in;
/// the server restarting under a station that keeps typing. In each case the order stays gapless, nothing is counted twice
/// or lost, every entry lands in exactly one trade, and the live board adds up to the database.
/// </summary>
[Collection(PostgresCollection.Name)]
public class LoadAndFailureTests(PostgresFixture pg, ITestOutputHelper output)
{
    private static readonly SyncOptions Fast = new()
    {
        Poll = TimeSpan.FromMilliseconds(100),
        NoGroupRetry = TimeSpan.FromMilliseconds(200),
        Backoff = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250)],
        BatchSize = 20,
    };

    /// <summary>One all-regions trade group (the busiest case: every entry takes the same lock) with <paramref name="rooms"/> rooms.</summary>
    private static async Task<(CentralHost Host, int Group, List<int> Rooms)> FloorAsync(PostgresFixture pg, int rooms)
    {
        var host = await CentralHost.StartAsync(pg, registrationsPerMinute: 1000);
        var g = new CentralApi(host.Global());
        var india = await g.CreateRegionAsync(new RegionInput("India", "India", "Asia/Kolkata"));
        var group = await g.CreateTradeGroupAsync(new TradeGroupInput("Global floor", TradeGroupScope.AllRegions, null, null, null, "Asia/Kolkata"));
        var ids = new List<int>();
        for (var i = 1; i <= rooms; i++)
        {
            var room = await g.CreateRoomAsync(new RoomInput(india.Id, $"Room {i}"));
            await g.AssignRoomAsync(room.Id, group.Id);
            ids.Add(room.Id);
        }
        return (host, group.Id, ids);
    }

    private static LiveWatcher Watcher(CentralHost host) => new(host.Server.BaseAddress, () => Task.FromResult<string?>(null), o =>
    {
        o.Transports = HttpTransportType.WebSockets;
        o.SkipNegotiation = true;
        o.WebSocketFactory = async (context, ct) =>
        {
            var ws = host.Server.CreateWebSocketClient();
            ws.ConfigureRequest = r => r.Headers[DevHeaderAuthenticationHandler.Header] = CentralHost.GlobalEmail;
            return await ws.ConnectAsync(context.Uri, ct);
        };
    });

    private static async Task<BoardView> UntilAsync(LiveWatcher w, Func<BoardView, bool> done, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (w.Current is { } v && done(v)) return v;
            await Task.Delay(25);
        }
        throw new TimeoutException($"The board did not reach the expected state. Last: {w.Current}");
    }

    /// <summary>Sequences 1..n with no gap and no repeat, and no entry stored twice.</summary>
    private static async Task AssertGaplessAsync(CentralHost host, int group, int expected)
    {
        var rows = await host.WithDbAsync(db => db.Entries.Where(e => e.TradeGroupId == group).OrderBy(e => e.Sequence)
            .Select(e => new { e.Sequence, e.EntryId }).ToListAsync());
        Assert.Equal(expected, rows.Count);
        Assert.Equal(Enumerable.Range(1, expected).Select(i => (long)i), rows.Select(r => r.Sequence));
        Assert.Equal(expected, rows.Select(r => r.EntryId).Distinct().Count());
        var last = await host.WithDbAsync(db => db.TradeGroups.Where(g => g.Id == group).Select(g => g.LastSequence).SingleAsync());
        Assert.Equal(expected, last);
    }

    private static double Percentile(List<double> sorted, double q) => sorted[(int)Math.Ceiling(q * sorted.Count) - 1];

    private static string Describe(List<double> ms)
    {
        ms.Sort();
        return $"p50 {Percentile(ms, 0.50):F1}, p95 {Percentile(ms, 0.95):F1}, p99 {Percentile(ms, 0.99):F1}, max {ms[^1]:F1} ms";
    }

    private static async Task<List<EntryAck>> SendOneAsync(LiveProbe link, int n, int i) =>
        await link.Connection.InvokeAsync<List<EntryAck>>(LiveHubNames.SendEntries,
            new List<EntryInput> { LiveClients.Entry(1 + (n + i) % 9, $"NP-{i % 4}", $"Op {n}") });

    /// <summary>
    /// 33 PCs (3 rooms of 11) in one all-regions trade group, the worst case: every entry takes the same lock.
    /// A: one PC alone, the base cost of an entry. B: a busy peak of 33 entries a second (for example 6 rooms of 12 operators
    /// each typing every 2 seconds), sent on a fixed timetable whatever the answers do, and timed from when each entry was due,
    /// so a slow answer cannot hide the queue behind it. The 300 ms p95 target is checked here. C: every PC sending flat out,
    /// to record what one trade group can take on this machine (not a target).
    /// </summary>
    [Fact]
    public async Task Thirty_three_pcs_typing_at_once_stay_gapless_and_answer_fast()
    {
        const int roomsCount = 3, pcsPerRoom = 11, peakPerPc = 30, flatOutPerPc = 15, alone = 50;
        var peakInterval = TimeSpan.FromSeconds(1);
        var (host, group, rooms) = await FloorAsync(pg, roomsCount);
        await using var _ = host;
        var stations = new List<TestStation>();
        foreach (var room in rooms)
            for (var p = 1; p <= pcsPerRoom; p++)
                stations.Add(await host.RegisterStationAsync(host.Global(), room, $"PC-{room}-{p}"));
        var links = new List<LiveProbe>();
        foreach (var s in stations) links.Add(await host.StationHubAsync(s));

        await using var board1 = Watcher(host);
        await using var board2 = Watcher(host);
        await board1.StartAsync();
        await board2.StartAsync();
        await board1.WatchAsync(group);
        await board2.WatchAsync(group);

        // A: one PC alone.
        var baseline = new List<double>();
        for (var i = 0; i < alone; i++)
        {
            var sw = Stopwatch.StartNew();
            Assert.Equal(EntryAckStatus.Accepted, Assert.Single(await SendOneAsync(links[0], 0, i)).Status);
            baseline.Add(sw.Elapsed.TotalMilliseconds);
        }
        output.WriteLine($"A  one PC alone, {alone} entries: {Describe(baseline)}");

        // B: busy peak on a fixed timetable. Each PC starts at its own offset inside the second, as real typing is spread out.
        var peak = new List<double>();
        var t0 = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5;
        var timetable = links.Select((link, n) => Task.Run(async () =>
        {
            var offset = TimeSpan.FromMilliseconds(peakInterval.TotalMilliseconds * n / links.Count);
            var pending = new List<Task<double>>();
            for (var i = 0; i < peakPerPc; i++)
            {
                var due = t0 + (long)((offset + i * peakInterval).TotalSeconds * Stopwatch.Frequency);
                var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                var index = i;
                pending.Add(Task.Run(async () =>
                {
                    Assert.Equal(EntryAckStatus.Accepted, Assert.Single(await SendOneAsync(link, n, index)).Status);
                    return Stopwatch.GetElapsedTime(due).TotalMilliseconds;
                }));
            }
            var done = await Task.WhenAll(pending);
            lock (peak) peak.AddRange(done);
        })).ToList();
        await Task.WhenAll(timetable);
        output.WriteLine($"B  busy peak, {links.Count} PCs x 1 entry/s = {links.Count / peakInterval.TotalSeconds:F0}/s offered, {peak.Count} entries, " +
                         $"timed from when due: {Describe(peak)}");
        Assert.True(Percentile(peak, 0.95) < 300, $"busy peak p95 {Percentile(peak, 0.95):F1} ms is over the 300 ms target");

        // C: flat out. It saturates the machine and would starve the desktop tests that run alongside, so it runs only
        // when asked for (QTC_STRESS=1); it measures, it does not pass or fail.
        var flatOut = Environment.GetEnvironmentVariable("QTC_STRESS") == "1";
        if (flatOut)
        {
            var flat = new List<double>();
            var wall = Stopwatch.StartNew();
            await Task.WhenAll(links.Select((link, n) => Task.Run(async () =>
            {
                var mine = new List<double>();
                for (var i = 0; i < flatOutPerPc; i++)
                {
                    var sw = Stopwatch.StartNew();
                    Assert.Equal(EntryAckStatus.Accepted, Assert.Single(await SendOneAsync(link, n, i)).Status);
                    mine.Add(sw.Elapsed.TotalMilliseconds);
                }
                lock (flat) flat.AddRange(mine);
            })));
            wall.Stop();
            output.WriteLine($"C  flat out, {flat.Count} entries in {wall.Elapsed.TotalSeconds:F2} s = {flat.Count / wall.Elapsed.TotalSeconds:F0} entries/s " +
                             $"for one trade group on this machine: {Describe(flat)}");
        }

        var total = alone + links.Count * (peakPerPc + (flatOut ? flatOutPerPc : 0));
        await AssertGaplessAsync(host, group, total);
        var quantity = await host.WithDbAsync(db => db.Entries.Where(e => e.TradeGroupId == group).SumAsync(e => (long)e.Quantity));
        var perRoom = await host.WithDbAsync(db => db.Entries.Where(e => e.TradeGroupId == group).GroupBy(e => e.RoomId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count));
        foreach (var b in new[] { board1, board2 })
        {
            var v = await UntilAsync(b, x => x.Total.Count == total);
            Assert.Equal(quantity, v.Total.Quantity);
            Assert.All(v.Rooms, r => Assert.Equal(perRoom[r.RoomId], r.Count));
        }
        foreach (var l in links) await l.DisposeAsync();
    }

    [Fact]
    public async Task Submit_pressed_while_entries_pour_in_puts_every_entry_in_exactly_one_trade()
    {
        const int pcs = 6, entriesPerPc = 60, submits = 5;
        var (host, group, rooms) = await FloorAsync(pg, 2);
        await using var _ = host;
        var stations = new List<TestStation>();
        for (var p = 0; p < pcs; p++) stations.Add(await host.RegisterStationAsync(host.Global(), rooms[p % 2], $"PC-{p}"));
        var links = new List<LiveProbe>();
        foreach (var s in stations) links.Add(await host.StationHubAsync(s));
        await using var board = Watcher(host);
        await board.StartAsync();
        await board.WatchAsync(group);
        var api = new CentralApi(host.Global());

        var typing = links.Select(link => Task.Run(async () =>
        {
            for (var i = 0; i < entriesPerPc; i++)
            {
                await link.Connection.InvokeAsync<List<EntryAck>>(LiveHubNames.SendEntries, new List<EntryInput> { LiveClients.Entry(2) });
                await Task.Delay(Random.Shared.Next(0, 4));
            }
        })).ToList();

        var results = new List<TradeChanged>();
        for (var k = 0; k < submits; k++)
        {
            await Task.Delay(60);
            var open = (await api.TradeGroupsAsync()).Single(g => g.Id == group).OpenTrade!;
            try
            {
                results.Add(await api.SubmitAsync(group, open.Id));
            }
            catch (CentralApiException e) when (e.Message.StartsWith("Nothing to submit"))
            {
                // Possible only before the first entry arrives.
            }
        }
        await Task.WhenAll(typing);

        var total = pcs * entriesPerPc;
        await AssertGaplessAsync(host, group, total);
        var trades = await host.WithDbAsync(db => db.Entries.Where(e => e.TradeGroupId == group)
            .GroupBy(e => e.TradeId).Select(g => new { TradeId = g.Key, Count = g.Count(), Min = g.Min(e => e.Sequence), Max = g.Max(e => e.Sequence) })
            .OrderBy(x => x.TradeId).ToListAsync());
        Assert.Equal(total, trades.Sum(t => t.Count));
        for (var i = 1; i < trades.Count; i++) Assert.True(trades[i - 1].Max < trades[i].Min, "a later trade holds an earlier entry");
        Assert.True(results.Count >= submits - 1, $"only {results.Count} submits went through");
        foreach (var r in results) Assert.Equal(r.Submitted.Count, trades.Single(t => t.TradeId == r.Submitted.Id).Count);

        // The board shows the open trade's entries only, and it matches the database.
        var openTrade = results[^1].OpenTrade.Id;
        var inOpen = trades.SingleOrDefault(t => t.TradeId == openTrade)?.Count ?? 0;
        var v = await UntilAsync(board, x => x.OpenTrade?.Id == openTrade && x.Total.Count == inOpen);
        Assert.Equal(2L * inOpen, v.Total.Quantity);
        foreach (var l in links) await l.DisposeAsync();
    }

    [Fact]
    public async Task A_server_restart_loses_nothing_and_counts_nothing_twice()
    {
        var (first, group, rooms) = await FloorAsync(pg, 1);
        var station = await first.RegisterStationAsync(first.Global(), rooms[0], "PC-1");
        var current = first;
        Func<IStationTransport> link = () => new SignalRStationTransport(current.Server.BaseAddress, station.Key, o =>
        {
            var host = current;
            o.Transports = HttpTransportType.WebSockets;
            o.SkipNegotiation = true;
            o.WebSocketFactory = async (context, ct) =>
            {
                var ws = host.Server.CreateWebSocketClient();
                ws.ConfigureRequest = r => { foreach (var (k, v) in context.Options.Headers) r.Headers[k] = v; };
                return await ws.ConnectAsync(context.Uri, ct);
            };
        });

        var outbox = new MemoryOutbox();
        await using var engine = new SyncEngine(outbox, link, TimeProvider.System, Fast);
        using var stop = new CancellationTokenSource();
        var run = engine.RunAsync(stop.Token);

        for (var i = 0; i < 60; i++) outbox.Add(LiveClients.Entry(1, typed: DateTime.UtcNow));
        engine.Nudge();
        for (var i = 0; i < 200 && outbox.States.Count(s => s is null) > 30; i++) await Task.Delay(10);

        // The server stops part-way; the PC keeps typing.
        await first.DisposeAsync();
        for (var i = 0; i < 40; i++) outbox.Add(LiveClients.Entry(1, typed: DateTime.UtcNow));
        await Task.Delay(300);
        Assert.Contains(outbox.States, s => s is null);

        // It comes back on the same database.
        await using var second = current = first.Restart();
        engine.Nudge();
        for (var i = 0; i < 400 && outbox.States.Any(s => s is null); i++) await Task.Delay(25);
        Assert.All(outbox.States, s => Assert.True(s is EntryAckStatus.Accepted or EntryAckStatus.Duplicate, $"state {s}"));

        await AssertGaplessAsync(second, group, 100);
        stop.Cancel();
        await run;
    }
}
