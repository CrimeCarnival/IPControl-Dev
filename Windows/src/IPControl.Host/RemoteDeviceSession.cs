using System.Diagnostics;
using System.Drawing;
using System.Net.Sockets;
using System.Threading.Channels;
using IPControl.Shared;

namespace IPControl.Host;

internal enum SessionState
{
    Connecting,
    WaitingAuth,
    Active,
    Disconnected,
    Reconnecting
}

internal sealed class RemoteDeviceSession : IAsyncDisposable
{
    private ScreenNode _node;
    private readonly bool _useTls;
    private readonly int _mouseFlushHz;
    private readonly bool _useBinaryInput;
    private readonly Func<InputPacket>? _authIdentity;
    private volatile TaskCompletionSource? _authWrite;
    private LineProtocol? _protocol;
    private BinaryInputChannel? _binaryInput;
    private CancellationTokenSource? _reconnectCts;
    private CancellationTokenSource? _sendCts;
    private Task? _reconnectTask;
    private AutoResetEvent? _motionReady;
    private int _reconnectAttempt;
    private int _pendingMouseDeltaX;
    private int _pendingMouseDeltaY;
    private string _pendingMouseControlSessionId = "";
    private string _pendingMouseDeviceId = "";
    private string _pendingMouseTargetDeviceId = "";
    private volatile bool _helloReceived;
    private bool _supportsBinaryInput;
    private int _binaryInputVersion;
    private readonly object _motionLock = new();
    private readonly object _connectionLock = new();
    private bool _paired;
    private volatile bool _disposed;
    private bool _acceptedInbound;
    private string _acceptChallenge = "";

    private readonly SemaphoreSlim _sendSignal = new(0);
    private Channel<InputPacket> _inputChannel = CreateInputChannel();
    private Channel<InputPacket> _controlChannel = CreateControlChannel();
    private Channel<FileWrite> _fileChannel = CreateFileChannel();
    private sealed record FileWrite(InputPacket Packet, CancellationToken Cancellation, TaskCompletionSource? Written);
    private Task? _sendLoopTask;

    public event Action<RemoteDeviceSession, SessionState>? StateChanged;
    public event Func<RemoteDeviceSession, InputPacket, ValueTask>? FileTransferPacketReceived;
    public event Action<RemoteDeviceSession, InputPacket>? ClipboardPacketReceived;
    public event Action<RemoteDeviceSession, InputPacket>? LayoutPacketReceived;
    public event Action<RemoteDeviceSession, InputPacket>? ControlPacketReceived;
    public event Action<RemoteDeviceSession, InputPacket>? InputPacketReceived;

