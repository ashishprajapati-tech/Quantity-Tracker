using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Infrastructure.Services;

namespace QuantityTracker.Tests;

/// <summary>
/// The trade flow: a trade is always open, entries go to it, one Submit accepts its entries, records the time and user, and opens
/// the next trade, named by Settings → Trade naming.
/// </summary>
public class TradeTests
{
    private static AppSettings Naming(TradeNaming n) => new() { TradeNaming = n };

    [Fact]
    public async Task Entries_go_to_the_open_trade_which_is_opened_automatically()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");

        h.Source.Type(sim, "25\n");
        await h.SettleAsync();

        var open = await h.Trades.GetOpenAsync();
        Assert.Equal(TradeStatus.Open, open.Status);
        Assert.Equal($"T-{DateTime.Now:yyMMdd}-01", open.Name); // default pattern T-{yy}{MM}{dd}-{n:2}
        var saved = Assert.Single(await h.AllSubmissionsAsync());
        Assert.Equal((25, open.Id, SubmissionStatus.Pending), (saved.Quantity, saved.TradeId, saved.Status));
        Assert.Equal(open.Id, (await h.Trades.GetOpenAsync()).Id); // asking again does not open another
    }

    [Fact]
    public async Task Submit_accepts_every_entry_records_time_and_user_and_opens_the_next_trade()
    {
        await using var h = await TestHarness.CreateAsync();
        var a = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var b = await h.AddNumpadAsync("USB-02", 1, 2, "Operator B");
        h.Source.Type(a.Sim, "10\n"); await h.SettleAsync();
        h.Source.Type(b.Sim, "5\n"); await h.SettleAsync();
        h.Source.Type(a.Sim, "20\n"); await h.SettleAsync();

        var open = await h.Trades.GetOpenAsync();
        var byOperator = await h.Trades.GetOperatorTotalsAsync(open.Id);
        Assert.Equal([("Operator A", 2, 30L), ("Operator B", 1, 5L)], byOperator.Select(o => (o.Operator, o.Entries, o.Quantity)));

        var changed = new List<Trade>();
        h.Trades.Changed += changed.Add;
        IReadOnlyCollection<long>? accepted = null;
        h.Events.SubmissionsProcessed += (ids, _) => accepted = ids;

        var before = DateTime.UtcNow.AddSeconds(-1);
        var r = await h.Trades.SubmitAsync(open.Id, "alice");
        var after = DateTime.UtcNow.AddSeconds(1);

        Assert.NotNull(r);
        Assert.Equal(new TradeTotals(3, 35), r.Totals);
        Assert.Equal(TradeStatus.Submitted, r.Submitted.Status);
        Assert.Equal("alice", r.Submitted.SubmittedBy);
        Assert.InRange(r.Submitted.SubmittedAtUtc!.Value, before, after);
        Assert.Equal(TradeStatus.Open, r.Opened.Status);
        Assert.NotEqual(open.Id, r.Opened.Id);
        Assert.Equal($"T-{DateTime.Now:yyMMdd}-02", r.Opened.Name);
        Assert.Equal([open.Id, r.Opened.Id], changed.Select(t => t.Id));
        Assert.Equal(3, accepted!.Count);

        var all = await h.AllSubmissionsAsync();
        Assert.All(all, s => Assert.Equal((SubmissionStatus.Done, "alice"), (s.Status, s.ProcessedBy)));
        Assert.All(all, s => Assert.InRange(s.ProcessedAtUtc!.Value, before, after));

        // the stored trade keeps the submit time to the second and the user
        var stored = (await h.Trades.GetAsync(open.Id))!;
        Assert.Equal((TradeStatus.Submitted, "alice"), (stored.Status, stored.SubmittedBy));
        Assert.Equal(r.Submitted.SubmittedAtUtc!.Value.ToString("yyyy-MM-dd HH:mm:ss"), stored.SubmittedAtUtc!.Value.ToString("yyyy-MM-dd HH:mm:ss"));

        // the next entry goes to the new trade and stays pending
        h.Source.Type(b.Sim, "7\n"); await h.SettleAsync();
        var next = (await h.AllSubmissionsAsync()).Last();
        Assert.Equal((7, r.Opened.Id, SubmissionStatus.Pending), (next.Quantity, next.TradeId, next.Status));
        Assert.Equal(new TradeTotals(1, 7), await h.Trades.GetTotalsAsync(r.Opened.Id));
        Assert.Equal(open.Id, (await h.Trades.GetLastSubmittedAsync())!.Id);
    }

    [Fact]
    public async Task An_empty_trade_cannot_be_submitted_and_a_second_click_does_nothing()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var open = await h.Trades.GetOpenAsync();

        await Assert.ThrowsAsync<DomainValidationException>(() => h.Trades.SubmitAsync(open.Id, "tester"));
        Assert.Equal(open.Id, (await h.Trades.GetOpenAsync()).Id); // still open

        h.Source.Type(sim, "3\n"); await h.SettleAsync();
        var results = await Task.WhenAll(h.Trades.SubmitAsync(open.Id, "tester"), h.Trades.SubmitAsync(open.Id, "tester"));
        Assert.Single(results, x => x is not null);
        Assert.Null(await h.Trades.SubmitAsync(open.Id, "tester"));

        var trades = await h.Trades.QueryAsync(new TradeQuery());
        Assert.Equal(2, trades.Count); // the submitted one and exactly one new open trade
        Assert.Single(trades, t => t.Trade.Status == TradeStatus.Open);
    }

    [Fact]
    public async Task Pattern_names_count_from_the_start_number_and_a_new_rule_starts_again()
    {
        var naming = new TradeNaming { Pattern = "Lot {n}", CounterStart = 5 };
        await using var h = await TestHarness.CreateAsync(settings: Naming(naming));
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");

        var names = new List<string> { (await h.Trades.GetOpenAsync()).Name };
        for (var i = 0; i < 2; i++)
        {
            h.Source.Type(sim, "1\n");
            names.Add((await h.SubmitOpenTradeAsync()).Opened.Name);
        }
        Assert.Equal(["Lot 5", "Lot 6", "Lot 7"], names);

        // a changed rule applies from the next trade; the open one keeps its name
        await h.Settings.SaveAsync(h.Settings.Current with { TradeNaming = naming with { Pattern = "B-{n:3}", CounterStart = 1 } });
        Assert.Equal("Lot 7", (await h.Trades.GetOpenAsync()).Name);
        h.Source.Type(sim, "1\n");
        Assert.Equal("B-001", (await h.SubmitOpenTradeAsync()).Opened.Name);
    }

    [Theory]
    [InlineData(TradeListEnd.Repeat, new[] { "Lot A", "Lot B", "Lot A-2", "Lot B-2", "Lot A-3" })]
    [InlineData(TradeListEnd.Numbers, new[] { "Lot A", "Lot B", "Trade 3", "Trade 4", "Trade 5" })]
    public async Task A_fixed_list_is_used_in_order_and_then_repeats_or_continues_with_numbers(TradeListEnd end, string[] expected)
    {
        var naming = new TradeNaming { Mode = TradeNamingMode.List, Names = ["Lot A", " Lot B ", ""], WhenListEnds = end };
        await using var h = await TestHarness.CreateAsync(settings: Naming(naming));
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");

        var names = new List<string> { (await h.Trades.GetOpenAsync()).Name };
        for (var i = 1; i < expected.Length; i++)
        {
            h.Source.Type(sim, "1\n");
            names.Add((await h.SubmitOpenTradeAsync()).Opened.Name);
        }
        Assert.Equal(expected, names);
        Assert.Equal(expected.Skip(1).Take(3), TradeNames.Preview(h.Settings.Current.TradeNaming, null, DateTime.Now, 4).Skip(1).Take(3));
    }

    [Theory]
    [InlineData(true, "D1")]
    [InlineData(false, "D3")]
    public async Task Daily_reset_starts_the_counter_again_on_a_new_day(bool resetDaily, string expectedTomorrow)
    {
        await using var h = await TestHarness.CreateAsync(settings: Naming(new TradeNaming { Pattern = "D{n}", ResetDaily = resetDaily }));
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        Assert.Equal("D1", (await h.Trades.GetOpenAsync()).Name);
        h.Source.Type(sim, "1\n");
        Assert.Equal("D2", (await h.SubmitOpenTradeAsync()).Opened.Name);

        h.Clock.Offset = TimeSpan.FromDays(1);
        h.Source.Type(sim, "1\n");
        Assert.Equal(expectedTomorrow, (await h.SubmitOpenTradeAsync()).Opened.Name);
    }

    [Theory]
    [InlineData("Trade")]          // no counter
    [InlineData("T-{n}-{hh}")]     // unknown part
    [InlineData("   ")]
    public async Task An_invalid_pattern_is_refused(string pattern)
    {
        await using var h = await TestHarness.CreateAsync();
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            h.Settings.SaveAsync(h.Settings.Current with { TradeNaming = new TradeNaming { Pattern = pattern } }));
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            h.Settings.SaveAsync(h.Settings.Current with { TradeNaming = new TradeNaming { Mode = TradeNamingMode.List, Names = [" ", ""] } }));
        Assert.Equal(TradeNaming.DefaultPattern, h.Settings.Current.TradeNaming.Pattern);
    }

    [Fact]
    public async Task Naming_settings_survive_a_restart()
    {
        var naming = new TradeNaming { Mode = TradeNamingMode.List, Names = ["North", "South"], WhenListEnds = TradeListEnd.Numbers, ResetDaily = false };
        var h = await TestHarness.CreateAsync(settings: Naming(naming) with { NavCollapsed = true });
        await using var h2 = await h.RestartAsync(); // stops h; h2 deletes the database file
        Assert.Equal(naming, h2.Settings.Current.TradeNaming);
        Assert.True(h2.Settings.Current.NavCollapsed);
    }

    [Fact]
    public async Task The_trade_report_filters_by_date_name_operator_numpad_and_submitter()
    {
        await using var h = await TestHarness.CreateAsync(settings: Naming(new TradeNaming { Pattern = "T{n}", ResetDaily = false }));
        var a = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var b = await h.AddNumpadAsync("USB-02", 1, 2, "Operator B");
        h.Source.Type(a.Sim, "10\n"); await h.SettleAsync();
        h.Source.Type(b.Sim, "5\n"); await h.SettleAsync();
        var t1 = (await h.SubmitOpenTradeAsync("alice")).Submitted;
        h.Source.Type(a.Sim, "100\n"); await h.SettleAsync();
        var t2 = (await h.SubmitOpenTradeAsync("bob")).Submitted;
        h.Source.Type(b.Sim, "1\n"); await h.SettleAsync();
        var t3 = await h.Trades.GetOpenAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var all = await h.Trades.QueryAsync(new TradeQuery { From = today, To = today });
        Assert.Equal([t3.Id, t2.Id, t1.Id], all.Select(t => t.Trade.Id)); // newest first, the open trade included
        Assert.Equal([1L, 100L, 15L], all.Select(t => t.Totals.Quantity));

        Assert.Empty(await h.Trades.QueryAsync(new TradeQuery { From = today.AddDays(-3), To = today.AddDays(-1) }));
        Assert.Equal([t1.Id], (await h.Trades.QueryAsync(new TradeQuery { SubmittedBy = "alice" })).Select(t => t.Trade.Id));
        Assert.Equal([t2.Id], (await h.Trades.QueryAsync(new TradeQuery { Name = "T2" })).Select(t => t.Trade.Id));
        Assert.Contains((await h.Trades.QueryAsync(new TradeQuery { Name = "#" + t1.Id })), t => t.Trade.Id == t1.Id);

        // operator / numpad filters keep only trades with their entries, and count only those entries
        var forB = await h.Trades.QueryAsync(new TradeQuery { OperatorId = b.Operator.Id });
        Assert.Equal([(t3.Id, 1L), (t1.Id, 5L)], forB.Select(t => (t.Trade.Id, t.Totals.Quantity)));
        var forUsb1 = await h.Trades.QueryAsync(new TradeQuery { DeviceId = a.Device.Id });
        Assert.Equal([(t2.Id, 100L), (t1.Id, 10L)], forUsb1.Select(t => (t.Trade.Id, t.Totals.Quantity)));

        Assert.Equal(["alice", "bob"], await h.Trades.GetSubmittersAsync());
        await Assert.ThrowsAsync<DomainValidationException>(() => h.Trades.QueryAsync(new TradeQuery { From = today, To = today.AddDays(-1) }));

        // CSV: times to the second
        var dir = Path.Combine(Path.GetTempPath(), "qt-csv-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = await new CsvExporter().WriteTradesAsync(dir, all, simulation: true);
            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal("Trade ID,Trade,Status,Opened At,Submitted At,Submitted By,Entries,Quantity", lines[0].TrimStart('\uFEFF'));
            var row1 = lines.Single(l => l.StartsWith(t1.Id + ",T1,"));
            Assert.Contains(CsvExporter.LocalSeconds(t1.SubmittedAtUtc!.Value) + ",alice,2,15", row1);
            Assert.Matches(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}", row1);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
