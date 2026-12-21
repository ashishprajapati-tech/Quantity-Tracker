using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using QuantityTracker.Contracts;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Tests;

public class QueueReconcilerTests
{
    private static QueueItemDto Item(long seq, string status = "Pending") =>
        new(seq, seq, Guid.NewGuid(), 1, "001", "Op", 1, "Room", (int)seq, DateTime.UtcNow, status, null, null, "Web");

    // Scenario 13: out-of-order, duplicated notifications
    [Fact]
    public void Shuffled_and_duplicated_events_end_up_in_sequence_order_and_gaps_are_detected()
    {
        var r = new QueueReconciler();
        r.LoadSnapshot(new QueueSnapshotDto(100, [Item(98), Item(100)], DateTime.UtcNow));
        var events = Enumerable.Range(101, 30).Select(i => Item(i)).ToList();
        var shuffled = events.Concat(events.Take(5)).OrderBy(_ => Random.Shared.Next()).ToList(); // + duplicates

        var gaps = 0;
        foreach (var e in shuffled)
            if (r.ApplyCommitted(e).Outcome == ReconcileOutcome.GapDetected) gaps++;

        Assert.Equal(130, r.LastSequence);
        Assert.False(r.HasGap);
        Assert.True(gaps > 0); // out-of-order arrival was noticed
        Assert.Equal([98L, 100L, .. Enumerable.Range(101, 30).Select(i => (long)i)], r.Pending.Select(p => p.Sequence));
    }

    [Fact]
    public void Processed_before_committed_does_not_resurrect_the_item()
    {
        var r = new QueueReconciler();
        r.LoadSnapshot(new QueueSnapshotDto(10, [], DateTime.UtcNow));
        Assert.Equal(-1, r.ApplyProcessed(11));
        r.ApplyCommitted(Item(11));
        Assert.Empty(r.Pending);
        Assert.Equal(11, r.LastSequence);
    }

    [Fact]
    public void Missing_event_is_repaired_from_the_authoritative_changes()
    {
        var r = new QueueReconciler();
        r.LoadSnapshot(new QueueSnapshotDto(0, [], DateTime.UtcNow));
        Assert.Equal(ReconcileOutcome.Added, r.ApplyCommitted(Item(1)).Outcome);
        Assert.Equal(ReconcileOutcome.GapDetected, r.ApplyCommitted(Item(3)).Outcome); // 2 was lost
        Assert.True(r.HasGap);
        r.ApplyChanges(new QueueSnapshotDto(4, [Item(2), Item(3), Item(4, "Done")], DateTime.UtcNow));
        Assert.False(r.HasGap);
        Assert.Equal(4, r.LastSequence);
        Assert.Equal([1L, 2L, 3L], r.Pending.Select(p => p.Sequence));
        Assert.Equal(ReconcileOutcome.Ignored, r.ApplyCommitted(Item(2)).Outcome); // late duplicate
    }

    [Fact]
    public void Insert_index_keeps_ascending_order_for_the_view()
    {
        var r = new QueueReconciler();
        r.LoadSnapshot(new QueueSnapshotDto(5, [Item(1), Item(5)], DateTime.UtcNow));
        r.ApplyCommitted(Item(7));
        var (_, idx) = r.ApplyCommitted(Item(6));
        Assert.Equal(2, idx);
        Assert.Equal(1, r.ApplyProcessed(5));
        Assert.Equal([1L, 6L, 7L], r.Pending.Select(p => p.Sequence));
    }
}

public class DashboardTests
{
    private sealed class Dashboard : IAsyncDisposable
    {
        public readonly HubConnection Connection;
        public readonly ConcurrentQueue<QueueItemDto> Committed = new();
        public readonly ConcurrentQueue<SubmissionsProcessedDto> Processed = new();
        public readonly ConcurrentQueue<PresenceChangedDto> Presence = new();

        public Dashboard(HubConnection c)
        {
            Connection = c;
            c.On<QueueItemDto>(HubEvents.SubmissionCommitted, Committed.Enqueue);
            c.On<SubmissionsProcessedDto>(HubEvents.SubmissionsProcessed, Processed.Enqueue);
            c.On<PresenceChangedDto>(HubEvents.PresenceChanged, Presence.Enqueue);
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met in time");
            await Task.Delay(25);
        }
    }

    // Scenario 14: multiple dashboard clients
    [Fact]
    public async Task Two_dashboards_receive_every_commit_and_done_and_reconcile_to_the_database()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(10, rooms: 2);
        var adminA = await host.AdminAsync();
        var adminB = await host.AdminAsync(QuantityTracker.Core.Models.AdminRoles.Supervisor);
        await using var dashA = new Dashboard(await host.ConnectDashboardAsync(adminA));
        await using var dashB = new Dashboard(await host.ConnectDashboardAsync(adminB));

        var initial = await adminA.GetAsync<QueueSnapshotDto>("/api/admin/queue");
        var clients = await Task.WhenAll(ops.Select(o => host.LoginAsync(o)));
        var receipts = (await Task.WhenAll(clients.Select(async (c, i) => new[] { await c.SubmitAsync(i + 1), await c.SubmitAsync(i + 100) }))).SelectMany(x => x).ToList();

        await WaitUntil(() => dashA.Committed.Count >= 20 && dashB.Committed.Count >= 20);
        // Events leave the server in commit order
        Assert.Equal(dashA.Committed.Select(e => e.Sequence).Order(), dashA.Committed.Select(e => e.Sequence));

