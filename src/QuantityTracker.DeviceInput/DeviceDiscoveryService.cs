using System.Runtime.InteropServices;
using QuantityTracker.Core.Devices;
using QuantityTracker.DeviceInput.Native;

namespace QuantityTracker.DeviceInput;

/// <summary>Enumerates Raw Input keyboards (GetRawInputDeviceList) and resolves each to a full hardware identity.</summary>
public sealed class DeviceDiscoveryService(IUsbTopologyResolver resolver) : IDeviceDiscoveryService
{
    public IReadOnlyList<nint> GetConnectedHandles()
    {
        var itemSize = (uint)Marshal.SizeOf<User32.RAWINPUTDEVICELIST>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint count = 0;
            if (User32.GetRawInputDeviceList(null, ref count, itemSize) == uint.MaxValue) return [];
            if (count == 0) return [];
            var list = new User32.RAWINPUTDEVICELIST[count];
            var got = User32.GetRawInputDeviceList(list, ref count, itemSize);
            if (got == uint.MaxValue) continue; // devices changed between calls (ERROR_INSUFFICIENT_BUFFER) - retry
            return list.Take((int)got).Where(d => d.Type == User32.RIM_TYPEKEYBOARD).Select(d => (nint)d.Device).ToList();
        }
        return [];
    }

    public IReadOnlyList<HardwareIdentity> EnumerateKeyboards() =>
        GetConnectedHandles().Select(Resolve).Where(i => i is not null).Cast<HardwareIdentity>().ToList();

    public HardwareIdentity? Resolve(nint deviceHandle)
    {
        var name = RawInputInfo.GetDeviceName(deviceHandle);
        return name is null ? null : resolver.Resolve(deviceHandle, name, RawInputInfo.GetKeyCount(deviceHandle));
    }
}

internal static class RawInputInfo
{
    public static string? GetDeviceName(nint device)
    {
        uint chars = 0;
        User32.GetRawInputDeviceInfo(device, User32.RIDI_DEVICENAME, IntPtr.Zero, ref chars);
        if (chars == 0) return null;
        var buf = Marshal.AllocHGlobal((int)(chars + 1) * 2);
        try
        {
            var r = User32.GetRawInputDeviceInfo(device, User32.RIDI_DEVICENAME, buf, ref chars);
            return r == uint.MaxValue || r == 0 ? null : Marshal.PtrToStringUni(buf);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public static int? GetKeyCount(nint device)
    {
        var size = (uint)Marshal.SizeOf<User32.RID_DEVICE_INFO_KEYBOARD>();
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            Marshal.WriteInt32(buf, 0, (int)size); // cbSize
            var r = User32.GetRawInputDeviceInfo(device, User32.RIDI_DEVICEINFO, buf, ref size);
            if (r == uint.MaxValue || r == 0) return null;
            var info = Marshal.PtrToStructure<User32.RID_DEVICE_INFO_KEYBOARD>(buf);
            return info.Type == User32.RIM_TYPEKEYBOARD ? (int)info.NumberOfKeysTotal : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
