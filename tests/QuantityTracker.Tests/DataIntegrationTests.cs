using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Core.Simulation;
using QuantityTracker.Infrastructure.Services;

namespace QuantityTracker.Tests;

public class DataIntegrationTests
{
    // Test 13
    [Fact]
    public async Task Operator_reassignment_keeps_historical_attribution()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, dev, opA) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        h.Source.Type(sim, "10\n");
        await h.SettleAsync();

        var opB = await h.Operators.AddAsync("E-B", "Operator B", "Room 2");
        await h.Operators.AssignDeviceAsync(opB.Id, dev.Id);
        await h.Mapping.ReloadAsync();
        h.Source.Type(sim, "20\n");
        await h.SettleAsync();

        var all = await h.AllSubmissionsAsync();
        Assert.Equal(("Operator A", 10), (all[0].OperatorNameSnapshot, all[0].Quantity));
        Assert.Equal(("Operator B", 20), (all[1].OperatorNameSnapshot, all[1].Quantity));
        Assert.Equal(opA.Id, all[0].OperatorId);

        // Renaming operator A later does not rewrite history.
        await h.Operators.UpdateAsync(opA.Id, "E-USB-01", "Operator A (renamed)", "Room 1");
        Assert.Equal("Operator A", (await h.AllSubmissionsAsync())[0].OperatorNameSnapshot);

        var history = await h.Devices.GetAssignmentHistoryAsync(dev.Id, null);
        Assert.Equal(2, history.Count);
        Assert.Single(history, x => x.OperatorId == opA.Id && x.ToUtc != null);
        Assert.Single(history, x => x.OperatorId == opB.Id && x.ToUtc == null);

        var ops = await h.Operators.GetOperatorsAsync();
        Assert.Null(ops.Single(o => o.Operator.Id == opA.Id).DeviceId);
        Assert.Equal(dev.Id, ops.Single(o => o.Operator.Id == opB.Id).DeviceId);
    }

    [Fact]
    public async Task Assigning_an_operator_to_a_second_device_moves_them()
    {
        await using var h = await TestHarness.CreateAsync();
        var one = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var two = await h.AddNumpadAsync("USB-02", 1, 2, "Operator B");
        await h.Operators.AssignDeviceAsync(one.Operator.Id, two.Device.Id);

        var devices = await h.Devices.GetAllAsync();
        Assert.Null(devices.Single(d => d.Id == one.Device.Id).AssignedOperatorId);
        Assert.Equal(one.Operator.Id, devices.Single(d => d.Id == two.Device.Id).AssignedOperatorId);
    }

    [Fact]
    public async Task Duplicate_registrations_are_refused()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var phys = h.Mapping.GetPhysicalDevices().Single(p => p.Device.Primary.DeviceHandle == sim.Handle);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            h.Mapping.RegisterAsync(phys.Device.PhysicalKey, new DeviceRegistrationRequest("USB-99", null, null, null, null, null, BindingMode.UsbPort)));

        var other = h.Source.AddDevice(1, 2);
        await h.SettleAsync();
        var phys2 = h.Mapping.GetPhysicalDevices().Single(p => p.Device.Primary.DeviceHandle == other.Handle);
        var ex = await Assert.ThrowsAsync<DomainValidationException>(() =>
            h.Mapping.RegisterAsync(phys2.Device.PhysicalKey, new DeviceRegistrationRequest("USB-01", null, null, null, null, null, BindingMode.UsbPort)));
        Assert.Contains("already in use", ex.Message);
    }

    // Test 14
    [Fact]
    public async Task Submit_accepts_the_entries_but_keeps_history_and_a_second_click_does_nothing()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        h.Source.Type(sim, "30\n");
        await h.SettleAsync();
        var s = Assert.Single(await h.AllSubmissionsAsync());
        Assert.Equal(SubmissionStatus.Pending, s.Status);

        var trade = (await h.Trades.GetOpenAsync()).Id;
        Assert.NotNull(await h.Trades.SubmitAsync(trade, "tester"));
        Assert.Null(await h.Trades.SubmitAsync(trade, "tester")); // double click

        var pending = await h.Submissions.QueryAsync(new SubmissionQuery { Status = SubmissionStatus.Pending });
        Assert.Empty(pending);
        var done = Assert.Single(await h.AllSubmissionsAsync());
        Assert.Equal(SubmissionStatus.Done, done.Status);
        Assert.NotNull(done.ProcessedAtUtc);
        Assert.Equal("tester", done.ProcessedBy);
    }

    // Test 15
    [Fact]
    public async Task Totals_and_reports_distinguish_submitted_and_processed_quantity()
    {
        await using var h = await TestHarness.CreateAsync();
        var a = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A", room: "Room 1");
        var b = await h.AddNumpadAsync("USB-02", 1, 2, "Operator B", room: "Room 2");
        // first trade: A 20, B 7 → submitted (accepted); then A 10 + 30, B 5 stay pending in the open trade
        h.Source.Type(a.Sim, "20\n"); await h.SettleAsync();
        h.Source.Type(b.Sim, "7\n"); await h.SettleAsync();
        await h.SubmitOpenTradeAsync();
        foreach (var q in new[] { "10", "30" }) { h.Source.Type(a.Sim, q + "\n"); await h.SettleAsync(); }
        h.Source.Type(b.Sim, "5\n"); await h.SettleAsync();

        var totals = await h.Submissions.GetTotalsAsync(null, null);
        Assert.Equal(new SubmissionTotals(3, 45, 5, 72, 2, 27), totals);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var report = await h.Reporting.GenerateAsync(new ReportRequest(ReportType.OperatorWise, today, today));
        var cols = report.Columns.ToList();
        var rowA = report.Rows.Single(r => (string?)r[0] == "Operator A");
        Assert.Equal(3, rowA[cols.IndexOf("Total Entries")]);
        Assert.Equal(60L, rowA[cols.IndexOf("Total Quantity")]);
        Assert.Equal(20L, rowA[cols.IndexOf("Accepted Quantity")]);
        Assert.Equal(40L, rowA[cols.IndexOf("Pending Quantity")]);
        var total = report.Rows.Single(r => (string?)r[0] == "TOTAL");
        Assert.Equal(72L, total[cols.IndexOf("Total Quantity")]);

        var rooms = await h.Reporting.GenerateAsync(new ReportRequest(ReportType.RoomWise, today, today));
        Assert.Equal(12L, rooms.Rows.Single(r => (string?)r[0] == "Room 2")[rooms.Columns.ToList().IndexOf("Total Quantity")]);

        foreach (var type in Enum.GetValues<ReportType>())
            Assert.NotEmpty((await h.Reporting.GenerateAsync(new ReportRequest(type, today, today))).Rows);

        var csvDir = Path.Combine(Path.GetTempPath(), "qt-csv-" + Guid.NewGuid().ToString("N"));
        var path = await new CsvExporter().WriteReportAsync(csvDir, new ReportRequest(ReportType.OperatorWise, today, today), report, true);
        var lines = await File.ReadAllLinesAsync(path);
        Assert.StartsWith("Operator,Employee Code,Date,Total Entries,Total Quantity,Accepted Quantity,Rejected Quantity,Pending Quantity", lines[0].TrimStart('\uFEFF'));
        Directory.Delete(csvDir, true);
    }

    // Test 16
    [Fact]
    public async Task Mappings_settings_and_records_survive_restart()
    {
        var h = await TestHarness.CreateAsync(settings: new AppSettings { MaxQuantity = 500, Theme = "Dark" });
        var (sim, dev, _) = await h.AddNumpadAsync("USB-07", 2, 3, "Operator G", serial: null);
        h.Source.Type(sim, "77\n");
        await h.SettleAsync();

        // Restart: a brand-new process sees the same physical numpad with a new Raw Input handle.
        var newSource = new SimulatedKeyboardSource();
        var newSim = newSource.AddDevice(2, 3);
        var h2 = await h.RestartAsync(newSource);
        await using (h2)
        {
            await h2.SettleAsync();
            Assert.Equal(500, h2.Settings.Current.MaxQuantity);
            Assert.Equal("Dark", h2.Settings.Current.Theme);
            Assert.Equal(ConnectionStatus.Connected, h2.StatusOf(dev.Id));

            newSource.Type(newSim, "501\n"); // above the persisted maximum
            newSource.Type(newSim, "8\n");
            await h2.SettleAsync();

            var all = await h2.AllSubmissionsAsync();
            Assert.Equal([77, 8], all.Select(s => s.Quantity));
            Assert.All(all, s => Assert.Equal("Operator G", s.OperatorNameSnapshot));
        }
    }

    [Fact]
    public async Task Device_is_disconnected_after_restart_when_not_plugged_in()
    {
        var h = await TestHarness.CreateAsync();
        var (_, dev, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var h2 = await h.RestartAsync(new SimulatedKeyboardSource());
        await using (h2)
        {
            await h2.SettleAsync();
            Assert.Equal(ConnectionStatus.Disconnected, h2.StatusOf(dev.Id));
            var persisted = (await h2.Devices.GetAllAsync()).Single();
            Assert.Equal(ConnectionStatus.Disconnected, persisted.ConnectionStatus);
        }
    }

    [Fact]
    public async Task Simulation_service_seed_and_concurrent_burst_verify_totals()
    {
        await using var h = await TestHarness.CreateAsync(settings: new AppSettings { MaxQuantity = 999 });
        var sim = new SimulationService(h.Source, h.Mapping, h.Operators, h.Submissions, h.Pipeline,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SimulationService>.Instance);
        await sim.SeedAsync(15);
        await h.SettleAsync();
        Assert.Equal(15, h.Mapping.GetRegisteredStates().Count(s => s.Status == ConnectionStatus.Connected));

        var result = await sim.RunConcurrentBurstAsync(rounds: 10, maxQuantity: 999);
        Assert.True(result.Passed, string.Join("; ", result.Mismatches));
        Assert.Equal(150, result.Entries);
    }

    [Fact]
    public void Csv_escaping_and_formula_guard()
    {
        Assert.Equal("\"a,b\"", CsvExporter.Escape("a,b"));
        Assert.Equal("\"say \"\"hi\"\"\"", CsvExporter.Escape("say \"hi\""));
        Assert.Equal("'=SUM(A1)", CsvExporter.Escape("=SUM(A1)"));
        Assert.Equal("-5", CsvExporter.Escape("-5"));
    }
}
