namespace QuantityTracker.Contracts;

/// <summary>SignalR hub path and method / event names, shared by server and clients.</summary>
public static class LiveHubNames
{
    public const string Path = "/hubs/live";

    // Station → server
    public const string Hello = "Hello";
    public const string SendEntries = "SendEntries";
    public const string ReportPending = "ReportPending";

    // Dashboard → server
    public const string Watch = "Watch";
    public const string Unwatch = "Unwatch";
    public const string GetSince = "GetSince";

    // Server → dashboard
    public const string EntryEvent = "entry";
    public const string RoomStatusEvent = "room-status";
    public const string TradeEvent = "trade";
    public const string RoomsEvent = "rooms";
}

/// <summary>
/// One entry as a dashboard sees it. When the entry's room is outside the viewer's scope, <see cref="Other"/> is true and
/// the room, station, numpad and operator are left out: the viewer only adds it to "Other rooms in this trade" (US05 AC02).
/// </summary>
public sealed record LiveEntry(
    int TradeGroupId, long TradeId, long Sequence, int Quantity, DateTime ArrivedAtUtc, bool Late, bool Other,
    Guid? EntryId, int? RoomId, int? StationId, string? NumpadId, string? OperatorName, DateTime? TypedAtUtc);

/// <param name="Stations">Active station PCs in the room. An offline room with stations blocks Submit (US07 AC01).</param>
public sealed record LiveRoom(int RoomId, string Name, int RegionId, bool InScope, bool Online, int Pending, int Stations);

public sealed record LiveTrade(long Id, string Name, DateTime OpenedAtUtc);

public sealed record LiveTotals(int Count, long Quantity);

/// <summary>What a dashboard gets when it starts watching a trade group.</summary>
public sealed record LiveSnapshot(
    int TradeGroupId, string Name, string HomeTimeZoneId, bool CanControl, LiveTrade? OpenTrade, long LastSequence,
    IReadOnlyList<LiveRoom> Rooms, IReadOnlyList<LiveEntry> Entries, LiveTotals OtherRooms);

public sealed record RoomStatus(int TradeGroupId, int RoomId, bool Online, int Pending);

/// <summary>A trade was submitted: what was accepted, and the trade that opened in its place (US06 AC03).</summary>
public sealed record SubmittedTrade(long Id, string Name, DateTime OpenedAtUtc, DateTime SubmittedAtUtc, string SubmittedBy,
    int Count, long Quantity, string? OverrideReason);

public sealed record TradeChanged(int TradeGroupId, SubmittedTrade Submitted, LiveTrade OpenTrade, long LastSequence);

/// <summary>The rooms of a trade group changed (a room moved in or out when a trade opened). Watchers re-read the snapshot.</summary>
public sealed record RoomsChanged(int TradeGroupId, IReadOnlyList<int> RoomIds);
