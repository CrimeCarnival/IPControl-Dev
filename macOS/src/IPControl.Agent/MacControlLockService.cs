using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class MacControlLockService : IDisposable
{
    private readonly MacDeviceIdentity _identity;
    private readonly AgentRuntimeStatus _status;
    private readonly object _sync = new();
    private readonly Timer _timer;
    private ControlMode _mode = ControlMode.Idle;
    private string _ownerDeviceId = "";
    private string _controlToken = "";
    private DateTimeOffset _lastHeartbeat = DateTimeOffset.UtcNow;
    private DateTimeOffset _localRequestAt = DateTimeOffset.MinValue;
    private bool _requiresGrant;

    public event Action? RemoteTookOver;

    public MacControlLockService(MacDeviceIdentity identity, AgentRuntimeStatus status)
    {
        _identity = identity;
        _status = status;
        _timer = new Timer(_ => CheckTimeout(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
    }

    public bool IsControlledByRemote
    {
        get { lock (_sync) return _mode == ControlMode.ControlledByRemote; }
    }

    public bool CanSendLocalInput
    {
        get { lock (_sync) return _mode is ControlMode.ControllingRemote; }
    }

    public string CurrentControlSessionId
    {
        get { lock (_sync) return _controlToken; }
    }

    public bool TryAcceptRemoteInput(InputPacket? packet = null)
    {
        bool remoteTookOver = false;
        lock (_sync)
        {
            if (_mode is ControlMode.Idle or ControlMode.PendingLocal or ControlMode.ControllingRemote)
            {
                if (_mode is ControlMode.PendingLocal or ControlMode.ControllingRemote)
                {
                    remoteTookOver = true;
                    _status.SetHostMessage("Win 输入接管，Mac 已切换为受控端");
                }
                _mode = ControlMode.ControlledByRemote;
                _ownerDeviceId = string.IsNullOrWhiteSpace(packet?.DeviceId) ? "legacy-remote" : packet.DeviceId;
                _controlToken = SessionId(packet);
            }

            if (_mode != ControlMode.ControlledByRemote)
            {
                MacProtocolLog.Write($"drop input kind={packet?.Kind} reason=busy mode={_mode} session={SessionId(packet)}");
                return false;
            }

            string incomingSession = SessionId(packet);
            if (!string.IsNullOrWhiteSpace(_controlToken) &&
                !string.IsNullOrWhiteSpace(incomingSession) &&
                !string.Equals(incomingSession, _controlToken, StringComparison.Ordinal))
            {
                MacProtocolLog.Write($"drop input kind={packet?.Kind} reason=session-mismatch incoming={incomingSession} expected={_controlToken}");
                _status.SetHostMessage($"已丢弃远端输入：会话不匹配 {packet?.Kind}");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(packet?.DeviceId) &&
                !string.IsNullOrWhiteSpace(_ownerDeviceId) &&
                _ownerDeviceId != "legacy-remote" &&
                !string.Equals(packet.DeviceId, _ownerDeviceId, StringComparison.Ordinal))
            {
                MacProtocolLog.Write($"drop input kind={packet.Kind} reason=device-mismatch incoming={packet.DeviceId} expected={_ownerDeviceId}");
                _status.SetHostMessage($"已丢弃远端输入：设备不匹配 {packet.Kind}");
                return false;
            }

            _lastHeartbeat = DateTimeOffset.UtcNow;
        }

        if (remoteTookOver)
        {
            RemoteTookOver?.Invoke();
        }
        return true;
    }

    public void SetPeerCapabilities(IEnumerable<string> capabilities)
    {
        lock (_sync)
        {
            _requiresGrant = capabilities.Contains("control-lock", StringComparer.OrdinalIgnoreCase) ||
                capabilities.Contains("duplex-control", StringComparer.OrdinalIgnoreCase);
        }
    }

    public void NotifyLocalActivity()
    {
        lock (_sync)
        {
            if (_mode != ControlMode.ControlledByRemote)
            {
                return;
            }

            // Physical Mac input should take effect immediately without ending the
            // remote control session. The next Win input can therefore continue
            // on the same connection and control token.
            _lastHeartbeat = DateTimeOffset.UtcNow;
            _status.SetHostMessage("Mac 本地输入中，远端控制会话保持");
        }
    }

    public InputPacket? TakeOverForLocalControl()
    {
        lock (_sync)
        {
            if (_mode != ControlMode.ControlledByRemote)
            {
                return null;
            }

            string token = _controlToken;
            _mode = ControlMode.Idle;
            _ownerDeviceId = "";
            _controlToken = "";
            _status.SetHostMessage("Mac 正在跨屏，已切换为本机控制");
            return new InputPacket
            {
                Kind = InputPacketKind.ControlRelease,
                DeviceId = _identity.DeviceId,
                DeviceName = _identity.DeviceName,
                DeviceIndex = _identity.DeviceIndex,
                ControlToken = token,
                ControlSessionId = token,
                Reason = "local-edge-takeover"
            };
        }
    }

    public void NotifyRemoteInputRelease()
    {
        lock (_sync)
        {
            if (_mode == ControlMode.ControlledByRemote)
            {
                _mode = ControlMode.Idle;
                _ownerDeviceId = "";
                _controlToken = "";
                _status.SetHostMessage("远端输入已释放");
            }
        }
    }

    public InputPacket? TryCreateAcquirePacket()
    {
        string token = Guid.NewGuid().ToString("N");
        lock (_sync)
        {
            if (_mode is not ControlMode.Idle)
            {
                return null;
            }

            _mode = ControlMode.PendingLocal;
            _ownerDeviceId = _identity.DeviceId;
            _controlToken = token;
            _localRequestAt = DateTimeOffset.UtcNow;
            _lastHeartbeat = DateTimeOffset.UtcNow;
        }

        return new InputPacket
        {
            Kind = InputPacketKind.ControlAcquire,
            DeviceId = _identity.DeviceId,
            DeviceName = _identity.DeviceName,
            DeviceIndex = _identity.DeviceIndex,
            ControlToken = token,
            ControlSessionId = token
        };
    }

    public InputPacket? TryReleaseLocal(string? expectedSession = null)
    {
        string token;
        lock (_sync)
        {
            if (_mode is not (ControlMode.PendingLocal or ControlMode.ControllingRemote) ||
                expectedSession is not null && _controlToken != expectedSession) return null;
            token = _controlToken;
            _mode = ControlMode.Idle;
            _ownerDeviceId = "";
            _controlToken = "";
        }

        return new InputPacket
        {
            Kind = InputPacketKind.ControlRelease,
            DeviceId = _identity.DeviceId,
            DeviceName = _identity.DeviceName,
            DeviceIndex = _identity.DeviceIndex,
            ControlToken = token,
            ControlSessionId = token
        };
    }

    public InputPacket? CreateHeartbeatPacket()
    {
        lock (_sync)
        {
            if (_mode != ControlMode.ControllingRemote) return null;
            return new InputPacket
            {
                Kind = InputPacketKind.ControlHeartbeat,
                DeviceId = _identity.DeviceId,
                DeviceName = _identity.DeviceName,
                DeviceIndex = _identity.DeviceIndex,
                ControlToken = _controlToken,
                ControlSessionId = _controlToken
            };
        }
    }

    public InputPacket? HandleIncoming(InputPacket packet)
    {
        return packet.Kind switch
        {
            InputPacketKind.ControlAcquire => HandleAcquire(packet),
            InputPacketKind.ControlGranted => HandleGranted(packet),
            InputPacketKind.ControlDenied => HandleDenied(packet),
            InputPacketKind.ControlRelease => HandleRelease(packet),
            InputPacketKind.ControlHeartbeat => HandleHeartbeat(packet),
            _ => null
        };
    }

    private InputPacket HandleAcquire(InputPacket packet)
    {
        string remoteId = string.IsNullOrWhiteSpace(packet.DeviceId) ? "legacy-remote" : packet.DeviceId;
        bool remoteTookOver = false;
        InputPacket response;
        MacProtocolLog.Write($"receive ControlAcquire device={remoteId} target={packet.TargetDeviceId} session={SessionId(packet)}");
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(packet.TargetDeviceId) &&
                !string.Equals(packet.TargetDeviceId, _identity.DeviceId, StringComparison.Ordinal))
            {
                response = Deny(packet, "invalid-target");
                MacProtocolLog.Write($"send ControlDenied reason=invalid-target target={packet.TargetDeviceId} expected={_identity.DeviceId} session={SessionId(packet)}");
                return response;
            }

            if (string.IsNullOrWhiteSpace(SessionId(packet)))
            {
                response = Deny(packet, "missing-session");
                MacProtocolLog.Write($"send ControlDenied reason=missing-session device={remoteId}");
                return response;
            }

            if (_mode is ControlMode.Idle or ControlMode.ControllingRemote)
            {
                if (_mode == ControlMode.ControllingRemote)
                {
                    remoteTookOver = true;
                    _status.SetHostMessage($"Win 请求接管，Mac 已停止控制远端：{packet.DeviceName}");
                }
                _mode = ControlMode.ControlledByRemote;
                _ownerDeviceId = remoteId;
                _controlToken = SessionId(packet);
                _lastHeartbeat = DateTimeOffset.UtcNow;
                _status.SetHostMessage($"控制权已授予：{packet.DeviceName}");
                response = Grant(packet);
                MacProtocolLog.Write($"send ControlGranted target={packet.DeviceId} session={SessionId(packet)}");
            }
            else if (_mode == ControlMode.PendingLocal)
            {
                int winner = string.CompareOrdinal(_identity.DeviceId, remoteId);
                if (winner < 0)
                {
                    response = Deny(packet, "simultaneous-request");
                    MacProtocolLog.Write($"send ControlDenied reason=simultaneous-request target={packet.DeviceId} session={SessionId(packet)}");
                    return response;
                }

                _mode = ControlMode.ControlledByRemote;
                _ownerDeviceId = remoteId;
                _controlToken = SessionId(packet);
                _lastHeartbeat = DateTimeOffset.UtcNow;
                remoteTookOver = true;
                response = Grant(packet);
                MacProtocolLog.Write($"send ControlGranted target={packet.DeviceId} session={SessionId(packet)} after-simultaneous");
            }
            else
            {
                response = Deny(packet, "busy");
                MacProtocolLog.Write($"send ControlDenied reason=busy mode={_mode} target={packet.DeviceId} session={SessionId(packet)}");
                return response;
            }
        }

        if (remoteTookOver)
        {
            RemoteTookOver?.Invoke();
        }
        return response;
    }

    private InputPacket? HandleGranted(InputPacket packet)
    {
        lock (_sync)
        {
            if (_mode is not ControlMode.PendingLocal || !MatchesLocalSession(packet))
            {
                return null;
            }

            _mode = ControlMode.ControllingRemote;
            _ownerDeviceId = _identity.DeviceId;
            if (!string.IsNullOrWhiteSpace(SessionId(packet)))
            {
                _controlToken = SessionId(packet);
            }
            _lastHeartbeat = DateTimeOffset.UtcNow;
            _status.SetHostMessage("已获得远端控制权");
            return null;
        }
    }

    private bool MatchesLocalSession(InputPacket packet) =>
        (string.IsNullOrWhiteSpace(packet.TargetDeviceId) || packet.TargetDeviceId == _identity.DeviceId) &&
        !string.IsNullOrEmpty(_controlToken) && SessionId(packet) == _controlToken;

    private InputPacket? HandleDenied(InputPacket packet)
    {
        lock (_sync)
        {
            if (_mode is not (ControlMode.PendingLocal or ControlMode.ControllingRemote) || !MatchesLocalSession(packet))
                return null;
            _mode = ControlMode.Idle;
            _ownerDeviceId = "";
            _controlToken = "";
            _status.SetHostMessage($"远端拒绝控制：{packet.Reason}");
        }
        RemoteTookOver?.Invoke();
        return null;
    }

    private InputPacket? HandleRelease(InputPacket packet)
    {
        bool returnToMac;
        lock (_sync)
        {
            returnToMac = _mode is ControlMode.PendingLocal or ControlMode.ControllingRemote;
            if (returnToMac)
            {
                if (!MatchesLocalSession(packet)) return null;
            }
            else
            {
                if (_mode != ControlMode.ControlledByRemote ||
                    !string.IsNullOrWhiteSpace(packet.DeviceId) && packet.DeviceId != _ownerDeviceId ||
                    !string.IsNullOrWhiteSpace(_controlToken) && _controlToken != SessionId(packet)) return null;
            }

            _mode = ControlMode.Idle;
            _ownerDeviceId = "";
            _controlToken = "";
            _status.SetHostMessage("控制锁已释放");
            MacProtocolLog.Write($"receive ControlRelease localReturn={returnToMac}");
        }
        if (returnToMac) RemoteTookOver?.Invoke();
        return null;
    }

    private InputPacket? HandleHeartbeat(InputPacket packet)
    {
        lock (_sync)
        {
            if (_mode == ControlMode.ControlledByRemote &&
                (string.IsNullOrWhiteSpace(packet.DeviceId) || packet.DeviceId == _ownerDeviceId))
            {
                _lastHeartbeat = DateTimeOffset.UtcNow;
                MacProtocolLog.Write($"receive ControlHeartbeat session={SessionId(packet)} device={packet.DeviceId}");
            }
            return null;
        }
    }

    private InputPacket Grant(InputPacket packet) => new()
    {
        Kind = InputPacketKind.ControlGranted,
        DeviceId = _identity.DeviceId,
        DeviceName = _identity.DeviceName,
        DeviceIndex = _identity.DeviceIndex,
        ControlToken = SessionId(packet),
        ControlSessionId = SessionId(packet),
        TargetDeviceId = packet.DeviceId,
        ControlOwnerDeviceId = packet.DeviceId
    };

    private InputPacket Deny(InputPacket packet, string reason) => new()
    {
        Kind = InputPacketKind.ControlDenied,
        DeviceId = _identity.DeviceId,
        DeviceName = _identity.DeviceName,
        DeviceIndex = _identity.DeviceIndex,
        ControlToken = SessionId(packet),
        ControlSessionId = SessionId(packet),
        TargetDeviceId = packet.DeviceId,
        ControlOwnerDeviceId = _ownerDeviceId,
        Reason = reason
    };

    private static string SessionId(InputPacket? packet) =>
        packet is null
            ? ""
            : !string.IsNullOrWhiteSpace(packet.ControlSessionId) ? packet.ControlSessionId : packet.ControlToken;

    private void CheckTimeout()
    {
        lock (_sync)
        {
            if (_mode == ControlMode.ControlledByRemote &&
                DateTimeOffset.UtcNow - _lastHeartbeat > TimeSpan.FromSeconds(8))
            {
                _mode = ControlMode.Idle;
                _ownerDeviceId = "";
                _controlToken = "";
                _status.SetHostMessage("控制锁心跳超时，已释放");
            }

            if (_mode == ControlMode.PendingLocal && !_requiresGrant &&
                DateTimeOffset.UtcNow - _localRequestAt > TimeSpan.FromMilliseconds(500))
            {
                _mode = ControlMode.ControllingRemote;
                _status.SetHostMessage("远端未响应控制锁，按旧协议继续控制");
            }
        }
    }

    public void Dispose() => _timer.Dispose();

    private enum ControlMode
    {
        Idle,
        PendingLocal,
        ControllingRemote,
        ControlledByRemote
    }
}
