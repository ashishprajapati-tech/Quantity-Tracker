using System.Net;
using Microsoft.AspNetCore.Http.Connections;
using QuantityTracker.Central.Security;
using QuantityTracker.CentralClient;
using QuantityTracker.Infrastructure.Central;

namespace QuantityTracker.Central.Tests;

/// <summary>
/// Stage 5, WP08: the client side of the desktop admin screens: the API client for set-up, the where-to-work picker, and the
/// live board that adds up the open trade, shows rooms online or offline and carries Submit, blocked and override (US02, US05-US07).
/// </summary>
[Collection(PostgresCollection.Name)]
public class AdminConsoleTests(PostgresFixture pg)
{
    private const string IndiaAdmin = "india@qtc.test";
    private const string Mumbai1Admin = "m1@qtc.test";

    private sealed record World(CentralHost Host, int India, int Uae, int Mumbai1, int Mumbai2, int Dubai1, int IndiaGroup, int GlobalGroup);

    private static CentralApi Api(CentralHost host, string email) => new(host.As(email));

    private static LiveWatcher Watcher(CentralHost host, string email) => new(host.Server.BaseAddress, () => Task.FromResult<string?>(null), o =>
    {
        o.Transports = HttpTransportType.WebSockets;
        o.SkipNegotiation = true;
        o.WebSocketFactory = async (context, ct) =>
        {
            var ws = host.Server.CreateWebSocketClient();
            ws.ConfigureRequest = r => r.Headers[DevHeaderAuthenticationHandler.Header] = email;
            return await ws.ConnectAsync(context.Uri, ct);
        };
    });

    /// <summary>Set up through the API client, as the desktop set-up screens do.</summary>
    private async Task<World> WorldAsync()
    {
        var host = await CentralHost.StartAsync(pg);
        var g = Api(host, CentralHost.GlobalEmail);
        var india = await g.CreateRegionAsync(new RegionInput("India", "India", "Asia/Kolkata"));
        var uae = await g.CreateRegionAsync(new RegionInput("UAE", "UAE", "Asia/Dubai"));
        var m1 = await g.CreateRoomAsync(new RoomInput(india.Id, "Mumbai 1"));
        var m2 = await g.CreateRoomAsync(new RoomInput(india.Id, "Mumbai 2"));
        var d1 = await g.CreateRoomAsync(new RoomInput(uae.Id, "Dubai 1"));
        var indiaGroup = await g.CreateTradeGroupAsync(new TradeGroupInput("India floor", TradeGroupScope.Region, india.Id, null, null, null));
        var globalGroup = await g.CreateTradeGroupAsync(new TradeGroupInput("Global floor", TradeGroupScope.AllRegions, null, null, null, "Asia/Kolkata"));
        await g.AssignRoomAsync(m1.Id, globalGroup.Id);
        await g.AssignRoomAsync(m2.Id, indiaGroup.Id);
        await g.AssignRoomAsync(d1.Id, globalGroup.Id);
        await g.CreateUserAsync(new UserInput(IndiaAdmin, "India", Role.Region, india.Id, null));
        await g.CreateUserAsync(new UserInput(Mumbai1Admin, "M1", Role.Room, null, m1.Id));
        return new World(host, india.Id, uae.Id, m1.Id, m2.Id, d1.Id, indiaGroup.Id, globalGroup.Id);
    }

