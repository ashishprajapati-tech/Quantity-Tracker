namespace QuantityTracker.Core.Input;

/// <summary>
/// One keyboard event as delivered by Raw Input (or the simulator). Mirrors RAWKEYBOARD.
/// </summary>
/// <param name="DeviceHandle">RAWINPUTHEADER.hDevice. Session-scoped: not stable across reconnects or reboots.</param>
/// <param name="MakeCode">Hardware scan code (set 1).</param>
/// <param name="Flags">RI_KEY_BREAK (1), RI_KEY_E0 (2), RI_KEY_E1 (4).</param>
/// <param name="VirtualKey">Legacy virtual-key code (may depend on NumLock for numpad keys).</param>
/// <param name="TimestampUtc">Time the event was received by the application.</param>
public readonly record struct RawKeyEvent(nint DeviceHandle, ushort MakeCode, ushort Flags, ushort VirtualKey, DateTime TimestampUtc)
{
    public const ushort RI_KEY_BREAK = 1;
    public const ushort RI_KEY_E0 = 2;
    public const ushort RI_KEY_E1 = 4;

    public bool IsKeyUp => (Flags & RI_KEY_BREAK) != 0;
    public bool IsE0 => (Flags & RI_KEY_E0) != 0;
    public bool IsE1 => (Flags & RI_KEY_E1) != 0;

    public static RawKeyEvent Down(nint device, ushort makeCode, bool e0 = false, ushort vk = 0, DateTime? at = null)
        => new(device, makeCode, (ushort)(e0 ? RI_KEY_E0 : 0), vk, at ?? DateTime.UtcNow);

    public static RawKeyEvent Up(nint device, ushort makeCode, bool e0 = false, ushort vk = 0, DateTime? at = null)
        => new(device, makeCode, (ushort)(RI_KEY_BREAK | (e0 ? RI_KEY_E0 : 0)), vk, at ?? DateTime.UtcNow);
}
