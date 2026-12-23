using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class AgentRuntimeStatus
{
    private readonly object _sync = new();
    private readonly InputDiagnostics _diagnostics;
    private string _lastMessage = "正在启动";
    private string _lastError = "";
    private string _fileTransferMessage = "空闲";
    private string _clipboardMessage = "空闲";
    private string _hostMessage = "空闲";
    private string _inputHelperMessage = "等待输入助手";
    private bool _inputHelperReady;

    public AgentRuntimeStatus(int port, bool useTls, InputDiagnostics diagnostics)
    {
        Port = port;
        UseTls = useTls;
        _diagnostics = diagnostics;
        StartedAt = DateTimeOffset.Now;
    }

    public int Port { get; }
    public bool UseTls { get; }
    public DateTimeOffset StartedAt { get; }

    public string InjectorName { get; private set; } = "Unknown";
    public bool InjectorCapable { get; private set; }
    public string ControlPanelUrl { get; private set; } = "";
    public bool IsConnected { get; private set; }
    public bool IsAuthenticated { get; private set; }
    public string RemoteEndpoint { get; private set; } = "";
    public string PairingToken { get; private set; } = "";
    public string TlsFingerprint { get; private set; } = "";
    public InputPacketKind? LastPacketKind { get; private set; }
    public DateTimeOffset? LastPacketAt { get; private set; }
    public DateTimeOffset? LastConnectedAt { get; private set; }
    private long _packetCount;

    public void SetInjectorHealth(string name, bool capable)
    {
        lock (_sync)
        {
            InjectorName = name;
            InjectorCapable = capable;
            _lastMessage = capable ? "输入注入自检通过" : "需要授予 macOS 输入权限";
        }
    }

    public void SetControlPanelUrl(string url)
    {
        lock (_sync)
        {
            ControlPanelUrl = url;
        }
    }

    public void ClientConnected(string endpoint)
    {
        lock (_sync)
        {
            IsConnected = true;
            IsAuthenticated = false;
            RemoteEndpoint = endpoint;
            PairingToken = "";
            TlsFingerprint = "";
            Interlocked.Exchange(ref _packetCount, 0);
            LastPacketKind = null;
            LastPacketAt = null;
            LastConnectedAt = DateTimeOffset.Now;
            _lastMessage = $"已连接：{endpoint}";
            _lastError = "";
        }
    }

    public void TlsEstablished(string? fingerprint)
    {
        lock (_sync)
        {
            TlsFingerprint = fingerprint ?? "";
            _lastMessage = "TLS 已建立";
        }
    }

    public void PairingTokenIssued(string token)
    {
        lock (_sync)
        {
            PairingToken = token;
            IsAuthenticated = false;
            _lastMessage = "等待 Host 确认配对码";
        }
    }

    public void Authenticated(string endpoint)
    {
        lock (_sync)
        {
            IsAuthenticated = true;
            RemoteEndpoint = endpoint;
            PairingToken = "";
            _lastMessage = $"已认证：{endpoint}";
        }
    }

    public void PacketReceived(InputPacketKind kind)
    {
        Interlocked.Increment(ref _packetCount);

        if (kind is InputPacketKind.MouseMove)
        {
            return;
        }

        lock (_sync)
        {
            LastPacketKind = kind;
            LastPacketAt = DateTimeOffset.Now;
            if (kind is not InputPacketKind.MouseMove)
            {
                _lastMessage = $"收到输入：{kind}";
            }
        }
    }

    public void ClientDisconnected(string reason)
    {
        lock (_sync)
        {
            IsConnected = false;
            IsAuthenticated = false;
            RemoteEndpoint = "";
            PairingToken = "";
            TlsFingerprint = "";
            _lastMessage = string.IsNullOrWhiteSpace(reason) ? "已断开连接" : reason;
        }
    }

    public void SetError(string message)
    {
        lock (_sync)
        {
            _lastError = message;
            _lastMessage = message;
        }
    }

    public void SetFileTransferMessage(string message)
    {
        lock (_sync)
        {
            _fileTransferMessage = message;
        }
    }

    public void SetClipboardMessage(string message)
    {
        lock (_sync)
        {
            _clipboardMessage = message;
        }
    }

    public void SetHostMessage(string message)
    {
        lock (_sync)
        {
            _hostMessage = message;
        }
    }

    public void SetInputHelper(bool ready, string message)
    {
        lock (_sync)
        {
            if (_inputHelperReady == ready && _inputHelperMessage == message) return;
            _inputHelperReady = ready;
            _inputHelperMessage = message;
            MacProtocolLog.Write($"host-input ready={ready} status={message}");
        }
    }

    public AgentStatusSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new AgentStatusSnapshot(
                Port,
                UseTls,
                StartedAt,
                InjectorName,
                InjectorCapable,
                MacAccessibilityPermission.IsTrusted(),
                _inputHelperReady,
                _inputHelperMessage,
                ControlPanelUrl,
                IsConnected,
                IsAuthenticated,
                RemoteEndpoint,
                PairingToken,
                TlsFingerprint,
                Interlocked.Read(ref _packetCount),
                LastPacketKind,
                LastPacketAt,
                LastConnectedAt,
                _lastMessage,
                _lastError,
                _diagnostics.Summary,
                _fileTransferMessage,
                _clipboardMessage,
                _hostMessage);
        }
    }
}

internal sealed record AgentStatusSnapshot(
    int Port,
    bool UseTls,
    DateTimeOffset StartedAt,
    string InjectorName,
    bool InjectorCapable,
    bool AccessibilityTrusted,
    bool InputHelperReady,
    string InputHelperMessage,
    string ControlPanelUrl,
    bool IsConnected,
    bool IsAuthenticated,
    string RemoteEndpoint,
    string PairingToken,
    string TlsFingerprint,
    long PacketCount,
    InputPacketKind? LastPacketKind,
    DateTimeOffset? LastPacketAt,
    DateTimeOffset? LastConnectedAt,
    string LastMessage,
    string LastError,
    string Diagnostics,
    string FileTransferMessage,
    string ClipboardMessage,
    string HostMessage);
