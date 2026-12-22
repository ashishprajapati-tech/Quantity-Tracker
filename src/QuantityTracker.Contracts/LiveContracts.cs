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
}

/// <summary>
/// One entry as a dashboard sees it. When the entry's room is outside the viewer's scope, <see cref="Other"/> is true and
/// the room, station, numpad and operator are left out: the viewer only adds it to "Other rooms in this trade" (US05 AC02).
/// </summary>
public sealed record LiveEntry(
    int TradeGroupId, long TradeId, long Sequence, int Quantity, DateTime ArrivedAtUtc, bool Late, bool Other,
    Guid? EntryId, int? RoomId, int? StationId, string? NumpadId, string? OperatorName, DateTime? TypedAtUtc);

public sealed record LiveRoom(int RoomId, string Name, int RegionId, bool InScope, bool Online, int Pending);

public sealed record LiveTrade(long Id, string Name, DateTime OpenedAtUtc);

public sealed record LiveTotals(int Count, long Quantity);

/// <summary>What a dashboard gets when it starts watching a trade group.</summary>
public sealed record LiveSnapshot(
    int TradeGroupId, string Name, string HomeTimeZoneId, bool CanControl, LiveTrade? OpenTrade, long LastSequence,
    IReadOnlyList<LiveRoom> Rooms, IReadOnlyList<LiveEntry> Entries, LiveTotals OtherRooms);

public sealed record RoomStatus(int TradeGroupId, int RoomId, bool Online, int Pending);
