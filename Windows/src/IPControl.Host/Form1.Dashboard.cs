using System.Drawing.Drawing2D;
using IPControl.Shared;

namespace IPControl.Host;

public partial class Form1
{
    private readonly Panel _rail = new();
    private readonly SurfacePanel _workspace = new();
    private readonly SurfacePanel _transferPanel = new() { AllowDrop = true };
    private readonly Label _brand = Caption("IPControl", AppTheme.Brand);
    private readonly PictureBox _logo = new() { SizeMode = PictureBoxSizeMode.Zoom };
    private readonly Label _localName = Caption(Environment.MachineName, AppTheme.Strong);
    private readonly Label _address = Caption("", AppTheme.Small, true);
    private readonly Label _listTitle = Caption("设备", AppTheme.Strong);
    private readonly Label _pairing = Caption("", AppTheme.Small, true);
    private readonly Label _headline = Caption("屏幕布局", AppTheme.Title);
    private readonly Label _hint = Caption("拖动排列屏幕，点按修改分辨率", AppTheme.Small, true);
    private readonly Label _percent = Caption("100%", AppTheme.Small);
    private readonly Label _fileTitle = Caption("文件传输", AppTheme.Strong);
    private readonly Label _fileDetail = Caption("", AppTheme.Small, true);
    private readonly Label _fileIcon = Caption("\uE898", AppTheme.LargeIcon);
    private readonly ListBox _devices = new()
    {
        DrawMode = DrawMode.OwnerDrawFixed, BorderStyle = BorderStyle.None, IntegralHeight = false,
        AccessibleName = "设备列表"
    };
    private readonly CommandButton _connect = new("连接设备", "\uE71B");
    private readonly CommandButton _scan = new("扫描设备", "\uE701", true);
    private readonly CommandButton _add = new("手动添加", "\uE710");
    private readonly CommandButton _settingsButton = new("设置", "\uE713", quiet: true);
    private readonly CommandButton _details = new("运行详情", "\uE946", quiet: true);
    private readonly CommandButton _release = new("释放控制", "\uE7C9", quiet: true);
    private readonly CommandButton _minus = new("", "\uE738", quiet: true) { AccessibleName = "缩小" };
    private readonly CommandButton _plus = new("", "\uE710", quiet: true) { AccessibleName = "放大" };
    private readonly CommandButton _fit = new("适配全部", "\uE9A6", quiet: true);
    private readonly CommandButton _edit = new("编辑尺寸", "\uE70F", quiet: true);
    private readonly CommandButton _sendFiles = new("选择文件", "\uE8A5");
    private readonly CommandButton _sendFolder = new("文件夹", "\uE838");
    private readonly CommandButton _cancelAll = new("取消传输", "\uE711");
    private bool _updating;
    private bool _built;
    private readonly string _localAddress = DiscoveryService.GetBestLocalAddress() ?? "无网络";

    private int Px(int size) => AppTheme.Scale(this, size);
    private bool HasTransfers => !_outgoingFileTransfers.IsEmpty || !_incomingFilePoolSessions.IsEmpty;
    private static Label Caption(string text, Font font, bool muted = false) => new()
    {
        Text = text, Font = font, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        UseMnemonic = false, Tag = muted ? "muted" : null, BackColor = Color.Transparent
    };

