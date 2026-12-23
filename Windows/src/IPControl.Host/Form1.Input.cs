using IPControl.Shared;

namespace IPControl.Host;

public partial class Form1
{
    private RemoteDeviceSession? _keyboardSession;
    private bool _keyboardPaused;
    private Point? _localPress;
    private DateTime _edgeCooldownUntil;
    private readonly System.Windows.Forms.Timer _acquireTimeout = new() { Interval = 1200 };

    private static string ShortId(string? value) => string.IsNullOrEmpty(value) ? "-" : value[..Math.Min(8, value.Length)];

    private static string PeerId(RemoteDeviceSession session) =>
        !string.IsNullOrWhiteSpace(session.RemoteDeviceId) ? session.RemoteDeviceId :
        session.Node.DeviceId != session.Node.Id ? session.Node.DeviceId : "";

    private static bool MatchesPeer(RemoteDeviceSession session, InputPacket packet) =>
        string.IsNullOrWhiteSpace(packet.DeviceId) || string.IsNullOrWhiteSpace(PeerId(session)) ||
        SameId(PeerId(session), packet.DeviceId);

    private void OnSessionControlPacketReceived(RemoteDeviceSession session, InputPacket packet)
    {
        if (InvokeRequired) { BeginInvoke(() => OnSessionControlPacketReceived(session, packet)); return; }
        if (!Current(session) || !MatchesPeer(session, packet)) return;
        string token = packet.ControlSessionId;
        if (packet.Kind != InputPacketKind.ControlHeartbeat)
            HostLogger.Info($"{packet.Kind} received: inbound={session.IsInbound}, session={ShortId(token)}.");
        if (packet.Kind == InputPacketKind.ControlAcquire)
        {
            HandleControlAcquire(session, packet);
            return;
        }
        if (!string.IsNullOrWhiteSpace(packet.TargetDeviceId) && !SameId(packet.TargetDeviceId, _deviceId)) return;
        if (string.IsNullOrWhiteSpace(token)) return;
        bool pending = _pendingControlRequest?.Session == session && token == _pendingControlRequest.ControlSessionId;
        bool owner = _remoteControllerSession == session && token == _remoteControllerSessionId;
        switch (packet.Kind)
        {
            case InputPacketKind.ControlGranted when pending:
                ActivateControl(_pendingControlRequest!);
                break;
            case InputPacketKind.ControlDenied when pending:
                _keyboardPaused |= _pendingControlRequest!.KeyboardOnly;
                ClearPendingControl();
                UpdateStatus($"{session.Node.Name} 拒绝控制请求，{packet.Reason}");
                break;
            case InputPacketKind.ControlHeartbeat when owner:
                _lastControlHeartbeatUtc = DateTime.UtcNow;
                break;
            case InputPacketKind.ControlRelease when owner:
                ClearRemoteControl();
                UpdateStatus("远端已释放控制。");
                break;
            case InputPacketKind.ControlRelease when pending || token == _localControlSessionId &&
                (_keyboardSession == session || _activeRemote == session.Node):
                _keyboardPaused |= _keyboardSession != null;
                ReleaseRemote(notify: false);
                UpdateStatus("对方已接管，控制权已返回本机。");
                break;
        }
    }

    private void OnSessionInputPacketReceived(RemoteDeviceSession session, InputPacket packet)
    {
        if (InvokeRequired) { BeginInvoke(() => OnSessionInputPacketReceived(session, packet)); return; }
        if (!Current(session) || !MatchesPeer(session, packet) ||
            !string.IsNullOrWhiteSpace(packet.TargetDeviceId) && !SameId(packet.TargetDeviceId, _deviceId) ||
            DateTime.UtcNow < _localTakeoverUntilUtc) return;
        bool strict = Supports(session, "duplex-control");
        if (_controlMode == ControlMode.Idle && _pendingControlRequest is null && !strict &&
            !Supports(session, "control-lock") && !session.IsInbound && packet.Kind != InputPacketKind.Release)
        {
            _remoteControllerSession = session;
            _remoteControllerSessionId = packet.ControlSessionId;
            _controlMode = ControlMode.ControlledByRemote;
        }
        if (_controlMode != ControlMode.ControlledByRemote || session != _remoteControllerSession ||
            (strict || !string.IsNullOrWhiteSpace(packet.ControlSessionId)) && packet.ControlSessionId != _remoteControllerSessionId ||
            strict && string.IsNullOrWhiteSpace(packet.DeviceId)) return;
        _lastControlHeartbeatUtc = DateTime.UtcNow;
        if (packet.Kind == InputPacketKind.Release) { ClearRemoteControl(); UpdateStatus(); return; }
        InjectRemoteInput(packet);
    }