    public ScreenNode Node => _node;
    public bool IsInbound => _acceptedInbound;
    public bool IsTls => _useTls;
    public int MouseHz => _mouseFlushHz;
    public void BindNode(ScreenNode node) => _node = node;
    public SessionState State { get; private set; } = SessionState.Disconnected;
    public string? PendingChallenge { get; private set; }
    public bool HasHello => _helloReceived;
    public string? RemoteFingerprint { get; private set; }
    public Size? RemoteScreenSize { get; private set; }
    public string RemoteDeviceId { get; private set; } = "";
    public string RemoteDeviceName { get; private set; } = "";
    public string RemotePlatform { get; private set; } = "";
    public int RemoteDeviceIndex { get; private set; }
    public long RemoteLayoutVersion { get; private set; }
    public string RemoteLayoutHash { get; private set; } = "";
    public HashSet<string> RemoteCapabilities { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool BinaryInputActive => _binaryInput?.IsConnected == true;

    public RemoteDeviceSession(ScreenNode node, bool useTls, int mouseFlushHz, bool useBinaryInput,
        Func<InputPacket>? authIdentity = null)
    {
        _node = node;
        _useTls = useTls;
        _mouseFlushHz = Math.Clamp(mouseFlushHz, 30, 240);
        _useBinaryInput = useBinaryInput;
        _authIdentity = authIdentity;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        NotifyState(SessionState.Connecting);
        TcpClient tcp = new();
        try { await tcp.ConnectAsync(_node.Host, _node.Port, cancellationToken).ConfigureAwait(false); }
        catch { tcp.Dispose(); NotifyState(SessionState.Disconnected); throw; }
        ConfigureTcp(tcp);

        LineProtocol protocol = new(tcp, _useTls);
        try { await protocol.InitializeAsync(isHost: true, cancellationToken).ConfigureAwait(false); }
        catch { await protocol.DisposeAsync().ConfigureAwait(false); NotifyState(SessionState.Disconnected); throw; }

        if (_disposed || cancellationToken.IsCancellationRequested) { await protocol.DisposeAsync(); throw new OperationCanceledException(); }
        AttachProtocol(protocol);
        NotifyState(SessionState.WaitingAuth);
        _ = ReadLoopAsync(protocol);
    }

    public async Task AcceptAsync(TcpClient tcp, InputPacket hello, Action<RemoteDeviceSession> register, CancellationToken cancellationToken = default)
    {
        _acceptedInbound = true;
        _acceptChallenge = hello.Challenge;
        NotifyState(SessionState.Connecting);
        ConfigureTcp(tcp);

        LineProtocol protocol = new(tcp, _useTls);
        try { await protocol.InitializeAsync(isHost: false, cancellationToken).ConfigureAwait(false); }
        catch { await protocol.DisposeAsync().ConfigureAwait(false); NotifyState(SessionState.Disconnected); throw; }

        AttachProtocol(protocol);
        PendingChallenge = hello.Challenge;
        NotifyState(SessionState.WaitingAuth);
        register(this);
        await protocol.SendAsync(hello, cancellationToken).ConfigureAwait(false);
        _ = ReadLoopAsync(protocol);
    }

    public async Task SendAuthAsync(string challenge)
    {
        LineProtocol? protocol = _protocol;
        if (protocol is null || string.IsNullOrWhiteSpace(challenge) || challenge != PendingChallenge)
            throw new IOException("配对请求已失效。");
        var auth = _authIdentity?.Invoke() ?? new InputPacket();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _authWrite = pending;
        try
        {
            await protocol.SendAsync(auth with { Kind = InputPacketKind.Auth, Challenge = challenge }).ConfigureAwait(false);
            if (!ReferenceEquals(_protocol, protocol) || _disposed) throw new IOException("连接已断开。");
            PendingChallenge = null;
            _reconnectAttempt = 0;
            _paired = true;
            protocol.StartHeartbeat(QueueControlPacketAsync);
            protocol.ConnectionDead += OnConnectionDead;
            NotifyState(SessionState.Active);
        }
        finally
        {
            pending.TrySetResult();
            _authWrite = null;
        }
        if (State == SessionState.Active) await TryStartBinaryInputAsync(challenge).ConfigureAwait(false);
    }

    public void Enqueue(InputPacket packet)
    {
        if (State != SessionState.Active) return;

        if (packet.Kind == InputPacketKind.MouseMove && !packet.IsAbsolute)
        {
            AddPendingMouseMove(packet);
            return;
        }

        if (packet.Kind is InputPacketKind.MouseMove or InputPacketKind.MouseButton or InputPacketKind.MouseWheel or InputPacketKind.Key or InputPacketKind.Release)
        {
            FlushPendingMouseMove();
        }

        WritePacket(packet);
    }

    public async ValueTask EnqueueFileAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Channel<FileWrite> channel = _fileChannel;
        if (State != SessionState.Active) throw new IOException("发送连接已断开。");
        bool last = packet.Kind == InputPacketKind.FileTransferEnd && string.IsNullOrEmpty(packet.RelativePath);
        TaskCompletionSource? written = last ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        await channel.Writer.WriteAsync(new FileWrite(packet, cancellationToken, written), cancellationToken).ConfigureAwait(false);
        _sendSignal.Release();
        if (written is not null) await written.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask EnqueueReliableControlAsync(InputPacket packet, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (State != SessionState.Active) throw new IOException("控制连接已断开。");
        await _controlChannel.Writer.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
        _sendSignal.Release();
    }

    private void AttachProtocol(LineProtocol protocol)
    {
        _sendCts?.Cancel();
        _sendCts?.Dispose();
        _sendCts = new CancellationTokenSource();
        RemoteFingerprint = protocol.GetRemoteCertificateFingerprint();
        RemoteScreenSize = null;
        _protocol = protocol;
        _helloReceived = false;
        _supportsBinaryInput = false;
        _binaryInputVersion = 0;
        RemoteCapabilities = new(StringComparer.OrdinalIgnoreCase);
        RemoteDeviceId = "";
        RemoteDeviceName = "";
        PendingChallenge = null;
        _inputChannel = CreateInputChannel();
        _controlChannel = CreateControlChannel();
        _fileChannel = CreateFileChannel();
        _sendLoopTask = SendLoopAsync(protocol, _sendCts.Token);
    }

    private static void ConfigureTcp(TcpClient tcp)
    {
        tcp.NoDelay = true;
        tcp.Client.NoDelay = true;
        tcp.SendBufferSize = 16 * 1024;
        tcp.ReceiveBufferSize = 16 * 1024;
    }

    private static Channel<InputPacket> CreateInputChannel() =>
        Channel.CreateBounded<InputPacket>(
            new BoundedChannelOptions(1024)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

    private static Channel<InputPacket> CreateControlChannel() =>
        Channel.CreateBounded<InputPacket>(
            new BoundedChannelOptions(256)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });

    private static Channel<FileWrite> CreateFileChannel() =>
        Channel.CreateBounded<FileWrite>(new BoundedChannelOptions(12) { SingleReader = true });

    private async Task SendLoopAsync(LineProtocol protocol, CancellationToken cancellationToken)
    {
        var input = _inputChannel.Reader;
        var control = _controlChannel.Reader;
        var files = _fileChannel.Reader;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await _sendSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (input.TryRead(out InputPacket? inputPacket))
                {
                    if (!await TrySendAsync(inputPacket, cancellationToken).ConfigureAwait(false)) break;
                }
                else if (control.TryRead(out InputPacket? controlPacket))
                {
                    if (!await TrySendAsync(controlPacket, cancellationToken).ConfigureAwait(false)) break;
                }
                else if (files.TryRead(out FileWrite? file))
                {
                    if (file.Cancellation.IsCancellationRequested)
                    {
                        file.Written?.TrySetCanceled();
                        continue;
                    }
                    if (!await TrySendAsync(file.Packet, cancellationToken).ConfigureAwait(false))
                    {
                        file.Written?.TrySetException(new IOException("发送文件时连接已断开。"));
                        break;
                    }
                    file.Written?.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            if (!cancellationToken.IsCancellationRequested && ReferenceEquals(protocol, _protocol)) OnConnectionDead();
            while (files.TryRead(out FileWrite? file))
                file.Written?.TrySetException(new IOException("连接已结束。"));
        }
    }

    private async Task<bool> TrySendAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        if (CanUseBinaryInput(packet) && _binaryInput is { IsConnected: true } binaryInput)
        {
            try
            {
                await binaryInput.SendAsync(packet, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch
            {
                await StopBinaryInputAsync().ConfigureAwait(false);
            }
        }

        LineProtocol? protocol = _protocol;
        if (protocol is null) return false;

        try
        {
            await protocol.SendAsync(packet, cancellationToken).ConfigureAwait(false);
            if (packet.Kind == InputPacketKind.Clipboard && packet.ClipboardKind == "text")
                HostLogger.Info($"Text clipboard written to JSON: inbound={_acceptedInbound}, chars={packet.ClipboardText.Length}.");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool CanUseBinaryInput(InputPacket packet) =>
        string.IsNullOrWhiteSpace(packet.ControlSessionId) && BinaryInputChannel.Supports(packet);

    private void AddPendingMouseMove(InputPacket packet)
    {
        lock (_motionLock)
        {
            if (_pendingMouseControlSessionId != packet.ControlSessionId) FlushPendingMouseMove();
            _pendingMouseControlSessionId = packet.ControlSessionId;
            _pendingMouseDeviceId = packet.DeviceId;
            _pendingMouseTargetDeviceId = packet.TargetDeviceId;
            if (_motionReady is null || State != SessionState.Active) return;
            if (_pendingMouseDeltaX == 0 && _pendingMouseDeltaY == 0) _motionReady.Set();
            _pendingMouseDeltaX += packet.DeltaX;
            _pendingMouseDeltaY += packet.DeltaY;
        }
    }

    private void FlushPendingMouseMove()
    {
        lock (_motionLock)
        {
            if (_pendingMouseDeltaX == 0 && _pendingMouseDeltaY == 0) return;
            WritePacket(new InputPacket
            {
                Kind = InputPacketKind.MouseMove,
                DeltaX = _pendingMouseDeltaX,
                DeltaY = _pendingMouseDeltaY,
                DeviceId = _pendingMouseDeviceId,
                TargetDeviceId = _pendingMouseTargetDeviceId,
                ControlSessionId = _pendingMouseControlSessionId
            });
            _pendingMouseDeltaX = _pendingMouseDeltaY = 0;
        }
    }

    private void StartMouseFlushThread(CancellationToken cancellationToken)
    {
        var signal = new AutoResetEvent(false);
        lock (_motionLock) _motionReady = signal;
        var thread = new Thread(() => MouseFlushLoop(signal, cancellationToken))
        {
            IsBackground = true,
            Name = "IPControl mouse flush",
            Priority = ThreadPriority.Highest
        };
        thread.Start();
    }

    private void MouseFlushLoop(AutoResetEvent signal, CancellationToken cancellationToken)
    {
        using var lifetime = signal;
        long interval = Stopwatch.Frequency / _mouseFlushHz;
        long next = 0;
        using CancellationTokenRegistration wake = cancellationToken.Register(() => signal.Set());
        while (!cancellationToken.IsCancellationRequested)
        {
            signal.WaitOne();
            if (cancellationToken.IsCancellationRequested) return;
            long delay = next - Stopwatch.GetTimestamp();
            if (delay > 0) Thread.Sleep(TimeSpan.FromSeconds((double)delay / Stopwatch.Frequency));
            if (cancellationToken.IsCancellationRequested) return;
            if (State == SessionState.Active && ReferenceEquals(signal, _motionReady)) FlushPendingMouseMove();
            next = Stopwatch.GetTimestamp() + interval;
        }
    }

    private async Task ReadLoopAsync(LineProtocol protocol)
    {
        try
        {
            using var lifetime = new CancellationTokenSource();
            if (_acceptedInbound) lifetime.CancelAfter(TimeSpan.FromSeconds(60));
            await foreach (InputPacket incoming in protocol.ReadPacketsAsync(lifetime.Token))
            {
                if (_authWrite is { } writing) await writing.Task.ConfigureAwait(false);
                if (!ReferenceEquals(_protocol, protocol) || _disposed) return;
                InputPacket packet = string.IsNullOrWhiteSpace(incoming.ControlSessionId) && !string.IsNullOrWhiteSpace(incoming.ControlToken)
                    ? incoming with { ControlSessionId = incoming.ControlToken } : incoming;
                if (packet.Kind == InputPacketKind.Auth && _acceptedInbound && State == SessionState.WaitingAuth)
                {
                    if (string.IsNullOrEmpty(_acceptChallenge) || !string.Equals(packet.Challenge, _acceptChallenge, StringComparison.OrdinalIgnoreCase))
                    {
                        await DisposeAsync().ConfigureAwait(false);
                        return;
                    }
                    lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                    PendingChallenge = null;
                    _acceptChallenge = "";
                    _paired = true;
                    ReadIdentity(packet);
                    protocol.StartHeartbeat(QueueControlPacketAsync);
                    protocol.ConnectionDead += OnConnectionDead;
                    NotifyState(SessionState.Active);
                }
                else if (packet.Kind == InputPacketKind.Hello && !_acceptedInbound && State == SessionState.WaitingAuth && !_helloReceived)
                {
                    RemoteFingerprint ??= packet.CertFingerprint;
                    _supportsBinaryInput = packet.SupportsBinaryInput;
                    _binaryInputVersion = packet.BinaryInputVersion;
                    ReadIdentity(packet);
                    PendingChallenge = packet.Challenge;
                    _helloReceived = true;
                    NotifyState(SessionState.WaitingAuth);
                }
                else if (State != SessionState.Active) continue;
                else if (_acceptedInbound && !_helloReceived && packet.Kind == InputPacketKind.Hello &&
                         !string.IsNullOrWhiteSpace(packet.DeviceId) &&
                         (string.IsNullOrWhiteSpace(RemoteDeviceId) || RemoteDeviceId == packet.DeviceId))
                {
                    ReadIdentity(packet);
                    _helloReceived = true;
                    LayoutPacketReceived?.Invoke(this, packet);
                }
                else if (IsLayoutPacket(packet.Kind))
                {
                    if (string.IsNullOrWhiteSpace(RemoteDeviceId) || RemoteDeviceId == packet.DeviceId) ReadIdentity(packet);
                    LayoutPacketReceived?.Invoke(this, packet);
                }
                else if (IsControlPacket(packet.Kind))
                {
                    ControlPacketReceived?.Invoke(this, packet);
                }
                else if (IsFileTransferPacket(packet.Kind))
                {
                    if (FileTransferPacketReceived is { } handler) await handler(this, packet).ConfigureAwait(false);
                }
                else if (packet.Kind == InputPacketKind.Clipboard)
                {
                    ClipboardPacketReceived?.Invoke(this, packet);
                }
                else if (IsInputPacket(packet.Kind))
                {
                    InputPacketReceived?.Invoke(this, packet);
                }
            }
        }
        catch (Exception) when (_disposed || !ReferenceEquals(_protocol, protocol)) { return; }
        catch (Exception ex)
        {
            HostLogger.Warn($"Read loop failed for {_node.Name}: {ex.Message}");
        }

        if (!_disposed && ReferenceEquals(_protocol, protocol))
        {
            HostLogger.Warn($"Read loop ended for {_node.Name}; marking connection dead.");
            OnConnectionDead();
        }
    }

    private void ReadIdentity(InputPacket packet)
    {
        if (!string.IsNullOrWhiteSpace(packet.DeviceId)) RemoteDeviceId = packet.DeviceId;
        if (!string.IsNullOrWhiteSpace(packet.DeviceName)) RemoteDeviceName = packet.DeviceName;
        if (!string.IsNullOrWhiteSpace(packet.Platform)) RemotePlatform = packet.Platform;
        if (packet.DeviceIndex > 0) RemoteDeviceIndex = packet.DeviceIndex;
        RemoteLayoutVersion = packet.LayoutVersion;
        RemoteLayoutHash = packet.LayoutHash;
        if (packet.Capabilities is { Length: > 0 })
            RemoteCapabilities = new(packet.Capabilities.Where(item => !string.IsNullOrWhiteSpace(item)), StringComparer.OrdinalIgnoreCase);
        if (packet.ScreenWidth > 0 && packet.ScreenHeight > 0)
            RemoteScreenSize = new Size(packet.ScreenWidth, packet.ScreenHeight);
    }

    private void OnConnectionDead()
    {
        lock (_connectionLock)
        {
            if (_disposed || _protocol is null) return;
            HostLogger.Warn($"Connection ended: inbound={_acceptedInbound}, state={State}.");
            DetachProtocol();
            if (_acceptedInbound || !_paired) NotifyState(SessionState.Disconnected);
            else StartReconnect();
        }
    }

    private void DetachProtocol()
    {
        lock (_motionLock)
        {
            _motionReady = null;
            _pendingMouseDeltaX = _pendingMouseDeltaY = 0;
        }
        _sendCts?.Cancel();
        PendingChallenge = null;
        _acceptChallenge = "";
        _inputChannel.Writer.TryComplete();
        _controlChannel.Writer.TryComplete();
        _fileChannel.Writer.TryComplete();
        _ = StopBinaryInputAsync().AsTask();
        if (_protocol is { } protocol)
        {
            _protocol = null;
            protocol.ConnectionDead -= OnConnectionDead;
            _ = protocol.DisposeAsync().AsTask();
        }
    }

    private void StartReconnect()
    {
        if (_reconnectTask is { IsCompleted: false }) return;
        _reconnectCts?.Dispose();
        _reconnectCts = new CancellationTokenSource();
        _reconnectTask = ReconnectLoopAsync(_reconnectCts.Token);
    }

    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                _reconnectAttempt++;
                NotifyState(SessionState.Reconnecting);

                int delaySeconds = Math.Min(1 << Math.Min(_reconnectAttempt - 1, 5), 30);
                try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                try
                {
                    await ConnectAsync(ct).ConfigureAwait(false);
                    if (!await WaitForHelloAsync(ct).ConfigureAwait(false) || string.IsNullOrWhiteSpace(PendingChallenge))
                        throw new IOException("配对握手超时。");
                    if (_node.DeviceId != _node.Id && !string.IsNullOrEmpty(RemoteDeviceId) && _node.DeviceId != RemoteDeviceId)
                        throw new IOException("设备身份已变更，请手动重新配对。");
                    await SendAuthAsync(PendingChallenge).ConfigureAwait(false);
                    if (State == SessionState.Active) return;
                }
                catch when (!ct.IsCancellationRequested) { DetachProtocol(); }
            }
        }
        finally
        {
            _reconnectTask = null;
            if (!_disposed && !ct.IsCancellationRequested && State != SessionState.Active && _protocol is null) StartReconnect();
        }
    }

    private async Task<bool> WaitForHelloAsync(CancellationToken ct)
    {
        for (int i = 0; i < 30 && !ct.IsCancellationRequested; i++)
        {
            if (PendingChallenge is not null) return true;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        return false;
    }

    private void NotifyState(SessionState state)
    {
        if (state == SessionState.Active && _sendCts is { IsCancellationRequested: false } source)
            StartMouseFlushThread(source.Token);
        State = state;
        StateChanged?.Invoke(this, state);
    }

    private async Task TryStartBinaryInputAsync(string challenge)
    {
        if (!_useBinaryInput || _useTls || !_supportsBinaryInput || _binaryInputVersion != 1 ||
            RemoteCapabilities.Contains("duplex-control") || RemoteCapabilities.Contains("control-lock") ||
            string.IsNullOrWhiteSpace(challenge)) return;

        await StopBinaryInputAsync().ConfigureAwait(false);
        _binaryInput = await BinaryInputChannel.ConnectAsync(
            _node.Host,
            _node.Port,
            challenge,
            _sendCts?.Token ?? CancellationToken.None).ConfigureAwait(false);

        HostLogger.Info(_binaryInput is null
            ? $"Binary input unavailable for {_node.Name}; falling back to JSON input."
            : $"Binary input channel active for {_node.Name} on port {_node.Port + 1}.");
    }

    private async ValueTask StopBinaryInputAsync()
    {
        if (_binaryInput is null) return;
        BinaryInputChannel binaryInput = _binaryInput;
        _binaryInput = null;
        await binaryInput.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_connectionLock)
        {
            if (_disposed) return;
            _disposed = true;
            _reconnectCts?.Cancel();
            DetachProtocol();
            NotifyState(SessionState.Disconnected);
        }
        if (_sendLoopTask is not null) await _sendLoopTask.ConfigureAwait(false);
        _reconnectCts?.Dispose();
        _sendCts?.Dispose();
    }

    private void WritePacket(InputPacket packet)
    {
        bool written;
        if (IsInputPacket(packet.Kind) || IsControlPacket(packet.Kind))
            written = _inputChannel.Writer.TryWrite(packet);
        else
            written = _controlChannel.Writer.TryWrite(packet);
        if (written) _sendSignal.Release();
    }

    private static bool IsFileTransferPacket(InputPacketKind kind) => kind is
        InputPacketKind.FileTransferStart or
        InputPacketKind.FileTransferChunk or
        InputPacketKind.FileTransferEnd or
        InputPacketKind.FileTransferCancel or
        InputPacketKind.FileDragPreviewStart or
        InputPacketKind.FileDragPreviewMove or
        InputPacketKind.FileDragPreviewDrop or
        InputPacketKind.FileDragPreviewCancel or
        InputPacketKind.FileDragPreviewConsumed;

    private static bool IsLayoutPacket(InputPacketKind kind) => kind is
        InputPacketKind.LayoutSyncRequest or
        InputPacketKind.LayoutSync or
        InputPacketKind.LayoutAck or
        InputPacketKind.LayoutConflict;

    private static bool IsControlPacket(InputPacketKind kind) => kind is
        InputPacketKind.ControlAcquire or
        InputPacketKind.ControlGranted or
        InputPacketKind.ControlDenied or
        InputPacketKind.ControlRelease or
        InputPacketKind.ControlHeartbeat;

    private static bool IsInputPacket(InputPacketKind kind) => kind is
        InputPacketKind.MouseMove or
        InputPacketKind.MouseButton or
        InputPacketKind.MouseWheel or
        InputPacketKind.Key or
        InputPacketKind.Release;

    private Task QueueControlPacketAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            if (_controlChannel.Writer.TryWrite(packet))
            {
                _sendSignal.Release();
            }
        }

        return Task.CompletedTask;
    }
}
