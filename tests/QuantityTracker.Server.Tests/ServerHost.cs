using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Tests;

public sealed class FakeClock : IClock
{
    private long _ticks = DateTime.UtcNow.Ticks;
    public DateTime UtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

public sealed record SeededOperator(int Id, string Number, string Pin, string RoomCode, int RoomId, string Name);

/// <summary>
/// The real server (same Program, services, middleware and SQLite file database) hosted in-process.
/// Each instance has its own data folder; <see cref="RestartAsync"/> reopens the same folder.
/// </summary>
public sealed class ServerHost : WebApplicationFactory<Program>
{
    public const string AdminPassword = "correct horse battery";

    public string DataDir { get; }
    public FakeClock Clock { get; }
    private readonly IInterceptor[] _interceptors;
    private readonly Dictionary<string, string?> _settings;
    private readonly bool _ownsDataDir;
    private bool _stopped;

    public ServerHost(string? dataDir = null, FakeClock? clock = null, IInterceptor[]? interceptors = null, Dictionary<string, string?>? settings = null)
    {
        _ownsDataDir = dataDir is null;
        DataDir = dataDir ?? Path.Combine(Path.GetTempPath(), "qt-server-test-" + Guid.NewGuid().ToString("N"));
        Clock = clock ?? new FakeClock();
        _interceptors = interceptors ?? [];
        _settings = settings ?? [];
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("QuantityTracker:DataDirectory", DataDir);
        builder.UseSetting("QuantityTracker:HashIterations", "1000");
        builder.UseSetting("QuantityTracker:LoginAttemptsPerMinutePerIp", "100000");
        builder.UseSetting("QuantityTracker:BackupIntervalHours", "0");
        builder.UseSetting("QuantityTracker:SessionSweepSeconds", "3600");
        foreach (var (k, v) in _settings) builder.UseSetting(k, v);
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<IClock>();
            s.AddSingleton<IClock>(Clock);
            foreach (var i in _interceptors) s.AddSingleton(i);
        });
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>A separate "device": its own cookie jar (session cookie + device cookie).</summary>
    public HttpClient NewBrowser() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = true,
        AllowAutoRedirect = false,
    });

    /// <summary>Stops this host gracefully and starts a new one on the same data folder (same database).</summary>
    public async Task<ServerHost> RestartAsync(IInterceptor[]? interceptors = null, Dictionary<string, string?>? settings = null)
    {
        _ = Services;
        await StopAsync();
        var next = new ServerHost(DataDir, Clock, interceptors, settings ?? _settings);
        _ = next.Services;
        return next;
    }

    private async Task StopAsync()
    {
        if (_stopped) return;
        _stopped = true;
        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    public override async ValueTask DisposeAsync()
    {
        await StopAsync();
        if (!_ownsDataDir) return;
        for (var i = 0; i < 10; i++)
        {
            try
            {
                if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(200);
            }
        }
    }

    // ------------------------------------------------------------------ seeding through the real admin services

    /// <summary>Seeds rooms and operators with PINs; by default also creates and starts a trade, since entries are refused without one.</summary>
    public async Task<IReadOnlyList<SeededOperator>> SeedAsync(int operators, int rooms = 2, bool startTrade = true)
    {
        if (startTrade) await StartTradeAsync();
        var admin = Get<AdminService>();
        var roomDtos = new List<RoomDto>();
        for (var r = 1; r <= rooms; r++) roomDtos.Add(await admin.SaveRoomAsync(null, new SaveRoomRequest($"R{r}", $"Room {r}", true), "seed"));
        var result = new List<SeededOperator>();
        for (var n = 1; n <= operators; n++)
        {
            var room = roomDtos[(n - 1) % rooms];
            var op = await admin.CreateOperatorAsync(new SaveOperatorRequest(n.ToString("000"), $"Operator {n:000}", room.Id), "seed");
            var pin = await admin.IssuePinAsync(op.Id, "seed");
            result.Add(new SeededOperator(op.Id, op.OperatorNumber, pin.Pin, room.Code, room.Id, op.Name));
        }
        return result;
    }

    /// <summary>Creates and starts a trade unless one is already running; returns the running trade.</summary>
    public async Task<Trade> StartTradeAsync(string name = "Test trade")
    {
        var trades = Get<ITradeService>();
        if (await trades.GetRunningAsync() is { } running) return running;
        var t = await trades.CreateAsync(new TradeInput(name, new Dictionary<string, string?>()), "seed");
        return await trades.StartAsync(t.Id, "seed");
    }

    public async Task<AdminClient> AdminAsync(string role = AdminRoles.Administrator)
    {
        var user = "admin" + Guid.NewGuid().ToString("N")[..6];
        await Get<AdminAuthService>().CreateAsync(user, user, role, AdminPassword, "seed");
        // Cookies handled explicitly so the same cookie can be handed to the SignalR client.
        var http = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false, AllowAutoRedirect = false });
        var res = await http.PostWithClientHeaderAsync("/api/admin/auth/login", new AdminLoginRequest(user, AdminPassword, "Web"));
        res.EnsureSuccessStatusCode();
        var session = (await res.Content.ReadFromJsonAsync<AdminSessionDto>())!;
        var cookie = res.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith("__Host-qt_admin="));
        http.DefaultRequestHeaders.Add("Cookie", cookie);
        http.DefaultRequestHeaders.Add(HeaderNames.Csrf, session.CsrfToken);
        return new AdminClient(http, session, cookie);
    }

    public async Task<OperatorClient> LoginAsync(SeededOperator op, HttpClient? browser = null)
    {
        var (res, client) = await TryLoginAsync(op, browser);
        if (client is null) throw new InvalidOperationException($"Login failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return client;
    }

    public async Task<(HttpResponseMessage Response, OperatorClient? Client)> TryLoginAsync(SeededOperator op, HttpClient? browser = null, string? pin = null, string? room = null)
    {
        var http = browser ?? NewBrowser();
        var res = await http.PostWithClientHeaderAsync("/api/auth/login", new OperatorLoginRequest(room ?? op.RoomCode, op.Number, pin ?? op.Pin));
        if (!res.IsSuccessStatusCode) return (res, null);
        var session = (await res.Content.ReadFromJsonAsync<OperatorSessionDto>())!;
        return (res, new OperatorClient(http, session));
    }

    public async Task<List<Submission>> AllSubmissionsAsync()
    {
        await using var db = Get<AppDbContextFactory>().CreateDbContext();
        return await db.Submissions.AsNoTracking().OrderBy(s => s.FcfsSequence).ToListAsync();
    }

    public async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        await using var db = Get<AppDbContextFactory>().CreateDbContext();
        return await query(db);
    }

    /// <summary>A dashboard client connected to the real hub (in-memory transport, admin cookie).</summary>
    public async Task<HubConnection> ConnectDashboardAsync(AdminClient admin)
    {
        var conn = new HubConnectionBuilder()
            .WithUrl(new Uri(new Uri("https://localhost"), HubEvents.HubPath), o =>
            {
                o.HttpMessageHandlerFactory = _ => Server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                o.Headers["Cookie"] = admin.Cookie;
            })
            .Build();
        await conn.StartAsync();
        return conn;
    }
}

