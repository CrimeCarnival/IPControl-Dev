using System.Collections.Specialized;
using IPControl.Shared;

namespace IPControl.Host;

internal sealed class ReceivedFilePoolWindow : Form
{
    private readonly RemoteDeviceSession _session;
    private readonly string _transferId;
    private readonly List<string> _paths = [];
    private readonly Label _title = new();
    private readonly Label _detail = new();
    private readonly Label _hint = new();
    private readonly CommandButton _close = new("", "\uE711", quiet: true) { AccessibleName = "取消接收或关闭" };
    private int Px(int size) => AppTheme.Scale(this, size);
    private bool _dragging;
    private Point _dragStart;

    public event EventHandler<FilePoolCancelRequestedEventArgs>? CancelRequested;

    public ReceivedFilePoolWindow(
        RemoteDeviceSession session,
        string transferId,
        IReadOnlyList<string> paths,
        IReadOnlyList<string>? displayNames = null)
    {
        _session = session;
        _transferId = transferId;
        SetPaths(paths);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Size = new Size(Px(336), Px(112));
        BackColor = AppTheme.Surface;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        KeyPreview = true;

        BuildContent();
        SetReceiving(displayNames);
        if (_paths.Count > 0)
        {
            SetReady(_paths);
        }
        PositionNearCursor();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080;
            return cp;
        }
    }

    private void BuildContent()
    {
        _title.Text = $"来自 {_session.Node.Name} 的文件";
        _title.AutoEllipsis = true;
        _title.ForeColor = AppTheme.Ink;
        _title.Font = AppTheme.Strong;
        _title.SetBounds(Px(16), Px(12), Px(274), Px(25));
        _detail.ForeColor = AppTheme.Muted;
        _detail.Font = AppTheme.Body;
        _detail.AutoEllipsis = true;
        _detail.SetBounds(Px(16), Px(41), Px(300), Px(24));
        _hint.ForeColor = AppTheme.Accent;
        _hint.Font = AppTheme.Small;
        _hint.SetBounds(Px(16), Px(74), Px(300), Px(24));
        _title.UseMnemonic = _detail.UseMnemonic = _hint.UseMnemonic = false;
        _close.SetBounds(Px(294), Px(7), Px(34), Px(34));
        _close.Click += (_, _) => RequestCancel();

        Controls.Add(_title);
        Controls.Add(_detail);
        Controls.Add(_hint);

        ContextMenuStrip = BuildContextMenu();
        KeyDown += OnPoolKeyDown;
        MouseDown += OnPoolMouseDown;
        MouseMove += OnPoolMouseMove;
        MouseUp += (_, _) => _dragging = false;
        foreach (Control control in Controls)
        {
            control.ContextMenuStrip = ContextMenuStrip;
            control.MouseDown += OnPoolMouseDown;
            control.MouseMove += OnPoolMouseMove;
            control.MouseUp += (_, _) => _dragging = false;
        }
        Controls.Add(_close);
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        using var border = new Pen(AppTheme.Stroke);
        args.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        using var accent = new SolidBrush(AppTheme.Accent);
        args.Graphics.FillRectangle(accent, 0, 0, Px(3), Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ContextMenuStrip?.Dispose();
        base.Dispose(disposing);
    }

    private ContextMenuStrip BuildContextMenu()
    {
        ContextMenuStrip menu = new();
        ToolStripMenuItem cancel = new("取消接收/关闭");
        cancel.Click += (_, _) => RequestCancel();
        menu.Items.Add(cancel);
        return menu;
    }

    public void SetReceiving(IReadOnlyList<string>? displayNames = null)
    {
        Cursor = Cursors.WaitCursor;
        if (displayNames is { Count: > 0 } || _detail.Text.Length == 0)
        {
            string firstName = displayNames?.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "文件";
            _detail.Text = displayNames is { Count: > 1 } ? $"{firstName} 等 {displayNames.Count} 个项目" : firstName;
        }
        _hint.Text = "正在接收，完成后可拖出";
    }

    public void SetReady(IReadOnlyList<string> paths)
    {
        SetPaths(paths);
        Cursor = Cursors.Hand;
        string firstName = Path.GetFileName(_paths.FirstOrDefault()) ?? "文件";
        if (string.IsNullOrWhiteSpace(firstName)) firstName = "文件";
        _detail.Text = _paths.Count > 1 ? $"{firstName} 等 {_paths.Count} 个项目" : firstName;
        _hint.Text = "拖到文件夹或桌面放置";

    }

    private void SetPaths(IReadOnlyList<string> paths)
    {
        if (ReferenceEquals(paths, _paths)) return;
        _paths.Clear();
        _paths.AddRange(paths.Where(path => File.Exists(path) || Directory.Exists(path)));
    }

    private void PositionNearCursor()
    {
        Rectangle screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        int left = Math.Clamp(Cursor.Position.X + Px(18), screen.Left, Math.Max(screen.Left, screen.Right - Width));
        int top = Math.Clamp(Cursor.Position.Y + Px(18), screen.Top, Math.Max(screen.Top, screen.Bottom - Height));
        Location = new Point(left, top);
    }

    private void OnPoolMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || _paths.Count == 0) return;
        _dragging = true;
        _dragStart = (sender as Control ?? this).PointToScreen(e.Location);
    }

    private void OnPoolMouseMove(object? sender, MouseEventArgs e)
    {
        if (!_dragging || e.Button != MouseButtons.Left) return;

        Point current = (sender as Control ?? this).PointToScreen(e.Location);
        if (Math.Abs(current.X - _dragStart.X) < SystemInformation.DragSize.Width / 2 &&
            Math.Abs(current.Y - _dragStart.Y) < SystemInformation.DragSize.Height / 2)
        {
            return;
        }

        _dragging = false;
        DragDropEffects result;
        try
        {
            DataObject data = CreateFileDropDataObject(_paths);
            result = DoDragDrop(data, DragDropEffects.Copy);
        }
        catch (Exception error)
        {
            HostLogger.Warn($"File pool drop unavailable: {error.GetType().Name}.");
            _hint.Text = "无法放置，请重试或关闭";
            return;
        }
        if ((result & DragDropEffects.Copy) == DragDropEffects.Copy ||
            (result & DragDropEffects.Move) == DragDropEffects.Move)
        {
            _session.Enqueue(new InputPacket
            {
                Kind = InputPacketKind.FileDragPreviewConsumed,
                TransferId = _transferId
            });
            Close();
        }
    }

    private void OnPoolKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Escape) return;
        RequestCancel();
        e.Handled = true;
    }

    private void RequestCancel()
    {
        CancelRequested?.Invoke(this, new FilePoolCancelRequestedEventArgs(_session, _transferId));
    }

    private static DataObject CreateFileDropDataObject(IReadOnlyList<string> paths)
    {
        StringCollection collection = [];
        foreach (string path in paths.Where(path => File.Exists(path) || Directory.Exists(path)))
        {
            collection.Add(path);
        }

        DataObject data = new();
        data.SetFileDropList(collection);
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1)));
        return data;
    }
}

internal sealed class FilePoolCancelRequestedEventArgs(RemoteDeviceSession session, string transferId) : EventArgs
{
    public RemoteDeviceSession Session { get; } = session;
    public string TransferId { get; } = transferId;
}
