namespace QuantityTracker.Core.Input;

public enum KeyKind
{
    Ignore,
    Digit,
    Enter,
    Backspace,
    Clear,
    /// <summary>A printable but invalid character (decimal point, sign, operator, letter). Recorded so Enter rejects the entry.</summary>
    Invalid,
}

public readonly record struct KeyClassification(KeyKind Kind, char Char = '\0');

/// <summary>
/// Maps a raw key event to a quantity-entry action.
/// Scan codes are used first because they do not depend on the (system-wide) NumLock state:
/// numpad "1" is scan code 0x4F whether Windows reports VK_NUMPAD1 or VK_END.
/// Virtual-key codes are a fallback for devices that report no scan code.
/// </summary>
public static class KeyClassifier
{
    // Scan codes (set 1)
    public const ushort SC_ESC = 0x01, SC_BACKSPACE = 0x0E, SC_ENTER = 0x1C, SC_NUMLOCK = 0x45;
    public const ushort SC_NP7 = 0x47, SC_NP8 = 0x48, SC_NP9 = 0x49, SC_NPMINUS = 0x4A;
    public const ushort SC_NP4 = 0x4B, SC_NP5 = 0x4C, SC_NP6 = 0x4D, SC_NPPLUS = 0x4E;
    public const ushort SC_NP1 = 0x4F, SC_NP2 = 0x50, SC_NP3 = 0x51, SC_NP0 = 0x52, SC_NPDECIMAL = 0x53;
    public const ushort SC_NPMULTIPLY = 0x37, SC_NPDIVIDE = 0x35 /* with E0 */, SC_DELETE = 0x53 /* with E0 */;

    // Virtual keys
    private const ushort VK_BACK = 0x08, VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_DELETE = 0x2E;
    private const ushort VK_NUMPAD0 = 0x60, VK_NUMPAD9 = 0x69, VK_MULTIPLY = 0x6A, VK_ADD = 0x6B;
    private const ushort VK_SUBTRACT = 0x6D, VK_DECIMAL = 0x6E, VK_DIVIDE = 0x6F;
    private const ushort VK_OEM_PERIOD = 0xBE, VK_OEM_COMMA = 0xBC, VK_OEM_MINUS = 0xBD;

    private static readonly Dictionary<ushort, char> NumpadDigits = new()
    {
        [SC_NP0] = '0', [SC_NP1] = '1', [SC_NP2] = '2', [SC_NP3] = '3', [SC_NP4] = '4',
        [SC_NP5] = '5', [SC_NP6] = '6', [SC_NP7] = '7', [SC_NP8] = '8', [SC_NP9] = '9',
    };

    public static KeyClassification Classify(ushort makeCode, bool e0, ushort virtualKey)
    {
        if (makeCode is 0 or 0xFF) return ClassifyByVirtualKey(virtualKey); // 0xFF = KEYBOARD_OVERRUN_MAKE_CODE

        if (!e0)
        {
            if (NumpadDigits.TryGetValue(makeCode, out var d)) return new(KeyKind.Digit, d);
            switch (makeCode)
            {
                case SC_ENTER: return new(KeyKind.Enter);
                case SC_BACKSPACE: return new(KeyKind.Backspace);
                case SC_ESC: return new(KeyKind.Clear);
                case SC_NUMLOCK: return new(KeyKind.Ignore);
                case SC_NPDECIMAL: return new(KeyKind.Invalid, '.');
                case SC_NPMINUS: return new(KeyKind.Invalid, '-');
                case SC_NPPLUS: return new(KeyKind.Invalid, '+');
                case SC_NPMULTIPLY: return new(KeyKind.Invalid, '*');
            }
            // Top-row digits 1..9,0 (scan 0x02..0x0B) - some keypads emit these.
            if (makeCode is >= 0x02 and <= 0x0B) return new(KeyKind.Digit, makeCode == 0x0B ? '0' : (char)('1' + makeCode - 0x02));
            if (makeCode == 0x0C) return new(KeyKind.Invalid, '-'); // main '-' key
            if (makeCode == 0x34) return new(KeyKind.Invalid, '.'); // main '.' key
            if (makeCode == 0x33) return new(KeyKind.Invalid, ','); // main ',' key
            return ClassifyByVirtualKey(virtualKey);
        }

        // E0-prefixed (extended) keys
        switch (makeCode)
        {
            case SC_ENTER: return new(KeyKind.Enter);          // Numpad Enter
            case SC_NPDIVIDE: return new(KeyKind.Invalid, '/');
            case SC_DELETE: return new(KeyKind.Clear);          // Dedicated Delete key
            case 0x2A or 0x36: return new(KeyKind.Ignore);      // "fake shift" sequences
            case SC_NUMLOCK: return new(KeyKind.Ignore);
        }
        return new(KeyKind.Ignore); // arrows, Home/End etc. from the navigation cluster
    }

    private static KeyClassification ClassifyByVirtualKey(ushort vk)
    {
        if (vk is >= VK_NUMPAD0 and <= VK_NUMPAD9) return new(KeyKind.Digit, (char)('0' + vk - VK_NUMPAD0));
        if (vk is >= 0x30 and <= 0x39) return new(KeyKind.Digit, (char)vk);
        return vk switch
        {
            VK_RETURN => new(KeyKind.Enter),
            VK_BACK => new(KeyKind.Backspace),
            VK_ESCAPE or VK_DELETE => new(KeyKind.Clear),
            VK_DECIMAL or VK_OEM_PERIOD => new(KeyKind.Invalid, '.'),
            VK_OEM_COMMA => new(KeyKind.Invalid, ','),
            VK_SUBTRACT or VK_OEM_MINUS => new(KeyKind.Invalid, '-'),
            VK_ADD => new(KeyKind.Invalid, '+'),
            VK_MULTIPLY => new(KeyKind.Invalid, '*'),
            VK_DIVIDE => new(KeyKind.Invalid, '/'),
            >= 0x41 and <= 0x5A => new(KeyKind.Invalid, (char)vk),
            _ => new(KeyKind.Ignore),
        };
    }
}
