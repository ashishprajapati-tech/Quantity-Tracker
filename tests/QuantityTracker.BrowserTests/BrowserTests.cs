using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using QuantityTracker.Contracts;
using QuantityTracker.Server.Tests;

namespace QuantityTracker.BrowserTests;

/// <summary>One real server process (simulation mode, HTTPS) and one real Edge browser for the whole class.</summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    public RealServerProcess Server { get; private set; } = null!;
    public IPlaywright Playwright { get; private set; } = null!;
    public IBrowser Browser { get; private set; } = null!;
    private string _dataDir = "";

    public async Task InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "qt-browser-" + Guid.NewGuid().ToString("N"));
        Server = new RealServerProcess(_dataDir);
        await Server.StartAsync();
        await Server.StartTradeAsync();
        Playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        var headed = Environment.GetEnvironmentVariable("QT_HEADED") == "1";
        Browser = await Playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = "msedge", Headless = !headed });
    }

    public async Task<(IBrowserContext Context, IPage Page, List<string> Console)> NewPageAsync()
    {
        var context = await Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = Server.BaseUri.ToString(), IgnoreHTTPSErrors = true, ViewportSize = new ViewportSize { Width = 1280, Height = 900 } });
        var page = await context.NewPageAsync();
        var console = new List<string>();
        page.Console += (_, m) => { if (m.Type is "error" or "warning") lock (console) console.Add(m.Text); };
        page.PageError += (_, e) => { lock (console) console.Add("PAGE ERROR: " + e); };
        return (context, page, console);
    }

    public async Task DisposeAsync()
    {
        await Browser.DisposeAsync();
        Playwright.Dispose();
        await Server.DisposeAsync();
        try { Directory.Delete(_dataDir, true); } catch { /* best effort */ }
    }
}

/// <summary>Simulation seed: operator n is in room R((n-1)%3+1), number n padded to 3 digits, PIN "9" + n padded to 5 digits.</summary>
internal static class Sim
{
    public static string Room(int n) => $"R{(n - 1) % 3 + 1}";
    public static string Number(int n) => n.ToString("000");
    public static string Pin(int n) => "9" + n.ToString("00000");
}

/// <summary>The API seen by a non-browser client (used to observe what the server actually stored).</summary>
internal sealed class ApiClient(HttpClient http)
{
    public HttpClient Http => http;
    private string _cookie = "", _csrf = "";

    public static async Task<ApiClient> AdminAsync(RealServerProcess server)
    {
        var c = new ApiClient(server.Client());
        var msg = new HttpRequestMessage(HttpMethod.Post, "/api/admin/auth/login") { Content = JsonContent.Create(new AdminLoginRequest("admin", "simulation-admin", "Test")) };
        msg.Headers.Add(HeaderNames.Client, "test");
        var res = await c.Http.SendAsync(msg);
        res.EnsureSuccessStatusCode();
        c._csrf = (await res.Content.ReadFromJsonAsync<AdminSessionDto>())!.CsrfToken;
        c._cookie = res.Headers.GetValues("Set-Cookie").Select(x => x.Split(';')[0]).Single(x => x.StartsWith("__Host-qt_admin="));
        return c;
    }

    public static async Task<ApiClient> OperatorAsync(RealServerProcess server, int n)
    {
        var c = new ApiClient(server.Client());
        var msg = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new OperatorLoginRequest(Sim.Room(n), Sim.Number(n), Sim.Pin(n))) };
        msg.Headers.Add(HeaderNames.Client, "test");
        var res = await c.Http.SendAsync(msg);
        res.EnsureSuccessStatusCode();
        c._csrf = (await res.Content.ReadFromJsonAsync<OperatorSessionDto>())!.CsrfToken;
        c._cookie = res.Headers.GetValues("Set-Cookie").Select(x => x.Split(';')[0]).Single(x => x.StartsWith("__Host-qt_op="));
        return c;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null)
    {
        var msg = new HttpRequestMessage(method, url);
        if (body is not null) msg.Content = JsonContent.Create(body);
        msg.Headers.Add("Cookie", _cookie);
        msg.Headers.Add(HeaderNames.Csrf, _csrf);
        return await http.SendAsync(msg);
    }

    public async Task<T> GetAsync<T>(string url)
    {
        var res = await SendAsync(HttpMethod.Get, url);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<T>())!;
    }

    public async Task<SubmissionReceiptDto> SubmitAsync(int qty)
    {
        var res = await SendAsync(HttpMethod.Post, "/api/submissions", new SubmitQuantityRequest(Guid.NewGuid(), qty.ToString()));
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<SubmissionReceiptDto>())!;
    }

    public async Task<List<QueueItemDto>> SubmissionsOfAsync(string operatorNumber)
    {
        var ops = await GetAsync<List<LookupDto>>("/api/admin/operators/lookup");
        var id = ops.Single(o => o.OperatorNumber == operatorNumber).Id;
        var page = await GetAsync<PagedResult<QueueItemDto>>($"/api/admin/submissions?operatorId={id}&take=500");
        return page.Items.OrderBy(i => i.Sequence).ToList();
    }

    public sealed record LookupDto(int Id, string OperatorNumber, string Name, int? RoomId);
}

