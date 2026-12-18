using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Core.Simulation;

namespace QuantityTracker.Tests;

/// <summary>End-to-end: simulated Raw Input events → pipeline → mapping → buffers → SQLite.</summary>
public class PipelineIntegrationTests
{
    // Test 7
    [Fact]
    public async Task Valid_entry_creates_one_record_with_full_attribution()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, dev, op) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A", room: "Room 1");
        var before = DateTime.UtcNow;

        h.Source.Type(sim, "25\n");
        await h.SettleAsync();

        var s = Assert.Single(await h.AllSubmissionsAsync());
        Assert.Equal(25, s.Quantity);
        Assert.Equal("Operator A", s.OperatorNameSnapshot);
        Assert.Equal(op.Id, s.OperatorId);
        Assert.Equal("USB-01", s.LogicalDeviceIdSnapshot);
        Assert.Equal(dev.Id, s.DeviceId);
        Assert.Equal("Room 1", s.LocationSnapshot);
        Assert.Equal("Hub 1 / Port 1", s.HubPortSnapshot);
        Assert.Equal(SimulatedKeyboardSource.LocationPath(1, 1), s.UsbLocationSnapshot);
        Assert.Equal(SubmissionStatus.Pending, s.Status);
        Assert.Equal(DateTimeKind.Utc, s.SubmittedAtUtc.Kind);
        Assert.InRange(s.SubmittedAtUtc, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        Assert.Equal("Simulation", s.Source);
    }

    // Test 3 (end-to-end)
    [Fact]
    public async Task Multiple_enters_create_independent_records()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        h.Source.Type(sim, "10\n");
        await h.SettleAsync();
        h.Source.Type(sim, "15\n");
        await h.SettleAsync();
        h.Source.Type(sim, "20\n");
        await h.SettleAsync();
        h.Source.Type(sim, "20\n");
        await h.SettleAsync();

        Assert.Equal([10, 15, 20, 20], (await h.AllSubmissionsAsync()).Select(s => s.Quantity));
    }

    // Test 2 (end-to-end, concurrent)
    [Fact]
    public async Task Fifteen_devices_typing_concurrently_record_exact_totals()
    {
        await using var h = await TestHarness.CreateAsync(settings: new AppSettings { MaxQuantity = 100000 });
        var sims = new List<SimulatedDevice>();
        for (var i = 1; i <= 15; i++)
            sims.Add((await h.AddNumpadAsync($"USB-{i:00}", (i - 1) / 8 + 1, (i - 1) % 8 + 1, $"Operator {i}")).Sim);

        var expected = new long[15];
        await Task.WhenAll(sims.Select((sim, idx) => Task.Run(async () =>
        {
            for (var round = 0; round < 20; round++)
            {
                var q = (idx + 1) * 100 + round;
                foreach (var ch in q.ToString())
                {
                    h.Source.Press(sim, SimulatedKeyboardSource.DigitScanCode(ch));
                    await Task.Yield();
                }
                h.Source.Enter(sim);
                expected[idx] += q;
                await Task.Delay(1);
            }
        })));
        await h.SettleAsync();

        var all = await h.AllSubmissionsAsync();
        Assert.Equal(300, all.Count);
        for (var i = 0; i < 15; i++)
        {
            var mine = all.Where(s => s.LogicalDeviceIdSnapshot == $"USB-{i + 1:00}").ToList();
            Assert.Equal(20, mine.Count);
            Assert.Equal(expected[i], mine.Sum(s => (long)s.Quantity));
            Assert.All(mine, s => Assert.Equal(i + 1, s.Quantity / 100)); // digits never crossed devices
        }
    }

    [Fact]
    public async Task Unregistered_keyboard_never_creates_submissions()
    {
        await using var h = await TestHarness.CreateAsync();
        var pcKeyboard = h.Source.AddDevice(5, 5, vendorId: "046D", productId: "C31C");
        await h.SettleAsync();
        h.Source.Type(pcKeyboard, "123\n");
        await h.SettleAsync();
        Assert.Empty(await h.AllSubmissionsAsync());
    }

    // Test 8
    [Fact]
    public async Task Database_failure_keeps_value_on_device_and_retry_saves_exactly_once()
    {
        FailingSubmissionRepository? failing = null;
        await using var h = await TestHarness.CreateAsync(wrapSubmissions: inner => failing = new FailingSubmissionRepository(inner));
        var (sim, dev, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");

        failing!.FailWrites = true;
        h.Source.Type(sim, "42\n");
        await h.SettleAsync();

        Assert.Empty(await h.AllSubmissionsAsync());
        var snap = h.Buffers.GetSnapshot(dev.Id);
        Assert.Equal("42", snap.Text);           // not cleared as if saved
        Assert.True(snap.HasUnsavedRetry);
        Assert.Contains(h.Notices, n => n.Severity == NoticeSeverity.Error && n.Message.Contains("could NOT be saved"));

        failing.FailWrites = false;
        h.Source.Enter(sim);
        await h.SettleAsync();

        var s = Assert.Single(await h.AllSubmissionsAsync());
        Assert.Equal(42, s.Quantity);
        Assert.Equal("", h.Buffers.GetSnapshot(dev.Id).Text);
    }

    [Fact]
    public async Task Commit_then_reported_failure_retry_does_not_duplicate()
    {
        FailingSubmissionRepository? failing = null;
        await using var h = await TestHarness.CreateAsync(wrapSubmissions: inner => failing = new FailingSubmissionRepository(inner));
        var (sim, _, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");

        failing!.FailAfterCommit = true;
        h.Source.Type(sim, "7\n");
        await h.SettleAsync();
        failing.FailAfterCommit = false;
        h.Source.Enter(sim); // operator retries
        await h.SettleAsync();

        Assert.Single(await h.AllSubmissionsAsync());
    }

    // Test 9
    [Fact]
    public async Task Disconnect_while_typing_discards_partial_input_and_shows_disconnected()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, dev, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        h.Source.Type(sim, "12");
        await h.SettleAsync();
        Assert.Equal("12", h.Buffers.GetSnapshot(dev.Id).Text);

        h.Source.Disconnect(sim);
        await h.SettleAsync();

        Assert.Equal(ConnectionStatus.Disconnected, h.StatusOf(dev.Id));
        Assert.Equal("", h.Buffers.GetSnapshot(dev.Id).Text);
        Assert.Empty(await h.AllSubmissionsAsync());
        var events = await h.Devices.GetRecentEventsAsync(50, dev.Id);
        Assert.Contains(events, e => e.EventType == DeviceEventType.Disconnected);
        Assert.Contains(events, e => e.EventType == DeviceEventType.InputRejected && e.Details!.Contains("'12'"));

        // Registration still exists while disconnected.
        Assert.Contains(h.Mapping.GetRegisteredStates(), s => s.Device.Id == dev.Id);
    }

    // Test 10
    [Fact]
    public async Task Reconnect_to_same_port_restores_operator_mapping()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, dev, _) = await h.AddNumpadAsync("USB-03", 1, 3, "Rahul");
        var oldHandle = sim.Handle;
        h.Source.Disconnect(sim);
        await h.SettleAsync();
        h.Source.Connect(sim);
        await h.SettleAsync();

        Assert.NotEqual(oldHandle, sim.Handle);
        Assert.Equal(ConnectionStatus.Connected, h.StatusOf(dev.Id));
        h.Source.Type(sim, "5\n");
        await h.SettleAsync();
        Assert.Equal("Rahul", Assert.Single(await h.AllSubmissionsAsync()).OperatorNameSnapshot);
    }

    // Test 11
    [Fact]
    public async Task Port_bound_device_moved_to_another_port_is_held_until_admin_confirms()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, dev, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A", serial: "SN-1");
        h.Source.MoveToPort(sim, 2, 4);
        await h.SettleAsync();

        Assert.Equal(ConnectionStatus.NeedsConfirmation, h.StatusOf(dev.Id));
        h.Source.Type(sim, "9\n");
        await h.SettleAsync();
        Assert.Empty(await h.AllSubmissionsAsync()); // never silently attributed

        var phys = h.Mapping.GetPhysicalDevices().Single(p => p.Device.Primary.DeviceHandle == sim.Handle);
        await h.Mapping.RebindAsync(dev.Id, phys.Device.PhysicalKey);
        await h.SettleAsync();
        Assert.Equal(ConnectionStatus.Connected, h.StatusOf(dev.Id));

        h.Source.Type(sim, "9\n");
        await h.SettleAsync();
        var s = Assert.Single(await h.AllSubmissionsAsync());
        Assert.Equal(SimulatedKeyboardSource.LocationPath(2, 4), s.UsbLocationSnapshot);
    }

    [Fact]
    public async Task Serial_bound_device_moved_to_another_port_keeps_working()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, dev, _) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A", serial: "SN-1", binding: BindingMode.DeviceSerial);
        h.Source.MoveToPort(sim, 2, 4);
        await h.SettleAsync();
        Assert.Equal(ConnectionStatus.Connected, h.StatusOf(dev.Id));
        var events = await h.Devices.GetRecentEventsAsync(50, dev.Id);
        Assert.Contains(events, e => e.EventType == DeviceEventType.MovedPort);
    }

    // Test 12 (end-to-end)
    [Fact]
    public async Task Identical_model_numpads_without_serials_are_attributed_correctly()
    {
        await using var h = await TestHarness.CreateAsync();
        var a = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        var b = await h.AddNumpadAsync("USB-02", 1, 2, "Operator B");
        Assert.Equal(a.Device.VendorId, b.Device.VendorId);
        Assert.Equal(a.Device.ProductId, b.Device.ProductId);

        h.Source.Type(b.Sim, "2");
        h.Source.Type(a.Sim, "1");
        h.Source.Type(b.Sim, "2\n");
        h.Source.Type(a.Sim, "1\n");
        await h.SettleAsync();

        var all = await h.AllSubmissionsAsync();
        Assert.Equal(11, all.Single(s => s.OperatorNameSnapshot == "Operator A").Quantity);
        Assert.Equal(22, all.Single(s => s.OperatorNameSnapshot == "Operator B").Quantity);
    }

    [Fact]
    public async Task Device_without_operator_rejects_entries_visibly()
    {
        await using var h = await TestHarness.CreateAsync();
        var (sim, dev, op) = await h.AddNumpadAsync("USB-01", 1, 1, "Operator A");
        await h.Operators.AssignDeviceAsync(op.Id, null);
        await h.Mapping.ReloadAsync();

        h.Source.Type(sim, "5\n");
        await h.SettleAsync();
        Assert.Empty(await h.AllSubmissionsAsync());
        Assert.Contains(h.Notices, n => n.Message.Contains("NOT recorded"));
    }
}
