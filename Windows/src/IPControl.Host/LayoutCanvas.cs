using System.ComponentModel;
using System.Drawing.Drawing2D;
using IPControl.Shared;

namespace IPControl.Host;

internal sealed class LayoutCanvas : Control
{
    private readonly List<ScreenNode> _nodes;
    private ScreenNode? _dragging;
    private ScreenNode? _selected;
    private Point _dragStart;
    private Point _preview;
    private PointF _pan;
    private PointF _panStart;
    private bool _panning;
    private bool _moved;
    private float _zoom = 1f;
    private readonly ContextMenuStrip _nodeMenu = new();
    private ScreenNode? _menuNode;
    private float ScaleFactor => FitScale() * _zoom;
    public int ZoomPercent => (int)Math.Round(_zoom * 100);
    public bool Interacting => _dragging != null || _panning;
    public Func<ScreenNode, bool> IsConnected { get; init; } = _ => false;
    public event EventHandler? ViewChanged;
    public event EventHandler? SelectionChanged;
    public event EventHandler<ScreenNode>? NodeChanged;
    public event EventHandler<ScreenNode>? NodeDeleted;
    public event EventHandler<FileDropRequestedEventArgs>? FileDropRequested;
    public event EventHandler? RightClickMissed;
    public event EventHandler? LocalInteractionStarted;
    public event EventHandler? LocalInteractionEnded;


