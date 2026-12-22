using IPControl.Shared;

namespace IPControl.Host;

internal sealed class FileDragBridge : IDisposable
{
    private const int BufferWidth = 24;
    private const int MinimumOverlapPixels = 96;
    private readonly List<EdgeDropWindow> _windows = [];
    private bool _disposed;
    private bool _armed;
    private bool _committed;
    private bool _updateQueued;

    public event EventHandler<FileDragBridgeEventArgs>? Dropped;

    public void TrackDrag(Control owner, bool dragging)
    {
        if (_disposed || _armed == dragging) return;
        _armed = dragging;
        if (!dragging) _committed = false;
        if (_windows.Count == 0 || _updateQueued) return;
        _updateQueued = true;
        owner.BeginInvoke(() =>
        {
            _updateQueued = false;
            if (_disposed) return;
            foreach (var window in _windows) window.Visible = _armed && !_committed;
        });
    }

    public void Refresh(IEnumerable<ScreenNode> nodes)
    {
        if (_disposed) return;
        Clear();

        List<ScreenNode> snapshot = nodes.ToList();
        foreach (ScreenNode local in snapshot.Where(node => node.IsLocal))
        {
            Rectangle physical = GetPhysicalBounds(local);
            if (physical.Width <= 0 || physical.Height <= 0) continue;

            foreach (ScreenNode remote in snapshot.Where(node => !node.IsLocal))
            {
                Rectangle localLayout = new(local.X, local.Y, local.Width, local.Height);
                Rectangle remoteLayout = new(remote.X, remote.Y, remote.Width, remote.Height);

                if (IsAdjacent(localLayout, remoteLayout, Edge.Right))
                    AddWindow(local, remote, Edge.Right, new Rectangle(physical.Right - BufferWidth, physical.Top, BufferWidth, physical.Height));
                if (IsAdjacent(localLayout, remoteLayout, Edge.Left))
                    AddWindow(local, remote, Edge.Left, new Rectangle(physical.Left, physical.Top, BufferWidth, physical.Height));
                if (IsAdjacent(localLayout, remoteLayout, Edge.Bottom))
                    AddWindow(local, remote, Edge.Bottom, new Rectangle(physical.Left, physical.Bottom - BufferWidth, physical.Width, BufferWidth));
                if (IsAdjacent(localLayout, remoteLayout, Edge.Top))
                    AddWindow(local, remote, Edge.Top, new Rectangle(physical.Left, physical.Top, physical.Width, BufferWidth));
            }
        }
    }

    public void Clear()
    {
        foreach (EdgeDropWindow window in _windows)
        {
            window.Dispose();
        }
        _windows.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
    }

    private void AddWindow(ScreenNode local, ScreenNode remote, Edge edge, Rectangle bounds)
    {
        EdgeDropWindow window = new(local, remote, edge, bounds);
        window.Dropped += OnDropped;
        _windows.Add(window);
        if (_armed && !_committed) window.Show();
    }

    private void OnDropped(object? sender, FileDragBridgeEventArgs args)
    {
        if (!_armed || _committed || _disposed) return;
        _committed = true;
        Dropped?.Invoke(this, args);
        if (sender is not EdgeDropWindow source) return;
        source.BeginInvoke(() =>
        {
            if (_disposed || !_committed || !_armed) return;
            if ((Control.MouseButtons & MouseButtons.Left) != 0)
            {
                var escape = new InputPacket { Kind = InputPacketKind.Key, KeyCode = (int)Keys.Escape };
                LocalInputInjector.Inject(escape with { IsDown = true });
                LocalInputInjector.Inject(escape);
            }
            foreach (var window in _windows) window.Hide();
        });
    }

    private static Rectangle GetPhysicalBounds(ScreenNode node)
    {
        int width = node.PhysicalWidth > 0 ? node.PhysicalWidth : node.Width;
        int height = node.PhysicalHeight > 0 ? node.PhysicalHeight : node.Height;
        return new Rectangle(node.PhysicalX, node.PhysicalY, width, height);
    }

