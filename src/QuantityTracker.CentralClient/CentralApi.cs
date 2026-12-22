using System.Net.Http.Json;
using QuantityTracker.Contracts;

namespace QuantityTracker.CentralClient;

/// <summary>
/// The central server's admin API (WP08): set-up of regions, rooms, trade groups, admins and station PCs, Submit and the
/// audit log. The server decides what each admin may see and do; this client only carries the calls.
/// </summary>
public sealed class CentralApi(HttpClient http)
{
    /// <summary>An API client that signs every call with <paramref name="session"/>.</summary>
    public static CentralApi For(AdminSession session, HttpMessageHandler? inner = null) =>
        new(new HttpClient(session.CreateAuthHandler(inner ?? new SocketsHttpHandler())) { BaseAddress = session.Server });

    public Task<MeView> MeAsync(CancellationToken ct = default) => GetAsync<MeView>("api/me", ct);

    public Task<List<RegionView>> RegionsAsync(CancellationToken ct = default) => GetAsync<List<RegionView>>("api/regions", ct);
    public Task<RegionView> CreateRegionAsync(RegionInput input, CancellationToken ct = default) => SendAsync<RegionView>(HttpMethod.Post, "api/regions", input, ct);
    public Task<RegionView> RenameRegionAsync(int id, string name, CancellationToken ct = default) =>
        SendAsync<RegionView>(HttpMethod.Put, $"api/regions/{id}/name", new RenameInput(name), ct);
    public Task<RegionView> SetRegionStatusAsync(int id, RecordStatus status, CancellationToken ct = default) =>
        SendAsync<RegionView>(HttpMethod.Put, $"api/regions/{id}/status", new StatusInput(status), ct);

    public Task<List<RoomView>> RoomsAsync(CancellationToken ct = default) => GetAsync<List<RoomView>>("api/rooms", ct);
    public Task<RoomView> CreateRoomAsync(RoomInput input, CancellationToken ct = default) => SendAsync<RoomView>(HttpMethod.Post, "api/rooms", input, ct);
    public Task<RoomView> RenameRoomAsync(int id, string name, CancellationToken ct = default) =>
        SendAsync<RoomView>(HttpMethod.Put, $"api/rooms/{id}/name", new RenameInput(name), ct);
    public Task<RoomView> SetRoomStatusAsync(int id, RecordStatus status, CancellationToken ct = default) =>
        SendAsync<RoomView>(HttpMethod.Put, $"api/rooms/{id}/status", new StatusInput(status), ct);
    /// <summary>Puts a room in a trade group. If the room is busy in another group's open trade it moves when that trade is submitted.</summary>
    public Task<AssignResult> AssignRoomAsync(int roomId, int tradeGroupId, CancellationToken ct = default) =>
        SendAsync<AssignResult>(HttpMethod.Put, $"api/rooms/{roomId}/trade-group", new AssignRoomInput(tradeGroupId), ct);

    public Task<List<TradeGroupView>> TradeGroupsAsync(CancellationToken ct = default) => GetAsync<List<TradeGroupView>>("api/trade-groups", ct);
    public Task<TradeGroupView> CreateTradeGroupAsync(TradeGroupInput input, CancellationToken ct = default) =>
        SendAsync<TradeGroupView>(HttpMethod.Post, "api/trade-groups", input, ct);

    /// <summary>
    /// Submits the open trade <paramref name="tradeId"/> of a group. When rooms are offline the server refuses with 409 and
    /// <see cref="CentralApiException.BlockedRooms"/> names them; only the global admin may then submit with a reason.
    /// </summary>
    public Task<TradeChanged> SubmitAsync(int tradeGroupId, long tradeId, string? overrideReason = null, CancellationToken ct = default) =>
        SendAsync<TradeChanged>(HttpMethod.Post, $"api/trade-groups/{tradeGroupId}/submit", new SubmitInput(tradeId, overrideReason), ct);

