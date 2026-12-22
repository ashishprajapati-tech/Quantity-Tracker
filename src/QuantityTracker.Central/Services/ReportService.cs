using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using QuantityTracker.Central.Data;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Security;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Central.Services;

/// <summary>Filters for the entries report. Dates are UTC; <c>ToUtc</c> is exclusive.</summary>
public sealed record ReportQuery(int? TradeGroupId = null, long? TradeId = null, int? RoomId = null, DateTime? FromUtc = null, DateTime? ToUtc = null,
    bool IncludeImported = false);

/// <summary>
/// Scoped reports (WP09, US09): every row comes from a room the viewer may see, so a CSV never carries another region's
/// rooms, stations, numpads or operators. Also takes the one-time import of entries a PC recorded before it joined.
/// </summary>
public sealed class ReportService(CentralDbContext db, AuditService audit, TimeProvider clock)
{
    public const int MaxRows = 100_000;
    public const int MaxImportBatch = 1000;

    private IQueryable<Room> VisibleRooms(Actor a) => a.Role switch
    {
        Role.Global => db.Rooms.AsNoTracking(),
        Role.Region => db.Rooms.AsNoTracking().Where(r => r.RegionId == a.RegionId),
        _ => db.Rooms.AsNoTracking().Where(r => r.Id == a.RoomId),
    };

    public async Task<IReadOnlyList<ReportRow>> EntriesAsync(Actor a, ReportQuery q, CancellationToken ct = default)
    {
        if (q.FromUtc is { } f && q.ToUtc is { } t && t <= f) throw new DomainValidationException("The end of the period must be after its start.");
        var rooms = VisibleRooms(a);
        if (q.RoomId is { } roomId) rooms = rooms.Where(r => r.Id == roomId);

        var live = from e in db.Entries.AsNoTracking()
                   join r in rooms on e.RoomId equals r.Id
                   join rg in db.Regions.AsNoTracking() on r.RegionId equals rg.Id
                   join tr in db.Trades.AsNoTracking() on e.TradeId equals tr.Id
                   join g in db.TradeGroups.AsNoTracking() on e.TradeGroupId equals g.Id
                   join s in db.Stations.AsNoTracking() on e.StationId equals s.Id
                   select new { e, Room = r.Name, Region = rg.Name, Trade = tr.Name, TradeStatus = tr.Status, Group = g.Name, Pc = s.PcName };
        if (q.TradeGroupId is { } gid) live = live.Where(x => x.e.TradeGroupId == gid);
        if (q.TradeId is { } tid) live = live.Where(x => x.e.TradeId == tid);
        if (q.FromUtc is { } from) live = live.Where(x => x.e.ArrivedAtUtc >= from);
        if (q.ToUtc is { } to) live = live.Where(x => x.e.ArrivedAtUtc < to);

        var rows = (await live.OrderBy(x => x.e.TradeGroupId).ThenBy(x => x.e.Sequence).Take(MaxRows + 1).ToListAsync(ct))
            .Select(x => new ReportRow("Live", x.e.Sequence, x.Group, x.Trade, x.Region, x.Room, x.Pc, x.e.NumpadId, x.e.OperatorName, x.e.Quantity,
                x.e.TypedAtUtc, x.e.ArrivedAtUtc, x.e.Late, x.TradeStatus == TradeStatus.Open ? "Pending" : "Accepted"))
            .ToList();

        // Imported entries belong to no trade group of the server, so a group or trade filter leaves them out.
        if (q.IncludeImported && q.TradeGroupId is null && q.TradeId is null)
        {
            var imported = from i in db.ImportedEntries.AsNoTracking()
                           join r in rooms on i.RoomId equals r.Id
                           join rg in db.Regions.AsNoTracking() on r.RegionId equals rg.Id
                           select new { i, Room = r.Name, Region = rg.Name };
            if (q.FromUtc is { } from2) imported = imported.Where(x => x.i.TypedAtUtc >= from2);
            if (q.ToUtc is { } to2) imported = imported.Where(x => x.i.TypedAtUtc < to2);
            rows.AddRange((await imported.OrderBy(x => x.i.RoomId).ThenBy(x => x.i.LocalSequence).Take(MaxRows + 1).ToListAsync(ct))
                .Select(x => new ReportRow("Imported", null, null, x.i.TradeName, x.Region, x.Room, x.i.PcName, x.i.NumpadId, x.i.OperatorName,
                    x.i.Quantity, x.i.TypedAtUtc, null, false, x.i.Status)));
        }

        if (rows.Count > MaxRows) throw new DomainValidationException($"More than {MaxRows:N0} rows. Narrow the period or pick a trade group.");
        return rows;
    }

    /// <summary>Trades of the groups the viewer sees, newest first, with the quantity of the viewer's rooms in each.</summary>
    public async Task<IReadOnlyList<TradeReportRow>> TradesAsync(Actor a, IReadOnlyCollection<int> visibleGroupIds, int? tradeGroupId, CancellationToken ct = default)
    {
        var groupIds = tradeGroupId is { } only ? visibleGroupIds.Where(g => g == only).ToList() : visibleGroupIds.ToList();
        var roomIds = await VisibleRooms(a).Select(r => r.Id).ToListAsync(ct);
        var trades = await (from t in db.Trades.AsNoTracking()
                            join g in db.TradeGroups.AsNoTracking() on t.TradeGroupId equals g.Id
                            where groupIds.Contains(t.TradeGroupId)
                            orderby t.OpenedAtUtc descending, t.Id descending
                            select new { t, Group = g.Name }).Take(2000).ToListAsync(ct);
        var tradeIds = trades.Select(x => x.t.Id).ToList();
        var totals = await db.Entries.AsNoTracking()
            .Where(e => tradeIds.Contains(e.TradeId) && roomIds.Contains(e.RoomId))
            .GroupBy(e => e.TradeId)
            .Select(g => new { g.Key, Count = g.Count(), Quantity = g.Sum(e => (long)e.Quantity) })
            .ToDictionaryAsync(x => x.Key, ct);
        return trades.Select(x =>
        {
            var tot = totals.GetValueOrDefault(x.t.Id);
            return new TradeReportRow(x.t.Id, x.t.TradeGroupId, x.Group, x.t.Name, x.t.Status == TradeStatus.Open ? "Open" : "Submitted",
                x.t.OpenedAtUtc, x.t.SubmittedAtUtc, x.t.SubmittedBy, x.t.OverrideReason, tot?.Count ?? 0, tot?.Quantity ?? 0);
        }).ToList();
    }

