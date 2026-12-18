using System.Text.RegularExpressions;

namespace QuantityTracker.Core.Devices;

/// <summary>
/// Everything Windows told us about one Raw Input keyboard interface, resolved through the PnP tree.
/// A physical numpad may expose several interfaces (composite HID); they share <see cref="PhysicalKey"/>.
/// </summary>
public sealed record HardwareIdentity
{
    /// <summary>Raw Input handle. Valid for the current session only.</summary>
    public nint DeviceHandle { get; init; }
    /// <summary>Device interface path returned by RIDI_DEVICENAME.</summary>
    public string RawInputDeviceName { get; init; } = "";
    /// <summary>PnP instance ID of the HID keyboard interface.</summary>
    public string? InterfaceInstanceId { get; init; }
    /// <summary>PnP instance ID of the physical USB device (first USB ancestor that is not an interface (&amp;MI_xx) node).</summary>
    public string? UsbDeviceInstanceId { get; init; }
    public string? HardwareId { get; init; }
    public string? VendorId { get; init; }
    public string? ProductId { get; init; }
    /// <summary>USB iSerialNumber, only when Windows used it in the instance ID (i.e. it is unique).</summary>
    public string? SerialNumber { get; init; }
    public string? UsbLocationPath { get; init; }
    public string? UsbLocationInfo { get; init; }
    public string? ParentHubInstanceId { get; init; }
    public string? ParentHubLocationPath { get; init; }
    public int? PortNumber { get; init; }
    public string? ContainerId { get; init; }
    public string? Description { get; init; }
    public string? Manufacturer { get; init; }
    public int? KeyCount { get; init; }
    public bool IsSimulated { get; init; }
    /// <summary>Why topology resolution was incomplete, if it was.</summary>
    public string? ResolutionError { get; init; }

    /// <summary>Groups the interfaces of one physical device.</summary>
    public string PhysicalKey => (UsbDeviceInstanceId ?? InterfaceInstanceId ?? RawInputDeviceName).ToUpperInvariant();

    public string VidPid => VendorId is null ? "—" : $"{VendorId}:{ProductId}";

    public bool IsUsb => UsbDeviceInstanceId is not null;
}

/// <summary>One physical device (all of its keyboard interfaces).</summary>
public sealed record PhysicalDevice(string PhysicalKey, IReadOnlyList<HardwareIdentity> Interfaces)
{
    /// <summary>The interface whose identity is stored: prefer the first (non-collection) interface.</summary>
    public HardwareIdentity Primary { get; } = Interfaces
        .OrderBy(i => i.InterfaceInstanceId?.Contains("&COL", StringComparison.OrdinalIgnoreCase) == true ? 1 : 0)
        .ThenBy(i => i.InterfaceInstanceId ?? i.RawInputDeviceName, StringComparer.OrdinalIgnoreCase)
        .First();

    public static IReadOnlyList<PhysicalDevice> Group(IEnumerable<HardwareIdentity> interfaces) =>
        interfaces.GroupBy(i => i.PhysicalKey)
            .Select(g => new PhysicalDevice(g.Key, g.ToList()))
            .OrderBy(p => p.Primary.UsbLocationPath ?? p.PhysicalKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>Parsing helpers for PnP identifiers.</summary>
public static partial class PnpIds
{
    [GeneratedRegex(@"VID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VidRegex();
    [GeneratedRegex(@"PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex PidRegex();
    [GeneratedRegex(@"VID&[0-9A-F]{2}([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex BtVidRegex();
    [GeneratedRegex(@"PID&([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex BtPidRegex();
    [GeneratedRegex(@"USB\((\d+)\)$", RegexOptions.IgnoreCase)]
    private static partial Regex LastUsbPortRegex();
    [GeneratedRegex(@"Port_#(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex PortInfoRegex();
    [GeneratedRegex(@"Hub_#(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex HubInfoRegex();

    public static string? Vid(string? id) => Match(VidRegex(), id) ?? Match(BtVidRegex(), id);
    public static string? Pid(string? id) => Match(PidRegex(), id) ?? Match(BtPidRegex(), id);

    /// <summary>
    /// The last segment of a USB device instance ID is the serial number when Windows considered it unique;
    /// otherwise Windows generates a value containing '&amp;' (derived from the parent and port).
    /// </summary>
    public static string? SerialFromUsbInstanceId(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return null;
        var parts = instanceId.Split('\\');
        if (parts.Length < 3) return null;
        var last = parts[^1];
        return last.Length == 0 || last.Contains('&') ? null : last;
    }

    /// <summary>Converts \\?\HID#VID_x&amp;PID_y#7&amp;abc&amp;0&amp;0000#{guid} to HID\VID_x&amp;PID_y\7&amp;abc&amp;0&amp;0000.</summary>
    public static string? InstanceIdFromInterfacePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var p = path;
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\??\", StringComparison.Ordinal)) p = p[4..];
        var guidStart = p.LastIndexOf("#{", StringComparison.Ordinal);
        if (guidStart > 0) p = p[..guidStart];
        return p.Replace('#', '\\');
    }

    public static int? PortFromLocation(string? locationPath, string? locationInfo)
    {
        var m = locationPath is null ? null : LastUsbPortRegex().Match(locationPath);
        if (m is { Success: true } && int.TryParse(m.Groups[1].Value, out var p)) return p;
        var i = locationInfo is null ? null : PortInfoRegex().Match(locationInfo);
        if (i is { Success: true } && int.TryParse(i.Groups[1].Value, out var q)) return q;
        return null;
    }

    public static int? HubFromLocationInfo(string? locationInfo)
    {
        var i = locationInfo is null ? null : HubInfoRegex().Match(locationInfo);
        return i is { Success: true } && int.TryParse(i.Groups[1].Value, out var h) ? h : null;
    }

    /// <summary>Location path of the hub a device is plugged into (path without its last segment).</summary>
    public static string? HubPathOf(string? locationPath)
    {
        if (string.IsNullOrEmpty(locationPath)) return null;
        var idx = locationPath.LastIndexOf('#');
        return idx > 0 ? locationPath[..idx] : null;
    }

    private static string? Match(Regex r, string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var m = r.Match(s);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }
}

/// <summary>Suggests human-readable hub/port labels from Windows topology.</summary>
public static class TopologyLabels
{
    public static (string? Hub, string? Port) Suggest(HardwareIdentity id)
    {
        var port = id.PortNumber ?? PnpIds.PortFromLocation(id.UsbLocationPath, id.UsbLocationInfo);
        var hub = PnpIds.HubFromLocationInfo(id.UsbLocationInfo);
        return (hub is null ? null : $"Hub {hub}", port is null ? null : $"Port {port}");
    }
}
