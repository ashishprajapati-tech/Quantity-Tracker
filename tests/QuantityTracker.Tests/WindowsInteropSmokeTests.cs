using Microsoft.Extensions.Logging.Abstractions;
using QuantityTracker.Core.Devices;
using QuantityTracker.DeviceInput;

namespace QuantityTracker.Tests;

/// <summary>
/// Runs the real Windows interop against whatever keyboards the build machine has.
/// This validates that the P/Invoke signatures and the PnP tree walk work; it is NOT a numpad hardware test.
/// </summary>
public class WindowsInteropSmokeTests
{
    [Fact]
    public void Enumerate_and_resolve_connected_keyboards_without_errors()
    {
        var discovery = new DeviceDiscoveryService(new UsbTopologyResolver());
        var handles = discovery.GetConnectedHandles();
        var identities = discovery.EnumerateKeyboards();

        Assert.Equal(handles.Count, identities.Count);
        foreach (var id in identities)
        {
            Assert.False(string.IsNullOrEmpty(id.RawInputDeviceName));
            Assert.NotNull(id.InterfaceInstanceId);
            if (id.IsUsb)
            {
                Assert.StartsWith(@"USB\", id.UsbDeviceInstanceId);
                Assert.DoesNotContain("&MI_", id.UsbDeviceInstanceId!, StringComparison.OrdinalIgnoreCase);
            }
        }
        foreach (var id in identities)
            Console.WriteLine($"{id.DeviceHandle:X} | {id.VidPid} | usb={id.UsbDeviceInstanceId} | loc={id.UsbLocationPath} | info={id.UsbLocationInfo} | keys={id.KeyCount} | err={id.ResolutionError}");
    }

    [Fact]
    public void Raw_input_service_registers_and_stops_cleanly()
    {
        using var svc = new RawInputService(NullLogger<RawInputService>.Instance);
        svc.Start();
        Assert.True(svc.IsRunning);
        Assert.Null(svc.LastError);
        svc.Stop();
        Assert.False(svc.IsRunning);
    }
}
