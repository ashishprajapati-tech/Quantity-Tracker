using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Security;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Services;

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

/// <summary>Regions, rooms, trade groups and admins (WP02). Every change writes an audit row in the same transaction.</summary>
public sealed class SetupService(CentralDbContext db, AuditService audit, TradeOpener opener, TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ---------- Regions ----------

    public async Task<IReadOnlyList<RegionView>> ListRegionsAsync(Actor a, CancellationToken ct = default)
    {
        var q = db.Regions.AsNoTracking();
        if (!a.IsGlobal) q = q.Where(r => r.Id == a.RegionId);
        return await q.OrderBy(r => r.Name).Select(r => new RegionView(r.Id, r.Name, r.Country, r.TimeZoneId, r.Status)).ToListAsync(ct);
    }

    public async Task<RegionView> CreateRegionAsync(Actor a, RegionInput input, CancellationToken ct = default)
    {
        if (!Access.CanManageRegions(a)) throw new ForbiddenException("Only the global admin adds regions.");
        var region = new Region
        {
            Name = Text(input.Name, "region name", 80),
            Country = Text(input.Country, "country", 60),
            TimeZoneId = TimeZones.Validate(input.TimeZoneId),
            CreatedAtUtc = Now,
        };
        await EnsureUniqueAsync(db.Regions.AnyAsync(r => r.Name == region.Name, ct), $"A region called '{region.Name}' already exists.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Regions.Add(region);
        await db.SaveChangesAsync(ct);
        audit.Add(a, "region.created", $"region:{region.Id}", null, ToView(region), region.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToView(region);
    }

    public async Task<RegionView> RenameRegionAsync(Actor a, int id, RenameInput input, CancellationToken ct = default)
    {
        if (!Access.CanManageRegions(a)) throw new ForbiddenException("Only the global admin renames regions.");
        var region = await db.Regions.FindAsync([id], ct) ?? throw new NotFoundException("Region not found.");
        var before = ToView(region);
        var name = Text(input.Name, "region name", 80);
        await EnsureUniqueAsync(db.Regions.AnyAsync(r => r.Name == name && r.Id != id, ct), $"A region called '{name}' already exists.");
        region.Name = name;
        audit.Add(a, "region.renamed", $"region:{id}", before, ToView(region), id);
        await db.SaveChangesAsync(ct);
        return ToView(region);
    }

    public async Task<RegionView> SetRegionStatusAsync(Actor a, int id, StatusInput input, CancellationToken ct = default)
    {
        if (!Access.CanManageRegions(a)) throw new ForbiddenException("Only the global admin retires regions.");
        var region = await db.Regions.FindAsync([id], ct) ?? throw new NotFoundException("Region not found.");
        if (input.Status == RecordStatus.Retired &&
            await db.Rooms.AnyAsync(r => r.RegionId == id && r.Status == RecordStatus.Active, ct))
            throw new DomainValidationException("Retire the region's rooms first.");
        var before = ToView(region);
        region.Status = input.Status;
        audit.Add(a, "region.status", $"region:{id}", before, ToView(region), id);
        await db.SaveChangesAsync(ct);
        return ToView(region);
    }

    // ---------- Rooms ----------

    public async Task<IReadOnlyList<RoomView>> ListRoomsAsync(Actor a, CancellationToken ct = default)
    {
        var q = db.Rooms.AsNoTracking();
        q = a.Role switch
        {
            Role.Global => q,
            Role.Region => q.Where(r => r.RegionId == a.RegionId),
            _ => q.Where(r => r.Id == a.RoomId),
        };
        return await q.OrderBy(r => r.RegionId).ThenBy(r => r.Name)
            .Select(r => new RoomView(r.Id, r.RegionId, r.Name, r.Status,
                db.TradeGroupRooms.Where(g => g.RoomId == r.Id && g.ToUtc == null).Select(g => (int?)g.TradeGroupId).FirstOrDefault(),
                db.PendingRoomMoves.Where(m => m.RoomId == r.Id).Select(m => (int?)m.TargetTradeGroupId).FirstOrDefault()))
            .ToListAsync(ct);
    }

    public async Task<RoomView> CreateRoomAsync(Actor a, RoomInput input, CancellationToken ct = default)
    {
        var region = await db.Regions.FindAsync([input.RegionId], ct) ?? throw new NotFoundException("Region not found.");
        if (!Access.CanManageRoomsOf(a, region.Id)) throw new ForbiddenException("You can add rooms only in your own region.");
        if (region.Status != RecordStatus.Active) throw new DomainValidationException("The region is retired.");
        var room = new Room { RegionId = region.Id, Name = Text(input.Name, "room name", 80), CreatedAtUtc = Now };
        await EnsureUniqueAsync(db.Rooms.AnyAsync(r => r.RegionId == region.Id && r.Name == room.Name, ct),
            $"Region '{region.Name}' already has a room called '{room.Name}'.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Rooms.Add(room);
        await db.SaveChangesAsync(ct);
        audit.Add(a, "room.created", $"room:{room.Id}", null, new { room.Id, room.RegionId, room.Name }, region.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new RoomView(room.Id, room.RegionId, room.Name, room.Status, null, null);
    }

    public async Task<RoomView> RenameRoomAsync(Actor a, int id, RenameInput input, CancellationToken ct = default)
    {
        var room = await db.Rooms.FindAsync([id], ct) ?? throw new NotFoundException("Room not found.");
        if (!Access.CanManageRoomsOf(a, room.RegionId)) throw new ForbiddenException("You can rename rooms only in your own region.");
        var name = Text(input.Name, "room name", 80);
        await EnsureUniqueAsync(db.Rooms.AnyAsync(r => r.RegionId == room.RegionId && r.Name == name && r.Id != id, ct),
            $"This region already has a room called '{name}'.");
        var before = room.Name;
        room.Name = name;
        audit.Add(a, "room.renamed", $"room:{id}", new { name = before }, new { name }, room.RegionId);
        await db.SaveChangesAsync(ct);
        return await RoomViewAsync(id, ct);
    }

    public async Task<RoomView> SetRoomStatusAsync(Actor a, int id, StatusInput input, CancellationToken ct = default)
    {
        var room = await db.Rooms.FindAsync([id], ct) ?? throw new NotFoundException("Room not found.");
        if (!Access.CanManageRoomsOf(a, room.RegionId)) throw new ForbiddenException("You can retire rooms only in your own region.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var before = room.Status;
        room.Status = input.Status;
        if (input.Status == RecordStatus.Retired)
        {
            // A retired room leaves its group at once and drops any pending move.
            foreach (var row in await db.TradeGroupRooms.Where(r => r.RoomId == id && r.ToUtc == null).ToListAsync(ct)) row.ToUtc = Now;
            db.PendingRoomMoves.RemoveRange(await db.PendingRoomMoves.Where(m => m.RoomId == id).ToListAsync(ct));
        }
        audit.Add(a, "room.status", $"room:{id}", new { status = before }, new { status = input.Status }, room.RegionId);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await RoomViewAsync(id, ct);
    }

    // ---------- Trade groups ----------

    public async Task<IReadOnlyList<TradeGroupView>> ListTradeGroupsAsync(Actor a, CancellationToken ct = default)
    {
        var groups = await db.TradeGroups.AsNoTracking().OrderBy(g => g.Name).ToListAsync(ct);
        var members = await (from m in db.TradeGroupRooms.AsNoTracking()
                             join r in db.Rooms.AsNoTracking() on m.RoomId equals r.Id
                             where m.ToUtc == null
                             select new { m.TradeGroupId, RoomId = r.Id, r.RegionId }).ToListAsync(ct);
        var open = await db.Trades.AsNoTracking().Where(t => t.Status == TradeStatus.Open)
            .ToDictionaryAsync(t => t.TradeGroupId, t => new OpenTradeView(t.Id, t.Name, t.OpenedAtUtc), ct);

        var result = new List<TradeGroupView>();
        foreach (var g in groups)
        {
            var mine = members.Where(m => m.TradeGroupId == g.Id).Select(m => (m.RoomId, m.RegionId)).ToList();
            if (!Access.CanSeeGroup(a, g, mine)) continue;
            result.Add(ToView(g, mine.Select(m => m.RoomId).OrderBy(x => x).ToList(), open.GetValueOrDefault(g.Id), Access.CanControlGroup(a, g)));
        }
        return result;
    }

    public async Task<TradeGroupView> CreateTradeGroupAsync(Actor a, TradeGroupInput input, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(input.Scope)) throw new DomainValidationException("Choose who shares the trade: all regions, one region or one room.");
        int? regionId = null, roomId = null;
        Room? room = null;
        switch (input.Scope)
        {
            case TradeGroupScope.AllRegions:
                break;
            case TradeGroupScope.Region:
                regionId = input.RegionId ?? throw new DomainValidationException("Choose the region.");
                break;
            case TradeGroupScope.Room:
                room = await db.Rooms.FindAsync([input.RoomId ?? throw new DomainValidationException("Choose the room.")], ct)
                       ?? throw new NotFoundException("Room not found.");
                roomId = room.Id;
                regionId = room.RegionId;
                break;
        }
        if (!Access.CanCreateGroup(a, input.Scope, regionId))
            throw new ForbiddenException(input.Scope == TradeGroupScope.AllRegions
                ? "Only the global admin creates trade groups that span all regions."
                : "You can create trade groups only in your own region.");

        Region? region = regionId is { } rid ? await db.Regions.FindAsync([rid], ct) ?? throw new NotFoundException("Region not found.") : null;
        if (region is { Status: not RecordStatus.Active }) throw new DomainValidationException("The region is retired.");
        if (room is { Status: not RecordStatus.Active }) throw new DomainValidationException("The room is retired.");

        var home = input.HomeTimeZoneId is { Length: > 0 } z ? TimeZones.Validate(z)
            : region?.TimeZoneId ?? throw new DomainValidationException("Choose the trade group's home time zone (the zone its trade report uses).");
        var naming = TradeNames.Normalize(input.Naming ?? new TradeNaming());
        var group = new TradeGroup
        {
            Name = Text(input.Name, "trade group name", 80),
            Scope = input.Scope,
            RegionId = regionId,
            RoomId = roomId,
            NamingJson = TradeNames.Serialize(naming),
            HomeTimeZoneId = home,
            CreatedAtUtc = Now,
        };
        await EnsureUniqueAsync(db.TradeGroups.AnyAsync(g => g.Name == group.Name, ct), $"A trade group called '{group.Name}' already exists.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.TradeGroups.Add(group);
        await db.SaveChangesAsync(ct);
        audit.Add(a, "trade-group.created", $"trade-group:{group.Id}", null,
            new { group.Name, group.Scope, group.RegionId, group.RoomId, group.HomeTimeZoneId, naming }, group.RegionId);
        // A room group starts with its room in it (or waiting to join, if the room is in another group's open trade).
        if (room is not null) await AssignAsync(a, room, group, ct);
        await db.SaveChangesAsync(ct);
        // Every group always has exactly one open trade (AC12): its first one opens now.
        await opener.OpenNextAsync(group, Now, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await TradeGroupViewAsync(a, group.Id, ct);
    }

    /// <summary>
    /// Puts a room in a trade group. A room in no group joins at once; a room feeding another group's open trade waits and
    /// joins when the target group opens its next trade, so an open trade never changes rooms halfway (AC13).
    /// </summary>
    public async Task<AssignResult> AssignRoomAsync(Actor a, int roomId, AssignRoomInput input, CancellationToken ct = default)
    {
        var room = await db.Rooms.FindAsync([roomId], ct) ?? throw new NotFoundException("Room not found.");
        var group = await db.TradeGroups.FindAsync([input.TradeGroupId], ct) ?? throw new NotFoundException("Trade group not found.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var outcome = await AssignAsync(a, room, group, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new AssignResult(outcome, roomId, group.Id);
    }

    private async Task<string> AssignAsync(Actor a, Room room, TradeGroup group, CancellationToken ct)
    {
        if (!Access.CanManageRoomsOf(a, room.RegionId)) throw new ForbiddenException("You can move rooms only in your own region.");
        if (!Access.CanControlGroup(a, group)) throw new ForbiddenException("You do not control that trade group.");
        if (room.Status != RecordStatus.Active) throw new DomainValidationException("The room is retired.");
        if (group.Status != RecordStatus.Active) throw new DomainValidationException("The trade group is retired.");
        if (group.Scope == TradeGroupScope.Region && group.RegionId != room.RegionId)
            throw new DomainValidationException("This trade group takes rooms from its own region only.");
        if (group.Scope == TradeGroupScope.Room && group.RoomId != room.Id)
            throw new DomainValidationException("A room trade group holds only its own room.");

        var current = await db.TradeGroupRooms.FirstOrDefaultAsync(r => r.RoomId == room.Id && r.ToUtc == null, ct);
        var pending = await db.PendingRoomMoves.FindAsync([room.Id], ct);

        if (current?.TradeGroupId == group.Id)
        {
            if (pending is null) return "already-member";
            db.PendingRoomMoves.Remove(pending);
            audit.Add(a, "room.move-cancelled", $"room:{room.Id}", new { pending.TargetTradeGroupId }, null, room.RegionId);
            return "move-cancelled";
        }
        if (current is null)
        {
            if (pending is not null) db.PendingRoomMoves.Remove(pending);
            db.TradeGroupRooms.Add(new TradeGroupRoom { TradeGroupId = group.Id, RoomId = room.Id, FromUtc = Now });
            audit.Add(a, "room.joined-group", $"room:{room.Id}", null, new { tradeGroupId = group.Id }, room.RegionId);
            return "joined";
        }
        if (pending is not null) pending.TargetTradeGroupId = group.Id;
        else db.PendingRoomMoves.Add(new PendingRoomMove { RoomId = room.Id, TargetTradeGroupId = group.Id, RequestedAtUtc = Now, RequestedBy = a.Email });
        audit.Add(a, "room.move-requested", $"room:{room.Id}", new { tradeGroupId = current.TradeGroupId }, new { tradeGroupId = group.Id }, room.RegionId);
        return "pending";
    }

    // ---------- Users ----------

    public async Task<IReadOnlyList<UserView>> ListUsersAsync(Actor a, CancellationToken ct = default)
    {
        var q = db.Users.AsNoTracking();
        q = a.Role switch
        {
            Role.Global => q,
            Role.Region => q.Where(u => u.RegionId == a.RegionId),
            _ => q.Where(u => u.Id == a.UserId),
        };
        return await q.OrderBy(u => u.Role).ThenBy(u => u.Email).Select(u => ToView(u)).ToListAsync(ct);
    }

    public async Task<UserView> CreateUserAsync(Actor a, UserInput input, CancellationToken ct = default)
    {
        var user = new AppUser
        {
            Email = Email(input.Email),
            Name = Text(input.Name, "name", 100),
            Role = Enum.IsDefined(input.Role) ? input.Role : throw new DomainValidationException("Choose a role."),
            CreatedAtUtc = Now,
        };
        switch (user.Role)
        {
            case Role.Region:
                var region = await db.Regions.FindAsync([input.RegionId ?? throw new DomainValidationException("Choose the region.")], ct)
                             ?? throw new NotFoundException("Region not found.");
                user.RegionId = region.Id;
                break;
            case Role.Room:
                var room = await db.Rooms.FindAsync([input.RoomId ?? throw new DomainValidationException("Choose the room.")], ct)
                           ?? throw new NotFoundException("Room not found.");
                user.RoomId = room.Id;
                user.RegionId = room.RegionId;
                break;
        }
        if (!Access.CanManageUser(a, user.Role, user.RegionId))
            throw new ForbiddenException("You can add room admins only for rooms in your own region.");
        await EnsureUniqueAsync(db.Users.AnyAsync(u => u.Email == user.Email, ct), $"{user.Email} is already an admin.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        audit.Add(a, "user.created", $"user:{user.Id}", null, ToView(user), user.RegionId);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToView(user);
    }

    public async Task<UserView> SetUserStatusAsync(Actor a, int id, StatusInput input, CancellationToken ct = default)
    {
        var user = await db.Users.FindAsync([id], ct) ?? throw new NotFoundException("User not found.");
        if (!Access.CanManageUser(a, user.Role, user.RegionId)) throw new ForbiddenException("You cannot change this admin.");
        if (input.Status == RecordStatus.Retired && user.Role == Role.Global &&
            !await db.Users.AnyAsync(u => u.Id != id && u.Role == Role.Global && u.Status == RecordStatus.Active, ct))
            throw new DomainValidationException("Keep at least one active global admin.");
        var before = ToView(user);
        user.Status = input.Status;
        audit.Add(a, "user.status", $"user:{id}", before, ToView(user), user.RegionId);
        await db.SaveChangesAsync(ct);
        return ToView(user);
    }

    /// <summary>Creates the first global admin from configuration when there are no admins yet.</summary>
    public async Task<bool> BootstrapAsync(string? email, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email) || await db.Users.AnyAsync(ct)) return false;
        var user = new AppUser { Email = Email(email), Name = "Global admin", Role = Role.Global, CreatedAtUtc = Now };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        audit.Add("system", null, "user.bootstrapped", $"user:{user.Id}", null, ToView(user), null);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    // ---------- helpers ----------

    private async Task<RoomView> RoomViewAsync(int id, CancellationToken ct) =>
        await db.Rooms.AsNoTracking().Where(r => r.Id == id)
            .Select(r => new RoomView(r.Id, r.RegionId, r.Name, r.Status,
                db.TradeGroupRooms.Where(g => g.RoomId == r.Id && g.ToUtc == null).Select(g => (int?)g.TradeGroupId).FirstOrDefault(),
                db.PendingRoomMoves.Where(m => m.RoomId == r.Id).Select(m => (int?)m.TargetTradeGroupId).FirstOrDefault()))
            .FirstAsync(ct);

    private async Task<TradeGroupView> TradeGroupViewAsync(Actor a, int id, CancellationToken ct)
    {
        var g = await db.TradeGroups.AsNoTracking().FirstAsync(x => x.Id == id, ct);
        var rooms = await db.TradeGroupRooms.AsNoTracking().Where(m => m.TradeGroupId == id && m.ToUtc == null)
            .OrderBy(m => m.RoomId).Select(m => m.RoomId).ToListAsync(ct);
        var open = await db.Trades.AsNoTracking().Where(t => t.TradeGroupId == id && t.Status == TradeStatus.Open)
            .Select(t => new OpenTradeView(t.Id, t.Name, t.OpenedAtUtc)).FirstOrDefaultAsync(ct);
        return ToView(g, rooms, open, Access.CanControlGroup(a, g));
    }

    private static TradeGroupView ToView(TradeGroup g, IReadOnlyList<int> rooms, OpenTradeView? open, bool canControl) =>
        new(g.Id, g.Name, g.Scope, g.RegionId, g.RoomId, g.HomeTimeZoneId, g.Status, TradeNames.Parse(g.NamingJson), rooms, open, canControl);

    private static RegionView ToView(Region r) => new(r.Id, r.Name, r.Country, r.TimeZoneId, r.Status);
    private static UserView ToView(AppUser u) => new(u.Id, u.Email, u.Name, u.Role, u.RegionId, u.RoomId, u.Status);

    private static string Text(string? value, string what, int max)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0) throw new DomainValidationException($"Enter the {what}.");
        if (v.Length > max) throw new DomainValidationException($"The {what} is too long (max {max} characters).");
        return v;
    }

    private static string Email(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        var at = v.IndexOf('@');
        if (v.Length > 254 || at <= 0 || at != v.LastIndexOf('@') || at == v.Length - 1 || v.Contains(' '))
            throw new DomainValidationException("Enter a valid email address.");
        return v;
    }

    private static async Task EnsureUniqueAsync(Task<bool> exists, string message)
    {
        if (await exists) throw new ConflictException(message);
    }
}
