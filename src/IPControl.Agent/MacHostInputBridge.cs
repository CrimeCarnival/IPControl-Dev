using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class MacHostInputBridge : IDisposable
{
    private readonly MacHostService _hostService;
    private readonly MacLayoutService _layout;
    private readonly MacControlLockService _controlLock;
    private readonly AgentRuntimeStatus _status;
    private readonly MacInputSharingSettings _inputSharing;
    private readonly object _sync = new();
    private Process? _helper;
    private StreamWriter? _writer;
    private Timer? _restartTimer;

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
        _restartTimer ??= new Timer(_ =>
        {
            if (!MacAccessibilityPermission.IsTrusted())
            {
                StopHelper("辅助功能未授权，已停用 Mac 控制端输入助手");
                return;
            }

            EnsureStarted();
            ConfigureHelper();
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        if (MacAccessibilityPermission.IsTrusted())
        {
            EnsureStarted();
            ConfigureHelper();
        }
        else
        {
            _status.SetHostMessage("辅助功能未授权，Mac 控制端输入助手未启动");
        }
    }

    private void EnsureStarted()
    {
        if (!OperatingSystem.IsMacOS()) return;
        if (!MacAccessibilityPermission.IsTrusted())
        {
            _status.SetHostMessage("辅助功能未授权，Mac 控制端输入助手未启动");
            return;
        }

        lock (_sync)
        {
            if (_helper is { HasExited: false }) return;
            string helperPath = Path.Combine(AppContext.BaseDirectory, "IPControlHostInputHelper");
            if (!File.Exists(helperPath))
            {
                _status.SetHostMessage("未找到 Mac 控制端输入助手");
                return;
            }

            _helper = Process.Start(new ProcessStartInfo(helperPath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                CreateNoWindow = true
            });
            if (_helper is null) return;
            _helper.EnableRaisingEvents = true;
            _helper.Exited += (_, _) =>
            {
                _status.SetHostMessage("Mac 控制端输入助手已退出，请检查辅助功能和输入监控权限");
            };
            _writer = _helper.StandardInput;
            _helper.OutputDataReceived += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Data))
                {
                    HandleHelperEvent(args.Data);
                }
            };
            _helper.BeginOutputReadLine();
            ConfigureHelper();
            Process startedHelper = _helper;
            _ = Task.Run(async () =>
            {
                await Task.Delay(750).ConfigureAwait(false);
                if (!startedHelper.HasExited)
                {
                    _status.SetHostMessage("Mac 控制端输入助手已就绪");
                }
            });
        }
    }

    private void HandleHelperEvent(string line)
    {
        HostInputEvent? inputEvent;
        try
        {
            inputEvent = JsonSerializer.Deserialize<HostInputEvent>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch
        {
            return;
        }
        if (inputEvent is null) return;

        if (!_hostService.IsConnected)
        {
            SendCommand("leave");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                switch (inputEvent.Kind)
                {
                    case "localActivity":
                        _controlLock.NotifyLocalActivity();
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
                        if (device is null) return;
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
                        if (!_controlLock.CanSendLocalInput)
                        {
                            SendCommand("leave");
                            _status.SetHostMessage($"未获得 {device.Name} 控制权");
                            return;
                        }

                        (int entryX, int entryY) = MapEntryPoint(inputEvent, placement, localBlock!, remoteBlock!);
                        _hostService.SetRemotePointer(entryX, entryY);
                        await _hostService.SendInputAsync(WithControlSession(new InputPacket
                        {
                            Kind = InputPacketKind.MouseMove,
                            IsAbsolute = true,
                            X = entryX,
                            Y = entryY
                        }), CancellationToken.None).ConfigureAwait(false);
                        _status.SetHostMessage($"正在控制 {device.Name}");
                        break;
                    case "mouse":
                        if (!_inputSharing.Snapshot().MouseSharingEnabled) return;
                        if (!_controlLock.CanSendLocalInput) return;
                        (int x, int y, int width, int height) = _hostService.MoveRemotePointer(inputEvent.DeltaX, inputEvent.DeltaY, inputEvent.Y);
                        if (HasReturnedToLocal(inputEvent.Edge, x, y, width, height))
                        {
                            await _hostService.SendInputAsync(WithControlSession(
                                new InputPacket { Kind = InputPacketKind.Release }), CancellationToken.None).ConfigureAwait(false);
                            await _hostService.SendPacketAsync(_controlLock.CreateReleasePacket(), CancellationToken.None).ConfigureAwait(false);
                            SendCommand("leave");
                            _status.SetHostMessage("已返回 Mac");
                            return;
                        }
                        await _hostService.SendPacketAsync(_controlLock.CreateHeartbeatPacket(), CancellationToken.None).ConfigureAwait(false);
                        await _hostService.SendInputAsync(WithControlSession(new InputPacket
                        {
                            Kind = InputPacketKind.MouseMove,
                            DeltaX = inputEvent.DeltaX,
                            DeltaY = inputEvent.DeltaY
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
                SendCommand("leave");
            }
        });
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
            InputPacket? acquire = _controlLock.TryCreateAcquirePacket();
            if (acquire is not null)
            {
                await _hostService.SendPacketAsync(acquire, CancellationToken.None).ConfigureAwait(false);
                for (int attempt = 0; attempt < 70 && !_controlLock.CanSendLocalInput; attempt++)
                {
                    await Task.Delay(10).ConfigureAwait(false);
                }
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
        _status.SetHostMessage($"键盘已发送到 {device?.Name ?? "远端"}：VK={vk} {(inputEvent.IsDown ? "按下" : "抬起")}");
    }

    private void StopHelper(string message)
    {
        lock (_sync)
        {
            StopHelperLocked();
            _status.SetHostMessage(message);
        }
    }

    private void StopHelperLocked()
    {
        try
        {
            _writer?.WriteLine("leave");
            _writer?.Flush();
            Thread.Sleep(80);
        }
        catch
        {
        }

        try { _writer?.Dispose(); } catch { }
        _writer = null;

        if (_helper is { HasExited: false })
        {
            try
            {
                if (!_helper.WaitForExit(250))
                {
                    _helper.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }

        try { _helper?.Dispose(); } catch { }
        _helper = null;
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
            $"sharing {(sharing.MouseSharingEnabled ? 1 : 0)} {(sharing.KeyboardSharingEnabled ? 1 : 0)} {(sharing.KeyboardOnlyEnabled && keyboardTargetActive ? 1 : 0)}"));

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
        ScreenLayoutBlock remote)
    {
        if (placement.Edge is "left" or "right")
        {
            double ratio = Math.Clamp(inputEvent.Y / Math.Max(local.PhysicalHeight, local.Height), 0, 1);
            int y = (int)Math.Clamp(local.Y + ratio * local.Height - remote.Y, 0, Math.Max(remote.Height - 1, 0));
            int x = placement.Edge == "right" ? 1 : Math.Max(remote.Width - 2, 0);
            return (x, y);
        }

        double xRatio = Math.Clamp(inputEvent.X / Math.Max(local.PhysicalWidth, local.Width), 0, 1);
        int xPosition = (int)Math.Clamp(local.X + xRatio * local.Width - remote.X, 0, Math.Max(remote.Width - 1, 0));
        int yPosition = placement.Edge == "bottom" ? 1 : Math.Max(remote.Height - 2, 0);
        return (xPosition, yPosition);
    }

    private static bool HasReturnedToLocal(string edge, int x, int y, int width, int height) => edge switch
    {
        "right" => x < 0,
        "left" => x >= width,
        "top" => y >= height,
        "bottom" => y < 0,
        _ => true
    };

    public void Dispose()
    {
        lock (_sync)
        {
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
        123 or 124 or 125 or 126 or 62 or 61 or 54 or 55 => true,
        _ => false
    };
}
