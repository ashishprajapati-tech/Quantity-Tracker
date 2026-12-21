// Quantity Tracker load / latency measurement.
//
// Runs against a server in SIMULATION mode (seeded operators 001–050, PIN "9" + 5-digit number, admin/simulation-admin):
//   dotnet run --project tools/QuantityTracker.LoadTest -- --url https://127.0.0.1:5443/ [--thumbprint <sha1>] [--out report.md]
//
// Measures (client side, real HTTPS + WebSocket): operator login, submission acknowledgement, dashboard propagation
// (SignalR notification after commit), operator session resume after a dropped connection, dashboard reconnect + resync.
// Reads the server's own measurements: queue wait, DB transaction, batch size, server total.
// Checks integrity at the end: every acknowledged submission reached the dashboard exactly once, sequences unique and gap-free.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using QuantityTracker.Client;
using QuantityTracker.Contracts;

var opt = Options.Parse(args);
var report = new StringBuilder();
void Say(string line = "") { Console.WriteLine(line); report.AppendLine(line); }

var baseUri = new Uri(opt.Url.EndsWith('/') ? opt.Url : opt.Url + "/");
bool AcceptCert(System.Security.Cryptography.X509Certificates.X509Certificate? c, SslPolicyErrors e) =>
    e == SslPolicyErrors.None || (opt.Thumbprint is not null && c is not null && string.Equals(c.GetCertHashString(), opt.Thumbprint, StringComparison.OrdinalIgnoreCase));

HttpClient NewDevice(CookieContainer jar) => new(new SocketsHttpHandler
{
    CookieContainer = jar,
    UseCookies = true,
    SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, c, _, e) => AcceptCert(c, e) },
}) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(30) };

static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

// ---------------------------------------------------------------- admin + dashboard
using var admin = new AdminApiClient(baseUri, opt.Thumbprint);
await admin.LoginAsync(opt.AdminUser, opt.AdminPassword);
var health = await admin.HealthAsync() ?? throw new Exception("server not ready");
if (!health.IsSimulation && !opt.AllowProduction) throw new Exception("Refusing to load-test a production server (use a --simulation server).");
// sessions left by an earlier run would (correctly) block the logins: release them as an administrator would
foreach (var leftover in await admin.SessionsAsync(activeOnly: true)) await admin.RevokeSessionAsync(leftover.Id);
await admin.ResetMetricsAsync();
// entries are refused while no trade is running: use the running trade, or create and start one as an administrator would
var runningTrade = (await admin.TradesAsync()).FirstOrDefault(t => t.Status == "Running")
    ?? await admin.StartTradeAsync((await admin.CreateTradeAsync(new SaveTradeRequest($"Load test {DateTime.Now:yyyy-MM-dd HH:mm}", null))).Id);
Console.WriteLine($"Trade: #{runningTrade.Id} {runningTrade.Name}");
var startSequence = health.LastSequence;

var seen = new ConcurrentDictionary<Guid, long>();          // requestId → dashboard receipt timestamp
var seenSequences = new ConcurrentQueue<long>();
var duplicatesAtDashboard = 0;
HubConnection NewHub() => new HubConnectionBuilder()
    .WithUrl(new Uri(baseUri, "hubs/queue"), o =>
    {
        o.Headers["Cookie"] = admin.CookieHeader;
        o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback = (_, c, _, e) => AcceptCert(c, e);
        o.HttpMessageHandlerFactory = h => { if (h is HttpClientHandler hh) hh.ServerCertificateCustomValidationCallback = (_, c, _, e) => AcceptCert(c, e); return h; };
    }).Build();
var hub = NewHub();
hub.On<QueueItemDto>(HubEvents.SubmissionCommitted, item =>
{
    var now = Stopwatch.GetTimestamp();
    if (!seen.TryAdd(item.RequestId, now)) Interlocked.Increment(ref duplicatesAtDashboard);
    seenSequences.Enqueue(item.Sequence);
});
await hub.StartAsync();

