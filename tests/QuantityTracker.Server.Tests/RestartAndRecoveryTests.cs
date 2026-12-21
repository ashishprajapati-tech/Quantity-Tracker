using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Infrastructure.Data;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Tests;

/// <summary>Operator client with an explicit cookie, so the same session can be used against a restarted server.</summary>
internal sealed record PortableSession(string Cookie, string Csrf, int OperatorId)
{
    public HttpRequestMessage Submit(Guid id, int qty)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, "/api/submissions") { Content = JsonContent.Create(new SubmitQuantityRequest(id, qty.ToString())) };
        m.Headers.Add("Cookie", Cookie);
        m.Headers.Add(HeaderNames.Csrf, Csrf);
        return m;
    }

    public static async Task<PortableSession> LoginAsync(HttpClient http, string room, string number, string pin)
    {
        var res = await http.PostWithClientHeaderAsync("/api/auth/login", new OperatorLoginRequest(room, number, pin));
        res.EnsureSuccessStatusCode();
        var dto = (await res.Content.ReadFromJsonAsync<OperatorSessionDto>())!;
        var cookie = res.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith("__Host-qt_op="));
        return new PortableSession(cookie, dto.CsrfToken, dto.OperatorId);
    }
}

internal sealed record Planned(PortableSession Session, Guid RequestId, int Quantity);

public class RestartAndRecoveryTests
{
    private static List<Planned> Plan(IReadOnlyList<PortableSession> sessions, int each)
    {
        var rnd = new Random(7);
        return sessions.SelectMany(s => Enumerable.Range(0, each).Select(_ => new Planned(s, Guid.NewGuid(), rnd.Next(1, 999)))).ToList();
    }