    /// <summary>CSV of <paramref name="rows"/> with times in <paramref name="zone"/> (IANA) and in UTC, to the microsecond.</summary>
    public static string Csv(IEnumerable<ReportRow> rows, string zone)
    {
        var tz = FindZone(zone);
        var sb = new StringBuilder();
        sb.AppendLine($"Source,Sequence,Trade group,Trade,Region,Room,Station PC,Numpad,Operator,Quantity,Typed ({zone}),Arrived ({zone}),Late,Status,Typed (UTC),Arrived (UTC)");
        foreach (var r in rows)
        {
            sb.AppendJoin(',',
                Cell(r.Source), r.Sequence?.ToString(CultureInfo.InvariantCulture) ?? "", Cell(r.TradeGroup), Cell(r.Trade), Cell(r.Region), Cell(r.Room),
                Cell(r.StationPc), Cell(r.NumpadId), Cell(r.OperatorName), r.Quantity.ToString(CultureInfo.InvariantCulture),
                Time(TimeZoneInfo.ConvertTimeFromUtc(r.TypedAtUtc, tz)), r.ArrivedAtUtc is { } arr ? Time(TimeZoneInfo.ConvertTimeFromUtc(arr, tz)) : "",
                r.Late ? "Late" : "", Cell(r.Status), Time(r.TypedAtUtc), r.ArrivedAtUtc is { } arr2 ? Time(arr2) : "");
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    public static TimeZoneInfo FindZone(string zone)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(zone);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new DomainValidationException($"Unknown time zone '{zone}'. Use a name such as Asia/Kolkata or UTC.");
        }
    }

    private static string Time(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

    /// <summary>Quotes when needed, and stops a spreadsheet from reading a typed name as a formula.</summary>
    private static string Cell(string? value)
    {
        var v = value ?? "";
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    }

    /// <summary>One batch of a PC's earlier entries. Entries the server already has are skipped, so a broken import is just run again.</summary>
    public async Task<ImportResult> ImportAsync(StationCaller caller, IReadOnlyList<ImportInput> batch, CancellationToken ct = default)
    {
        if (batch.Count == 0) return new ImportResult(0, 0);
        if (batch.Count > MaxImportBatch) throw new DomainValidationException($"Send at most {MaxImportBatch} entries at a time.");
        foreach (var i in batch)
        {
            if (i.Quantity is < 1 or > 1_000_000) throw new DomainValidationException($"Entry {i.SubmissionGuid}: the quantity must be 1 to 1,000,000.");
            if (i.Status is not ("Pending" or "Accepted" or "Rejected")) throw new DomainValidationException($"Entry {i.SubmissionGuid}: unknown status '{i.Status}'.");
        }
        var station = await db.Stations.AsNoTracking().SingleAsync(s => s.Id == caller.StationId, ct);
        var room = await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == caller.RoomId, ct);
        var unique = batch.DistinctBy(i => i.SubmissionGuid).ToList();
        var ids = unique.Select(i => i.SubmissionGuid).ToList();

        for (var attempt = 0; ; attempt++)
        {
            var have = await db.ImportedEntries.Where(x => ids.Contains(x.SubmissionGuid)).Select(x => x.SubmissionGuid).ToListAsync(ct);
            var now = clock.GetUtcNow().UtcDateTime;
            var add = unique.Where(i => !have.Contains(i.SubmissionGuid)).Select(i => new ImportedEntry
            {
                SubmissionGuid = i.SubmissionGuid,
                RoomId = caller.RoomId,
                StationId = caller.StationId,
                PcName = station.PcName,
                LocalSequence = i.LocalSequence,
                TradeName = Trim(i.TradeName, TradeNames.MaxNameLength),
                NumpadId = Trim(i.NumpadId, 40) ?? "",
                OperatorName = Trim(i.OperatorName, 100) ?? "",
                Quantity = i.Quantity,
                TypedAtUtc = DateTime.SpecifyKind(i.TypedAtUtc, DateTimeKind.Utc),
                Status = i.Status,
                ImportedAtUtc = now,
            }).ToList();
            if (add.Count == 0) return new ImportResult(0, batch.Count);
            db.ImportedEntries.AddRange(add);
            audit.Add($"station:{caller.StationId}", station.PcName, "import.batch", $"room:{caller.RoomId}", null,
                new { added = add.Count, alreadyHad = batch.Count - add.Count }, room.RegionId);
            try
            {
                await db.SaveChangesAsync(ct);
                return new ImportResult(add.Count, batch.Count - add.Count);
            }
            catch (DbUpdateException e) when (attempt == 0 && e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                db.ChangeTracker.Clear(); // the same batch arrived twice at once: read again and add only what is still missing
            }
        }
    }

    private static string? Trim(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
