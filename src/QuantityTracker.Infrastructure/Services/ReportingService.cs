using Microsoft.EntityFrameworkCore;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;

namespace QuantityTracker.Infrastructure.Services;

/// <summary>
/// Reports are grouped in local time. The period filter applies to the submission time; "processed" means the
/// submission's current status is Done, so Submitted = Processed + Pending for every row.
/// </summary>
public sealed class ReportingService(IDbContextFactory<AppDbContext> factory) : IReportingService
{
    private sealed record Row(int? OperatorId, string Operator, string? Code, int? DeviceId, string Device, string? Location, int Quantity, SubmissionStatus Status, DateTime SubmittedAtUtc)
    {
        public DateOnly LocalDate => DateOnly.FromDateTime(SubmittedAtUtc.ToLocalTime());
    }

    public static (DateTime FromUtc, DateTime ToUtcExclusive) ToUtcRange(DateOnly from, DateOnly to) =>
        (from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime(),
         to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime());

    public async Task<ReportResult> GenerateAsync(ReportRequest r, CancellationToken ct = default)
    {
        if (r.To < r.From) throw new DomainValidationException("The end date is before the start date.");
        var (fromUtc, toUtc) = ToUtcRange(r.From, r.To);

        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.Submissions.AsNoTracking().Where(s => s.SubmittedAtUtc >= fromUtc && s.SubmittedAtUtc < toUtc);
        if (r.OperatorId is { } op) q = q.Where(s => s.OperatorId == op);
        if (r.DeviceId is { } dev) q = q.Where(s => s.DeviceId == dev);
        if (!string.IsNullOrWhiteSpace(r.Location)) q = q.Where(s => s.LocationSnapshot == r.Location);

        var rows = (await q.Select(s => new { s.OperatorId, s.OperatorNameSnapshot, s.OperatorCodeSnapshot, s.DeviceId, s.LogicalDeviceIdSnapshot, s.LocationSnapshot, s.Quantity, s.Status, s.SubmittedAtUtc, s.Id })
                .OrderBy(s => s.Id).ToListAsync(ct))
            .Select(s => new Row(s.OperatorId, s.OperatorNameSnapshot, s.OperatorCodeSnapshot, s.DeviceId, s.LogicalDeviceIdSnapshot, s.LocationSnapshot, s.Quantity, s.Status, s.SubmittedAtUtc))
            .ToList();

        var period = r.From == r.To ? r.From.ToString("yyyy-MM-dd") : $"{r.From:yyyy-MM-dd} to {r.To:yyyy-MM-dd}";
        string[] totals = ["Total Entries", "Total Quantity", "Processed Quantity", "Pending Quantity", "Processed Entries", "Pending Entries"];
        const string notes = "Period filter uses submission time (local). Processed = current status Done; Total = Processed + Pending.";

        static object?[] Agg(IEnumerable<Row> g)
        {
            var list = g.ToList();
            var done = list.Where(x => x.Status == SubmissionStatus.Done).ToList();
            var pending = list.Where(x => x.Status == SubmissionStatus.Pending).ToList();
            return [list.Count, list.Sum(x => (long)x.Quantity), done.Sum(x => (long)x.Quantity), pending.Sum(x => (long)x.Quantity), done.Count, pending.Count];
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
                return new ReportResult($"Operator-wise report ({period})", ["Operator", "Employee Code", "Date", .. totals], data, notes);
            }
            case ReportType.DeviceWise:
            {
                var data = rows.GroupBy(x => x.DeviceId)
                    .Select(g => Cat([g.Last().Device, string.Join(", ", g.Select(x => x.Operator).Distinct()), period], Agg(g)))
                    .OrderBy(x => (string?)x[0]).ToList();
                data.Add(TotalRow(3));
                return new ReportResult($"Device-wise report ({period})", ["Device", "Operators", "Date", .. totals], data, notes);
            }
            case ReportType.RoomWise:
            {
                var data = rows.GroupBy(x => x.Location ?? "(none)")
                    .Select(g => Cat([g.Key, g.Select(x => x.OperatorId).Distinct().Count(), period], Agg(g)))
                    .OrderBy(x => (string?)x[0]).ToList();
                data.Add(TotalRow(3));
                return new ReportResult($"Room-wise report ({period})", ["Room / Location", "Operators", "Date", .. totals], data, notes);
            }
            case ReportType.DateWise:
            {
                var data = rows.GroupBy(x => x.LocalDate).OrderBy(g => g.Key)
                    .Select(g => Cat([g.Key.ToString("yyyy-MM-dd"), g.Select(x => x.OperatorId).Distinct().Count()], Agg(g)))
                    .ToList();
                data.Add(TotalRow(2));
                return new ReportResult($"Date-wise report ({period})", ["Date", "Active Operators", .. totals], data, notes);
            }
            case ReportType.PendingVsProcessed:
            {
                var data = new List<object?[]>();
                foreach (var st in new[] { SubmissionStatus.Pending, SubmissionStatus.Done })
                {
                    var g = rows.Where(x => x.Status == st).ToList();
                    data.Add([st == SubmissionStatus.Done ? "Processed (Done)" : "Pending", period, g.Count, g.Sum(x => (long)x.Quantity),
                        rows.Count == 0 ? 0m : Math.Round(100m * g.Count / rows.Count, 1)]);
                }
                data.Add(["TOTAL", period, rows.Count, rows.Sum(x => (long)x.Quantity), rows.Count == 0 ? 0m : 100m]);
                return new ReportResult($"Pending vs processed ({period})", ["Status", "Date", "Entries", "Quantity", "% of Entries"], data, notes);
            }
            default: // DailySummary
            {
                var data = rows.GroupBy(x => (x.LocalDate, x.OperatorId)).OrderBy(g => g.Key.LocalDate).ThenBy(g => g.Last().Operator)
                    .Select(g => Cat([g.Key.LocalDate.ToString("yyyy-MM-dd"), g.Last().Operator, g.Last().Code], Agg(g)))
                    .ToList();
                data.Add(TotalRow(3));
                return new ReportResult($"Daily summary ({period})", ["Date", "Operator", "Employee Code", .. totals], data, notes);
            }
        }
    }
}

