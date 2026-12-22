using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using QuantityTracker.Central.Domain;
using QuantityTracker.Central.Endpoints;
using QuantityTracker.Central.Services;
using QuantityTracker.CentralClient;
using QuantityTracker.Contracts;

namespace QuantityTracker.Central.Tests;

/// <summary>Stage 4, WP03: Google sign-in (US01) through the system browser with PKCE, session renewal and cut-off.</summary>
[Collection(PostgresCollection.Name)]
public class SignInTests(PostgresFixture pg)
{
    private const string Priya = "priya@newjaisa.com";

    private sealed record World(CentralHost Host, FakeGoogle Google, int India) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Google.DisposeAsync();
        }

        public AdminSession Session(string email)
        {
            Google.NextEmail = email;
            var oidc = new GoogleOidcClient(OidcSettings.Google(FakeGoogle.ClientId, null), Google.Browser, Google.Http());
            return new AdminSession(Host.Server.BaseAddress, oidc, Host.CreateClient(), Host.Clock) { PcName = "MUM-ADMIN-PC" };
        }

        public HttpClient Api(AdminSession s) => new(s.CreateAuthHandler(Host.Server.CreateHandler())) { BaseAddress = Host.Server.BaseAddress };
    }

    private async Task<World> WorldAsync(string environment = "Testing")
    {
        FakeGoogle? google = null;
        CentralHost? hostRef = null;
        google = await FakeGoogle.StartAsync(() => hostRef!.Clock.GetUtcNow().UtcDateTime);
        var host = hostRef = await CentralHost.StartAsync(pg, environment, bootstrapEmail: "boss@newjaisa.com", services: google.UseOn);
        var w = new World(host, google, 0);
        // Region admin Priya for India, added by the bootstrapped global admin after signing in with Google.
        await using var boss = w.Session("boss@newjaisa.com");
        await boss.SignInAsync();
        var api = w.Api(boss);
        var india = await api.PostAsync<RegionView>("/api/regions", new RegionInput("India", "India", "Asia/Kolkata"));
        await api.PostAsync<UserView>("/api/users", new UserInput(Priya, "Priya", Role.Region, india.Id, null));
        return w with { India = india.Id };
    }

    [Fact]
    public async Task An_admin_signs_in_with_google_and_uses_the_api_and_the_live_hub()
    {
        await using var w = await WorldAsync();
        await using var session = w.Session(Priya);
        var me = await session.SignInAsync();
        Assert.Equal((Priya, "Region", w.India), (me.Email, me.Role, me.RegionId!.Value));
        Assert.Equal(w.Host.Clock.GetUtcNow().UtcDateTime.AddMinutes(15), me.ExpiresAtUtc);

        var api = w.Api(session);
        Assert.Equal(Role.Region, (await api.GetAsync<MeView>("/api/me")).Role);
        Assert.Equal([w.India], (await api.GetAsync<List<RegionView>>("/api/regions")).Select(r => r.Id));

        var group = await api.PostAsync<TradeGroupView>("/api/trade-groups", new TradeGroupInput("India floor", TradeGroupScope.Region, w.India, null, null, null));
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(w.Host.Server.BaseAddress, LiveHubNames.Path.TrimStart('/')), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.AccessTokenProvider = session.GetAccessTokenAsync;
                o.WebSocketFactory = async (context, ct) =>
                {
                    var ws = w.Host.Server.CreateWebSocketClient();
                    var token = await session.GetAccessTokenAsync();
                    ws.ConfigureRequest = r => r.Headers.Authorization = "Bearer " + token; // what the .NET client sends
                    return await ws.ConnectAsync(context.Uri, ct);
                };
            }).Build();
        await hub.StartAsync();
        var snap = await hub.InvokeAsync<LiveSnapshot>(LiveHubNames.Watch, group.Id);
        Assert.True(snap.CanControl);

        var audit = await api.GetAsync<List<AuditView>>("/api/audit?take=500");
        var signIn = Assert.Single(audit, a => a.Action == "user.signed-in");
        Assert.Equal(("MUM-ADMIN-PC", Priya), (signIn.Pc, signIn.Actor));
    }

    [Fact]
    public async Task Accounts_outside_the_company_or_not_added_as_admins_are_refused_with_a_clear_message()
    {
        await using var w = await WorldAsync();

        w.Google.NextHostedDomain = null;
        await using var gmail = w.Session("priya.personal@gmail.com");
        var e1 = await Assert.ThrowsAsync<CentralApiException>(() => gmail.SignInAsync());
        Assert.Equal(HttpStatusCode.Forbidden, e1.Status);
        Assert.Contains("Only @newjaisa.com Google accounts", e1.Message);

        // A company-looking address from a non-Workspace account (no hd claim) is refused too.
        await using var spoof = w.Session("fake@newjaisa.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<CentralApiException>(() => spoof.SignInAsync())).Status);

        w.Google.NextHostedDomain = "newjaisa.com";
        await using var stranger = w.Session("ravi@newjaisa.com");
        var e2 = await Assert.ThrowsAsync<CentralApiException>(() => stranger.SignInAsync());
        Assert.Equal(HttpStatusCode.Forbidden, e2.Status);
        Assert.Contains("not an admin", e2.Message);
    }

    [Fact]
    public async Task Forged_or_foreign_tokens_are_refused()
    {
        await using var w = await WorldAsync();
        var anon = w.Host.CreateClient();
        // Issued for another app's client ID.
        var foreign = await anon.PostRawAsync("/auth/google", new GoogleSignInRequest(w.Google.IdToken(Priya, audience: "someone-else"), null));
        Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);
        // Expired.
        var expired = w.Google.IdToken(Priya, lifetime: TimeSpan.FromMinutes(-10));
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostRawAsync("/auth/google", new GoogleSignInRequest(expired, null))).StatusCode);
        // Signed by a different key.
        var other = await FakeGoogle.StartAsync(() => w.Host.Clock.GetUtcNow().UtcDateTime);
        await using (other)
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostRawAsync("/auth/google", new GoogleSignInRequest(other.IdToken(Priya), null))).StatusCode);
        // A made-up session token.
        anon.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task A_forged_sign_in_answer_is_rejected_by_the_app()
    {
        await using var w = await WorldAsync();
        w.Google.TamperState = true;
        await using var session = w.Session(Priya);
        var e = await Assert.ThrowsAsync<SignInException>(() => session.SignInAsync());
        Assert.Contains("did not match", e.Message);
    }

    [Fact]
    public async Task The_session_renews_through_google_and_keeps_its_start_time()
    {
        await using var w = await WorldAsync();
        await using var session = w.Session(Priya);
        var first = await session.SignInAsync();
        var renewed = new TaskCompletionSource<SignInResponse>();
        session.Renewed += r => renewed.TrySetResult(r);

        w.Host.Clock.Advance(TimeSpan.FromMinutes(13)); // 2 minutes before expiry: the app renews by itself
        var next = await renewed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(first.SessionStartedAtUtc, next.SessionStartedAtUtc);
        Assert.True(next.ExpiresAtUtc > first.ExpiresAtUtc);
        Assert.Equal(HttpStatusCode.OK, (await w.Api(session).GetAsync("/api/me")).StatusCode);

        // Renewals are not new sign-ins in the audit log.
        var audit = await w.Api(session).GetAsync<List<AuditView>>("/api/audit?take=500");
        Assert.Single(audit, a => a.Action == "user.signed-in" && a.Actor == Priya);
    }

    [Fact]
    public async Task An_admin_suspended_in_google_is_signed_out_at_the_next_renewal()
    {
        await using var w = await WorldAsync();
        await using var session = w.Session(Priya);
        await session.SignInAsync();
        var signedOut = new TaskCompletionSource<string>();
        session.SignedOut += r => signedOut.TrySetResult(r);

        w.Google.Suspended[Priya] = true;
        w.Host.Clock.Advance(TimeSpan.FromMinutes(13));
        var reason = await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("suspended", reason);
        Assert.False(session.IsSignedIn);
    }

    [Fact]
    public async Task An_admin_removed_in_the_app_is_cut_off_at_once()
    {
        await using var w = await WorldAsync();
        await using var session = w.Session(Priya);
        await session.SignInAsync();
        var api = w.Api(session);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/api/me")).StatusCode);

        await using var boss = w.Session("boss@newjaisa.com");
        await boss.SignInAsync();
        var users = await w.Api(boss).GetAsync<List<UserView>>("/api/users");
        await w.Api(boss).PutAsync<UserView>($"/api/users/{users.Single(u => u.Email == Priya).Id}/status", new StatusInput(RecordStatus.Retired));

        // Same, still unexpired token: refused on the very next request.
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync("/api/me")).StatusCode);
        var e = await Assert.ThrowsAsync<CentralApiException>(() => session.RenewAsync());
        Assert.Equal(HttpStatusCode.Forbidden, e.Status);
    }

    [Fact]
    public async Task After_twelve_hours_the_admin_signs_in_again()
    {
        await using var w = await WorldAsync();
        await using var session = w.Session(Priya);
        await session.SignInAsync();
        await session.SignOutAsync(); // stop the background renewal; renew by hand below
        await session.SignInAsync();
        for (var i = 0; i < 47; i++)
        {
            w.Host.Clock.Advance(TimeSpan.FromMinutes(15));
            await session.RenewAsync(); // up to 11.75 hours in: still fine
        }
        w.Host.Clock.Advance(TimeSpan.FromMinutes(14)); // 11h59m: the token is still valid
        await session.RenewAsync();
        w.Host.Clock.Advance(TimeSpan.FromMinutes(2)); // just past 12 hours
        var e = await Assert.ThrowsAsync<CentralApiException>(() => session.RenewAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, e.Status);
        Assert.Contains("12 hours", e.Message);
    }

    [Fact]
    public async Task Production_uses_google_sign_in_and_ignores_the_stand_in_header()
    {
        await using var w = await WorldAsync(environment: "Production");
        await using var session = w.Session(Priya);
        await session.SignInAsync();
        Assert.Equal(HttpStatusCode.OK, (await w.Api(session).GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await w.Host.As("boss@newjaisa.com").GetAsync("/api/me")).StatusCode);
    }
}
