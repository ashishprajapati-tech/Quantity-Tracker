using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Tests;

public class SubmissionTests
{
    /// <summary>Asserts the global FCFS invariants on what is actually stored.</summary>
    internal static void AssertFcfsInvariants(IReadOnlyList<Submission> rows)
    {
        Assert.Equal(rows.Count, rows.Select(r => r.FcfsSequence).Distinct().Count());         // unique numbers
        Assert.Equal(rows.Count, rows.Select(r => r.SubmissionGuid).Distinct().Count());       // one row per request
        var bySeq = rows.OrderBy(r => r.FcfsSequence).ToList();
        for (var i = 1; i < bySeq.Count; i++)
        {
            Assert.Equal(bySeq[i - 1].FcfsSequence + 1, bySeq[i].FcfsSequence);                // gap-free
            Assert.True(bySeq[i].Id > bySeq[i - 1].Id, "row insertion order must equal sequence order");
            Assert.True(bySeq[i].CreatedAtUtc >= bySeq[i - 1].CreatedAtUtc, "commit time must not go backwards with sequence");
        }
    }

    // Scenario 1: 15 simultaneous operators
    [Fact]
    public async Task Fifteen_simultaneous_operators_each_submitting_concurrently()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(15, rooms: 3);
        var clients = await Task.WhenAll(ops.Select(o => host.LoginAsync(o)));

