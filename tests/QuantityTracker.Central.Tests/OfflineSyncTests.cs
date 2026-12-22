using Microsoft.AspNetCore.Http.Connections;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Services;
using QuantityTracker.Contracts;
using QuantityTracker.StationSync;

namespace QuantityTracker.Central.Tests;

/// <summary>An outbox held in memory, standing in for the station's SQLite outbox.</summary>
internal sealed class MemoryOutbox : IOutboxStore
{
    private readonly List<(EntryInput Entry, EntryAckStatus? State)> _items = [];

    public void Add(EntryInput e) { lock (_items) _items.Add((e, null)); }

    public IReadOnlyList<EntryAckStatus?> States { get { lock (_items) return _items.Select(i => i.State).ToList(); } }

    public Task<IReadOnlyList<EntryInput>> NextWaitingAsync(int max, CancellationToken ct)
    {
        lock (_items) return Task.FromResult<IReadOnlyList<EntryInput>>(_items.Where(Waiting).Take(max).Select(i => i.Entry).ToList());
    }

    public Task ApplyAsync(IReadOnlyList<EntryAck> acks, CancellationToken ct)
    {
        lock (_items)
            foreach (var a in acks.Where(a => a.Status != EntryAckStatus.NoTradeGroup))
            {
                var i = _items.FindIndex(x => x.Entry.EntryId == a.EntryId);
                if (i >= 0 && _items[i].State is null) _items[i] = (_items[i].Entry, a.Status);
            }
        return Task.CompletedTask;
    }

    public Task<int> CountWaitingAsync(CancellationToken ct)
    {
        lock (_items) return Task.FromResult(_items.Count(Waiting));
    }

    private static bool Waiting((EntryInput, EntryAckStatus? State) i) => i.State is null;
}

/// <summary>A station link we can cut, or whose next answer we can lose on the way back.</summary>
internal sealed class FlakyTransport(IStationTransport inner, FlakyLine line) : IStationTransport
{
    public bool IsConnected => !line.Down && inner.IsConnected;
    public event Action? Disconnected { add => inner.Disconnected += value; remove => inner.Disconnected -= value; }

    public Task ConnectAsync(CancellationToken ct) => line.Down ? throw new HttpRequestException("No route to server") : inner.ConnectAsync(ct);
    public Task<StationWelcome> HelloAsync(StationHello hello, CancellationToken ct) => Check(() => inner.HelloAsync(hello, ct));
    public Task ReportPendingAsync(int pending, CancellationToken ct) => Check(() => inner.ReportPendingAsync(pending, ct));

    public async Task<IReadOnlyList<EntryAck>> SendAsync(IReadOnlyList<EntryInput> entries, CancellationToken ct)
    {
        if (line.Down) throw new HttpRequestException("No route to server");
        var acks = await inner.SendAsync(entries, ct);
        if (Interlocked.Exchange(ref line.LoseNextAnswer, 0) == 1) throw new TimeoutException("The answer was lost");
        return acks;
    }

    private Task<T> Check<T>(Func<Task<T>> call) => line.Down ? throw new HttpRequestException("No route to server") : call();
    private Task Check(Func<Task> call) => line.Down ? throw new HttpRequestException("No route to server") : call();

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

internal sealed class FlakyLine
{
    public volatile bool Down;
    public int LoseNextAnswer;
}

/// <summary>Stage 3, WP06: the station keeps recording offline and catches up (US08), against the real server.</summary>
[Collection(PostgresCollection.Name)]
public class OfflineSyncTests(PostgresFixture pg)
{
    private static readonly SyncOptions Fast = new()
    {
        Poll = TimeSpan.FromMilliseconds(100),
        NoGroupRetry = TimeSpan.FromMilliseconds(200),
        Backoff = [TimeSpan.FromMilliseconds(100)],
        BatchSize = 7,
    };

