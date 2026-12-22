using System.Runtime.InteropServices;

namespace IPControl.Host;

internal sealed class RawInputMouseSource : IDisposable
{
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _thread;
    private RawInputWindow? _window;
    private bool _disposed;

    public event Action<int, int>? MouseDelta;
    public event Action<string>? RegistrationFailed;

    public RawInputMouseSource()
    {
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "IPControl RawInput",
            Priority = ThreadPriority.Highest
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void ThreadMain()
    {
        using ApplicationContext context = new();
        using RawInputWindow window = new(OnMouseDelta, OnRegistrationFailed, context);
        _window = window;
        _ready.Set();
        Application.Run(context);
    }

    private void OnMouseDelta(int deltaX, int deltaY) => MouseDelta?.Invoke(deltaX, deltaY);

    private void OnRegistrationFailed(string message) => RegistrationFailed?.Invoke(message);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window?.Close();
        if (_thread.IsAlive)
        {
            _thread.Join(TimeSpan.FromSeconds(1));
        }
        _ready.Dispose();
    }

    private sealed class RawInputWindow : NativeWindow, IDisposable
    {
        private const int WmInput = 0x00FF;
        private const int WmClose = 0x0010;
        private const uint RidInput = 0x10000003;
        private const uint RidevInputSink = 0x00000100;
        private const uint RimTypeMouse = 0;

        private readonly Action<int, int> _mouseDelta;
        private readonly Action<string> _registrationFailed;
        private readonly ApplicationContext _context;
        private IntPtr _buffer;
        private int _bufferSize;
        private bool _disposed;

        public RawInputWindow(Action<int, int> mouseDelta, Action<string> registrationFailed, ApplicationContext context)
        {
            _mouseDelta = mouseDelta;
            _registrationFailed = registrationFailed;
            _context = context;
            CreateHandle(new CreateParams { Caption = "IPControl RawInput" });
            RegisterRawMouseInput();
        }

        public void Close()
        {
            if (Handle == IntPtr.Zero) return;
            PostMessage(Handle, WmClose, IntPtr.Zero, IntPtr.Zero);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmInput)
            {
                HandleRawInput(m.LParam);
                return;
            }

            if (m.Msg == WmClose)
            {
                Dispose();
                _context.ExitThread();
                return;
            }

            base.WndProc(ref m);
        }

        private void RegisterRawMouseInput()
        {
            RawInputDevice[] devices = [new() { UsagePage = 0x01, Usage = 0x02, Flags = RidevInputSink, Target = Handle }];
            if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawInputDevice>()))
            {
                _registrationFailed($"RawInput 注册失败：{Marshal.GetLastWin32Error()}。");
            }
        }

        private void HandleRawInput(IntPtr rawInputHandle)
        {
            uint size = (uint)Marshal.SizeOf<RawInput>();
            IntPtr buffer = GetBuffer((int)size);
            uint headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
            if (GetRawInputData(rawInputHandle, RidInput, buffer, ref size, headerSize) != size) return;

            RawInput input = Marshal.PtrToStructure<RawInput>(buffer);
            if (input.Header.Type != RimTypeMouse) return;
            if (input.Mouse.ExtraInformation == unchecked((uint)LocalInputInjector.InjectionMarker.ToInt64())) return;
            if (input.Mouse.LastX == 0 && input.Mouse.LastY == 0) return;
            _mouseDelta(input.Mouse.LastX, input.Mouse.LastY);
        }

        private IntPtr GetBuffer(int requiredSize)
        {
            if (_buffer != IntPtr.Zero && _bufferSize >= requiredSize)
            {
                return _buffer;
            }

            FreeBuffer();
            _buffer = Marshal.AllocHGlobal(requiredSize);
            _bufferSize = requiredSize;
            return _buffer;
        }

        private void FreeBuffer()
        {
            if (_buffer == IntPtr.Zero) return;
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
            _bufferSize = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            FreeBuffer();
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] RawInputDevice[] devices,
            uint deviceCount,
            uint deviceSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputDevice
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputHeader
        {
            public uint Type;
            public uint Size;
            public IntPtr Device;
            public IntPtr WParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawMouse
        {
            public ushort Flags;
            public uint Buttons;
            public uint RawButtons;
            public int LastX;
            public int LastY;
            public uint ExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInput
        {
            public RawInputHeader Header;
            public RawMouse Mouse;
        }
    }
}
