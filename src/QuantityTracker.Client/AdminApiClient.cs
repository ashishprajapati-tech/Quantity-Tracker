using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using QuantityTracker.Contracts;

namespace QuantityTracker.Client;

/// <summary>An error answer from the server (or "unreachable" when there was no answer).</summary>
public sealed class ServerApiException(HttpStatusCode? status, ApiError error) : Exception(error.Message)
{
    public HttpStatusCode? Status { get; } = status;
    public ApiError Error { get; } = error;
    public bool Unauthorized => Status == HttpStatusCode.Unauthorized;
}

public sealed record HistoryQuery(DateOnly? From = null, DateOnly? To = null, int? OperatorId = null, int? RoomId = null, string? Status = null, string? Search = null, long? Before = null, int Take = 200,
    int? TradeId = null, bool NoTrade = false)
{
    public string ToQueryString()
    {
        var p = new List<string>();
        void Add(string k, object? v) { if (v is not null && !(v is string s && s.Length == 0)) p.Add($"{k}={Uri.EscapeDataString(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!)}"); }
        Add("from", From?.ToString("yyyy-MM-dd"));
        Add("to", To?.ToString("yyyy-MM-dd"));
        Add("operatorId", OperatorId);
        Add("roomId", RoomId);
        Add("status", Status);
        Add("search", Search);
        Add("before", Before);
        Add("take", Take);
        Add("tradeId", TradeId);
        if (NoTrade) Add("noTrade", "true");
        return string.Join("&", p);
    }
}

public sealed record OperatorLookup(int Id, string OperatorNumber, string Name, int? RoomId);

