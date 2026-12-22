using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPControl.Shared;

namespace IPControl.Host;

public partial class Form1
{
    private readonly HashSet<RemoteDeviceSession> _pendingInbound = [];
    private static bool SameId(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private void LoadLayout()
    {
        _settings.ListenPort = _settings.ListenPort is > 0 and <= 65535 ? _settings.ListenPort : 47477;
        _settings.LastPort = _settings.LastPort is > 0 and <= 65535 ? _settings.LastPort : 47477;
        _settings.MouseHz = Math.Clamp(_settings.MouseHz, 30, 240);
        _settings.KeyboardOnlyEnabled &= _settings.KeyboardSharingEnabled;
        _deviceId = string.IsNullOrWhiteSpace(_settings.DeviceId) ? Guid.NewGuid().ToString("N") : _settings.DeviceId;
        _layoutVersion = Math.Max(1, _settings.LayoutVersion);
        _layoutUpdatedAt = string.IsNullOrWhiteSpace(_settings.LayoutUpdatedAt) ? DateTimeOffset.UtcNow.ToString("O") : _settings.LayoutUpdatedAt;

        var saved = LayoutStore.LoadOrDefault();
        foreach (ScreenNode local in saved.Where(node => node.IsLocal))
        {
            local.DeviceId = _deviceId;
            local.DeviceIndex = _nodes.Count + 1;
            local.UpdatedBy = _deviceId;
            local.UpdatedAt = _layoutUpdatedAt;
            _nodes.Add(local);
        }
        foreach (ScreenNode node in saved.Where(item => !item.IsLocal)
                     .OrderByDescending(item => SameId(item.Host, _settings.LastHost) && item.Port == _settings.LastPort)
                     .ThenByDescending(item => item.UpdatedAt))
        {
            if (SameId(node.DeviceId, _deviceId) || string.IsNullOrWhiteSpace(node.Host)) continue;
            if (string.IsNullOrWhiteSpace(node.DeviceId)) node.DeviceId = node.Id;
            if (node.IsDeleted) { _deletedNodes.Add(node); continue; }
            if (FindDevice(node.DeviceId, node.Host, node.Port) is not null) continue;
            if (node.Name.Length >= 2 && node.Name[1] == '?' && char.IsAsciiLetterUpper(node.Name[0]))
                node.Name = node.Name[0] + "屏" + node.Name[2..];
            if (node.DeviceIndex <= 0) node.DeviceIndex = _nodes.Count + 1;
            _nodes.Add(node);
        }
    }

    private bool SaveHostState()
    {
        try
        {
            _settings.DeviceId = _deviceId;
            _settings.LayoutVersion = _layoutVersion;
            _settings.LayoutUpdatedAt = _layoutUpdatedAt;
            _settings.LayoutHash = ComputeLayoutHash();
            LayoutStore.Save(_nodes.Concat(_deletedNodes));
            HostSettingsStore.Save(_settings);
            _saveError = null;
            return true;
        }
        catch (Exception failure)
        {
            _saveError = $"保存失败，{failure.Message}";
            ReportError(_saveError);
            return false;
        }
    }

    private void TouchLayout(ScreenNode node)
    {
        _layoutVersion++;
        _layoutUpdatedAt = DateTimeOffset.UtcNow.ToString("O");
        node.UpdatedAt = _layoutUpdatedAt;
        node.UpdatedBy = _deviceId;
        if (node.DeviceIndex <= 0) node.DeviceIndex = Math.Max(1, _nodes.IndexOf(node) + 1);
        SaveHostState();
        _canvas.Invalidate();
        UpdateDashboard();
        RefreshFileDragBridge();
    }

    private void OnCanvasNodeChanged(object? sender, ScreenNode node)
    {
        TouchLayout(node);
        UpdateStatus($"{node.Name}  ·  {node.Width} × {node.Height}");
    }

    private void OnCanvasNodeDeleted(object? sender, ScreenNode node)
    {
        if (node.IsLocal) return;
        if (_sessions.TryGetValue(node.Id, out var session)) RemoveSession(session);
        node.IsDeleted = true;
        _deletedNodes.RemoveAll(item => SameId(item.DeviceId, node.DeviceId));
        _deletedNodes.Add(node);
        TouchLayout(node);
        UpdateStatus($"已移除 {node.Name}");
    }

    private ScreenNode? FindDevice(string? deviceId, string host, int port) =>
        _nodes.FirstOrDefault(node => !node.IsLocal && SameId(deviceId, node.DeviceId)) ??
        _nodes.FirstOrDefault(node => !node.IsLocal && SameId(host, node.Host) && port == node.Port);

    private ScreenNode NewRemote(string host, int port, string? name = null)
    {
        string endpointId = $"remote:{host.ToLowerInvariant()}:{port}";
        if (_nodes.Any(node => node.Id == endpointId)) endpointId = "remote:" + Guid.NewGuid().ToString("N");
        var local = _nodes.First(node => node.IsLocal);
        int index = 0;
        while (_nodes.Any(node => node.Name.StartsWith(ScreenLabel(index), StringComparison.Ordinal))) index++;
        return new ScreenNode
        {
            Id = endpointId, DeviceId = endpointId, Host = host, Port = port,
            Name = string.IsNullOrWhiteSpace(name) ? ScreenLabel(index) : $"{ScreenLabel(index)} - {name.Trim()}",
            X = _nodes.Max(item => item.Right()), Y = local.Y, Width = 1440, Height = 900
        };
    }

    private static string ScreenLabel(int index) => index < 26 ? $"{(char)('A' + index)}屏" : $"{index + 1}屏";

    private ScreenNode AddDevice(string host, int port, DiscoveryService.AgentInfo? agent = null)
    {
        host = host.Trim();
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || IsLocalAddress(host) ||
            SameId(host, Environment.MachineName) || SameId(host, "localhost") || SameId(agent?.DeviceId, _deviceId))
            throw new InvalidOperationException("请输入其他设备的 IP 地址或主机名。");
        ScreenNode? existing = FindDevice(agent?.DeviceId, host, port);
        var node = existing ?? _deletedNodes.FirstOrDefault(item => SameId(agent?.DeviceId, item.DeviceId) ||
            SameId(host, item.Host) && port == item.Port) ?? NewRemote(host, port, agent?.Name);
        if (GetActiveSession(node) is null)
        {
            node.Host = host;
            node.Port = port;
            if (agent is not null)
            {
                if (!string.IsNullOrWhiteSpace(agent.DeviceId)) node.DeviceId = agent.DeviceId;
                ApplyReportedSize(node, agent.Width, agent.Height);
            }
        }
        _settings.LastHost = node.Host;
        _settings.LastPort = node.Port;
        if (existing is null)
        {
            node.IsDeleted = false;
            _deletedNodes.Remove(node);
            _nodes.Add(node);
        }
        if (ComputeLayoutHash() != _settings.LayoutHash) TouchLayout(node);
        else SaveHostState();
        _canvas.SelectedNode = node;
        _canvas.FitAll();
        UpdateDashboard();
        return node;
    }

