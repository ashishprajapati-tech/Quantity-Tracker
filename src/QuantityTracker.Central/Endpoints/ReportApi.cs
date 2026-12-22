using System.Text;
using QuantityTracker.Central.Security;
using QuantityTracker.Central.Services;

namespace QuantityTracker.Central.Endpoints;

/// <summary>Scoped reports and CSV (WP09, US09), and the one-time import of a PC's earlier entries.</summary>
public static class ReportApi
{
    public static void MapReportApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/reports").RequireAuthorization();

        api.MapGet("/entries", (HttpContext h, ReportService s, int? tradeGroupId, long? tradeId, int? roomId, DateTime? from, DateTime? to, bool? imported,
                CancellationToken ct) =>
            s.EntriesAsync(Actor.From(h), Query(tradeGroupId, tradeId, roomId, from, to, imported), ct));

        api.MapGet("/entries.csv", async (HttpContext h, ReportService s, int? tradeGroupId, long? tradeId, int? roomId, DateTime? from, DateTime? to,
            bool? imported, string? zone, CancellationToken ct) =>
        {
            var z = string.IsNullOrWhiteSpace(zone) ? "UTC" : zone.Trim();
            ReportService.FindZone(z); // a wrong zone is a 400 before any work
            var rows = await s.EntriesAsync(Actor.From(h), Query(tradeGroupId, tradeId, roomId, from, to, imported), ct);
            var name = $"qtc-entries-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv";
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(ReportService.Csv(rows, z))).ToArray(), "text/csv; charset=utf-8", name);
        });

        api.MapGet("/trades", async (HttpContext h, ReportService s, SetupService setup, int? tradeGroupId, CancellationToken ct) =>
        {
            var actor = Actor.From(h);
            var visible = (await setup.ListTradeGroupsAsync(actor, ct)).Select(g => g.Id).ToList();
            return await s.TradesAsync(actor, visible, tradeGroupId, ct);
        });

        app.MapPost("/station/import", (HttpContext h, ReportService s, List<ImportInput> batch, CancellationToken ct) =>
            s.ImportAsync(StationCaller.From(h.User), batch, ct)).RequireAuthorization();
    }

    private static ReportQuery Query(int? group, long? trade, int? room, DateTime? from, DateTime? to, bool? imported) =>
        new(group, trade, room, Utc(from), Utc(to), imported ?? false);

    private static DateTime? Utc(DateTime? t) => t is { } v ? (v.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : v.ToUniversalTime()) : null;
}