// ---------------------------------------------------------------- operators log in
var loginMs = new ConcurrentBag<double>();
var devices = new ConcurrentDictionary<int, (HttpClient Http, CookieContainer Jar, string Csrf)>();
await Parallel.ForEachAsync(Enumerable.Range(1, opt.Operators), new ParallelOptions { MaxDegreeOfParallelism = 10 }, async (n, _) =>
{
    var jar = new CookieContainer();
    var http = NewDevice(jar);
    using var msg = new HttpRequestMessage(HttpMethod.Post, "api/auth/login")
    {
        Content = JsonContent.Create(new OperatorLoginRequest($"R{(n - 1) % 3 + 1}", n.ToString("000"), "9" + n.ToString("00000"))),
    };
    msg.Headers.Add(HeaderNames.Client, "loadtest");
    var t0 = Stopwatch.GetTimestamp();
    using var res = await http.SendAsync(msg);
    var elapsed = Ms(Stopwatch.GetTimestamp() - t0);
    if (!res.IsSuccessStatusCode) throw new Exception($"login {n}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
    loginMs.Add(elapsed);
    var dto = (await res.Content.ReadFromJsonAsync<OperatorSessionDto>())!;
    devices[n] = (http, jar, dto.CsrfToken);
});

// ---------------------------------------------------------------- submissions
var ackMs = new ConcurrentBag<double>();
var ackByPhase = new ConcurrentDictionary<string, ConcurrentBag<double>>();
var sent = new ConcurrentDictionary<Guid, (long Start, long Ack, long Sequence)>();
var failures = new ConcurrentBag<string>();

async Task SubmitAsync(int n, string phase, Random rnd)
{
    var d = devices[n];
    var id = Guid.NewGuid();
    var qty = rnd.Next(1, 999);
    for (var attempt = 0; attempt < 10; attempt++)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, "api/submissions") { Content = JsonContent.Create(new SubmitQuantityRequest(id, qty.ToString())) };
        msg.Headers.Add(HeaderNames.Csrf, d.Csrf);
        var t0 = Stopwatch.GetTimestamp();
        HttpResponseMessage res;
        try { res = await d.Http.SendAsync(msg); }
        catch (Exception ex) { failures.Add($"{phase} op{n}: {ex.Message}"); await Task.Delay(200); continue; }
        using (res)
        {
            var t1 = Stopwatch.GetTimestamp();
            if (res.StatusCode == HttpStatusCode.OK)
            {
                var r = (await res.Content.ReadFromJsonAsync<SubmissionReceiptDto>())!;
                var ms = Ms(t1 - t0);
                ackMs.Add(ms);
                ackByPhase.GetOrAdd(phase, _ => []).Add(ms);
                sent[id] = (t0, t1, r.Sequence);
                return;
            }
            failures.Add($"{phase} op{n}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
            if ((int)res.StatusCode < 500 && res.StatusCode != HttpStatusCode.TooManyRequests) return;
            await Task.Delay(200);
        }
    }
}

// Phase 1: steady shift work — N operators each submitting every 0.5–3 s
Console.WriteLine($"steady: {opt.SteadyOperators} operators for {opt.SteadySeconds}s …");
var steadyEnd = DateTime.UtcNow.AddSeconds(opt.SteadySeconds);
await Task.WhenAll(Enumerable.Range(1, opt.SteadyOperators).Select(async n =>
{
    var rnd = new Random(n);
    while (DateTime.UtcNow < steadyEnd)
    {
        await Task.Delay(rnd.Next(500, 3000));
        await SubmitAsync(n, "steady", rnd);
    }
}));

