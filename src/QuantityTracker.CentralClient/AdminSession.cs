using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuantityTracker.Contracts;

namespace QuantityTracker.CentralClient;

/// <summary>A problem the server explained (ProblemDetails "detail"), with its HTTP status.</summary>
public sealed class CentralApiException(HttpStatusCode status, string message, JsonElement? body = null) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public JsonElement? Body { get; } = body;

    /// <summary>The offline rooms that blocked a Submit (409 "Submit blocked"); empty for any other problem.</summary>
    public IReadOnlyList<string> BlockedRooms =>
        Body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty("blockedRooms", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
            : [];
}

/// <summary>
/// An admin's sign-in to the central server (WP03, US01). Google signs the admin in once; the session token from the
/// server lasts minutes and is renewed in the background through Google, so a suspended account or one removed in the
/// app is cut off at the next renewal (US01 AC03). After the server's 12-hour limit the admin signs in again.
/// </summary>
public sealed class AdminSession(Uri server, GoogleOidcClient google, HttpClient http, TimeProvider clock, ILogger<AdminSession>? logger = null)
    : IAsyncDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    /// <summary>Renew this long before the session token expires.</summary>
    public static readonly TimeSpan RenewAhead = TimeSpan.FromMinutes(2);

    private readonly ILogger _logger = logger ?? NullLogger<AdminSession>.Instance;
    private readonly SemaphoreSlim _renewLock = new(1, 1);
    private string? _refreshToken;
    private CancellationTokenSource? _renewal;

    public Uri Server { get; } = server;
    public SignInResponse? Current { get; private set; }
    public bool IsSignedIn => Current is not null;
    /// <summary>The PC name sent with sign-in, for the audit log.</summary>
    public string? PcName { get; init; }

    /// <summary>Raised when the session ends without the admin asking (removed, suspended, 12 hours passed). Carries the reason.</summary>
    public event Action<string>? SignedOut;
    public event Action<SignInResponse>? Renewed;

    public async Task<SignInResponse> SignInAsync(CancellationToken ct = default)
    {
        var tokens = await google.SignInAsync(ct);
        var session = await ExchangeAsync(tokens.IdToken, null, ct);
        _refreshToken = tokens.RefreshToken;
        Current = session;
        StartRenewal();
        return session;
    }

    /// <summary>Renews now: a fresh Google ID token plus the current session (keeps the original start time).</summary>
    public async Task<SignInResponse> RenewAsync(CancellationToken ct = default)
    {
        await _renewLock.WaitAsync(ct);
        try
        {
            if (Current is null) throw new InvalidOperationException("Not signed in.");
            if (_refreshToken is null) throw new SignInException("Google did not allow renewing this sign-in. Please sign in again.");
            var tokens = await google.RefreshAsync(_refreshToken, ct);
            var session = await ExchangeAsync(tokens.IdToken, Current.AccessToken, ct);
            _refreshToken = tokens.RefreshToken ?? _refreshToken;
            Current = session;
            Renewed?.Invoke(session);
            return session;
        }
        finally
        {
            _renewLock.Release();
        }
    }

    public async Task SignOutAsync()
    {
        _renewal?.Cancel();
        _renewal = null;
        Current = null;
        _refreshToken = null;
        await Task.CompletedTask;
    }

    /// <summary>The current session token (for the live hub's access token provider).</summary>
    public Task<string?> GetAccessTokenAsync() => Task.FromResult(Current?.AccessToken);

    private async Task<SignInResponse> ExchangeAsync(string idToken, string? previous, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Server, "/auth/google"))
        {
            Content = JsonContent.Create(new GoogleSignInRequest(idToken, previous), options: Json),
        };
        if (PcName is not null) request.Headers.Add("X-QTC-PC", PcName);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw await ErrorAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<SignInResponse>(Json, ct))!;
    }

    private void StartRenewal()
    {
        _renewal?.Cancel();
        var cts = _renewal = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var due = (Current?.ExpiresAtUtc ?? clock.GetUtcNow().UtcDateTime) - RenewAhead - clock.GetUtcNow().UtcDateTime;
                try { await Task.Delay(due > TimeSpan.Zero ? due : TimeSpan.FromSeconds(1), clock, cts.Token); }
                catch (OperationCanceledException) { return; }
                try
                {
                    await RenewAsync(cts.Token);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e) when (e is SignInException or CentralApiException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
                {
                    _logger.LogWarning("Signed out: {Reason}", e.Message);
                    Current = null;
                    _refreshToken = null;
                    SignedOut?.Invoke(e.Message);
                    return;
                }
                catch (Exception e)
                {
                    // Network trouble: try again shortly; the token still works until it expires.
                    _logger.LogWarning(e, "Session renewal failed; retrying");
                    try { await Task.Delay(TimeSpan.FromSeconds(15), clock, cts.Token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        });
    }

    internal static async Task<CentralApiException> ErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            var body = JsonDocument.Parse(text).RootElement.Clone();
            var detail = body.TryGetProperty("detail", out var d) ? d.GetString() : null;
            return new CentralApiException(response.StatusCode, detail ?? $"The server answered {(int)response.StatusCode}.", body);
        }
        catch (JsonException)
        {
            return new CentralApiException(response.StatusCode, $"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }
    }

    /// <summary>Adds the session token to every request (for the admin API client).</summary>
    public DelegatingHandler CreateAuthHandler(HttpMessageHandler inner) => new BearerHandler(this) { InnerHandler = inner };

    private sealed class BearerHandler(AdminSession session) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (session.Current?.AccessToken is { } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (session.PcName is not null) request.Headers.TryAddWithoutValidation("X-QTC-PC", session.PcName);
            return base.SendAsync(request, ct);
        }
    }

    public ValueTask DisposeAsync()
    {
        _renewal?.Cancel();
        _renewLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
