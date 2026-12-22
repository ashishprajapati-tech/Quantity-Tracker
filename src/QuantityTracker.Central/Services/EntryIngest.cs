using Microsoft.EntityFrameworkCore;
using Npgsql;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Security;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Services;

/// <summary>What one batch did: the answer for the station and what to push to dashboards.</summary>
public sealed record IngestResult(IReadOnlyList<EntryAck> Acks, int? TradeGroupId, IReadOnlyList<(LiveEntry Entry, int RegionId)> Added);

/// <summary>
/// Takes entries from a station (WP05). The server's arrival order is the official order (BR01): each new entry gets the
/// next sequence number of its room's trade group and goes into that group's open trade. An entry ID the server already
/// has is acknowledged again and not added (BR02). An entry typed before its trade opened is flagged Late (BR03).
/// </summary>
public sealed class EntryIngest(CentralDbContext db, TimeProvider clock)
{
    public const int MaxBatch = 500;
    public const int MaxQuantity = 1_000_000;
    private static readonly DateTime Earliest = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<IngestResult> IngestAsync(StationCaller caller, IReadOnlyList<EntryInput> batch, CancellationToken ct = default)
    {
        if (batch.Count > MaxBatch) throw new DomainValidationException($"Send at most {MaxBatch} entries at a time.");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TryIngestAsync(caller, batch, ct);
            }
            catch (DbUpdateException e) when (attempt < 3 && e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another connection stored one of these entry IDs a moment ago (a resend racing the original).
                // Run the batch again: this time it is found and acknowledged as a duplicate.
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task<IngestResult> TryIngestAsync(StationCaller caller, IReadOnlyList<EntryInput> batch, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = Micro(clock.GetUtcNow().UtcDateTime);

        var station = await db.Stations.SingleAsync(s => s.Id == caller.StationId, ct);
        if (station.Status != StationStatus.Active) throw new ForbiddenException("This PC has been revoked.");
        station.LastSeenUtc = now;
        var room = await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == station.RoomId, ct);

        var acks = new EntryAck?[batch.Count];
        var ids = batch.Select(e => e.EntryId).Distinct().ToList();
        var known = await db.Entries.AsNoTracking().Where(e => ids.Contains(e.EntryId))
            .ToDictionaryAsync(e => e.EntryId, e => new EntryAck(e.EntryId, EntryAckStatus.Duplicate, e.Sequence, e.TradeId, e.Late, null), ct);

        var fresh = new List<(int Index, EntryInput Input, DateTime TypedUtc)>();
        var seen = new HashSet<Guid>();
        for (var i = 0; i < batch.Count; i++)
        {
            var e = batch[i];
            if (known.TryGetValue(e.EntryId, out var dup)) acks[i] = dup;
            else if (Invalid(e) is { } reason) acks[i] = new EntryAck(e.EntryId, EntryAckStatus.Rejected, null, null, false, reason);
            else if (!seen.Add(e.EntryId)) continue; // repeated within this batch: answered below with the first one's result
            else fresh.Add((i, e, Micro(ToUtc(e.TypedAtUtc))));
        }

        int? groupId = null;
        var added = new List<(LiveEntry, int)>();
        if (fresh.Count > 0)
        {
            groupId = await db.TradeGroupRooms.Where(m => m.RoomId == room.Id && m.ToUtc == null)
                .Select(m => (int?)m.TradeGroupId).FirstOrDefaultAsync(ct);
            if (groupId is null)
            {
                foreach (var f in fresh)
                    acks[f.Index] = new EntryAck(f.Input.EntryId, EntryAckStatus.NoTradeGroup, null, null, false, "The room is not in a trade group yet.");
            }
            else
            {
                // Row lock on the group: numbers are handed out in commit order with no gaps, and Submit (which takes the
                // same lock) never closes a trade while entries are going into it.
                var last = (await db.Database.SqlQuery<long>(
                    $"UPDATE \"TradeGroups\" SET \"LastSequence\" = \"LastSequence\" + {fresh.Count} WHERE \"Id\" = {groupId.Value} RETURNING \"LastSequence\" AS \"Value\"")
                    .ToListAsync(ct)).Single();
                var trade = await db.Trades.AsNoTracking().SingleAsync(t => t.TradeGroupId == groupId && t.Status == TradeStatus.Open, ct);

                var sequence = last - fresh.Count;
                foreach (var f in fresh)
                {
                    var entry = new Entry
                    {
                        EntryId = f.Input.EntryId,
                        Sequence = ++sequence,
                        TradeGroupId = groupId.Value,
                        TradeId = trade.Id,
                        StationId = station.Id,
                        RoomId = room.Id,
                        NumpadId = f.Input.NumpadId.Trim(),
                        OperatorName = (f.Input.OperatorName ?? "").Trim(),
                        Quantity = f.Input.Quantity,
                        TypedAtUtc = f.TypedUtc,
                        ArrivedAtUtc = now,
                        Late = f.TypedUtc < trade.OpenedAtUtc,
                    };
                    db.Entries.Add(entry);
                    acks[f.Index] = new EntryAck(entry.EntryId, EntryAckStatus.Accepted, entry.Sequence, trade.Id, entry.Late, null);
                    added.Add((ToLive(entry), room.RegionId));
                }
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        // Entries repeated inside the batch get the same answer as their first copy, marked Duplicate.
        var first = acks.Where(a => a is not null).GroupBy(a => a!.EntryId).ToDictionary(g => g.Key, g => g.First()!);
        for (var i = 0; i < acks.Length; i++)
            acks[i] ??= first[batch[i].EntryId] is { Status: EntryAckStatus.Accepted } a ? a with { Status = EntryAckStatus.Duplicate } : first[batch[i].EntryId];

        return new IngestResult(acks!, groupId, added);
    }

    public static LiveEntry ToLive(Entry e) => new(e.TradeGroupId, e.TradeId, e.Sequence, e.Quantity, e.ArrivedAtUtc, e.Late, false,
        e.EntryId, e.RoomId, e.StationId, e.NumpadId, e.OperatorName, e.TypedAtUtc);

    /// <summary>PostgreSQL keeps microseconds; trim the last tick digit here so what we answer is exactly what is stored.</summary>
    private static DateTime Micro(DateTime t) => new(t.Ticks - t.Ticks % 10, DateTimeKind.Utc);

    private static DateTime ToUtc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Local => t.ToUniversalTime(),
        _ => DateTime.SpecifyKind(t, DateTimeKind.Utc),
    };

    private static string? Invalid(EntryInput e)
    {
        if (e.EntryId == Guid.Empty) return "The entry has no ID.";
        if (string.IsNullOrWhiteSpace(e.NumpadId) || e.NumpadId.Trim().Length > 40) return "The numpad ID is missing or too long.";
        if ((e.OperatorName ?? "").Trim().Length > 100) return "The operator name is too long.";
        if (e.Quantity is < 1 or > MaxQuantity) return $"The quantity must be between 1 and {MaxQuantity:N0}.";
        if (ToUtc(e.TypedAtUtc) < Earliest) return "The typed time is not valid.";
        return null;
    }
}
