using QuantityTracker.Core.Input;

namespace QuantityTracker.Core.Devices;

public enum DeviceChangeKind
{
    Arrived,
    Removed,
}

public readonly record struct DeviceChange(nint DeviceHandle, DeviceChangeKind Kind, DateTime TimestampUtc);

/// <summary>Source of device-specific keyboard events (Windows Raw Input, or the simulator).</summary>
public interface IKeyboardInputSource : IDisposable
{
    bool IsSimulated { get; }
    string Description { get; }
    bool IsRunning { get; }
    string? LastError { get; }

    /// <summary>Raised on the source's own thread. Handlers must be fast and must not block.</summary>
    event Action<RawKeyEvent>? KeyReceived;

    event Action<DeviceChange>? DeviceChanged;

    void Start();
    void Stop();
}

/// <summary>Marker for the Windows Raw Input implementation.</summary>
public interface IRawInputService : IKeyboardInputSource;

/// <summary>Enumerates keyboards and resolves a Raw Input handle to a full hardware identity.</summary>
public interface IDeviceDiscoveryService
{
    IReadOnlyList<nint> GetConnectedHandles();
    IReadOnlyList<HardwareIdentity> EnumerateKeyboards();
    HardwareIdentity? Resolve(nint deviceHandle);
}

/// <summary>Resolves a Raw Input device interface path to PnP instance IDs and USB topology.</summary>
public interface IUsbTopologyResolver
{
    HardwareIdentity Resolve(nint deviceHandle, string rawInputDeviceName, int? keyCount);
}
