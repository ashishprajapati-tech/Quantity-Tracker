using QuantityTracker.Core.Devices;
using QuantityTracker.DeviceInput.Native;

namespace QuantityTracker.DeviceInput;

/// <summary>
/// Correlates a Raw Input device (an HID keyboard *interface*) with the physical USB device and its port:
///
///   HID\VID_1234&amp;PID_5678&amp;MI_00\7&amp;..   (keyboard interface: what Raw Input reports)
///     └─ USB\VID_1234&amp;PID_5678&amp;MI_00\6&amp;..   (USB interface of a composite device, optional)
///          └─ USB\VID_1234&amp;PID_5678\&lt;serial or generated&gt;   (physical USB device: identity + LocationPaths)
///               └─ USB hub (root or external)
///
/// The first USB ancestor that is not an interface (&amp;MI_xx) node is the physical device; its
/// DEVPKEY_Device_LocationPaths value (e.g. PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(3)#USB(2)) identifies the port chain.
/// </summary>
public sealed class UsbTopologyResolver : IUsbTopologyResolver
{
    public HardwareIdentity Resolve(nint deviceHandle, string rawInputDeviceName, int? keyCount)
    {
        var instanceId = CfgMgr32.GetInterfaceString(rawInputDeviceName, CfgMgr32.DEVPKEY_Device_InstanceId)
                         ?? PnpIds.InstanceIdFromInterfacePath(rawInputDeviceName);

        var baseIdentity = new HardwareIdentity
        {
            DeviceHandle = deviceHandle,
            RawInputDeviceName = rawInputDeviceName,
            InterfaceInstanceId = instanceId,
            VendorId = PnpIds.Vid(instanceId ?? rawInputDeviceName),
            ProductId = PnpIds.Pid(instanceId ?? rawInputDeviceName),
            KeyCount = keyCount,
        };

        if (instanceId is null || CfgMgr32.Locate(instanceId) is not { } node)
            return baseIdentity with { ResolutionError = "PnP device node not found for this Raw Input device" };

        try
        {
            uint? usbNode = null;
            string? usbId = null;
            var cur = node;
            for (var depth = 0; depth < 12; depth++)
            {
                var id = CfgMgr32.GetDeviceId(cur);
                if (id is not null && id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
                    && !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase)
                    && !id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase))
                {
                    usbNode = cur;
                    usbId = id;
                    break;
                }
                if (CfgMgr32.Parent(cur) is not { } parent) break;
                cur = parent;
            }

            var descNode = usbNode ?? node;
            var description = CfgMgr32.GetNodeString(descNode, CfgMgr32.DEVPKEY_Device_BusReportedDeviceDesc)
                              ?? CfgMgr32.GetNodeString(descNode, CfgMgr32.DEVPKEY_Device_FriendlyName)
                              ?? CfgMgr32.GetNodeString(descNode, CfgMgr32.DEVPKEY_Device_DeviceDesc);
            var manufacturer = CfgMgr32.GetNodeString(descNode, CfgMgr32.DEVPKEY_Device_Manufacturer);
            var container = CfgMgr32.GetNodeGuid(descNode, CfgMgr32.DEVPKEY_Device_ContainerId);

            if (usbNode is not { } usb)
            {
                return baseIdentity with
                {
                    HardwareId = CfgMgr32.GetNodeStringList(node, CfgMgr32.DEVPKEY_Device_HardwareIds).FirstOrDefault(),
                    Description = description,
                    Manufacturer = manufacturer,
                    ContainerId = container?.ToString(),
                    ResolutionError = "Not a USB device (no USB ancestor); port binding unavailable",
                };
            }

            var paths = CfgMgr32.GetNodeStringList(usb, CfgMgr32.DEVPKEY_Device_LocationPaths);
            var locationPath = paths.FirstOrDefault(p => p.StartsWith("PCIROOT", StringComparison.OrdinalIgnoreCase)) ?? paths.FirstOrDefault();
            var locationInfo = CfgMgr32.GetNodeString(usb, CfgMgr32.DEVPKEY_Device_LocationInfo);

            string? hubId = null, hubPath = null;
            if (CfgMgr32.Parent(usb) is { } hub)
            {
                hubId = CfgMgr32.GetDeviceId(hub);
                var hubPaths = CfgMgr32.GetNodeStringList(hub, CfgMgr32.DEVPKEY_Device_LocationPaths);
                hubPath = hubPaths.FirstOrDefault(p => p.StartsWith("PCIROOT", StringComparison.OrdinalIgnoreCase)) ?? hubPaths.FirstOrDefault();
            }

            return baseIdentity with
            {
                UsbDeviceInstanceId = usbId,
                HardwareId = CfgMgr32.GetNodeStringList(usb, CfgMgr32.DEVPKEY_Device_HardwareIds).FirstOrDefault(),
                VendorId = PnpIds.Vid(usbId) ?? baseIdentity.VendorId,
                ProductId = PnpIds.Pid(usbId) ?? baseIdentity.ProductId,
                SerialNumber = PnpIds.SerialFromUsbInstanceId(usbId),
                UsbLocationPath = locationPath,
                UsbLocationInfo = locationInfo,
                ParentHubInstanceId = hubId,
                ParentHubLocationPath = hubPath ?? PnpIds.HubPathOf(locationPath),
                PortNumber = PnpIds.PortFromLocation(locationPath, locationInfo),
                Description = description,
                Manufacturer = manufacturer,
                ContainerId = container?.ToString(),
                ResolutionError = locationPath is null ? "Windows did not report DEVPKEY_Device_LocationPaths for this device" : null,
            };
        }
        catch (Exception ex)
        {
            return baseIdentity with { ResolutionError = "Topology resolution failed: " + ex.Message };
        }
    }
}
