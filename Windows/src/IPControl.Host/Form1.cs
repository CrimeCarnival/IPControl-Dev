namespace IPControl.Host;

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using IPControl.Shared;

public partial class Form1 : Form
{
    private readonly List<ScreenNode> _nodes = [];
    private readonly ConcurrentDictionary<string, RemoteDeviceSession> _sessions = [];
    private readonly List<ScreenNode> _deletedNodes = [];
    private readonly LayoutCanvas _canvas;
    private readonly HostSettings _settings = HostSettingsStore.Load();
    private readonly Label _status = new();
    private string _lastError = "";
    private string _fileStatus = "等待传输";
    private string _clipboardStatus = "";
    private string? _saveError;
    private bool _scanning;
    private int _interactionDepth;
    private readonly InputHook _hook;
    private readonly RawInputMouseSource _rawMouseSource;
    private readonly FileTransferService _fileTransferService = new();
    private readonly FileDragBridge _fileDragBridge = new();
    private readonly object _inputStateLock = new();
    private readonly NotifyIcon _trayIcon;
    private readonly Icon _appIcon;
    private readonly Icon _traySmallIcon;
    private WinAgentServer? _agentServer;
    private ScreenNode? _activeRemote;
    private ScreenNode? _activeLocal;
    private Edge? _returnEdge;
    private Point _remoteCursor;
    private bool _suspendRemoteCapture;
    private bool _allowExit;
    private bool _isRestoringFromTray;
    private string _deviceId = "";
    private long _layoutVersion = 1;
    private string _layoutUpdatedAt = "";
    private ControlMode _controlMode = ControlMode.Idle;
    private string? _localControlSessionId;
    private PendingControlRequest? _pendingControlRequest;
    private string? _remoteControllerSessionId;
    private RemoteDeviceSession? _remoteControllerSession;
    private DateTime _lastControlHeartbeatUtc = DateTime.UtcNow;
    private DateTime _localTakeoverUntilUtc = DateTime.MinValue;
    private readonly HashSet<string> _remoteDownMouseButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<RemoteKeyState> _remoteDownKeys = [];
    private uint _clipboardSequence;
    private bool _applyingRemoteClipboard;
    private PendingLocalFileClipboard? _localFileClipboard;
    private readonly ConcurrentDictionary<string, RemoteDeviceSession> _pendingClipboardTransfers = [];
    private readonly ConcurrentDictionary<string, RemoteDeviceSession> _incomingFilePoolSessions = [];
    private readonly ConcurrentDictionary<string, OutgoingFileTransfer> _outgoingFileTransfers = [];
    private readonly Dictionary<string, ReceivedFilePoolWindow> _incomingFilePoolWindows = [];
    private System.Windows.Forms.Timer? _clipboardTimer;
    private System.Windows.Forms.Timer? _controlHeartbeatTimer;

    private const int EdgeTriggerPixels = 6;
    private const int LayoutSnapTolerance = 120;

