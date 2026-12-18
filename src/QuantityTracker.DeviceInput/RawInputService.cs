using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Devices;
using QuantityTracker.Core.Input;
using QuantityTracker.DeviceInput.Native;

namespace QuantityTracker.DeviceInput;

/// <summary>
/// Receives device-specific keyboard input through Windows Raw Input on a dedicated thread with its own hidden
/// top-level window and message loop, so a busy UI thread can never delay or drop key events.
///
/// Registration: Generic Desktop / Keyboard with RIDEV_INPUTSINK (receive input while not in the foreground) and
/// RIDEV_DEVNOTIFY (WM_INPUT_DEVICE_CHANGE arrival/removal). RIDEV_NOLEGACY is deliberately NOT used: this is
/// passive observation; keystrokes still reach the foreground application as normal.
/// </summary>
public sealed class RawInputService(ILogger<RawInputService> logger) : IRawInputService
{
    private const string WindowClass = "QuantityTracker.RawInputSink";

    private Thread? _thread;
    private IntPtr _hwnd;
    private User32.WndProc? _wndProc; // must stay referenced while the window exists
    private IntPtr _buffer;
    private uint _bufferSize;
    private readonly ManualResetEventSlim _ready = new();

    public bool IsSimulated => false;
    public string Description => "Windows Raw Input (background sink)";
    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }

    public event Action<RawKeyEvent>? KeyReceived;
    public event Action<DeviceChange>? DeviceChanged;

    public void Start()
    {
        if (_thread is not null) return;
        _thread = new Thread(MessageLoop) { IsBackground = true, Name = "RawInput" };
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(10)))
            LastError = "Raw Input thread did not start in time";
        if (LastError is not null) throw new InvalidOperationException(LastError);
    }

    public void Stop()
    {
        if (_thread is null) return;
        if (_hwnd != IntPtr.Zero) User32.PostMessageW(_hwnd, User32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(5));
        _thread = null;
    }

    public void Dispose() => Stop();

    private void MessageLoop()
    {
        var hInstance = User32.GetModuleHandleW(null);
        try
        {
            _wndProc = WindowProc;
            var wc = new User32.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<User32.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = WindowClass,
            };
            if (User32.RegisterClassExW(ref wc) == 0)
            {
                var err = Marshal.GetLastWin32Error();
                if (err != 1410) throw new Win32Exception(err, "RegisterClassEx failed"); // 1410 = class already exists
            }

            // A hidden, never-shown top-level window (not HWND_MESSAGE) - required target for RIDEV_INPUTSINK.
            _hwnd = User32.CreateWindowExW(User32.WS_EX_TOOLWINDOW, WindowClass, "QuantityTracker Raw Input", User32.WS_POPUP,
                0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx failed");

            var devices = new[]
            {
                new User32.RAWINPUTDEVICE
                {
                    UsagePage = User32.HID_USAGE_PAGE_GENERIC,
                    Usage = User32.HID_USAGE_GENERIC_KEYBOARD,
                    Flags = User32.RIDEV_INPUTSINK | User32.RIDEV_DEVNOTIFY,
                    Target = _hwnd,
                },
            };
            if (!User32.RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<User32.RAWINPUTDEVICE>()))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterRawInputDevices failed");

            IsRunning = true;
            logger.LogInformation("Raw Input registered (keyboard, INPUTSINK|DEVNOTIFY) on hidden window {Hwnd:X}", (long)_hwnd);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            logger.LogError(ex, "Raw Input initialisation failed");
            _ready.Set();
            return;
        }
        _ready.Set();

        while (User32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            User32.TranslateMessage(ref msg);
            User32.DispatchMessageW(ref msg);
        }

        try
        {
            var remove = new[] { new User32.RAWINPUTDEVICE { UsagePage = User32.HID_USAGE_PAGE_GENERIC, Usage = User32.HID_USAGE_GENERIC_KEYBOARD, Flags = User32.RIDEV_REMOVE, Target = IntPtr.Zero } };
            User32.RegisterRawInputDevices(remove, 1, (uint)Marshal.SizeOf<User32.RAWINPUTDEVICE>());
            User32.UnregisterClassW(WindowClass, hInstance);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Raw Input cleanup failed");
        }
        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
        _buffer = IntPtr.Zero;
        IsRunning = false;
        logger.LogInformation("Raw Input stopped");
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case User32.WM_INPUT:
                    ReadInput(lParam);
                    break; // DefWindowProc must still run to release the raw input data

                case User32.WM_INPUT_DEVICE_CHANGE:
                    var kind = (int)wParam == User32.GIDC_ARRIVAL ? DeviceChangeKind.Arrived : DeviceChangeKind.Removed;
                    DeviceChanged?.Invoke(new DeviceChange(lParam, kind, DateTime.UtcNow));
                    return IntPtr.Zero;

                case User32.WM_CLOSE:
                    User32.DestroyWindow(hWnd);
                    return IntPtr.Zero;

                case User32.WM_DESTROY:
                    _hwnd = IntPtr.Zero;
                    User32.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Raw Input window procedure failed (msg {Msg:X})", msg);
        }
        return User32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ReadInput(IntPtr hRawInput)
    {
        var headerSize = (uint)Marshal.SizeOf<User32.RAWINPUTHEADER>();
        uint size = 0;
        User32.GetRawInputData(hRawInput, User32.RID_INPUT, IntPtr.Zero, ref size, headerSize);
        if (size == 0) return;
        if (size > _bufferSize)
        {
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            _buffer = Marshal.AllocHGlobal((int)size);
            _bufferSize = size;
        }
        if (User32.GetRawInputData(hRawInput, User32.RID_INPUT, _buffer, ref size, headerSize) == uint.MaxValue) return;

        var header = Marshal.PtrToStructure<User32.RAWINPUTHEADER>(_buffer);
        if (header.Type != User32.RIM_TYPEKEYBOARD) return;
        var kb = Marshal.PtrToStructure<User32.RAWKEYBOARD>(_buffer + (int)headerSize);

        KeyReceived?.Invoke(new RawKeyEvent(header.Device, kb.MakeCode, kb.Flags, kb.VKey, DateTime.UtcNow));
    }
}