    private async Task ScanNetworkAsync()
    {
        if (_scanning) return;
        _scanning = true;
        UpdateDashboard();
        UpdateStatus("正在扫描局域网…");
        try
        {
            var results = await DiscoveryService.ScanAsync(TimeSpan.FromSeconds(3));
            if (IsDisposed) return;
            var agents = results.Where(agent => !SameId(agent.DeviceId, _deviceId) && !IsLocalAddress(agent.Host))
                .DistinctBy(agent => string.IsNullOrWhiteSpace(agent.DeviceId) ? $"{agent.Host}:{agent.Port}" : agent.DeviceId,
                    StringComparer.OrdinalIgnoreCase).ToList();
            if (agents.Count == 0) { UpdateStatus("未发现其他设备，可通过地址手动添加。"); return; }
            using var picker = new DiscoveryDialog(agents);
            if (ShowLocalDialog(picker) != DialogResult.OK || picker.Selected is not { } selected) return;
            var node = AddDevice(selected.Host, selected.Port, selected);
            if (!_sessions.ContainsKey(node.Id)) await ConnectSelectedAsync();
        }
        finally { _scanning = false; UpdateDashboard(); }
    }

    private static bool IsLocalAddress(string host)
    {
        if (!System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? address)) return false;
        if (System.Net.IPAddress.IsLoopback(address)) return true;