public class OperatorPageTests(BrowserFixture fx) : IClassFixture<BrowserFixture>
{
    private static readonly Regex Confirmed = new(@"Confirmed\s+#(\d+)");

    private static async Task LoginAsync(IPage page, int n)
    {
        await page.GotoAsync("/");
        await page.Locator("#login-room").FillAsync(Sim.Room(n));
        await page.Locator("#login-number").FillAsync(Sim.Number(n));
        await page.Locator("#login-pin").FillAsync(Sim.Pin(n));
        await page.Locator("#login-pin").PressAsync("Enter");
        await Assertions.Expect(page.Locator("#entry-view")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#qty")).ToBeFocusedAsync();
    }

    private static async Task<long> WaitConfirmedAsync(IPage page, int qty, int timeoutMs = 10000)
    {
        var status = page.Locator("#status");
        await Assertions.Expect(status).ToHaveAttributeAsync("data-state", "confirmed", new() { Timeout = timeoutMs });
        await Assertions.Expect(status).ToContainTextAsync($"quantity {qty}", new() { Timeout = timeoutMs });
        return long.Parse(Confirmed.Match(await status.InnerTextAsync()).Groups[1].Value);
    }

    private static void AssertNoCspOrScriptErrors(List<string> console)
    {
        lock (console)
        {
            Assert.DoesNotContain(console, m => m.Contains("Content Security Policy", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(console, m => m.StartsWith("PAGE ERROR", StringComparison.Ordinal));
        }
    }

    // Scenario 18 (browser half): Enter and NumpadEnter, a held key, identical quantities, no page reload
    [Fact]
    public async Task Enter_and_NumpadEnter_each_submit_exactly_once_and_the_field_is_cleared_and_refocused()
    {
        var (context, page, console) = await fx.NewPageAsync();
        await using var _ = context;
        await LoginAsync(page, 1);
        await page.EvaluateAsync("() => { window.__noReload = 42; }");
        var qty = page.Locator("#qty");

        await qty.PressSequentiallyAsync("25");
        await page.Keyboard.PressAsync("NumpadEnter");
        var s1 = await WaitConfirmedAsync(page, 25);
        await Assertions.Expect(qty).ToHaveValueAsync("");
        await Assertions.Expect(qty).ToBeFocusedAsync();

        await page.Keyboard.TypeAsync("25"); // focus stayed in the field: the operator just keeps typing
        await page.Keyboard.PressAsync("Enter");
        var s2 = await WaitConfirmedAsync(page, 25);
        Assert.True(s2 > s1);

        // Held Enter: keydown, auto-repeat keydowns, keyup → one submission
        await page.Keyboard.TypeAsync("7");
        await page.Keyboard.DownAsync("Enter");
        await page.Keyboard.DownAsync("Enter");
        await page.Keyboard.DownAsync("Enter");
        await page.Keyboard.UpAsync("Enter");
        var s3 = await WaitConfirmedAsync(page, 7);

        // NumLock off: the pad reports navigation keys with code NumpadN; the page still types the digit
        await page.EvaluateAsync(@"() => {
            const q = document.getElementById('qty');
            for (const [key, code] of [['End','Numpad1'], ['ArrowDown','Numpad2'], ['PageDown','Numpad3']])
              q.dispatchEvent(new KeyboardEvent('keydown', { key, code, bubbles: true, cancelable: true }));
        }");
        await Assertions.Expect(qty).ToHaveValueAsync("123");
        await page.Keyboard.PressAsync("NumpadEnter");
        var s4 = await WaitConfirmedAsync(page, 123);

        // invalid input is refused locally, nothing is sent
        foreach (var bad in new[] { "0", "1.5", "-3", "abc" })
        {
            await qty.FillAsync(bad);
            await page.Keyboard.PressAsync("Enter");
            await Assertions.Expect(page.Locator("#status")).ToHaveAttributeAsync("data-state", "invalid");
        }
        await qty.FillAsync("");

        Assert.Equal(42, await page.EvaluateAsync<int>("() => window.__noReload")); // Enter never reloaded the page
        await Assertions.Expect(page.Locator("#today-count")).ToHaveTextAsync("4");

        var admin = await ApiClient.AdminAsync(fx.Server);
        var stored = await admin.SubmissionsOfAsync(Sim.Number(1));
        Assert.Equal([25, 25, 7, 123], stored.Select(s => s.Quantity));
        Assert.Equal([s1, s2, s3, s4], stored.Select(s => s.Sequence));
        AssertNoCspOrScriptErrors(console);
    }

    // Scenario 10: browser refresh while a submission is unconfirmed (committed on the server, response lost)
    [Fact]
    public async Task Reload_with_an_unconfirmed_entry_resends_the_same_request_and_creates_exactly_one_record()
    {
        var (context, page, console) = await fx.NewPageAsync();
        await using var _ = context;
        await LoginAsync(page, 2);

        var calls = 0;
        var committedOnServer = new TaskCompletionSource<string>();
        await context.RouteAsync("**/api/submissions", async route =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                var res = await route.FetchAsync();        // reaches the server: committed
                committedOnServer.TrySetResult(await res.TextAsync());
            }
            await route.AbortAsync("connectionreset");      // …but the browser never sees the answer
        });

        await page.Locator("#qty").PressSequentiallyAsync("31");
        await page.Keyboard.PressAsync("Enter");
        var serverReceipt = System.Text.Json.JsonSerializer.Deserialize<SubmissionReceiptDto>(await committedOnServer.Task, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        await Assertions.Expect(page.Locator("#status")).ToHaveAttributeAsync("data-state", "awaiting");
        await Assertions.Expect(page.Locator("#unconfirmed-box")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#status")).ToContainTextAsync("NOT yet accepted");

        var outbox = await page.EvaluateAsync<string>("() => localStorage.getItem('qt.outbox.v1')");
        Assert.Contains(serverReceipt.RequestId.ToString(), outbox, StringComparison.OrdinalIgnoreCase);

        // refresh while still unconfirmed (network still failing)
        await page.ReloadAsync();
        await Assertions.Expect(page.Locator("#entry-view")).ToBeVisibleAsync(); // same session resumed, no new login
        await Assertions.Expect(page.Locator("#unconfirmed-box")).ToBeVisibleAsync();

        // network back: the retry carries the same request ID → the server returns the original sequence
        await context.UnrouteAllAsync(new() { Behavior = UnrouteBehavior.Wait });
        var seq = await WaitConfirmedAsync(page, 31, 30000);
        Assert.Equal(serverReceipt.Sequence, seq);
        await Assertions.Expect(page.Locator("#unconfirmed-box")).ToBeHiddenAsync();
        Assert.Equal("[]", await page.EvaluateAsync<string>("() => localStorage.getItem('qt.outbox.v1')"));

        var admin = await ApiClient.AdminAsync(fx.Server);
        var stored = await admin.SubmissionsOfAsync(Sim.Number(2));
        Assert.Single(stored);
        Assert.Equal(serverReceipt.RequestId, stored[0].RequestId);
        AssertNoCspOrScriptErrors(console);
    }

    // Scenario 5 / client states: offline → "Connection lost"/"Awaiting confirmation" → back online → confirmed once
    [Fact]
    public async Task Offline_entry_is_clearly_unconfirmed_and_is_delivered_once_when_the_network_returns()
    {
        var (context, page, console) = await fx.NewPageAsync();
        await using var _ = context;
        await LoginAsync(page, 4);

        await context.SetOfflineAsync(true);
        await page.Locator("#qty").PressSequentiallyAsync("40");
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.Locator("#status")).ToHaveAttributeAsync("data-state", "awaiting");
        await Assertions.Expect(page.Locator("#conn")).ToHaveAttributeAsync("data-state", "lost");
        await Assertions.Expect(page.Locator("#unconfirmed li")).ToHaveCountAsync(1);

        // second entry while unconfirmed is refused locally (offline buffering is off by default) and not lost silently
        await page.Locator("#qty").PressSequentiallyAsync("41");
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.Locator("#status")).ToContainTextAsync("was NOT sent");
        await Assertions.Expect(page.Locator("#qty")).ToHaveValueAsync("41");

        await context.SetOfflineAsync(false);
        await WaitConfirmedAsync(page, 40, 30000);
        await Assertions.Expect(page.Locator("#conn")).ToHaveAttributeAsync("data-state", "connected");

        var admin = await ApiClient.AdminAsync(fx.Server);
        Assert.Equal([40], (await admin.SubmissionsOfAsync(Sim.Number(4))).Select(s => s.Quantity));
        AssertNoCspOrScriptErrors(console);
    }

    // Scenario 2 in the UI: the second device gets the exact message
    [Fact]
    public async Task Second_device_is_refused_with_the_exact_message()
    {
        var (c1, p1, _) = await fx.NewPageAsync();
        var (c2, p2, console) = await fx.NewPageAsync();
        await using var d1 = c1;
        await using var d2 = c2;
        await LoginAsync(p1, 5);

        await p2.GotoAsync("/");
        await p2.Locator("#login-room").FillAsync(Sim.Room(5));
        await p2.Locator("#login-number").FillAsync(Sim.Number(5));
        await p2.Locator("#login-pin").FillAsync(Sim.Pin(5));
        await p2.Locator("#login-button").ClickAsync();
        await Assertions.Expect(p2.Locator("#login-error")).ToHaveTextAsync(ErrorCodes.AlreadyLoggedInMessage);
        await Assertions.Expect(p2.Locator("#entry-view")).ToBeHiddenAsync();

        // the first device is unaffected
        await p1.Locator("#qty").PressSequentiallyAsync("9");
        await p1.Keyboard.PressAsync("Enter");
        await WaitConfirmedAsync(p1, 9);
        AssertNoCspOrScriptErrors(console);
    }
}

public class AdminConsoleTests(BrowserFixture fx) : IClassFixture<BrowserFixture>
{
    // Scenarios 13/14 in a real browser: live queue in FCFS order, Accept, KPIs
    [Fact]
    public async Task Live_queue_shows_entries_in_server_sequence_order_and_done_removes_them()
    {
        var (context, page, console) = await fx.NewPageAsync();
        await using var _ = context;
        await page.GotoAsync("/admin");
        await page.Locator("#login-user").FillAsync("admin");
        await page.Locator("#login-password").FillAsync("simulation-admin");
        await page.Locator("#login-password").PressAsync("Enter");
        await Assertions.Expect(page.Locator("#conn")).ToHaveAttributeAsync("data-state", "connected", new() { Timeout = 15000 });
        await Assertions.Expect(page.Locator("#sim-banner")).ToBeVisibleAsync();

        // 12 operators submit concurrently through the API
        var ops = await Task.WhenAll(Enumerable.Range(10, 12).Select(n => ApiClient.OperatorAsync(fx.Server, n)));
        var receipts = (await Task.WhenAll(ops.SelectMany(o => Enumerable.Range(0, 3).Select(i => o.SubmitAsync(100 + i))))).OrderBy(r => r.Sequence).ToList();

        var rows = page.Locator("#queue-body tr");
        var admin = await ApiClient.AdminAsync(fx.Server);
        var pending = await admin.GetAsync<QueueSnapshotDto>("/api/admin/queue");
        await Assertions.Expect(rows).ToHaveCountAsync(pending.Items.Count, new() { Timeout = 10000 });
        var shown = (await page.Locator("#queue-body tr td.seq").AllInnerTextsAsync()).Select(long.Parse).ToList();
        Assert.Equal(pending.Items.Select(i => i.Sequence), shown);
        Assert.Equal(shown.Order(), shown);
        Assert.True(receipts.Select(r => r.Sequence).All(shown.Contains));
        Assert.Matches(@"^\d{2}:\d{2}:\d{2}$", await page.Locator("#queue-body tr:first-child td:nth-child(8)").InnerTextAsync());

        // Accept on the first (oldest) row
        var first = shown[0];
        await page.Locator("#queue-body tr:first-child button.done").ClickAsync();
        await Assertions.Expect(rows).ToHaveCountAsync(pending.Items.Count - 1);
        Assert.DoesNotContain(first.ToString(), await page.Locator("#queue-body tr td.seq").AllInnerTextsAsync());
        var after = await admin.GetAsync<PagedResult<QueueItemDto>>($"/api/admin/submissions?before={first + 1}&take=1");
        var done = after.Items.Single(i => i.Sequence == first);
        Assert.Equal("Accepted", done.Status);
        Assert.Equal("admin", done.ProcessedBy);
        await Assertions.Expect(page.Locator("#k-accepted")).Not.ToHaveTextAsync("0", new() { Timeout = 5000 });

        // history tab and CSV link
        await page.Locator("#tabs button[data-tab=history]").ClickAsync();
        await Assertions.Expect(page.Locator("#history-body tr").First).ToBeVisibleAsync();
        Assert.StartsWith("/api/admin/submissions/export.csv", await page.Locator("#h-export").GetAttributeAsync("href"));

        // operators tab: issue a PIN shows it once in the dialog
        await page.Locator("#tabs button[data-tab=operators]").ClickAsync();
        await page.Locator("#op-filter").FillAsync("050");
        page.Dialog += (_, d) => d.AcceptAsync();
        await page.Locator("#op-body tr:first-child button.primary").ClickAsync();
        await Assertions.Expect(page.Locator("#pin-dialog")).ToBeVisibleAsync();
        Assert.Matches(@"^\d{4,10}$", await page.Locator("#pin-value").InnerTextAsync());
        await page.Locator("#pin-close").ClickAsync();
        Assert.Equal("", await page.Locator("#pin-value").InnerTextAsync());

        lock (console)
        {
            Assert.DoesNotContain(console, m => m.Contains("Content Security Policy", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(console, m => m.StartsWith("PAGE ERROR", StringComparison.Ordinal));
        }
    }
}
