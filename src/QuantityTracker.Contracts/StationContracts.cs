namespace QuantityTracker.Contracts;

/// <summary>Sent by a new PC with the one-time code an admin gave it (US03).</summary>
public sealed record RegisterStationRequest(string Code, string PcName);

/// <summary>The station's key is in <see cref="Key"/> once, here, and never again. The PC keeps it with Windows DPAPI.</summary>
public sealed record RegisterStationResponse(int StationId, string Key, int RoomId, string RoomName, int RegionId);

/// <summary>A numpad entry as the station saved it. <see cref="EntryId"/> is made on the station, so a resend is recognised.</summary>
public sealed record EntryInput(Guid EntryId, string NumpadId, string OperatorName, int Quantity, DateTime TypedAtUtc);

public enum EntryAckStatus
{
    /// <summary>Stored now. The station can drop it from its outbox.</summary>
    Accepted = 1,
    /// <summary>The server already had this entry ID: nothing was added. The station can drop it.</summary>
    Duplicate = 2,
    /// <summary>The room is in no trade group yet. Keep it and send it again later.</summary>
    NoTradeGroup = 3,
    /// <summary>The entry is invalid and never will be accepted (see <see cref="EntryAck.Reason"/>).</summary>
    Rejected = 4,
}

public sealed record EntryAck(Guid EntryId, EntryAckStatus Status, long? Sequence, long? TradeId, bool Late, string? Reason);

/// <summary>Station's greeting on connect: its clock and how many entries are waiting in its outbox.</summary>
public sealed record StationHello(DateTime StationUtc, int Pending);

public sealed record StationWelcome(int StationId, int RoomId, string RoomName, int? TradeGroupId, DateTime ServerUtc, double ClockSkewMs);
