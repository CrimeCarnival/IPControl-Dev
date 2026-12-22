using System.Net;
using System.Net.Sockets;
using IPControl.Shared;

namespace IPControl.Host;

internal sealed class WinAgentServer : IAsyncDisposable
{
    private readonly int _port;
    private readonly bool _useTls;
    private readonly int _mouseHz;
    private readonly bool _useBinaryInput;
    private readonly Func<IPEndPoint, ScreenNode> _createNode;
    private readonly Func<InputPacket> _createHello;
    private readonly Action<RemoteDeviceSession> _sessionAccepted;
    private readonly Action<string> _statusChanged;
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _listenTask;
    private Task? _advertiseTask;

    public WinAgentServer(
        int port,
        bool useTls,
        int mouseHz,
        bool useBinaryInput,
        Func<IPEndPoint, ScreenNode> createNode,
        Func<InputPacket> createHello,
        Action<RemoteDeviceSession> sessionAccepted,
        Action<string> statusChanged)
    {
        _port = port;
        _useTls = useTls;
        _mouseHz = mouseHz;
        _useBinaryInput = useBinaryInput;
        _createNode = createNode;
        _createHello = createHello;
        _sessionAccepted = sessionAccepted;
        _statusChanged = statusChanged;
    }

    public int Port => _port;
    public bool UseTls => _useTls;

    public void Start()
    {
        if (_listenTask is { IsCompleted: false }) return;
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        _listenTask = Task.Run(() => ListenAsync(_cts.Token));
        _advertiseTask = Task.Run(() => DiscoveryService.AdvertiseAsync(_port, "Win Host+Agent", _cts.Token, _createHello()));
        _statusChanged($"Win Agent 已监听端口 {_port}。");
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener!.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                _statusChanged($"Win Agent 接入监听失败：{ex.Message}");
                continue;
            }

            _ = Task.Run(() => AcceptSessionAsync(tcp, cancellationToken), cancellationToken);
        }
    }

    private async Task AcceptSessionAsync(TcpClient tcp, CancellationToken cancellationToken)
    {
        IPEndPoint endpoint = tcp.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0);
        RemoteDeviceSession? session = null;
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            session = new RemoteDeviceSession(_createNode(endpoint), _useTls, _mouseHz, _useBinaryInput);
            await session.AcceptAsync(tcp, _createHello(), _sessionAccepted, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            _statusChanged($"接受 {endpoint.Address} 连接失败：{ex.Message}");
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _listener?.Stop();
        if (_listenTask is not null)
        {
            try { await _listenTask.ConfigureAwait(false); } catch { }
        }
        if (_advertiseTask is not null)
        {
            try { await _advertiseTask.ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }
}
