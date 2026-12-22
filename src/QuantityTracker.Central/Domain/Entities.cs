using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Domain;

public class Region
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Country { get; set; } = "";
    /// <summary>IANA zone, e.g. Asia/Kolkata. Default home zone for the region's trade groups.</summary>
    public string TimeZoneId { get; set; } = "";
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTime CreatedAtUtc { get; set; }
}

public class Room
{
    public int Id { get; set; }
    public int RegionId { get; set; }
    public Region? Region { get; set; }
    public string Name { get; set; } = "";
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTime CreatedAtUtc { get; set; }
}

public class TradeGroup
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public TradeGroupScope Scope { get; set; }
    /// <summary>Set when <see cref="Scope"/> is Region (the region) or Room (the room's region).</summary>
    public int? RegionId { get; set; }
    /// <summary>Set when <see cref="Scope"/> is Room.</summary>
    public int? RoomId { get; set; }
    /// <summary><see cref="TradeNaming"/> as JSON (same rule format as the desktop app).</summary>
    public string NamingJson { get; set; } = "";
    /// <summary>IANA zone the trade report uses and names (US09).</summary>
    public string HomeTimeZoneId { get; set; } = "";
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTime CreatedAtUtc { get; set; }
    /// <summary>
    /// Last entry sequence number given out in this group. Entries take the next numbers with a row lock, so numbers have
    /// no gaps and a dashboard that sees one knows it missed an entry. Submit takes the same lock (WP07).
    /// </summary>
    public long LastSequence { get; set; }
}

/// <summary>Which group a room belonged to and when. A room has at most one open row (ToUtc null) at a time (AC11).</summary>
public class TradeGroupRoom
{
    public long Id { get; set; }
    public int TradeGroupId { get; set; }
    public int RoomId { get; set; }
    public DateTime FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
}

/// <summary>
/// A room waiting to join another group. It keeps feeding its current group's trade and joins the target group when that
/// group opens its next trade, so no open trade ever changes its rooms halfway (AC13).
/// </summary>
public class PendingRoomMove
{
    public int RoomId { get; set; }
    public int TargetTradeGroupId { get; set; }
    public DateTime RequestedAtUtc { get; set; }
    public string RequestedBy { get; set; } = "";
}

public class Station
{
    public int Id { get; set; }
    public int RoomId { get; set; }
    public string PcName { get; set; } = "";
    /// <summary>SHA-256 of the station key. The key itself is shown once at registration and never stored.</summary>
    public string? KeyHash { get; set; }
    public string RegisteredBy { get; set; } = "";
    public StationStatus Status { get; set; } = StationStatus.Active;
    public DateTime? LastSeenUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>One-time code that ties a PC to a room (US03 AC01). Only its hash is stored.</summary>
public class RegistrationCode
{
    public long Id { get; set; }
    public string CodeHash { get; set; } = "";
    public int RoomId { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? UsedAtUtc { get; set; }
    public int? StationId { get; set; }
}

/// <summary>An admin who may sign in. A Google account alone gives no access (BR06).</summary>
public class AppUser
{
    public int Id { get; set; }
    /// <summary>Lower case.</summary>
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public Role Role { get; set; }
    public int? RegionId { get; set; }
    public int? RoomId { get; set; }
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Append-only: the database refuses UPDATE and DELETE on this table (AC32).</summary>
public class AuditLog
{
    public long Id { get; set; }
    public DateTime AtUtc { get; set; }
    /// <summary>User email, or "station:{id}".</summary>
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string Target { get; set; } = "";
    public string? Before { get; set; }
    public string? After { get; set; }
    public string? Pc { get; set; }
    /// <summary>Region the change belongs to, so region admins see their own region's log. Null = global.</summary>
    public int? RegionId { get; set; }
}

public class CentralTrade
{
    public long Id { get; set; }
    public int TradeGroupId { get; set; }
    public string Name { get; set; } = "";
    public TradeStatus Status { get; set; }
    public int NameIndex { get; set; }
    public string NamingKey { get; set; } = "";
    public DateTime OpenedAtUtc { get; set; }
    public DateTime? SubmittedAtUtc { get; set; }
    public string? SubmittedBy { get; set; }
    /// <summary>Written when the global admin submitted while a room was offline (AC22).</summary>
    public string? OverrideReason { get; set; }
}

/// <summary>One numpad entry. Order is the server's arrival order (<see cref="Sequence"/>), never the typed time (BR01).</summary>
public class Entry
{
    public long Id { get; set; }
    /// <summary>Created on the station. The server ignores an ID it already has (BR02).</summary>
    public Guid EntryId { get; set; }
    /// <summary>Server arrival order within the trade group: unique, increasing, no gaps.</summary>
    public long Sequence { get; set; }
    public int TradeGroupId { get; set; }
    public long TradeId { get; set; }
    public int StationId { get; set; }
    public int RoomId { get; set; }
    public string NumpadId { get; set; } = "";
    public string OperatorName { get; set; } = "";
    public int Quantity { get; set; }
    public DateTime TypedAtUtc { get; set; }
    public DateTime ArrivedAtUtc { get; set; }
    /// <summary>Typed before the trade it landed in was opened (BR03).</summary>
    public bool Late { get; set; }
}

/// <summary>
/// An entry a PC recorded before it was a station of the central server, sent once by that PC (WP09, one-time import).
/// Kept apart from <see cref="Entry"/>: it has no place in any trade group's live sequence, only in reports.
/// </summary>
public class ImportedEntry
{
    public long Id { get; set; }
    /// <summary>The PC's own ID for the entry; the server ignores one it already has, so the import can be repeated safely.</summary>
    public Guid SubmissionGuid { get; set; }
    public int RoomId { get; set; }
    public int StationId { get; set; }
    public string PcName { get; set; } = "";
    /// <summary>The PC's own order (its FCFS sequence).</summary>
    public long LocalSequence { get; set; }
    public string? TradeName { get; set; }
    public string NumpadId { get; set; } = "";
    public string OperatorName { get; set; } = "";
    public int Quantity { get; set; }
    public DateTime TypedAtUtc { get; set; }
    /// <summary>Status on the PC: Pending, Accepted or Rejected.</summary>
    public string Status { get; set; } = "";
    public DateTime ImportedAtUtc { get; set; }
}
