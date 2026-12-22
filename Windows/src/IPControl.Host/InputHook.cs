using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IPControl.Host;

internal sealed class InputHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WhKeyboardLl = 13;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int WmMButtonDown = 0x0207;
    private const int WmMButtonUp = 0x0208;
    private const int WmMouseWheel = 0x020A;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint LlmHfInjected = 0x01;
    private const uint LlkHfInjected = 0x10;

    private readonly LowLevelProc _mouseProc;
    private readonly LowLevelProc _keyboardProc;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;

    public event EventHandler<MouseMoveEventArgs>? MouseMoved;
    public event EventHandler<MouseButtonEventArgs>? MouseButton;
    public event EventHandler<MouseWheelEventArgs>? MouseWheel;
    public event EventHandler<KeyEventPacketArgs>? KeyChanged;

    public InputHook()
    {
        _mouseProc = MouseCallback;
        _keyboardProc = KeyboardCallback;
    }

    public void Start()
    {
        _mouseHook = SetHook(WhMouseLl, _mouseProc);
        _keyboardHook = SetHook(WhKeyboardLl, _keyboardProc);
    }

    public void Dispose()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
        }
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
        }
    }

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
        {
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        MSLLHOOKSTRUCT data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        if ((data.flags & LlmHfInjected) != 0 ||
            data.dwExtraInfo == LocalInputInjector.InjectionMarker)
        {
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        bool handled = false;
        int message = wParam.ToInt32();

        switch (message)
        {
            case WmMouseMove:
                MouseMoveEventArgs move = new(new Point(data.pt.x, data.pt.y));
                MouseMoved?.Invoke(this, move);
                handled = move.Handled;
                break;
            case WmLButtonDown:
            case WmLButtonUp:
            case WmRButtonDown:
            case WmRButtonUp:
            case WmMButtonDown:
            case WmMButtonUp:
                MouseButtonEventArgs button = new(ButtonName(message), message is WmLButtonDown or WmRButtonDown or WmMButtonDown);
                MouseButton?.Invoke(this, button);
                handled = button.Handled;
                break;
            case WmMouseWheel:
                short delta = unchecked((short)((data.mouseData >> 16) & 0xffff));
                MouseWheelEventArgs wheel = new(delta);
                MouseWheel?.Invoke(this, wheel);
                handled = wheel.Handled;
                break;
        }

        return handled ? 1 : CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
        {
            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        KBDLLHOOKSTRUCT data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        if ((data.flags & LlkHfInjected) != 0 ||
            data.dwExtraInfo == LocalInputInjector.InjectionMarker)
        {
            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        int message = wParam.ToInt32();
        if (message is WmKeyDown or WmKeyUp or WmSysKeyDown or WmSysKeyUp)
        {
            KeyEventPacketArgs args = new(
                (int)data.vkCode,
                (int)data.scanCode,
                (data.flags & 0x01) != 0,
                message is WmKeyDown or WmSysKeyDown);
            KeyChanged?.Invoke(this, args);
            if (args.Handled)
            {
                return 1;
            }
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private static string ButtonName(int message) => message switch
    {
        WmLButtonDown or WmLButtonUp => "left",
        WmRButtonDown or WmRButtonUp => "right",
        WmMButtonDown or WmMButtonUp => "middle",
        _ => ""
    };

    private static IntPtr SetHook(int hookType, LowLevelProc proc)
    {
        using Process currentProcess = Process.GetCurrentProcess();
        using ProcessModule currentModule = currentProcess.MainModule!;
        return SetWindowsHookEx(hookType, proc, GetModuleHandle(currentModule.ModuleName), 0);
    }

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct POINT
    {
        public readonly int x;
        public readonly int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct MSLLHOOKSTRUCT
    {
        public readonly POINT pt;
        public readonly uint mouseData;
        public readonly uint flags;
        public readonly uint time;
        public readonly IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct KBDLLHOOKSTRUCT
    {
        public readonly uint vkCode;
        public readonly uint scanCode;
        public readonly uint flags;
        public readonly uint time;
        public readonly IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}

internal sealed class MouseMoveEventArgs(Point position) : EventArgs
{
    public Point Position { get; } = position;
    public bool Handled { get; set; }
}

internal sealed class MouseButtonEventArgs(string button, bool isDown) : EventArgs
{
    public string Button { get; } = button;
    public bool IsDown { get; } = isDown;
    public bool Handled { get; set; }
}

internal sealed class MouseWheelEventArgs(int delta) : EventArgs
{
    public int Delta { get; } = delta;
    public bool Handled { get; set; }
}

internal sealed class KeyEventPacketArgs(int keyCode, int scanCode, bool isExtended, bool isDown) : EventArgs
{
    public int KeyCode { get; } = keyCode;
    public int ScanCode { get; } = scanCode;
    public bool IsExtended { get; } = isExtended;
    public bool IsDown { get; } = isDown;
    public bool Handled { get; set; }
}
