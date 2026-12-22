using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Security;

namespace QuantityTracker.Central.Tests;

/// <summary>The who-controls-what rules (DEC-023, DEC-026, DEC-027) on their own, without a database.</summary>
public class AccessTests
{
    private static readonly Actor Global = new(1, "g@x", Role.Global, null, null, null);
    private static readonly Actor IndiaAdmin = new(2, "in@x", Role.Region, 1, null, null);
    private static readonly Actor UaeAdmin = new(3, "ae@x", Role.Region, 3, null, null);
    private static readonly Actor Room10Admin = new(4, "r10@x", Role.Room, 1, 10, null);
    private static readonly Actor Room11Admin = new(5, "r11@x", Role.Room, 1, 11, null);

    private static readonly TradeGroup AllRegions = new() { Id = 1, Scope = TradeGroupScope.AllRegions };
    private static readonly TradeGroup IndiaGroup = new() { Id = 2, Scope = TradeGroupScope.Region, RegionId = 1 };
    private static readonly TradeGroup Room10Group = new() { Id = 3, Scope = TradeGroupScope.Room, RegionId = 1, RoomId = 10 };

    [Fact]
    public void All_regions_group_is_controlled_by_the_global_admin_only()
    {
        Assert.True(Access.CanControlGroup(Global, AllRegions));
        Assert.False(Access.CanControlGroup(IndiaAdmin, AllRegions));
        Assert.False(Access.CanControlGroup(Room10Admin, AllRegions));
    }

    [Fact]
    public void Region_group_is_controlled_by_its_region_admin_with_global_as_backup()
    {
        Assert.True(Access.CanControlGroup(Global, IndiaGroup));
        Assert.True(Access.CanControlGroup(IndiaAdmin, IndiaGroup));
        Assert.False(Access.CanControlGroup(UaeAdmin, IndiaGroup));
        Assert.False(Access.CanControlGroup(Room10Admin, IndiaGroup));
    }

    [Fact]
    public void Room_group_is_controlled_by_its_room_admin_with_region_and_global_as_backup()
    {
        Assert.True(Access.CanControlGroup(Room10Admin, Room10Group));
        Assert.True(Access.CanControlGroup(IndiaAdmin, Room10Group));
        Assert.True(Access.CanControlGroup(Global, Room10Group));
        Assert.False(Access.CanControlGroup(Room11Admin, Room10Group));
        Assert.False(Access.CanControlGroup(UaeAdmin, Room10Group));
    }

    [Fact]
    public void Members_see_a_group_they_feed_but_do_not_control_it()
    {
        var members = new[] { (RoomId: 10, RegionId: 1), (RoomId: 30, RegionId: 3) };
        Assert.True(Access.CanSeeGroup(Room10Admin, AllRegions, members));
        Assert.True(Access.CanSeeGroup(UaeAdmin, AllRegions, members));
        Assert.False(Access.CanSeeGroup(Room11Admin, AllRegions, members));
        Assert.False(Access.CanControlGroup(UaeAdmin, AllRegions));
    }

    [Fact]
    public void Region_admin_adds_room_admins_in_their_own_region_only()
    {
        Assert.True(Access.CanManageUser(IndiaAdmin, Role.Room, 1));
        Assert.False(Access.CanManageUser(IndiaAdmin, Role.Room, 3));
        Assert.False(Access.CanManageUser(IndiaAdmin, Role.Region, 1));
        Assert.False(Access.CanManageUser(IndiaAdmin, Role.Global, null));
        Assert.False(Access.CanManageUser(Room10Admin, Role.Room, 1));
        Assert.True(Access.CanManageUser(Global, Role.Global, null));
    }

    [Fact]
    public void Only_global_creates_all_region_groups_and_regions()
    {
        Assert.True(Access.CanCreateGroup(Global, TradeGroupScope.AllRegions, null));
        Assert.False(Access.CanCreateGroup(IndiaAdmin, TradeGroupScope.AllRegions, null));
        Assert.True(Access.CanCreateGroup(IndiaAdmin, TradeGroupScope.Region, 1));
        Assert.False(Access.CanCreateGroup(IndiaAdmin, TradeGroupScope.Region, 3));
        Assert.False(Access.CanCreateGroup(Room10Admin, TradeGroupScope.Room, 1));
        Assert.False(Access.CanManageRegions(IndiaAdmin));
        Assert.False(Access.CanReadAudit(Room10Admin));
    }
}
