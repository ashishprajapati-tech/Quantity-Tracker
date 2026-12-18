using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Tests;

public class DeviceMatcherTests
{
    private static string Loc(int hub, int port) => $"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB({hub})#USB({port})";

    private static HardwareIdentity Hw(nint handle, int hub, int port, string? serial = null, string vid = "1A2C", string pid = "0E24")
    {
        var inst = serial is null ? $@"USB\VID_{vid}&PID_{pid}\5&2B&0&{hub}{port}" : $@"USB\VID_{vid}&PID_{pid}\{serial}";
        return new HardwareIdentity
        {
            DeviceHandle = handle,
            RawInputDeviceName = $@"\\?\HID#VID_{vid}&PID_{pid}#7&{handle:X}#{{884b96c3-56ef-11d1-bc8c-00a0c91405dd}}",
            InterfaceInstanceId = $@"HID\VID_{vid}&PID_{pid}\7&{handle:X}",
            UsbDeviceInstanceId = inst,
            VendorId = vid,
            ProductId = pid,
            SerialNumber = serial,
            UsbLocationPath = Loc(hub, port),
        };
    }

    private static Device Reg(int id, HardwareIdentity hw, BindingMode mode)
    {
        var d = new Device { Id = id, LogicalDeviceId = $"USB-{id:00}", BindingMode = mode };
        DeviceMatcher.ApplyIdentity(d, hw);
        return d;
    }

    private static MatchResult Run(IEnumerable<Device> regs, params HardwareIdentity[] connected) =>
        DeviceMatcher.Match(regs.ToList(), PhysicalDevice.Group(connected), autoAcceptSamePortReplacement: true);

    // Test 12
    [Fact]
    public void Identical_vid_pid_without_serial_are_distinguished_by_port()
    {
        var a = Hw(1, 1, 1);
        var b = Hw(2, 1, 2);
        var r = Run([Reg(1, a, BindingMode.UsbPort), Reg(2, b, BindingMode.UsbPort)], Hw(10, 1, 2), Hw(11, 1, 1));

        Assert.All(r.Decisions, d => Assert.Equal(MatchOutcome.Matched, d.Outcome));
        Assert.Equal(2, r.Decisions.Single(d => d.Device.Primary.DeviceHandle == 10).DeviceId);
        Assert.Equal(1, r.Decisions.Single(d => d.Device.Primary.DeviceHandle == 11).DeviceId);
    }

    [Fact]
    public void Serial_less_device_moved_to_new_port_is_offered_as_candidate_but_not_matched()
    {
        var regs = new[] { Reg(1, Hw(1, 1, 1), BindingMode.UsbPort), Reg(2, Hw(2, 1, 2), BindingMode.UsbPort) };
        // USB-01 unplugged from 1/1 and plugged into 3/1; USB-02 still in place.
        var r = Run(regs, Hw(20, 3, 1), Hw(21, 1, 2));

        var moved = r.Decisions.Single(d => d.Device.Primary.DeviceHandle == 20);
        Assert.Equal(MatchOutcome.NeedsConfirmation, moved.Outcome);
        Assert.Null(moved.DeviceId);                 // never routed automatically
        Assert.Equal(1, moved.CandidateDeviceId);
        Assert.Equal(ConnectionStatus.NeedsConfirmation, r.RegisteredStatus[1]);
        Assert.Equal(ConnectionStatus.Connected, r.RegisteredStatus[2]);
    }

    [Fact]
    public void Serial_less_move_is_not_suggested_when_ambiguous()
    {
        // Two registrations are free and only one unknown unit: no guess.
        var regs = new[] { Reg(1, Hw(1, 1, 1), BindingMode.UsbPort), Reg(2, Hw(2, 1, 2), BindingMode.UsbPort) };
        var r = Run(regs, Hw(20, 3, 1));
        Assert.Equal(MatchOutcome.Unregistered, r.Decisions.Single().Outcome);
        Assert.Null(r.Decisions.Single().CandidateDeviceId);

        // One free registration but two unknown units of that model: no guess either.
        var r2 = Run([Reg(1, Hw(1, 1, 1), BindingMode.UsbPort)], Hw(20, 3, 1), Hw(21, 3, 2));
        Assert.All(r2.Decisions, d => Assert.Equal(MatchOutcome.Unregistered, d.Outcome));
        Assert.Equal(ConnectionStatus.Disconnected, r2.RegisteredStatus[1]);
    }