    private static async Task<BoardView> UntilAsync(LiveWatcher w, Func<BoardView, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (w.Current is { } v && done(v)) return v;
            await Task.Delay(20);
        }
        throw new TimeoutException($"The board did not reach the expected state. Last: {w.Current}");
    }

    private static DateTime Now(World w) => w.Host.Clock.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task The_api_client_covers_set_up_station_pcs_and_the_audit_log()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = Api(w.Host, CentralHost.GlobalEmail);

        Assert.Equal(Role.Global, (await g.MeAsync()).Role);
        Assert.Equal(["India", "UAE"], (await g.RegionsAsync()).Select(r => r.Name));
        Assert.Equal("Mumbai One", (await g.RenameRoomAsync(w.Mumbai1, "Mumbai One")).Name);
        Assert.Equal(RecordStatus.Retired, (await g.SetRegionStatusAsync((await g.CreateRegionAsync(new RegionInput("Sri Lanka", "Sri Lanka", "Asia/Colombo"))).Id, RecordStatus.Retired)).Status);

        var code = await g.IssueRegistrationCodeAsync(w.Mumbai2);
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", code.Code);
        var reg = await w.Host.CreateClient().PostAsync<RegisterStationResponse>("/station/register", new RegisterStationRequest(code.Code, "MUM2-PC1"));
        var station = Assert.Single(await g.StationsAsync());
        Assert.Equal((reg.StationId, "MUM2-PC1", false), (station.Id, station.PcName, station.Online));
        Assert.Equal(StationStatus.Revoked, (await g.RevokeStationAsync(station.Id)).Status);

        var users = await g.UsersAsync();
        Assert.Equal(RecordStatus.Retired, (await g.SetUserStatusAsync(users.Single(u => u.Email == Mumbai1Admin).Id, RecordStatus.Retired)).Status);

        var page1 = await g.AuditAsync(take: 5);
        Assert.Equal(5, page1.Count);
        var page2 = await g.AuditAsync(before: page1[^1].Id, take: 5);
        Assert.All(page2, a => Assert.True(a.Id < page1[^1].Id));
        Assert.Contains(await g.AuditAsync(take: 500), a => a.Action.StartsWith("station.") && a.Action.Contains("revoke"));

        // The server's explanation reaches the screen as it is.
        var e = await Assert.ThrowsAsync<CentralApiException>(() => Api(w.Host, IndiaAdmin).CreateRegionAsync(new RegionInput("X", "X", "Asia/Kolkata")));
        Assert.Equal(HttpStatusCode.Forbidden, e.Status);
        Assert.False(string.IsNullOrWhiteSpace(e.Message));
    }

    [Fact]
    public async Task Each_admin_is_offered_the_groups_they_control_first()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;

        async Task<IReadOnlyList<WorkChoice>> ChoicesAsync(string email)
        {
            var api = Api(w.Host, email);
            return WorkPicker.Choices(await api.MeAsync(), await api.TradeGroupsAsync(), await api.RoomsAsync(), await api.RegionsAsync());
        }

        var india = await ChoicesAsync(IndiaAdmin);
        Assert.Equal(["India floor", "Global floor"], india.Select(c => c.Group.Name));
        Assert.True(india[0].Controls);
        Assert.False(india[1].Controls);
        Assert.EndsWith("view only", india[1].Label);

        // Mumbai 1 sits in the global group: its room admin only watches it.
        var m1 = await ChoicesAsync(Mumbai1Admin);
        Assert.Equal("Global floor", m1[0].Group.Name);
        Assert.False(m1[0].Controls);

        var global = await ChoicesAsync(CentralHost.GlobalEmail);
        Assert.Equal("Global floor", global[0].Group.Name); // all regions first for the global admin
        Assert.All(global, c => Assert.True(c.Controls));
    }

    [Fact]
    public async Task The_live_board_adds_up_and_hides_other_regions_rooms()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = w.Host.Global();
        var mumbai = await w.Host.RegisterStationAsync(g, w.Mumbai1, "MUM1-PC1");
        var dubai = await w.Host.RegisterStationAsync(g, w.Dubai1, "DXB1-PC1");
        await using var mumbaiLink = await w.Host.StationHubAsync(mumbai);
        await using var dubaiLink = await w.Host.StationHubAsync(dubai);
        await mumbai.SendAsync(LiveClients.Entry(10, "NP-1", "Asha", Now(w)));
        await dubai.SendAsync(LiveClients.Entry(7, "NP-9", "Omar", Now(w)));

        // The India admin watches the global floor: Dubai's entries count, but only as "Other rooms".
        await using var india = Watcher(w.Host, IndiaAdmin);
        await india.StartAsync();
        var view = await india.WatchAsync(w.GlobalGroup);
        Assert.False(view.CanControl);
        Assert.Equal((1, 10L), (view.Mine.Count, view.Mine.Quantity));
        Assert.Equal((1, 7L), (view.Other.Count, view.Other.Quantity));
        Assert.Equal(17, view.Total.Quantity);
        Assert.Equal(["Mumbai 1", "Dubai 1"], view.Rooms.Select(r => r.Name));
        Assert.True(view.Rooms.All(r => r.Online));
        Assert.Equal("Asha", Assert.Single(view.Recent).OperatorName);

        // New entries arrive live, in both columns.
        await mumbai.SendAsync(LiveClients.Entry(5, typed: Now(w)), LiveClients.Entry(6, typed: Now(w)));
        await dubai.SendAsync(LiveClients.Entry(100, typed: Now(w)));
        view = await UntilAsync(india, v => v.Total.Count == 5);
        Assert.Equal((3, 21L, 2, 107L), (view.Mine.Count, view.Mine.Quantity, view.Other.Count, view.Other.Quantity));
        Assert.Equal([21L, 0L], view.Rooms.Select(r => r.Quantity));
        Assert.Equal(5, view.LastSequence);

        // Switching groups loads that group's board.
        view = await india.WatchAsync(w.IndiaGroup);
        Assert.True(view.CanControl);
        Assert.Equal(0, view.Total.Count);
        Assert.Equal(["Mumbai 2"], view.Rooms.Select(r => r.Name));
    }

    [Fact]
    public async Task An_offline_room_blocks_submit_and_the_global_admin_overrides_with_a_reason()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = Api(w.Host, CentralHost.GlobalEmail);
        var mumbai = await w.Host.RegisterStationAsync(w.Host.Global(), w.Mumbai1, "MUM1-PC1");
        var dubai = await w.Host.RegisterStationAsync(w.Host.Global(), w.Dubai1, "DXB1-PC1");
        await using var mumbaiLink = await w.Host.StationHubAsync(mumbai);
        var dubaiLink = await w.Host.StationHubAsync(dubai);
        await mumbai.SendAsync(LiveClients.Entry(10, typed: Now(w)));
        await dubai.SendAsync(LiveClients.Entry(20, typed: Now(w)));

        await using var boss = Watcher(w.Host, CentralHost.GlobalEmail);
        await boss.StartAsync();
        var submitted = new TaskCompletionSource<TradeChanged>(TaskCreationOptions.RunContinuationsAsynchronously);
        boss.TradeSubmitted += t => submitted.TrySetResult(t);
        var view = await boss.WatchAsync(w.GlobalGroup);
        Assert.True(view.CanControl);
        Assert.Empty(view.OfflineRooms);
        var trade = view.OpenTrade!;

        await dubaiLink.DisposeAsync(); // Dubai's line drops
        view = await UntilAsync(boss, v => v.OfflineRooms.Count == 1);
        Assert.Equal(["Dubai 1"], view.OfflineRooms);

        var blocked = await Assert.ThrowsAsync<CentralApiException>(() => g.SubmitAsync(w.GlobalGroup, trade.Id));
        Assert.Equal(HttpStatusCode.Conflict, blocked.Status);
        Assert.Equal(["Dubai 1"], blocked.BlockedRooms);

        w.Host.Clock.Advance(TimeSpan.FromMinutes(5));
        var result = await g.SubmitAsync(w.GlobalGroup, trade.Id, "Dubai line down; their PC keeps its entries.");
        Assert.Equal((2, 30L), (result.Submitted.Count, result.Submitted.Quantity));

        var pushed = await submitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(result.OpenTrade, pushed.OpenTrade);
        view = await UntilAsync(boss, v => v.OpenTrade?.Id == result.OpenTrade.Id);
        Assert.Equal(0, view.Total.Count);
        Assert.Equal("Dubai line down; their PC keeps its entries.", view.LastSubmitted!.OverrideReason);

        // Entries after Submit land in the new trade on the board.
        await mumbai.SendAsync(LiveClients.Entry(3, typed: Now(w)));
        view = await UntilAsync(boss, v => v.Total.Count == 1);
        Assert.Equal(3, view.Mine.Quantity);

        // Someone already submitted: the second press says so.
        var again = await Assert.ThrowsAsync<CentralApiException>(() => g.SubmitAsync(w.GlobalGroup, trade.Id, "Dubai line down; their PC keeps its entries."));
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        Assert.Contains("Already submitted", again.Message);
        Assert.Empty(again.BlockedRooms);
    }

    // ---------- the board on its own ----------

    private static LiveEntry E(long seq, int qty, long trade = 1, bool other = false, int room = 1) =>
        new(9, trade, seq, qty, DateTime.UtcNow, false, other, other ? null : Guid.NewGuid(), other ? null : room, null, null, null, null);

    private static LiveSnapshot Snap(long last, params LiveEntry[] entries) =>
        new(9, "Floor", "Asia/Kolkata", true, new LiveTrade(1, "T-1", DateTime.UtcNow), last,
            [new LiveRoom(1, "Room A", 1, true, true, 0, 1), new LiveRoom(2, "Room B", 2, false, true, 0, 1)],
            entries.Where(e => !e.Other).ToList(), new LiveTotals(entries.Count(e => e.Other), entries.Where(e => e.Other).Sum(e => (long)e.Quantity)));

    [Fact]
    public void The_board_ignores_repeats_and_reports_a_missing_entry()
    {
        var b = new LiveTradeBoard(9);
        Assert.False(b.Load(Snap(2, E(1, 5), E(2, 7, other: true))));
        Assert.False(b.AddEntries([E(2, 7, other: true), E(3, 1)])); // 2 again: ignored
        Assert.True(b.AddEntries([E(5, 100)]));                      // 4 missing
        Assert.Equal(3, b.LastSequence);
        Assert.False(b.AddEntries([E(4, 2), E(5, 100)]));            // the catch-up fills it
        var v = b.View()!;
        Assert.Equal((4, 108L, 1, 7L), (v.Mine.Count, v.Mine.Quantity, v.Other.Count, v.Other.Quantity));
        Assert.Equal([5L, 4L, 3L, 1L], v.Recent.Select(e => e.Sequence)); // newest first, the viewer's rooms only
    }

    [Fact]
    public void Events_that_overtake_the_snapshot_are_replayed_onto_it()
    {
        var b = new LiveTradeBoard(9);
        Assert.False(b.AddEntries([E(2, 4), E(3, 6)]));  // arrived while Watch was in flight
        b.ApplyRoomStatus(new RoomStatus(9, 2, false, 3));
        Assert.Null(b.View());
        Assert.False(b.Load(Snap(2, E(1, 1), E(2, 4))));  // the snapshot already holds 2
        var v = b.View()!;
        Assert.Equal((3, 11L), (v.Mine.Count, v.Mine.Quantity));
        Assert.Equal(["Room B"], v.OfflineRooms);
        Assert.Equal(3, v.Rooms.Single(r => r.Name == "Room B").Pending);
    }

    [Fact]
    public void A_submit_starts_the_board_again_even_when_new_entries_came_first()
    {
        var b = new LiveTradeBoard(9);
        b.Load(Snap(2, E(1, 5), E(2, 7, other: true)));
        b.AddEntries([E(3, 9, trade: 2)]); // the new trade's first entry beat the trade event
        var submitted = new SubmittedTrade(1, "T-1", DateTime.UtcNow, DateTime.UtcNow, "boss", 2, 12, null);
        b.ApplyTrade(new TradeChanged(9, submitted, new LiveTrade(2, "T-2", DateTime.UtcNow), 2));
        var v = b.View()!;
        Assert.Equal("T-2", v.OpenTrade!.Name);
        Assert.Equal((1, 9L, 0, 0L), (v.Mine.Count, v.Mine.Quantity, v.Other.Count, v.Other.Quantity));
        Assert.Equal(submitted, v.LastSubmitted);
        b.ApplyTrade(new TradeChanged(9, submitted, new LiveTrade(1, "T-1", DateTime.UtcNow), 2)); // stale: ignored
        Assert.Equal("T-2", b.View()!.OpenTrade!.Name);
    }

    [Fact]
    public void The_admin_pc_keeps_the_google_client_secret_encrypted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qtc-admin-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "central-admin.json");
            var store = new AdminConnectionStore(path, new ReversingProtector());
            store.Save(" https://qtc.example.com ", " client-1 ", "s3cret-value");
            Assert.DoesNotContain("s3cret-value", File.ReadAllText(path));

            var again = new AdminConnectionStore(path, new ReversingProtector());
            Assert.Equal(("https://qtc.example.com/", "client-1", "s3cret-value"), (again.Current!.ServerUrl, again.Current.ClientId, again.ClientSecret));
            again.Save("https://qtc.example.com", "client-2", null); // empty box: keep the saved secret
            Assert.Equal("s3cret-value", again.ClientSecret);
            again.Save("https://qtc.example.com", "client-2", "");   // cleared on purpose
            Assert.Null(again.ClientSecret);

            Assert.Throws<QuantityTracker.Core.Models.DomainValidationException>(() => again.Save("http://qtc.example.com", "client-2", null));
            Assert.Throws<QuantityTracker.Core.Models.DomainValidationException>(() => again.Save("https://qtc.example.com", " ", null));
            again.Save("http://localhost:5080", "client-2", null); // a server on this PC may use plain http
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