/// <summary>
/// Administrator client of the central server's HTTPS API. The session cookie lives only in this object's cookie container
/// (process memory); the CSRF token is sent on every state-changing call. Certificates are validated normally by the OS trust
/// store unless a pinned thumbprint is configured (for a server whose local CA is not installed on this PC).
/// </summary>
public sealed class AdminApiClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();
    private AdminSessionDto? _session;

    public Uri BaseAddress { get; }
    public AdminSessionDto? Session => _session;
    public CookieContainer Cookies => _cookies;
    /// <summary>Only for an in-process test server: creates handlers that reach it.</summary>
    internal Func<HttpMessageHandler>? TestHandlerFactory { get; }
    internal string? PinnedThumbprint { get; }

    internal bool AcceptCertificate(System.Security.Cryptography.X509Certificates.X509Certificate? cert, System.Net.Security.SslPolicyErrors errors) =>
        errors == System.Net.Security.SslPolicyErrors.None
        || (PinnedThumbprint is not null && cert is not null && string.Equals(cert.GetCertHashString(), PinnedThumbprint, StringComparison.OrdinalIgnoreCase));

    /// <param name="baseAddress">e.g. https://qt-server.local:5443/</param>
    /// <param name="pinnedCertificateThumbprint">Optional SHA-1 thumbprint to accept for this server only.</param>
    /// <param name="handler">For tests: a handler that reaches an in-process server (cookies are then handled here).</param>
    public AdminApiClient(Uri baseAddress, string? pinnedCertificateThumbprint = null, Func<HttpMessageHandler>? handler = null)
    {
        BaseAddress = baseAddress;
        HttpMessageHandler inner;
        if (handler is not null)
        {
            TestHandlerFactory = handler;
            inner = new CookieHandler(_cookies) { InnerHandler = handler() };
        }
        else
        {
            var h = new SocketsHttpHandler { CookieContainer = _cookies, UseCookies = true, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
            if (!string.IsNullOrWhiteSpace(pinnedCertificateThumbprint))
            {
                PinnedThumbprint = pinnedCertificateThumbprint.Replace(" ", "", StringComparison.Ordinal);
                h.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) => AcceptCertificate(cert, errors);
            }
            inner = h;
        }
        _http = new HttpClient(inner, disposeHandler: true) { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>Cookie header value for the SignalR connection (it does not share this HttpClient).</summary>
    public string CookieHeader => _cookies.GetCookieHeader(BaseAddress);

    // ------------------------------------------------------------------ auth
    public async Task<AdminSessionDto> LoginAsync(string userName, string password, CancellationToken ct = default)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, "api/admin/auth/login") { Content = JsonContent.Create(new AdminLoginRequest(userName, password, "Desktop")) };
        msg.Headers.Add(HeaderNames.Client, "desktop");
        _session = await SendAsync<AdminSessionDto>(msg, ct);
        return _session;
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        if (_session is null) return;
        try { await PostAsync<object>("api/admin/auth/logout", new { }, ct); }
        finally { _session = null; }
    }

    // ------------------------------------------------------------------ queue / dashboard
    public Task<QueueSnapshotDto> QueueAsync(CancellationToken ct = default) => GetAsync<QueueSnapshotDto>("api/admin/queue", ct);
    public Task<QueueSnapshotDto> ChangesAfterAsync(long after, CancellationToken ct = default) => GetAsync<QueueSnapshotDto>($"api/admin/queue/changes?after={after}", ct);
    public Task<KpiDto> KpisAsync(bool today, CancellationToken ct = default) => GetAsync<KpiDto>($"api/admin/kpis?scope={(today ? "today" : "all")}", ct);
    public Task<QueueItemDto> MarkDoneAsync(long id, CancellationToken ct = default) => PostAsync<QueueItemDto>($"api/admin/submissions/{id}/done", new { }, ct);
    public Task<PagedResult<QueueItemDto>> HistoryAsync(HistoryQuery q, CancellationToken ct = default) => GetAsync<PagedResult<QueueItemDto>>($"api/admin/submissions?{q.ToQueryString()}", ct);
    public async Task<byte[]> ExportCsvAsync(HistoryQuery q, CancellationToken ct = default)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get, $"api/admin/submissions/export.csv?{q.ToQueryString()}");
        using var res = await SendRawAsync(msg, ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }
    public Task<ProcessResultDto> ProcessAsync(ProcessSubmissionsRequest request, CancellationToken ct = default) => PostAsync<ProcessResultDto>("api/admin/submissions/process", request, ct);

    // ------------------------------------------------------------------ trades
    public Task<List<TradeDto>> TradesAsync(CancellationToken ct = default) => GetAsync<List<TradeDto>>("api/admin/trades", ct);
    public Task<TradeTotalsDto> TradeTotalsAsync(int? tradeId, CancellationToken ct = default) =>
        GetAsync<TradeTotalsDto>(tradeId is int id ? $"api/admin/trades/totals?tradeId={id}" : "api/admin/trades/totals", ct);
    public Task<List<TradeOperatorRowDto>> TradeOperatorsAsync(int? tradeId, CancellationToken ct = default) =>
        GetAsync<List<TradeOperatorRowDto>>(tradeId is int id ? $"api/admin/trades/operators?tradeId={id}" : "api/admin/trades/operators", ct);
    public Task<List<TradeFieldDto>> TradeFieldsAsync(CancellationToken ct = default) => GetAsync<List<TradeFieldDto>>("api/admin/trade-fields", ct);
    public Task<List<TradeFieldDto>> SaveTradeFieldsAsync(IReadOnlyList<TradeFieldDto> fields, CancellationToken ct = default) =>
        SendAsync<List<TradeFieldDto>>(new HttpRequestMessage(HttpMethod.Put, "api/admin/trade-fields") { Content = JsonContent.Create(fields) }, ct);
    public Task<TradeDto> CreateTradeAsync(SaveTradeRequest request, CancellationToken ct = default) => PostAsync<TradeDto>("api/admin/trades", request, ct);
    public Task<TradeDto> StartTradeAsync(int id, CancellationToken ct = default) => PostAsync<TradeDto>($"api/admin/trades/{id}/start", new { }, ct);
    public Task<TradeDto> EndTradeAsync(int id, CancellationToken ct = default) => PostAsync<TradeDto>($"api/admin/trades/{id}/end", new { }, ct);
    /// <summary>Whether the Reject buttons are enabled on this server.</summary>
    public async Task<bool> RejectEnabledAsync(CancellationToken ct = default) =>
        (await GetAsync<JsonElement>("api/admin/ui-settings", ct)).TryGetProperty("rejectEnabled", out var v) && v.ValueKind == JsonValueKind.True;

    public Task<List<OperatorLookup>> OperatorLookupAsync(CancellationToken ct = default) => GetAsync<List<OperatorLookup>>("api/admin/operators/lookup", ct);
    public Task<List<RoomDto>> RoomsAsync(CancellationToken ct = default) => GetAsync<List<RoomDto>>("api/admin/rooms", ct);

    // ------------------------------------------------------------------ administrator functions
    public Task<List<OperatorAdminDto>> OperatorsAsync(CancellationToken ct = default) => GetAsync<List<OperatorAdminDto>>("api/admin/operators", ct);
    public Task<PinIssuedDto> IssuePinAsync(int operatorId, CancellationToken ct = default) => PostAsync<PinIssuedDto>($"api/admin/operators/{operatorId}/pin", new { }, ct);
    public Task ForceLogoutAsync(int operatorId, CancellationToken ct = default) => PostAsync<JsonElement>($"api/admin/operators/{operatorId}/force-logout", new { }, ct);
    public Task UnlockAsync(int operatorId, CancellationToken ct = default) => PostAsync<JsonElement>($"api/admin/operators/{operatorId}/unlock", new { }, ct);
    public Task SetLoginEnabledAsync(int operatorId, bool enabled, CancellationToken ct = default) => PostAsync<JsonElement>($"api/admin/operators/{operatorId}/login-enabled", new SetFlagRequest(enabled), ct);
    public Task<List<SessionAdminDto>> SessionsAsync(bool activeOnly, CancellationToken ct = default) => GetAsync<List<SessionAdminDto>>($"api/admin/sessions?active={(activeOnly ? "true" : "false")}", ct);
    public Task RevokeSessionAsync(Guid id, CancellationToken ct = default) => PostAsync<JsonElement?>($"api/admin/sessions/{id}/revoke", new { }, ct);
    public Task<List<LoginAttemptDto>> LoginAttemptsAsync(bool failedOnly, CancellationToken ct = default) => GetAsync<List<LoginAttemptDto>>($"api/admin/login-attempts?failedOnly={(failedOnly ? "true" : "false")}", ct);

    public Task<JsonElement> MetricsAsync(CancellationToken ct = default) => GetAsync<JsonElement>("api/admin/metrics", ct);
    public Task ResetMetricsAsync(CancellationToken ct = default) => PostAsync<JsonElement?>("api/admin/metrics/reset", new { }, ct);

    public async Task<HealthDto?> HealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var res = await _http.GetAsync("health/ready", ct);
            return await res.Content.ReadFromJsonAsync<HealthDto>(Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ plumbing
    private Task<T> GetAsync<T>(string url, CancellationToken ct) => SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, url), ct);

    private Task<T> PostAsync<T>(string url, object body, CancellationToken ct) =>
        SendAsync<T>(new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) }, ct);

    private async Task<T> SendAsync<T>(HttpRequestMessage msg, CancellationToken ct)
    {
        using var res = await SendRawAsync(msg, ct);
        if (res.StatusCode == HttpStatusCode.NoContent || res.Content.Headers.ContentLength == 0) return default!;
        return (await res.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage msg, CancellationToken ct)
    {
        using (msg)
        {
            if (_session is not null && msg.Method != HttpMethod.Get) msg.Headers.Add(HeaderNames.Csrf, _session.CsrfToken);
            HttpResponseMessage res;
            try
            {
                res = await _http.SendAsync(msg, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new ServerApiException(null, new ApiError("unreachable", $"Server not reachable: {ex.Message}", true));
            }
            if (res.IsSuccessStatusCode) return res;
            ApiError? error = null;
            try { error = await res.Content.ReadFromJsonAsync<ApiError>(Json, ct); } catch (JsonException) { } catch (NotSupportedException) { }
            res.Dispose();
            if (res.StatusCode == HttpStatusCode.Unauthorized) _session = null;
            throw new ServerApiException(res.StatusCode, error ?? new ApiError(((int)res.StatusCode).ToString(), $"The server answered {(int)res.StatusCode} {res.ReasonPhrase}."));
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Applies a cookie container on top of a handler that does not manage cookies (in-process test server).</summary>
    private sealed class CookieHandler(CookieContainer cookies) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = cookies.GetCookieHeader(request.RequestUri!);
            if (header.Length > 0) request.Headers.Add("Cookie", header);
            var res = await base.SendAsync(request, ct);
            if (res.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var v in values) cookies.SetCookies(request.RequestUri!, v);
            return res;
        }
    }
}