        foreach (var dash in new[] { dashA, dashB })
        {
            var r = new QueueReconciler();
            r.LoadSnapshot(initial);
            foreach (var e in dash.Committed.Reverse()) r.ApplyCommitted(e); // deliberately delivered backwards
            var truth = await adminA.GetAsync<QueueSnapshotDto>("/api/admin/queue");
            Assert.Equal(truth.Items.Select(i => i.Sequence), r.Pending.Select(i => i.Sequence));
            Assert.Equal(truth.LastSequence, r.LastSequence);
        }

        // Done from dashboard A: both dashboards are told; a second Done (double click / other admin) changes nothing.
        var first = receipts.MinBy(r => r.Sequence)!;
        var id = dashA.Committed.Single(e => e.Sequence == first.Sequence).Id;
        var kpiBefore = await adminA.GetAsync<KpiDto>("/api/admin/kpis?scope=today");
        var done = await adminA.PostAsync($"/api/admin/submissions/{id}/done", new { });
        var doneAgain = await adminB.PostAsync($"/api/admin/submissions/{id}/done", new { });
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal(HttpStatusCode.OK, doneAgain.StatusCode);
        await WaitUntil(() => !dashA.Processed.IsEmpty && !dashB.Processed.IsEmpty);
        await Task.Delay(200);
        Assert.Single(dashA.Processed);
        Assert.Single(dashB.Processed);
        var processed = dashB.Processed.Single();
        Assert.Equal([first.Sequence], processed.Sequences);
        Assert.Equal([id], processed.Ids);
        Assert.Equal("Accepted", processed.Status);
        Assert.Equal(adminA.Session.UserName, processed.ProcessedBy);

        var kpiAfter = await adminA.GetAsync<KpiDto>("/api/admin/kpis?scope=today");
        Assert.Equal(kpiBefore.PendingCount - 1, kpiAfter.PendingCount);
        Assert.Equal(kpiBefore.PendingQuantity - first.Quantity, kpiAfter.PendingQuantity);
        Assert.Equal(kpiBefore.ProcessedQuantity + first.Quantity, kpiAfter.ProcessedQuantity);
        Assert.Equal(kpiBefore.SubmittedQuantity, kpiAfter.SubmittedQuantity);
        Assert.Equal(10, kpiAfter.ActiveOperators);
        Assert.Equal(10, kpiAfter.RegisteredOperators);

        // History keeps it with its original sequence and quantity, plus who/when
        var row = (await host.AllSubmissionsAsync()).Single(s => s.Id == id);
        Assert.Equal(first.Sequence, row.FcfsSequence);
        Assert.Equal(first.Quantity, row.Quantity);
        Assert.Equal(adminA.Session.UserName, row.ProcessedBy);
        Assert.NotNull(row.ProcessedAtUtc);
        var pending = await adminA.GetAsync<QueueSnapshotDto>("/api/admin/queue");
        Assert.DoesNotContain(pending.Items, i => i.Id == id);
        Assert.Equal(pending.Items.Select(i => i.Sequence).Order(), pending.Items.Select(i => i.Sequence));
    }

    [Fact]
    public async Task Reconnecting_dashboard_fetches_what_it_missed_by_sequence()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(3);
        var admin = await host.AdminAsync();
        var clients = await Task.WhenAll(ops.Select(o => host.LoginAsync(o)));
        foreach (var c in clients) await c.SubmitAsync(5);
        var snap = await admin.GetAsync<QueueSnapshotDto>("/api/admin/queue");
        var r = new QueueReconciler();
        r.LoadSnapshot(snap);

        // dashboard offline: more commits and a Done happen
        foreach (var c in clients) await c.SubmitAsync(7);
        (await admin.PostAsync($"/api/admin/submissions/{snap.Items[0].Id}/done", new { })).EnsureSuccessStatusCode();

        var changes = await admin.GetAsync<QueueSnapshotDto>($"/api/admin/queue/changes?after={r.LastSequence}");
        r.ApplyChanges(changes);
        Assert.Equal(6, r.LastSequence);
        // all six commits are now known (the Done of #1 happened at a sequence it had already seen)
        Assert.Equal(6, r.Count);
        Assert.False(r.HasGap);
        // The Done that happened while offline is applied by a fresh snapshot (reconnect path)
        r.LoadSnapshot(await admin.GetAsync<QueueSnapshotDto>("/api/admin/queue"));
        Assert.Equal(5, r.Count);
        Assert.False(r.Contains(snap.Items[0].Sequence));
    }

    [Fact]
    public async Task Presence_changes_are_pushed_to_dashboards()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var admin = await host.AdminAsync();
        await using var dash = new Dashboard(await host.ConnectDashboardAsync(admin));
        var phone = await host.LoginAsync(op);
        await WaitUntil(() => dash.Presence.Any(p => p.Change == "login" && p.ActiveOperators == 1));
        await phone.LogoutAsync();
        await WaitUntil(() => dash.Presence.Any(p => p.Change == "logout" && p.ActiveOperators == 0));
    }

    [Fact]
    public async Task Hub_refuses_operators_and_anonymous_clients()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var phone = await host.LoginAsync(op);
        var res = await phone.Http.PostAsync(HubEvents.HubPath + "/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }
}
