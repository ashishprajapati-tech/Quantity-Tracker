using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using QuantityTracker.CentralClient;

namespace QuantityTracker.Central.Tests;

/// <summary>
/// A stand-in for Google's OpenID Connect service: the sign-in page (it signs in <see cref="NextEmail"/> at once), the token
/// endpoint with PKCE and refresh tokens, and ID tokens signed with its own RSA key. Accounts can be suspended.
/// </summary>
public sealed class FakeGoogle : IAsyncDisposable
{
    public const string ClientId = "qtc-desktop.apps.googleusercontent.test";
    public const string Issuer = "https://accounts.google.com";

    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, (string Email, string? Hd, string Challenge, string Redirect)> _codes = new();
    private readonly ConcurrentDictionary<string, (string Email, string? Hd)> _refresh = new();
    private readonly Func<DateTime> _now;

    public RsaSecurityKey Key { get; } = new(RSA.Create(2048)) { KeyId = "fake-google-1" };
    public string NextEmail { get; set; } = "someone@newjaisa.com";
    /// <summary>The Workspace domain claim for the next sign-in; null for a consumer (gmail) account.</summary>
    public string? NextHostedDomain { get; set; } = "newjaisa.com";
    public ConcurrentDictionary<string, bool> Suspended { get; } = new();
    /// <summary>Makes the sign-in page send back a different state (a forged answer).</summary>
    public bool TamperState { get; set; }
    public int TokenRequests;

    private FakeGoogle(WebApplication app, Func<DateTime> now)
    {
        _app = app;
        _now = now;
    }

    public static async Task<FakeGoogle> StartAsync(Func<DateTime> now)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseTestServer();
        var app = b.Build();
        var fake = new FakeGoogle(app, now);
        fake.Map(app);
        await app.StartAsync();
        return fake;
    }

    public TestServer Server => _app.GetTestServer();
    public HttpClient Http() => Server.CreateClient();

    /// <summary>What the central server uses instead of downloading Google's keys.</summary>
    public void UseOn(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<IConfigurationManager<OpenIdConnectConfiguration>>(
            new StaticConfigurationManager<OpenIdConnectConfiguration>(new OpenIdConnectConfiguration { SigningKeys = { Key } })));

    public string IdToken(string email, string? hd = "newjaisa.com", string audience = ClientId, bool verified = true, TimeSpan? lifetime = null)
    {
        var now = _now();
        var claims = new Dictionary<string, object> { ["email"] = email, ["email_verified"] = verified, ["name"] = email.Split('@')[0], ["sub"] = email };
        if (hd is not null) claims["hd"] = hd;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = audience, Claims = claims,
            IssuedAt = now, NotBefore = now, Expires = now + (lifetime ?? TimeSpan.FromHours(1)),
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.RsaSha256),
        });
    }

    /// <summary>Plays the system browser: opens Google's page (which signs in at once) and follows the redirect to the app.</summary>
    public IBrowserLauncher Browser => new FakeBrowser(this);

    private sealed class FakeBrowser(FakeGoogle google) : IBrowserLauncher
    {
        public async Task OpenAsync(Uri url, CancellationToken ct)
        {
            using var page = google.Server.CreateClient();
            var response = await page.GetAsync(url, ct);
            var back = response.Headers.Location ?? throw new InvalidOperationException("No redirect from the sign-in page");
            _ = Task.Run(async () =>
            {
                using var loopback = new HttpClient();
                await loopback.GetAsync(back, ct); // real HTTP to the app's loopback listener
            }, ct);
        }
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = Issuer,
            ["authorization_endpoint"] = "https://accounts.google.com/o/oauth2/v2/auth",
            ["token_endpoint"] = "https://oauth2.googleapis.com/token",
        }));

        app.MapGet("/o/oauth2/v2/auth", (HttpRequest r) =>
        {
            var q = r.Query;
            if (q["client_id"] != ClientId || q["code_challenge_method"] != "S256" || q["response_type"] != "code")
                return Results.BadRequest("bad request");
            var code = Guid.NewGuid().ToString("N");
            _codes[code] = (NextEmail, NextHostedDomain, q["code_challenge"]!, q["redirect_uri"]!);
            var state = TamperState ? "forged" : q["state"].ToString();
            return Results.Redirect($"{q["redirect_uri"]}?code={code}&state={HttpUtility.UrlEncode(state)}");
        });

        app.MapPost("/token", async (HttpRequest r) =>
        {
            Interlocked.Increment(ref TokenRequests);
            var f = await r.ReadFormAsync();
            if (f["client_id"] != ClientId) return Results.Json(new { error = "invalid_client" }, statusCode: 401);
            if (f["grant_type"] == "authorization_code")
            {
                if (!_codes.TryRemove(f["code"]!, out var c)) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                var challenge = GoogleOidcClient.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(f["code_verifier"].ToString())));
                if (challenge != c.Challenge || f["redirect_uri"] != c.Redirect) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                var refresh = Guid.NewGuid().ToString("N");
                _refresh[refresh] = (c.Email, c.Hd);
                return Results.Json(new { id_token = IdToken(c.Email, c.Hd), refresh_token = refresh, token_type = "Bearer" });
            }
            if (f["grant_type"] == "refresh_token")
            {
                if (!_refresh.TryGetValue(f["refresh_token"]!, out var who) || Suspended.ContainsKey(who.Email))
                    return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                return Results.Json(new { id_token = IdToken(who.Email, who.Hd), token_type = "Bearer" });
            }
            return Results.Json(new { error = "unsupported_grant_type" }, statusCode: 400);
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
