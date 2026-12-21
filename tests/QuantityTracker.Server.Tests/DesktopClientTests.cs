using QuantityTracker.Client;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Tests;

/// <summary>The desktop dashboard's client library (admin API + live queue) against the real server.</summary>
public class DesktopClientTests
{
    private static async Task<AdminApiClient> DesktopAdminAsync(ServerHost host, string role = AdminRoles.Administrator)
    {
        var user = "desk" + Guid.NewGuid().ToString("N")[..6];
        await host.Get<AdminAuthService>().CreateAsync(user, "Desk " + user, role, ServerHost.AdminPassword, "seed");
        var api = new AdminApiClient(new Uri("https://localhost/"), handler: () => host.Server.CreateHandler());
        await api.LoginAsync(user, ServerHost.AdminPassword);
        return api;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Live_queue_client_tracks_the_database_through_commits_done_and_a_reconnect()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(6, rooms: 2);
        using var api = await DesktopAdminAsync(host);
        await using var live = new LiveQueueClient(api);
        var states = new List<LiveConnectionState>();
        live.StateChanged += s => { lock (states) states.Add(s); };
        await live.StartAsync();
        Assert.Equal(LiveConnectionState.Connected, live.State);
        Assert.Empty(live.Pending);

        var clients = await Task.WhenAll(ops.Select(o => host.LoginAsync(o)));
        await Task.WhenAll(clients.SelectMany(c => Enumerable.Range(1, 5).Select(i => c.SubmitAsync(i))));

        async Task AssertMatchesDatabaseAsync()
        {
            var pendingInDb = (await host.AllSubmissionsAsync()).Where(s => s.Status == SubmissionStatus.Pending).Select(s => s.FcfsSequence).ToList();
            await WaitUntilAsync(() => live.Pending.Select(p => p.Sequence).SequenceEqual(pendingInDb), "live view == database");
        }
        await AssertMatchesDatabaseAsync();
        Assert.Equal(30, live.Pending.Count);
        Assert.Equal(30, live.LastSequence);

        // Done from the desktop
        var first = live.Pending[0];
        var done = await live.MarkDoneAsync(first);
        Assert.Equal("Accepted", done.Status);
        Assert.DoesNotContain(live.Pending, p => p.Sequence == first.Sequence);

        // Done from another admin (web console): arrives as a notification
        var other = await host.AdminAsync();
        Assert.True((await other.PostAsync($"/api/admin/submissions/{live.Pending[0].Id}/done", new { })).IsSuccessStatusCode);
        await AssertMatchesDatabaseAsync();

        // dashboard offline while work continues, then back
        await live.StopAsync();
        await clients[0].SubmitAsync(77);
        Assert.True((await other.PostAsync($"/api/admin/submissions/{live.Pending[3].Id}/done", new { })).IsSuccessStatusCode);
        await live.StartAsync();
        await AssertMatchesDatabaseAsync();
        Assert.Equal(31, live.LastSequence);
        Assert.Contains(LiveConnectionState.Disconnected, states);
    }

    [Fact]
    public async Task Admin_client_covers_history_csv_sessions_and_pin_reset()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(2, rooms: 1);
        using var api = await DesktopAdminAsync(host);
        var op = await host.LoginAsync(ops[0]);
        await op.SubmitAsync(5);
        await op.SubmitAsync(6);

        var history = await api.HistoryAsync(new HistoryQuery(OperatorId: ops[0].Id));
        Assert.Equal([2L, 1L], history.Items.Select(i => i.Sequence)); // newest first
        var csv = System.Text.Encoding.UTF8.GetString(await api.ExportCsvAsync(new HistoryQuery()));
        Assert.Contains("FCFS Sequence", csv);

        var kpis = await api.KpisAsync(today: true);
        Assert.Equal(2, kpis.PendingCount);
        Assert.Equal(1, kpis.ActiveOperators);

        var sessions = await api.SessionsAsync(activeOnly: true);
        Assert.Equal(ops[0].Id, Assert.Single(sessions).OperatorId);

        var pin = await api.IssuePinAsync(ops[0].Id);
        Assert.Equal(1, pin.SessionsRevoked);
        Assert.Empty(await api.SessionsAsync(activeOnly: true));
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await op.HeartbeatAsync()).StatusCode);
        var (res, client) = await host.TryLoginAsync(ops[0], pin: pin.Pin);
        Assert.True(res.IsSuccessStatusCode);
        Assert.NotNull(client);

        // a supervisor's desktop cannot reset PINs
        using var supervisor = await DesktopAdminAsync(host, AdminRoles.Supervisor);
        var ex = await Assert.ThrowsAsync<ServerApiException>(() => supervisor.IssuePinAsync(ops[1].Id));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, ex.Status);

        await api.LogoutAsync();
        var after = await Assert.ThrowsAsync<ServerApiException>(() => api.KpisAsync(true));
        Assert.True(after.Unauthorized);
    }
}
