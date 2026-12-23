using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class MacHostInputBridge : IDisposable
{
    private static readonly JsonSerializerOptions HelperJson = new(JsonSerializerDefaults.Web);
    private readonly MacHostService _hostService;
    private readonly MacLayoutService _layout;
    private readonly MacControlLockService _controlLock;
    private readonly AgentRuntimeStatus _status;
    private readonly MacInputSharingSettings _inputSharing;
    private readonly object _sync = new();
    private Process? _helper;
    private StreamWriter? _writer;
    private Timer? _restartTimer;
    private DateTime _retryAfter;
    private bool _disposed;

    public MacHostInputBridge(MacHostService hostService, MacLayoutService layout, MacControlLockService controlLock, AgentRuntimeStatus status, MacInputSharingSettings inputSharing)
    {
        _hostService = hostService;
        _layout = layout;
        _controlLock = controlLock;
        _status = status;
        _inputSharing = inputSharing;
        _controlLock.RemoteTookOver += HandleRemoteTookOver;
    }

    public void Start()
    {
        if (!OperatingSystem.IsMacOS()) return;
        _restartTimer ??= new Timer(state => _ = RefreshHelperAsync(), null, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    private async Task RefreshHelperAsync()
    {
        lock (_sync)
        {
            if (_disposed) return;
            try
            {
                if (!MacAccessibilityPermission.IsTrusted())
                {
                    StopHelperLocked();
                    _status.SetInputHelper(false, "未获辅助功能授权。若开关已开启，请退出并重新打开当前应用。");
                    return;
                }
                if (_helper is not { HasExited: false })
                {
                    StopHelperLocked();
                    if (DateTime.UtcNow < _retryAfter) return;
                    StartHelper();
                }
                if (_helper is { HasExited: false }) ConfigureHelper();
            }
            catch (Exception error)
            {
                StopHelperLocked();
                _retryAfter = DateTime.UtcNow.AddSeconds(10);
                _status.SetInputHelper(false, $"输入助手启动失败：{error.Message}");
                return;
            }
        }
        if (!_hostService.IsConnected)
        {
            _controlLock.TryReleaseLocal();
            return;
        }
        if (_controlLock.CreateHeartbeatPacket() is { } heartbeat)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _hostService.SendPacketAsync(heartbeat, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _controlLock.TryReleaseLocal(heartbeat.ControlSessionId);
                _status.SetHostMessage($"控制心跳发送失败：{error.Message}");
                SendCommand("leave");
            }
        }
    }

    private void StartHelper()
    {
        string helperPath = Path.Combine(AppContext.BaseDirectory, "IPControlHostInputHelper");
        if (!File.Exists(helperPath))
        {
            _status.SetInputHelper(false, "未找到输入助手，请从完整的应用包启动。");
            return;
        }

        _status.SetInputHelper(false, "正在启动输入助手…");
        var helper = Process.Start(new ProcessStartInfo(helperPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("无法创建输入助手进程");
        _helper = helper;
        _writer = helper.StandardInput;
        helper.Exited += (_, _) =>
        {
            lock (_sync)
            {
                if (_helper != helper) return;
                _ = ReleaseLocalAsync();
                _retryAfter = DateTime.UtcNow.AddSeconds(10);
                _status.SetInputHelper(false, "输入助手已退出，请核对辅助功能和输入监控权限。");
            }
        };
        helper.EnableRaisingEvents = true;
        _ = ReadHelperEventsAsync(helper);
    }

    private async Task ReadHelperEventsAsync(Process helper)
    {
        try
        {
            StreamReader output = helper.StandardOutput;
            while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (_helper != helper) return;
                if (line is "ready" or "mouse-only")
                {
                    lock (_sync)
                    {
                        if (_helper != helper || helper.HasExited) return;
                        _status.SetInputHelper(line == "ready", line == "ready" ? "键鼠已就绪" :
                            "仅鼠标可用：请在系统设置 → 隐私与安全性 → 输入监控中开启 IPControl Agent 并重新启动。");
                    }
                    continue;
                }
                await HandleHelperEventAsync(line).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            lock (_sync)
            {
                if (_helper != helper) return;
                StopHelperLocked();
                _status.SetInputHelper(false, $"输入助手读取失败：{error.Message}");
            }
        }
    }

    private async Task HandleHelperEventAsync(string line)
    {
        HostInputEvent? inputEvent;
        try
        {
            inputEvent = JsonSerializer.Deserialize<HostInputEvent>(line, HelperJson);
        }
        catch (JsonException)
        {
            return;
        }
        if (inputEvent is null) return;

        if (!_hostService.IsConnected)
        {
            SendCommand("leave");
            return;
        }

        try
        {
            switch (inputEvent.Kind)
            {
                case "localActivity":
                    _controlLock.NotifyLocalActivity();
                    break;
                case "cancel":
                    await ReleaseLocalAsync().ConfigureAwait(false);
                    break;
                case "enter":
                    if (!_inputSharing.Snapshot().MouseSharingEnabled)
                    {
                        SendCommand("leave");
                        return;
                    }
                    InputPacket? takeover = _controlLock.TakeOverForLocalControl();
                    if (takeover is not null)
                    {
                        await _hostService.SendPacketAsync(takeover, CancellationToken.None).ConfigureAwait(false);
                    }

                    HostDeviceState? device = _hostService.ConnectedDevice;
                    if (device is null)
                    {
                        SendCommand("leave");
                        return;
                    }
                    ScreenLayoutBlock? localBlock = _layout.GetScreen(_layout.DeviceId);
                    ScreenLayoutBlock? remoteBlock = _layout.GetScreen(device.DeviceId);
                    EdgePlacement? placement = GetEdgePlacement(localBlock, remoteBlock);
                    if (placement is null || !string.Equals(placement.Edge, inputEvent.Edge, StringComparison.OrdinalIgnoreCase))
                    {
                        SendCommand("leave");
                        _status.SetHostMessage($"画布中 {device.Name} 未与当前边缘相邻，已阻止跨屏");
                        return;
                    }

                    InputPacket? acquire = _controlLock.TryCreateAcquirePacket();
                    if (acquire is null)
                    {
                        SendCommand("leave");
                        return;
                    }

                    await _hostService.SendPacketAsync(acquire, CancellationToken.None).ConfigureAwait(false);
                    for (int attempt = 0; attempt < 70 && !_controlLock.CanSendLocalInput; attempt++)
                    {
                        await Task.Delay(10).ConfigureAwait(false);
                    }
                    if (!_controlLock.CanSendLocalInput || _controlLock.CurrentControlSessionId != acquire.ControlSessionId)
                    {
                        await ReleaseLocalAsync(acquire.ControlSessionId).ConfigureAwait(false);
                        _status.SetHostMessage($"未获得 {device.Name} 控制权");
                        return;
                    }

                    (int entryX, int entryY) = MapEntryPoint(inputEvent, placement, localBlock!, remoteBlock!, device);
                    _hostService.SetRemotePointer(entryX, entryY);
                    await _hostService.SendInputAsync(WithControlSession(new InputPacket
                    {
                        Kind = InputPacketKind.MouseMove,
                        IsAbsolute = true,
                        X = entryX,
                        Y = entryY
                    }), CancellationToken.None).ConfigureAwait(false);
                    SendCommand("capture");
                    _status.SetHostMessage($"正在控制 {device.Name}");
                    break;
                case "mouse":
                    if (!_inputSharing.Snapshot().MouseSharingEnabled) return;
                    if (!_controlLock.CanSendLocalInput) return;
                    var motion = _hostService.MoveRemotePointer(inputEvent.DeltaX, inputEvent.DeltaY, inputEvent.Edge);
                    if (motion.Returned)
                    {
                        await ReleaseLocalAsync().ConfigureAwait(false);
                        _status.SetHostMessage("已返回 Mac");
                        return;
                    }
                    await _hostService.SendInputAsync(WithControlSession(new InputPacket
                    {
                        Kind = InputPacketKind.MouseMove,
                        IsAbsolute = true,
                        X = motion.X,
                        Y = motion.Y
                    }), CancellationToken.None).ConfigureAwait(false);
                    break;
                case "button":
                    if (!_inputSharing.Snapshot().MouseSharingEnabled) return;
                    if (!_controlLock.CanSendLocalInput) return;
                    await _hostService.SendInputAsync(WithControlSession(new InputPacket
                    {
                        Kind = InputPacketKind.MouseButton,
                        Button = inputEvent.Button,
                        IsDown = inputEvent.IsDown
                    }), CancellationToken.None).ConfigureAwait(false);
                    break;
                case "wheel":
                    if (!_inputSharing.Snapshot().MouseSharingEnabled) return;
                    if (!_controlLock.CanSendLocalInput) return;
                    await _hostService.SendInputAsync(WithControlSession(new InputPacket
                    {
                        Kind = InputPacketKind.MouseWheel,
                        WheelDelta = inputEvent.WheelDelta
                    }), CancellationToken.None).ConfigureAwait(false);
                    break;
                case "key":
                    await SendKeyAsync(inputEvent).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            _status.SetHostMessage($"控制远端失败：{ex.Message}");
            await ReleaseLocalAsync().ConfigureAwait(false);
        }
    }

    private async Task ReleaseLocalAsync(string? expectedSession = null)
    {
        InputPacket? release = _controlLock.TryReleaseLocal(expectedSession);
        SendCommand("leave");
        if (release is null || !_hostService.IsConnected) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _hostService.SendInputAsync(release with { Kind = InputPacketKind.Release }, timeout.Token).ConfigureAwait(false);
            await _hostService.SendPacketAsync(release, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _status.SetHostMessage($"控制权已在本机释放：{error.Message}");
        }
    }

    private void SendCommand(string command)
    {
        lock (_sync)
        {
            try
            {
                _writer?.WriteLine(command);
                _writer?.Flush();
            }
            catch
            {
            }
        }
    }

    private void HandleRemoteTookOver()
    {
        SendCommand("leave");
    }

    private async Task SendKeyAsync(HostInputEvent inputEvent)
    {
        HostDeviceState? device = _hostService.ConnectedDevice;
        if (!_inputSharing.CanSendKeyboardTo(device)) return;

        if (!_controlLock.CanSendLocalInput)
        {
            if (!_inputSharing.Snapshot().KeyboardOnlyEnabled) return;
            InputPacket? acquire = _controlLock.TryCreateAcquirePacket();
            if (acquire is not null)
            {
                await _hostService.SendPacketAsync(acquire, CancellationToken.None).ConfigureAwait(false);
                for (int attempt = 0; attempt < 70 && !_controlLock.CanSendLocalInput; attempt++)
                {
                    await Task.Delay(10).ConfigureAwait(false);
                }
                if (!_controlLock.CanSendLocalInput)
                    await ReleaseLocalAsync(acquire.ControlSessionId).ConfigureAwait(false);
            }
        }

        if (!_controlLock.CanSendLocalInput) return;

        int vk = MacKeyCodeMapper.ToWindowsVk(inputEvent.KeyCode);
        if (vk == 0) return;
        await _hostService.SendInputAsync(WithControlSession(new InputPacket
        {
            Kind = InputPacketKind.Key,
            KeyCode = vk,
            ScanCode = MacKeyCodeMapper.ToWindowsScanCode(inputEvent.KeyCode),
            IsExtendedKey = MacKeyCodeMapper.IsWindowsExtendedKey(inputEvent.KeyCode),
            IsDown = inputEvent.IsDown
        }), CancellationToken.None).ConfigureAwait(false);
    }

    private void StopHelperLocked()
    {
        if (_helper is null) return;
        var helper = _helper;
        _ = ReleaseLocalAsync();
        _helper = null;
        try
        {
            _writer?.Dispose();
        }
        catch
        {
        }

        _writer = null;

        if (!helper.HasExited)
        {
            try
            {
                if (!helper.WaitForExit(250))
                {
                    helper.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }

        helper.Dispose();
    }

    private InputPacket WithControlSession(InputPacket packet)
    {
        string sessionId = _controlLock.CurrentControlSessionId;
        return packet with
        {
            DeviceId = _layout.DeviceId,
            ControlToken = sessionId,
            ControlSessionId = sessionId
        };
    }

    private void ConfigureHelper()
    {
        InputSharingSnapshot sharing = _inputSharing.Snapshot();
        HostDeviceState? device = _hostService.ConnectedDevice;
        bool keyboardTargetActive = _hostService.IsConnected && _inputSharing.CanSendKeyboardTo(device);
        SendCommand(string.Create(
            CultureInfo.InvariantCulture,
            $"sharing {(sharing.MouseSharingEnabled ? 1 : 0)} {(keyboardTargetActive ? 1 : 0)} {(sharing.KeyboardOnlyEnabled && keyboardTargetActive ? 1 : 0)}"));

        ScreenLayoutBlock? localBlock = _layout.GetScreen(_layout.DeviceId);
        ScreenLayoutBlock? remoteBlock = device is null ? null : _layout.GetScreen(device.DeviceId);
        EdgePlacement? placement = GetEdgePlacement(localBlock, remoteBlock);
        if (placement is null || !_hostService.IsConnected || !sharing.MouseSharingEnabled)
        {
            SendCommand("configure none 0 0");
            return;
        }

        SendCommand(string.Create(
            CultureInfo.InvariantCulture,
            $"configure {placement.Edge} {placement.MinProgress:0.######} {placement.MaxProgress:0.######}"));
    }

    private static EdgePlacement? GetEdgePlacement(ScreenLayoutBlock? local, ScreenLayoutBlock? remote)
    {
        if (local is null || remote is null || local.Width <= 0 || local.Height <= 0)
        {
            return null;
        }

        const int tolerance = 32;
        int overlapYStart = Math.Max(local.Y, remote.Y);
        int overlapYEnd = Math.Min(local.Y + local.Height, remote.Y + remote.Height);
        if (overlapYEnd > overlapYStart)
        {
            double min = (overlapYStart - local.Y) / (double)local.Height;
            double max = (overlapYEnd - local.Y) / (double)local.Height;
            if (Math.Abs(remote.X - (local.X + local.Width)) <= tolerance)
                return new EdgePlacement("right", min, max);
            if (Math.Abs(local.X - (remote.X + remote.Width)) <= tolerance)
                return new EdgePlacement("left", min, max);
        }

        int overlapXStart = Math.Max(local.X, remote.X);
        int overlapXEnd = Math.Min(local.X + local.Width, remote.X + remote.Width);
        if (overlapXEnd > overlapXStart)
        {
            double min = (overlapXStart - local.X) / (double)local.Width;
            double max = (overlapXEnd - local.X) / (double)local.Width;
            if (Math.Abs(local.Y - (remote.Y + remote.Height)) <= tolerance)
                return new EdgePlacement("top", min, max);
            if (Math.Abs(remote.Y - (local.Y + local.Height)) <= tolerance)
                return new EdgePlacement("bottom", min, max);
        }

        return null;
    }

    private static (int X, int Y) MapEntryPoint(
        HostInputEvent inputEvent,
        EdgePlacement placement,
        ScreenLayoutBlock local,
        ScreenLayoutBlock remote,
        HostDeviceState device)
    {
        int width = Math.Max(device.Width, 1);
        int height = Math.Max(device.Height, 1);
        if (placement.Edge is "left" or "right")
        {
            double ratio = inputEvent.Y / (local.PhysicalHeight > 0 ? local.PhysicalHeight : local.Height);
            double offset = local.Y + ratio * local.Height - remote.Y;
            int entryY = (int)Math.Clamp(offset * height / Math.Max(1, remote.Height), 0, height - 1);
            int inset = Math.Min(8, width / 2);
            return (placement.Edge == "right" ? inset : width - 1 - inset, entryY);
        }

        double horizontalRatio = inputEvent.X / (local.PhysicalWidth > 0 ? local.PhysicalWidth : local.Width);
        double horizontalOffset = local.X + horizontalRatio * local.Width - remote.X;
        int entryX = (int)Math.Clamp(horizontalOffset * width / Math.Max(1, remote.Width), 0, width - 1);
        int verticalInset = Math.Min(8, height / 2);
        return (entryX, placement.Edge == "bottom" ? verticalInset : height - 1 - verticalInset);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            StopHelperLocked();
            try { _restartTimer?.Dispose(); } catch { }
            _controlLock.RemoteTookOver -= HandleRemoteTookOver;
        }
    }

    private sealed record HostInputEvent(
        string Kind,
        string Edge,
        double X,
        double Y,
        int DeltaX,
        int DeltaY,
        string Button,
        bool IsDown,
        int KeyCode,
        int WheelDelta);

    private sealed record EdgePlacement(string Edge, double MinProgress, double MaxProgress);
}

internal static class MacKeyCodeMapper
{
    public static int ToWindowsVk(int macKeyCode) => macKeyCode switch
    {
        0 => 0x41, 11 => 0x42, 8 => 0x43, 2 => 0x44, 14 => 0x45, 3 => 0x46, 5 => 0x47, 4 => 0x48,
        34 => 0x49, 38 => 0x4A, 40 => 0x4B, 37 => 0x4C, 46 => 0x4D, 45 => 0x4E, 31 => 0x4F, 35 => 0x50,
        12 => 0x51, 15 => 0x52, 1 => 0x53, 17 => 0x54, 32 => 0x55, 9 => 0x56, 13 => 0x57, 7 => 0x58,
        16 => 0x59, 6 => 0x5A,
        29 => 0x30, 18 => 0x31, 19 => 0x32, 20 => 0x33, 21 => 0x34, 23 => 0x35, 22 => 0x36, 26 => 0x37, 28 => 0x38, 25 => 0x39,
        50 => 0xC0, 27 => 0xBD, 24 or 81 => 0xBB, 33 => 0xDB, 30 => 0xDD, 42 => 0xDC,
        41 => 0xBA, 39 => 0xDE, 43 => 0xBC, 47 => 0xBE, 44 => 0xBF, 10 => 0xE2,
        36 => 0x0D, 48 => 0x09, 49 => 0x20, 51 => 0x08, 53 => 0x1B, 57 => 0x14,
        123 => 0x25, 124 => 0x27, 125 => 0x28, 126 => 0x26,
        122 => 0x70, 120 => 0x71, 99 => 0x72, 118 => 0x73, 96 => 0x74, 97 => 0x75, 98 => 0x76, 100 => 0x77, 101 => 0x78, 109 => 0x79, 103 => 0x7A, 111 => 0x7B,
        82 => 0x60, 83 => 0x61, 84 => 0x62, 85 => 0x63, 86 => 0x64, 87 => 0x65, 88 => 0x66, 89 => 0x67, 91 => 0x68, 92 => 0x69,
        65 => 0x6E, 67 => 0x6A, 69 => 0x6B, 75 => 0x6F, 78 => 0x6D,
        56 => 0xA0, 60 => 0xA1,
        59 => 0xA2, 62 => 0xA3,
        58 => 0xA4, 61 => 0xA5,
        55 => 0x5B, 54 => 0x5C,
        _ => 0
    };

    public static int ToWindowsScanCode(int macKeyCode) => macKeyCode switch
    {
        0 => 0x1E, 11 => 0x30, 8 => 0x2E, 2 => 0x20, 14 => 0x12, 3 => 0x21, 5 => 0x22, 4 => 0x23,
        34 => 0x17, 38 => 0x24, 40 => 0x25, 37 => 0x26, 46 => 0x32, 45 => 0x31, 31 => 0x18, 35 => 0x19,
        12 => 0x10, 15 => 0x13, 1 => 0x1F, 17 => 0x14, 32 => 0x16, 9 => 0x2F, 13 => 0x11, 7 => 0x2D,
        16 => 0x15, 6 => 0x2C,
        29 => 0x0B, 18 => 0x02, 19 => 0x03, 20 => 0x04, 21 => 0x05, 23 => 0x06, 22 => 0x07, 26 => 0x08, 28 => 0x09, 25 => 0x0A,
        50 => 0x29, 27 => 0x0C, 24 or 81 => 0x0D, 33 => 0x1A, 30 => 0x1B, 42 => 0x2B,
        41 => 0x27, 39 => 0x28, 43 => 0x33, 47 => 0x34, 44 => 0x35, 10 => 0x56,
        36 => 0x1C, 48 => 0x0F, 49 => 0x39, 51 => 0x0E, 53 => 0x01, 57 => 0x3A,
        123 => 0x4B, 124 => 0x4D, 125 => 0x50, 126 => 0x48,
        122 => 0x3B, 120 => 0x3C, 99 => 0x3D, 118 => 0x3E, 96 => 0x3F, 97 => 0x40, 98 => 0x41, 100 => 0x42, 101 => 0x43, 109 => 0x44, 103 => 0x57, 111 => 0x58,
        82 => 0x52, 83 => 0x4F, 84 => 0x50, 85 => 0x51, 86 => 0x4B, 87 => 0x4C, 88 => 0x4D, 89 => 0x47, 91 => 0x48, 92 => 0x49,
        65 => 0x53, 67 => 0x37, 69 => 0x4E, 75 => 0x35, 78 => 0x4A,
        56 => 0x2A, 60 => 0x36,
        59 or 62 => 0x1D,
        58 or 61 => 0x38,
        55 => 0x5B, 54 => 0x5C,
        _ => 0
    };

    public static bool IsWindowsExtendedKey(int macKeyCode) => macKeyCode switch
    {
        123 or 124 or 125 or 126 or 75 or 62 or 61 or 54 or 55 => true,
        _ => false
    };
}
