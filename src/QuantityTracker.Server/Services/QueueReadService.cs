using Microsoft.EntityFrameworkCore;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Infrastructure.Services;

namespace QuantityTracker.Server.Services;

public sealed record HistoryFilter
{
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public int? OperatorId { get; init; }
    public int? RoomId { get; init; }
    public string? Status { get; init; }
    public string? Search { get; init; }
    /// <summary>Keyset cursor: return sequences strictly below this (newest first).</summary>
    public long? BeforeSequence { get; init; }
    public int Take { get; init; } = 200;
    public int? TradeId { get; init; }
    /// <summary>Only entries recorded before trades existed. Ignored when <see cref="TradeId"/> is set.</summary>
    public bool WithoutTrade { get; init; }
}

/// <summary>Read side. Runs on its own connections (WAL readers never block the writer).</summary>
public sealed class QueueReadService(IDbContextFactory<AppDbContext> factory, IClock clock, OperatorSessionService sessions)
{
    public const int MaxPendingSnapshot = 10_000;

    /// <summary>
    /// Pending items in ascending FCFS order plus the high-water mark. The counter is read FIRST and items are limited to
    /// sequences ≤ it: every such number was committed together with the counter update, so the snapshot is consistent.
    /// </summary>
    public async Task<QueueSnapshotDto> PendingSnapshotAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var last = await FcfsSequenceAllocator.GetLastAsync(db, ct);
        var rows = await db.Submissions.AsNoTracking()
            .Where(s => s.Status == SubmissionStatus.Pending && s.FcfsSequence <= last)
            .OrderBy(s => s.FcfsSequence).Take(MaxPendingSnapshot).ToListAsync(ct);
        return new QueueSnapshotDto(last, rows.Select(SubmissionCoordinator.ToItem).ToList(), clock.UtcNow);
    }

    /// <summary>Every submission (any status) with sequence in (after, last]: what a dashboard missed.</summary>
    public async Task<QueueSnapshotDto> ChangesAfterAsync(long after, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var last = await FcfsSequenceAllocator.GetLastAsync(db, ct);
        var rows = await db.Submissions.AsNoTracking()
            .Where(s => s.FcfsSequence > after && s.FcfsSequence <= last)
            .OrderBy(s => s.FcfsSequence).Take(MaxPendingSnapshot).ToListAsync(ct);
        // If more than the cap is missing, report the last sequence actually included so the client asks again.
        var reported = rows.Count == MaxPendingSnapshot ? rows[^1].FcfsSequence : last;
        return new QueueSnapshotDto(reported, rows.Select(SubmissionCoordinator.ToItem).ToList(), clock.UtcNow);
    }

    public async Task<QueueItemDto?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var s = await db.Submissions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return s is null ? null : SubmissionCoordinator.ToItem(s);
    }

    public async Task<PagedResult<QueueItemDto>> HistoryAsync(HistoryFilter f, CancellationToken ct = default)
    {
        var take = Math.Clamp(f.Take, 1, 5000);
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = Apply(db.Submissions.AsNoTracking(), f);
        if (f.BeforeSequence is { } before) q = q.Where(s => s.FcfsSequence < before);
        var rows = await q.OrderByDescending(s => s.FcfsSequence).Take(take + 1).ToListAsync(ct);
        long? next = rows.Count > take ? rows[take - 1].FcfsSequence : null;
        return new PagedResult<QueueItemDto>(rows.Take(take).Select(SubmissionCoordinator.ToItem).ToList(), next);
    }

    /// <summary>CSV export of the filtered history in ascending FCFS order (no row limit).</summary>
    public async Task<string> ExportCsvAsync(HistoryFilter f, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await Apply(db.Submissions.AsNoTracking(), f).OrderBy(s => s.FcfsSequence).ToListAsync(ct);
        var trades = await db.Trades.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        string[] cols = ["FCFS Sequence", "Operator ID", "Operator Name", "Room", "Quantity", "Submission Date", "Submission Time", "Status", "Accepted / Rejected At", "Accepted / Rejected By", "Source", "Request ID", "Trade ID", "Trade"];
        return CsvExporter.Render(cols, rows.Select(s =>
        {
            var local = (s.SourceType == SubmissionSourceType.Web ? s.CreatedAtUtc : s.SubmittedAtUtc).ToLocalTime();
            return new object?[]
            {
                s.FcfsSequence, s.OperatorCodeSnapshot, s.OperatorNameSnapshot, s.LocationSnapshot, s.Quantity,
                local.ToString("yyyy-MM-dd"), local.ToString("HH:mm:ss"), SubmissionStatusText.Display(s.Status),
                s.ProcessedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), s.ProcessedBy, s.SourceType.ToString(), s.SubmissionGuid,
                s.TradeId, s.TradeId is int t ? trades.GetValueOrDefault(t) : null,
            };
        }));
    }

    private static IQueryable<Submission> Apply(IQueryable<Submission> q, HistoryFilter f)
    {
        if (f.From is { } from)
        {
            var fromUtc = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
            q = q.Where(s => s.SubmittedAtUtc >= fromUtc);
        }
        if (f.To is { } to)
        {
            var toUtc = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
            q = q.Where(s => s.SubmittedAtUtc < toUtc);
        }
        if (f.OperatorId is { } op) q = q.Where(s => s.OperatorId == op);
        if (f.RoomId is { } room) q = q.Where(s => s.RoomId == room);
        if (SubmissionStatusText.Parse(f.Status) is { } status) q = q.Where(s => s.Status == status);
        if (f.TradeId is { } trade) q = q.Where(s => s.TradeId == trade);
        else if (f.WithoutTrade) q = q.Where(s => s.TradeId == null);
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            var term = f.Search.Trim();
            if (term.Length > 100) term = term[..100];
            var pattern = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            if (long.TryParse(term, out var number))
                q = q.Where(s => s.FcfsSequence == number || s.Quantity == number
                                 || (s.OperatorCodeSnapshot != null && EF.Functions.Like(s.OperatorCodeSnapshot, pattern, "\\"))
                                 || EF.Functions.Like(s.OperatorNameSnapshot, pattern, "\\"));
            else
                q = q.Where(s => EF.Functions.Like(s.OperatorNameSnapshot, pattern, "\\")
                                 || (s.OperatorCodeSnapshot != null && EF.Functions.Like(s.OperatorCodeSnapshot, pattern, "\\"))
                                 || (s.LocationSnapshot != null && EF.Functions.Like(s.LocationSnapshot, pattern, "\\")));
        }
        return q;
    }

    public async Task<KpiDto> KpisAsync(bool today, CancellationToken ct = default)
    {
        var (fromUtc, toUtc) = TodayUtc();
        await using var db = await factory.CreateDbContextAsync(ct);
        var last = await FcfsSequenceAllocator.GetLastAsync(db, ct);
        var pending = await db.Submissions.Where(s => s.Status == SubmissionStatus.Pending)
            .GroupBy(_ => 1).Select(g => new { Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity) }).FirstOrDefaultAsync(ct);
        var range = db.Submissions.AsQueryable();
        if (today) range = range.Where(s => s.SubmittedAtUtc >= fromUtc && s.SubmittedAtUtc < toUtc);
        var groups = await range.GroupBy(s => s.Status)
            .Select(g => new { Status = g.Key, Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity) }).ToListAsync(ct);
        var done = groups.FirstOrDefault(g => g.Status == SubmissionStatus.Done);
        var registered = await db.Operators.CountAsync(o => o.IsActive, ct);
        var active = await sessions.CountActiveAsync(ct);
        return new KpiDto(today ? "today" : "all", active, registered, pending?.Count ?? 0, pending?.Qty ?? 0,
            groups.Sum(g => g.Count), groups.Sum(g => g.Qty), done?.Count ?? 0, done?.Qty ?? 0, last, clock.UtcNow);
    }

    public async Task<OperatorSummaryDto> OperatorSummaryAsync(int operatorId, CancellationToken ct = default)
    {
        var (fromUtc, toUtc) = TodayUtc();
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = db.Submissions.Where(s => s.OperatorId == operatorId && s.SubmittedAtUtc >= fromUtc && s.SubmittedAtUtc < toUtc);
        var agg = await today.GroupBy(_ => 1).Select(g => new { Count = g.Count(), Qty = g.Sum(x => (long)x.Quantity) }).FirstOrDefaultAsync(ct);
        var recent = await db.Submissions.AsNoTracking().Where(s => s.OperatorId == operatorId)
            .OrderByDescending(s => s.FcfsSequence).Take(10).ToListAsync(ct);
        return new OperatorSummaryDto(agg?.Count ?? 0, agg?.Qty ?? 0, recent.Select(s => SubmissionCoordinator.Receipt(s, false)).ToList(), clock.UtcNow);
    }

    /// <summary>Lookup by request ID, restricted to the asking operator (another operator's request is reported as not found).</summary>
    public async Task<SubmissionReceiptDto?> FindForOperatorAsync(int operatorId, Guid requestId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var s = await db.Submissions.AsNoTracking().FirstOrDefaultAsync(x => x.SubmissionGuid == requestId && x.OperatorId == operatorId, ct);
        return s is null ? null : SubmissionCoordinator.Receipt(s, duplicate: true);
    }

    private (DateTime From, DateTime To) TodayUtc()
    {
        var localToday = clock.UtcNow.ToLocalTime().Date;
        return (DateTime.SpecifyKind(localToday, DateTimeKind.Local).ToUniversalTime(), DateTime.SpecifyKind(localToday.AddDays(1), DateTimeKind.Local).ToUniversalTime());
    }
}