    public Task<List<UserView>> UsersAsync(CancellationToken ct = default) => GetAsync<List<UserView>>("api/users", ct);
    public Task<UserView> CreateUserAsync(UserInput input, CancellationToken ct = default) => SendAsync<UserView>(HttpMethod.Post, "api/users", input, ct);
    public Task<UserView> SetUserStatusAsync(int id, RecordStatus status, CancellationToken ct = default) =>
        SendAsync<UserView>(HttpMethod.Put, $"api/users/{id}/status", new StatusInput(status), ct);

    public Task<List<StationView>> StationsAsync(CancellationToken ct = default) => GetAsync<List<StationView>>("api/stations", ct);
    public Task<RegistrationCodeView> IssueRegistrationCodeAsync(int roomId, CancellationToken ct = default) =>
        SendAsync<RegistrationCodeView>(HttpMethod.Post, $"api/rooms/{roomId}/registration-codes", new { }, ct);
    public Task<StationView> RevokeStationAsync(int id, CancellationToken ct = default) =>
        SendAsync<StationView>(HttpMethod.Post, $"api/stations/{id}/revoke", new { }, ct);

    /// <summary>Newest first; pass the smallest id seen as <paramref name="before"/> for the next page.</summary>
    public Task<List<AuditView>> AuditAsync(long? before = null, int take = 100, CancellationToken ct = default) =>
        GetAsync<List<AuditView>>($"api/audit?take={take}{(before is { } b ? $"&before={b}" : "")}", ct);

    // ---------- reports (WP09) ----------

    /// <summary>Entries of the viewer's rooms only. Times are UTC; <paramref name="toUtc"/> is exclusive.</summary>
    public Task<List<ReportRow>> ReportEntriesAsync(int? tradeGroupId = null, long? tradeId = null, int? roomId = null, DateTime? fromUtc = null,
        DateTime? toUtc = null, bool includeImported = false, CancellationToken ct = default) =>
        GetAsync<List<ReportRow>>("api/reports/entries" + ReportQuery(tradeGroupId, tradeId, roomId, fromUtc, toUtc, includeImported, null), ct);

    /// <summary>The same rows as CSV, with times in <paramref name="zone"/> (IANA, e.g. Asia/Kolkata) and in UTC.</summary>
    public async Task<byte[]> ReportCsvAsync(string zone, int? tradeGroupId = null, long? tradeId = null, int? roomId = null, DateTime? fromUtc = null,
        DateTime? toUtc = null, bool includeImported = false, CancellationToken ct = default)
    {
        using var response = await http.GetAsync("api/reports/entries.csv" + ReportQuery(tradeGroupId, tradeId, roomId, fromUtc, toUtc, includeImported, zone), ct);
        if (!response.IsSuccessStatusCode) throw await AdminSession.ErrorAsync(response, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public Task<List<TradeReportRow>> ReportTradesAsync(int? tradeGroupId = null, CancellationToken ct = default) =>
        GetAsync<List<TradeReportRow>>("api/reports/trades" + (tradeGroupId is { } g ? $"?tradeGroupId={g}" : ""), ct);

    private static string ReportQuery(int? group, long? trade, int? room, DateTime? from, DateTime? to, bool imported, string? zone)
    {
        var q = new List<string>();
        if (group is { } g) q.Add($"tradeGroupId={g}");
        if (trade is { } t) q.Add($"tradeId={t}");
        if (room is { } r) q.Add($"roomId={r}");
        if (from is { } f) q.Add("from=" + Uri.EscapeDataString(f.ToUniversalTime().ToString("O")));
        if (to is { } u) q.Add("to=" + Uri.EscapeDataString(u.ToUniversalTime().ToString("O")));
        if (imported) q.Add("imported=true");
        if (zone is not null) q.Add("zone=" + Uri.EscapeDataString(zone));
        return q.Count == 0 ? "" : "?" + string.Join('&', q);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(path, ct);
        if (!response.IsSuccessStatusCode) throw await AdminSession.ErrorAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<T>(AdminSession.Json, ct))!;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, body.GetType(), options: AdminSession.Json) };
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw await AdminSession.ErrorAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<T>(AdminSession.Json, ct))!;
    }
}