    public Form1()
    {
        InitializeComponent();
        Text = "IPControl";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        Font = AppTheme.Body;
        ClientSize = new Size(Px(1136), Px(712));
        MinimumSize = new Size(Px(620), Px(460));
        Size = new Size(Math.Min(Width, Screen.PrimaryScreen!.WorkingArea.Width), Math.Min(Height, Screen.PrimaryScreen.WorkingArea.Height));
        _appIcon = CreateAppIcon();
        _traySmallIcon = CreateTraySmallIcon();
        Icon = _appIcon;

        LoadLayout();
        _canvas = new LayoutCanvas(_nodes) { IsConnected = node => GetActiveSession(node) is not null };
        _canvas.SelectionChanged += (_, _) => { UpdateDashboard(); UpdateStatus(); };
        _canvas.NodeChanged += OnCanvasNodeChanged;
        _canvas.NodeDeleted += OnCanvasNodeDeleted;
        _canvas.FileDropRequested += OnCanvasFileDropRequested;
        _canvas.RightClickMissed += (_, _) => UpdateStatus("请右键点击屏幕块设置分辨率或备注名称。");
        _canvas.LocalInteractionStarted += (_, _) => BeginLocalInteraction();
        _canvas.LocalInteractionEnded += (_, _) => EndLocalInteraction();
        BuildDashboard();
        _canvas.SelectedNode = _nodes.FirstOrDefault(node => !node.IsLocal) ?? _nodes.First();
        SaveHostState();

        _hook = new InputHook();
        _hook.MouseMoved += HandleMouseMoved;
        _hook.MouseButton += HandleMouseButton;
        _hook.MouseWheel += HandleMouseWheel;
        _hook.KeyChanged += HandleKeyChanged;
        _hook.Start();

        _rawMouseSource = new RawInputMouseSource();
        _rawMouseSource.MouseDelta += HandleRawMouseDelta;
        _rawMouseSource.RegistrationFailed += UpdateStatusSafe;
        _fileTransferService.StatusChanged += SetFileStatus;
        _fileTransferService.TransferFailed += OnTransferFailed;
        _fileTransferService.TransferCompleted += OnFileTransferCompleted;
        _fileDragBridge.Dropped += OnFileBridgeDropped;

        _clipboardTimer = new System.Windows.Forms.Timer { Interval = 260 };
        _clipboardTimer.Tick += CheckClipboard;
        _clipboardSequence = GetClipboardSequenceNumber();
        _controlHeartbeatTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        _controlHeartbeatTimer.Tick += CheckControlHeartbeat;
        _acquireTimeout.Tick += (_, _) =>
        {
            _acquireTimeout.Stop();
            if (_pendingControlRequest is not { } pending) return;
            HostLogger.Warn($"ControlAcquire timeout: session={ShortId(pending.ControlSessionId)}, inbound={pending.Session.IsInbound}.");
            if (CanUseLegacyInput(pending) && Current(pending.Session) && !_suspendRemoteCapture)
            {
                pending.Session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.ControlRelease }, pending.Session));
                ActivateControl(pending with { ControlSessionId = "" });
                return;
            }
            _keyboardPaused |= pending.KeyboardOnly;
            ReleaseRemote();
            ReportError("对端未确认控制请求，输入已保留在本机。");
        };

        _trayIcon = CreateTrayIcon();
        Shown += (_, _) =>
        {
            StartAgentServer();
            _clipboardTimer.Start();
            _controlHeartbeatTimer.Start();
            UpdateDashboard();
        };
        Resize += (_, _) =>
        {
            if (!_isRestoringFromTray && WindowState == FormWindowState.Minimized)
            {
                HideToTray();
            }
        };
        FormClosing += OnFormClosing;

        HostLogger.Info("Host started.");
        UpdateStatus();
    }

    private void StartAgentServer()
    {
        try
        {
            _agentServer = new WinAgentServer(
                _settings.ListenPort,
                _settings.UseTls,
                _settings.MouseHz,
                _settings.UseBinaryInput,
                CreateInboundNode,
                CreateHelloPacket,
                RegisterInboundSession,
                UpdateStatusSafe);
            _agentServer.Start();
        }
        catch (Exception ex)
        {
            HostLogger.Warn($"Win Agent server disabled: {ex.Message}");
            _agentServer = null;
            ReportError($"接收端监听失败，{ex.Message}");
        }
    }

    private async Task RunUiTaskAsync(Func<Task> action, string errorPrefix)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            HostLogger.Error(errorPrefix, ex);
            ReportError($"{errorPrefix}，{ex.Message}");
        }
    }

    private void OnSessionClipboardPacketReceived(RemoteDeviceSession session, InputPacket packet)
    {
        if (!Current(session) || !MatchesPeer(session, packet) ||
            !string.IsNullOrWhiteSpace(packet.TargetDeviceId) && !SameId(packet.TargetDeviceId, _deviceId)) return;
        if (packet.ClipboardKind == "files" && !string.IsNullOrWhiteSpace(packet.TransferId))
        {
            if (!_settings.SyncClipboard || _canceledReceives.ContainsKey((session, packet.TransferId)))
            {
                _canceledReceives[(session, packet.TransferId)] = Environment.TickCount64;
                session.Enqueue(new InputPacket { Kind = InputPacketKind.FileTransferCancel, TransferId = packet.TransferId });
                return;
            }
            if (_incomingFilePoolSessions.GetOrAdd(packet.TransferId, session) != session) return;
            _pendingClipboardTransfers[packet.TransferId] = session;
            _receiveActivity[packet.TransferId] = Environment.TickCount64;
            SetFileStatus($"接收文件剪贴板  {packet.FileCount} 个项目");
            return;
        }
        if (InvokeRequired) { BeginInvoke(() => OnSessionClipboardPacketReceived(session, packet)); return; }
        if (!_settings.SyncClipboard) return;

        try
        {
            if (packet.ClipboardKind == "text" || !string.IsNullOrEmpty(packet.ClipboardText) ||
                !string.IsNullOrEmpty(packet.ClipboardTextBase64))
            {
                string text = DecodeClipboardText(packet, out string encoding);
                if (string.IsNullOrEmpty(text) || text.Contains('\0')) return;
                ClipboardTextStats receivedStats = ClipboardTextStats.From(text);
                HostLogger.Info($"Remote text clipboard received: remote={session.Node.Name}, encoding={encoding}, stats={receivedStats}, base64={packet.ClipboardTextBase64?.Length ?? 0}, plain={packet.ClipboardText?.Length ?? 0}, owner={GetClipboardOwnerDescription()}.");
                _localFileClipboard = null;
                _applyingRemoteClipboard = true;
                Clipboard.SetText(text, TextDataFormat.UnicodeText);
                _clipboardSequence = GetClipboardSequenceNumber();
                _clipboardStatus = "已接收文本";
                UpdateStatus($"已同步来自 {session.Node.Name} 的文本剪贴板。");
                BeginVerifyRemoteClipboardWrite(session.Node.Name, text, receivedStats);
            }
        }
        catch (Exception ex)
        {
            HostLogger.Warn($"Remote clipboard apply skipped: {ex.GetType().Name}.");
            ReportError("无法写入剪贴板，请检查剪贴板占用与对端编码。");
        }
        finally
        {
            _applyingRemoteClipboard = false;
        }
    }

    private void BeginLocalInteraction()
    {
        if (_interactionDepth++ > 0) return;
        _suspendRemoteCapture = true;
        _localPress = null;
        _fileDragBridge.TrackDrag(this, false);
        ReleaseRemote();
    }

    private void EndLocalInteraction()
    {
        _interactionDepth = Math.Max(0, _interactionDepth - 1);
        _suspendRemoteCapture = _interactionDepth > 0;
    }

    private void BeginVerifyRemoteClipboardWrite(string remoteName, string expectedText, ClipboardTextStats expectedStats)
    {
        _ = VerifyLaterAsync();

        async Task VerifyLaterAsync()
        {
            await Task.Delay(350);
            if (IsDisposed || _allowExit || !_settings.SyncClipboard) return;
            VerifyRemoteClipboardWrite(remoteName, expectedText, expectedStats, "350ms");
            await Task.Delay(900);
            if (!IsDisposed && !_allowExit && _settings.SyncClipboard)
                VerifyRemoteClipboardWrite(remoteName, expectedText, expectedStats, "1250ms");
        }
    }

    private void VerifyRemoteClipboardWrite(string remoteName, string expectedText, ClipboardTextStats expectedStats, string delayLabel)
    {
        if (IsDisposed) return;
        try
        {
            if (!Clipboard.ContainsText(TextDataFormat.UnicodeText))
            {
                HostLogger.Warn($"Remote text clipboard verify failed: remote={remoteName}, delay={delayLabel}, reason=no-unicode-text, expected={expectedStats}, owner={GetClipboardOwnerDescription()}.");
                return;
            }

            string actualText = Clipboard.GetText(TextDataFormat.UnicodeText);
            ClipboardTextStats actualStats = ClipboardTextStats.From(actualText);
            bool same = string.Equals(actualText, expectedText, StringComparison.Ordinal);
            HostLogger.Info($"Remote text clipboard verify: remote={remoteName}, delay={delayLabel}, same={same}, expected={expectedStats}, actual={actualStats}, owner={GetClipboardOwnerDescription()}.");
        }
        catch (Exception ex)
        {
            HostLogger.Warn($"Remote text clipboard verify skipped: remote={remoteName}, delay={delayLabel}, error={ex.Message}, owner={GetClipboardOwnerDescription()}.");
        }
    }

    private void CheckClipboard(object? sender, EventArgs e)
    {
        if (!_settings.SyncClipboard || _applyingRemoteClipboard) return;
        uint sequence = GetClipboardSequenceNumber();
        if (_clipboardSequence == sequence) return;
        _localFileClipboard = null;
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                string[] paths = Clipboard.GetFileDropList().Cast<string>().ToArray();
                if (GetClipboardSequenceNumber() != sequence) return;
                if (paths.Length > 0)
                {
                    _localFileClipboard = new PendingLocalFileClipboard(sequence, paths);
                    _clipboardStatus = $"已复制 {paths.Length} 个项目，等待粘贴";
                    UpdateStatus(_clipboardStatus);
                }
            }
            else if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
            {
                string text = Clipboard.GetText(TextDataFormat.UnicodeText);
                if (GetClipboardSequenceNumber() != sequence || text.Length == 0) return;
                _ = SendTextClipboardAsync(text);
            }
            _clipboardSequence = sequence;
        }
        catch (ExternalException) { }
        catch (Exception failure) { HostLogger.Warn($"Clipboard unavailable: {failure.GetType().Name}."); }
    }

    private async Task SendTextClipboardAsync(string text)
    {
        RemoteDeviceSession[] sessions = _sessions.Values.Where(session => session.State == SessionState.Active).ToArray();
        if (sessions.Length == 0) return;
        _clipboardStatus = "已复制文本";
        string textBase64 = EncodeClipboardText(text);
        foreach (RemoteDeviceSession session in sessions)
        {
            try
            {
                await session.EnqueueReliableControlAsync(new InputPacket
                {
                    Kind = InputPacketKind.Clipboard,
                    DeviceId = _deviceId,
                    TargetDeviceId = PeerId(session),
                    ClipboardKind = "text",
                    ClipboardText = text,
                    ClipboardTextBase64 = textBase64
                }).ConfigureAwait(false);
                HostLogger.Info($"Text clipboard queued: remote={session.Node.Name}, chars={text.Length}, base64={textBase64.Length}, caps={string.Join(',', session.RemoteCapabilities)}.");
            }
            catch (Exception ex)
            {
                HostLogger.Warn($"Text clipboard queue failed: remote={session.Node.Name}, error={ex.Message}");
            }
        }
    }

    private static string EncodeClipboardText(string text) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));

    private static string DecodeClipboardText(InputPacket packet, out string encoding)
    {
        if (!string.IsNullOrWhiteSpace(packet.ClipboardTextBase64))
        {
            foreach (string candidate in EnumerateBase64Candidates(packet.ClipboardTextBase64))
            {
                try
                {
                    string text = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(candidate));
                    encoding = "utf-8-base64";
                    return text;
                }
                catch (Exception error) when (error is FormatException or DecoderFallbackException) { }
            }
            throw new InvalidDataException("Invalid UTF-8 clipboard payload.");
        }

        encoding = string.IsNullOrEmpty(packet.ClipboardText) ? "empty" : "plain";
        return packet.ClipboardText ?? "";
    }

    private static IEnumerable<string> EnumerateBase64Candidates(string value)
    {
        string compact = value.Any(char.IsWhiteSpace) ? new(value.Where(ch => !char.IsWhiteSpace(ch)).ToArray()) : value;
        if (compact.Length == 0) yield break;

        yield return compact;

        string urlSafe = compact.Replace('-', '+').Replace('_', '/');
        int padding = urlSafe.Length % 4;
        if (padding != 0)
        {
            urlSafe = urlSafe.PadRight(urlSafe.Length + 4 - padding, '=');
        }

        if (!string.Equals(urlSafe, compact, StringComparison.Ordinal))
        {
            yield return urlSafe;
        }
    }

    private static string GetClipboardOwnerDescription()
    {
        try
        {
            IntPtr owner = GetClipboardOwner();
            if (owner == IntPtr.Zero) return "none";
            _ = GetWindowThreadProcessId(owner, out uint processId);
            if (processId == 0) return $"hwnd=0x{owner.ToInt64():x},pid=0";

            try
            {
                using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById((int)processId);
                return $"hwnd=0x{owner.ToInt64():x},pid={processId},process={process.ProcessName}";
            }
            catch
            {
                return $"hwnd=0x{owner.ToInt64():x},pid={processId}";
            }
        }
        catch
        {
            return "unknown";
        }
    }

    private NotifyIcon CreateTrayIcon()
    {
        ContextMenuStrip menu = new();
        ToolStripMenuItem show = new("显示窗口");
        show.Click += (_, _) => RestoreFromTray();
        ToolStripMenuItem release = new("释放控制");
        release.Click += (_, _) => ReleaseControl();
        ToolStripMenuItem cancelTransfer = new("取消文件传输");
        cancelTransfer.Click += (_, _) => CancelTransfers();
        ToolStripMenuItem sendFiles = new("发送文件…");
        ToolStripMenuItem sendFolder = new("发送文件夹…");
        sendFiles.Click += (_, _) => ChooseFiles(false);
        sendFolder.Click += (_, _) => ChooseFiles(true);
        menu.Opening += (_, _) =>
        {
            release.Enabled = _controlMode != ControlMode.Idle || _pendingControlRequest != null || _keyboardPaused;
            release.Text = _keyboardPaused && _settings.KeyboardOnlyEnabled ? "恢复键盘" : "释放控制";
            sendFiles.Enabled = sendFolder.Enabled = SelectedSession() is not null;
            cancelTransfer.Enabled = HasTransfers;
        };
        ToolStripMenuItem exit = new("退出");
        exit.Click += (_, _) => ExitApplication();
        menu.Items.Add(show);
        menu.Items.Add(release);
        menu.Items.Add(sendFiles);
        menu.Items.Add(sendFolder);
        menu.Items.Add(cancelTransfer);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exit);

        NotifyIcon icon = new()
        {
            Icon = _traySmallIcon,
            Text = "IPControl - 局域网键鼠共享",
            ContextMenuStrip = menu,
            Visible = true
        };
        icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                RestoreFromTray();
            }
        };
        return icon;
    }

    private void HideToTray()
    {
        if (_allowExit || IsDisposed || _isRestoringFromTray) return;
        SaveHostState();
        ShowInTaskbar = false;
        Hide();
        UpdateStatus("IPControl 正在托盘后台运行。");
    }

    private void RestoreFromTray()
    {
        if (IsDisposed) return;
        _isRestoringFromTray = true;
        try
        {
            WindowState = FormWindowState.Normal;
            ShowInTaskbar = true;
            Show();
            BringToFront();
            Activate();
            UpdateStatus();
        }
        finally
        {
            _isRestoringFromTray = false;
        }
    }

    private void ExitApplication()
    {
        _allowExit = true;
        _trayIcon.Visible = false;
        Close();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        SaveHostState();

        _trayIcon.Visible = false;
        var trayMenu = _trayIcon.ContextMenuStrip;
        _trayIcon.Dispose();
        trayMenu?.Dispose();
        _traySmallIcon.Dispose();
        _appIcon.Dispose();
        _fileDragBridge.Dispose();
        _hook.Dispose();
        _rawMouseSource.Dispose();
        _clipboardTimer?.Dispose();
        _controlHeartbeatTimer?.Dispose();
        _allowExit = true;
        _acquireTimeout.Dispose();
        CancelTransfers();
        _fileTransferService.Dispose();
        ReleaseTrackedRemoteInputs();
        foreach (var pool in _incomingFilePoolWindows.Values.ToArray()) pool.Close();
        foreach (var pending in _pendingInbound.ToArray()) _ = pending.DisposeAsync().AsTask();
        if (_agentServer is not null)
        {
            _ = _agentServer.DisposeAsync().AsTask();
        }
        foreach (RemoteDeviceSession session in _sessions.Values)
        {
            _ = session.DisposeAsync().AsTask();
        }
    }

    private static Icon CreateAppIcon()
    {
        try
        {
            Icon? associatedIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (associatedIcon is not null)
            {
                return associatedIcon;
            }
        }
        catch { }

        return CreateFallbackAppIcon();
    }

    private static Icon CreateFallbackAppIcon()
    {
        using Bitmap bitmap = new(32, 32);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);
        using SolidBrush background = new(Color.FromArgb(37, 99, 235));
        graphics.FillRoundedRectangle(background, new RectangleF(2, 2, 28, 28), 8);
        using Pen monitorPen = new(Color.White, 2.2f);
        graphics.DrawRoundedRectangle(monitorPen, new RectangleF(7, 8, 18, 12), 3);
        graphics.DrawLine(monitorPen, 16, 20, 16, 24);
        graphics.DrawLine(monitorPen, 11, 24, 21, 24);
        using Pen linkPen = new(Color.FromArgb(187, 247, 208), 2.4f);
        graphics.DrawArc(linkPen, 8, 7, 16, 16, 210, 120);
        graphics.DrawArc(linkPen, 8, 9, 16, 16, 30, 120);

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon icon = Icon.FromHandle(handle);
            return (Icon)icon.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static Icon CreateTraySmallIcon()
    {
        using Bitmap bitmap = new(32, 32);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);

        using SolidBrush background = new(Color.FromArgb(236, 239, 244));
        graphics.FillRoundedRectangle(background, new RectangleF(2, 2, 28, 28), 8);

        using Pen shadowPen = new(Color.FromArgb(192, 198, 207), 1.4f);
        graphics.DrawRoundedRectangle(shadowPen, new RectangleF(7, 9, 10, 8), 2);
        graphics.DrawRoundedRectangle(shadowPen, new RectangleF(15, 12, 10, 8), 2);

        using Pen iconPen = new(Color.FromArgb(82, 88, 98), 2.1f);
        graphics.DrawRoundedRectangle(iconPen, new RectangleF(6, 8, 10, 8), 2);
        graphics.DrawLine(iconPen, 11, 16, 11, 20);
        graphics.DrawLine(iconPen, 8, 20, 14, 20);
        graphics.DrawRoundedRectangle(iconPen, new RectangleF(14, 11, 11, 9), 2);
        graphics.DrawLine(iconPen, 19.5f, 20, 19.5f, 24);
        graphics.DrawLine(iconPen, 16, 24, 23, 24);

        using Pen linkPen = new(Color.FromArgb(118, 125, 136), 1.8f);
        graphics.DrawBezier(linkPen, 12, 13, 14, 18, 17, 13, 20, 16);

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon icon = Icon.FromHandle(handle);
            return (Icon)icon.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private void UpdateStatus(string? message = null)
    {
        if (_allowExit || IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => UpdateStatus(message)); return; }
        _status.Text = _saveError ?? message ?? (_keyboardSession != null
            ? $"键盘正控制 {_keyboardSession.Node.Name}" : "Ctrl + Alt + Backspace  释放控制");
        UpdateCommands();
    }

    private void SetFileStatus(string message)
    {
        if (_allowExit || IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => SetFileStatus(message)); return; }
        _fileStatus = message;
        UpdateCommands();
    }

    private void ReportError(string message)
    {
        if (_allowExit || IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => ReportError(message)); return; }
        _lastError = message;
        UpdateStatus(message);
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private sealed record PendingLocalFileClipboard(uint Sequence, string[] Paths);
    private sealed record OutgoingFileTransfer(RemoteDeviceSession Session, uint? Sequence, CancellationTokenSource Cancellation);
    private readonly record struct ClipboardTextStats(int Length, int NonAscii, int QuestionMarks, int ReplacementChars, int Hash)
    {
        public static ClipboardTextStats From(string? text)
        {
            if (string.IsNullOrEmpty(text)) return new ClipboardTextStats(0, 0, 0, 0, 0);
            int nonAscii = text.Count(ch => ch > 0x7f);
            int questionMarks = text.Count(ch => ch == '?');
            int replacementChars = text.Count(ch => ch == '\ufffd');
            int hash = StringComparer.Ordinal.GetHashCode(text);
            return new ClipboardTextStats(text.Length, nonAscii, questionMarks, replacementChars, hash);
        }

        public override string ToString() =>
            $"len={Length},nonAscii={NonAscii},question={QuestionMarks},replacement={ReplacementChars},hash={Hash:x8}";
    }
}

internal enum Edge
{
    Left,
    Right,
    Top,
    Bottom
}

internal enum ControlMode
{
    Idle,
    ControllingRemote,
    ControlledByRemote
}

internal sealed record PendingControlRequest(
    RemoteDeviceSession Session,
    ScreenNode Remote,
    ScreenNode Local,
    Edge ReturnEdge,
    Point RemoteEntry,
    string ControlSessionId,
    bool KeyboardOnly);

internal sealed record RemoteKeyState(int KeyCode, int ScanCode, bool IsExtendedKey);

internal static class ScreenNodeGeometry
{
    public static int InputWidth(this ScreenNode node) => node.PhysicalWidth > 0 ? node.PhysicalWidth : node.Width;
    public static int InputHeight(this ScreenNode node) => node.PhysicalHeight > 0 ? node.PhysicalHeight : node.Height;
    public static int Right(this ScreenNode node) => node.X + node.Width;
    public static int Bottom(this ScreenNode node) => node.Y + node.Height;
}