    private void BuildDashboard()
    {
        SuspendLayout();
        DoubleBuffered = true;
        _logo.Image = _appIcon.ToBitmap();
        _logo.Disposed += (_, _) => _logo.Image?.Dispose();
        _status.AutoEllipsis = true;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.UseMnemonic = false;
        _status.Font = AppTheme.Small;
        _percent.TextAlign = _fileIcon.TextAlign = ContentAlignment.MiddleCenter;
        _rail.Controls.AddRange([_logo, _brand, _localName, _address, _listTitle, _devices, _pairing, _connect, _details]);
        _workspace.Controls.AddRange([_canvas, _hint, _edit, _minus, _percent, _plus, _fit]);
        _transferPanel.Controls.AddRange([_fileIcon, _fileTitle, _fileDetail, _sendFiles, _sendFolder, _cancelAll]);
        Controls.AddRange([_rail, _headline, _scan, _add, _settingsButton, _workspace, _transferPanel, _status, _release]);
        _devices.DisplayMember = nameof(ScreenNode.Name);
        var tips = new ToolTip(components);
        tips.SetToolTip(_add, "手动添加设备 (Ctrl+N)");
        tips.SetToolTip(_settingsButton, "设置 (Ctrl+,)");
        tips.SetToolTip(_scan, "扫描设备 (F5)");
        tips.SetToolTip(_fit, "适配全部 (Ctrl+0)");
        tips.SetToolTip(_hint, "中键拖动画布，滚轮缩放，Esc 取消拖动");
        _devices.DrawItem += DrawDevice;
        _devices.SelectedIndexChanged += (_, _) =>
        {
            if (!_updating && _devices.SelectedItem is ScreenNode item) _canvas.SelectedNode = item;
        };
        _devices.DoubleClick += (_, _) => { if (_connect.Enabled) _connect.PerformClick(); };
        _canvas.ViewChanged += (_, _) => _percent.Text = $"{_canvas.ZoomPercent}%";
        _scan.Click += (_, _) => _ = RunUiTaskAsync(ScanNetworkAsync, "扫描失败");
        _add.Click += (_, _) => _ = RunUiTaskAsync(ManualConnectAsync, "添加失败");
        _connect.Click += (_, _) => _ = RunUiTaskAsync(ConnectSelectedAsync, "连接失败");
        _settingsButton.Click += (_, _) => ShowSettingsDialog();
        _details.Click += (_, _) => ShowDetails();
        _release.Click += (_, _) => ReleaseControl();
        _minus.Click += (_, _) => _canvas.Zoom(1 / 1.2f);
        _plus.Click += (_, _) => _canvas.Zoom(1.2f);
        _fit.Click += (_, _) => _canvas.FitAll();
        _edit.Click += (_, _) => _canvas.EditSelected();
        _sendFiles.Click += (_, _) => ChooseFiles(false);
        _sendFolder.Click += (_, _) => ChooseFiles(true);
        _cancelAll.Click += (_, _) => CancelTransfers();
        foreach (Control target in new Control[] { _transferPanel, _fileIcon, _fileTitle, _fileDetail })
        {
            target.AllowDrop = true;
            target.DragEnter += (_, args) => args.Effect = SelectedSession() is not null &&
                args.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
            target.DragDrop += (_, args) =>
            {
                if (SelectedSession() is { } session && args.Data?.GetData(DataFormats.FileDrop) is string[] paths)
                    StartSending(session.Node, paths);
            };
        }
        _built = true;
        ApplyAppearance();
        Resize += (_, _) => ArrangeDashboard();
        DpiChanged += (_, _) => BeginInvoke(ArrangeDashboard);
        VisibleChanged += (_, _) => { if (Visible) UpdateDashboard(); };
        ArrangeDashboard();
        ResumeLayout();
    }

    private void ApplyAppearance()
    {
        AppTheme.Apply(this);
        _rail.BackColor = _devices.BackColor = AppTheme.Rail;
        _rail.ForeColor = AppTheme.Ink;
        _status.ForeColor = AppTheme.Muted;
        foreach (var owner in new Panel[] { _rail, _workspace, _transferPanel })
        {
            foreach (var label in owner.Controls.OfType<Label>())
                label.ForeColor = label.Tag as string == "muted" ? AppTheme.Muted : AppTheme.Ink;
        }
        _fileIcon.ForeColor = AppTheme.Accent;
        _pairing.ForeColor = AppTheme.Accent;
        _canvas.BackColor = AppTheme.Canvas;
        Invalidate(true);
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if (_built && message.Msg is 0x001A or 0x031A or 0x0015)
        {
            AppTheme.Refresh();
            ApplyAppearance();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_built) ApplyAppearance();
    }