    // Test 10
    [Fact]
    public void Reconnect_to_same_port_with_new_handle_restores_mapping()
    {
        var original = Hw(1, 2, 3);
        var reg = Reg(7, original, BindingMode.UsbPort);
        var r = Run([reg], Hw(99, 2, 3));
        var d = r.Decisions.Single();
        Assert.Equal(MatchOutcome.Matched, d.Outcome);
        Assert.Equal(7, d.DeviceId);
        Assert.Equal(ConnectionStatus.Connected, r.RegisteredStatus[7]);
    }

    // Test 11 (port binding)
    [Fact]
    public void Port_bound_device_moved_to_another_port_needs_confirmation()
    {
        var reg = Reg(1, Hw(1, 1, 1, serial: "SN001"), BindingMode.UsbPort);
        var r = Run([reg], Hw(5, 1, 4, serial: "SN001"));
        Assert.Equal(MatchOutcome.NeedsConfirmation, r.Decisions.Single().Outcome);
        Assert.Equal(1, r.Decisions.Single().CandidateDeviceId);
        Assert.Equal(ConnectionStatus.NeedsConfirmation, r.RegisteredStatus[1]);
    }

    // Test 11 (serial binding)
    [Fact]
    public void Serial_bound_device_follows_the_device_to_another_port()
    {
        var reg = Reg(1, Hw(1, 1, 1, serial: "SN001"), BindingMode.DeviceSerial);
        var r = Run([reg], Hw(5, 2, 6, serial: "SN001"));
        var d = r.Decisions.Single();
        Assert.Equal(MatchOutcome.Matched, d.Outcome);
        Assert.Equal(MatchChange.MovedPort, d.Change);
    }

    [Fact]
    public void Port_bound_without_serial_moved_device_is_never_matched_automatically()
    {
        var reg = Reg(1, Hw(1, 1, 1), BindingMode.UsbPort);
        var r = Run([reg], Hw(5, 1, 4));
        var d = r.Decisions.Single();
        Assert.NotEqual(MatchOutcome.Matched, d.Outcome);
        Assert.Null(d.DeviceId);
        // Unambiguous 1:1 situation: offered as a candidate for admin confirmation only.
        Assert.Equal(MatchOutcome.NeedsConfirmation, d.Outcome);
        Assert.Equal(ConnectionStatus.NeedsConfirmation, r.RegisteredStatus[1]);
    }

    [Fact]
    public void Replacement_unit_same_model_in_registered_port_is_restored()
    {
        var reg = Reg(1, Hw(1, 1, 1, serial: "OLD"), BindingMode.UsbPort);
        var r = Run([reg], Hw(5, 1, 1, serial: "NEW"));
        var d = r.Decisions.Single();
        Assert.Equal(MatchOutcome.Matched, d.Outcome);
        Assert.Equal(MatchChange.ReplacedInPort, d.Change);
    }

    [Fact]
    public void Replacement_is_not_automatic_when_disabled()
    {
        var reg = Reg(1, Hw(1, 1, 1, serial: "OLD"), BindingMode.UsbPort);
        var r = DeviceMatcher.Match([reg], PhysicalDevice.Group([Hw(5, 1, 1, serial: "NEW")]), autoAcceptSamePortReplacement: false);
        Assert.Equal(MatchOutcome.NeedsConfirmation, r.Decisions.Single().Outcome);
    }

    [Fact]
    public void Replacement_is_ambiguous_when_the_original_unit_is_connected_elsewhere()
    {
        var reg = Reg(1, Hw(1, 1, 1, serial: "OLD"), BindingMode.UsbPort);
        var r = Run([reg], Hw(5, 1, 1, serial: "NEW"), Hw(6, 1, 2, serial: "OLD"));
        Assert.DoesNotContain(r.Decisions, d => d.Outcome == MatchOutcome.Matched);
        Assert.Equal(ConnectionStatus.NeedsConfirmation, r.RegisteredStatus[1]);
    }

