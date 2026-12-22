using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Security;
using QuantityTracker.Contracts;

namespace QuantityTracker.Central.Live;

/// <summary>
/// What part of a trade group a viewer sees in detail: everything (global), one region, or one room (US05 AC02).
/// Dashboards with the same scope share one SignalR group, <c>tg:{groupId}:{key}</c>.
/// </summary>
public static class ViewScope
{
    public static string KeyFor(Actor a) => a.Role switch
    {
        Role.Global => "all",
        Role.Region => $"region:{a.RegionId}",
        _ => $"room:{a.RoomId}",
    };

    public static bool Covers(string key, int roomId, int regionId) =>
        key == "all" || key == $"region:{regionId}" || key == $"room:{roomId}";

    public static string Group(int tradeGroupId, string key) => $"tg:{tradeGroupId}:{key}";

    /// <summary>The entry as someone outside its room's scope sees it: quantity and order only.</summary>
    public static LiveEntry Redact(LiveEntry e) => e with
    {
        Other = true, EntryId = null, RoomId = null, StationId = null, NumpadId = null, OperatorName = null, TypedAtUtc = null,
    };
}

/// <summary>Which scope keys are watching each trade group right now, so each gets the right version of an entry.</summary>
public sealed class WatchRegistry
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<(int Group, string Key), byte>> _byConnection = new();

    public void Add(string connectionId, int tradeGroupId, string key) =>
        _byConnection.GetOrAdd(connectionId, _ => new())[(tradeGroupId, key)] = 0;

    public void Remove(string connectionId, int tradeGroupId)
    {
        if (!_byConnection.TryGetValue(connectionId, out var set)) return;
        foreach (var k in set.Keys.Where(k => k.Group == tradeGroupId)) set.TryRemove(k, out _);
    }

    public IReadOnlyList<(int Group, string Key)> RemoveConnection(string connectionId) =>
        _byConnection.TryRemove(connectionId, out var set) ? set.Keys.ToList() : [];

    public bool IsWatching(string connectionId, int tradeGroupId) =>
        _byConnection.TryGetValue(connectionId, out var set) && set.Keys.Any(k => k.Group == tradeGroupId);

    public IReadOnlyList<string> KeysFor(int tradeGroupId) =>
        _byConnection.Values.SelectMany(s => s.Keys).Where(k => k.Group == tradeGroupId).Select(k => k.Key).Distinct().ToList();
}

/// <summary>Station PCs connected to the live hub: a room is Online while one of its stations is connected (US05 AC03).</summary>
public sealed class StationPresence
{
    private sealed record Connection(int StationId, int RoomId, HubCallerContext Context)
    {
        public int Pending { get; set; }
    }

    private readonly ConcurrentDictionary<string, Connection> _connections = new();

    public void Connected(string connectionId, int stationId, int roomId, HubCallerContext context) =>
        _connections[connectionId] = new Connection(stationId, roomId, context);

    public int? Disconnected(string connectionId) => _connections.TryRemove(connectionId, out var c) ? c.RoomId : null;

    public int? SetPending(string connectionId, int pending)
    {
        if (!_connections.TryGetValue(connectionId, out var c)) return null;
        c.Pending = Math.Max(0, pending);
        return c.RoomId;
    }

    public (bool Online, int Pending) Room(int roomId)
    {
        var mine = _connections.Values.Where(c => c.RoomId == roomId).ToList();
        // A PC with two connections (reconnect overlap) counts its waiting entries once.
        var pending = mine.GroupBy(c => c.StationId).Sum(g => g.Max(c => c.Pending));
        return (mine.Count > 0, pending);
    }

    public bool IsOnline(int stationId) => _connections.Values.Any(c => c.StationId == stationId);

    /// <summary>Cuts a revoked PC off at once.</summary>
    public void Abort(int stationId)
    {
        foreach (var c in _connections.Values.Where(c => c.StationId == stationId)) c.Context.Abort();
    }
}

/// <summary>Pushes entries and room status to the dashboards watching a trade group.</summary>
public sealed class LiveBroadcaster(IHubContext<LiveHub> hub, WatchRegistry watchers, StationPresence presence)
{
    /// <summary>Each scope key gets the entries in full for its rooms and redacted for the others.</summary>
    public async Task PublishEntriesAsync(int tradeGroupId, IReadOnlyList<(LiveEntry Entry, int RegionId)> entries)
    {
        if (entries.Count == 0) return;
        foreach (var key in watchers.KeysFor(tradeGroupId))
        {
            var view = entries.Select(e => ViewScope.Covers(key, e.Entry.RoomId!.Value, e.RegionId) ? e.Entry : ViewScope.Redact(e.Entry)).ToList();
            await hub.Clients.Group(ViewScope.Group(tradeGroupId, key)).SendAsync(LiveHubNames.EntryEvent, view);
        }
    }

    public Task PublishTradeAsync(TradeChanged change) => SendToAllAsync(change.TradeGroupId, LiveHubNames.TradeEvent, change);

    public Task PublishRoomsAsync(int tradeGroupId, IReadOnlyList<int> roomIds) =>
        SendToAllAsync(tradeGroupId, LiveHubNames.RoomsEvent, new RoomsChanged(tradeGroupId, roomIds));

    private async Task SendToAllAsync(int tradeGroupId, string method, object payload)
    {
        var groups = watchers.KeysFor(tradeGroupId).Select(k => ViewScope.Group(tradeGroupId, k)).ToList();
        if (groups.Count > 0) await hub.Clients.Groups(groups).SendAsync(method, payload);
    }

    public async Task PublishRoomStatusAsync(int tradeGroupId, int roomId)
    {
        var (online, pending) = presence.Room(roomId);
        var groups = watchers.KeysFor(tradeGroupId).Select(k => ViewScope.Group(tradeGroupId, k)).ToList();
        if (groups.Count > 0)
            await hub.Clients.Groups(groups).SendAsync(LiveHubNames.RoomStatusEvent, new RoomStatus(tradeGroupId, roomId, online, pending));
    }
}
