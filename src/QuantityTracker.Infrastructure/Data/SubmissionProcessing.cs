using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Infrastructure.Data;

/// <summary>
/// Accept (Done) / Reject of Pending entries, shared by the desktop repository and the central server. Runs inside the
/// caller's write transaction. Only Pending rows change (a second click, or another administrator who was faster, changes
/// nothing). The FCFS sequence and the quantity are never changed. Every changed row gets a SubmissionAuditEvent; the
/// AuditLog gets one row per call.
/// </summary>
public static class SubmissionProcessing
{
    public static async Task<IReadOnlyList<Submission>> ApplyAsync(AppDbContext db, IQueryable<Submission> candidates, SubmissionStatus status,
        string user, string actor, DateTime now, CancellationToken ct)
    {
        if (status == SubmissionStatus.Pending) throw new ArgumentException("Entries can only be accepted or rejected.", nameof(status));
        var rows = await candidates.Where(s => s.Status == SubmissionStatus.Pending).OrderBy(s => s.FcfsSequence).ToListAsync(ct);
        if (rows.Count == 0) return rows;

        var auditType = status == SubmissionStatus.Done ? SubmissionAuditTypes.Processed : SubmissionAuditTypes.RejectedByAdmin;
        foreach (var s in rows)
        {
            s.Status = status;
            s.ProcessedAtUtc = now;
            s.ProcessedBy = user;
            db.SubmissionAuditEvents.Add(new SubmissionAuditEvent
            {
                SubmissionId = s.Id, FcfsSequence = s.FcfsSequence, RequestId = s.SubmissionGuid, EventType = auditType, AtUtc = now,
                Actor = actor, Details = $"qty {s.Quantity}{(s.TradeId is int t ? $", trade {t}" : "")}",
            });
        }

        var action = status == SubmissionStatus.Done ? "SubmissionAccepted" : "SubmissionRejected";
        var details = rows.Count == 1
            ? $"#{rows[0].FcfsSequence} {rows[0].OperatorCodeSnapshot ?? rows[0].LogicalDeviceIdSnapshot} {rows[0].OperatorNameSnapshot} qty {rows[0].Quantity}"
            : $"{rows.Count} entries, qty {rows.Sum(r => (long)r.Quantity)}, sequences {rows[0].FcfsSequence}–{rows[^1].FcfsSequence}";
        db.AuditLog.Add(new AuditEntry
        {
            TimestampUtc = now, User = user, Action = rows.Count == 1 ? action : action + "Bulk", EntityType = "Submission",
            EntityId = rows.Count == 1 ? rows[0].Id.ToString() : null, Details = details,
        });
        await db.SaveChangesAsync(ct);
        return rows;
    }

    /// <summary>Pending entries of one trade (null = without trade) up to and including a sequence number.</summary>
    public static IQueryable<Submission> OfTrade(AppDbContext db, int? tradeId, long upToSequence) =>
        tradeId is int t
            ? db.Submissions.Where(s => s.TradeId == t && s.FcfsSequence <= upToSequence)
            : db.Submissions.Where(s => s.TradeId == null && s.FcfsSequence <= upToSequence);

    public const int MaxIdsPerCall = 10_000;
}