    private void ArrangeDashboard()
    {
        if (!_built || WindowState == FormWindowState.Minimized || ClientSize.Width <= 0) return;
        bool narrow = ClientSize.Width < Px(870);
        bool tight = ClientSize.Width < Px(748);
        int rail = narrow ? Px(194) : Math.Clamp(ClientSize.Width / 4, Px(248), Px(306));
        int inset = narrow ? Px(12) : Px(24);
        int left = rail + inset;
        int width = Math.Max(Px(350), ClientSize.Width - left - inset);
        int height = ClientSize.Height;
        int header = Px(narrow ? 66 : 84);
        int transfer = Px(narrow ? 110 : 88);
        int footer = Px(48);
        int gap = Px(narrow ? 10 : 16);
        int workspace = Math.Max(Px(148), height - header - transfer - footer - gap);
        int padding = Px(narrow ? 14 : 20);
        int row = rail - 2 * padding;
        _rail.SetBounds(0, 0, rail, height);
        _logo.SetBounds(padding, (header - Px(34)) / 2, Px(34), Px(34));
        _brand.SetBounds(padding + Px(45), 0, row - Px(45), header);
        _localName.SetBounds(padding, header + Px(4), row, Px(24));
        _address.SetBounds(padding, header + Px(28), row, Px(23));
        _listTitle.SetBounds(padding, header + Px(69), row, Px(26));
        _devices.ItemHeight = Px(narrow ? 58 : 66);
        _devices.SetBounds(padding - Px(6), header + Px(102), row + Px(12),
            Math.Max(Px(65), height - header - Px(240)));
        _pairing.SetBounds(padding, height - Px(137), row, Px(31));
        _connect.SetBounds(padding, height - Px(102), row, Px(37));
        _details.SetBounds(padding, height - Px(52), row, Px(34));
        int right = left + width;
        int top = (header - Px(36)) / 2;
        _settingsButton.Text = narrow ? "" : "设置";
        _settingsButton.AccessibleName = "设置";
        _settingsButton.SetBounds(right - Px(narrow ? 38 : 83), top, Px(narrow ? 38 : 83), Px(36));
        _add.Text = tight ? "" : "手动添加";
        _add.AccessibleName = "手动添加";
        _add.SetBounds(_settingsButton.Left - Px(tight ? 48 : 121), top, Px(tight ? 40 : 110), Px(36));
        _scan.SetBounds(_add.Left - Px(119), top, Px(109), Px(36));
        _headline.SetBounds(left, 0, Math.Max(0, _scan.Left - left - Px(6)), header);
        _workspace.SetBounds(left, header, width, workspace);
        _canvas.SetBounds(1, Px(49), width - 2, workspace - Px(98));
        _edit.SetBounds(width - Px(116), Px(7), Px(105), Px(34));
        _hint.SetBounds(Px(17), Px(5), width - Px(135), Px(38));
        _minus.SetBounds(Px(9), workspace - Px(41), Px(36), Px(33));
        _percent.SetBounds(Px(45), workspace - Px(41), Px(55), Px(33));
        _plus.SetBounds(Px(100), workspace - Px(41), Px(36), Px(33));
        _fit.SetBounds(width - Px(116), workspace - Px(41), Px(105), Px(33));
        _transferPanel.SetBounds(left, header + workspace + gap, width, transfer);
        int controlsTop = narrow ? transfer - Px(46) : (transfer - Px(36)) / 2;
        _sendFolder.SetBounds(width - Px(116), controlsTop, Px(98), Px(36));
        _sendFiles.SetBounds(_sendFolder.Left - Px(117), controlsTop, Px(107), Px(36));
        _cancelAll.SetBounds(_sendFiles.Left - Px(121), controlsTop, Px(111), Px(36));
        int textWidth = (narrow ? width - Px(16) : _cancelAll.Visible ? _cancelAll.Left : _sendFiles.Left) - Px(66);
        int textTop = narrow ? Px(8) : Px(19);
        _fileIcon.SetBounds(Px(12), textTop, Px(42), Px(46));
        _fileTitle.SetBounds(Px(58), textTop, textWidth, Px(23));
        _fileDetail.SetBounds(Px(58), textTop + Px(24), textWidth, Px(22));
        _status.SetBounds(left, height - footer, width - Px(119), footer);
        _release.SetBounds(right - Px(112), height - Px(41), Px(112), Px(34));
    }