    private void InjectRemoteInput(InputPacket packet)
    {
        TrackRemoteInputState(packet);
        if (packet.Kind == InputPacketKind.MouseMove && packet.IsAbsolute)
        {
            Point position = ResolveRemoteAbsoluteMousePoint(packet);
            LocalInputInjector.Inject(packet with { X = position.X, Y = position.Y });
            return;
        }

        LocalInputInjector.Inject(packet);
    }

    private void TrackRemoteInputState(InputPacket packet)
    {
        if (packet.Kind == InputPacketKind.MouseButton && !string.IsNullOrWhiteSpace(packet.Button))
        {
            if (packet.IsDown) _remoteDownMouseButtons.Add(packet.Button);
            else _remoteDownMouseButtons.Remove(packet.Button);
            return;
        }

        if (packet.Kind == InputPacketKind.Key && (packet.ScanCode > 0 || packet.KeyCode > 0))
        {
            RemoteKeyState key = new(packet.KeyCode, packet.ScanCode, packet.IsExtendedKey);
            if (packet.IsDown) _remoteDownKeys.Add(key);
            else _remoteDownKeys.Remove(key);
        }
    }


    private bool TryLocalInputTakeover()
    {
        if (_controlMode != ControlMode.ControlledByRemote || _remoteControllerSession is not { } session) return false;
        session.Enqueue(WithLocalControl(new InputPacket
        {
            Kind = InputPacketKind.ControlRelease, Reason = "local-input-takeover"
        }, session, _remoteControllerSessionId));
        ClearRemoteControl();
        _localTakeoverUntilUtc = DateTime.UtcNow.AddMilliseconds(750);
        UpdateStatus("本机输入已接管。");
        return true;
    }

    private void ReleaseTrackedRemoteInputs()
    {
        foreach (string button in _remoteDownMouseButtons.ToArray())
        {
            LocalInputInjector.Inject(new InputPacket
            {
                Kind = InputPacketKind.MouseButton,
                Button = button,
                IsDown = false
            });
        }

        foreach (RemoteKeyState key in _remoteDownKeys.ToArray())
        {
            LocalInputInjector.Inject(new InputPacket
            {
                Kind = InputPacketKind.Key,
                KeyCode = key.KeyCode,
                ScanCode = key.ScanCode,
                IsExtendedKey = key.IsExtendedKey,
                IsDown = false
            });
        }

        _remoteDownMouseButtons.Clear();
        _remoteDownKeys.Clear();
    }


    private Point ResolveRemoteAbsoluteMousePoint(InputPacket packet)
    {
        ScreenNode primary = _nodes.First(node => node.IsLocal);
        Rectangle screen = GetPhysicalBounds(primary);
        return new Point(screen.Left + Math.Clamp((int)Math.Round(packet.X), 0, screen.Width - 1),
            screen.Top + Math.Clamp((int)Math.Round(packet.Y), 0, screen.Height - 1));
    }

    private void ClearPendingControl()
    {
        _acquireTimeout.Stop();
        _pendingControlRequest = null;
        _localControlSessionId = null;
        _edgeCooldownUntil = DateTime.UtcNow.AddMilliseconds(250);
    }

    private void ClearRemoteControl()
    {
        ReleaseTrackedRemoteInputs();
        _remoteControllerSessionId = null;
        _remoteControllerSession = null;
        if (_controlMode == ControlMode.ControlledByRemote) _controlMode = ControlMode.Idle;
        _edgeCooldownUntil = DateTime.UtcNow.AddMilliseconds(200);
    }