public static class HttpExtensions
{
    public static async Task<HttpResponseMessage> PostWithClientHeaderAsync<T>(this HttpClient http, string url, T body)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        msg.Headers.Add(HeaderNames.Client, "test");
        return await http.SendAsync(msg);
    }

    public static async Task<ApiError> ErrorAsync(this HttpResponseMessage res) => (await res.Content.ReadFromJsonAsync<ApiError>())!;
}

public sealed class OperatorClient(HttpClient http, OperatorSessionDto session)
{
    public HttpClient Http { get; } = http;
    public OperatorSessionDto Session { get; } = session;

    public Task<HttpResponseMessage> SubmitRawAsync(Guid requestId, string? quantity, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/submissions", new SubmitQuantityRequest(requestId, quantity), ct);

    public async Task<SubmissionReceiptDto> SubmitAsync(int quantity, Guid? requestId = null)
    {
        var res = await SubmitRawAsync(requestId ?? Guid.NewGuid(), quantity.ToString());
        if (res.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException($"Submit failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return (await res.Content.ReadFromJsonAsync<SubmissionReceiptDto>())!;
    }

    public async Task<HttpResponseMessage> SendAsync<T>(HttpMethod method, string url, T? body, CancellationToken ct = default)
    {
        using var msg = new HttpRequestMessage(method, url);
        if (body is not null) msg.Content = JsonContent.Create(body);
        msg.Headers.Add(HeaderNames.Csrf, Session.CsrfToken);
        return await Http.SendAsync(msg, ct);
    }

    public Task<HttpResponseMessage> HeartbeatAsync() => SendAsync<object>(HttpMethod.Post, "/api/session/heartbeat", new { });
    public Task<HttpResponseMessage> LogoutAsync() => SendAsync<object>(HttpMethod.Post, "/api/auth/logout", new { });
    public Task<HttpResponseMessage> GetSessionAsync() => Http.GetAsync("/api/session");
}

public sealed class AdminClient(HttpClient http, AdminSessionDto session, string cookie)
{
    public HttpClient Http { get; } = http;
    public AdminSessionDto Session { get; } = session;
    public string Cookie { get; } = cookie;

    public async Task<T> GetAsync<T>(string url)
    {
        var res = await Http.GetAsync(url);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"GET {url}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return (await res.Content.ReadFromJsonAsync<T>())!;
    }

    public Task<HttpResponseMessage> PostAsync<T>(string url, T body) => Http.PostAsJsonAsync(url, body);
    public Task<HttpResponseMessage> PutAsync<T>(string url, T body) => Http.PutAsJsonAsync(url, body);
}