    private void DrawDevice(object? sender, DrawItemEventArgs args)
    {
        if (args.Index < 0 || args.Index >= _devices.Items.Count || _devices.Items[args.Index] is not ScreenNode node) return;
        bool selected = (args.State & DrawItemState.Selected) != 0;
        Rectangle rect = Rectangle.Inflate(args.Bounds, -1, -Px(2));
        var session = _sessions.GetValueOrDefault(node.Id);
        bool compact = rect.Width < Px(207);
        bool online = node.IsLocal || session?.State == SessionState.Active;
        var graphics = args.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using SolidBrush brush = new(AppTheme.Rail);
        graphics.FillRectangle(brush, args.Bounds);
        if (selected)
        {
            brush.Color = AppTheme.Selected;
            graphics.FillRoundedRectangle(brush, rect, Px(7));
            brush.Color = AppTheme.Accent;
            graphics.FillRoundedRectangle(brush, new Rectangle(rect.Left, rect.Top + rect.Height / 4, Px(3), rect.Height / 2), Px(1));
        }
        Color ink = selected && AppTheme.Contrast ? AppTheme.AccentInk : AppTheme.Ink;
        Color muted = selected && AppTheme.Contrast ? ink : AppTheme.Muted;
        int left = rect.Left + Px(compact ? 10 : 46);
        if (!compact) AppTheme.Text(graphics, node.IsLocal ? "\uE7F4" : "\uE770", AppTheme.LargeIcon,
            new Rectangle(rect.Left + Px(8), rect.Top, Px(32), rect.Height), ink, true);
        int middle = rect.Top + rect.Height / 2;
        int width = rect.Right - left - Px(8);
        AppTheme.Text(graphics, node.Name.Replace("（本机）", ""), AppTheme.Body, new Rectangle(left, middle - Px(22), width, Px(22)), ink);
        brush.Color = online ? AppTheme.Positive : muted;
        graphics.FillEllipse(brush, left, middle + Px(9), Px(7), Px(7));
        string description = node.IsLocal ? "本机" : StateLabel(session);
        if (!compact && !node.IsLocal) description += $"  {node.Host}";
        AppTheme.Text(graphics, description, AppTheme.Small, new Rectangle(left + Px(14), middle + Px(1), width - Px(14), Px(22)), muted);
        if ((args.State & DrawItemState.Focus) != 0) args.DrawFocusRectangle();
    }

    private void UpdateDashboard()
    {
        if (!_built || _allowExit || IsDisposed || !Visible && IsHandleCreated) return;
        _updating = true;
        try
        {
            if (!_devices.Items.Cast<ScreenNode>().SequenceEqual(_nodes))
            {
                _devices.BeginUpdate();
                _devices.Items.Clear();
                _devices.Items.AddRange(_nodes.Cast<object>().ToArray());
                _devices.EndUpdate();
            }
            _devices.SelectedItem = _canvas.SelectedNode;
            _devices.Invalidate();
            _listTitle.Text = $"设备  ·  {_nodes.Count}";
            _address.Text = $"{_localAddress}   ·   {_agentServer?.Port ?? _settings.ListenPort}";
            _scan.Text = _scanning ? "扫描中…" : "扫描设备";
            _scan.Enabled = !_scanning;
            var pending = _pendingInbound.Concat(_sessions.Values).FirstOrDefault(session =>
                session.State == SessionState.WaitingAuth && !string.IsNullOrEmpty(session.PendingChallenge));
            _pairing.Text = pending is not null ? $"配对码  {pending.PendingChallenge}" :
                _agentServer is null ? "接收端未启动" : $"监听中   ·   {_sessions.Values.Count(item => item.State == SessionState.Active)} 台已连接";
            var selected = _canvas.SelectedNode;
            var connection = selected == null ? null : _sessions.GetValueOrDefault(selected.Id);
            _connect.Enabled = selected is { IsLocal: false } && connection?.IsInbound != true;
            _connect.Primary = connection == null && _connect.Enabled;
            _connect.Text = connection?.IsInbound == true ? "对方发起的连接" : connection == null ? "连接设备" :
                connection.State == SessionState.Active ? "断开连接" : "取消连接";
            _connect.Invalidate();
            _edit.Enabled = selected != null;
            UpdateCommands();
        }
        finally { _updating = false; }
    }

    private RemoteDeviceSession? SelectedSession() =>
        _canvas.SelectedNode is { IsLocal: false } selected ? GetActiveSession(selected) : null;

    private void UpdateCommands()
    {
        if (!_built || _allowExit || IsDisposed || !Visible && IsHandleCreated) return;
        var session = SelectedSession();
        _sendFiles.Enabled = _sendFolder.Enabled = session != null;
        bool cancel = HasTransfers;
        if (_cancelAll.Visible != cancel)
        {
            _cancelAll.Visible = cancel;
            ArrangeDashboard();
        }
        _fileDetail.Text = _fileStatus != "等待传输" ? _fileStatus :
            session is null ? "连接设备后，可拖入文件或文件夹" : $"拖到此处发送给 {session.Node.Name}";
        _release.Enabled = _controlMode != ControlMode.Idle || _pendingControlRequest != null || _keyboardPaused;
        _release.Text = _keyboardPaused && _settings.KeyboardOnlyEnabled ? "恢复键盘" : "释放控制";
    }

