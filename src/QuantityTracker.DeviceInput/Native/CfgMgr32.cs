using System.Runtime.InteropServices;
using System.Text;

namespace QuantityTracker.DeviceInput.Native;

/// <summary>Configuration Manager (cfgmgr32.dll) access to the Plug and Play device tree and unified device properties.</summary>
internal static class CfgMgr32
{
    public const uint CR_SUCCESS = 0x00;
    public const uint CR_BUFFER_SMALL = 0x1A;
    public const uint CM_LOCATE_DEVNODE_NORMAL = 0;

    public const uint DEVPROP_TYPE_STRING = 0x12;
    public const uint DEVPROP_TYPE_STRING_LIST = 0x2012;
    public const uint DEVPROP_TYPE_GUID = 0x0D;

    [StructLayout(LayoutKind.Sequential)]
    public struct DEVPROPKEY(Guid fmtid, uint pid)
    {
        public Guid FmtId = fmtid;
        public uint Pid = pid;
    }

    private static readonly Guid DeviceGeneral = new("a45c254e-df1c-4efd-8020-67d146a850e0");

    public static DEVPROPKEY DEVPKEY_Device_DeviceDesc = new(DeviceGeneral, 2);
    public static DEVPROPKEY DEVPKEY_Device_HardwareIds = new(DeviceGeneral, 3);
    public static DEVPROPKEY DEVPKEY_Device_Manufacturer = new(DeviceGeneral, 13);
    public static DEVPROPKEY DEVPKEY_Device_FriendlyName = new(DeviceGeneral, 14);
    public static DEVPROPKEY DEVPKEY_Device_LocationInfo = new(DeviceGeneral, 15);
    public static DEVPROPKEY DEVPKEY_Device_LocationPaths = new(DeviceGeneral, 37);
    public static DEVPROPKEY DEVPKEY_Device_InstanceId = new(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);
    public static DEVPROPKEY DEVPKEY_Device_ContainerId = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
    public static DEVPROPKEY DEVPKEY_Device_BusReportedDeviceDesc = new(new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), 4);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Get_Parent(out uint parent, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Get_Device_ID_Size(out uint length, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Get_Device_IDW(uint devInst, [Out] char[] buffer, uint bufferLen, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint type, [Out] byte[]? buffer, ref uint size, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Get_Device_Interface_PropertyW(string deviceInterface, ref DEVPROPKEY key, out uint type, [Out] byte[]? buffer, ref uint size, uint flags);

    // ---- Helpers

    public static string? GetDeviceId(uint devInst)
    {
        if (CM_Get_Device_ID_Size(out var len, devInst, 0) != CR_SUCCESS) return null;
        var buf = new char[len + 1];
        return CM_Get_Device_IDW(devInst, buf, (uint)buf.Length, 0) == CR_SUCCESS ? new string(buf, 0, (int)len) : null;
    }

    public static uint? Locate(string instanceId) =>
        CM_Locate_DevNodeW(out var inst, instanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS ? inst : null;

    public static uint? Parent(uint devInst) =>
        CM_Get_Parent(out var p, devInst, 0) == CR_SUCCESS ? p : null;

    public static byte[]? GetNodeProperty(uint devInst, DEVPROPKEY key, out uint type)
    {
        uint size = 0;
        var cr = CM_Get_DevNode_PropertyW(devInst, ref key, out type, null, ref size, 0);
        if (cr != CR_BUFFER_SMALL || size == 0) return null;
        var buf = new byte[size];
        return CM_Get_DevNode_PropertyW(devInst, ref key, out type, buf, ref size, 0) == CR_SUCCESS ? buf : null;
    }

    public static string? GetNodeString(uint devInst, DEVPROPKEY key)
    {
        var buf = GetNodeProperty(devInst, key, out var type);
        return buf is null || type != DEVPROP_TYPE_STRING ? null : DecodeString(buf);
    }

    public static string[] GetNodeStringList(uint devInst, DEVPROPKEY key)
    {
        var buf = GetNodeProperty(devInst, key, out var type);
        if (buf is null) return [];
        if (type == DEVPROP_TYPE_STRING) return [DecodeString(buf)];
        return type != DEVPROP_TYPE_STRING_LIST ? [] :
            Encoding.Unicode.GetString(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public static Guid? GetNodeGuid(uint devInst, DEVPROPKEY key)
    {
        var buf = GetNodeProperty(devInst, key, out var type);
        return buf is { Length: >= 16 } && type == DEVPROP_TYPE_GUID ? new Guid(buf.AsSpan(0, 16)) : null;
    }

    public static string? GetInterfaceString(string interfacePath, DEVPROPKEY key)
    {
        uint size = 0;
        var cr = CM_Get_Device_Interface_PropertyW(interfacePath, ref key, out _, null, ref size, 0);
        if (cr != CR_BUFFER_SMALL || size == 0) return null;
        var buf = new byte[size];
        return CM_Get_Device_Interface_PropertyW(interfacePath, ref key, out var type, buf, ref size, 0) == CR_SUCCESS && type == DEVPROP_TYPE_STRING
            ? DecodeString(buf) : null;
    }

    private static string DecodeString(byte[] buf) => Encoding.Unicode.GetString(buf).TrimEnd('\0');
}
