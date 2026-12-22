using QuantityTracker.Central.Domain;

namespace QuantityTracker.Central.Security;

/// <summary>
/// Who may see and change what (DEC-026, DEC-023). Pure functions so every rule is unit-tested on its own.
/// Global sees everything; a region admin sees their region and its rooms; a room admin sees their room.
/// </summary>
public static class Access
{
    public static bool CanSeeRegion(Actor a, int regionId) => a.IsGlobal || a.RegionId == regionId;

    public static bool CanSeeRoom(Actor a, Room room) => a.Role switch
    {
        Role.Global => true,
        Role.Region => a.RegionId == room.RegionId,
        Role.Room => a.RoomId == room.Id,
        _ => false,
    };

    /// <summary>Create, rename and retire regions.</summary>
    public static bool CanManageRegions(Actor a) => a.IsGlobal;

    /// <summary>Create, rename, retire rooms of a region and move them between groups.</summary>
    public static bool CanManageRoomsOf(Actor a, int regionId) => a.IsGlobal || (a.Role == Role.Region && a.RegionId == regionId);

    /// <summary>
    /// Who controls a trade group (presses Submit, changes its naming): AllRegions → global only; Region → that region's
    /// admin, global as backup; Room → that room's admin, its region admin and global as backup.
    /// </summary>
    public static bool CanControlGroup(Actor a, TradeGroup g) => a.IsGlobal || g.Scope switch
    {
        TradeGroupScope.Region => a.Role == Role.Region && a.RegionId == g.RegionId,
        TradeGroupScope.Room => (a.Role == Role.Region && a.RegionId == g.RegionId) || (a.Role == Role.Room && a.RoomId == g.RoomId),
        _ => false,
    };

    /// <summary>
    /// Who sees a group. Controllers do; so does anyone whose room or region currently feeds it (they watch the live total
    /// of the trade their rooms are part of). <paramref name="memberRoomRegions"/> are (roomId, regionId) of current members.
    /// </summary>
    public static bool CanSeeGroup(Actor a, TradeGroup g, IEnumerable<(int RoomId, int RegionId)> memberRoomRegions) =>
        CanControlGroup(a, g) || a.Role switch
        {
            Role.Region => memberRoomRegions.Any(m => m.RegionId == a.RegionId),
            Role.Room => memberRoomRegions.Any(m => m.RoomId == a.RoomId),
            _ => false,
        };

    /// <summary>Creating a group of a scope: AllRegions by global only; Region/Room groups by global or that region's admin.</summary>
    public static bool CanCreateGroup(Actor a, TradeGroupScope scope, int? regionId) => a.IsGlobal ||
        (scope != TradeGroupScope.AllRegions && a.Role == Role.Region && regionId is not null && a.RegionId == regionId);

    /// <summary>Adding admins: global adds anyone; a region admin adds room admins for rooms of their own region (DEC-027).</summary>
    public static bool CanManageUser(Actor a, Role role, int? regionId) => a.IsGlobal ||
        (a.Role == Role.Region && role == Role.Room && regionId is not null && a.RegionId == regionId);

    /// <summary>Audit log: global reads all; a region admin reads their region's rows; room admins do not read it.</summary>
    public static bool CanReadAudit(Actor a) => a.Role is Role.Global or Role.Region;
}