    [Fact]
    public void Different_model_in_registered_port_needs_confirmation()
    {
        var reg = Reg(1, Hw(1, 1, 1), BindingMode.UsbPort);
        var r = Run([reg], Hw(5, 1, 1, vid: "046D", pid: "C31C"));
        Assert.Equal(MatchOutcome.NeedsConfirmation, r.Decisions.Single().Outcome);
    }

    [Fact]
    public void Two_registrations_claiming_the_same_device_is_a_conflict_and_nothing_routes()
    {
        var hw = Hw(1, 1, 1, serial: "SN9");
        var r1 = Reg(1, hw, BindingMode.DeviceSerial);
        var r2 = Reg(2, hw, BindingMode.DeviceSerial);
        r2.UsbLocationPath = Loc(3, 3);
        var r = Run([r1, r2], Hw(9, 1, 1, serial: "SN9"));
        Assert.Equal(MatchOutcome.Conflict, r.Decisions.Single().Outcome);
        Assert.Equal(ConnectionStatus.Conflict, r.RegisteredStatus[1]);
        Assert.Equal(ConnectionStatus.Conflict, r.RegisteredStatus[2]);
    }

    [Fact]
    public void Two_identical_devices_matching_one_pnp_registration_is_a_conflict()
    {
        var hw = Hw(1, 1, 1);
        var reg = Reg(1, hw, BindingMode.PnpInstance);
        var twin = hw with { DeviceHandle = 2, UsbDeviceInstanceId = hw.UsbDeviceInstanceId + "X", InterfaceInstanceId = "OTHER", RawInputDeviceName = hw.RawInputDeviceName };
        var r = Run([reg], hw with { DeviceHandle = 1 }, twin);
        Assert.All(r.Decisions, d => Assert.Equal(MatchOutcome.Conflict, d.Outcome));
    }

    [Fact]
    public void Composite_device_interfaces_group_to_one_physical_device()
    {
        var mi0 = Hw(1, 1, 1) with { InterfaceInstanceId = @"HID\VID_1A2C&PID_0E24&MI_00\8&1", RawInputDeviceName = "kbd0" };
        var mi1 = Hw(2, 1, 1) with { InterfaceInstanceId = @"HID\VID_1A2C&PID_0E24&MI_01&COL01\8&2", RawInputDeviceName = "kbd1" };
        var groups = PhysicalDevice.Group([mi0, mi1]);
        Assert.Single(groups);
        Assert.Equal("kbd0", groups[0].Primary.RawInputDeviceName);

        var r = Run([Reg(1, mi0, BindingMode.UsbPort)], mi0, mi1);
        Assert.Equal(MatchOutcome.Matched, r.Decisions.Single().Outcome);
    }

    [Fact]
    public void Retired_registrations_are_ignored()
    {
        var reg = Reg(1, Hw(1, 1, 1), BindingMode.UsbPort);
        reg.IsRetired = true;
        var r = Run([reg], Hw(2, 1, 1));
        Assert.Equal(MatchOutcome.Unregistered, r.Decisions.Single().Outcome);
    }

    [Theory]
    [InlineData(@"USB\VID_1A2C&PID_0E24\5&2B3C&0&3", null)]
    [InlineData(@"USB\VID_1A2C&PID_0E24\ABC123", "ABC123")]
    [InlineData(@"USB\VID_1A2C&PID_0E24", null)]
    public void Serial_is_taken_only_from_non_generated_instance_ids(string id, string? serial) =>
        Assert.Equal(serial, PnpIds.SerialFromUsbInstanceId(id));

    [Fact]
    public void Interface_path_to_instance_id_and_port_parsing()
    {
        Assert.Equal(@"HID\VID_1A2C&PID_0E24&MI_00\7&2A&0&0000",
            PnpIds.InstanceIdFromInterfacePath(@"\\?\HID#VID_1A2C&PID_0E24&MI_00#7&2A&0&0000#{884b96c3-56ef-11d1-bc8c-00a0c91405dd}"));
        Assert.Equal(4, PnpIds.PortFromLocation("PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(3)#USB(4)", null));
        Assert.Equal(2, PnpIds.PortFromLocation(null, "Port_#0002.Hub_#0003"));
        Assert.Equal(3, PnpIds.HubFromLocationInfo("Port_#0002.Hub_#0003"));
        Assert.Equal("1A2C", PnpIds.Vid(@"USB\VID_1a2c&PID_0E24\x"));
    }
}
