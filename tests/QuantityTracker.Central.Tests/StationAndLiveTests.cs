using System.Net;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Services;
using QuantityTracker.Contracts;

namespace QuantityTracker.Central.Tests;

/// <summary>Stage 2: station registration (WP04, US03) and live sync (WP05, US05, BR01-BR03) against real PostgreSQL.</summary>
[Collection(PostgresCollection.Name)]
public class StationAndLiveTests(PostgresFixture pg)
{
    private const string IndiaAdmin = "india@qtc.test";
    private const string UaeAdmin = "uae@qtc.test";
    private const string Mumbai1Admin = "m1@qtc.test";

    /// <summary>
    /// India (Mumbai 1, Mumbai 2) and UAE (Dubai 1) rooms all in one all-regions trade group, a fourth room (Pune 1) in
    /// no group, and an admin for each scope.
    /// </summary>
    private sealed record World(CentralHost Host, int India, int Uae, int Mumbai1, int Mumbai2, int Dubai1, int Pune1, int GroupId)
    {
        public HttpClient Global => Host.Global();
    }

    private async Task<World> WorldAsync()
    {
        var host = await CentralHost.StartAsync(pg);
        var g = host.Global();
        var india = await g.PostAsync<RegionView>("/api/regions", new RegionInput("India", "India", "Asia/Kolkata"));
        var uae = await g.PostAsync<RegionView>("/api/regions", new RegionInput("UAE", "UAE", "Asia/Dubai"));
        var m1 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(india.Id, "Mumbai 1"));
        var m2 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(india.Id, "Mumbai 2"));
        var p1 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(india.Id, "Pune 1"));
        var d1 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(uae.Id, "Dubai 1"));
        var group = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("Global floor", TradeGroupScope.AllRegions, null, null, null, "Asia/Kolkata"));
        foreach (var r in new[] { m1, m2, d1 })
            await g.PutAsync<AssignResult>($"/api/rooms/{r.Id}/trade-group", new AssignRoomInput(group.Id));
        await g.PostAsync<UserView>("/api/users", new UserInput(IndiaAdmin, "India", Role.Region, india.Id, null));
        await g.PostAsync<UserView>("/api/users", new UserInput(UaeAdmin, "UAE", Role.Region, uae.Id, null));
        await g.PostAsync<UserView>("/api/users", new UserInput(Mumbai1Admin, "Mumbai 1", Role.Room, null, m1.Id));
        return new World(host, india.Id, uae.Id, m1.Id, m2.Id, d1.Id, p1.Id, group.Id);
    }

    private DateTime Now(World w) => w.Host.Clock.GetUtcNow().UtcDateTime;

    // ---------- WP04: registration ----------

    [Fact]
    public async Task A_code_registers_one_pc_once_and_the_pc_then_sends_entries_with_its_own_key()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var code = await w.Global.PostAsync<RegistrationCodeView>($"/api/rooms/{w.Mumbai1}/registration-codes", new { });
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", code.Code);
        Assert.Equal(Now(w).AddMinutes(30), code.ExpiresAtUtc);

        var anon = w.Host.CreateClient();
        var reg = await anon.PostAsync<RegisterStationResponse>("/station/register", new RegisterStationRequest(code.Code.ToLowerInvariant().Replace("-", " "), "MUM1-PC01"));
        Assert.Equal(w.Mumbai1, reg.RoomId);
        Assert.Equal(HttpStatusCode.BadRequest, (await anon.PostRawAsync("/station/register", new RegisterStationRequest(code.Code, "MUM1-PC02"))).StatusCode);

        // No person is signed in on the PC: the key alone is enough.
        var acks = await w.Host.StationClient(reg.Key).PostAsync<List<EntryAck>>("/station/entries", new[] { LiveClients.Entry(5, typed: Now(w)) });
        Assert.Equal(EntryAckStatus.Accepted, Assert.Single(acks).Status);

        // Neither the code nor the key is stored as such.
        var stored = await w.Host.WithDbAsync(async db => (await db.Stations.SingleAsync(), await db.RegistrationCodes.SingleAsync()));
        Assert.NotEqual(reg.Key, stored.Item1.KeyHash);
        Assert.DoesNotContain(code.Code.Replace("-", ""), stored.Item2.CodeHash);
        Assert.Equal(reg.StationId, stored.Item2.StationId);
    }

    [Fact]
    public async Task A_code_expires_after_30_minutes()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var code = await w.Global.PostAsync<RegistrationCodeView>($"/api/rooms/{w.Mumbai1}/registration-codes", new { });
        w.Host.Clock.Advance(TimeSpan.FromMinutes(30));
        var r = await w.Host.CreateClient().PostRawAsync("/station/register", new RegisterStationRequest(code.Code, "PC"));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("expired", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Only_global_and_the_rooms_region_admin_issue_codes()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        Assert.Equal(HttpStatusCode.OK, (await w.Host.As(IndiaAdmin).PostRawAsync($"/api/rooms/{w.Mumbai1}/registration-codes", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Host.As(UaeAdmin).PostRawAsync($"/api/rooms/{w.Mumbai1}/registration-codes", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Host.As(Mumbai1Admin).PostRawAsync($"/api/rooms/{w.Mumbai1}/registration-codes", new { })).StatusCode);
    }

    [Fact]
    public async Task Guessing_codes_is_rate_limited()
    {
        await using var host = await CentralHost.StartAsync(pg);
        var anon = host.CreateClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++)
            statuses.Add((await anon.PostRawAsync("/station/register", new RegisterStationRequest("AAAA-AAAA", "PC"))).StatusCode);
        Assert.Equal(10, statuses.Count(s => s == HttpStatusCode.BadRequest));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }

    [Fact]
    public async Task A_revoked_pc_is_cut_off_at_once_and_refused_afterwards()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var station = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        await using var hub = await w.Host.StationHubAsync(station);

        var view = await w.Host.As(IndiaAdmin).PostAsync<StationView>($"/api/stations/{station.Id}/revoke", new { });
        Assert.Equal(StationStatus.Revoked, view.Status);
        await hub.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.Unauthorized, (await station.Http.PostRawAsync("/station/entries", new[] { LiveClients.Entry(1) })).StatusCode);
        var audit = await w.Host.Global().GetAsync<List<QuantityTracker.Central.Endpoints.AuditView>>("/api/audit?take=500");
        Assert.Contains(audit, a => a.Action == "station.revoked" && a.Actor == IndiaAdmin);
        Assert.Contains(audit, a => a.Action == "station.registered");
    }

    [Fact]
    public async Task A_station_cannot_use_admin_functions_and_an_admin_cannot_send_entries()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var station = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        Assert.Equal(HttpStatusCode.Forbidden, (await station.Http.GetAsync("/api/rooms")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Global.PostRawAsync("/station/entries", new[] { LiveClients.Entry(1) })).StatusCode);

        await using var stationHub = await w.Host.StationHubAsync(station);
        await Assert.ThrowsAsync<HubException>(() => stationHub.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, w.GroupId));
        await using var adminHub = await w.Host.AdminHubAsync(CentralHost.GlobalEmail);
        await Assert.ThrowsAsync<HubException>(() => adminHub.Connection.InvokeAsync<List<EntryAck>>(LiveHubNames.SendEntries, new[] { LiveClients.Entry(1) }));
    }

    // ---------- WP05: entries ----------

    [Fact]
    public async Task Entries_get_arrival_time_and_gapless_sequence_numbers_and_go_into_the_open_trade()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var station = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        var typed = Now(w).AddTicks(1_234_567);
        w.Host.Clock.Advance(TimeSpan.FromMilliseconds(40));

        var acks = await station.SendAsync(LiveClients.Entry(3, typed: typed), LiveClients.Entry(4, typed: typed), LiveClients.Entry(5, typed: typed));
        Assert.Equal([1L, 2L, 3L], acks.Select(a => a.Sequence!.Value));
        Assert.All(acks, a => Assert.False(a.Late));

        var rows = await w.Host.WithDbAsync(db => db.Entries.OrderBy(e => e.Sequence).ToListAsync());
        var trade = await w.Host.WithDbAsync(db => db.Trades.SingleAsync());
        Assert.All(rows, e => Assert.Equal(trade.Id, e.TradeId));
        Assert.All(rows, e => Assert.Equal(Now(w), e.ArrivedAtUtc));
        Assert.All(rows, e => Assert.Equal(typed.AddTicks(-7), e.TypedAtUtc)); // kept to the microsecond
        Assert.Equal(3, await w.Host.WithDbAsync(db => db.TradeGroups.Where(g => g.Id == w.GroupId).Select(g => g.LastSequence).SingleAsync()));
    }

    [Fact]
    public async Task A_resent_entry_is_counted_once_even_when_the_copies_race()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var station = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        var entry = LiveClients.Entry(7, typed: Now(w));

        var first = Assert.Single(await station.SendAsync(entry));
        var again = Assert.Single(await station.SendAsync(entry));
        Assert.Equal(EntryAckStatus.Duplicate, again.Status);
        Assert.Equal(first.Sequence, again.Sequence);

        var racing = LiveClients.Entry(8, typed: Now(w));
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => station.SendAsync(racing, racing)));
        Assert.Single(results.SelectMany(r => r).Where(a => a.Status == EntryAckStatus.Accepted));
        Assert.Single(results.SelectMany(r => r).Select(a => a.Sequence).Distinct());
        Assert.Equal(2, await w.Host.WithDbAsync(db => db.Entries.CountAsync()));
    }

    [Fact]
    public async Task Many_stations_sending_at_once_get_unique_sequence_numbers_with_no_gaps()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var stations = new[]
        {
            await w.Host.RegisterStationAsync(w.Global, w.Mumbai1, "M1"),
            await w.Host.RegisterStationAsync(w.Global, w.Mumbai2, "M2"),
            await w.Host.RegisterStationAsync(w.Global, w.Dubai1, "D1"),
        };
        await Task.WhenAll(stations.SelectMany(s => Enumerable.Range(0, 5).Select(_ =>
            s.SendAsync(Enumerable.Range(1, 20).Select(q => LiveClients.Entry(q, typed: Now(w))).ToArray()))));

        var sequences = await w.Host.WithDbAsync(db => db.Entries.OrderBy(e => e.Sequence).Select(e => e.Sequence).ToListAsync());
        Assert.Equal(Enumerable.Range(1, 300).Select(i => (long)i), sequences);
    }

    [Fact]
    public async Task An_entry_typed_before_its_trade_opened_is_flagged_late()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var station = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        var opened = await w.Host.WithDbAsync(db => db.Trades.Select(t => t.OpenedAtUtc).SingleAsync());
        var acks = await station.SendAsync(LiveClients.Entry(1, typed: opened.AddSeconds(-90)), LiveClients.Entry(1, typed: opened.AddSeconds(1)));
        Assert.True(acks[0].Late);
        Assert.False(acks[1].Late);
    }

    [Fact]
    public async Task A_room_in_no_group_is_told_to_keep_its_entries_and_bad_entries_are_rejected()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var pune = await w.Host.RegisterStationAsync(w.Global, w.Pune1);
        Assert.Equal(EntryAckStatus.NoTradeGroup, Assert.Single(await pune.SendAsync(LiveClients.Entry(1))).Status);

        var mumbai = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        var acks = await mumbai.SendAsync(LiveClients.Entry(0), LiveClients.Entry(2, numpad: " "), LiveClients.Entry(3));
        Assert.Equal([EntryAckStatus.Rejected, EntryAckStatus.Rejected, EntryAckStatus.Accepted], acks.Select(a => a.Status));
        Assert.Equal(1L, acks[2].Sequence);
        Assert.Equal(1, await w.Host.WithDbAsync(db => db.Entries.CountAsync()));
    }

    // ---------- WP05: live dashboards ----------

    [Fact]
    public async Task Every_dashboard_gets_each_entry_live_in_detail_for_its_own_scope_and_as_other_rooms_otherwise()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var mumbai = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        await using var global = await w.Host.AdminHubAsync(CentralHost.GlobalEmail);
        await using var india = await w.Host.AdminHubAsync(IndiaAdmin);
        await using var uae = await w.Host.AdminHubAsync(UaeAdmin);
        await using var room = await w.Host.AdminHubAsync(Mumbai1Admin);
        foreach (var p in new[] { global, india, uae, room }) await p.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, w.GroupId);

        await using var station = await w.Host.StationHubAsync(mumbai);
        var acks = await station.Connection.InvokeAsync<List<EntryAck>>(LiveHubNames.SendEntries, new[] { LiveClients.Entry(12, "NP-3", "Ravi", Now(w)) });
        Assert.Equal(EntryAckStatus.Accepted, Assert.Single(acks).Status);

        foreach (var p in new[] { global, india, room })
        {
            var e = await p.NextEntryAsync();
            Assert.False(e.Other);
            Assert.Equal(("NP-3", "Ravi", 12, 1L, w.Mumbai1), (e.NumpadId, e.OperatorName, e.Quantity, e.Sequence, e.RoomId!.Value));
        }
        var other = await uae.NextEntryAsync();
        Assert.True(other.Other);
        Assert.Equal((12, 1L), (other.Quantity, other.Sequence));
        Assert.Null(other.RoomId);
        Assert.Null(other.OperatorName);
        Assert.Null(other.NumpadId);
    }

    [Fact]
    public async Task Watching_gives_a_snapshot_with_my_rooms_in_detail_and_the_rest_as_one_total()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var mumbai = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        var dubai = await w.Host.RegisterStationAsync(w.Global, w.Dubai1);
        await mumbai.SendAsync(LiveClients.Entry(10, typed: Now(w)), LiveClients.Entry(20, typed: Now(w)));
        await dubai.SendAsync(LiveClients.Entry(5, typed: Now(w)));

        await using var uae = await w.Host.AdminHubAsync(UaeAdmin);
        var snap = await uae.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, w.GroupId);
        Assert.False(snap.CanControl);
        Assert.Equal(3, snap.LastSequence);
        Assert.Equal("T-261221-01", snap.OpenTrade!.Name);
        var mine = Assert.Single(snap.Entries);
        Assert.Equal((5, w.Dubai1), (mine.Quantity, mine.RoomId!.Value));
        Assert.Equal(new LiveTotals(2, 30), snap.OtherRooms);
        Assert.Equal([w.Dubai1], snap.Rooms.Where(r => r.InScope).Select(r => r.RoomId));
        Assert.Equal(3, snap.Rooms.Count);

        await using var global = await w.Host.AdminHubAsync(CentralHost.GlobalEmail);
        var all = await global.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, w.GroupId);
        Assert.True(all.CanControl);
        Assert.Equal(3, all.Entries.Count);
        Assert.Equal(new LiveTotals(0, 0), all.OtherRooms);
    }

    [Fact]
    public async Task A_dashboard_that_missed_entries_gets_them_by_sequence_number()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var mumbai = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        await mumbai.SendAsync(Enumerable.Range(1, 5).Select(q => LiveClients.Entry(q, typed: Now(w))).ToArray());

        await using var uae = await w.Host.AdminHubAsync(UaeAdmin);
        var missed = await uae.Connection.InvokeAsync<List<LiveEntry>>(LiveHubNames.GetSince, w.GroupId, 2L);
        Assert.Equal([3L, 4L, 5L], missed.Select(e => e.Sequence));
        Assert.All(missed, e => Assert.True(e.Other));

        await using var india = await w.Host.AdminHubAsync(IndiaAdmin);
        Assert.All(await india.Connection.InvokeAsync<List<LiveEntry>>(LiveHubNames.GetSince, w.GroupId, 0L), e => Assert.False(e.Other));
    }

    [Fact]
    public async Task Nobody_watches_a_group_they_cannot_see()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var india = await w.Global.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("India only", TradeGroupScope.Region, w.India, null, null, null));
        await using var uae = await w.Host.AdminHubAsync(UaeAdmin);
        await Assert.ThrowsAsync<HubException>(() => uae.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, india.Id));
        await Assert.ThrowsAsync<HubException>(() => uae.Connection.InvokeAsync<List<LiveEntry>>(LiveHubNames.GetSince, india.Id, 0L));
    }

    [Fact]
    public async Task Dashboards_see_each_room_go_online_and_offline_with_its_waiting_count()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var mumbai = await w.Host.RegisterStationAsync(w.Global, w.Mumbai1);
        await using var uae = await w.Host.AdminHubAsync(UaeAdmin);
        var snap = await uae.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, w.GroupId);
        Assert.All(snap.Rooms, r => Assert.False(r.Online));

        var station = await w.Host.StationHubAsync(mumbai);
        await uae.RoomStatusAsync(s => s.RoomId == w.Mumbai1 && s.Online);

        var welcome = await station.Connection.InvokeAsync<StationWelcome>(LiveHubNames.Hello, new StationHello(Now(w).AddSeconds(3), 4));
        Assert.Equal((w.Mumbai1, w.GroupId), (welcome.RoomId, welcome.TradeGroupId!.Value));
        Assert.Equal(3000, welcome.ClockSkewMs, 1);
        await uae.RoomStatusAsync(s => s.RoomId == w.Mumbai1 && s.Pending == 4);

        await station.Connection.InvokeAsync(LiveHubNames.ReportPending, 0);
        await uae.RoomStatusAsync(s => s.RoomId == w.Mumbai1 && s.Online && s.Pending == 0);

        await station.DisposeAsync();
        await uae.RoomStatusAsync(s => s.RoomId == w.Mumbai1 && !s.Online);
        Assert.False(Assert.Single(await w.Global.GetAsync<List<StationView>>("/api/stations")).Online);
    }
}
