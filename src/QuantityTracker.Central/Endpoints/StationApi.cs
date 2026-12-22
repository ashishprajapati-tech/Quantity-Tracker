using QuantityTracker.Central.Live;
using QuantityTracker.Central.Security;
using QuantityTracker.Central.Services;
using QuantityTracker.Contracts;

namespace QuantityTracker.Central.Endpoints;

public static class StationApi
{
    public const string RegisterRateLimit = "station-register";

    public static void MapStationApi(this WebApplication app)
    {
        // Admin side (US03): issue a code for a room, list PCs, revoke one.
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapPost("/rooms/{id:int}/registration-codes", async (HttpContext h, StationService s, int id, CancellationToken ct) =>
            Results.Ok(await s.IssueCodeAsync(Actor.From(h), id, ct)));
        api.MapGet("/stations", (HttpContext h, StationService s, CancellationToken ct) => s.ListAsync(Actor.From(h), ct));
        api.MapPost("/stations/{id:int}/revoke", (HttpContext h, StationService s, int id, CancellationToken ct) =>
            s.RevokeAsync(Actor.From(h), id, ct));

        // Station side. Registering needs only the code; it is rate limited so codes cannot be guessed.
        app.MapPost("/station/register", (StationService s, RegisterStationRequest r, CancellationToken ct) => s.RegisterAsync(r, ct))
            .AllowAnonymous().RequireRateLimiting(RegisterRateLimit);

        // Same as the hub's SendEntries, over plain HTTPS: a fallback when WebSockets are blocked on a site's network.
        app.MapPost("/station/entries", async (HttpContext h, EntryIngest ingest, LiveBroadcaster live, List<EntryInput> entries, CancellationToken ct) =>
        {
            var result = await ingest.IngestAsync(StationCaller.From(h.User), entries, ct);
            if (result.TradeGroupId is { } g) await live.PublishEntriesAsync(g, result.Added);
            return result.Acks;
        }).RequireAuthorization();
    }
}
