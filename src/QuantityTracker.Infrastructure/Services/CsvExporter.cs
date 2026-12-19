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
        var name = $"{(simulation ? "SIMULATION_" : "")}{request.Type}_{request.From:yyyyMMdd}-{request.To:yyyyMMdd}_{DateTime.Now:yyyyMMdd-HHmmss}.csv";
        return WriteAsync(Path.Combine(directory, name), report.Columns, report.Rows, ct);
    }

    public Task<string> WriteSubmissionsAsync(string directory, IEnumerable<Submission> submissions, bool simulation, CancellationToken ct = default)
    {
        string[] cols = ["Serial No", "Operator", "Employee Code", "Room / Location", "Device ID", "Hub / Port", "Quantity", "Date", "Time", "Status", "Processed At", "Processed By", "USB Location Path", "Source", "Submission GUID"];
        var rows = submissions.Select(s =>
        {
            var local = s.SubmittedAtUtc.ToLocalTime();
            return new object?[]
            {
                s.Id, s.OperatorNameSnapshot, s.OperatorCodeSnapshot, s.LocationSnapshot, s.LogicalDeviceIdSnapshot, s.HubPortSnapshot, s.Quantity,
                local.ToString("yyyy-MM-dd"), local.ToString("HH:mm:ss"), s.Status == SubmissionStatus.Done ? "Done" : "Pending",
                s.ProcessedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), s.ProcessedBy, s.UsbLocationSnapshot, s.Source, s.SubmissionGuid,
            };
        });
        var name = $"{(simulation ? "SIMULATION_" : "")}History_{DateTime.Now:yyyyMMdd-HHmmss}.csv";
        return WriteAsync(Path.Combine(directory, name), cols, rows, ct);
    }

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