    private void HandleControlAcquire(RemoteDeviceSession session, InputPacket packet)
    {
        string owner = string.IsNullOrWhiteSpace(packet.DeviceId) ? PeerId(session) : packet.DeviceId;
        string? denied = null;
        if (!string.IsNullOrWhiteSpace(packet.TargetDeviceId) && !SameId(packet.TargetDeviceId, _deviceId)) denied = "invalid-target";
        else if (string.IsNullOrWhiteSpace(packet.ControlSessionId)) denied = "missing-session";
        else if (Supports(session, "duplex-control") && string.IsNullOrWhiteSpace(packet.DeviceId)) denied = "missing-owner";
        else if (DateTime.UtcNow < _localTakeoverUntilUtc) denied = "local-input-priority";
        else if (_controlMode != ControlMode.Idle || _suspendRemoteCapture) denied = "busy";
        else if (_pendingControlRequest is not null && (string.IsNullOrWhiteSpace(owner) ||
                 string.CompareOrdinal(_deviceId, owner) <= 0)) denied = "simultaneous-request";
        if (denied is null)
        {
            if (_pendingControlRequest is not null) ClearPendingControl();
            _remoteControllerSession = session;
            _remoteControllerSessionId = packet.ControlSessionId;
            _controlMode = ControlMode.ControlledByRemote;
            _lastControlHeartbeatUtc = DateTime.UtcNow;
            UpdateStatus($"{session.Node.Name} 正在控制本机。");
        }
        var reply = denied is null ? InputPacketKind.ControlGranted : InputPacketKind.ControlDenied;
        HostLogger.Info($"{reply} sending: session={ShortId(packet.ControlSessionId)}, reason={denied ?? "-"}.");
        session.Enqueue(new InputPacket
        {
            Kind = reply,
            DeviceId = _deviceId, TargetDeviceId = owner,
            ControlSessionId = packet.ControlSessionId, ControlToken = packet.ControlSessionId,
            Reason = denied ?? ""
        });
    }

    private void HandleMouseMoved(object? sender, MouseMoveEventArgs e)
    {
        try
        {
            if (TryLocalInputTakeover() || _suspendRemoteCapture) return;
            if (_localPress is not null && !IsKeyDown(Keys.LButton))
            {
                _localPress = null;
                _fileDragBridge.TrackDrag(this, false);
            }
            if (_localPress is Point origin)
            {
                if (Math.Abs(e.Position.X - origin.X) >= SystemInformation.DragSize.Width ||
                    Math.Abs(e.Position.Y - origin.Y) >= SystemInformation.DragSize.Height)
                    _fileDragBridge.TrackDrag(this, true);
                return;
            }
            if (!_settings.MouseSharingEnabled || _settings.KeyboardOnlyEnabled || _keyboardSession is not null) return;
            if (_activeRemote is not null) { e.Handled = true; return; }
            if (_pendingControlRequest is { KeyboardOnly: false } pending)
            {
                var area = GetPhysicalBounds(pending.Local);
                bool leftEdge = pending.ReturnEdge switch
                {
                    Edge.Left => e.Position.X < area.Right - 16,
                    Edge.Right => e.Position.X > area.Left + 16,
                    Edge.Top => e.Position.Y < area.Bottom - 16,
                    _ => e.Position.Y > area.Top + 16
                };
                if (leftEdge) ReleaseRemote();
                return;
            }
            if (_controlMode != ControlMode.Idle || _pendingControlRequest is not null || DateTime.UtcNow < _edgeCooldownUntil) return;
            Point cursor = ToLayoutPoint(e.Position);
            if (_nodes.FirstOrDefault(node => node.IsLocal && new Rectangle(node.X, node.Y, node.Width, node.Height).Contains(cursor)) is not { } local) return;
            if (!TryFindAdjacentRemote(local, cursor, out ScreenNode? remote, out Point entry, out Edge edge) ||
                remote is null || GetActiveSession(remote) is not { } session) return;
            BeginLocalControl(session, local, edge, entry, false);
            e.Handled = _activeRemote is not null;
        }
        catch (Exception failure) { HostLogger.Error("Mouse move handling failed.", failure); ReleaseRemote(); }
    }

    private RemoteDeviceSession? GetActiveSession(ScreenNode remote) =>
        _sessions.TryGetValue(remote.Id, out RemoteDeviceSession? session) && session.State == SessionState.Active
            ? session
            : null;


