using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Services;

/// <summary>
/// Reports are grouped in local time. When a trade is chosen the report covers that trade's entries (the period is
/// ignored); otherwise the period filter applies to the submission time. Every row satisfies
/// Total = Accepted + Rejected + Pending (current status).
/// </summary>
public sealed class ReportingService(IDbContextFactory<AppDbContext> factory) : IReportingService
{
    private sealed record Row(int? OperatorId, string Operator, string? Code, int? DeviceId, string Device, string? Location, int Quantity, SubmissionStatus Status, DateTime SubmittedAtUtc, int? TradeId)
    {
        public DateOnly LocalDate => DateOnly.FromDateTime(SubmittedAtUtc.ToLocalTime());
    }

    public static (DateTime FromUtc, DateTime ToUtcExclusive) ToUtcRange(DateOnly from, DateOnly to) =>
        (from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime(),
         to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime());

    private static readonly string[] TotalColumns =
        ["Total Entries", "Total Quantity", "Accepted Quantity", "Rejected Quantity", "Pending Quantity", "Accepted Entries", "Rejected Entries", "Pending Entries"];

    public async Task<ReportResult> GenerateAsync(ReportRequest r, CancellationToken ct = default)
    {
        if (r.TradeId is null && r.To < r.From) throw new DomainValidationException("The end date is before the start date.");
        var (fromUtc, toUtc) = ToUtcRange(r.From, r.To);

        await using var db = await factory.CreateDbContextAsync(ct);
        Trade? trade = null;
        var q = db.Submissions.AsNoTracking();
        if (r.TradeId is int tradeId)
        {
            trade = await db.Trades.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tradeId, ct) ?? throw new DomainValidationException("Trade not found.");
            q = q.Where(s => s.TradeId == tradeId);
        }
        else
        {
            q = q.Where(s => s.SubmittedAtUtc >= fromUtc && s.SubmittedAtUtc < toUtc);
            if (r.WithoutTrade) q = q.Where(s => s.TradeId == null);
        }
        if (r.OperatorId is { } op) q = q.Where(s => s.OperatorId == op);
        if (r.DeviceId is { } dev) q = q.Where(s => s.DeviceId == dev);
        if (!string.IsNullOrWhiteSpace(r.Location)) q = q.Where(s => s.LocationSnapshot == r.Location);

        var rows = (await q.Select(s => new { s.OperatorId, s.OperatorNameSnapshot, s.OperatorCodeSnapshot, s.DeviceId, s.LogicalDeviceIdSnapshot, s.LocationSnapshot, s.Quantity, s.Status, s.SubmittedAtUtc, s.TradeId, s.Id })
                .OrderBy(s => s.Id).ToListAsync(ct))
            .Select(s => new Row(s.OperatorId, s.OperatorNameSnapshot, s.OperatorCodeSnapshot, s.DeviceId, s.LogicalDeviceIdSnapshot, s.LocationSnapshot, s.Quantity, s.Status, s.SubmittedAtUtc, s.TradeId))
            .ToList();

        var period = trade is not null ? $"Trade {trade.Label}"
            : (r.From == r.To ? r.From.ToString("yyyy-MM-dd") : $"{r.From:yyyy-MM-dd} to {r.To:yyyy-MM-dd}") + (r.WithoutTrade ? " (entries without trade)" : "");
        var periodColumn = trade is not null ? "Trade" : "Date";
        var notes = (trade is not null ? $"All entries of trade {trade.Label}. " : "Period filter uses submission time (local). ")
                    + "Total = Accepted + Rejected + Pending (current status).";

        static object?[] Agg(IEnumerable<Row> g)
        {
            var list = g.ToList();
            long Qty(SubmissionStatus st) => list.Where(x => x.Status == st).Sum(x => (long)x.Quantity);
            int Count(SubmissionStatus st) => list.Count(x => x.Status == st);
            return [list.Count, list.Sum(x => (long)x.Quantity), Qty(SubmissionStatus.Done), Qty(SubmissionStatus.Rejected), Qty(SubmissionStatus.Pending),
                Count(SubmissionStatus.Done), Count(SubmissionStatus.Rejected), Count(SubmissionStatus.Pending)];
        }

        static object?[] Cat(object?[] a, object?[] b) => [.. a, .. b];

        object?[] TotalRow(int leadingColumns) => [.. Enumerable.Repeat<object?>(null, leadingColumns - 1).Prepend("TOTAL"), .. Agg(rows)];

