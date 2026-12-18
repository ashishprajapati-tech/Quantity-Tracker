using System.Text.RegularExpressions;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Input;

namespace QuantityTracker.Core.Simulation;

public sealed class SimulatedDevice
{
    public required int SimId { get; init; }
    public nint Handle { get; internal set; }
    public int Hub { get; internal set; }
    public int Port { get; internal set; }
    public string VendorId { get; internal set; } = "FFFF";
    public string ProductId { get; internal set; } = "0001";
    public string? Serial { get; internal set; }
    public bool IsConnected { get; internal set; }
    public string Label => $"SIM-{SimId:00} (Hub {Hub} / Port {Port}{(Serial is null ? "" : $", SN {Serial}")})";

    internal HardwareIdentity ToIdentity()
    {
        var instanceSuffix = $"SIM&{Hub}&0&{Port}";
        return new HardwareIdentity
        {
            DeviceHandle = Handle,
            RawInputDeviceName = $@"\\?\HID#VID_{VendorId}&PID_{ProductId}#{instanceSuffix}&{SimId:0000}#{{884b96c3-56ef-11d1-bc8c-00a0c91405dd}}",
            InterfaceInstanceId = $@"HID\VID_{VendorId}&PID_{ProductId}\{instanceSuffix}&{SimId:0000}",
            UsbDeviceInstanceId = Serial is null ? $@"USB\VID_{VendorId}&PID_{ProductId}\{instanceSuffix}" : $@"USB\VID_{VendorId}&PID_{ProductId}\{Serial}",
            HardwareId = $@"USB\VID_{VendorId}&PID_{ProductId}",
            VendorId = VendorId,
            ProductId = ProductId,
            SerialNumber = Serial,
            UsbLocationPath = SimulatedKeyboardSource.LocationPath(Hub, Port),
            UsbLocationInfo = $"Port_#{Port:0000}.Hub_#{Hub:0000}",
            ParentHubLocationPath = $"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB({Hub})",
            PortNumber = Port,
            Description = "Simulated USB Numeric Keypad",
            Manufacturer = "Simulation",
            KeyCount = 23,
            IsSimulated = true,
        };
    }
}

/// <summary>
/// Virtual numpads that feed the exact same pipeline as Raw Input: same event types, same identity model,
/// same device-change notifications (handles change on every reconnect, just like Windows).
/// </summary>
public sealed partial class SimulatedKeyboardSource : IKeyboardInputSource, IDeviceDiscoveryService
{
    private readonly object _gate = new();
    private readonly List<SimulatedDevice> _devices = [];
    private long _nextHandle = 0x5000;
    private int _nextSimId = 1;

    public bool IsSimulated => true;
    public string Description => "Simulation (virtual numpads)";
    public bool IsRunning { get; private set; }
    public string? LastError => null;

    public event Action<RawKeyEvent>? KeyReceived;
    public event Action<DeviceChange>? DeviceChanged;

    public static string LocationPath(int hub, int port) => $"PCIROOT(0)#PCI(1400)#USBROOT(0)#USB({hub})#USB({port})";

    [GeneratedRegex(@"USB\((\d+)\)#USB\((\d+)\)$")]
    private static partial Regex HubPortRegex();

