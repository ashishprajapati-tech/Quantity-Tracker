using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Services;

/// <summary>
/// Opens a trade group's next trade: names it from the group's naming rule in the group's home time zone, and moves in
/// rooms that were waiting to join (AC13). Called inside the caller's transaction (group creation now, Submit in WP07).
/// </summary>
/// <summary>The trade just opened, and the rooms that moved into its group (with the group each came from).</summary>
public sealed record OpenResult(CentralTrade Trade, IReadOnlyList<(int RoomId, int? FromGroupId)> MovedRooms);

public sealed class TradeOpener(CentralDbContext db, AuditService audit)
{
    public async Task<OpenResult> OpenNextAsync(TradeGroup group, DateTime nowUtc, CancellationToken ct = default)
    {
        var naming = TradeNames.Parse(group.NamingJson);
        var zone = TimeZones.Find(group.HomeTimeZoneId);
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);

        var last = await db.Trades.AsNoTracking()
            .Where(t => t.TradeGroupId == group.Id)
            .OrderByDescending(t => t.OpenedAtUtc).ThenByDescending(t => t.Id)
            .FirstOrDefaultAsync(ct);
        var index = NextIndex(naming, last, nowLocal, zone);

        var trade = new CentralTrade
        {
            TradeGroupId = group.Id,
            Name = TradeNames.Format(naming, index, nowLocal),
            Status = TradeStatus.Open,
            NameIndex = index,
            NamingKey = naming.Key,
            OpenedAtUtc = nowUtc,
        };
        db.Trades.Add(trade);

        var moved = await ApplyPendingMovesAsync(group, nowUtc, ct);
        return new OpenResult(trade, moved);
    }

    /// <summary>Same rule as the desktop app (<see cref="TradeNames.NextIndex"/>), but the day is the group's home day.</summary>
    internal static int NextIndex(TradeNaming n, CentralTrade? last, DateTime nowLocal, TimeZoneInfo zone)
    {
        if (last is null || last.NamingKey != n.Key) return 0;
        if (n.ResetDaily && TimeZoneInfo.ConvertTimeFromUtc(last.OpenedAtUtc, zone).Date != nowLocal.Date) return 0;
        return last.NameIndex + 1;
    }

    private async Task<IReadOnlyList<(int RoomId, int? FromGroupId)>> ApplyPendingMovesAsync(TradeGroup group, DateTime nowUtc, CancellationToken ct)
    {
        var moves = await db.PendingRoomMoves.Where(m => m.TargetTradeGroupId == group.Id).ToListAsync(ct);
        if (moves.Count == 0) return [];
        var result = new List<(int, int?)>();

        var roomIds = moves.Select(m => m.RoomId).ToList();
        var current = await db.TradeGroupRooms.Where(r => roomIds.Contains(r.RoomId) && r.ToUtc == null).ToListAsync(ct);
        var regions = await db.Rooms.Where(r => roomIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.RegionId, ct);
        foreach (var row in current) row.ToUtc = nowUtc;
        // Close the old rows first, so the one-current-group index never sees two open rows for a room.
        await db.SaveChangesAsync(ct);

        foreach (var move in moves)
        {
            var from = current.FirstOrDefault(c => c.RoomId == move.RoomId)?.TradeGroupId;
            result.Add((move.RoomId, from));
            db.TradeGroupRooms.Add(new TradeGroupRoom { TradeGroupId = group.Id, RoomId = move.RoomId, FromUtc = nowUtc });
            db.PendingRoomMoves.Remove(move);
            audit.Add(move.RequestedBy, null, "room.joined-group", $"room:{move.RoomId}",
                new { tradeGroupId = from }, new { tradeGroupId = group.Id }, regions.GetValueOrDefault(move.RoomId));
        }
        return result;
    }
}

public static class TimeZones
{
    /// <summary>Finds an IANA zone (Asia/Kolkata …). Throws a readable error for an unknown one.</summary>
    public static TimeZoneInfo Find(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            throw new DomainValidationException($"Unknown time zone '{id}'. Use an IANA name such as Asia/Kolkata, Asia/Colombo or Asia/Dubai.");
        }
    }

    /// <summary>Checks the id is a real IANA zone (not a Windows name) and returns it trimmed.</summary>
    public static string Validate(string? id)
    {
        var value = (id ?? "").Trim();
        if (value.Length == 0) throw new DomainValidationException("Choose a time zone.");
        Find(value);
        if (!value.Contains('/') && value != "UTC")
            throw new DomainValidationException($"Use an IANA time zone name such as Asia/Kolkata, not '{value}'.");
        return value;
    }
}
