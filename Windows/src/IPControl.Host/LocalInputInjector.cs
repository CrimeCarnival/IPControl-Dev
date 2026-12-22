using System.Runtime.InteropServices;
using IPControl.Shared;

namespace IPControl.Host;

internal static class LocalInputInjector
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public static readonly IntPtr InjectionMarker = new(0x49504354);

    public static void Inject(InputPacket packet)
    {
        switch (packet.Kind)
        {
            case InputPacketKind.MouseMove:
                InjectMouseMove(packet);
                break;
            case InputPacketKind.MouseButton:
                InjectMouseButton(packet.Button, packet.IsDown);
                break;
            case InputPacketKind.MouseWheel:
                SendMouse(MOUSEEVENTF_WHEEL, 0, 0, packet.WheelDelta);
                break;
            case InputPacketKind.Key:
                InjectKey(packet);
                break;
        }
    }

    private static void InjectMouseMove(InputPacket packet)
    {
        if (packet.IsAbsolute)
        {
            Rectangle desktop = SystemInformation.VirtualScreen;
            int horizontal = (int)Math.Round((packet.X - desktop.Left) * 65535 / Math.Max(1, desktop.Width - 1));
            int vertical = (int)Math.Round((packet.Y - desktop.Top) * 65535 / Math.Max(1, desktop.Height - 1));
            SendMouse(MOUSEEVENTF_MOVE | 0x8000 | 0x4000, horizontal, vertical, 0);
            return;
        }

        SendMouse(MOUSEEVENTF_MOVE, packet.DeltaX, packet.DeltaY, 0);
    }

    private static void InjectMouseButton(string button, bool isDown)
    {
        uint flags = button.ToLowerInvariant() switch
        {
            "left" => isDown ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            "right" => isDown ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            "middle" => isDown ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => 0
        };
        if (flags != 0) SendMouse(flags, 0, 0, 0);
    }

    private static void InjectKey(InputPacket packet)
    {
        bool hasScanCode = packet.ScanCode > 0;
        uint flags = hasScanCode ? KEYEVENTF_SCANCODE : 0;
        if (!packet.IsDown) flags |= KEYEVENTF_KEYUP;
        if (packet.IsExtendedKey) flags |= KEYEVENTF_EXTENDEDKEY;

        INPUT input = new()
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = hasScanCode ? (ushort)0 : (ushort)Math.Clamp(packet.KeyCode, 0, ushort.MaxValue),
                    wScan = (ushort)Math.Clamp(packet.ScanCode, 0, ushort.MaxValue),
                    dwFlags = flags,
                    dwExtraInfo = InjectionMarker
                }
            }
        };
        _ = SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendMouse(uint flags, int dx, int dy, int data)
    {
        INPUT input = new()
        {
            type = INPUT_MOUSE,
            u = new INPUTUNION
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = data,
                    dwFlags = flags,
                    dwExtraInfo = InjectionMarker
                }
            }
        };
        _ = SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint cInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)]
        public MOUSEINPUT mi;

        [FieldOffset(0)]
        public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public int mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
}