    public ScreenNode? SelectedNode
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            Invalidate();
        }
    }

    public LayoutCanvas(List<ScreenNode> nodes)
    {
        _nodes = nodes;
        DoubleBuffered = true;
        ResizeRedraw = true;
        AllowDrop = true;
        TabStop = true;
        AccessibleName = "屏幕布局";
        SetStyle(ControlStyles.Selectable, true);
        Font = AppTheme.Body;
        ContextMenuStrip = _nodeMenu;
        _nodeMenu.Opening += OnNodeMenuOpening;
        _nodeMenu.Closed += (_, _) => LocalInteractionEnded?.Invoke(this, EventArgs.Empty);
    }

    private int Px(int size) => AppTheme.Scale(this, size);
    private Rectangle Extent()
    {
        var first = _nodes[0];
        Rectangle extent = new(first.X, first.Y, first.Width, first.Height);
        foreach (ScreenNode node in _nodes)
            extent = Rectangle.Union(extent, new Rectangle(node.X, node.Y, node.Width, node.Height));
        return extent;
    }

    private float FitScale()
    {
        var extent = Extent();
        return Math.Max(0.0001f, Math.Min(Width * (_nodes.Count == 1 ? 0.57f : 0.82f) / extent.Width,
            Height * 0.69f / extent.Height));
    }

    private RectangleF ToCanvas(ScreenNode node)
    {
        var bounds = Extent();
        float scale = ScaleFactor;
        int left = node == _dragging ? _preview.X : node.X;
        int top = node == _dragging ? _preview.Y : node.Y;
        return new RectangleF((Width - bounds.Width * scale) / 2 + _pan.X + (left - bounds.Left) * scale,
            (Height - bounds.Height * scale) / 2 + _pan.Y + (top - bounds.Top) * scale, node.Width * scale, node.Height * scale);
    }

    public void FitAll()
    {
        if (Interacting) return;
        _zoom = 1f;
        _pan = PointF.Empty;
        Invalidate();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Zoom(float amount, Point? anchor = null)
    {
        if (Interacting) return;
        Point pivot = anchor ?? new Point(Width / 2, Height / 2);
        float next = Math.Clamp(_zoom * amount, 0.2f, 6f);
        float ratio = next / _zoom;
        _pan = new PointF(_pan.X * ratio + (pivot.X - Width / 2f) * (1 - ratio),
            _pan.Y * ratio + (pivot.Y - Height / 2f) * (1 - ratio));
        _zoom = next;
        ViewChanged?.Invoke(this, EventArgs.Empty);
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Interacting) return;
        if ((ModifierKeys & Keys.Shift) != 0) { _pan.X += e.Delta / 3f; Invalidate(); }
        else Zoom(MathF.Pow(1.15f, e.Delta / 120f), e.Location);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (Interacting) return;
        var hit = HitTest(e.Location);
        if (e.Button == MouseButtons.Right)
        {
            SelectedNode = hit;
            return;
        }
        if (e.Button is not (MouseButtons.Middle or MouseButtons.Left)) return;
        LocalInteractionStarted?.Invoke(this, EventArgs.Empty);
        _dragStart = e.Location;
        _moved = false;
        if (e.Button == MouseButtons.Middle || hit is null)
        {
            _panStart = _pan;
            _panning = true;
        }
        else
        {
            SelectedNode = hit;
            _dragging = hit;
            _preview = new Point(hit.X, hit.Y);
        }
        Capture = true;
        Cursor = Cursors.SizeAll;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!Interacting) { Cursor = HitTest(e.Location) != null ? Cursors.Hand : Cursors.Default; return; }
        int horizontal = e.X - _dragStart.X;
        int vertical = e.Y - _dragStart.Y;
        _moved |= Math.Abs(horizontal) >= Px(3) || Math.Abs(vertical) >= Px(3);
        if (!_moved) return;
        if (_panning) _pan = new PointF(_panStart.X + horizontal, _panStart.Y + vertical);
        if (_dragging is { } node)
        {
            float scale = ScaleFactor;
            var position = new Point(node.X + (int)Math.Round(horizontal / scale), node.Y + (int)Math.Round(vertical / scale));
            _preview = Snap(node, position, Px(8) / scale);
        }
        Invalidate();
    }

    private Point Snap(ScreenNode moving, Point position, float threshold)
    {
        float bestX = threshold, bestY = threshold;
        int snapX = position.X, snapY = position.Y;
        foreach (ScreenNode other in _nodes)
        {
            if (moving == other) continue;
            if (position.Y < other.Bottom() && position.Y + moving.Height > other.Y)
            {
                Align(ref snapX, position.X, other.Right(), ref bestX);
                Align(ref snapX, position.X, other.X - moving.Width, ref bestX);
            }
            if (position.X < other.Right() && position.X + moving.Width > other.X)
            {
                Align(ref snapY, position.Y, other.Bottom(), ref bestY);
                Align(ref snapY, position.Y, other.Y - moving.Height, ref bestY);
            }
            Align(ref snapX, position.X, other.X, ref bestX);
            Align(ref snapX, position.X, other.Right() - moving.Width, ref bestX);
            Align(ref snapY, position.Y, other.Y, ref bestY);
            Align(ref snapY, position.Y, other.Bottom() - moving.Height, ref bestY);
        }
        return new Point(snapX, snapY);
    }

    private static void Align(ref int result, int coordinate, int target, ref float best)
    {
        int delta = Math.Abs(coordinate - target);
        if (delta > best) return;
        best = delta;
        result = target;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!Interacting || e.Button is not (MouseButtons.Left or MouseButtons.Middle)) return;
        ScreenNode? node = _dragging;
        var before = node == null ? RectangleF.Empty : ToCanvas(node);
        FinishInteraction(false);
        if (node == null) return;
        if (!_moved) { ShowResolutionDialog(node); return; }
        if (_preview.X == node.X && _preview.Y == node.Y) return;
        float scale = ScaleFactor;
        node.X = _preview.X;
        node.Y = _preview.Y;
        _zoom = Math.Clamp(scale / FitScale(), 0.2f, 6f);
        var after = ToCanvas(node);
        _pan.X += before.Left - after.Left;
        _pan.Y += before.Top - after.Top;
        NodeChanged?.Invoke(this, node);
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    private void FinishInteraction(bool cancel)
    {
        if (!Interacting) return;
        if (_panning && cancel) _pan = _panStart;
        _panning = false;
        _dragging = null;
        Capture = false;
        Cursor = Cursors.Default;
        LocalInteractionEnded?.Invoke(this, EventArgs.Empty);
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) FinishInteraction(true);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape when Interacting: FinishInteraction(true); return true;
            case Keys.Enter when SelectedNode is { } selected: ShowResolutionDialog(selected); return true;
            case Keys.Delete when SelectedNode is { IsLocal: false } remote: DeleteNode(remote); return true;
            case Keys.Left:
            case Keys.Right:
                int offset = keyData == Keys.Left ? -1 : 1;
                SelectedNode = _nodes[(_nodes.IndexOf(SelectedNode!) + _nodes.Count + offset) % _nodes.Count];
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        e.Effect = TryGetRemoteDropTarget(e, out _, out _) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        e.Effect = TryGetRemoteDropTarget(e, out ScreenNode? node, out _) ? DragDropEffects.Copy : DragDropEffects.None;
        if (node is not null && !ReferenceEquals(SelectedNode, node))
        {
            SelectedNode = node;
            Invalidate();
        }
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        if (!TryGetRemoteDropTarget(e, out ScreenNode? node, out string[]? paths) || node is null || paths is null)
        {
            return;
        }

        SelectedNode = node;
        FileDropRequested?.Invoke(this, new FileDropRequestedEventArgs(node, paths));
        Invalidate();
    }


    private bool TryGetRemoteDropTarget(DragEventArgs e, out ScreenNode? node, out string[]? paths)
    {
        node = null;
        paths = null;
        if (e.Data is null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
        Point location = PointToClient(new Point(e.X, e.Y));
        node = HitTest(location);
        if (node is not { IsLocal: false } || !IsConnected(node)) return false;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] droppedPaths || droppedPaths.Length == 0) return false;

        paths = droppedPaths;
        return true;
    }


    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics graphics = e.Graphics;
        graphics.Clear(AppTheme.Canvas);
        int pitch = Px(22);
        int dotSize = Math.Max(2, Px(2));
        if (!AppTheme.Contrast)
        {
            using SolidBrush dots = new(AppTheme.Tone(0xDAE1ED, 0x333944));
            for (int left = (int)(_pan.X % pitch); left < Width; left += pitch)
                for (int top = (int)(_pan.Y % pitch); top < Height; top += pitch)
                    graphics.FillRectangle(dots, left, top, dotSize, dotSize);
        }
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        foreach (var node in _nodes)
            if (node != SelectedNode) DrawNode(graphics, node);
        if (SelectedNode is { } selected) DrawNode(graphics, selected);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(ClientRectangle, -3, -3));
    }

    private void DrawNode(Graphics graphics, ScreenNode node)
    {
        Rectangle rect = Rectangle.Round(ToCanvas(node));
        if (!rect.IntersectsWith(ClientRectangle) || rect.Width < 3 || rect.Height < 3) return;
        rect.Inflate(-1, -1);
        int radius = Math.Min(Px(10), Math.Min(rect.Width, rect.Height) / 2);
        if (radius <= 0) return;
        bool online = node.IsLocal || IsConnected(node);
        Color start = node.IsLocal ? Color.FromArgb(17, 73, 178) : online ? Color.FromArgb(3, 99, 99) : AppTheme.Tone(0x566680, 0x424E66);
        Color end = node.IsLocal ? Color.FromArgb(35, 115, 217) : online ? Color.FromArgb(9, 127, 119) : AppTheme.Tone(0x64748E, 0x56617B);
        Color ink = AppTheme.Contrast ? SystemColors.HighlightText : Color.White;
        if (AppTheme.Contrast) start = end = SystemColors.Highlight;
        using GraphicsPath shape = GraphicsExtensions.RoundedPath(rect, radius);
        using LinearGradientBrush surface = new(rect, start, end, 32f);
        graphics.FillPath(surface, shape);
        if (!AppTheme.Contrast && rect.Width > Px(90) && rect.Height > Px(60))
        {
            var state = graphics.Save();
            graphics.SetClip(shape, CombineMode.Intersect);
            using SolidBrush light = new(Color.FromArgb(28, Color.White));
            using SolidBrush shadow = new(Color.FromArgb(21, Color.FromArgb(5, 27, 95)));
            graphics.FillEllipse(light, rect.Left + rect.Width * .45f, rect.Top - rect.Height * 1.45f, rect.Width * 1.4f, rect.Height * 2.2f);
            graphics.FillEllipse(shadow, rect.Left - rect.Width * .4f, rect.Top + rect.Height * .58f, rect.Width * 1.1f, rect.Height * 1.7f);
            graphics.FillEllipse(light, rect.Left + rect.Width * .23f, rect.Top + rect.Height * .78f, rect.Width * 1.25f, rect.Height * 1.3f);
            graphics.Restore(state);
        }
        if (node == SelectedNode)
        {
            using Pen outline = new(AppTheme.Accent, Px(2));
            using Pen space = new(AppTheme.Canvas, Px(4));
            graphics.DrawPath(space, shape);
            graphics.DrawRoundedRectangle(outline, Rectangle.Inflate(rect, Px(2), Px(2)), radius + Px(2));
        }
        if (rect.Width <= Px(30) || rect.Height <= Px(22)) return;
        int inset = Px(rect.Width < Px(180) ? 6 : 14);
        string number = (_nodes.IndexOf(node) + 1).ToString();
        if (rect.Width < Px(86) || rect.Height < Px(46))
        {
            AppTheme.Text(graphics, number, AppTheme.Strong, rect, ink, true);
            return;
        }
        string stateText = node.IsLocal ? "本机" : online ? "已连接" : "离线";
        int center = rect.Top + rect.Height / 2;
        bool compact = rect.Width < Px(158) || rect.Height < Px(78);
        if (!compact && rect.Height > Px(119))
        {
            AppTheme.Text(graphics, number, AppTheme.Strong, new Rectangle(rect.Left + inset, rect.Top + Px(8), Px(40), Px(23)), ink);
            AppTheme.Text(graphics, stateText, AppTheme.Small, new Rectangle(rect.Right - Px(65), rect.Top + Px(8), Px(63), Px(23)), ink, true);
        }
        string label = node.Name.Replace("（本机）", "");
        if (label.Length > 5 && label[1..5] == "屏 - ") label = label[5..];
        if (compact) label = $"{number} · {stateText}";
        if (!compact && rect.Height > Px(148))
        {
            AppTheme.Text(graphics, node.IsLocal ? "\uE7F4" : "\uE770", AppTheme.LargeIcon,
                new Rectangle(rect.Left, center - Px(36), rect.Width, Px(28)), ink, true);
            center += Px(16);
        }
        AppTheme.Text(graphics, label, compact ? AppTheme.Body : AppTheme.Strong, new Rectangle(rect.Left + inset, center - Px(23),
            rect.Width - inset * 2, Px(24)), ink, true);
        AppTheme.Text(graphics, $"{node.Width} × {node.Height}", AppTheme.Small, new Rectangle(rect.Left + inset,
            center + Px(1), rect.Width - inset * 2, Px(22)), ink, true);
    }

    private ScreenNode? HitTest(Point point) => SelectedNode is { } selected && ToCanvas(selected).Contains(point)
        ? selected : _nodes.LastOrDefault(node => ToCanvas(node).Contains(point));

    public void EditSelected()
    {
        if (SelectedNode is { } selected) ShowResolutionDialog(selected);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _nodeMenu.Dispose();
        base.Dispose(disposing);
    }

    private void OnNodeMenuOpening(object? sender, CancelEventArgs e)
    {
        LocalInteractionStarted?.Invoke(this, EventArgs.Empty);
        Point location = PointToClient(Cursor.Position);
        _menuNode = HitTest(location);
        SelectedNode = _menuNode;
        Invalidate();

        if (_menuNode is not { } node)
        {
            RightClickMissed?.Invoke(this, EventArgs.Empty);
            LocalInteractionEnded?.Invoke(this, EventArgs.Empty);
            e.Cancel = true;
            return;
        }

        _nodeMenu.BackColor = AppTheme.Surface;
        _nodeMenu.ForeColor = AppTheme.Ink;
        while (_nodeMenu.Items.Count > 0) _nodeMenu.Items[0].Dispose();
        ToolStripMenuItem rename = new("备注名称...");
        rename.Click += (_, _) => ShowNameDialog(node);
        _nodeMenu.Items.Add(rename);
        _nodeMenu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem custom = new("自定义分辨率...");
        custom.Click += (_, _) => ShowResolutionDialog(node);
        _nodeMenu.Items.Add(custom);
        _nodeMenu.Items.Add(new ToolStripSeparator());
        AddPreset(_nodeMenu, node, 1280, 720);
        AddPreset(_nodeMenu, node, 1280, 800);
        AddPreset(_nodeMenu, node, 1366, 768);
        AddPreset(_nodeMenu, node, 1600, 900);
        AddPreset(_nodeMenu, node, 1440, 900);
        AddPreset(_nodeMenu, node, 1920, 1080);
        AddPreset(_nodeMenu, node, 2560, 1440);
        AddPreset(_nodeMenu, node, 3024, 1964);
        if (!node.IsLocal)
        {
            _nodeMenu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem delete = new("删除设备");
            delete.Click += (_, _) => DeleteNode(node);
            _nodeMenu.Items.Add(delete);
        }
    }

    private void AddPreset(ContextMenuStrip menu, ScreenNode node, int width, int height)
    {
        ToolStripMenuItem item = new($"{width} x {height}")
        {
            Checked = node.Width == width && node.Height == height
        };
        item.Click += (_, _) => SetNodeResolution(node, width, height);
        menu.Items.Add(item);
    }

    private void ShowNameDialog(ScreenNode node)
    {
        LocalInteractionStarted?.Invoke(this, EventArgs.Empty);
        using DeviceNameDialog dialog = new(node.Name);
        try
        {
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                string name = dialog.DeviceName.Trim();
                if (string.IsNullOrWhiteSpace(name) || name == node.Name) return;
                node.Name = name;
                NodeChanged?.Invoke(this, node);
                Invalidate();
            }
        }
        finally
        {
            LocalInteractionEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ShowResolutionDialog(ScreenNode node)
    {
        LocalInteractionStarted?.Invoke(this, EventArgs.Empty);
        using ResolutionDialog dialog = new(node.Width, node.Height);
        try
        {
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                SetNodeResolution(node, dialog.ScreenWidth, dialog.ScreenHeight);
            }
        }
        finally
        {
            LocalInteractionEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SetNodeResolution(ScreenNode node, int width, int height)
    {
        if (width <= 0 || height <= 0 || node.Width == width && node.Height == height) return;
        node.Width = width;
        node.Height = height;
        NodeChanged?.Invoke(this, node);
        Invalidate();
    }

    private void DeleteNode(ScreenNode node)
    {
        if (node.IsLocal) return;
        DialogResult result = MessageBox.Show(
            this,
            $"确定删除远端设备“{node.Name}”吗？",
            "删除设备",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning);
        if (result != DialogResult.OK) return;

        _nodes.Remove(node);
        if (SelectedNode == node) SelectedNode = null;
        if (_dragging == node) _dragging = null;
        if (_menuNode == node) _menuNode = null;
        NodeDeleted?.Invoke(this, node);
        Invalidate();
    }

}

internal sealed class FileDropRequestedEventArgs(ScreenNode node, IReadOnlyList<string> paths) : EventArgs
{
    public ScreenNode Node { get; } = node;
    public IReadOnlyList<string> Paths { get; } = paths;
}

internal static class GraphicsExtensions
{
    public static void FillRoundedRectangle(this Graphics graphics, Brush brush, RectangleF bounds, float radius)
    {
        using System.Drawing.Drawing2D.GraphicsPath path = RoundedPath(bounds, radius);
        graphics.FillPath(brush, path);
    }

    public static void DrawRoundedRectangle(this Graphics graphics, Pen pen, RectangleF bounds, float radius)
    {
        using System.Drawing.Drawing2D.GraphicsPath path = RoundedPath(bounds, radius);
        graphics.DrawPath(pen, path);
    }

    public static System.Drawing.Drawing2D.GraphicsPath RoundedPath(RectangleF bounds, float radius)
    {
        float diameter = radius * 2;
        System.Drawing.Drawing2D.GraphicsPath path = new();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
