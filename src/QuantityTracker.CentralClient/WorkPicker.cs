using QuantityTracker.Contracts;

namespace QuantityTracker.CentralClient;

/// <summary>One trade group an admin can open, with the reason it is offered.</summary>
public sealed record WorkChoice(TradeGroupView Group, string Label, bool Controls);

/// <summary>
/// Where-to-work (WP08, US02): after sign-in the admin picks the trade group to watch. The server already limits the list
/// to groups the admin may see. Groups the admin controls come first, narrowest scope first (a room admin's own room, then
/// the region's group, then all regions), then groups the admin only watches.
/// </summary>
public static class WorkPicker
{
    public static IReadOnlyList<WorkChoice> Choices(MeView me, IEnumerable<TradeGroupView> groups, IEnumerable<RoomView> rooms, IEnumerable<RegionView> regions)
    {
        var roomNames = rooms.ToDictionary(r => r.Id, r => r.Name);
        var regionNames = regions.ToDictionary(r => r.Id, r => r.Name);
        return groups
            .Where(g => g.Status == RecordStatus.Active)
            .OrderByDescending(g => g.CanControl)
            .ThenByDescending(g => Touches(me, g))
            .ThenByDescending(g => g.Scope) // Room (3), Region (2), AllRegions (1)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new WorkChoice(g, Label(g, roomNames, regionNames), g.CanControl))
            .ToList();
    }

    /// <summary>The group to open without asking: the first choice, if any.</summary>
    public static WorkChoice? Default(MeView me, IEnumerable<TradeGroupView> groups, IEnumerable<RoomView> rooms, IEnumerable<RegionView> regions) =>
        Choices(me, groups, rooms, regions).FirstOrDefault();

    /// <summary>The group includes the admin's own room (room admin) or belongs to the admin's region (region admin).</summary>
    private static bool Touches(MeView me, TradeGroupView g) => me.Role switch
    {
        Role.Room => me.RoomId is { } room && g.RoomIds.Contains(room),
        Role.Region => g.RegionId == me.RegionId,
        _ => g.Scope == TradeGroupScope.AllRegions,
    };

    private static string Label(TradeGroupView g, Dictionary<int, string> rooms, Dictionary<int, string> regions)
    {
        var scope = g.Scope switch
        {
            TradeGroupScope.AllRegions => "all regions",
            TradeGroupScope.Region => g.RegionId is { } r && regions.TryGetValue(r, out var rn) ? $"region {rn}" : "one region",
            _ => g.RoomId is { } m && rooms.TryGetValue(m, out var mn) ? $"room {mn}" : "one room",
        };
        return $"{g.Name} ({scope}, {g.RoomIds.Count} room{(g.RoomIds.Count == 1 ? "" : "s")}){(g.CanControl ? "" : " · view only")}";
    }
}
