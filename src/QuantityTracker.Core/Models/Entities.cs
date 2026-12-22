namespace QuantityTracker.Core.Models;

public class Operator
{
    public int Id { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string Location { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// A registered numpad. Hardware columns are nullable because Windows does not expose every property for every device.
/// The application-assigned <see cref="LogicalDeviceId"/> (e.g. USB-03) is the stable business identity.
/// </summary>
public class Device
{
    public int Id { get; set; }
    public string LogicalDeviceId { get; set; } = "";
    public string? FriendlyName { get; set; }

    // Hardware identity (as last seen)
    public string? RawInputDeviceName { get; set; }
    /// <summary>PnP instance ID of the HID keyboard interface that Raw Input reports.</summary>
    public string? PnpInstanceId { get; set; }
    /// <summary>PnP instance ID of the physical USB device node (parent of the HID interface(s)).</summary>
    public string? UsbDeviceInstanceId { get; set; }
    public string? HardwareId { get; set; }
    public string? VendorId { get; set; }
    public string? ProductId { get; set; }
    public string? SerialNumber { get; set; }
    /// <summary>DEVPKEY_Device_LocationPaths of the USB device node, e.g. PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(3)#USB(2).</summary>
    public string? UsbLocationPath { get; set; }
    /// <summary>DEVPKEY_Device_LocationInfo, e.g. Port_#0002.Hub_#0003.</summary>
    public string? UsbLocationInfo { get; set; }
    public string? ContainerId { get; set; }

    // Human-readable labels
    public string? HubLabel { get; set; }
    public string? PortLabel { get; set; }
    public string? Location { get; set; }

    public int? AssignedOperatorId { get; set; }
    public Operator? AssignedOperator { get; set; }

    public BindingMode BindingMode { get; set; }
    public ConnectionStatus ConnectionStatus { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public bool IsRetired { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public Device Clone() => (Device)MemberwiseClone();

    public string HubPortLabel => DeviceLabels.HubPort(HubLabel, PortLabel);
}

public static class DeviceLabels
{
    public static string HubPort(string? hub, string? port)
    {
        if (string.IsNullOrWhiteSpace(hub) && string.IsNullOrWhiteSpace(port)) return "—";
        if (string.IsNullOrWhiteSpace(hub)) return port!;
        if (string.IsNullOrWhiteSpace(port)) return hub;
        return $"{hub} / {port}";
    }
}

public class Submission
{
    public long Id { get; set; }
    public Guid SubmissionGuid { get; set; }
    public int? OperatorId { get; set; }
    public string OperatorNameSnapshot { get; set; } = "";
    public string? OperatorCodeSnapshot { get; set; }
    public int? DeviceId { get; set; }
    public string LogicalDeviceIdSnapshot { get; set; } = "";
    public string? LocationSnapshot { get; set; }
    public string? HubPortSnapshot { get; set; }
    public string? UsbLocationSnapshot { get; set; }
    public int Quantity { get; set; }
    public DateTime SubmittedAtUtc { get; set; }
    public SubmissionStatus Status { get; set; }
    public DateTime? ProcessedAtUtc { get; set; }
    public string? ProcessedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    /// <summary>"Hardware" or "Simulation".</summary>
    public string Source { get; set; } = "Hardware";

    /// <summary>
    /// Server-assigned First Come, First Serve position. Unique, strictly increasing in commit order, assigned inside the
    /// inserting transaction from <see cref="SequenceCounter"/>. Never changes afterwards (not even when processed).
    /// </summary>
    public long FcfsSequence { get; set; }
    /// <summary>The trade that was open when the entry was committed. Null only for entries recorded before trades existed.</summary>
    public int? TradeId { get; set; }

    /// <summary>
    /// Multi-site sync (QTC-CR-003). Null: not for the central server (the PC was not registered as a station when the
    /// entry was typed). Otherwise the entry is in this PC's outbox until the server has it.
    /// </summary>
    public CentralSyncState? CentralState { get; set; }
    /// <summary>The server's arrival order for this entry, once synced.</summary>
    public long? CentralSequence { get; set; }
    /// <summary>The server flagged it Late: typed before the trade it landed in was opened.</summary>
    public bool CentralLate { get; set; }
    public string? CentralError { get; set; }
}

public enum CentralSyncState
{
    /// <summary>Saved here, not yet confirmed by the server.</summary>
    Waiting = 1,
    /// <summary>The server has it.</summary>
    Synced = 2,
    /// <summary>The server refused it for good (see <see cref="Submission.CentralError"/>).</summary>
    Rejected = 3,
}

public class DeviceEvent
{
    public long Id { get; set; }
    public int? DeviceId { get; set; }
    public DeviceEventType EventType { get; set; }
    public DateTime TimestampUtc { get; set; }
    public string? Details { get; set; }
}

public class AppSetting
{
    public string Key { get; set; } = "";
    public string? Value { get; set; }
}

/// <summary>Who was assigned to which device, and when. Never deleted.</summary>
public class DeviceAssignment
{
    public long Id { get; set; }
    public int DeviceId { get; set; }
    public int? OperatorId { get; set; }
    public string? OperatorNameSnapshot { get; set; }
    public string? LogicalDeviceIdSnapshot { get; set; }
    public DateTime FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string? ChangedBy { get; set; }
}

public class AuditEntry
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; }
    public string User { get; set; } = "";
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string? EntityId { get; set; }
    public string? Details { get; set; }
}