    private static bool IsAdjacent(Rectangle local, Rectangle remote, Edge edge) => edge switch
    {
        Edge.Right => Math.Abs(remote.Left - local.Right) <= 120 && OverlapLength(local.Top, local.Bottom, remote.Top, remote.Bottom) >= MinimumOverlapPixels,
        Edge.Left => Math.Abs(remote.Right - local.Left) <= 120 && OverlapLength(local.Top, local.Bottom, remote.Top, remote.Bottom) >= MinimumOverlapPixels,
        Edge.Bottom => Math.Abs(remote.Top - local.Bottom) <= 120 && OverlapLength(local.Left, local.Right, remote.Left, remote.Right) >= MinimumOverlapPixels,
        Edge.Top => Math.Abs(remote.Bottom - local.Top) <= 120 && OverlapLength(local.Left, local.Right, remote.Left, remote.Right) >= MinimumOverlapPixels,
        _ => false
    };

    private static int OverlapLength(int aStart, int aEnd, int bStart, int bEnd) =>
        Math.Max(0, Math.Min(aEnd, bEnd) - Math.Max(aStart, bStart));

    private sealed class EdgeDropWindow : Form
    {
        private readonly ScreenNode _local;
        private readonly ScreenNode _remote;
        private readonly Edge _edge;
        public event EventHandler<FileDragBridgeEventArgs>? Dropped;

        public EdgeDropWindow(ScreenNode local, ScreenNode remote, Edge edge, Rectangle bounds)
        {
            _local = local;
            _remote = remote;
            _edge = edge;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            AllowDrop = true;
            BackColor = Color.Black;
            Opacity = 1d / 255;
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

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            e.Effect = DragDropEffects.None;
            if ((e.AllowedEffect & DragDropEffects.Copy) == 0 || e.Data?.GetDataPresent(DataFormats.FileDrop) != true) return;
            try
            {
                if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
                e.Effect = DragDropEffects.Copy;
                Dropped?.Invoke(this, new FileDragBridgeEventArgs(_remote, paths, ToRemotePoint(new Point(e.X, e.Y))));
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                HostLogger.Warn("Explorer drag data unavailable.");
            }
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
                ? e.AllowedEffect & DragDropEffects.Copy : DragDropEffects.None;
        }

        private Point ToRemotePoint(Point screenPoint)
        {
            Rectangle physical = new(
                _local.PhysicalX,
                _local.PhysicalY,
                _local.PhysicalWidth > 0 ? _local.PhysicalWidth : _local.Width,
                _local.PhysicalHeight > 0 ? _local.PhysicalHeight : _local.Height);

            return _edge switch
            {
                Edge.Right => new Point(2, Scale(screenPoint.Y - physical.Top, physical.Height, _remote.InputHeight())),
                Edge.Left => new Point(Math.Max(0, _remote.InputWidth() - 3), Scale(screenPoint.Y - physical.Top, physical.Height, _remote.InputHeight())),
                Edge.Bottom => new Point(Scale(screenPoint.X - physical.Left, physical.Width, _remote.InputWidth()), 2),
                Edge.Top => new Point(Scale(screenPoint.X - physical.Left, physical.Width, _remote.InputWidth()), Math.Max(0, _remote.InputHeight() - 3)),
                _ => Point.Empty
            };
        }

        private static int Scale(int value, int sourceSize, int targetSize)
        {
            if (sourceSize <= 1 || targetSize <= 1) return 0;
            double ratio = Math.Clamp(value / (double)sourceSize, 0, 1);
            return Math.Clamp((int)Math.Round(ratio * (targetSize - 1)), 0, targetSize - 1);
        }
    }

}

internal sealed class FileDragBridgeEventArgs(
    ScreenNode remote,
    IReadOnlyList<string> paths,
    Point remotePoint) : EventArgs
{
    public ScreenNode Remote { get; } = remote;
    public IReadOnlyList<string> Paths { get; } = paths;
    public Point RemotePoint { get; } = remotePoint;
}
