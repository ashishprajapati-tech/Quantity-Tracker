using Microsoft.EntityFrameworkCore;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.StationSync;

namespace QuantityTracker.Infrastructure.Central;

/// <summary>
/// The outbox is the Submissions table itself: an entry typed on a station is saved with CentralState = Waiting in the
/// same transaction, so nothing typed can be lost between "saved" and "queued" (US08 AC01). Oldest first = FCFS order.
/// </summary>
public sealed class SqliteOutboxStore(IDbContextFactory<AppDbContext> factory, DbWriteQueue queue) : IOutboxStore
{
    public async Task<IReadOnlyList<EntryInput>> NextWaitingAsync(int max, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Submissions.AsNoTracking()
            .Where(s => s.CentralState == CentralSyncState.Waiting)
            .OrderBy(s => s.FcfsSequence)
            .Take(max)
            .Select(s => new EntryInput(s.SubmissionGuid, s.LogicalDeviceIdSnapshot, s.OperatorNameSnapshot, s.Quantity,
                DateTime.SpecifyKind(s.SubmittedAtUtc, DateTimeKind.Utc)))
            .ToListAsync(ct);
    }

    public Task ApplyAsync(IReadOnlyList<EntryAck> acks, CancellationToken ct) =>
        queue.EnqueueAsync(async (db, c) =>
        {
            var done = acks.Where(a => a.Status is EntryAckStatus.Accepted or EntryAckStatus.Duplicate or EntryAckStatus.Rejected)
                .GroupBy(a => a.EntryId).ToDictionary(g => g.Key, g => g.First());
            if (done.Count == 0) return;
            var ids = done.Keys.ToList();
            var rows = await db.Submissions.Where(s => ids.Contains(s.SubmissionGuid) && s.CentralState == CentralSyncState.Waiting).ToListAsync(c);
            foreach (var row in rows)
            {
                var ack = done[row.SubmissionGuid];
                if (ack.Status == EntryAckStatus.Rejected)
                {
                    row.CentralState = CentralSyncState.Rejected;
                    row.CentralError = ack.Reason is { Length: > 300 } r ? r[..300] : ack.Reason;
                }
                else
                {
                    row.CentralState = CentralSyncState.Synced;
                    row.CentralSequence = ack.Sequence;
                    row.CentralLate = ack.Late;
                }
            }
            await db.SaveChangesAsync(c);
        }, ct);

    public async Task<int> CountWaitingAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Submissions.CountAsync(s => s.CentralState == CentralSyncState.Waiting, ct);
    }
}
