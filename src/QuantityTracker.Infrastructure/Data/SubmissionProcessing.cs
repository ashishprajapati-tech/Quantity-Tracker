using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Infrastructure.Data;

/// <summary>
/// Accepts the Pending entries of a trade when it is submitted. Runs inside the caller's write transaction. Only Pending
/// rows change. The FCFS sequence and the quantity are never changed. Every changed row gets a SubmissionAuditEvent.
/// </summary>
public static class SubmissionProcessing
{
    public static async Task<IReadOnlyList<Submission>> AcceptTradeAsync(AppDbContext db, int tradeId, string user, DateTime now, CancellationToken ct)
    {
        var rows = await db.Submissions.Where(s => s.TradeId == tradeId && s.Status == SubmissionStatus.Pending)
            .OrderBy(s => s.FcfsSequence).ToListAsync(ct);
        foreach (var s in rows)
        {
            s.Status = SubmissionStatus.Done;
            s.ProcessedAtUtc = now;
            s.ProcessedBy = user;
            db.SubmissionAuditEvents.Add(new SubmissionAuditEvent
            {
                SubmissionId = s.Id, FcfsSequence = s.FcfsSequence, RequestId = s.SubmissionGuid, EventType = SubmissionAuditTypes.Processed, AtUtc = now,
                Actor = "desktop:" + user, Details = $"qty {s.Quantity}, trade {tradeId}",
            });
        }
        await db.SaveChangesAsync(ct);
        return rows;
    }
}
