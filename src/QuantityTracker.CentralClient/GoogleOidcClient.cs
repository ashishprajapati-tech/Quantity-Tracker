using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace QuantityTracker.CentralClient;

/// <summary>The desktop app's OAuth client (type "Desktop app", consent screen "Internal") from the Workspace admin.</summary>
/// <param name="ClientSecret">Google issues one to desktop clients but does not treat it as secret; kept with DPAPI anyway.</param>
public sealed record OidcSettings(string Authority, string ClientId, string? ClientSecret, string HostedDomain)
{
    public static OidcSettings Google(string clientId, string? clientSecret, string hostedDomain = "newjaisa.com") =>
        new("https://accounts.google.com", clientId, clientSecret, hostedDomain);
}

/// <summary>Opens a URL in the system browser (US01 AC04: never a window inside the app).</summary>
public interface IBrowserLauncher
{
    Task OpenAsync(Uri url, CancellationToken ct);
}

public sealed record OidcTokens(string IdToken, string? RefreshToken);

public sealed class SignInException(string message) : Exception(message);

/// <summary>
/// OpenID Connect authorization code flow with PKCE and a loopback redirect (RFC 8252): the browser shows Google's own page,
/// the app only ever sees the code it trades for tokens, never the password.
/// </summary>
public sealed class GoogleOidcClient(OidcSettings settings, IBrowserLauncher browser, HttpClient http)
{
    public static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);
    private (string Authorize, string Token)? _endpoints;

    public async Task<OidcTokens> SignInAsync(CancellationToken ct)
    {
        var (authorize, token) = await EndpointsAsync(ct);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        using var listener = new LoopbackListener();
        var redirect = listener.RedirectUri;
        var query = HttpUtility.ParseQueryString("");
        query["client_id"] = settings.ClientId;
        query["response_type"] = "code";
        query["scope"] = "openid email profile";
        query["redirect_uri"] = redirect;
        query["code_challenge"] = challenge;
        query["code_challenge_method"] = "S256";
        query["state"] = state;
        query["hd"] = settings.HostedDomain; // shows only company accounts on Google's page; the server checks again
        query["access_type"] = "offline";    // a refresh token, to renew the session without asking again
        query["prompt"] = "select_account consent";
        var url = new UriBuilder(authorize) { Query = query.ToString() }.Uri;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SignInTimeout);
        var callback = listener.WaitAsync(timeout.Token);
        await browser.OpenAsync(url, ct);
        IReadOnlyDictionary<string, string> answer;
        try { answer = await callback; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SignInException("Sign-in was not finished within 5 minutes. Please try again.");
        }

        if (answer.TryGetValue("error", out var error))
            throw new SignInException(error == "access_denied" ? "Sign-in was cancelled." : $"Google refused the sign-in: {error}.");
        if (!answer.TryGetValue("state", out var gotState) || gotState != state)
            throw new SignInException("The sign-in answer did not match this request. Please try again.");
        if (!answer.TryGetValue("code", out var code)) throw new SignInException("Google did not return a sign-in code.");

        return await TokenRequestAsync(token, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier,
        }, ct);
    }

    /// <summary>A fresh ID token without asking the admin. Fails if the account was suspended or the grant revoked.</summary>
    public async Task<OidcTokens> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var (_, token) = await EndpointsAsync(ct);
        var result = await TokenRequestAsync(token, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }, ct);
        return result with { RefreshToken = result.RefreshToken ?? refreshToken };
    }

    private async Task<OidcTokens> TokenRequestAsync(string endpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = settings.ClientId;
        if (!string.IsNullOrEmpty(settings.ClientSecret)) form["client_secret"] = settings.ClientSecret;
        using var response = await http.PostAsync(endpoint, new FormUrlEncodedContent(form), ct);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (!response.IsSuccessStatusCode)
        {
            var code = root.TryGetProperty("error", out var e) ? e.GetString() : null;
            throw new SignInException(code == "invalid_grant"
                ? "Google no longer accepts this sign-in (the account may be suspended or the access revoked). Please sign in again."
                : $"Google token request failed: {code ?? response.StatusCode.ToString()}.");
        }
        var id = root.TryGetProperty("id_token", out var t) ? t.GetString() : null;
        if (string.IsNullOrEmpty(id)) throw new SignInException("Google did not return an ID token.");
        return new OidcTokens(id, root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null);
    }

    private async Task<(string Authorize, string Token)> EndpointsAsync(CancellationToken ct)
    {
        if (_endpoints is { } e) return e;
        var json = await http.GetStringAsync($"{settings.Authority.TrimEnd('/')}/.well-known/openid-configuration", ct);
        using var doc = JsonDocument.Parse(json);
        var authorize = doc.RootElement.GetProperty("authorization_endpoint").GetString()!;
        var token = doc.RootElement.GetProperty("token_endpoint").GetString()!;
        _endpoints = (authorize, token);
        return (authorize, token);
    }

    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Waits for the one browser redirect on http://127.0.0.1:{free port}/ and answers it with a short page.</summary>
internal sealed class LoopbackListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public LoopbackListener()
    {
        _listener.Start();
        RedirectUri = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
    }

    public string RedirectUri { get; }

    public async Task<IReadOnlyDictionary<string, string>> WaitAsync(CancellationToken ct)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(ct);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(ct) ?? "";
            // Skip the headers.
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }

            var parts = requestLine.Split(' ');
            var target = parts.Length >= 2 ? parts[1] : "/";
            var q = target.IndexOf('?');
            if (q < 0)
            {
                await RespondAsync(stream, 404, "Not found", ct); // e.g. the browser asking for /favicon.ico
                continue;
            }
            var values = HttpUtility.ParseQueryString(target[(q + 1)..]);
            var answer = values.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => values[k]!);
            await RespondAsync(stream, 200, answer.ContainsKey("code")
                ? "Signed in. You can close this tab and return to Quantity Control Center."
                : "Sign-in did not finish. You can close this tab and try again in Quantity Control Center.", ct);
            return answer;
        }
    }

    private static async Task RespondAsync(Stream stream, int status, string message, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(
            $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Quantity Control Center</title></head>" +
            $"<body style=\"font-family:Segoe UI,sans-serif;padding:40px\"><h2>Quantity Control Center</h2><p>{WebUtility.HtmlEncode(message)}</p></body></html>");
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, ct);
        await stream.WriteAsync(body, ct);
    }

    public void Dispose() => _listener.Stop();
}