        foreach (System.Net.NetworkInformation.NetworkInterface adapter in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
            {
                continue;
            }

            foreach (System.Net.NetworkInformation.UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.Equals(address))
                {
                    return true;
                }
            }
        }

        return false;
    }


    private ScreenNode CreateInboundNode(IPEndPoint endpoint)
    {
        if (InvokeRequired) return (ScreenNode)Invoke(() => CreateInboundNode(endpoint));
        string host = endpoint.Address.ToString();
        return FindDevice(null, host, 47477) ?? NewRemote(host, 47477);
    }

    private InputPacket CreateHelloPacket()
    {
        if (InvokeRequired) return (InputPacket)Invoke(CreateHelloPacket);
        return CreateLayoutPacket(InputPacketKind.Hello) with
        {
            Challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()
        };
    }

    private InputPacket CreateAuthPacket() => InvokeRequired
        ? (InputPacket)Invoke(CreateAuthPacket)
        : CreateLayoutPacket(InputPacketKind.Auth);

    private InputPacket CreateLayoutPacket(InputPacketKind kind)
    {
        ScreenNode local = _nodes.First(node => node.IsLocal);
        ScreenNode[] identity = _nodes.Where(node => node.IsLocal).Select(CloneLayoutNode).ToArray();
        return new InputPacket
        {
            Kind = kind, DeviceId = _deviceId, DeviceName = Environment.MachineName,
            DeviceIndex = 1, Platform = "windows", LayoutVersion = _layoutVersion,
            ScreenWidth = local.PhysicalWidth, ScreenHeight = local.PhysicalHeight,
            UpdatedAt = _layoutUpdatedAt, UpdatedBy = _deviceId, LayoutHash = ComputeLayoutHash(),
            Capabilities = GetHostCapabilities(), LayoutNodes = identity, LayoutScreens = identity
        };
    }

    private static string[] GetHostCapabilities() =>
    [
        "control-lock",
        "duplex-control",
        "remote-input",
        "clipboard",
        "clipboard-sync",
        "clipboard-base64",
        "file-clipboard",
        "file-pool"
    ];

    private string ComputeLayoutHash()
    {
        object[] stable = _nodes.Concat(_deletedNodes)
            .OrderBy(node => node.DeviceIndex)
            .ThenBy(node => node.DeviceId)
            .ThenBy(node => node.Id)
            .Select(node => new
            {
                node.DeviceId,
                node.DeviceIndex,
                node.Name,
                node.IsLocal,
                node.IsDeleted,
                node.Host,
                node.Port,
                node.PhysicalWidth,
                node.PhysicalHeight,
                node.X,
                node.Y,
                node.Width,
                node.Height
            })
            .ToArray();
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(stable));
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static ScreenNode CloneLayoutNode(ScreenNode node) => new()
    {
        Id = node.Id,
        DeviceId = node.DeviceId,
        DeviceIndex = node.DeviceIndex,
        Name = node.Name,
        Host = node.Host,
        Port = node.Port,
        IsLocal = node.IsLocal,
        X = node.X,
        Y = node.Y,
        Width = node.Width,
        Height = node.Height,
        DisplayId = node.DisplayId,
        PhysicalX = node.PhysicalX,
        PhysicalY = node.PhysicalY,
        PhysicalWidth = node.PhysicalWidth,
        PhysicalHeight = node.PhysicalHeight,
        UpdatedAt = node.UpdatedAt,
        UpdatedBy = node.UpdatedBy
    };


    private static bool ApplyReportedSize(ScreenNode node, int width, int height)
    {
        if (width is <= 0 or >= 100000 || height is <= 0 or >= 100000 ||
            node.PhysicalWidth == width && node.PhysicalHeight == height) return false;
        bool changed = node.PhysicalWidth > 0 && node.PhysicalHeight > 0;
        if (changed || node.Width == 1440 && node.Height == 900)
        {
            node.Width = width;
            node.Height = height;
        }
        node.PhysicalWidth = width;
        node.PhysicalHeight = height;
        return true;
    }

    private void OnSessionLayoutPacketReceived(RemoteDeviceSession session, InputPacket packet)
    {
        if (InvokeRequired) { BeginInvoke(() => OnSessionLayoutPacketReceived(session, packet)); return; }
        if (!Current(session) || SameId(packet.DeviceId, _deviceId) ||
            !string.IsNullOrEmpty(session.RemoteDeviceId) && !string.IsNullOrEmpty(packet.DeviceId) &&
            !SameId(packet.DeviceId, session.RemoteDeviceId)) return;
        bool stale = packet.Kind == InputPacketKind.LayoutSync && packet.LayoutVersion < _layoutVersion;
        bool conflict = packet.Kind == InputPacketKind.LayoutSync && packet.LayoutVersion == _layoutVersion &&
            !string.IsNullOrWhiteSpace(packet.LayoutHash) && packet.LayoutHash != ComputeLayoutHash();
        if (!stale && !_canvas.Interacting)
        {
            var nodes = packet.LayoutNodes is { Length: > 0 } ? packet.LayoutNodes : packet.LayoutScreens;
            ScreenNode? peer = nodes?.FirstOrDefault(node => node is { IsDeleted: false } && SameId(node.DeviceId, session.RemoteDeviceId));
            UpdatePeer(session, peer);
        }
        if (!Current(session)) return;
        HostLogger.Info($"{packet.Kind} received: peerVersion={packet.LayoutVersion}, localVersion={_layoutVersion}, conflict={conflict}.");
        if (packet.Kind is InputPacketKind.LayoutSyncRequest or InputPacketKind.LayoutSync)
        {
            var reply = CreateLayoutPacket(conflict ? InputPacketKind.LayoutConflict : InputPacketKind.LayoutAck);
            session.Enqueue(conflict ? reply with { Reason = "same-version-different-hash" } : reply);
        }
        if (packet.Kind == InputPacketKind.LayoutConflict || conflict) UpdateStatus("对方的布局与本机不同，已保留本机排列。");
    }

    private void Subscribe(RemoteDeviceSession session)
    {
        session.StateChanged += OnSessionStateChanged;
        session.FileTransferPacketReceived += OnSessionFileTransferPacketReceived;
        session.ClipboardPacketReceived += OnSessionClipboardPacketReceived;
        session.LayoutPacketReceived += OnSessionLayoutPacketReceived;
        session.ControlPacketReceived += OnSessionControlPacketReceived;
        session.InputPacketReceived += OnSessionInputPacketReceived;
    }

    private bool Current(RemoteDeviceSession session) =>
        session.State == SessionState.Active && _sessions.TryGetValue(session.Node.Id, out var current) && current == session;

    private void RegisterInboundSession(RemoteDeviceSession session)
    {
        if (InvokeRequired) { Invoke(() => RegisterInboundSession(session)); return; }
        if (_allowExit) throw new ObjectDisposedException(nameof(Form1));
        Subscribe(session);
        _pendingInbound.Add(session);
        UpdateDashboard();
        UpdateStatus("收到连接请求，等待配对。");
    }

    private void RemoveSession(RemoteDeviceSession session)
    {
        _pendingInbound.Remove(session);
        EndSessionActivity(session);
        if (_sessions.TryGetValue(session.Node.Id, out var existing) && existing == session)
            _sessions.TryRemove(session.Node.Id, out _);
        session.StateChanged -= OnSessionStateChanged;
        session.FileTransferPacketReceived -= OnSessionFileTransferPacketReceived;
        session.ClipboardPacketReceived -= OnSessionClipboardPacketReceived;
        session.LayoutPacketReceived -= OnSessionLayoutPacketReceived;
        session.ControlPacketReceived -= OnSessionControlPacketReceived;
        session.InputPacketReceived -= OnSessionInputPacketReceived;
        _ = session.DisposeAsync().AsTask();
        UpdateDashboard();
        RefreshFileDragBridge();
    }

    private void EndSessionActivity(RemoteDeviceSession session)
    {
        if (_remoteControllerSession == session) ClearRemoteControl();
        if (_pendingControlRequest?.Session == session || _keyboardSession == session ||
            _activeRemote == session.Node && _sessions.GetValueOrDefault(session.Node.Id) == session) ReleaseRemote();
        CancelTransfers(session);
    }

    private bool KeepExistingSession(RemoteDeviceSession existing, RemoteDeviceSession candidate)
    {
        if (existing.State is SessionState.Disconnected or SessionState.Reconnecting) return false;
        if (existing.IsInbound != candidate.IsInbound && Supports(candidate, "duplex-control") &&
            SameId(candidate.RemoteDeviceId, PeerId(existing)))
        {
            bool preferInbound = string.CompareOrdinal(_deviceId, candidate.RemoteDeviceId) > 0;
            return existing.IsInbound == preferInbound;
        }
        return existing.State == SessionState.Active;
    }

    private void UpdatePeer(RemoteDeviceSession session, ScreenNode? peer = null)
    {
        var node = session.Node;
        string device = session.RemoteDeviceId;
        if (SameId(device, _deviceId)) { RemoveSession(session); return; }
        ScreenNode? prior = _nodes.FirstOrDefault(item => item != node && !item.IsLocal && SameId(device, item.DeviceId));
        if (prior is not null)
        {
            if (_sessions.TryGetValue(prior.Id, out var previous) && previous != session)
            {
                if (KeepExistingSession(previous, session))
                {
                    if (_nodes.Remove(node)) { _canvas.SelectedNode = prior; TouchLayout(prior); }
                    RemoveSession(session);
                    return;
                }
                RemoveSession(previous);
            }
            _sessions.TryRemove(node.Id, out _);
            prior.Host = node.Host;
            prior.Port = node.Port;
            _nodes.Remove(node);
            session.BindNode(prior);
            _sessions[prior.Id] = session;
            if (_canvas.SelectedNode == node) _canvas.SelectedNode = prior;
            node = prior;
        }

        if (!_nodes.Contains(node))
        {
            _deletedNodes.RemoveAll(item => SameId(item.DeviceId, device) || item.Id == node.Id);
            _nodes.Add(node);
            _canvas.SelectedNode = node;
            _canvas.FitAll();
        }
        if (!string.IsNullOrWhiteSpace(device))
        {
            if (_settings.KeyboardTargetDeviceId == node.Id && node.DeviceId == node.Id) _settings.KeyboardTargetDeviceId = device;
            node.DeviceId = device;
        }
        string remoteName = session.RemoteDeviceName;
        if (!string.IsNullOrWhiteSpace(remoteName) && node.Name.Length is >= 2 and <= 4 && node.Name.EndsWith("屏"))
            node.Name += $" - {remoteName}";
        if (peer is not null)
            ApplyReportedSize(node, peer.PhysicalWidth > 0 ? peer.PhysicalWidth : peer.Width,
                peer.PhysicalHeight > 0 ? peer.PhysicalHeight : peer.Height);
        else if (session.RemoteScreenSize is { } size) ApplyReportedSize(node, size.Width, size.Height);
        if (ComputeLayoutHash() != _settings.LayoutHash) TouchLayout(node);
        if (session.State == SessionState.Active) UpdateDashboard();
    }

    private void OnSessionStateChanged(RemoteDeviceSession session, SessionState state)
    {
        if (_allowExit || IsDisposed) return;
        if (InvokeRequired)
        {
            if (state == SessionState.Active) Invoke(() => OnSessionStateChanged(session, state));
            else BeginInvoke(() => OnSessionStateChanged(session, state));
            return;
        }
        bool pending = _pendingInbound.Contains(session);
        if (!pending && _sessions.GetValueOrDefault(session.Node.Id) != session) return;
        if (state == SessionState.Active && session.State == SessionState.Active)
        {
            if (pending)
            {
                _pendingInbound.Remove(session);
                if (_sessions.TryGetValue(session.Node.Id, out var existing))
                {
                    if (KeepExistingSession(existing, session))
                    {
                        RemoveSession(session);
                        return;
                    }
                    RemoveSession(existing);
                }
                _sessions[session.Node.Id] = session;
            }
            UpdatePeer(session);
            if (!Current(session)) return;
            session.Enqueue(CreateLayoutPacket(InputPacketKind.LayoutSyncRequest));
            HostLogger.Info($"Connected: inbound={session.IsInbound}, tls={session.IsTls}, peer={ShortId(session.RemoteDeviceId)}, platform={session.RemotePlatform}, capabilities={string.Join(',', session.RemoteCapabilities)}.");
            _canvas.Invalidate();
            RefreshFileDragBridge();
        }
        else if (state is SessionState.Disconnected or SessionState.Reconnecting)
        {
            if (session.IsInbound) RemoveSession(session);
            else EndSessionActivity(session);
            _canvas.Invalidate();
            RefreshFileDragBridge();
        }
        UpdateDashboard();
        UpdateStatus($"{session.Node.Name}  ·  {StateLabel(session)}");
    }

    private static string StateLabel(RemoteDeviceSession? session) => session?.State switch
    {
        SessionState.Active => session.IsInbound ? "已接入" : "已连接",
        SessionState.Connecting => "连接中",
        SessionState.WaitingAuth => "等待配对",
        SessionState.Reconnecting => "重连中",
        _ => "未连接"
    };

    private static bool Supports(RemoteDeviceSession session, string capability) =>
        session.RemoteCapabilities.Contains(capability);

    private async Task ConnectSelectedAsync()
    {
        if (_canvas.SelectedNode is not { IsLocal: false } node) return;
        if (_sessions.TryGetValue(node.Id, out var existing))
        {
            if (!existing.IsInbound)
            {
                RemoveSession(existing);
                UpdateStatus("已断开连接。");
            }
            return;
        }
        _settings.LastHost = node.Host;
        _settings.LastPort = node.Port;
        SaveHostState();
        var session = new RemoteDeviceSession(node, _settings.UseTls, _settings.MouseHz, _settings.UseBinaryInput,
            CreateAuthPacket);
        Subscribe(session);
        _sessions[node.Id] = session;
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(8));
            await session.ConnectAsync(timeout.Token);
            while (!session.HasHello && session.State == SessionState.WaitingAuth) await Task.Delay(40, timeout.Token);
            if (_sessions.GetValueOrDefault(node.Id) != session) return;
            if (string.IsNullOrWhiteSpace(session.PendingChallenge)) throw new IOException("对端未提供有效配对码。");
            var challenge = session.PendingChallenge;
            using var dialog = new PairDialog(node.Name, challenge, session.RemoteFingerprint);
            if (ShowLocalDialog(dialog) != DialogResult.OK || challenge != session.PendingChallenge)
            {
                RemoveSession(session);
                UpdateStatus("已取消配对。");
                return;
            }
            await session.SendAuthAsync(challenge);
        }
        catch (Exception failure)
        {
            if (_sessions.GetValueOrDefault(node.Id) != session) return;
            RemoveSession(session);
            ReportError(failure is OperationCanceledException ? "连接超时，请检查对端和 TLS 设置。" : $"连接失败，{failure.Message}");
        }
    }
}