        var rnd = new Random(15);
        var plan = clients.Select((c, i) => (Client: c, Quantities: Enumerable.Range(0, 10).Select(_ => rnd.Next(1, 500)).ToArray())).ToList();
        var gate = new TaskCompletionSource();
        var tasks = plan.Select(async p =>
        {
            await gate.Task;
            var receipts = new List<SubmissionReceiptDto>();
            foreach (var q in p.Quantities) receipts.Add(await p.Client.SubmitAsync(q)); // each operator types sequentially
            return (p.Client, receipts);
        }).ToList();
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        var rows = await host.AllSubmissionsAsync();
        Assert.Equal(150, rows.Count);
        Assert.Equal(plan.Sum(p => p.Quantities.Sum()), rows.Sum(r => r.Quantity));
        AssertFcfsInvariants(rows);
        foreach (var (client, receipts) in results)
        {
            // each operator's own entries keep their typing order
            Assert.Equal(receipts.Select(r => r.Sequence).Order(), receipts.Select(r => r.Sequence));
            var mine = rows.Where(r => r.OperatorId == client.Session.OperatorId).ToList();
            Assert.Equal(10, mine.Count);
            Assert.All(mine, r => Assert.Equal(client.Session.RoomName, r.LocationSnapshot));
        }
    }

    // Scenario 2: 50-request burst
    [Fact]
    public async Task Burst_of_50_near_simultaneous_requests_gets_50_unique_contiguous_sequences()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(50, rooms: 3);
        var clients = await Task.WhenAll(ops.Select(o => host.LoginAsync(o)));
        var before = (await host.AllSubmissionsAsync()).Count;

        var barrier = new Barrier(50);
        var receipts = await Task.WhenAll(clients.Select((c, i) => Task.Run(async () =>
        {
            barrier.SignalAndWait();
            return await c.SubmitAsync(i + 1);
        })));

        Assert.Equal(0, before);
        Assert.Equal(50, receipts.Select(r => r.Sequence).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i), receipts.Select(r => r.Sequence).Order());
        var rows = await host.AllSubmissionsAsync();
        Assert.Equal(50, rows.Count);
        Assert.Equal(Enumerable.Range(1, 50).Sum(), rows.Sum(r => r.Quantity));
        AssertFcfsInvariants(rows);
        // receipts match what was stored
        foreach (var r in receipts) Assert.Equal(r.Quantity, rows.Single(x => x.FcfsSequence == r.Sequence).Quantity);
    }

    // Scenario 11: sequence order equals server admission order when arrival order is controlled
    [Fact]
    public async Task Sequence_follows_server_arrival_order_across_operators()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(3);
        var a = await host.LoginAsync(ops[0]);
        var b = await host.LoginAsync(ops[1]);
        var c = await host.LoginAsync(ops[2]);

        var r1 = await a.SubmitAsync(25);
        var r2 = await c.SubmitAsync(40);
        var r3 = await b.SubmitAsync(15);

        Assert.Equal(r1.Sequence + 1, r2.Sequence);
        Assert.Equal(r2.Sequence + 1, r3.Sequence);
        var rows = await host.AllSubmissionsAsync();
        Assert.Equal(["001", "003", "002"], rows.Select(r => r.OperatorCodeSnapshot));
        Assert.Equal([25, 40, 15], rows.Select(r => r.Quantity));
    }

    // Scenario 19 (+ section 5 examples): deliberate identical quantities are independent records
    [Fact]
    public async Task Consecutive_identical_quantities_create_independent_records()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var c = await host.LoginAsync(op);
        var receipts = new[] { await c.SubmitAsync(25), await c.SubmitAsync(25), await c.SubmitAsync(25), await c.SubmitAsync(40), await c.SubmitAsync(15) };
        Assert.Equal(5, receipts.Select(r => r.Sequence).Distinct().Count());
        Assert.All(receipts, r => Assert.False(r.Duplicate));
        var rows = await host.AllSubmissionsAsync();
        Assert.Equal([25, 25, 25, 40, 15], rows.Select(r => r.Quantity));
    }

    // Scenario 6: duplicate retries (sequential and concurrent) are stored once and return the original result
    [Fact]
    public async Task Retries_with_the_same_request_id_never_duplicate()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(2);
        var c = await host.LoginAsync(ops[0]);
        var id = Guid.NewGuid();

        var first = await c.SubmitAsync(25, id);
        var again = await c.SubmitAsync(25, id);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => c.SubmitAsync(25, id)));

        Assert.False(first.Duplicate);
        Assert.True(again.Duplicate);
        Assert.All(concurrent, r => Assert.Equal(first.Sequence, r.Sequence));
        Assert.Single(await host.AllSubmissionsAsync());

        // Concurrent first submissions of one new request ID (no prior commit): still exactly one row.
        var id2 = Guid.NewGuid();
        var race = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => c.SubmitAsync(30, id2)));
        Assert.Single(race, r => !r.Duplicate);
        Assert.Single(race.Select(r => r.Sequence).Distinct());
        Assert.Equal(2, (await host.AllSubmissionsAsync()).Count);

        // Same ID reused with a different quantity, or by another operator: refused, nothing stored, no leak of the original.
        var otherQty = await c.SubmitRawAsync(id, "26");
        Assert.Equal(HttpStatusCode.Conflict, otherQty.StatusCode);
        var other = await host.LoginAsync(ops[1]);
        var stolen = await other.SubmitRawAsync(id, "25");
        Assert.Equal(HttpStatusCode.Conflict, stolen.StatusCode);
        Assert.Equal(ErrorCodes.RequestIdConflict, (await stolen.ErrorAsync()).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.GetAsync($"/api/submissions/{id}")).StatusCode);
        Assert.Equal(2, (await host.AllSubmissionsAsync()).Count);

        var audits = await host.QueryAsync(db => db.SubmissionAuditEvents.Where(e => e.RequestId == id).ToListAsync());
        Assert.Single(audits, e => e.EventType == SubmissionAuditTypes.Accepted);
        Assert.Equal(21, audits.Count(e => e.EventType == SubmissionAuditTypes.DuplicateRetry));
    }

    // Scenario 8: client loses the connection after the commit, retries with the same ID
    [Fact]
    public async Task Disconnect_after_commit_then_retry_returns_the_committed_result()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var c = await host.LoginAsync(op);
        var coordinator = host.Get<SubmissionCoordinator>();

        // The response is lost: the client gives up while the server is past the commit.
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.AfterCommitHook = async _ =>
        {
            committed.TrySetResult();
            await release.Task;
        };
        var id = Guid.NewGuid();
        var lost = c.SubmitRawAsync(id, "77");
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Committed but not yet acknowledged. The connection drops now: the client never sees this response.
        coordinator.AfterCommitHook = null;
        release.SetResult();
        await Discard(lost);

        var retry = await c.SubmitAsync(77, id);
        Assert.True(retry.Duplicate);
        var rows = await host.AllSubmissionsAsync();
        Assert.Single(rows);
        Assert.Equal(rows[0].FcfsSequence, retry.Sequence);
        // status lookup also works
        var lookup = await c.Http.GetFromJsonAsync<SubmissionReceiptDto>($"/api/submissions/{id}");
        Assert.Equal(retry.Sequence, lookup!.Sequence);
    }

    /// <summary>The client has disconnected: the response (if any) is never seen.</summary>
    private static async Task Discard(Task<HttpResponseMessage> t)
    {
        try { (await t).Dispose(); }
        catch (OperationCanceledException) { }
    }

    // Scenario 9: client disconnects before the commit
    [Fact]
    public async Task Disconnect_before_commit_is_either_committed_once_or_not_at_all()
    {
        var gate = new PauseInterceptor();
        await using var host = new ServerHost(interceptors: [gate]);
        var op = (await host.SeedAsync(1))[0];
        var c = await host.LoginAsync(op);

        // (a) Admitted, then the client vanishes while the commit is still pending: the commit still happens (exactly once).
        gate.Pause();
        var id = Guid.NewGuid();
        var t = c.SubmitRawAsync(id, "12");
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        // The client is gone while the transaction is still open; the commit proceeds regardless.
        gate.Resume();
        await Discard(t);
        await host.Get<QuantityTracker.Infrastructure.Data.DbWriteQueue>().FlushAsync();
        Assert.Single(await host.AllSubmissionsAsync());
        var retry = await c.SubmitAsync(12, id);
        Assert.True(retry.Duplicate);

        // (b) Never reached the server (network dropped the request): nothing stored; the retry stores it once.
        var id2 = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync($"/api/submissions/{id2}")).StatusCode);
        var first = await c.SubmitAsync(13, id2);
        Assert.False(first.Duplicate);
        Assert.Equal(2, (await host.AllSubmissionsAsync()).Count);
    }

    // Scenario 12: database transaction rollback
    [Fact]
    public async Task Failed_transaction_is_not_acknowledged_consumes_no_sequence_and_can_be_retried()
    {
        var poison = new FailingSaveInterceptor(q => q == 13);
        await using var host = new ServerHost(interceptors: [poison]);
        var ops = await host.SeedAsync(3);
        var a = await host.LoginAsync(ops[0]);

        var ok1 = await a.SubmitAsync(10);
        poison.Enabled = true;
        var id = Guid.NewGuid();
        var failed = await a.SubmitRawAsync(id, "13");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        var err = await failed.ErrorAsync();
        Assert.Equal(ErrorCodes.NotCommitted, err.Code);
        Assert.True(err.Retryable);
        Assert.Single(await host.AllSubmissionsAsync()); // rolled back

        // A batch that contains the poisoned item: the others still commit, in order, with no gap.
        var b = await host.LoginAsync(ops[1]);
        var c = await host.LoginAsync(ops[2]);
        var batch = await Task.WhenAll(b.SubmitRawAsync(Guid.NewGuid(), "20"), a.SubmitRawAsync(id, "13"), c.SubmitRawAsync(Guid.NewGuid(), "30"));
        Assert.Equal(HttpStatusCode.OK, batch[0].StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, batch[1].StatusCode);
        Assert.Equal(HttpStatusCode.OK, batch[2].StatusCode);

        poison.Enabled = false;
        var retried = await a.SubmitAsync(13, id);
        Assert.False(retried.Duplicate);
        var rows = await host.AllSubmissionsAsync();
        Assert.Equal(4, rows.Count);
        AssertFcfsInvariants(rows);
        Assert.Equal(ok1.Sequence + 3, retried.Sequence); // later position, never ahead of already committed entries
    }

    // Scenario 15: delayed requests and network jitter
    [Fact]
    public async Task Jittered_concurrent_traffic_keeps_all_invariants()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(20, rooms: 3);
        var clients = await Task.WhenAll(ops.Select(o => host.LoginAsync(o)));
        var expected = 0L;
        var all = await Task.WhenAll(clients.Select((c, i) => Task.Run(async () =>
        {
            var rnd = new Random(i);
            var mine = new List<SubmissionReceiptDto>();
            for (var k = 0; k < 8; k++)
            {
                await Task.Delay(rnd.Next(0, 25)); // jitter
                var q = rnd.Next(1, 1000);
                Interlocked.Add(ref expected, q);
                var id = Guid.NewGuid();
                // occasionally the "network" duplicates the request (retry storm)
                var r = rnd.Next(4) == 0
                    ? (await Task.WhenAll(c.SubmitAsync(q, id), c.SubmitAsync(q, id))).OrderBy(x => x.Duplicate).First()
                    : await c.SubmitAsync(q, id);
                mine.Add(r);
            }
            return mine;
        })));
        var rows = await host.AllSubmissionsAsync();
        Assert.Equal(160, rows.Count);
        Assert.Equal(expected, rows.Sum(r => (long)r.Quantity));
        AssertFcfsInvariants(rows);
        foreach (var mine in all) Assert.Equal(mine.Select(r => r.Sequence).Order(), mine.Select(r => r.Sequence));
    }

    // Section 6: input validation
    [Theory]
    [InlineData("", ErrorCodes.InvalidQuantity)]
    [InlineData("   ", ErrorCodes.InvalidQuantity)]
    [InlineData("0", ErrorCodes.InvalidQuantity)]
    [InlineData("000", ErrorCodes.InvalidQuantity)]
    [InlineData("-5", ErrorCodes.InvalidQuantity)]
    [InlineData("2.5", ErrorCodes.InvalidQuantity)]
    [InlineData("2,5", ErrorCodes.InvalidQuantity)]
    [InlineData("12a", ErrorCodes.InvalidQuantity)]
    [InlineData("1e3", ErrorCodes.InvalidQuantity)]
    [InlineData("+5", ErrorCodes.InvalidQuantity)]
    [InlineData("10000", ErrorCodes.InvalidQuantity)]          // above the default maximum 9999
    [InlineData("2147483648", ErrorCodes.InvalidQuantity)]     // int overflow
    [InlineData("99999999999999999999", ErrorCodes.InvalidQuantity)]
    [InlineData(null, ErrorCodes.InvalidQuantity)]
    public async Task Invalid_quantities_are_rejected_and_never_stored(string? quantity, string code)
    {
        await using var host = new ServerHost();
        var c = await host.LoginAsync((await host.SeedAsync(1))[0]);
        var res = await c.SubmitRawAsync(Guid.NewGuid(), quantity);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(code, (await res.ErrorAsync()).Code);
        Assert.Empty(await host.AllSubmissionsAsync());
        // a valid one afterwards gets sequence 1: rejected input consumed nothing
        Assert.Equal(1, (await c.SubmitAsync(5)).Sequence);
    }

    [Fact]
    public async Task Numeric_json_quantity_and_configurable_maximum()
    {
        await using var host = new ServerHost();
        var c = await host.LoginAsync((await host.SeedAsync(1))[0]);
        var admin = await host.AdminAsync();
        var s = await admin.GetAsync<ServerSettingsDto>("/api/admin/settings");
        (await admin.PutAsync("/api/admin/settings", s with { MaxQuantity = 50 })).EnsureSuccessStatusCode();

        var json = await c.SendAsync(HttpMethod.Post, "/api/submissions", new { requestId = Guid.NewGuid(), quantity = 42 });
        Assert.Equal(HttpStatusCode.OK, json.StatusCode);
        var tooBig = await c.SubmitRawAsync(Guid.NewGuid(), "51");
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);
        Assert.Contains("50", (await tooBig.ErrorAsync()).Message);
        var bad = await c.SendAsync(HttpMethod.Post, "/api/submissions", new { requestId = "not-a-guid", quantity = "5" });
        Assert.Equal(ErrorCodes.InvalidRequestId, (await bad.ErrorAsync()).Code);
        var empty = await c.SendAsync(HttpMethod.Post, "/api/submissions", new { requestId = Guid.Empty, quantity = "5" });
        Assert.Equal(ErrorCodes.InvalidRequestId, (await empty.ErrorAsync()).Code);
    }

    [Fact]
    public async Task Operator_and_room_in_the_request_body_are_ignored()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(2);
        var a = await host.LoginAsync(ops[0]);
        var res = await a.SendAsync(HttpMethod.Post, "/api/submissions",
            new { requestId = Guid.NewGuid(), quantity = "9", operatorId = ops[1].Id, operatorNumber = ops[1].Number, roomId = ops[1].RoomId });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var row = Assert.Single(await host.AllSubmissionsAsync());
        Assert.Equal(ops[0].Id, row.OperatorId);
        Assert.Equal(ops[0].RoomId, row.RoomId);
        Assert.Equal(SubmissionSourceType.Web, row.SourceType);
    }

    [Fact]
    public async Task Operator_summary_shows_only_own_today_totals_and_recent()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(2);
        var a = await host.LoginAsync(ops[0]);
        var b = await host.LoginAsync(ops[1]);
        await a.SubmitAsync(10);
        await b.SubmitAsync(99);
        await a.SubmitAsync(5);
        var s = await a.Http.GetFromJsonAsync<OperatorSummaryDto>("/api/me/summary");
        Assert.Equal(2, s!.TodayCount);
        Assert.Equal(15, s.TodayQuantity);
        Assert.Equal([5, 10], s.Recent.Select(r => r.Quantity));
    }
}

/// <summary>Blocks the submission transaction at SaveChanges until resumed (to act while a commit is pending).</summary>
public sealed class PauseInterceptor : SaveChangesInterceptor
{
    private volatile TaskCompletionSource? _gate;
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Reached => _reached.Task;
    public void Pause() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Resume() => _gate?.TrySetResult();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (_gate is { } g && eventData.Context!.ChangeTracker.Entries<Submission>().Any(e => e.State == EntityState.Added))
        {
            _reached.TrySetResult();
            await g.Task;
            _gate = null;
        }
        return result;
    }
}

/// <summary>Throws on SaveChanges when a new submission matches the predicate (simulated disk/database failure).</summary>
public sealed class FailingSaveInterceptor(Func<int, bool> poisoned) : SaveChangesInterceptor
{
    public volatile bool Enabled;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (Enabled && eventData.Context!.ChangeTracker.Entries<Submission>().Any(e => e.State == EntityState.Added && poisoned(e.Entity.Quantity)))
            throw new IOException("Simulated disk I/O error");
        return ValueTask.FromResult(result);
    }
}