    private static async Task<(CentralHost Host, TestStation Station, int Group)> SetupAsync(PostgresFixture pg, bool inGroup = true)
    {
        var host = await CentralHost.StartAsync(pg);
        var g = host.Global();
        var region = await g.PostAsync<RegionView>("/api/regions", new RegionInput("Sri Lanka", "Sri Lanka", "Asia/Colombo"));
        var room = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(region.Id, "Colombo 1"));
        var group = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("Lanka", TradeGroupScope.Region, region.Id, null, null, null));
        if (inGroup) await g.PutAsync<AssignResult>($"/api/rooms/{room.Id}/trade-group", new AssignRoomInput(group.Id));
        return (host, await host.RegisterStationAsync(g, room.Id), group.Id);
    }

    private static Func<IStationTransport> Link(CentralHost host, TestStation station, FlakyLine line) => () =>
        new FlakyTransport(new SignalRStationTransport(host.Server.BaseAddress, station.Key, o =>
        {
            o.Transports = HttpTransportType.WebSockets;
            o.SkipNegotiation = true;
            o.WebSocketFactory = async (context, ct) =>
            {
                var ws = host.Server.CreateWebSocketClient();
                ws.ConfigureRequest = r => { foreach (var (k, v) in context.Options.Headers) r.Headers[k] = v; };
                return await ws.ConnectAsync(context.Uri, ct);
            };
        }), line);

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for: {what}");
    }

    [Fact]
    public async Task Entries_typed_while_offline_wait_and_are_sent_in_typing_order_when_the_line_returns()
    {
        var (host, station, group) = await SetupAsync(pg);
        await using var _ = host;
        var line = new FlakyLine { Down = true };
        var outbox = new MemoryOutbox();
        await using var engine = new SyncEngine(outbox, Link(host, station, line), TimeProvider.System, Fast);
        using var stop = new CancellationTokenSource();
        var run = engine.RunAsync(stop.Token);

        var typed = DateTime.UtcNow;
        var entries = Enumerable.Range(1, 20).Select(q => LiveClients.Entry(q, typed: typed.AddMilliseconds(q))).ToList();
        foreach (var e in entries) outbox.Add(e);
        engine.Nudge();
        await Until(() => engine.Status is { Online: false, Waiting: 20 }, "Offline with 20 waiting");
        Assert.NotNull(engine.Status.Problem);
        Assert.Equal(0, await host.WithDbAsync(db => db.Entries.CountAsync()));

        line.Down = false;
        await Until(() => engine.Status is { Online: true, Waiting: 0 }, "Online with nothing waiting");
        Assert.Equal("Colombo 1", engine.Status.RoomName);

        var stored = await host.WithDbAsync(db => db.Entries.OrderBy(e => e.Sequence).ToListAsync());
        Assert.Equal(entries.Select(e => e.EntryId), stored.Select(e => e.EntryId));
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), stored.Select(e => e.Sequence));
        Assert.All(outbox.States, s => Assert.Equal(EntryAckStatus.Accepted, s));

        stop.Cancel();
        await run;
    }

    [Fact]
    public async Task A_lost_answer_means_a_resend_and_the_server_counts_the_entry_once()
    {
        var (host, station, _) = await SetupAsync(pg);
        await using var _h = host;
        var line = new FlakyLine { LoseNextAnswer = 1 };
        var outbox = new MemoryOutbox();
        await using var engine = new SyncEngine(outbox, Link(host, station, line), TimeProvider.System, Fast);
        using var stop = new CancellationTokenSource();
        var run = engine.RunAsync(stop.Token);

        outbox.Add(LiveClients.Entry(42));
        engine.Nudge();
        await Until(() => outbox.States.Single() is not null, "the entry is confirmed");
        Assert.Equal(EntryAckStatus.Duplicate, outbox.States.Single()); // the server already had it from the lost round
        Assert.Equal(1, await host.WithDbAsync(db => db.Entries.CountAsync()));

        stop.Cancel();
        await run;
    }

    [Fact]
    public async Task A_station_whose_room_has_no_group_keeps_its_entries_until_the_room_joins_one()
    {
        var (host, station, group) = await SetupAsync(pg, inGroup: false);
        await using var _ = host;
        var outbox = new MemoryOutbox();
        await using var engine = new SyncEngine(outbox, Link(host, station, new FlakyLine()), TimeProvider.System, Fast);
        using var stop = new CancellationTokenSource();
        var run = engine.RunAsync(stop.Token);

        outbox.Add(LiveClients.Entry(5));
        engine.Nudge();
        await Until(() => engine.Status is { Online: true, Problem: not null }, "told the room has no group");
        Assert.Equal(1, engine.Status.Waiting);

        await host.Global().PutAsync<AssignResult>($"/api/rooms/{station.RoomId}/trade-group", new AssignRoomInput(group));
        await Until(() => engine.Status is { Waiting: 0, Problem: null }, "sent after the room joined");
        Assert.Equal(1, await host.WithDbAsync(db => db.Entries.CountAsync()));

        stop.Cancel();
        await run;
    }
}