    private void BeginKeyboardControl()
    {
        if (!_settings.KeyboardOnlyEnabled || !_settings.KeyboardSharingEnabled || _keyboardPaused ||
            DateTime.UtcNow < _localTakeoverUntilUtc ||
            string.IsNullOrEmpty(_settings.KeyboardTargetDeviceId) || _controlMode != ControlMode.Idle ||
            _suspendRemoteCapture || _pendingControlRequest != null) return;
        var node = _nodes.FirstOrDefault(item => !item.IsLocal && SameId(item.DeviceId, _settings.KeyboardTargetDeviceId));
        if (node == null || GetActiveSession(node) is not { } session) return;
        BeginLocalControl(session, _nodes.First(item => item.IsLocal), Edge.Left, Point.Empty, true);
    }

    private void BeginLocalControl(RemoteDeviceSession session, ScreenNode local, Edge edge, Point entry, bool keyboardOnly)
    {
        bool requireGrant = Supports(session, "duplex-control") || Supports(session, "control-lock");
        string token = requireGrant ? Guid.NewGuid().ToString("N") : "";
        var request = new PendingControlRequest(session, session.Node, local, edge, entry, token, keyboardOnly);
        if (!requireGrant) { ActivateControl(request); return; }
        _localControlSessionId = token;
        _pendingControlRequest = request;
        HostLogger.Info($"ControlAcquire sending: inbound={session.IsInbound}, session={ShortId(token)}, keyboardOnly={keyboardOnly}.");
        session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.ControlAcquire }, session));
        _acquireTimeout.Interval = CanUseLegacyInput(request) ? 500 : 1200;
        _acquireTimeout.Start();
        UpdateStatus($"正在请求控制 {session.Node.Name}…");
    }

    private static bool CanUseLegacyInput(PendingControlRequest request) =>
        !request.KeyboardOnly && !Supports(request.Session, "duplex-control");

    private void ActivateControl(PendingControlRequest request)
    {
        _acquireTimeout.Stop();
        _pendingControlRequest = null;
        _localControlSessionId = request.ControlSessionId;
        _controlMode = ControlMode.ControllingRemote;
        if (request.KeyboardOnly)
        {
            _keyboardSession = request.Session;
            UpdateStatus($"键盘已切换到 {request.Remote.Name}，Ctrl + Alt + Backspace 返回本机。");
            return;
        }
        lock (_inputStateLock)
        {
            _activeRemote = request.Remote;
            _activeLocal = request.Local;
            _returnEdge = request.ReturnEdge;
            _remoteCursor = request.RemoteEntry;
            request.Session.Enqueue(WithLocalControl(new InputPacket
            {
                Kind = InputPacketKind.MouseMove, X = _remoteCursor.X, Y = _remoteCursor.Y, IsAbsolute = true
            }, request.Session));
        }
        HostLogger.Info($"Mouse control active: session={ShortId(request.ControlSessionId)}, returnEdge={request.ReturnEdge}, size={request.Remote.InputWidth()}x{request.Remote.InputHeight()}.");
        UpdateStatus(string.IsNullOrEmpty(request.ControlSessionId)
            ? $"正在控制 {request.Remote.Name}（兼容模式）" : $"正在控制 {request.Remote.Name}");
    }

    private InputPacket WithLocalControl(InputPacket packet, RemoteDeviceSession session, string? token = null) => packet with
    {
        DeviceId = _deviceId, TargetDeviceId = PeerId(session),
        ControlSessionId = token ?? _localControlSessionId ?? "",
        ControlToken = token ?? _localControlSessionId ?? ""
    };

    private void HandleMouseButton(object? sender, MouseButtonEventArgs e)
    {
        try
        {
            if (e.Button == "left")
            {
                if (!e.IsDown)
                {
                    _localPress = null;
                    _fileDragBridge.TrackDrag(this, false);
                }
                else if (_activeRemote == null && !_suspendRemoteCapture)
                {
                    _localPress = Cursor.Position;
                    if (_pendingControlRequest is { KeyboardOnly: false }) ReleaseRemote();
                }
            }
            if (TryLocalInputTakeover() || _suspendRemoteCapture || !_settings.MouseSharingEnabled) return;
            RemoteDeviceSession? session;
            lock (_inputStateLock)
            {
                if (_activeRemote is null) return;
                _sessions.TryGetValue(_activeRemote.Id, out session);
            }

            if (session?.State != SessionState.Active) return;
            session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.MouseButton, Button = e.Button, IsDown = e.IsDown }, session));
            e.Handled = true;
        }
        catch (Exception ex) { HostLogger.Error("Mouse button handling failed.", ex); ReleaseRemote(); }
    }

    private void HandleMouseWheel(object? sender, MouseWheelEventArgs e)
    {
        try
        {
            if (TryLocalInputTakeover() || _suspendRemoteCapture || !_settings.MouseSharingEnabled) return;
            RemoteDeviceSession? session;
            lock (_inputStateLock)
            {
                if (_activeRemote is null) return;
                _sessions.TryGetValue(_activeRemote.Id, out session);
            }

            if (session?.State != SessionState.Active) return;
            session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.MouseWheel, WheelDelta = e.Delta }, session));
            e.Handled = true;
        }
        catch (Exception ex) { HostLogger.Error("Mouse wheel handling failed.", ex); ReleaseRemote(); }
    }

    private readonly HashSet<Keys> _heldModifiers = [];

    private void HandleKeyChanged(object? sender, KeyEventPacketArgs e)
    {
        try
        {
            Keys key = (Keys)e.KeyCode;
            if (key is Keys.LControlKey or Keys.RControlKey or Keys.LMenu or Keys.RMenu or Keys.LWin or Keys.RWin)
            {
                if (e.IsDown) _heldModifiers.Add(key);
                else _heldModifiers.Remove(key);
            }
            if (TryLocalInputTakeover() || _suspendRemoteCapture) return;
            bool ctrl = _heldModifiers.Contains(Keys.LControlKey) || _heldModifiers.Contains(Keys.RControlKey) || IsKeyDown(Keys.ControlKey);
            bool alt = _heldModifiers.Contains(Keys.LMenu) || _heldModifiers.Contains(Keys.RMenu) || IsKeyDown(Keys.Menu);
            if (key == Keys.Back && e.IsDown && ctrl && alt && (_activeRemote != null || _keyboardSession != null || _pendingControlRequest != null))
            {
                _keyboardPaused = _settings.KeyboardOnlyEnabled;
                ReleaseRemote();
                e.Handled = true;
                return;
            }
            if (!_settings.KeyboardSharingEnabled) return;
            RemoteDeviceSession? session = _settings.KeyboardOnlyEnabled ? _keyboardSession :
                _activeRemote is { } remote ? GetActiveSession(remote) : null;
            if (session is null || !Current(session)) return;
            if (_settings.SyncClipboard && key == Keys.V && e.IsDown && !alt &&
                (ctrl || _heldModifiers.Contains(Keys.LWin) || _heldModifiers.Contains(Keys.RWin)))
            {
                uint sequence = GetClipboardSequenceNumber();
                if (_localFileClipboard?.Sequence == sequence || _clipboardSequence != sequence)
                    BeginInvoke(() => TryStartFileClipboardPasteTransfer(session, sequence));
            }
            session.Enqueue(WithLocalControl(new InputPacket
            {
                Kind = InputPacketKind.Key, KeyCode = e.KeyCode, ScanCode = e.ScanCode,
                IsExtendedKey = e.IsExtended, IsDown = e.IsDown
            }, session));
            e.Handled = true;
        }
        catch (Exception failure) { HostLogger.Error("Keyboard handling failed.", failure); ReleaseRemote(); }
    }

    private static bool IsKeyDown(Keys key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;

    private void HandleRawMouseDelta(int deltaX, int deltaY)
    {
        try
        {
            if (_suspendRemoteCapture || !_settings.MouseSharingEnabled || _activeRemote is null) return;
            lock (_inputStateLock)
            {
                if (_activeRemote is null) return;
                if (GetActiveSession(_activeRemote) is { } session)
                {
                    ForwardRemoteMouseMove(session, deltaX, deltaY);
                }
            }
        }
        catch (Exception ex)
        {
            HostLogger.Error("Raw input handling failed.", ex);
            ReleaseRemote();
        }
    }

    private void UpdateStatusSafe(string message) { try { UpdateStatus(message); } catch { } }

    private Point ToLayoutPoint(Point screenPoint)
    {
        if (TryMapPhysicalToLayout(screenPoint, out Point mapped))
        {
            return mapped;
        }

        Rectangle desktop = SystemInformation.VirtualScreen;
        return new Point(screenPoint.X - desktop.X, screenPoint.Y - desktop.Y);
    }

    private Point ToScreenPoint(Point layoutPoint)
    {
        if (TryMapLayoutToPhysical(layoutPoint, out Point mapped))
        {
            return mapped;
        }

        Rectangle desktop = SystemInformation.VirtualScreen;
        return new Point(layoutPoint.X + desktop.X, layoutPoint.Y + desktop.Y);
    }

    private bool TryMapPhysicalToLayout(Point screenPoint, out Point layoutPoint)
    {
        foreach (ScreenNode node in _nodes.Where(n => n.IsLocal))
        {
            Rectangle physical = GetPhysicalBounds(node);
            if (!physical.Contains(screenPoint)) continue;
            layoutPoint = new Point(
                node.X + ScaleCoordinate(screenPoint.X - physical.Left, 0, physical.Width, node.Width),
                node.Y + ScaleCoordinate(screenPoint.Y - physical.Top, 0, physical.Height, node.Height));
            return true;
        }

        layoutPoint = Point.Empty;
        return false;
    }

    private bool TryMapLayoutToPhysical(Point layoutPoint, out Point screenPoint)
    {
        foreach (ScreenNode node in _nodes.Where(n => n.IsLocal))
        {
            Rectangle layout = new(node.X, node.Y, node.Width, node.Height);
            if (!layout.Contains(layoutPoint)) continue;
            Rectangle physical = GetPhysicalBounds(node);
            screenPoint = new Point(
                physical.Left + ScaleCoordinate(layoutPoint.X - layout.Left, 0, layout.Width, physical.Width),
                physical.Top + ScaleCoordinate(layoutPoint.Y - layout.Top, 0, layout.Height, physical.Height));
            return true;
        }

        screenPoint = Point.Empty;
        return false;
    }

    private static Rectangle GetPhysicalBounds(ScreenNode node)
    {
        return new Rectangle(node.PhysicalX, node.PhysicalY, node.InputWidth(), node.InputHeight());
    }

    private void ForwardRemoteMouseMove(RemoteDeviceSession session, int deltaX, int deltaY)
    {
        if (_activeRemote is null || _activeLocal is null || _returnEdge is null) return;

        int nextX = _remoteCursor.X + deltaX;
        int nextY = _remoteCursor.Y + deltaY;

        if (TryReleaseToLocal(nextX, nextY))
        {
            return;
        }

        int clampedX = Math.Clamp(nextX, 0, Math.Max(0, _activeRemote.InputWidth() - 1));
        int clampedY = Math.Clamp(nextY, 0, Math.Max(0, _activeRemote.InputHeight() - 1));
        int appliedDeltaX = clampedX - _remoteCursor.X;
        int appliedDeltaY = clampedY - _remoteCursor.Y;
        _remoteCursor = new Point(clampedX, clampedY);

        if (appliedDeltaX == deltaX && appliedDeltaY == deltaY)
        {
            session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.MouseMove, DeltaX = deltaX, DeltaY = deltaY }, session));
        }
        else if (appliedDeltaX != 0 || appliedDeltaY != 0)
        {
            session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.MouseMove, X = clampedX, Y = clampedY, IsAbsolute = true }, session));
        }
    }

    private bool TryReleaseToLocal(int nextX, int nextY)
    {
        if (_activeRemote is null || _activeLocal is null || _returnEdge is null) return false;

        bool shouldRelease = _returnEdge.Value switch
        {
            Edge.Left => nextX < 0,
            Edge.Right => nextX >= _activeRemote.InputWidth(),
            Edge.Top => nextY < 0,
            Edge.Bottom => nextY >= _activeRemote.InputHeight(),
            _ => false
        };

        if (!shouldRelease) return false;

        Point localPoint = _returnEdge.Value switch
        {
            Edge.Left => new Point(_activeLocal.Right() - 5, ScaleCoordinate(nextY, 0, _activeRemote.InputHeight(), _activeLocal.Height) + _activeLocal.Y),
            Edge.Right => new Point(_activeLocal.X + 4, ScaleCoordinate(nextY, 0, _activeRemote.InputHeight(), _activeLocal.Height) + _activeLocal.Y),
            Edge.Top => new Point(ScaleCoordinate(nextX, 0, _activeRemote.InputWidth(), _activeLocal.Width) + _activeLocal.X, _activeLocal.Bottom() - 5),
            Edge.Bottom => new Point(ScaleCoordinate(nextX, 0, _activeRemote.InputWidth(), _activeLocal.Width) + _activeLocal.X, _activeLocal.Y + 4),
            _ => new Point(_activeLocal.X, _activeLocal.Y)
        };

        ReleaseRemote(setCursorTo: localPoint);
        return true;
    }

    private bool TryFindAdjacentRemote(ScreenNode local, Point cursor, out ScreenNode? remote, out Point remoteEntry, out Edge returnEdge)
    {
        Rectangle localRect = new(local.X, local.Y, local.Width, local.Height);

        if (IsNearRightEdge(localRect, cursor) && TryFindRemoteForEdge(localRect, Edge.Right, out ScreenNode? rightRemote) && rightRemote is not null)
        {
            remote = rightRemote;
            remoteEntry = new Point(2, ScaleCoordinate(cursor.Y, localRect.Top, localRect.Height, rightRemote.InputHeight()));
            returnEdge = Edge.Left;
            return true;
        }

        if (IsNearLeftEdge(localRect, cursor) && TryFindRemoteForEdge(localRect, Edge.Left, out ScreenNode? leftRemote) && leftRemote is not null)
        {
            remote = leftRemote;
            remoteEntry = new Point(Math.Max(0, leftRemote.InputWidth() - 3), ScaleCoordinate(cursor.Y, localRect.Top, localRect.Height, leftRemote.InputHeight()));
            returnEdge = Edge.Right;
            return true;
        }

        if (IsNearTopEdge(localRect, cursor) && TryFindRemoteForEdge(localRect, Edge.Top, out ScreenNode? topRemote) && topRemote is not null)
        {
            remote = topRemote;
            remoteEntry = new Point(ScaleCoordinate(cursor.X, localRect.Left, localRect.Width, topRemote.InputWidth()), Math.Max(0, topRemote.InputHeight() - 3));
            returnEdge = Edge.Bottom;
            return true;
        }

        if (IsNearBottomEdge(localRect, cursor) && TryFindRemoteForEdge(localRect, Edge.Bottom, out ScreenNode? bottomRemote) && bottomRemote is not null)
        {
            remote = bottomRemote;
            remoteEntry = new Point(ScaleCoordinate(cursor.X, localRect.Left, localRect.Width, bottomRemote.InputWidth()), 2);
            returnEdge = Edge.Top;
            return true;
        }

        remote = null;
        remoteEntry = Point.Empty;
        returnEdge = Edge.Left;
        return false;
    }

    private bool TryFindRemoteForEdge(Rectangle localRect, Edge edge, out ScreenNode? remote)
    {
        remote = _nodes
            .Where(node => !node.IsLocal && GetActiveSession(node) is not null && IsRemoteOnEdge(localRect, new Rectangle(node.X, node.Y, node.Width, node.Height), edge))
            .Where(node => DistanceToEdge(localRect, new Rectangle(node.X, node.Y, node.Width, node.Height), edge) <= LayoutSnapTolerance)
            .OrderBy(node => DistanceToEdge(localRect, new Rectangle(node.X, node.Y, node.Width, node.Height), edge))
            .FirstOrDefault();

        return remote is not null;
    }

    private static bool IsRemoteOnEdge(Rectangle localRect, Rectangle remoteRect, Edge edge) => edge switch
    {
        Edge.Right => remoteRect.Left >= localRect.Right - LayoutSnapTolerance && RangesOverlap(localRect.Top, localRect.Bottom, remoteRect.Top, remoteRect.Bottom),
        Edge.Left => remoteRect.Right <= localRect.Left + LayoutSnapTolerance && RangesOverlap(localRect.Top, localRect.Bottom, remoteRect.Top, remoteRect.Bottom),
        Edge.Top => remoteRect.Bottom <= localRect.Top + LayoutSnapTolerance && RangesOverlap(localRect.Left, localRect.Right, remoteRect.Left, remoteRect.Right),
        Edge.Bottom => remoteRect.Top >= localRect.Bottom - LayoutSnapTolerance && RangesOverlap(localRect.Left, localRect.Right, remoteRect.Left, remoteRect.Right),
        _ => false
    };

    private static int DistanceToEdge(Rectangle localRect, Rectangle remoteRect, Edge edge) => edge switch
    {
        Edge.Right => Math.Abs(remoteRect.Left - localRect.Right),
        Edge.Left => Math.Abs(localRect.Left - remoteRect.Right),
        Edge.Top => Math.Abs(localRect.Top - remoteRect.Bottom),
        Edge.Bottom => Math.Abs(remoteRect.Top - localRect.Bottom),
        _ => int.MaxValue
    };

    private static bool RangesOverlap(int aStart, int aEnd, int bStart, int bEnd) =>
        Math.Min(aEnd, bEnd) - Math.Max(aStart, bStart) > 0;

    private static bool IsNearRightEdge(Rectangle rect, Point cursor) =>
        cursor.X >= rect.Right - EdgeTriggerPixels && cursor.X <= rect.Right && cursor.Y >= rect.Top && cursor.Y < rect.Bottom;

    private static bool IsNearLeftEdge(Rectangle rect, Point cursor) =>
        cursor.X <= rect.Left + EdgeTriggerPixels && cursor.X >= rect.Left && cursor.Y >= rect.Top && cursor.Y < rect.Bottom;

    private static bool IsNearTopEdge(Rectangle rect, Point cursor) =>
        cursor.Y <= rect.Top + EdgeTriggerPixels && cursor.Y >= rect.Top && cursor.X >= rect.Left && cursor.X < rect.Right;

    private static bool IsNearBottomEdge(Rectangle rect, Point cursor) =>
        cursor.Y >= rect.Bottom - EdgeTriggerPixels && cursor.Y <= rect.Bottom && cursor.X >= rect.Left && cursor.X < rect.Right;

    private static int ScaleCoordinate(int value, int sourceStart, int sourceSize, int targetSize)
    {
        if (sourceSize <= 1 || targetSize <= 1) return 0;
        double ratio = Math.Clamp((value - sourceStart) / (double)(sourceSize - 1), 0, 1);
        return Math.Clamp((int)Math.Round(ratio * (targetSize - 1)), 0, targetSize - 1);
    }

    private void CheckControlHeartbeat(object? sender, EventArgs e)
    {
        CleanupStaleFileReceives();
        if (_pendingControlRequest is null && !_keyboardPaused) BeginKeyboardControl();
        var session = _keyboardSession ?? (_activeRemote is { } node ? GetActiveSession(node) : null);
        if (session is not null && !string.IsNullOrEmpty(_localControlSessionId))
            session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.ControlHeartbeat }, session));
        if (_controlMode == ControlMode.ControlledByRemote && DateTime.UtcNow - _lastControlHeartbeatUtc >= TimeSpan.FromSeconds(8))
        {
            ClearRemoteControl();
            UpdateStatus("远端心跳超时，已释放本机控制。");
        }
    }

    private void ReleaseRemote(Point? setCursorTo = null, bool notify = true)
    {
        lock (_inputStateLock)
        {
            var session = _keyboardSession ?? _pendingControlRequest?.Session ??
                (_activeRemote is { } node ? GetActiveSession(node) : null);
            if (notify && session is not null)
            {
                if (_pendingControlRequest is null)
                    session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.Release }, session));
                if (!string.IsNullOrEmpty(_localControlSessionId))
                    session.Enqueue(WithLocalControl(new InputPacket { Kind = InputPacketKind.ControlRelease }, session));
            }
            if (_activeRemote is not null)
                HostLogger.Info($"Mouse control ended: session={ShortId(_localControlSessionId)}, edgeReturn={setCursorTo.HasValue}.");
            _activeRemote = null;
            _activeLocal = null;
            _keyboardSession = null;
            _pendingControlRequest = null;
            _returnEdge = null;
            _localControlSessionId = null;
            if (_controlMode == ControlMode.ControllingRemote) _controlMode = ControlMode.Idle;
            _edgeCooldownUntil = DateTime.UtcNow.AddMilliseconds(150);
        }
        void RestoreCursor()
        {
            _acquireTimeout.Stop();
            if (setCursorTo is Point layoutPoint) Cursor.Position = ToScreenPoint(layoutPoint);
            UpdateStatus();
        }
        if (InvokeRequired) BeginInvoke(RestoreCursor);
        else RestoreCursor();
    }
}
