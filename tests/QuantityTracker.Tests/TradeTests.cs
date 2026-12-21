using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;

namespace QuantityTracker.Tests;

/// <summary>Trades in standalone (USB numpad) mode: lifecycle, discarding without a trade, Accept / Reject, totals and reports.</summary>
public class TradeTests
{
    private static Dictionary<string, string?> NoValues => [];

    [Fact]
    public async Task Numpad_entry_without_a_running_trade_is_discarded_and_reported()
    {
        await using var h = await TestHarness.CreateAsync(startTrade: false);
        var (sim, dev, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");

        h.Source.Type(sim, "25\n");
        await h.SettleAsync();

        Assert.Empty(await h.AllSubmissionsAsync());
        lock (h.Notices)
            Assert.Contains(h.Notices, n => n.Severity == NoticeSeverity.Error && n.DeviceId == dev.Id && n.Message.Contains("No trade is running"));
        var events = await h.Devices.GetRecentEventsAsync(20, dev.Id);
        Assert.Contains(events, e => e.EventType == DeviceEventType.InputRejected && e.Details!.Contains("25"));

        // once a trade is started, the next entry is recorded against it
        var trade = await h.StartTradeAsync("Morning");
        h.Source.Type(sim, "30\n");
        await h.SettleAsync();
        var saved = Assert.Single(await h.AllSubmissionsAsync());
        Assert.Equal((30, trade.Id), (saved.Quantity, saved.TradeId));
    }

    [Fact]
    public async Task Only_one_trade_runs_at_a_time_and_ending_is_not_blocked_by_pending_entries()
    {
        await using var h = await TestHarness.CreateAsync(startTrade: false);
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var first = await h.StartTradeAsync("First");
        var second = await h.Trades.CreateAsync(new TradeInput("Second", NoValues), "tester");

        await Assert.ThrowsAsync<DomainValidationException>(() => h.Trades.StartAsync(second.Id, "tester"));

        h.Source.Type(sim, "10\n");
        await h.SettleAsync();
        var closed = await h.Trades.CloseAsync(first.Id, "tester"); // one entry still pending: allowed
        Assert.Equal(TradeStatus.Closed, closed.Status);
        Assert.NotNull(closed.ClosedAtUtc);
        await Assert.ThrowsAsync<DomainValidationException>(() => h.Trades.StartAsync(first.Id, "tester")); // closed for good

        var running = await h.Trades.StartAsync(second.Id, "tester");
        Assert.Equal(TradeStatus.Running, running.Status);
        Assert.Equal(second.Id, (await h.Trades.GetRunningAsync())!.Id);

        // a draft without entries can be deleted; a trade with entries cannot
        var draft = await h.Trades.CreateAsync(new TradeInput("Draft", NoValues), "tester");
        await h.Trades.DeleteAsync(draft.Id, "tester");
        Assert.Null(await h.Trades.GetAsync(draft.Id));
        await Assert.ThrowsAsync<DomainValidationException>(() => h.Trades.DeleteAsync(first.Id, "tester"));
    }

    [Fact]
    public async Task Entries_can_be_accepted_after_the_trade_has_ended_and_the_time_is_recorded()
    {
        await using var h = await TestHarness.CreateAsync(startTrade: false);
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var trade = await h.StartTradeAsync();
        h.Source.Type(sim, "10\n");
        await h.SettleAsync();
        await h.Trades.CloseAsync(trade.Id, "tester");

        var entry = Assert.Single(await h.AllSubmissionsAsync());
        var before = DateTime.UtcNow.AddSeconds(-1);
        Assert.Equal(1, await h.SubmissionService.ProcessAsync([entry.Id], SubmissionStatus.Done));

        var accepted = Assert.Single(await h.AllSubmissionsAsync());
        Assert.Equal(SubmissionStatus.Done, accepted.Status);
        Assert.Equal("Accepted", SubmissionStatusText.Display(accepted.Status));
        Assert.Equal("tester", accepted.ProcessedBy);
        Assert.InRange(accepted.ProcessedAtUtc!.Value, before, DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task Accept_all_takes_only_the_chosen_trade_up_to_the_sequence_seen()
    {
        await using var h = await TestHarness.CreateAsync(startTrade: false);
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var t1 = await h.StartTradeAsync("T1");
        foreach (var q in new[] { "1", "2" }) { h.Source.Type(sim, q + "\n"); await h.SettleAsync(); }
        await h.Trades.CloseAsync(t1.Id, "tester");
        var t2 = await h.StartTradeAsync("T2");
        foreach (var q in new[] { "3", "4", "5" }) { h.Source.Type(sim, q + "\n"); await h.SettleAsync(); }

        var all = await h.AllSubmissionsAsync();
        var seen = all.Where(s => s.TradeId == t2.Id).OrderBy(s => s.FcfsSequence).ToList();
        var upTo = seen[1].FcfsSequence; // the admin's screen showed only the first two entries of T2

        Assert.Equal(2, await h.SubmissionService.ProcessTradeAsync(t2.Id, upTo, SubmissionStatus.Done));

        all = await h.AllSubmissionsAsync();
        Assert.All(all.Where(s => s.TradeId == t1.Id), s => Assert.Equal(SubmissionStatus.Pending, s.Status)); // other trade untouched
        Assert.Equal([SubmissionStatus.Done, SubmissionStatus.Done, SubmissionStatus.Pending],
            all.Where(s => s.TradeId == t2.Id).OrderBy(s => s.FcfsSequence).Select(s => s.Status));

        // again: nothing left up to that sequence
        Assert.Equal(0, await h.SubmissionService.ProcessTradeAsync(t2.Id, upTo, SubmissionStatus.Done));
    }

    [Fact]
    public async Task Reject_and_accept_change_only_pending_entries_and_totals_follow()
    {
        await using var h = await TestHarness.CreateAsync(startTrade: false);
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var trade = await h.StartTradeAsync();
        foreach (var q in new[] { "10", "20", "30" }) { h.Source.Type(sim, q + "\n"); await h.SettleAsync(); }
        var all = await h.AllSubmissionsAsync();

        IReadOnlyCollection<long>? published = null;
        SubmissionStatus? publishedStatus = null;
        h.Events.SubmissionsProcessed += (ids, st) => { published = ids; publishedStatus = st; };

        Assert.Equal(1, await h.SubmissionService.ProcessAsync([all[0].Id], SubmissionStatus.Rejected));
        Assert.Equal([all[0].Id], published);
        Assert.Equal(SubmissionStatus.Rejected, publishedStatus);
        // a rejected entry cannot be accepted afterwards, and accepting twice changes nothing
        Assert.Equal(1, await h.SubmissionService.ProcessAsync([all[0].Id, all[1].Id], SubmissionStatus.Done));
        Assert.Equal(0, await h.SubmissionService.ProcessAsync([all[1].Id], SubmissionStatus.Done));

        var totals = await h.Trades.GetTotalsAsync(trade.Id);
        Assert.Equal(new TradeTotals(3, 60, 1, 30, 1, 20, 1, 10), totals);
        Assert.Equal(TradeTotals.Empty, await h.Trades.GetTotalsAsync(null));
    }

    [Fact]
    public async Task Custom_trade_fields_are_validated()
    {
        var settings = new AppSettings
        {
            TradeFields =
            [
                new("Buyer", TradeFieldType.Text, Required: true),
                new("Rate", TradeFieldType.Number),
                new("Grade", TradeFieldType.Dropdown, Options: ["A", "B"]),
                new("Date", TradeFieldType.Date),
            ],
        };
        await using var h = await TestHarness.CreateAsync(settings: settings, startTrade: false);

        Task<Trade> Create(Dictionary<string, string?> v) => h.Trades.CreateAsync(new TradeInput("Lot 1", v), "tester");

        await Assert.ThrowsAsync<DomainValidationException>(() => Create([]));                                           // required missing
        await Assert.ThrowsAsync<DomainValidationException>(() => Create(new() { ["Buyer"] = "X", ["Rate"] = "abc" }));   // not a number
        await Assert.ThrowsAsync<DomainValidationException>(() => Create(new() { ["Buyer"] = "X", ["Grade"] = "C" }));    // not an option
        await Assert.ThrowsAsync<DomainValidationException>(() => Create(new() { ["Buyer"] = "X", ["Date"] = "31-31-2026" }));
        await Assert.ThrowsAsync<DomainValidationException>(() => h.Trades.CreateAsync(new TradeInput("  ", new Dictionary<string, string?> { ["Buyer"] = "X" }), "tester"));

        var t = await Create(new() { ["Buyer"] = "Acme", ["Rate"] = "12.5", ["Grade"] = "B", ["Date"] = "2026-12-20" });
        var stored = (await h.Trades.GetAsync(t.Id))!.Fields;
        Assert.Equal(["Buyer", "Rate", "Grade", "Date"], stored.Select(f => f.Label));
        Assert.Equal("Acme", stored[0].Value);
        Assert.Equal("B", stored[2].Value);
    }

    [Fact]
    public async Task Reports_filter_by_trade_and_the_trade_wise_report_lists_each_trade()
    {
        await using var h = await TestHarness.CreateAsync(settings: new AppSettings { TradeFields = [new("Buyer")] }, startTrade: false);
        var a = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var b = await h.AddNumpadAsync("USB-02", 1, 2, "Operator B");
        var t1 = await h.StartTradeAsync("T1", new Dictionary<string, string?> { ["Buyer"] = "Acme" });
        h.Source.Type(a.Sim, "10\n"); await h.SettleAsync();
        h.Source.Type(b.Sim, "5\n"); await h.SettleAsync();
        await h.Trades.CloseAsync(t1.Id, "tester");
        var t2 = await h.StartTradeAsync("T2");
        h.Source.Type(a.Sim, "100\n"); await h.SettleAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var byOperator = await h.Reporting.GenerateAsync(new ReportRequest(ReportType.OperatorWise, today, today, TradeId: t1.Id));
        var cols = byOperator.Columns.ToList();
        Assert.Equal(10L, byOperator.Rows.Single(r => (string?)r[0] == "Operator A")[cols.IndexOf("Total Quantity")]);
        Assert.Equal(15L, byOperator.Rows.Single(r => (string?)r[0] == "TOTAL")[cols.IndexOf("Total Quantity")]);

        var tradeWise = await h.Reporting.GenerateAsync(new ReportRequest(ReportType.TradeWise, today, today));
        cols = tradeWise.Columns.ToList();
        Assert.Contains("Buyer", cols);
        var r1 = tradeWise.Rows.Single(r => (string?)r[1] == "T1");
        Assert.Equal("Acme", r1[cols.IndexOf("Buyer")]);
        Assert.Equal(15L, r1[cols.IndexOf("Total Quantity")]);
        Assert.Equal(100L, tradeWise.Rows.Single(r => (string?)r[1] == "T2")[cols.IndexOf("Total Quantity")]);
        Assert.Equal(t2.Id, tradeWise.Rows.Single(r => (string?)r[1] == "T2")[0]);
    }
}
