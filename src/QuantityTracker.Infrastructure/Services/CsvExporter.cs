using System.Globalization;
using System.Text;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;

namespace QuantityTracker.Infrastructure.Services;

public sealed class CsvExporter
{
    /// <summary>UTF-8 with BOM (opens correctly in Excel). Cells that could be read as formulas are prefixed with an apostrophe.</summary>
    public async Task<string> WriteAsync(string path, IReadOnlyList<string> columns, IEnumerable<object?[]> rows, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, Render(columns, rows), new UTF8Encoding(true), ct);
        return path;
    }

    /// <summary>CSV text (no BOM) with the same escaping and formula-injection guard as the file exports.</summary>
    public static string Render(IReadOnlyList<string> columns, IEnumerable<object?[]> rows)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(",", columns.Select(Escape))).Append("\r\n");
        foreach (var row in rows) sb.Append(string.Join(",", row.Select(c => Escape(Format(c))))).Append("\r\n");
        return sb.ToString();
    }

    public Task<string> WriteReportAsync(string directory, ReportRequest request, ReportResult report, bool simulation, CancellationToken ct = default)
    {
        var scope = $"{request.From:yyyyMMdd}-{request.To:yyyyMMdd}";
        var name = $"{(simulation ? "SIMULATION_" : "")}{request.Type}_{scope}_{DateTime.Now:yyyyMMdd-HHmmss}.csv";
        return WriteAsync(Path.Combine(directory, name), report.Columns, report.Rows, ct);
    }

    /// <param name="tradeNames">Trade id → name, for the Trade column.</param>
    public Task<string> WriteSubmissionsAsync(string directory, IEnumerable<Submission> submissions, bool simulation, IReadOnlyDictionary<int, string>? tradeNames = null, CancellationToken ct = default)
    {
        string[] cols = ["Serial No", "Operator", "Employee Code", "Room / Location", "Device ID", "Hub / Port", "Quantity", "Date", "Time", "Status", "Accepted At", "Accepted By", "USB Location Path", "Source", "Submission GUID", "Trade ID", "Trade"];
        var rows = submissions.Select(s =>
        {
            var local = s.SubmittedAtUtc.ToLocalTime();
            return new object?[]
            {
                s.Id, s.OperatorNameSnapshot, s.OperatorCodeSnapshot, s.LocationSnapshot, s.LogicalDeviceIdSnapshot, s.HubPortSnapshot, s.Quantity,
                local.ToString("yyyy-MM-dd"), local.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture), SubmissionStatusText.Display(s.Status),
                s.ProcessedAtUtc is { } p ? LocalPrecise(p) : null, s.ProcessedBy, s.UsbLocationSnapshot, s.Source, s.SubmissionGuid,
                s.TradeId, s.TradeId is int t ? tradeNames?.GetValueOrDefault(t) : null,
            };
        });
        var name = $"{(simulation ? "SIMULATION_" : "")}History_{DateTime.Now:yyyyMMdd-HHmmss}.csv";
        return WriteAsync(Path.Combine(directory, name), cols, rows, ct);
    }

    /// <summary>One row per trade, every time to the microsecond.</summary>
    public Task<string> WriteTradesAsync(string directory, IEnumerable<TradeSummary> trades, bool simulation, CancellationToken ct = default)
    {
        string[] cols = ["Trade ID", "Trade", "Status", "Opened At", "Submitted At", "Submitted By", "Entries", "Quantity"];
        var rows = trades.Select(t => new object?[]
        {
            t.Trade.Id, t.Trade.Name, t.Trade.Status == TradeStatus.Open ? "Open" : "Submitted",
            LocalPrecise(t.Trade.OpenedAtUtc), t.Trade.SubmittedAtUtc is { } s ? LocalPrecise(s) : null, t.Trade.SubmittedBy,
            t.Totals.Entries, t.Totals.Quantity,
        });
        var name = $"{(simulation ? "SIMULATION_" : "")}Trades_{DateTime.Now:yyyyMMdd-HHmmss}.csv";
        return WriteAsync(Path.Combine(directory, name), cols, rows, ct);
    }

    /// <summary>Date and time format of record times: to the microsecond (6 decimal places of the second).</summary>
    public const string PreciseFormat = "yyyy-MM-dd HH:mm:ss.ffffff";

    /// <summary>A stored UTC time as local time, to the microsecond.</summary>
    public static string LocalPrecise(DateTime utc) => utc.ToLocalTime().ToString(PreciseFormat, CultureInfo.InvariantCulture);

    private static string Format(object? v) => v switch
    {
        null => "",
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    internal static string Escape(string s)
    {
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0]) && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