        switch (r.Type)
        {
            case ReportType.OperatorWise:
            {
                var data = rows.GroupBy(x => x.OperatorId)
                    .Select(g => Cat([g.Last().Operator, g.Last().Code, period], Agg(g)))
                    .OrderBy(x => (string?)x[0]).ToList();
                data.Add(TotalRow(3));
                return new ReportResult($"Operator-wise report ({period})", ["Operator", "Employee Code", periodColumn, .. TotalColumns], data, notes);
            }
            case ReportType.DeviceWise:
            {
                var data = rows.GroupBy(x => x.DeviceId)
                    .Select(g => Cat([g.Last().Device, string.Join(", ", g.Select(x => x.Operator).Distinct()), period], Agg(g)))
                    .OrderBy(x => (string?)x[0]).ToList();
                data.Add(TotalRow(3));
                return new ReportResult($"Device-wise report ({period})", ["Device", "Operators", periodColumn, .. TotalColumns], data, notes);
            }
            case ReportType.RoomWise:
            {
                var data = rows.GroupBy(x => x.Location ?? "(none)")
                    .Select(g => Cat([g.Key, g.Select(x => x.OperatorId).Distinct().Count(), period], Agg(g)))
                    .OrderBy(x => (string?)x[0]).ToList();
                data.Add(TotalRow(3));
                return new ReportResult($"Room-wise report ({period})", ["Room / Location", "Operators", periodColumn, .. TotalColumns], data, notes);
            }
            case ReportType.DateWise:
            {
                var data = rows.GroupBy(x => x.LocalDate).OrderBy(g => g.Key)
                    .Select(g => Cat([g.Key.ToString("yyyy-MM-dd"), g.Select(x => x.OperatorId).Distinct().Count()], Agg(g)))
                    .ToList();
                data.Add(TotalRow(2));
                return new ReportResult($"Date-wise report ({period})", ["Date", "Active Operators", .. TotalColumns], data, notes);
            }
            case ReportType.PendingVsProcessed:
            {
                var data = new List<object?[]>();
                foreach (var st in new[] { SubmissionStatus.Pending, SubmissionStatus.Done, SubmissionStatus.Rejected })
                {
                    var g = rows.Where(x => x.Status == st).ToList();
                    data.Add([SubmissionStatusText.Display(st), period, g.Count, g.Sum(x => (long)x.Quantity),
                        rows.Count == 0 ? 0m : Math.Round(100m * g.Count / rows.Count, 1)]);
                }
                data.Add(["TOTAL", period, rows.Count, rows.Sum(x => (long)x.Quantity), rows.Count == 0 ? 0m : 100m]);
                return new ReportResult($"Pending, accepted and rejected ({period})", ["Status", periodColumn, "Entries", "Quantity", "% of Entries"], data, notes);
            }
            case ReportType.TradeWise:
            {
                // Trades with entries in scope, plus (date scope) trades started in the period even without entries.
                var ids = rows.Where(x => x.TradeId != null).Select(x => x.TradeId!.Value).ToHashSet();
                var tradeQuery = db.Trades.AsNoTracking();
                List<Trade> trades = trade is not null ? [trade]
                    : (await tradeQuery.Where(t => ids.Contains(t.Id) || (t.StartedAtUtc >= fromUtc && t.StartedAtUtc < toUtc)).ToListAsync(ct))
                        .Where(_ => !r.WithoutTrade).OrderBy(t => t.StartedAtUtc ?? t.CreatedAtUtc).ThenBy(t => t.Id).ToList();
                var labels = trades.SelectMany(t => t.Fields.Select(f => f.Label)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var data = trades.Select(t =>
                {
                    var values = t.Fields;
                    object?[] head = [t.Id, t.Name, t.Status.ToString(), t.StartedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), t.ClosedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                        .. labels.Select(l => (object?)values.FirstOrDefault(v => string.Equals(v.Label, l, StringComparison.OrdinalIgnoreCase))?.Value)];
                    return Cat(head, Agg(rows.Where(x => x.TradeId == t.Id)));
                }).ToList();
                if (r.TradeId is null && !r.WithoutTrade && rows.Any(x => x.TradeId == null))
                    data.Add(Cat([null, "(entries without trade)", null, null, null, .. labels.Select(_ => (object?)null)], Agg(rows.Where(x => x.TradeId == null))));
                data.Add(TotalRow(5 + labels.Count));
                return new ReportResult($"Trade-wise report ({period})", ["Trade ID", "Trade", "Status", "Started", "Ended", .. labels, .. TotalColumns], data, notes);
            }
            default: // DailySummary
            {
                var data = rows.GroupBy(x => (x.LocalDate, x.OperatorId)).OrderBy(g => g.Key.LocalDate).ThenBy(g => g.Last().Operator)
                    .Select(g => Cat([g.Key.LocalDate.ToString("yyyy-MM-dd"), g.Last().Operator, g.Last().Code], Agg(g)))
                    .ToList();
                data.Add(TotalRow(3));
                return new ReportResult($"Daily summary ({period})", ["Date", "Operator", "Employee Code", .. TotalColumns], data, notes);
            }
        }
    }
}
