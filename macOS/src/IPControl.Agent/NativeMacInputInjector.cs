using System.Diagnostics;
using System.Runtime.InteropServices;
using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class NativeMacInputInjector : IInputInjector
{
    private readonly InputDiagnostics? _diagnostics;
    private int _x = 400;
    private int _y = 300;
    private bool _positionInitialized;
    private ulong _eventFlags;
    private IntPtr _eventSource;
    private readonly object _inputSync = new();
    private readonly AutoResetEvent _moveSignal = new(false);
    private int _pendingDeltaX;
    private int _pendingDeltaY;
    private bool _moveLoopStarted;
    private ulong _lastClickButton = ulong.MaxValue;
    private int _lastClickX;
    private int _lastClickY;
    private long _lastClickTicks;
    private int _clickState;

    private const uint kCGEventMouseMoved = 6, kCGEventLeftMouseDown = 1, kCGEventLeftMouseUp = 2;
    private const uint kCGEventRightMouseDown = 3, kCGEventRightMouseUp = 4;
    private const uint kCGEventOtherMouseDown = 25, kCGEventOtherMouseUp = 26;
    private const ulong kCGMouseButtonLeft = 0, kCGMouseButtonRight = 1, kCGMouseButtonCenter = 2;
    private const int kCGHIDEventTap = 0;
    private const ulong kCGEventFlagMaskShift = 1UL << 17;
    private const ulong kCGEventFlagMaskControl = 1UL << 18;
    private const ulong kCGEventFlagMaskAlternate = 1UL << 19;
    private const ulong kCGEventFlagMaskCommand = 1UL << 20;
    private const int kCGMouseEventClickState = 1;
    private const int kCGMouseEventDeltaX = 4;
    private const int kCGMouseEventDeltaY = 5;
    private const int kCGEventSourceUserData = 42;
    private const long IPControlInjectedEventMarker = 0x49504354;
    private const int kCGEventSourceStateHIDSystemState = 1;
    private const int DoubleClickMilliseconds = 500;
    private const int DoubleClickMoveTolerance = 4;
    private static readonly int MouseFlushIntervalMilliseconds = ReadMouseFlushInterval();

    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(ApplicationServices)] private static extern IntPtr CGEventSourceCreate(int stateID);
    [DllImport(ApplicationServices)] private static extern void CGEventSourceSetLocalEventsSuppressionInterval(IntPtr source, double seconds);
    [DllImport(ApplicationServices)] private static extern IntPtr CGEventCreate(IntPtr source);
    [DllImport(ApplicationServices)] private static extern IntPtr CGEventCreateMouseEvent(IntPtr s, uint t, CGPoint p, ulong b);
    [DllImport(ApplicationServices)] private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr s, ushort k, bool d);
    [DllImport(ApplicationServices)] private static extern IntPtr CGEventCreateScrollWheelEvent(IntPtr s, uint u, uint wc, int w1);
    [DllImport(ApplicationServices)] private static extern CGPoint CGEventGetLocation(IntPtr e);
    [DllImport(ApplicationServices)] private static extern void CGEventSetFlags(IntPtr e, ulong flags);
    [DllImport(ApplicationServices)] private static extern void CGEventSetIntegerValueField(IntPtr e, int field, long value);
    [DllImport(ApplicationServices)] private static extern void CGEventPost(int tap, IntPtr e);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);

    [StructLayout(LayoutKind.Sequential)] private struct CGPoint { public double x, y; }

    public string Name => "macOS CGEvent (native)";

    public NativeMacInputInjector(InputDiagnostics? diagnostics = null)
    {
        _diagnostics = diagnostics;
    }

    public Task<bool> ProbeAsync()
    {
        return Task.FromResult(OperatingSystem.IsMacOS());
    }

    public Task ApplyAsync(InputPacket packet)
    {
        switch (packet.Kind)
        {
            case InputPacketKind.MouseMove:
                if (packet.IsAbsolute)
                {
                    lock (_inputSync)
                    {
                        FlushPendingMoveLocked();
                        EnsureEventSourceLocked();
                        int oldX = _x;
                        int oldY = _y;
                        _x = (int)Math.Round(packet.X);
                        _y = (int)Math.Round(packet.Y);
                        _positionInitialized = true;
                        PostMouse(kCGEventMouseMoved, _x, _y, kCGMouseButtonLeft, _eventFlags, deltaX: _x - oldX, deltaY: _y - oldY);
                    }
                }
                else
                {
                    EnqueueRelativeMove(packet.DeltaX, packet.DeltaY);
                }
                break;
            case InputPacketKind.MouseButton:
                lock (_inputSync)
                {
                    FlushPendingMoveLocked();
                    EnsurePointerPositionLocked();
                    (uint d, uint u, ulong b) = NormalizeButton(packet.Button) switch { "left" => (kCGEventLeftMouseDown, kCGEventLeftMouseUp, kCGMouseButtonLeft), "right" => (kCGEventRightMouseDown, kCGEventRightMouseUp, kCGMouseButtonRight), "middle" => (kCGEventOtherMouseDown, kCGEventOtherMouseUp, kCGMouseButtonCenter), _ => (0u, 0u, kCGMouseButtonLeft) };
                    uint t = packet.IsDown ? d : u;
                    if (t != 0)
                    {
                        int clickState = GetClickState(b, packet.IsDown);
                        PostMouse(t, _x, _y, b, _eventFlags, clickState);
                    }
                }
                break;
            case InputPacketKind.MouseWheel:
                if (packet.WheelDelta == 0) break;
                int lines = Math.Clamp(packet.WheelDelta / 120, -10, 10);
                if (lines == 0) lines = Math.Sign(packet.WheelDelta);
                lock (_inputSync)
                {
                    EnsureEventSourceLocked();
                    IntPtr scrollEvent = CGEventCreateScrollWheelEvent(_eventSource, 1, 1, lines);
                    PostEvent(scrollEvent, _eventFlags);
                }
                break;
            case InputPacketKind.Key:
                FlushPendingMove();
                {
                    ushort mk = MapWindowsKeyToMacKeyCode(packet.KeyCode, packet.ScanCode);
                    if (mk == 0xFFFF) break;
                    if (packet.KeyCode == 0x14)
                    {
                        if (packet.IsDown)
                        {
                            lock (_inputSync)
                            {
                                EnsureEventSourceLocked();
                                IntPtr downEvent = CGEventCreateKeyboardEvent(_eventSource, mk, true);
                                PostEvent(downEvent, _eventFlags);
                                IntPtr upEvent = CGEventCreateKeyboardEvent(_eventSource, mk, false);
                                PostEvent(upEvent, _eventFlags);
                            }
                        }
                        break;
                    }
                    UpdateModifierFlags(packet.KeyCode, packet.IsDown);
                    lock (_inputSync)
                    {
                        EnsureEventSourceLocked();
                        IntPtr keyEvent = CGEventCreateKeyboardEvent(_eventSource, mk, packet.IsDown);
                        PostEvent(keyEvent, _eventFlags);
                    }
                }
                break;
            case InputPacketKind.Release:
                FlushPendingMove();
                _eventFlags = 0;
                break;
            case InputPacketKind.Clipboard: SetClipboardViaPbcopy(packet.ClipboardText); break;
        }
        return Task.CompletedTask;
    }

    private void EnqueueRelativeMove(int deltaX, int deltaY)
    {
        _diagnostics?.MoveQueued(deltaX, deltaY);
        EnsureMoveLoopStarted();
        lock (_inputSync)
        {
            EnsurePointerPositionLocked();
            _pendingDeltaX += deltaX;
            _pendingDeltaY += deltaY;
        }
        _moveSignal.Set();
    }

    private void EnsureMoveLoopStarted()
    {
        if (_moveLoopStarted) return;

        lock (_inputSync)
        {
            if (_moveLoopStarted) return;
            Thread thread = new(MouseFlushLoop)
            {
                IsBackground = true,
                Name = "IPControl mouse flush",
                Priority = ThreadPriority.AboveNormal
            };
            _moveLoopStarted = true;
            thread.Start();
        }
    }

    private void MouseFlushLoop()
    {
        while (true)
        {
            _moveSignal.WaitOne();
            while (true)
            {
                Thread.Sleep(MouseFlushIntervalMilliseconds);
                bool hasMore;
                lock (_inputSync)
                {
                    FlushPendingMoveLocked();
                    hasMore = _pendingDeltaX != 0 || _pendingDeltaY != 0;
                }

                if (!hasMore)
                {
                    break;
                }
            }
        }
    }

    private void FlushPendingMove()
    {
        lock (_inputSync)
        {
            FlushPendingMoveLocked();
        }
    }

    private void FlushPendingMoveLocked()
    {
        if (_pendingDeltaX == 0 && _pendingDeltaY == 0) return;

        EnsureEventSourceLocked();
        int deltaX = _pendingDeltaX;
        int deltaY = _pendingDeltaY;
        _x += _pendingDeltaX;
        _y += _pendingDeltaY;
        _pendingDeltaX = 0;
        _pendingDeltaY = 0;
        PostMouse(kCGEventMouseMoved, _x, _y, kCGMouseButtonLeft, _eventFlags, deltaX: deltaX, deltaY: deltaY);
        _diagnostics?.MouseFlushed();
    }

    private void EnsurePointerPositionLocked()
    {
        if (_positionInitialized) return;

        EnsureEventSourceLocked();
        IntPtr e = CGEventCreate(_eventSource);
        if (e == IntPtr.Zero) return;

        CGPoint point = CGEventGetLocation(e);
        CFRelease(e);
        _x = (int)Math.Round(point.x);
        _y = (int)Math.Round(point.y);
        _positionInitialized = true;
    }

    private void EnsureEventSourceLocked()
    {
        if (_eventSource != IntPtr.Zero) return;

        _eventSource = CGEventSourceCreate(kCGEventSourceStateHIDSystemState);
        if (_eventSource != IntPtr.Zero)
        {
            CGEventSourceSetLocalEventsSuppressionInterval(_eventSource, 0);
        }
    }

    private void PostMouse(uint type, int x, int y, ulong btn, ulong flags, int clickState = 0, int deltaX = 0, int deltaY = 0)
    {
        EnsureEventSourceLocked();
        IntPtr e = CGEventCreateMouseEvent(_eventSource, type, new CGPoint { x = x, y = y }, btn);
        if (clickState > 0)
        {
            CGEventSetIntegerValueField(e, kCGMouseEventClickState, clickState);
        }
        if (type == kCGEventMouseMoved)
        {
            CGEventSetIntegerValueField(e, kCGMouseEventDeltaX, deltaX);
            CGEventSetIntegerValueField(e, kCGMouseEventDeltaY, deltaY);
        }
        PostEvent(e, flags);
    }

    private static void PostEvent(IntPtr e, ulong flags)
    {
        if (e == IntPtr.Zero) return;
        CGEventSetIntegerValueField(e, kCGEventSourceUserData, IPControlInjectedEventMarker);
        CGEventSetFlags(e, flags);
        CGEventPost(kCGHIDEventTap, e);
        CFRelease(e);
    }

    private static string NormalizeButton(string button)
    {
        if (string.IsNullOrWhiteSpace(button)) return "";
        return button.Trim().ToLowerInvariant() switch
        {
            "0" or "leftbutton" or "primary" => "left",
            "1" or "rightbutton" or "secondary" => "right",
            "2" or "middlebutton" or "center" or "wheel" => "middle",
            string value => value
        };
    }

    private void UpdateModifierFlags(int vk, bool isDown)
    {
        ulong flag = vk switch
        {
            0x10 or 0xA0 or 0xA1 => kCGEventFlagMaskShift,
            0x11 or 0xA2 or 0xA3 => kCGEventFlagMaskControl,
            0x12 or 0xA4 or 0xA5 => kCGEventFlagMaskAlternate,
            0x5B or 0x5C => kCGEventFlagMaskCommand,
            _ => 0
        };

        if (flag == 0) return;

        if (isDown)
        {
            _eventFlags |= flag;
        }
        else
        {
            _eventFlags &= ~flag;
        }
    }

    private int GetClickState(ulong button, bool isDown)
    {
        if (!isDown)
        {
            return Math.Max(_clickState, 1);
        }

        long nowTicks = Environment.TickCount64;
        bool closeInTime = nowTicks - _lastClickTicks <= DoubleClickMilliseconds;
        bool closeInSpace = Math.Abs(_x - _lastClickX) <= DoubleClickMoveTolerance &&
            Math.Abs(_y - _lastClickY) <= DoubleClickMoveTolerance;

        _clickState = _lastClickButton == button && closeInTime && closeInSpace
            ? Math.Min(_clickState + 1, 3)
            : 1;

        _lastClickButton = button;
        _lastClickX = _x;
        _lastClickY = _y;
        _lastClickTicks = nowTicks;
        return _clickState;
    }

    private static void SetClipboardViaPbcopy(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { using Process? p = Process.Start(new ProcessStartInfo("/usr/bin/pbcopy") { RedirectStandardInput = true, UseShellExecute = false }); if (p is not null) { p.StandardInput.Write(text); p.StandardInput.Close(); p.WaitForExit(2000); } } catch { }
    }

    private static ushort MapWindowsKeyToMacKeyCode(int vk, int scanCode)
    {
        ushort vkMapped = MapWindowsVkToMacKeyCode(vk);
        if (ShouldPreferVkMapping(vk) && vkMapped != 0xFFFF)
        {
            return vkMapped;
        }

        ushort mapped = MapWindowsScanCodeToMacKeyCode(scanCode);
        return mapped != 0xFFFF ? mapped : vkMapped;
    }

    private static bool ShouldPreferVkMapping(int vk)
    {
        return vk is
            0x14 or // Caps Lock
            0x21 or 0x22 or 0x23 or 0x24 or // Page Up/Down, End, Home
            0x25 or 0x26 or 0x27 or 0x28 or // Arrow keys
            0x2D or 0x2E or // Insert, Delete
            0x90 or 0x91; // Num Lock, Scroll Lock
    }

    private static ushort MapWindowsScanCodeToMacKeyCode(int scanCode)
    {
        int sc = scanCode & 0x1FF;
        bool extended = (scanCode & 0xE000) == 0xE000 || (scanCode & 0x0100) != 0;
        int baseCode = scanCode & 0xFF;

        return (extended, baseCode) switch
        {
            // Extended navigation block and keypad aliases from Windows Set 1 scancodes.
            (true, 0x1C) => 76,  // Keypad Enter
            (true, 0x35) => 75,  // Keypad /
            (true, 0x47) => 115, // Home
            (true, 0x48) => 126, // Up
            (true, 0x49) => 116, // Page Up
            (true, 0x4B) => 123, // Left
            (true, 0x4D) => 124, // Right
            (true, 0x4F) => 119, // End
            (true, 0x50) => 125, // Down
            (true, 0x51) => 121, // Page Down
            (true, 0x52) => 114, // Help/Insert
            (true, 0x53) => 117, // Forward Delete
            _ => sc switch
            {
                0x01 => 53,  // Esc
                0x02 => 18, 0x03 => 19, 0x04 => 20, 0x05 => 21, 0x06 => 23,
                0x07 => 22, 0x08 => 26, 0x09 => 28, 0x0A => 25, 0x0B => 29,
                0x0C => 27, 0x0D => 24, 0x0E => 51, 0x0F => 48,
                0x10 => 12, 0x11 => 13, 0x12 => 14, 0x13 => 15, 0x14 => 17,
                0x15 => 16, 0x16 => 32, 0x17 => 34, 0x18 => 31, 0x19 => 35,
                0x1A => 33, 0x1B => 30, 0x1C => 36, 0x1D => 59,
                0x1E => 0, 0x1F => 1, 0x20 => 2, 0x21 => 3, 0x22 => 5,
                0x23 => 4, 0x24 => 38, 0x25 => 40, 0x26 => 37, 0x27 => 41,
                0x28 => 39, 0x29 => 50, 0x2A => 56, 0x2B => 42,
                0x2C => 6, 0x2D => 7, 0x2E => 8, 0x2F => 9, 0x30 => 11,
                0x31 => 45, 0x32 => 46, 0x33 => 43, 0x34 => 47, 0x35 => 44,
                0x36 => 60, 0x37 => 67, 0x38 => 58, 0x39 => 49,
                0x3A => 57, // Caps Lock
                0x3B => 122, 0x3C => 120, 0x3D => 99, 0x3E => 118,
                0x3F => 96, 0x40 => 97, 0x41 => 98, 0x42 => 100,
                0x43 => 101, 0x44 => 109,
                0x45 => 71, // Num Lock -> Clear
                0x46 => 107, // Scroll Lock -> F14
                0x47 => 89, 0x48 => 91, 0x49 => 92,
                0x4A => 78, 0x4B => 86, 0x4C => 87, 0x4D => 88,
                0x4E => 69, 0x4F => 83, 0x50 => 84, 0x51 => 85,
                0x52 => 82, 0x53 => 65, 0x57 => 103, 0x58 => 111,
                0x5B => 55, 0x5C => 54,
                _ => 0xFFFF
            }
        };
    }

    private static ushort MapWindowsVkToMacKeyCode(int vk) => vk switch
    {
        >= 0x41 and <= 0x5A => (ushort)(vk - 0x41) switch
        {
            0 => 0, 1 => 11, 2 => 8, 3 => 2, 4 => 14, 5 => 3, 6 => 5, 7 => 4, 8 => 34, 9 => 38,
            10 => 40, 11 => 37, 12 => 46, 13 => 45, 14 => 31, 15 => 35, 16 => 12, 17 => 15, 18 => 1, 19 => 17,
            20 => 32, 21 => 9, 22 => 13, 23 => 7, 24 => 16, 25 => 6, _ => 0xFFFF
        },
        // Numbers 0-9
        0x30 => 29, 0x31 => 18, 0x32 => 19, 0x33 => 20, 0x34 => 21,
        0x35 => 23, 0x36 => 22, 0x37 => 26, 0x38 => 28, 0x39 => 25,
        // Function keys
        >= 0x70 and <= 0x87 => (ushort)(vk - 0x70) switch
        {
            0 => 122, 1 => 120, 2 => 99, 3 => 118, 4 => 96, 5 => 97,
            6 => 98, 7 => 100, 8 => 101, 9 => 109, 10 => 103, 11 => 111,
            12 => 105, 13 => 107, 14 => 113, 15 => 106, 16 => 64, 17 => 79,
            18 => 80, 19 => 90, _ => 0xFFFF
        },
        // Keypad
        >= 0x60 and <= 0x69 => (ushort)(vk - 0x60) switch
        {
            0 => 82, 1 => 83, 2 => 84, 3 => 85, 4 => 86,
            5 => 87, 6 => 88, 7 => 89, 8 => 91, 9 => 92, _ => 0xFFFF
        },
        0x6A => 67, 0x6B => 69, 0x6C => 0xFFFF, 0x6D => 78, 0x6E => 65, 0x6F => 75,
        // Special
        0x20 => 49, 0x0D => 36, 0x08 => 51, 0x1B => 53, 0x09 => 48,
        0x14 => 57, 0x90 => 71, 0x91 => 107,
        0x10 => 56, 0xA0 => 56, 0xA1 => 60,
        0x11 => 59, 0xA2 => 59, 0xA3 => 62,
        0x12 => 58, 0xA4 => 58, 0xA5 => 61,
        0x5B => 55, 0x5C => 54,
        0x25 => 123, 0x27 => 124, 0x26 => 126, 0x28 => 125,
        0x21 => 116, 0x22 => 121, 0x24 => 115, 0x23 => 119, 0x2D => 114, 0x2E => 117,
        // Punctuation
        0xBD => 27, 0xBB => 24, 0xDB => 33, 0xDD => 30,
        0xBA => 41, 0xDE => 39, 0xBC => 43, 0xBE => 47, 0xBF => 44,
        0xDC => 42, 0xC0 => 50,
        _ => 0xFFFF
    };

    private static int ReadMouseFlushInterval()
    {
        string? value = Environment.GetEnvironmentVariable("IPCONTROL_MOUSE_FLUSH_MS");
        return int.TryParse(value, out int ms) ? Math.Clamp(ms, 1, 16) : 4;
    }
}
