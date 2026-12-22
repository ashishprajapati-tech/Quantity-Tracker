using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Security;
using QuantityTracker.Central.Services;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Live;

/// <summary>
/// The one live connection (WP05). Station PCs send entries and their waiting count; dashboards watch trade groups and
/// get every entry pushed with its sequence number. A dashboard that sees a gap asks <see cref="GetSince"/>.
/// </summary>
[Authorize]
public sealed class LiveHub(
    CentralDbContext db, EntryIngest ingest, LiveBroadcaster broadcaster, WatchRegistry watchers, StationPresence presence,
    TimeProvider clock) : Hub
{
    public const int MaxCatchUp = 2000;

    public override async Task OnConnectedAsync()
    {
        if (StationCaller.TryFrom(Context.User!) is { } station)
        {
            presence.Connected(Context.ConnectionId, station.StationId, station.RoomId, Context);
            await PublishRoomAsync(station.RoomId);
        }
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (presence.Disconnected(Context.ConnectionId) is { } roomId) await PublishRoomAsync(roomId);
        watchers.RemoveConnection(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    // ---------- station ----------

    public async Task<StationWelcome> Hello(StationHello hello)
    {
        var station = Station();
        presence.SetPending(Context.ConnectionId, hello.Pending);
        var now = clock.GetUtcNow().UtcDateTime;
        await db.Stations.Where(s => s.Id == station.StationId).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenUtc, now));
        var room = await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == station.RoomId);
        var group = await CurrentGroupAsync(station.RoomId);
        await PublishRoomAsync(station.RoomId, group);
        // Positive skew: the station's clock is ahead of the server's. Over 2 s raises an alert on the station (WP06).
        return new StationWelcome(station.StationId, room.Id, room.Name, group, now, (hello.StationUtc.ToUniversalTime() - now).TotalMilliseconds);
    }

    public async Task<IReadOnlyList<EntryAck>> SendEntries(List<EntryInput> entries)
    {
        var station = Station();
        try
        {
            var result = await ingest.IngestAsync(station, entries, Context.ConnectionAborted);
            if (result.TradeGroupId is { } g) await broadcaster.PublishEntriesAsync(g, result.Added);
            return result.Acks;
        }
        catch (Exception e) when (e is DomainValidationException or ForbiddenException)
        {
            throw new HubException(e.Message);
        }
    }

    public async Task ReportPending(int pending)
    {
        if (presence.SetPending(Context.ConnectionId, pending) is { } roomId) await PublishRoomAsync(roomId);
    }

    // ---------- dashboard ----------

    public async Task<LiveSnapshot> Watch(int tradeGroupId)
    {
        var actor = Admin();
        var (group, members) = await VisibleGroupAsync(actor, tradeGroupId);
        var key = ViewScope.KeyFor(actor);

        // Join first, then read: an entry stored in between arrives twice at worst (the client ignores a sequence it has),
        // never zero times.
        watchers.Add(Context.ConnectionId, tradeGroupId, key);
        await Groups.AddToGroupAsync(Context.ConnectionId, ViewScope.Group(tradeGroupId, key));

        var open = await db.Trades.AsNoTracking().Where(t => t.TradeGroupId == tradeGroupId && t.Status == TradeStatus.Open)
            .Select(t => new LiveTrade(t.Id, t.Name, t.OpenedAtUtc)).FirstOrDefaultAsync();
        var lastSequence = await db.TradeGroups.Where(g => g.Id == tradeGroupId).Select(g => g.LastSequence).SingleAsync();
        var inScope = members.Where(m => ViewScope.Covers(key, m.Id, m.RegionId)).Select(m => m.Id).ToList();

        var entries = new List<LiveEntry>();
        var other = new LiveTotals(0, 0);
        if (open is not null)
        {
            var rows = await db.Entries.AsNoTracking().Where(e => e.TradeId == open.Id && e.Sequence <= lastSequence)
                .OrderBy(e => e.Sequence).ToListAsync();
            entries = rows.Where(e => inScope.Contains(e.RoomId)).Select(EntryIngest.ToLive).ToList();
            var others = rows.Where(e => !inScope.Contains(e.RoomId)).ToList();
            other = new LiveTotals(others.Count, others.Sum(e => (long)e.Quantity));
        }

        var memberIds = members.Select(m => m.Id).ToList();
        var stations = await db.Stations.AsNoTracking().Where(s => memberIds.Contains(s.RoomId) && s.Status == StationStatus.Active)
            .GroupBy(s => s.RoomId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
        var rooms = members.Select(m =>
        {
            var (online, pending) = presence.Room(m.Id);
            return new LiveRoom(m.Id, m.Name, m.RegionId, inScope.Contains(m.Id), online, pending, stations.GetValueOrDefault(m.Id));
        }).ToList();

        return new LiveSnapshot(group.Id, group.Name, group.HomeTimeZoneId, Access.CanControlGroup(actor, group), open, lastSequence,
            rooms, entries, other);
    }

    public async Task Unwatch(int tradeGroupId)
    {
        var actor = Admin();
        watchers.Remove(Context.ConnectionId, tradeGroupId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, ViewScope.Group(tradeGroupId, ViewScope.KeyFor(actor)));
    }

    /// <summary>Entries after <paramref name="afterSequence"/>, for a dashboard that saw a gap or reconnected.</summary>
    public async Task<IReadOnlyList<LiveEntry>> GetSince(int tradeGroupId, long afterSequence)
    {
        var actor = Admin();
        await VisibleGroupAsync(actor, tradeGroupId);
        var key = ViewScope.KeyFor(actor);
        var rows = await (from e in db.Entries.AsNoTracking()
                          join r in db.Rooms.AsNoTracking() on e.RoomId equals r.Id
                          where e.TradeGroupId == tradeGroupId && e.Sequence > afterSequence
                          orderby e.Sequence
                          select new { e, r.RegionId }).Take(MaxCatchUp).ToListAsync();
        return rows.Select(x => ViewScope.Covers(key, x.e.RoomId, x.RegionId) ? EntryIngest.ToLive(x.e) : ViewScope.Redact(EntryIngest.ToLive(x.e))).ToList();
    }

    // ---------- helpers ----------

    private StationCaller Station() =>
        StationCaller.TryFrom(Context.User!) ?? throw new HubException("Only a registered station PC can send entries.");

    private Actor Admin()
    {
        try { return Actor.From(Context.GetHttpContext()!); }
        catch (Exception e) when (e is ForbiddenException or UnauthorizedException) { throw new HubException(e.Message); }
    }

    private async Task<(TradeGroup Group, List<Room> Members)> VisibleGroupAsync(Actor actor, int tradeGroupId)
    {
        var group = await db.TradeGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == tradeGroupId)
                    ?? throw new HubException("Trade group not found.");
        var members = await (from m in db.TradeGroupRooms.AsNoTracking()
                             join r in db.Rooms.AsNoTracking() on m.RoomId equals r.Id
                             where m.TradeGroupId == tradeGroupId && m.ToUtc == null
                             orderby r.RegionId, r.Name
                             select r).ToListAsync();
        if (!Access.CanSeeGroup(actor, group, members.Select(m => (m.Id, m.RegionId))))
            throw new HubException("You cannot see this trade group.");
        return (group, members);
    }

    private Task<int?> CurrentGroupAsync(int roomId) =>
        db.TradeGroupRooms.AsNoTracking().Where(m => m.RoomId == roomId && m.ToUtc == null).Select(m => (int?)m.TradeGroupId).FirstOrDefaultAsync();

    private async Task PublishRoomAsync(int roomId, int? group = null)
    {
        if ((group ?? await CurrentGroupAsync(roomId)) is { } g) await broadcaster.PublishRoomStatusAsync(g, roomId);
    }
}