// Phase 2: bursts — every operator presses Enter at the same instant
Console.WriteLine($"burst: {opt.Operators} operators × {opt.BurstRounds} rounds …");
for (var round = 0; round < opt.BurstRounds; round++)
{
    // asynchronous gate: blocking 50 thread-pool threads here would starve the load generator itself and inflate latency
    var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var r = round;
    var tasks = Enumerable.Range(1, opt.Operators).Select(async n => { await go.Task; await SubmitAsync(n, "burst", new Random(n * 1000 + r)); }).ToList();
    await Task.Delay(50);
    go.SetResult();
    await Task.WhenAll(tasks);
    await Task.Delay(1000);
}

// let the dashboard drain
var drainUntil = DateTime.UtcNow.AddSeconds(5);
while (DateTime.UtcNow < drainUntil && sent.Keys.Any(k => !seen.ContainsKey(k))) await Task.Delay(50);

// ---------------------------------------------------------------- reconnection
Console.WriteLine("reconnection …");
var resumeMs = new List<double>();
foreach (var n in Enumerable.Range(1, Math.Min(20, opt.Operators)))
{
    // A dropped Wi-Fi link: the device opens a new connection (new TCP + TLS) and resumes with its cookie.
    var d = devices[n];
    using var fresh = NewDevice(d.Jar);
    var t0 = Stopwatch.GetTimestamp();
    using var res = await fresh.GetAsync("api/session");
    resumeMs.Add(Ms(Stopwatch.GetTimestamp() - t0));
    if (!res.IsSuccessStatusCode) failures.Add($"resume op{n}: {(int)res.StatusCode}");
}
var dashReconnectMs = new List<double>();
for (var i = 0; i < 10; i++)
{
    await hub.StopAsync();
    await hub.DisposeAsync();
    var t0 = Stopwatch.GetTimestamp();
    hub = NewHub();
    await hub.StartAsync();
    await admin.QueueAsync(); // resync = snapshot after reconnect
    dashReconnectMs.Add(Ms(Stopwatch.GetTimestamp() - t0));
}
await hub.DisposeAsync();

// ---------------------------------------------------------------- integrity
var acked = sent.ToArray();
var missingAtDashboard = acked.Count(a => !seen.ContainsKey(a.Key));
var sequences = acked.Select(a => a.Value.Sequence).Order().ToList();
var unique = sequences.Distinct().Count() == sequences.Count;
var gapFree = sequences.Count == 0 || sequences[^1] - sequences[0] + 1 == sequences.Count;
var arrivalOrder = seenSequences.ToList();
var outOfOrder = arrivalOrder.Zip(arrivalOrder.Skip(1)).Count(p => p.Second < p.First);
var propagationAfterAck = acked.Where(a => seen.ContainsKey(a.Key)).Select(a => Math.Max(0, Ms(seen[a.Key] - a.Value.Ack))).ToList();
var propagationFromSend = acked.Where(a => seen.ContainsKey(a.Key)).Select(a => Ms(seen[a.Key] - a.Value.Start)).ToList();
var kpi = await admin.KpisAsync(today: false);
var server = await admin.MetricsAsync();

// ---------------------------------------------------------------- report
static string Row(string name, IReadOnlyCollection<double> v)
{
    if (v.Count == 0) return $"| {name} | 0 | – | – | – | – |";
    var s = v.Order().ToArray();
    double P(double p) => s[Math.Clamp((int)Math.Ceiling(p / 100 * s.Length) - 1, 0, s.Length - 1)];
    return $"| {name} | {s.Length} | {P(50):F1} | {P(95):F1} | {P(99):F1} | {s[^1]:F1} |";
}

