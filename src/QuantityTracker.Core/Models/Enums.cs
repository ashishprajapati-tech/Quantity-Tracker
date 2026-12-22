namespace QuantityTracker.Core.Models;

/// <summary>Stored as text. <see cref="Done"/> is shown to users as "Accepted" (the stored value predates trades).</summary>
public enum SubmissionStatus
{
    /// <summary>Recorded in the open trade, not yet submitted.</summary>
    Pending = 0,
    /// <summary>Accepted: its trade was submitted.</summary>
    Done = 1,
    /// <summary>Rejected by an administrator in an earlier version. No longer produced; kept for old records.</summary>
    Rejected = 2,
}

public static class SubmissionStatusText
{
    public const string Pending = "Pending";
    public const string Accepted = "Accepted";
    public const string Rejected = "Rejected";

    public static string Display(SubmissionStatus s) => s switch
    {
        SubmissionStatus.Done => Accepted,
        SubmissionStatus.Rejected => Rejected,
        _ => Pending,
    };

    /// <summary>Parses a status filter: "Pending", "Accepted" (or the legacy "Done") and "Rejected". Anything else = no filter.</summary>
    public static SubmissionStatus? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "pending" => SubmissionStatus.Pending,
        "accepted" or "done" => SubmissionStatus.Done,
        "rejected" => SubmissionStatus.Rejected,
        _ => null,
    };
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
