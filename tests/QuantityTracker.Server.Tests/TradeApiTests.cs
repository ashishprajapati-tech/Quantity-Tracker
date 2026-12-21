using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using QuantityTracker.Contracts;
using QuantityTracker.Core.Models;
using QuantityTracker.Server.Services;

namespace QuantityTracker.Server.Tests;

/// <summary>Trades over the network API: entries refused without a running trade, Accept / Reject, accept-all cut-off, roles.</summary>
public class TradeApiTests
{
    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met in time");
            await Task.Delay(25);
        }
    }

    private static async Task<TradeDto> Read(HttpResponseMessage res)
    {
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return (await res.Content.ReadFromJsonAsync<TradeDto>())!;
    }

    [Fact]
    public async Task Entries_are_refused_until_a_trade_is_started_and_after_it_ends()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1, startTrade: false))[0];
        var admin = await host.AdminAsync();
        var client = await host.LoginAsync(op);
        Assert.False(client.Session.Trade!.Running);

        var refused = await client.SubmitRawAsync(Guid.NewGuid(), "12");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(ErrorCodes.NoTradeRunning, (await refused.ErrorAsync()).Code);
        Assert.Empty(await host.AllSubmissionsAsync());
        Assert.True(await host.QueryAsync(db => db.SubmissionAuditEvents.AnyAsync(e => e.EventType == SubmissionAuditTypes.RejectedAtCommit && e.Details!.Contains(ErrorCodes.NoTradeRunning))));

        var trade = await Read(await admin.PostAsync("/api/admin/trades", new SaveTradeRequest("Lot 7", null)));
        Assert.Equal("Draft", trade.Status);
        trade = await Read(await admin.PostAsync($"/api/admin/trades/{trade.Id}/start", new { }));
        Assert.Equal("Running", trade.Status);
        var view = await client.Http.GetFromJsonAsync<OperatorTradeDto>("/api/trade");
        Assert.Equal(new OperatorTradeDto(true, "Lot 7"), view);

        var receipt = await client.SubmitAsync(12);
        Assert.Equal(trade.Id, (await host.AllSubmissionsAsync()).Single(s => s.FcfsSequence == receipt.Sequence).TradeId);

        // a second trade cannot start while one is running
        var other = await Read(await admin.PostAsync("/api/admin/trades", new SaveTradeRequest("Lot 8", null)));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"/api/admin/trades/{other.Id}/start", new { })).StatusCode);

        // ending with an entry still pending is allowed; then entries are refused again
        var ended = await Read(await admin.PostAsync($"/api/admin/trades/{trade.Id}/end", new { }));
        Assert.Equal("Closed", ended.Status);
        Assert.Equal(1, ended.Totals!.PendingCount);
        Assert.Equal(HttpStatusCode.Conflict, (await client.SubmitRawAsync(Guid.NewGuid(), "3")).StatusCode);
        Assert.False((await client.Http.GetFromJsonAsync<OperatorTradeDto>("/api/trade"))!.Running);
    }

    [Fact]
    public async Task Accept_all_stops_at_the_sequence_the_admin_saw_and_is_broadcast_as_one_batch()
    {
        await using var host = new ServerHost();
        var ops = await host.SeedAsync(3);
        var admin = await host.AdminAsync();
        var tradeId = (await host.QueryAsync(db => db.Trades.SingleAsync(t => t.Status == TradeStatus.Running))).Id;
        await using var hub = await host.ConnectDashboardAsync(admin);
        var batches = new ConcurrentQueue<SubmissionsProcessedDto>();
        hub.On<SubmissionsProcessedDto>(HubEvents.SubmissionsProcessed, batches.Enqueue);

        var clients = await Task.WhenAll(ops.Select(o => host.LoginAsync(o)));
        foreach (var c in clients) await c.SubmitAsync(10);
        var seen = await admin.GetAsync<QueueSnapshotDto>("/api/admin/queue");
        var late = await clients[0].SubmitAsync(99); // arrives after the admin's screen was drawn

        // "all" without the high-water mark is refused
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/admin/submissions/process", new ProcessSubmissionsRequest("accept", null, All: true, TradeId: tradeId))).StatusCode);

        var res = await admin.PostAsync("/api/admin/submissions/process", new ProcessSubmissionsRequest("accept", null, All: true, TradeId: tradeId, UpToSequence: seen.LastSequence));
        var result = (await res.Content.ReadFromJsonAsync<ProcessResultDto>())!;
        Assert.Equal(new ProcessResultDto(3, "Accepted"), result);

        await WaitUntil(() => !batches.IsEmpty);
        var batch = Assert.Single(batches);
        Assert.Equal(seen.Items.Select(i => i.Sequence).Order(), batch.Sequences.Order());
        Assert.Equal("Accepted", batch.Status);

        var rows = await host.AllSubmissionsAsync();
        Assert.Equal(SubmissionStatus.Pending, rows.Single(r => r.FcfsSequence == late.Sequence).Status);
        Assert.All(rows.Where(r => r.FcfsSequence <= seen.LastSequence), r => Assert.Equal(SubmissionStatus.Done, r.Status));

        var totals = await admin.GetAsync<TradeTotalsDto>($"/api/admin/trades/totals?tradeId={tradeId}");
        Assert.Equal(new TradeTotalsDto(4, 129, 1, 99, 3, 30, 0, 0), totals);
    }

    [Fact]
    public async Task Reject_works_only_when_enabled_in_settings()
    {
        await using var host = new ServerHost();
        var op = (await host.SeedAsync(1))[0];
        var admin = await host.AdminAsync();
        var client = await host.LoginAsync(op);
        var r1 = await client.SubmitAsync(5);
        var r2 = await client.SubmitAsync(6);
        var ids = (await host.AllSubmissionsAsync()).Select(s => s.Id).ToList();

        Assert.False((await admin.GetAsync<UiSettings>("/api/admin/ui-settings")).RejectEnabled);
        var off = await admin.PostAsync("/api/admin/submissions/process", new ProcessSubmissionsRequest("reject", [ids[0]]));
        Assert.Equal(HttpStatusCode.BadRequest, off.StatusCode);

        var settings = host.Get<AdminService>().GetSettings();
        (await admin.PutAsync("/api/admin/settings", settings with { RejectEnabled = true })).EnsureSuccessStatusCode();
        Assert.True((await admin.GetAsync<UiSettings>("/api/admin/ui-settings")).RejectEnabled);

        var on = await admin.PostAsync("/api/admin/submissions/process", new ProcessSubmissionsRequest("reject", [ids[0]]));
        Assert.Equal(new ProcessResultDto(1, "Rejected"), await on.Content.ReadFromJsonAsync<ProcessResultDto>());
        // processing again (another admin, double click) changes nothing
        var again = await admin.PostAsync("/api/admin/submissions/process", new ProcessSubmissionsRequest("accept", ids));
        Assert.Equal(1, (await again.Content.ReadFromJsonAsync<ProcessResultDto>())!.Changed);

        var rows = await host.AllSubmissionsAsync();
        Assert.Equal((SubmissionStatus.Rejected, SubmissionStatus.Done), (rows[0].Status, rows[1].Status));
        Assert.All(rows, r => Assert.Equal(admin.Session.UserName, r.ProcessedBy));
        Assert.Contains(await host.QueryAsync(db => db.SubmissionAuditEvents.Select(e => e.EventType).ToListAsync()), t => t == SubmissionAuditTypes.RejectedByAdmin);

        var rejected = await admin.GetAsync<PagedResult<QueueItemDto>>("/api/admin/submissions?status=Rejected");
        Assert.Equal([r1.Sequence], rejected.Items.Select(i => i.Sequence));
        Assert.Equal("Rejected", rejected.Items[0].Status);
        _ = r2;
    }

    [Fact]
    public async Task Only_administrators_create_start_and_end_trades()
    {
        await using var host = new ServerHost();
        await host.SeedAsync(1, startTrade: false);
        var supervisor = await host.AdminAsync(AdminRoles.Supervisor);
        var admin = await host.AdminAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await supervisor.PostAsync("/api/admin/trades", new SaveTradeRequest("X", null))).StatusCode);
        var trade = await Read(await admin.PostAsync("/api/admin/trades", new SaveTradeRequest("X", null)));
        Assert.Equal(HttpStatusCode.Forbidden, (await supervisor.PostAsync($"/api/admin/trades/{trade.Id}/start", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supervisor.PutAsync("/api/admin/trade-fields", Array.Empty<TradeFieldDto>())).StatusCode);

        // supervisors can see trades and totals
        var list = await supervisor.GetAsync<List<TradeDto>>("/api/admin/trades");
        Assert.Equal(trade.Id, Assert.Single(list).Id);
        Assert.Equal(0, (await supervisor.GetAsync<TradeTotalsDto>($"/api/admin/trades/totals?tradeId={trade.Id}")).Entries);
    }

    [Fact]
    public async Task Trade_fields_defined_by_the_admin_are_required_on_new_trades()
    {
        await using var host = new ServerHost();
        await host.SeedAsync(1, startTrade: false);
        var admin = await host.AdminAsync();
        (await admin.PutAsync("/api/admin/trade-fields", new[]
        {
            new TradeFieldDto("Buyer", "Text", true, null),
            new TradeFieldDto("Grade", "Dropdown", false, ["A", "B"]),
        })).EnsureSuccessStatusCode();

        var missing = await admin.PostAsync("/api/admin/trades", new SaveTradeRequest("Lot", new Dictionary<string, string?>()));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        var badOption = await admin.PostAsync("/api/admin/trades", new SaveTradeRequest("Lot", new Dictionary<string, string?> { ["Buyer"] = "Acme", ["Grade"] = "Z" }));
        Assert.Equal(HttpStatusCode.BadRequest, badOption.StatusCode);

        var ok = await Read(await admin.PostAsync("/api/admin/trades", new SaveTradeRequest("Lot", new Dictionary<string, string?> { ["Buyer"] = "Acme", ["Grade"] = "A" })));
        Assert.Equal([("Buyer", "Acme"), ("Grade", "A")], ok.Fields.Select(f => (f.Label, f.Value)));
    }

    private sealed record UiSettings(bool RejectEnabled);
}