Say($"## Run {DateTime.Now:yyyy-MM-dd HH:mm} — {Environment.MachineName}, {Environment.ProcessorCount} logical CPUs, .NET {Environment.Version}");
Say();
Say($"Server: {baseUri} (v{health.Version}, simulation={health.IsSimulation}); load generator on the same machine unless stated.");
Say($"Workload: {opt.Operators} operators logged in; steady phase {opt.SteadyOperators} operators × {opt.SteadySeconds}s (0.5–3 s between entries); burst phase {opt.Operators} simultaneous entries × {opt.BurstRounds} rounds.");
Say();
Say("### Client-measured latency (ms)");
Say();
Say("| Metric | Samples | p50 | p95 | p99 | max |");
Say("|---|---:|---:|---:|---:|---:|");
Say(Row("Operator login (PBKDF2 + session)", loginMs.ToArray()));
Say(Row("Submission ack – all", ackMs.ToArray()));
Say(Row("Submission ack – steady (15 ops)", ackByPhase.GetValueOrDefault("steady")?.ToArray() ?? []));
Say(Row("Submission ack – burst (50 at once)", ackByPhase.GetValueOrDefault("burst")?.ToArray() ?? []));
Say(Row("Dashboard propagation after ack", propagationAfterAck));
Say(Row("Dashboard propagation from Enter", propagationFromSend));
Say(Row("Operator session resume (new TLS conn.)", resumeMs));
Say(Row("Dashboard reconnect + snapshot", dashReconnectMs));
Say();
Say("### Server-measured latency (ms)");
Say();
Say("| Metric | Samples | p50 | p95 | p99 | max |");
Say("|---|---:|---:|---:|---:|---:|");
foreach (var l in server.GetProperty("latencies").EnumerateArray())
    Say($"| {l.GetProperty("name").GetString()} | {l.GetProperty("count").GetInt64()} | {l.GetProperty("p50Ms").GetDouble():F1} | {l.GetProperty("p95Ms").GetDouble():F1} | {l.GetProperty("p99Ms").GetDouble():F1} | {l.GetProperty("maxMs").GetDouble():F1} |");
Say("(`submission.batch_size` is a count, not milliseconds.)");
Say();
Say("### Integrity");
Say();
Say($"- Acknowledged submissions: {acked.Length}; failures/retries logged: {failures.Count}");
Say($"- Every acknowledged submission seen by the dashboard: {(missingAtDashboard == 0 ? "yes" : $"NO – {missingAtDashboard} missing")}; duplicate notifications: {duplicatesAtDashboard}");
Say($"- Sequence numbers unique: {unique}; contiguous over the run: {gapFree} ({sequences.FirstOrDefault()}–{sequences.LastOrDefault()}, started after {startSequence})");
Say($"- Notifications that arrived out of sequence order (reconciled by the client): {outOfOrder}");
Say($"- Server KPI total submitted: {kpi.SubmittedCount}");
foreach (var f in failures.Take(10)) Say($"  - {f}");

if (opt.Out is not null) await File.AppendAllTextAsync(opt.Out, report.ToString() + Environment.NewLine);
foreach (var d in devices.Values)
{
    using var bye = new HttpRequestMessage(HttpMethod.Post, "api/auth/logout") { Content = JsonContent.Create(new { }) };
    bye.Headers.Add(HeaderNames.Csrf, d.Csrf);
    try { (await d.Http.SendAsync(bye)).Dispose(); } catch (HttpRequestException) { }
    d.Http.Dispose();
}
return missingAtDashboard == 0 && unique && gapFree ? 0 : 1;

internal sealed record Options(string Url, string? Thumbprint, string AdminUser, string AdminPassword, int Operators, int SteadyOperators, int SteadySeconds, int BurstRounds, string? Out, bool AllowProduction)
{
    public static Options Parse(string[] a)
    {
        string? Get(string k) { var i = Array.IndexOf(a, k); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
        return new Options(
            Get("--url") ?? "https://127.0.0.1:5443/",
            Get("--thumbprint"),
            Get("--admin") ?? "admin",
            Get("--password") ?? "simulation-admin",
            int.Parse(Get("--operators") ?? "50"),
            int.Parse(Get("--steady-operators") ?? "15"),
            int.Parse(Get("--steady-seconds") ?? "60"),
            int.Parse(Get("--burst-rounds") ?? "10"),
            Get("--out"),
            a.Contains("--allow-production"));
    }
}
