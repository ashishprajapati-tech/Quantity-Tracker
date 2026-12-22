using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Endpoints;
using QuantityTracker.Central.Services;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Tests;

/// <summary>Stage 1 (WP02): regions, rooms, trade groups, admins, audit log — through the HTTP API against real PostgreSQL.</summary>
[Collection(PostgresCollection.Name)]
public class SetupApiTests(PostgresFixture pg)
{
    private sealed record World(CentralHost Host, RegionView India, RegionView SriLanka, RegionView Uae,
        RoomView Mumbai1, RoomView Mumbai2, RoomView Colombo1, RoomView Dubai1);

    /// <summary>Three regions (India, Sri Lanka, UAE) with rooms, made by the bootstrapped global admin.</summary>
    private async Task<World> WorldAsync()
    {
        var host = await CentralHost.StartAsync(pg);
        var g = host.Global();
        var india = await g.PostAsync<RegionView>("/api/regions", new RegionInput("India", "India", "Asia/Kolkata"));
        var lanka = await g.PostAsync<RegionView>("/api/regions", new RegionInput("Sri Lanka", "Sri Lanka", "Asia/Colombo"));
        var uae = await g.PostAsync<RegionView>("/api/regions", new RegionInput("UAE", "United Arab Emirates", "Asia/Dubai"));
        var m1 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(india.Id, "Mumbai 1"));
        var m2 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(india.Id, "Mumbai 2"));
        var c1 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(lanka.Id, "Colombo 1"));
        var d1 = await g.PostAsync<RoomView>("/api/rooms", new RoomInput(uae.Id, "Dubai 1"));
        return new World(host, india, lanka, uae, m1, m2, c1, d1);
    }

    private static async Task<HttpClient> AdminAsync(World w, string email, Role role, int? regionId = null, int? roomId = null)
    {
        await w.Host.Global().PostAsync<UserView>("/api/users", new UserInput(email, email, role, regionId, roomId));
        return w.Host.As(email);
    }

    // ---------- sign-in ----------

    [Fact]
    public async Task Health_is_open_but_the_api_needs_an_active_admin()
    {
        await using var host = await CentralHost.StartAsync(pg);
        var anon = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.As("stranger@gmail.com").GetAsync("/api/me")).StatusCode);

        var me = await host.Global().GetAsync<MeView>("/api/me");
        Assert.Equal(Role.Global, me.Role);
        Assert.Equal(CentralHost.GlobalEmail, me.Email);
    }

    [Fact]
    public async Task The_stand_in_sign_in_header_is_ignored_outside_development_and_testing()
    {
        await using var host = await CentralHost.StartAsync(pg, environment: "Production");
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Global().GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task A_retired_admin_is_signed_out_and_the_last_global_admin_cannot_be_retired()
    {
        await using var w0 = (await WorldAsync()).Host;
        var g = w0.Global();
        var users = await g.GetAsync<List<UserView>>("/api/users");
        var me = users.Single();
        var r = await g.PutRawAsync($"/api/users/{me.Id}/status", new StatusInput(RecordStatus.Retired));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);

        var second = await g.PostAsync<UserView>("/api/users", new UserInput("Ops@QTC.test", "Ops", Role.Global, null, null));
        Assert.Equal("ops@qtc.test", second.Email);
        await g.PutAsync<UserView>($"/api/users/{second.Id}/status", new StatusInput(RecordStatus.Retired));
        Assert.Equal(HttpStatusCode.Unauthorized, (await w0.As("ops@qtc.test").GetAsync("/api/me")).StatusCode);
    }

    // ---------- regions and rooms ----------

    [Fact]
    public async Task Regions_need_an_iana_time_zone_and_a_unique_name()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = w.Host.Global();
        Assert.Equal(HttpStatusCode.BadRequest, (await g.PostRawAsync("/api/regions", new RegionInput("X", "X", "Mars/Olympus"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await g.PostRawAsync("/api/regions", new RegionInput("X", "X", "India Standard Time"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await g.PostRawAsync("/api/regions", new RegionInput("India", "India", "Asia/Kolkata"))).StatusCode);
        Assert.Equal(3, (await g.GetAsync<List<RegionView>>("/api/regions")).Count);
    }

    [Fact]
    public async Task A_region_admin_sees_and_changes_only_their_own_region()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var india = await AdminAsync(w, "india@qtc.test", Role.Region, w.India.Id);

        Assert.Equal([w.India.Id], (await india.GetAsync<List<RegionView>>("/api/regions")).Select(r => r.Id));
        Assert.Equal([w.Mumbai1.Id, w.Mumbai2.Id], (await india.GetAsync<List<RoomView>>("/api/rooms")).Select(r => r.Id).Order());

        await india.PostAsync<RoomView>("/api/rooms", new RoomInput(w.India.Id, "Pune 1"));
        Assert.Equal(HttpStatusCode.Forbidden, (await india.PostRawAsync("/api/rooms", new RoomInput(w.Uae.Id, "Abu Dhabi 1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await india.PutRawAsync($"/api/rooms/{w.Dubai1.Id}/name", new RenameInput("Hacked"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await india.PostRawAsync("/api/regions", new RegionInput("Nepal", "Nepal", "Asia/Kathmandu"))).StatusCode);

        await india.PostAsync<UserView>("/api/users", new UserInput("m1@qtc.test", "M1", Role.Room, null, w.Mumbai1.Id));
        Assert.Equal(HttpStatusCode.Forbidden, (await india.PostRawAsync("/api/users", new UserInput("d1@qtc.test", "D1", Role.Room, null, w.Dubai1.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await india.PostRawAsync("/api/users", new UserInput("r@qtc.test", "R", Role.Region, w.India.Id, null))).StatusCode);
    }

    [Fact]
    public async Task A_room_admin_sees_only_their_room_and_changes_no_setup()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var room = await AdminAsync(w, "m1@qtc.test", Role.Room, roomId: w.Mumbai1.Id);

        Assert.Equal([w.Mumbai1.Id], (await room.GetAsync<List<RoomView>>("/api/rooms")).Select(r => r.Id));
        Assert.Equal(HttpStatusCode.Forbidden, (await room.PostRawAsync("/api/rooms", new RoomInput(w.India.Id, "Pune 1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await room.GetAsync("/api/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await room.PostRawAsync("/api/trade-groups",
            new TradeGroupInput("Mine", TradeGroupScope.Room, null, w.Mumbai1.Id, null, null))).StatusCode);
    }

    // ---------- trade groups ----------

    [Fact]
    public async Task A_new_group_opens_its_first_trade_named_in_its_home_time_zone()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        // 19:00 UTC on 21-Dec is 00:30 on 22-Dec in India but still 23:00 on 21-Dec in the UAE.
        w.Host.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 21, 19, 0, 0, TimeSpan.Zero));
        var g = w.Host.Global();
        var india = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("India floor", TradeGroupScope.Region, w.India.Id, null, null, null));
        var uae = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("UAE floor", TradeGroupScope.Region, w.Uae.Id, null, null, null));

        Assert.Equal("Asia/Kolkata", india.HomeTimeZoneId);
        Assert.Equal("T-261222-01", india.OpenTrade!.Name);
        Assert.Equal("T-261221-01", uae.OpenTrade!.Name);
        Assert.True(india.CanControl);
    }

    [Fact]
    public async Task Only_the_global_admin_creates_a_group_across_all_regions()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var india = await AdminAsync(w, "india@qtc.test", Role.Region, w.India.Id);
        var input = new TradeGroupInput("Global floor", TradeGroupScope.AllRegions, null, null, null, "Asia/Kolkata");
        Assert.Equal(HttpStatusCode.Forbidden, (await india.PostRawAsync("/api/trade-groups", input)).StatusCode);

        var group = await w.Host.Global().PostAsync<TradeGroupView>("/api/trade-groups", input);
        Assert.Equal(TradeGroupScope.AllRegions, group.Scope);
        Assert.NotNull(group.OpenTrade);
        // A group across regions has no region to borrow a zone from: it must name one.
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Host.Global().PostRawAsync("/api/trade-groups",
            new TradeGroupInput("No zone", TradeGroupScope.AllRegions, null, null, null, null))).StatusCode);
    }

    [Fact]
    public async Task A_bad_naming_rule_is_refused_with_a_readable_message()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var r = await w.Host.Global().PostRawAsync("/api/trade-groups", new TradeGroupInput("Bad", TradeGroupScope.Region, w.India.Id, null,
            new TradeNaming { Pattern = "NO-COUNTER" }, null));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("counter", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Rooms_from_several_regions_share_one_all_regions_group_and_members_can_see_it()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = w.Host.Global();
        var group = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("Global floor", TradeGroupScope.AllRegions, null, null, null, "Asia/Dubai"));
        foreach (var room in new[] { w.Mumbai1, w.Colombo1, w.Dubai1 })
            Assert.Equal("joined", (await g.PutAsync<AssignResult>($"/api/rooms/{room.Id}/trade-group", new AssignRoomInput(group.Id))).Outcome);

        var groups = await g.GetAsync<List<TradeGroupView>>("/api/trade-groups");
        Assert.Equal([w.Mumbai1.Id, w.Colombo1.Id, w.Dubai1.Id], groups.Single().RoomIds.Order().ToArray());

        var colombo = await AdminAsync(w, "c1@qtc.test", Role.Room, roomId: w.Colombo1.Id);
        var seen = Assert.Single(await colombo.GetAsync<List<TradeGroupView>>("/api/trade-groups"));
        Assert.False(seen.CanControl);
        var mumbai2 = await AdminAsync(w, "m2@qtc.test", Role.Room, roomId: w.Mumbai2.Id);
        Assert.Empty(await mumbai2.GetAsync<List<TradeGroupView>>("/api/trade-groups"));
    }

    [Fact]
    public async Task A_region_group_refuses_rooms_from_another_region()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = w.Host.Global();
        var india = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("India floor", TradeGroupScope.Region, w.India.Id, null, null, null));
        Assert.Equal(HttpStatusCode.BadRequest, (await g.PutRawAsync($"/api/rooms/{w.Dubai1.Id}/trade-group", new AssignRoomInput(india.Id))).StatusCode);
    }

    [Fact]
    public async Task A_room_already_feeding_a_trade_waits_and_joins_when_the_target_opens_its_next_trade()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = w.Host.Global();
        var a = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("A", TradeGroupScope.Region, w.India.Id, null, null, null));
        var b = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("B", TradeGroupScope.Region, w.India.Id, null, null, null));
        await g.PutAsync<AssignResult>($"/api/rooms/{w.Mumbai1.Id}/trade-group", new AssignRoomInput(a.Id));

        var move = await g.PutAsync<AssignResult>($"/api/rooms/{w.Mumbai1.Id}/trade-group", new AssignRoomInput(b.Id));
        Assert.Equal("pending", move.Outcome);
        var room = (await g.GetAsync<List<RoomView>>("/api/rooms")).Single(r => r.Id == w.Mumbai1.Id);
        Assert.Equal(a.Id, room.TradeGroupId);
        Assert.Equal(b.Id, room.PendingTradeGroupId);

        // B's trade is submitted and its next one opens (WP07 will do this on Submit): the room moves now.
        w.Host.Clock.Advance(TimeSpan.FromMinutes(5));
        await w.Host.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<Data.CentralDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            var open = await db.Trades.SingleAsync(t => t.TradeGroupId == b.Id && t.Status == TradeStatus.Open);
            open.Status = TradeStatus.Submitted;
            open.SubmittedAtUtc = w.Host.Clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
            var group = await db.TradeGroups.SingleAsync(x => x.Id == b.Id);
            var next = await sp.GetRequiredService<TradeOpener>().OpenNextAsync(group, w.Host.Clock.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            Assert.Equal("T-261221-02", next.Trade.Name);
        });

        room = (await g.GetAsync<List<RoomView>>("/api/rooms")).Single(r => r.Id == w.Mumbai1.Id);
        Assert.Equal(b.Id, room.TradeGroupId);
        Assert.Null(room.PendingTradeGroupId);
        var history = await w.Host.WithDbAsync(db => db.TradeGroupRooms.Where(x => x.RoomId == w.Mumbai1.Id).OrderBy(x => x.Id).ToListAsync());
        Assert.Equal(2, history.Count);
        Assert.Equal(history[1].FromUtc, history[0].ToUtc);
    }

    [Fact]
    public async Task Retiring_a_room_takes_it_out_of_its_group()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = w.Host.Global();
        var a = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("A", TradeGroupScope.Region, w.India.Id, null, null, null));
        await g.PutAsync<AssignResult>($"/api/rooms/{w.Mumbai1.Id}/trade-group", new AssignRoomInput(a.Id));
        var room = await g.PutAsync<RoomView>($"/api/rooms/{w.Mumbai1.Id}/status", new StatusInput(RecordStatus.Retired));
        Assert.Null(room.TradeGroupId);
        Assert.Empty((await g.GetAsync<List<TradeGroupView>>("/api/trade-groups")).Single().RoomIds);
    }

    // ---------- database guarantees ----------

    [Fact]
    public async Task The_database_allows_one_current_group_per_room_and_one_open_trade_per_group()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var g = w.Host.Global();
        var a = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("A", TradeGroupScope.Region, w.India.Id, null, null, null));
        var b = await g.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("B", TradeGroupScope.Region, w.India.Id, null, null, null));
        await g.PutAsync<AssignResult>($"/api/rooms/{w.Mumbai1.Id}/trade-group", new AssignRoomInput(a.Id));

        await Assert.ThrowsAsync<DbUpdateException>(() => w.Host.WithDbAsync(async db =>
        {
            db.TradeGroupRooms.Add(new TradeGroupRoom { TradeGroupId = b.Id, RoomId = w.Mumbai1.Id, FromUtc = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        }));
        await Assert.ThrowsAsync<DbUpdateException>(() => w.Host.WithDbAsync(async db =>
        {
            db.Trades.Add(new CentralTrade { TradeGroupId = a.Id, Name = "dup", Status = TradeStatus.Open, NamingKey = "x", OpenedAtUtc = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task Times_are_kept_to_the_microsecond()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var at = new DateTimeOffset(2026, 12, 21, 9, 15, 42, TimeSpan.Zero).AddTicks(1_234_560); // .123456 s
        w.Host.Clock.SetUtcNow(at);
        var group = await w.Host.Global().PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("A", TradeGroupScope.Region, w.India.Id, null, null, null));
        var stored = await w.Host.WithDbAsync(db => db.Trades.Where(t => t.Id == group.OpenTrade!.Id).Select(t => t.OpenedAtUtc).SingleAsync());
        Assert.Equal(at.UtcDateTime, stored);
        Assert.Equal(DateTimeKind.Utc, stored.Kind);
    }

    // ---------- audit ----------

    [Fact]
    public async Task Every_change_is_audited_with_who_and_which_pc_and_region_admins_read_only_their_region()
    {
        var w = await WorldAsync();
        await using var _ = w.Host;
        var india = await AdminAsync(w, "india@qtc.test", Role.Region, w.India.Id);
        await india.PutAsync<RoomView>($"/api/rooms/{w.Mumbai2.Id}/name", new RenameInput("Mumbai B"));

        var all = await w.Host.Global().GetAsync<List<AuditView>>("/api/audit?take=500");
        Assert.Contains(all, x => x.Action == "user.bootstrapped" && x.Actor == "system");
        Assert.Equal(3, all.Count(x => x.Action == "region.created"));
        var rename = Assert.Single(all, x => x.Action == "room.renamed");
        Assert.Equal("india@qtc.test", rename.Actor);
        Assert.Equal("TEST-PC", rename.Pc);
        Assert.Contains("Mumbai 2", rename.Before);
        Assert.Contains("Mumbai B", rename.After);

        var mine = await india.GetAsync<List<AuditView>>("/api/audit?take=500");
        Assert.NotEmpty(mine);
        Assert.All(mine, x => Assert.Equal(w.India.Id, x.RegionId));
    }

    [Fact]
    public async Task The_audit_log_cannot_be_changed_or_deleted_even_directly_in_the_database()
    {
        await using var host = await CentralHost.StartAsync(pg);
        foreach (var sql in new[] { "UPDATE \"AuditLog\" SET \"Actor\" = 'someone else'", "DELETE FROM \"AuditLog\"", "TRUNCATE \"AuditLog\"" })
        {
            var e = await Assert.ThrowsAsync<PostgresException>(() => host.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(sql)));
            Assert.Contains("append-only", e.MessageText);
        }
        Assert.Equal(1, await host.WithDbAsync(db => db.AuditLog.CountAsync()));
    }
}
