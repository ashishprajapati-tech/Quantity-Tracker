namespace QuantityTracker.Core.Models;

public enum SubmissionStatus
{
    Pending = 0,
    Done = 1,
}

/// <summary>Runtime connection state of a registered device.</summary>
public enum ConnectionStatus
{
    Unknown = 0,
    Connected = 1,
    Disconnected = 2,
    /// <summary>A plausible candidate is connected but an administrator must confirm the mapping.</summary>
    NeedsConfirmation = 3,
    /// <summary>The identity is ambiguous (several devices or registrations claim each other). Input is not routed.</summary>
    Conflict = 4,
}

/// <summary>What identifies a registered numpad across reconnects and restarts.</summary>
public enum BindingMode
{
    /// <summary>The physical USB port (DEVPKEY_Device_LocationPaths) is the identity. Any unit of the same model in that port is the operator's numpad.</summary>
    UsbPort = 0,
    /// <summary>The device's USB serial number (with VID/PID) is the identity; the numpad may move between ports.</summary>
    DeviceSerial = 1,
    /// <summary>The Plug and Play instance ID / Raw Input device name is the identity (fallback for non-USB or unresolvable devices).</summary>
    PnpInstance = 2,
}

public enum DeviceEventType
{
    Registered,
    Updated,
    Connected,
    Disconnected,
    MovedPort,
    ReplacedInPort,
    NeedsConfirmation,
    Conflict,
    Rebound,
    Retired,
    IdentityRefreshed,
    InputRejected,
    PartialInputDiscarded,
    SubmissionFailed,
    OperatorAssigned,
    OperatorUnassigned,
}
