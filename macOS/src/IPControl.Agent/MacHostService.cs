using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class MacHostService : IAsyncDisposable
{
    private readonly AgentRuntimeStatus _status;
    private readonly MacLayoutService _layout;
    private readonly MacControlLockService _controlLock;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly ConcurrentDictionary<string, HostDeviceState> _devices = new();
    private LineProtocol? _protocol;
    private LineProtocol? _duplexProtocol;
    private string _duplexKey = "";
    private string _connectedKey = "";
    private CancellationTokenSource? _sessionCts;
    private Task? _readTask;
    private IDisposable? _layoutSenderRegistration;
    private int _remoteX;
    private int _remoteY;

    public event Func<InputPacket, CancellationToken, Task>? PacketReceived;

    public string LocalDeviceId => _layout.DeviceId;

    public MacHostService(AgentRuntimeStatus status, MacLayoutService layout, MacControlLockService controlLock)
    {
        _status = status;
        _layout = layout;
        _controlLock = controlLock;
    }

    public IReadOnlyList<HostDeviceState> Devices =>
    [
        .. _devices.Values
            .GroupBy(DeviceEndpoint, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(device => device.Connected).First())
            .OrderBy(device => device.DeviceIndex)
    ];
    public HostDeviceState? ConnectedDevice
    {
        get
        {
            lock (_sync)
            {
                if (!string.IsNullOrWhiteSpace(_duplexKey) &&
                    _devices.TryGetValue(_duplexKey, out HostDeviceState? duplexState))
                {
                    return duplexState;
                }

                return !string.IsNullOrWhiteSpace(_connectedKey) && _devices.TryGetValue(_connectedKey, out HostDeviceState? state)
                    ? state
                    : null;
            }
        }
    }

    public bool IsConnected => ConnectedDevice?.Connected == true;
    public string OutgoingDeviceId { get { lock (_sync) return _connectedKey; } }
    public bool HasDuplexSession
    {
        get { lock (_sync) return _duplexProtocol is not null; }
    }

    public async Task<IReadOnlyList<HostDeviceState>> ScanAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DiscoveryService.AgentInfo> agents = await DiscoveryService.ScanAsync(TimeSpan.FromMilliseconds(900)).ConfigureAwait(false);
        foreach (DiscoveryService.AgentInfo agent in agents)
        {
            if (!string.IsNullOrWhiteSpace(agent.DeviceId) && agent.DeviceId == _layout.DeviceId)
            {
                continue;
            }

            string endpoint = $"{agent.Host}:{agent.Port}";
            ScreenLayoutBlock layoutBlock = _layout.UpsertRemoteFromHello(new InputPacket
            {
                DeviceId = agent.DeviceId,
                DeviceName = string.IsNullOrWhiteSpace(agent.DeviceName) ? agent.Name : agent.DeviceName,
                DeviceIndex = agent.DeviceIndex,
                Source = agent.Name,
                ScreenWidth = agent.Width,
                ScreenHeight = agent.Height
            }, agent.Name, agent.Width, agent.Height, reviveDeleted: true, endpoint: endpoint);
            if (layoutBlock.IsDeleted)
            {
                continue;
            }

            string key = layoutBlock.DeviceId;
            RemoveEndpointAliases(key, endpoint);
            _devices.AddOrUpdate(
                key,
                _ => new HostDeviceState(
                    key,
                    string.IsNullOrWhiteSpace(agent.DeviceName) ? agent.Name : agent.DeviceName,
                    agent.Host,
                    agent.Port,
                    layoutBlock.Width,
                    layoutBlock.Height,
                    layoutBlock.X,
                    layoutBlock.Y,
                    false,
                    "已发现",
                    layoutBlock.DeviceId,
                    layoutBlock.DeviceIndex,
                    agent.Platform,
                    agent.LayoutVersion,
                    agent.LayoutHash,
                    agent.Capabilities ?? []),
                (_, existing) => existing with
                {
                    Name = string.IsNullOrWhiteSpace(agent.DeviceName) ? agent.Name : agent.DeviceName,
                    Host = agent.Host,
                    Port = agent.Port,
                    Width = layoutBlock.Width,
                    Height = layoutBlock.Height,
                    X = layoutBlock.X,
                    Y = layoutBlock.Y,
                    Status = existing.Connected ? existing.Status : "已发现",
                    DeviceId = layoutBlock.DeviceId,
                    DeviceIndex = layoutBlock.DeviceIndex,
                    Platform = agent.Platform,
                    LayoutVersion = agent.LayoutVersion,
                    LayoutHash = agent.LayoutHash,
                    Capabilities = agent.Capabilities ?? existing.Capabilities
                });
        }

        return Devices;
    }

    public async Task ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        await DisconnectAsync().ConfigureAwait(false);

        TcpClient client = new();
        client.NoDelay = true;
        client.ReceiveBufferSize = 64 * 1024;
        client.SendBufferSize = 64 * 1024;
        await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);

        LineProtocol protocol = new(client, useTls: false);
        await protocol.InitializeAsync(isHost: true, cancellationToken).ConfigureAwait(false);
        protocol.ConnectionDead += () => _status.SetHostMessage($"远端连接心跳超时：{host}:{port}");
        protocol.StartHeartbeat();

        InputPacket hello = await WaitForHelloAsync(protocol, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(hello.Challenge))
        {
            throw new InvalidOperationException("远端 Agent 未发送配对挑战。");
        }

        await protocol.SendAsync(new InputPacket
        {
            Kind = InputPacketKind.Auth,
            Challenge = hello.Challenge
        }, cancellationToken).ConfigureAwait(false);

        ScreenLayoutBlock? localScreen = _layout.GetScreen(_layout.DeviceId);
        await protocol.SendAsync(_layout.CreateHello(
            challenge: "",
            certFingerprint: "",
            screenWidth: Math.Max(localScreen?.PhysicalWidth ?? localScreen?.Width ?? 1, 1),
            screenHeight: Math.Max(localScreen?.PhysicalHeight ?? localScreen?.Height ?? 1, 1),
            supportsBinaryInput: true,
            binaryVersion: BinaryInputProtocol.Version), cancellationToken).ConfigureAwait(false);
        _status.SetHostMessage($"已向 {host}:{port} 注册 Mac 双工回程通道");
        _controlLock.SetPeerCapabilities(hello.Capabilities);

        ScreenLayoutBlock connectedBlock = _layout.UpsertRemoteFromHello(
            hello,
            string.IsNullOrWhiteSpace(hello.Source) ? host : hello.Source,
            hello.ScreenWidth,
            hello.ScreenHeight,
            reviveDeleted: true,
            endpoint: $"{host}:{port}");
        string key = connectedBlock.DeviceId;
        HostDeviceState connected = _devices.GetValueOrDefault(key) ?? new HostDeviceState(
            key,
            connectedBlock.Name,
            host,
            port,
            Math.Max(hello.ScreenWidth, 1),
            Math.Max(hello.ScreenHeight, 1),
            connectedBlock.X,
            connectedBlock.Y,
            true,
            "已连接",
            connectedBlock.DeviceId,
            connectedBlock.DeviceIndex,
            hello.Platform,
            hello.LayoutVersion,
            hello.LayoutHash,
            hello.Capabilities);

        connected = connected with
        {
            Name = connectedBlock.Name,
            Width = hello.ScreenWidth > 0 ? hello.ScreenWidth : connected.Width,
            Height = hello.ScreenHeight > 0 ? hello.ScreenHeight : connected.Height,
            X = connectedBlock.X,
            Y = connectedBlock.Y,
            Connected = true,
            Status = "已连接",
            DeviceId = connectedBlock.DeviceId,
            DeviceIndex = connectedBlock.DeviceIndex,
            Platform = hello.Platform,
            LayoutVersion = hello.LayoutVersion,
            LayoutHash = hello.LayoutHash,
            Capabilities = hello.Capabilities
        };
        RemoveEndpointAliases(key, $"{host}:{port}");
        _devices[key] = connected;

        lock (_sync)
        {
            _protocol = protocol;
            _connectedKey = key;
            _remoteX = 1;
            _remoteY = connected.Height / 2;
            _sessionCts = new CancellationTokenSource();
            _readTask = Task.Run(() => ReadLoopAsync(protocol, _sessionCts.Token));
        }

        _layoutSenderRegistration?.Dispose();
        _layoutSenderRegistration = _layout.RegisterSender((packet, ct) => protocol.SendAsync(packet, ct), connectedBlock.DeviceId);
        await _layout.RequestLayoutSyncAsync(cancellationToken).ConfigureAwait(false);

        _status.SetHostMessage($"已连接远端：{host}:{port}");
    }

    public async Task EnsureConnectedAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (HasDuplexSession)
        {
            return;
        }

        HostDeviceState? current = ConnectedDevice;
        if (current is not null &&
            current.Connected &&
            string.Equals(current.Host, host, StringComparison.OrdinalIgnoreCase) &&
            current.Port == port)
        {
            return;
        }

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = ConnectedDevice;
            if (current is not null &&
                current.Connected &&
                string.Equals(current.Host, host, StringComparison.OrdinalIgnoreCase) &&
                current.Port == port)
            {
                return;
            }

            await ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _status.SetHostMessage($"自动建立反向控制失败：{ex.Message}");
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        LineProtocol? protocol;
        CancellationTokenSource? cts;
        Task? readTask;
        string key;
        lock (_sync)
        {
            protocol = _protocol;
            cts = _sessionCts;
            readTask = _readTask;
            key = _connectedKey;
            _protocol = null;
            _sessionCts = null;
            _readTask = null;
            _connectedKey = "";
        }
        _layoutSenderRegistration?.Dispose();
        _layoutSenderRegistration = null;

        try { cts?.Cancel(); } catch { }
        if (protocol is not null)
        {
            await protocol.DisposeAsync().ConfigureAwait(false);
        }
        if (readTask is not null)
        {
            try { await readTask.ConfigureAwait(false); } catch { }
        }

        if (!string.IsNullOrWhiteSpace(key) && _devices.TryGetValue(key, out HostDeviceState? state))
        {
            bool stillConnected;
            lock (_sync)
            {
                stillConnected = _protocol is not null && _connectedKey == key;
            }
            if (!stillConnected)
            {
                _devices[key] = state with { Connected = false, Status = "已断开" };
            }
        }
    }

    public async Task SendInputAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        await SendPacketAsync(packet, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendPacketAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        LineProtocol protocol;
        lock (_sync)
        {
            protocol = _duplexProtocol ?? _protocol ?? throw new InvalidOperationException("未连接可控制的远端设备。");
        }

        await protocol.SendAsync(packet, cancellationToken).ConfigureAwait(false);
    }

    public void AttachDuplexSession(LineProtocol protocol, InputPacket packet, string host, int port)
    {
        if (!packet.Capabilities.Contains("duplex-control", StringComparer.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(packet.DeviceId))
        {
            return;
        }
        _controlLock.SetPeerCapabilities(packet.Capabilities);

        ScreenLayoutBlock? packetBlock = packet.LayoutNodes
            .Concat(packet.LayoutScreens)
            .FirstOrDefault(block => block.DeviceId == packet.DeviceId);
        int width = packet.ScreenWidth > 1 ? packet.ScreenWidth :
            packetBlock?.PhysicalWidth > 0 ? packetBlock.PhysicalWidth :
            packetBlock?.Width > 0 ? packetBlock.Width : 1920;
        int height = packet.ScreenHeight > 1 ? packet.ScreenHeight :
            packetBlock?.PhysicalHeight > 0 ? packetBlock.PhysicalHeight :
            packetBlock?.Height > 0 ? packetBlock.Height : 1080;
        ScreenLayoutBlock block = _layout.UpsertRemoteFromHello(
            packet,
            string.IsNullOrWhiteSpace(packet.DeviceName) ? host : packet.DeviceName,
            width,
            height,
            reviveDeleted: true,
            endpoint: $"{host}:{port}");
        HostDeviceState state = new(
            block.DeviceId,
            block.Name,
            host,
            port,
            block.Width,
            block.Height,
            block.X,
            block.Y,
            true,
            "已连接（双工）",
            block.DeviceId,
            block.DeviceIndex,
            packet.Platform,
            packet.LayoutVersion,
            packet.LayoutHash,
            packet.Capabilities);

        RemoveEndpointAliases(block.DeviceId, $"{host}:{port}");
        _devices[block.DeviceId] = state;
        lock (_sync)
        {
            _duplexProtocol = protocol;
            _duplexKey = block.DeviceId;
            _remoteX = 1;
            _remoteY = block.Height / 2;
        }
        _status.SetHostMessage($"双工控制会话已就绪：{state.Name}");
    }

    public async Task DiscoverAndAttachDuplexAsync(
        LineProtocol protocol,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        if (HasDuplexSession)
        {
            return;
        }

        IReadOnlyList<DiscoveryService.AgentInfo> agents =
            await DiscoveryService.ScanAsync(TimeSpan.FromMilliseconds(900)).ConfigureAwait(false);
        DiscoveryService.AgentInfo? agent = agents.FirstOrDefault(candidate =>
            string.Equals(candidate.Host, host, StringComparison.OrdinalIgnoreCase) &&
            candidate.Port == port &&
            candidate.Capabilities?.Contains("duplex-control", StringComparer.OrdinalIgnoreCase) == true);
        if (agent is null)
        {
            return;
        }

        AttachDuplexSession(protocol, new InputPacket
        {
            Kind = InputPacketKind.LayoutSync,
            DeviceId = agent.DeviceId,
            DeviceName = string.IsNullOrWhiteSpace(agent.DeviceName) ? agent.Name : agent.DeviceName,
            DeviceIndex = agent.DeviceIndex,
            Platform = agent.Platform,
            ScreenWidth = agent.Width,
            ScreenHeight = agent.Height,
            LayoutVersion = agent.LayoutVersion,
            LayoutHash = agent.LayoutHash,
            Capabilities = agent.Capabilities ?? []
        }, host, port);
    }

    public void DetachDuplexSession(LineProtocol protocol)
    {
        string key = "";
        lock (_sync)
        {
            if (!ReferenceEquals(_duplexProtocol, protocol))
            {
                return;
            }

            key = _duplexKey;
            _duplexProtocol = null;
            _duplexKey = "";
        }

        if (!string.IsNullOrWhiteSpace(key) && _devices.TryGetValue(key, out HostDeviceState? state))
        {
            _devices[key] = state with { Connected = false, Status = "已断开" };
        }
    }

    public (int X, int Y, bool Returned) MoveRemotePointer(int deltaX, int deltaY, string edge)
    {
        lock (_sync)
        {
            if (ConnectedDevice is not { Connected: true, Width: > 0, Height: > 0 } device)
                return (0, 0, true);

            int nextX = _remoteX + deltaX;
            int nextY = _remoteY + deltaY;
            bool returned = edge switch
            {
                "left" => deltaX > 0 && nextX >= device.Width,
                "right" => deltaX < 0 && nextX < 0,
                "top" => deltaY > 0 && nextY >= device.Height,
                "bottom" => deltaY < 0 && nextY < 0,
                _ => true
            };
            _remoteX = Math.Clamp(nextX, 0, device.Width - 1);
            _remoteY = Math.Clamp(nextY, 0, device.Height - 1);
            return (_remoteX, _remoteY, returned);
        }
    }

    public void SetRemotePointer(int x, int y)
    {
        lock (_sync)
        {
            _remoteX = x;
            _remoteY = y;
        }
    }

    private static async Task<InputPacket> WaitForHelloAsync(LineProtocol protocol, CancellationToken cancellationToken)
    {
        await foreach (InputPacket packet in protocol.ReadPacketsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (packet.Kind == InputPacketKind.Hello)
            {
                return packet;
            }
        }

        throw new InvalidOperationException("远端 Agent 在 Hello 前断开。");
    }

    private async Task ReadLoopAsync(LineProtocol protocol, CancellationToken cancellationToken)
    {
        string disconnectedKey = "";
        bool detachedCurrentProtocol = false;
        try
        {
            await foreach (InputPacket packet in protocol.ReadPacketsAsync(cancellationToken).ConfigureAwait(false))
            {
                if (packet.Kind is InputPacketKind.Ping or InputPacketKind.Pong)
                {
                    continue;
                }
                if (IsLayoutPacket(packet.Kind))
                {
                    InputPacket? response = await _layout.HandleLayoutPacketAsync(packet, cancellationToken).ConfigureAwait(false);
                    if (response is not null)
                    {
                        await protocol.SendAsync(response, cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }
                if (IsControlPacket(packet.Kind))
                {
                    MacProtocolLog.Write($"host-service receive {packet.Kind} device={packet.DeviceId} target={packet.TargetDeviceId} session={packet.ControlSessionId}");
                    InputPacket? response = _controlLock.HandleIncoming(packet);
                    if (response is not null)
                    {
                        MacProtocolLog.Write($"host-service send {response.Kind} target={response.TargetDeviceId} session={response.ControlSessionId} reason={response.Reason}");
                        await protocol.SendAsync(response, cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }
                if (IsFileTransferPacket(packet.Kind) &&
                    packet.Kind is InputPacketKind.FileDragPreviewStart or InputPacketKind.FileDragPreviewDrop or InputPacketKind.FileTransferStart)
                {
                    MacProtocolLog.Write($"host-service receive {packet.Kind} transfer={packet.TransferId} relative={packet.RelativePath} count={packet.FileCount} bytes={packet.TotalBytes}");
                }
                if (packet.Kind == InputPacketKind.Clipboard)
                {
                    MacProtocolLog.Write($"host-service receive Clipboard kind={packet.ClipboardKind} textBase64Chars={packet.ClipboardTextBase64.Length} textChars={packet.ClipboardText.Length} transfer={packet.TransferId}");
                }
                if (PacketReceived is { } handler)
                {
                    await handler(packet, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    _status.SetHostMessage($"收到远端包：{packet.Kind}");
                }
            }
        }
        catch when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            MacProtocolLog.Write($"json disconnected reason={ex.Message}");
            _status.SetHostMessage($"Host disconnected: {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_protocol, protocol))
                {
                    disconnectedKey = _connectedKey;
                    _protocol = null;
                    _connectedKey = "";
                    _sessionCts = null;
                    _readTask = null;
                    detachedCurrentProtocol = true;
                }
            }

            if (detachedCurrentProtocol &&
                !string.IsNullOrWhiteSpace(disconnectedKey) &&
                _devices.TryGetValue(disconnectedKey, out HostDeviceState? state))
            {
                _layoutSenderRegistration?.Dispose();
                _layoutSenderRegistration = null;
                _devices[disconnectedKey] = state with { Connected = false, Status = "已断开" };
                _status.SetHostMessage($"远端连接已断开：{state.Name}");
            }
        }
    }

    private static bool IsLayoutPacket(InputPacketKind kind) =>
        kind is InputPacketKind.LayoutSyncRequest or InputPacketKind.LayoutSync or InputPacketKind.LayoutAck or InputPacketKind.LayoutConflict;

    private static bool IsControlPacket(InputPacketKind kind) =>
        kind is InputPacketKind.ControlAcquire or InputPacketKind.ControlGranted or InputPacketKind.ControlDenied or InputPacketKind.ControlRelease or InputPacketKind.ControlHeartbeat;

    private static bool IsFileTransferPacket(InputPacketKind kind) =>
        kind is InputPacketKind.FileDragPreviewStart or
            InputPacketKind.FileDragPreviewMove or
            InputPacketKind.FileDragPreviewDrop or
            InputPacketKind.FileDragPreviewConsumed or
            InputPacketKind.FileDragPreviewCancel or
            InputPacketKind.FileTransferStart or
            InputPacketKind.FileTransferChunk or
            InputPacketKind.FileTransferEnd or
            InputPacketKind.FileTransferCancel;

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
    }

    private void RemoveEndpointAliases(string keepKey, string endpoint)
    {
        foreach ((string key, HostDeviceState device) in _devices.ToArray())
        {
            if (key != keepKey &&
                string.Equals(DeviceEndpoint(device), endpoint, StringComparison.OrdinalIgnoreCase))
            {
                _devices.TryRemove(key, out _);
            }
        }
    }

    private static string DeviceEndpoint(HostDeviceState device) => $"{device.Host}:{device.Port}";
}

internal sealed record HostDeviceState(
    string Key,
    string Name,
    string Host,
    int Port,
    int Width,
    int Height,
    int X,
    int Y,
    bool Connected,
    string Status,
    string DeviceId,
    int DeviceIndex,
    string Platform,
    long LayoutVersion,
    string LayoutHash,
    string[] Capabilities);