    public static (int Hub, int Port)? ParseLocation(string? locationPath)
    {
        if (locationPath is null || !locationPath.StartsWith("PCIROOT(0)#PCI(1400)#USBROOT(0)#", StringComparison.Ordinal)) return null;
        var m = HubPortRegex().Match(locationPath);
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    public void Start() => IsRunning = true;
    public void Stop() => IsRunning = false;
    public void Dispose() => Stop();

    public IReadOnlyList<SimulatedDevice> Devices
    {
        get { lock (_gate) return _devices.ToList(); }
    }

    public SimulatedDevice AddDevice(int hub, int port, string? serial = null, string vendorId = "FFFF", string productId = "0001", bool connect = true)
    {
        SimulatedDevice d;
        lock (_gate)
        {
            d = new SimulatedDevice { SimId = _nextSimId++, Hub = hub, Port = port, Serial = serial, VendorId = vendorId, ProductId = productId };
            _devices.Add(d);
        }
        if (connect) Connect(d);
        return d;
    }

    public void Connect(SimulatedDevice d)
    {
        lock (_gate)
        {
            if (d.IsConnected) return;
            d.Handle = (nint)Interlocked.Increment(ref _nextHandle);
            d.IsConnected = true;
        }
        DeviceChanged?.Invoke(new DeviceChange(d.Handle, DeviceChangeKind.Arrived, DateTime.UtcNow));
    }

    public void Disconnect(SimulatedDevice d)
    {
        nint h;
        lock (_gate)
        {
            if (!d.IsConnected) return;
            d.IsConnected = false;
            h = d.Handle;
        }
        DeviceChanged?.Invoke(new DeviceChange(h, DeviceChangeKind.Removed, DateTime.UtcNow));
    }

    /// <summary>Unplug and plug into another hub/port (new handle, new location path).</summary>
    public void MoveToPort(SimulatedDevice d, int hub, int port)
    {
        Disconnect(d);
        lock (_gate)
        {
            d.Hub = hub;
            d.Port = port;
        }
        Connect(d);
    }

    /// <summary>Unplug and plug a different physical unit (new serial / model) into the same port.</summary>
    public void ReplaceUnit(SimulatedDevice d, string? newSerial, string? vendorId = null, string? productId = null)
    {
        Disconnect(d);
        lock (_gate)
        {
            d.Serial = newSerial;
            if (vendorId is not null) d.VendorId = vendorId;
            if (productId is not null) d.ProductId = productId;
        }
        Connect(d);
    }

    public void KeyDown(SimulatedDevice d, ushort makeCode, bool e0 = false)
    {
        if (!d.IsConnected) return;
        KeyReceived?.Invoke(RawKeyEvent.Down(d.Handle, makeCode, e0));
    }

    public void KeyUp(SimulatedDevice d, ushort makeCode, bool e0 = false)
    {
        if (!d.IsConnected) return;
        KeyReceived?.Invoke(RawKeyEvent.Up(d.Handle, makeCode, e0));
    }

    public void Press(SimulatedDevice d, ushort makeCode, bool e0 = false)
    {
        KeyDown(d, makeCode, e0);
        KeyUp(d, makeCode, e0);
    }

    /// <summary>Holds a key: the initial make code plus <paramref name="repeats"/> autorepeat make codes, then the break code.</summary>
    public void Hold(SimulatedDevice d, ushort makeCode, int repeats, bool e0 = false)
    {
        for (var i = 0; i <= repeats; i++) KeyDown(d, makeCode, e0);
        KeyUp(d, makeCode, e0);
    }

    public static ushort DigitScanCode(char digit) => digit switch
    {
        '0' => KeyClassifier.SC_NP0, '1' => KeyClassifier.SC_NP1, '2' => KeyClassifier.SC_NP2, '3' => KeyClassifier.SC_NP3,
        '4' => KeyClassifier.SC_NP4, '5' => KeyClassifier.SC_NP5, '6' => KeyClassifier.SC_NP6, '7' => KeyClassifier.SC_NP7,
        '8' => KeyClassifier.SC_NP8, '9' => KeyClassifier.SC_NP9,
        _ => throw new ArgumentOutOfRangeException(nameof(digit)),
    };

    /// <summary>Types a string of numpad characters: digits, '.', '-', 'B' (Backspace), 'C' (Esc/clear), '\n' (Numpad Enter).</summary>
    public void Type(SimulatedDevice d, string keys)
    {
        foreach (var ch in keys)
        {
            switch (ch)
            {
                case >= '0' and <= '9': Press(d, DigitScanCode(ch)); break;
                case '.': Press(d, KeyClassifier.SC_NPDECIMAL); break;
                case '-': Press(d, KeyClassifier.SC_NPMINUS); break;
                case '+': Press(d, KeyClassifier.SC_NPPLUS); break;
                case 'B': Press(d, KeyClassifier.SC_BACKSPACE); break;
                case 'C': Press(d, KeyClassifier.SC_ESC); break;
                case '\n': Press(d, KeyClassifier.SC_ENTER, e0: true); break;
            }
        }
    }

    public void Enter(SimulatedDevice d) => Press(d, KeyClassifier.SC_ENTER, e0: true);

    // ---- IDeviceDiscoveryService

    public IReadOnlyList<nint> GetConnectedHandles()
    {
        lock (_gate) return _devices.Where(d => d.IsConnected).Select(d => d.Handle).ToList();
    }

    public IReadOnlyList<HardwareIdentity> EnumerateKeyboards()
    {
        lock (_gate) return _devices.Where(d => d.IsConnected).Select(d => d.ToIdentity()).ToList();
    }

    public HardwareIdentity? Resolve(nint deviceHandle)
    {
        lock (_gate) return _devices.FirstOrDefault(d => d.IsConnected && d.Handle == deviceHandle)?.ToIdentity();
    }
}