    /// <summary>Re-sends every planned request (same IDs) until each one has a committed receipt.</summary>
    private static async Task<Dictionary<Guid, SubmissionReceiptDto>> ResendAllAsync(HttpClient http, IEnumerable<Planned> plan)
    {
        var result = new ConcurrentDictionary<Guid, SubmissionReceiptDto>();
        await Parallel.ForEachAsync(plan, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (p, _) =>
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                using var res = await http.SendAsync(p.Session.Submit(p.RequestId, p.Quantity));
                if (res.StatusCode == HttpStatusCode.OK)
                {
                    result[p.RequestId] = (await res.Content.ReadFromJsonAsync<SubmissionReceiptDto>())!;
                    return;
                }
                Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
                await Task.Delay(100);
            }
            throw new Exception("never committed");
        });
        return new Dictionary<Guid, SubmissionReceiptDto>(result);
    }

    private static void AssertExactlyOnce(List<Submission> rows, List<Planned> plan, IDictionary<Guid, SubmissionReceiptDto> ackedBefore, IDictionary<Guid, SubmissionReceiptDto> final)
    {
        Assert.Equal(plan.Count, rows.Count);
        Assert.Equal(plan.Select(p => p.RequestId).Order(), rows.Select(r => r.SubmissionGuid).Order());
        Assert.Equal(plan.Sum(p => (long)p.Quantity), rows.Sum(r => (long)r.Quantity));
        SubmissionTests.AssertFcfsInvariants(rows);
        // Everything acknowledged before the restart/crash kept its number; the retry returned the same one.
        foreach (var (id, receipt) in ackedBefore)
        {
            Assert.Equal(receipt.Sequence, rows.Single(r => r.SubmissionGuid == id).FcfsSequence);
            Assert.Equal(receipt.Sequence, final[id].Sequence);
            Assert.True(final[id].Duplicate);
        }
    }

    // Scenario 7 (graceful): server restarts while submissions are in flight
    [Fact]
    public async Task Graceful_restart_during_a_burst_loses_and_duplicates_nothing_and_sessions_survive()
    {
        var host = new ServerHost();
        try
        {
            var ops = await host.SeedAsync(10, rooms: 2);
            var http = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
            var sessions = new List<PortableSession>();
            foreach (var o in ops) sessions.Add(await PortableSession.LoginAsync(http, o.RoomCode, o.Number, o.Pin));
            var plan = Plan(sessions, 20);

            var acked = new ConcurrentDictionary<Guid, SubmissionReceiptDto>();
            var started = 0;
            var burst = Parallel.ForEachAsync(plan, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (p, _) =>
            {
                Interlocked.Increment(ref started);
                try
                {
                    using var res = await http.SendAsync(p.Session.Submit(p.RequestId, p.Quantity));
                    if (res.StatusCode == HttpStatusCode.OK) acked[p.RequestId] = (await res.Content.ReadFromJsonAsync<SubmissionReceiptDto>())!;
                }
                catch (Exception)
                {
                    // server went away mid-request: outcome unknown to the client → it will retry with the same ID
                }
            });
            while (Volatile.Read(ref started) < 60) await Task.Delay(1);
            var restarted = await host.RestartAsync();
            await burst;
            host = restarted;

            var http2 = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
            var final = await ResendAllAsync(http2, plan); // same cookies: sessions are durable across the restart
            AssertExactlyOnce(await host.AllSubmissionsAsync(), plan, acked, final);
            Assert.InRange(acked.Count, 1, plan.Count);
        }
        finally
        {
            await host.DisposeAsync();
            if (Directory.Exists(host.DataDir)) try { Directory.Delete(host.DataDir, true); } catch { /* best effort */ }
        }
    }

    // Scenario 7 (hard): the server PROCESS is killed mid-burst (power-cut style), then started again
    [Fact]
    public async Task Killed_server_process_recovers_with_every_acknowledged_entry_and_no_duplicates()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "qt-crash-" + Guid.NewGuid().ToString("N"));
        await using var server = new RealServerProcess(dataDir);
        try
        {
            await server.StartAsync();
            await server.StartTradeAsync();
            var http = server.Client();
            var sessions = new List<PortableSession>();
            for (var n = 1; n <= 12; n++)
                sessions.Add(await PortableSession.LoginAsync(http, $"R{(n - 1) % 3 + 1}", n.ToString("000"), "9" + n.ToString("00000")));
            var plan = Plan(sessions, 25);

            var acked = new ConcurrentDictionary<Guid, SubmissionReceiptDto>();
            var started = 0;
            var burst = Parallel.ForEachAsync(plan, new ParallelOptions { MaxDegreeOfParallelism = 24 }, async (p, _) =>
            {
                Interlocked.Increment(ref started);
                try
                {
                    using var res = await http.SendAsync(p.Session.Submit(p.RequestId, p.Quantity));
                    if (res.StatusCode == HttpStatusCode.OK) acked[p.RequestId] = (await res.Content.ReadFromJsonAsync<SubmissionReceiptDto>())!;
                }
                catch (Exception) { /* connection reset by the kill */ }
            });
            while (Volatile.Read(ref started) < 120) await Task.Delay(1);
            server.Kill();
            await burst;

            await server.StartAsync(); // same data folder; SQLite WAL recovery; lock file released by the OS
            var http2 = server.Client();
            var final = await ResendAllAsync(http2, plan);
            server.Kill();
            SqliteConnection.ClearAllPools();

            var factory = new AppDbContextFactory(Path.Combine(dataDir, "Data", "quantitytracker.simulation.db"));
            await using var db = factory.CreateDbContext();
            var rows = await db.Submissions.AsNoTracking().OrderBy(s => s.FcfsSequence).ToListAsync();
            AssertExactlyOnce(rows, plan, acked, final);
            Assert.InRange(acked.Count, 1, plan.Count - 1); // the kill really happened mid-burst
            var integrity = await db.Database.SqlQueryRaw<string>("PRAGMA integrity_check").ToListAsync();
            Assert.Equal(["ok"], integrity);
        }
        finally
        {
            server.Kill();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dataDir, true); } catch { /* best effort */ }
        }
    }

    // Backup → restore: the restored data is exactly the backup, and FCFS numbers are never reused afterwards
    [Fact]
    public async Task Restoring_a_backup_keeps_its_data_and_never_reissues_sequence_numbers()
    {
        var host = new ServerHost();
        try
        {
            var ops = await host.SeedAsync(1, rooms: 1);
            var op = await host.LoginAsync(ops[0]);
            for (var q = 1; q <= 5; q++) await op.SubmitAsync(q);
            var admin = await host.AdminAsync();
            var res = await admin.PostAsync("/api/admin/backup", new { });
            res.EnsureSuccessStatusCode();
            var backup = (await res.Content.ReadFromJsonAsync<BackupResultDto>())!;
            for (var q = 6; q <= 8; q++) await op.SubmitAsync(q); // numbers 6–8 were handed out after the backup

            var paths = host.Get<QuantityTracker.Infrastructure.AppPaths>();
            File.Copy(backup.Path, paths.PendingRestorePath);
            host = await host.RestartAsync();

            var rows = await host.AllSubmissionsAsync();
            Assert.Equal([1L, 2L, 3L, 4L, 5L], rows.Select(r => r.FcfsSequence));
            Assert.False(File.Exists(paths.PendingRestorePath));
            Assert.NotEmpty(Directory.GetFiles(paths.BackupDir, "pre-restore_*.db"));

            // the session in the backup is still the active one (single-session rule holds after a restore);
            // a new device needs an administrator to release it first
            Assert.Equal(HttpStatusCode.Conflict, (await host.TryLoginAsync(ops[0])).Response.StatusCode);
            await host.Get<AdminService>().ForceLogoutAsync(ops[0].Id, "test");
            var again = await host.LoginAsync(ops[0]);
            var next = await again.SubmitAsync(9);
            Assert.Equal(9, next.Sequence); // continues after 8, never re-issues 6–8
        }
        finally
        {
            await host.DisposeAsync();
            if (Directory.Exists(host.DataDir)) try { Directory.Delete(host.DataDir, true); } catch { /* best effort */ }
        }
    }
}
