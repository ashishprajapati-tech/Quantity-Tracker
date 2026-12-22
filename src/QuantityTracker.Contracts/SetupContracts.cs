using QuantityTracker.Core.Models;

namespace QuantityTracker.Contracts;

// Set-up API requests and views (QTC-CR-003 WP02, WP04, WP06), shared by the central server and the desktop admin screens.

/// <summary>Admin role (DEC-026). Operators do not sign in: their USB numpad identifies them (DEC-025).</summary>
public enum Role
{
    /// <summary>Sees and controls everything.</summary>
    Global = 1,
    /// <summary>Sees and controls one region and its rooms.</summary>
    Region = 2,
    /// <summary>Sees and controls one room.</summary>
    Room = 3,
}

/// <summary>Which rooms share a trade group, and therefore who presses Submit (DEC-023).</summary>
public enum TradeGroupScope
{
    /// <summary>Rooms from any region. Controller: the global admin.</summary>
    AllRegions = 1,
    /// <summary>Rooms of one region. Controller: that region's admin; the global admin is backup.</summary>
    Region = 2,
    /// <summary>One room. Controller: that room's admin; its region admin and the global admin are backup.</summary>
    Room = 3,
}

public enum RecordStatus
{
    Active = 1,
    Retired = 2,
}

public enum StationStatus
{
    Active = 1,
    Revoked = 2,
}

public sealed record RegionInput(string Name, string Country, string TimeZoneId);
public sealed record RoomInput(int RegionId, string Name);
public sealed record RenameInput(string Name);
public sealed record StatusInput(RecordStatus Status);
public sealed record TradeGroupInput(string Name, TradeGroupScope Scope, int? RegionId, int? RoomId, TradeNaming? Naming, string? HomeTimeZoneId);
public sealed record AssignRoomInput(int TradeGroupId);
public sealed record UserInput(string Email, string Name, Role Role, int? RegionId, int? RoomId);
public sealed record RegionView(int Id, string Name, string Country, string TimeZoneId, RecordStatus Status);
public sealed record RoomView(int Id, int RegionId, string Name, RecordStatus Status, int? TradeGroupId, int? PendingTradeGroupId);
public sealed record TradeGroupView(int Id, string Name, TradeGroupScope Scope, int? RegionId, int? RoomId, string HomeTimeZoneId,
    RecordStatus Status, TradeNaming Naming, IReadOnlyList<int> RoomIds, OpenTradeView? OpenTrade, bool CanControl);
public sealed record OpenTradeView(long Id, string Name, DateTime OpenedAtUtc);
public sealed record UserView(int Id, string Email, string Name, Role Role, int? RegionId, int? RoomId, RecordStatus Status);
public sealed record AssignResult(string Outcome, int RoomId, int TradeGroupId);
public sealed record RegistrationCodeView(string Code, int RoomId, DateTime ExpiresAtUtc);
public sealed record StationView(int Id, int RoomId, string PcName, StationStatus Status, string RegisteredBy, DateTime CreatedAtUtc,
    DateTime? LastSeenUtc, bool Online);
public sealed record SubmitInput(long TradeId, string? OverrideReason);
public sealed record MeView(int Id, string Email, Role Role, int? RegionId, int? RoomId);
public sealed record AuditView(long Id, DateTime AtUtc, string Actor, string Action, string Target, string? Before, string? After, string? Pc, int? RegionId);