    private void ReleaseControl()
    {
        if (_keyboardPaused && _settings.KeyboardOnlyEnabled && _controlMode == ControlMode.Idle)
        {
            _keyboardPaused = false;
            BeginKeyboardControl();
            UpdateCommands();
            return;
        }
        _keyboardPaused = _settings.KeyboardOnlyEnabled;
        if (!TryLocalInputTakeover()) ReleaseRemote();
    }

    private DialogResult ShowLocalDialog(Form dialog)
    {
        BeginLocalInteraction();
        try { return dialog.ShowDialog(this); }
        finally { EndLocalInteraction(); }
    }

    private async Task ManualConnectAsync()
    {
        using var dialog = new AddressDialog(_settings.LastHost, _settings.LastPort);
        if (ShowLocalDialog(dialog) != DialogResult.OK) return;
        var node = AddDevice(dialog.Host, dialog.Port);
        if (!_sessions.ContainsKey(node.Id)) await ConnectSelectedAsync();
    }

    private void ChooseFiles(bool directory)
    {
        if (SelectedSession() is not { } target) return;
        BeginLocalInteraction();
        try
        {
            using CommonDialog dialog = directory ? new FolderBrowserDialog { Description = "选择要发送的文件夹" } :
                new OpenFileDialog { Multiselect = true, Title = $"发送到 {target.Node.Name}", CheckFileExists = true };
            if (dialog.ShowDialog(this) != DialogResult.OK || !Current(target)) return;
            string[] paths = dialog is OpenFileDialog files ? files.FileNames : [((FolderBrowserDialog)dialog).SelectedPath];
            StartSending(target.Node, paths);
        }
        finally { EndLocalInteraction(); }
    }

    private void ShowSettingsDialog()
    {
        using var dialog = new HostSettingsDialog(_settings, _nodes, node => GetActiveSession(node) != null);
        if (ShowLocalDialog(dialog) != DialogResult.OK) return;
        bool transportChanged = dialog.Tls != _settings.UseTls || dialog.ListenPort != _settings.ListenPort ||
            _settings.MouseHz != dialog.MouseHz || _settings.UseBinaryInput != dialog.Binary;
        dialog.Apply(_settings);
        if (!_settings.SyncClipboard)
        {
            _localFileClipboard = null;
            _clipboardStatus = "";
            foreach (var transfer in _pendingClipboardTransfers)
                CancelReceive(transfer.Value, transfer.Key, true);
            foreach (var transfer in _outgoingFileTransfers.Values)
                if (transfer.Sequence.HasValue) transfer.Cancellation.Cancel();
        }
        _keyboardPaused = false;
        if (SaveHostState()) UpdateStatus(transportChanged ? "偏好已保存。连接设置将在下次启动时全面生效。" : "偏好设置已保存。");
        BeginKeyboardControl();
        UpdateDashboard();
    }

    private void ShowDetails()
    {
        var session = SelectedSession();
        string channel = session == null ? "等待连接" :
            $"{(session.IsInbound ? "对方接入" : "本机发起")}  ·  {(session.BinaryInputActive ? "二进制 V1" : "JSON Line")}  ·  {session.MouseHz} Hz";
        string clipboard = !_settings.SyncClipboard ? "已关闭" : string.IsNullOrEmpty(_clipboardStatus) ? "同步已开启" : _clipboardStatus;
        using var dialog = new DetailsDialog(
            _agentServer == null ? "监听失败" : $"TCP {_agentServer.Port}  ·  TLS {(_agentServer.UseTls ? "已开启" : "已关闭")}",
            channel, $"鼠标 {(_settings.MouseSharingEnabled ? "开" : "关")}    键盘 {(_settings.KeyboardSharingEnabled ? "开" : "关")}",
            _fileStatus, clipboard, _lastError);
        ShowLocalDialog(dialog);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!_built || _canvas.Interacting) return base.ProcessCmdKey(ref msg, keyData);
        switch (keyData)
        {
            case Keys.F5: _scan.PerformClick(); return true;
            case Keys.Control | Keys.N: _add.PerformClick(); return true;
            case Keys.Control | Keys.Oemcomma: _settingsButton.PerformClick(); return true;
            case Keys.Control | Keys.D0: _canvas.FitAll(); return true;
            case Keys.Control | Keys.Oemplus: _plus.PerformClick(); return true;
            case Keys.Control | Keys.OemMinus: _minus.PerformClick(); return true;
            case Keys.Enter when _devices.Focused: _connect.PerformClick(); return true;
            case Keys.Escape when _pendingControlRequest != null: ReleaseControl(); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
