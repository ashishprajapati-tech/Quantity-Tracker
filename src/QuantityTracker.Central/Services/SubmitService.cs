using Microsoft.EntityFrameworkCore;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Live;
using QuantityTracker.Central.Security;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Services;

/// <param name="TradeId">The open trade the admin is looking at. If someone else submitted it first, the call fails (US06 AC02).</param>
/// <param name="OverrideReason">Global admin only: submit although a room is offline (US07 AC02).</param>
public sealed record SubmitInput(long TradeId, string? OverrideReason);

/// <summary>Submit is refused because these rooms are offline (US07 AC01).</summary>
public sealed class SubmitBlockedException(IReadOnlyList<string> rooms)
    : Exception($"Blocked: {string.Join(", ", rooms)} {(rooms.Count == 1 ? "is" : "are")} offline. Only the global admin can override, with a reason.")
{
    public IReadOnlyList<string> Rooms { get; } = rooms;
}

/// <summary>Submit (WP07): one server transaction closes the open trade and opens the next one.</summary>
public sealed class SubmitService(
    CentralDbContext db, TradeOpener opener, AuditService audit, StationPresence presence, LiveBroadcaster live, TimeProvider clock)
{
    public const int MinOverrideReason = 10;

    public async Task<TradeChanged> SubmitAsync(Actor a, int tradeGroupId, SubmitInput input, CancellationToken ct = default)
    {
        var group = await db.TradeGroups.FindAsync([tradeGroupId], ct) ?? throw new NotFoundException("Trade group not found.");
        if (!Access.CanControlGroup(a, group)) throw new ForbiddenException("View only: you do not control this trade group.");

        var reason = string.IsNullOrWhiteSpace(input.OverrideReason) ? null : input.OverrideReason.Trim();
        if (reason is not null && !a.IsGlobal) throw new ForbiddenException("Only the global admin can override an offline room.");
        if (reason is { Length: < MinOverrideReason })
            throw new DomainValidationException($"Write a reason of at least {MinOverrideReason} characters for the override.");
        if (reason is { Length: > 500 }) throw new DomainValidationException("The reason is too long (max 500 characters).");

        TradeChanged result;
        List<(int RoomId, int? FromGroupId)> moved;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Same row lock as incoming entries: no entry is half-way into the trade while it closes, and two Submits queue.
            var lastSequence = (await db.Database.SqlQuery<long>(
                $"UPDATE \"TradeGroups\" SET \"LastSequence\" = \"LastSequence\" WHERE \"Id\" = {tradeGroupId} RETURNING \"LastSequence\" AS \"Value\"")
                .ToListAsync(ct)).Single();

            var trade = await db.Trades.SingleAsync(t => t.TradeGroupId == tradeGroupId && t.Status == TradeStatus.Open, ct);
            if (trade.Id != input.TradeId)
            {
                var asked = await db.Trades.AsNoTracking().FirstOrDefaultAsync(t => t.Id == input.TradeId && t.TradeGroupId == tradeGroupId, ct)
                            ?? throw new NotFoundException("Trade not found in this trade group.");
                throw new ConflictException(asked.SubmittedAtUtc is { } at
                    ? $"Already submitted by {asked.SubmittedBy} at {at:yyyy-MM-dd HH:mm:ss.ffffff} UTC."
                    : "This trade is not the open trade any more.");
            }

            var totals = await db.Entries.Where(e => e.TradeId == trade.Id)
                .GroupBy(_ => 1).Select(g => new { Count = g.Count(), Quantity = g.Sum(e => (long)e.Quantity) }).FirstOrDefaultAsync(ct);
            if (totals is null) throw new DomainValidationException("Nothing to submit: this trade has no entries yet.");

            var offline = await OfflineRoomsAsync(tradeGroupId, ct);
            if (offline.Count > 0 && reason is null) throw new SubmitBlockedException(offline.Select(r => r.Name).ToList());

            var now = clock.GetUtcNow().UtcDateTime;
            now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
            trade.Status = TradeStatus.Submitted;
            trade.SubmittedAtUtc = now;
            trade.SubmittedBy = a.Email;
            trade.OverrideReason = offline.Count > 0 ? reason : null;
            await db.SaveChangesAsync(ct); // closes the trade before the next one opens (one open trade per group)

            var opened = await opener.OpenNextAsync(group, now, ct);
            moved = opened.MovedRooms.ToList();
            var summary = new { tradeId = trade.Id, trade.Name, totals.Count, totals.Quantity };
            audit.Add(a, "trade.submitted", $"trade:{trade.Id}", summary, new { nextName = opened.Trade.Name }, group.RegionId);
            if (trade.OverrideReason is not null)
                audit.Add(a, "trade.override", $"trade:{trade.Id}", new { offlineRooms = offline.Select(r => r.Name) }, new { reason }, group.RegionId);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            result = new TradeChanged(tradeGroupId,
                new SubmittedTrade(trade.Id, trade.Name, trade.OpenedAtUtc, now, a.Email, totals.Count, totals.Quantity, trade.OverrideReason),
                new LiveTrade(opened.Trade.Id, opened.Trade.Name, opened.Trade.OpenedAtUtc), lastSequence);
        }

        await live.PublishTradeAsync(result);
        if (moved.Count > 0)
        {
            await live.PublishRoomsAsync(tradeGroupId, await CurrentRoomsAsync(tradeGroupId, ct));
            foreach (var from in moved.Select(m => m.FromGroupId).OfType<int>().Distinct())
                await live.PublishRoomsAsync(from, await CurrentRoomsAsync(from, ct));
        }
        return result;
    }

    /// <summary>Member rooms that have an active station PC but none connected. A room with no PC cannot have entries waiting.</summary>
    public async Task<IReadOnlyList<Room>> OfflineRoomsAsync(int tradeGroupId, CancellationToken ct = default)
    {
        var rooms = await (from m in db.TradeGroupRooms.AsNoTracking()
                           join r in db.Rooms.AsNoTracking() on m.RoomId equals r.Id
                           where m.TradeGroupId == tradeGroupId && m.ToUtc == null
                                 && db.Stations.Any(s => s.RoomId == r.Id && s.Status == StationStatus.Active)
                           orderby r.Name
                           select r).ToListAsync(ct);
        return rooms.Where(r => !presence.Room(r.Id).Online).ToList();
    }

    private Task<List<int>> CurrentRoomsAsync(int tradeGroupId, CancellationToken ct) =>
        db.TradeGroupRooms.AsNoTracking().Where(m => m.TradeGroupId == tradeGroupId && m.ToUtc == null)
            .OrderBy(m => m.RoomId).Select(m => m.RoomId).ToListAsync(ct);
}
