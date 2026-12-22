using System.Net;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Endpoints;
using QuantityTracker.Central.Services;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Tests;

/// <summary>Stage 3, WP07: Submit on the server (US06), blocked by an offline room, global override (US07).</summary>
[Collection(PostgresCollection.Name)]
public class SubmitTests(PostgresFixture pg)
{
    private const string IndiaAdmin = "india@qtc.test";
    private const string UaeAdmin = "uae@qtc.test";
    private const string Mumbai1Admin = "m1@qtc.test";

    private sealed record World(CentralHost Host, int India, int Mumbai1, int Mumbai2, int Dubai1, int IndiaGroup, int GlobalGroup);

    /// <summary>India group (Mumbai 1, Mumbai 2) controlled by the India admin; a global group holding Dubai 1.</summary>
    private async Task<World> WorldAsync()
    {
        var host = await CentralHost.StartAsync(pg);
        var g = host.Global();
        var india = await g.PostAsync<RegionView>("/api/regions", new RegionInput("India", "India", "Asia/Kolkata"));
        var uae = await g.PostAsync<RegionView>("/api/regions", new RegionInput("UAE", "UAE", "Asia/Dubai"));
        var m1 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(india.Id, "Mumbai 1"));
        var m2 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(india.Id, "Mumbai 2"));
        var d1 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(uae.Id, "Dubai 1"));
        var indiaGroup = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("India floor", TradeGroupScope.Region, india.Id, null, null, null));
        var globalGroup = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("Global floor", TradeGroupScope.AllRegions, null, null, null, "Asia/Kolkata"));
        await g.PutAsync<AssignResult>($"/api/rooms/{m1.Id}/trade-group", new AssignRoomInput(indiaGroup.Id));
        await g.PutAsync<AssignResult>($"/api/rooms/{m2.Id}/trade-group", new AssignRoomInput(indiaGroup.Id));
        await g.PutAsync<AssignResult>($"/api/rooms/{d1.Id}/trade-group", new AssignRoomInput(globalGroup.Id));
        await g.PostAsync<UserView>("/api/users", new UserInput(IndiaAdmin, "India", Role.Region, india.Id, null));
        await g.PostAsync<UserView>("/api/users", new UserInput(UaeAdmin, "UAE", Role.Region, uae.Id, null));
        await g.PostAsync<UserView>("/api/users", new UserInput(Mumbai1Admin, "M1", Role.Room, null, m1.Id));
        return new World(host, india.Id, m1.Id, m2.Id, d1.Id, indiaGroup.Id, globalGroup.Id);
    }

    private static async Task<long> OpenTradeAsync(World w, int group) =>
        await w.Host.WithDbAsync(db => db.Trades.Where(t => t.TradeGroupId == group && t.Status == TradeStatus.Open).Select(t => t.Id).SingleAsync());

    private DateTime Now(World w) => w.Host.Clock.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task The_controller_submits_once_and_every_dashboard_sees_the_next_trade()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var station = await w.Host.RegisterStationAsync(w.Host.Global(), w.Mumbai1);
        await using var link = await w.Host.StationHubAsync(station); // the room is online
        await station.SendAsync(LiveClients.Entry(10, typed: Now(w)), LiveClients.Entry(15, typed: Now(w)));

        await using var watcher = await w.Host.AdminHubAsync(Mumbai1Admin);
        var changes = new TaskCompletionSource<TradeChanged>();
        watcher.Connection.On<TradeChanged>(LiveHubNames.TradeEvent, c => changes.TrySetResult(c));
        var snap = await watcher.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, w.IndiaGroup);
        Assert.False(snap.CanControl);

        var trade = await OpenTradeAsync(w, w.IndiaGroup);
        w.Host.Clock.Advance(TimeSpan.FromMinutes(10));
        var result = await w.Host.As(IndiaAdmin).PostAsync<TradeChanged>($"/api/trade-groups/{w.IndiaGroup}/submit", new SubmitInput(trade, null));
        Assert.Equal((2, 25L, IndiaAdmin), (result.Submitted.Count, result.Submitted.Quantity, result.Submitted.SubmittedBy));
        Assert.Equal("T-261221-02", result.OpenTrade.Name);

        var pushed = await changes.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(result.OpenTrade, pushed.OpenTrade);

        // Entries now go into the new trade.
        var ack = Assert.Single(await station.SendAsync(LiveClients.Entry(1, typed: Now(w))));
        Assert.Equal(result.OpenTrade.Id, ack.TradeId);
        Assert.Equal(3, ack.Sequence);

        var audit = await w.Host.Global().GetAsync<List<AuditView>>("/api/audit?take=500");
        Assert.Contains(audit, a => a.Action == "trade.submitted" && a.Actor == IndiaAdmin);
    }

    [Fact]
    public async Task Two_admins_pressing_submit_together_one_wins_and_the_other_is_told_who()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var station = await w.Host.RegisterStationAsync(w.Host.Global(), w.Mumbai1);
        await using var link = await w.Host.StationHubAsync(station);
        await station.SendAsync(LiveClients.Entry(4, typed: Now(w)));
        var trade = await OpenTradeAsync(w, w.IndiaGroup);

        var responses = await Task.WhenAll(
            w.Host.As(IndiaAdmin).PostRawAsync($"/api/trade-groups/{w.IndiaGroup}/submit", new SubmitInput(trade, null)),
            w.Host.Global().PostRawAsync($"/api/trade-groups/{w.IndiaGroup}/submit", new SubmitInput(trade, null)));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var loser = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Matches("Already submitted by (india|global)@qtc.test at 2026-12-21 ", await loser.Content.ReadAsStringAsync());
        Assert.Equal(2, await w.Host.WithDbAsync(db => db.Trades.CountAsync(t => t.TradeGroupId == w.IndiaGroup)));
    }

    [Fact]
    public async Task Submit_is_refused_for_an_empty_trade_and_for_anyone_who_does_not_control_the_group()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var trade = await OpenTradeAsync(w, w.IndiaGroup);
        var empty = await w.Host.As(IndiaAdmin).PostRawAsync($"/api/trade-groups/{w.IndiaGroup}/submit", new SubmitInput(trade, null));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Contains("no entries", await empty.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Forbidden, (await w.Host.As(Mumbai1Admin).PostRawAsync($"/api/trade-groups/{w.IndiaGroup}/submit", new SubmitInput(trade, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Host.As(UaeAdmin).PostRawAsync($"/api/trade-groups/{w.IndiaGroup}/submit", new SubmitInput(trade, null))).StatusCode);
        var global = await OpenTradeAsync(w, w.GlobalGroup);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Host.As(UaeAdmin).PostRawAsync($"/api/trade-groups/{w.GlobalGroup}/submit", new SubmitInput(global, null))).StatusCode);
    }

    [Fact]
    public async Task An_offline_room_blocks_submit_until_the_global_admin_overrides_with_a_reason()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var m1 = await w.Host.RegisterStationAsync(w.Host.Global(), w.Mumbai1, "M1");
        var m2 = await w.Host.RegisterStationAsync(w.Host.Global(), w.Mumbai2, "M2");
        await using var link = await w.Host.StationHubAsync(m1); // Mumbai 2's PC is not connected
        await m1.SendAsync(LiveClients.Entry(9, typed: Now(w)));
        var trade = await OpenTradeAsync(w, w.IndiaGroup);
        var url = $"/api/trade-groups/{w.IndiaGroup}/submit";

        var blocked = await w.Host.As(IndiaAdmin).PostRawAsync(url, new SubmitInput(trade, null));
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var body = await blocked.Content.ReadAsStringAsync();
        Assert.Contains("Mumbai 2", body);
        Assert.Contains("blockedRooms", body);

        Assert.Equal(HttpStatusCode.Forbidden, (await w.Host.As(IndiaAdmin).PostRawAsync(url, new SubmitInput(trade, "Internet down in Mumbai 2"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Host.Global().PostRawAsync(url, new SubmitInput(trade, "too short"))).StatusCode);
        var done = await w.Host.Global().PostAsync<TradeChanged>(url, new SubmitInput(trade, "Internet down in Mumbai 2, confirmed by phone"));
        Assert.Equal("Internet down in Mumbai 2, confirmed by phone", done.Submitted.OverrideReason);

        var audit = await w.Host.Global().GetAsync<List<AuditView>>("/api/audit?take=500");
        var row = Assert.Single(audit, a => a.Action == "trade.override");
        Assert.Contains("Mumbai 2", row.Before);
        Assert.Contains("confirmed by phone", row.After);

        // US07 AC03: Mumbai 2 comes back with entries typed before the new trade opened: they land in the open trade, Late.
        var ack = Assert.Single(await m2.SendAsync(LiveClients.Entry(6, typed: done.OpenTrade.OpenedAtUtc.AddMinutes(-1))));
        Assert.Equal(done.OpenTrade.Id, ack.TradeId);
        Assert.True(ack.Late);
    }

    [Fact]
    public async Task A_room_waiting_to_move_joins_its_new_group_at_that_groups_submit()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = w.Host.Global();
        Assert.Equal("pending", (await g.PutAsync<AssignResult>($"/api/rooms/{w.Mumbai2}/trade-group", new AssignRoomInput(w.GlobalGroup))).Outcome);
        var dubai = await w.Host.RegisterStationAsync(g, w.Dubai1);
        await using var link = await w.Host.StationHubAsync(dubai);
        await dubai.SendAsync(LiveClients.Entry(3, typed: Now(w)));

        await using var watcher = await w.Host.AdminHubAsync(CentralHost.GlobalEmail);
        var roomsChanged = new List<RoomsChanged>();
        watcher.Connection.On<RoomsChanged>(LiveHubNames.RoomsEvent, r => { lock (roomsChanged) roomsChanged.Add(r); });
        await watcher.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, w.IndiaGroup);
        await watcher.Connection.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, w.GlobalGroup);

        // Mumbai 2 keeps feeding the India trade until the global group opens its next trade.
        Assert.Contains(w.Mumbai2, (await g.GetAsync<List<TradeGroupView>>("/api/trade-groups")).Single(x => x.Id == w.IndiaGroup).RoomIds);
        await g.PostAsync<TradeChanged>($"/api/trade-groups/{w.GlobalGroup}/submit", new SubmitInput(await OpenTradeAsync(w, w.GlobalGroup), null));
        var groups = await g.GetAsync<List<TradeGroupView>>("/api/trade-groups");
        Assert.Contains(w.Mumbai2, groups.Single(x => x.Id == w.GlobalGroup).RoomIds);
        Assert.DoesNotContain(w.Mumbai2, groups.Single(x => x.Id == w.IndiaGroup).RoomIds);

        for (var i = 0; i < 100 && roomsChanged.Count < 2; i++) await Task.Delay(50);
        lock (roomsChanged)
        {
            Assert.Contains(roomsChanged, r => r.TradeGroupId == w.GlobalGroup && r.RoomIds.Contains(w.Mumbai2));
            Assert.Contains(roomsChanged, r => r.TradeGroupId == w.IndiaGroup && !r.RoomIds.Contains(w.Mumbai2));
        }
    }
}
