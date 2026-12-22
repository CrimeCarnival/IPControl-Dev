using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime;
using System.Security.Cryptography;
using IPControl.Agent;
using IPControl.Shared;

// Take the lock before creating any helpers, updating layout or requesting permissions.
// Keep its handle alive across awaits. The OS releases it even after a crash.
using var instance = AcquireInstanceLock();
if (instance is null) return;

int port = args.Length > 0 && int.TryParse(args[0], out int parsedPort) ? parsedPort : 47477;
if (port is < 1 or > 65535)
{
    Console.Error.WriteLine($"Invalid IPControl port: {port}");
    Environment.ExitCode = 1;
    return;
}

using TcpListener listener = new(IPAddress.Any, port);
try
{
    listener.Start();
}
catch (SocketException ex)
{
    Console.Error.WriteLine($"Cannot listen on 0.0.0.0:{port}: {ex.Message}");
    Environment.ExitCode = 1;
    return;
}

GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
ThreadPool.SetMinThreads(16, 16);

bool useTls = Environment.GetEnvironmentVariable("IPCONTROL_USE_TLS") == "1";
InputDiagnostics diagnostics = new();
diagnostics.Start();
IInputInjector injector = InputInjectorFactory.Create(diagnostics);
AgentRuntimeStatus status = new(port, useTls, diagnostics);
(int screenWidth, int screenHeight) = PrimaryScreenInfo.GetPrimaryScreenSize();
MacDeviceIdentity identity = MacDeviceIdentity.LoadOrCreate();
MacLayoutService layoutService = new(identity, status, screenWidth, screenHeight);
MacControlLockService controlLock = new(identity, status);
MacInputSharingSettings inputSharingSettings = MacInputSharingSettings.Load();
AgentFileTransferService fileTransfers = new(status);
MacHostService hostService = new(status, layoutService, controlLock);
fileTransfers.ConfigureFallbackSender(
    (packet, cancellationToken) => hostService.SendPacketAsync(packet, cancellationToken),
    () => hostService.IsConnected);
MacClipboardSyncService clipboardSync = new(status, fileTransfers, hostService);
MacEdgeFileDropBridge edgeFileDropBridge = new(status, fileTransfers);
MacHostInputBridge hostInputBridge = new(hostService, layoutService, controlLock, status, inputSharingSettings);
MacNativeHostWindow? hostWindow = null;
MacStatusBarBridge? statusBarBridge = null;
ConcurrentDictionary<string, DateTimeOffset> authenticatedHosts = new();
ConcurrentDictionary<string, DateTimeOffset> binaryEligibleHosts = new();

hostService.PacketReceived += async (packet, cancellationToken) =>
{
    if (IsLayoutPacket(packet.Kind))
    {
        await layoutService.HandleLayoutPacketAsync(packet, cancellationToken).ConfigureAwait(false);
        return;
    }

    if (IsControlPacket(packet.Kind))
    {
        MacProtocolLog.Write($"duplex receive {packet.Kind} device={packet.DeviceId} target={packet.TargetDeviceId} session={packet.ControlSessionId}");
        InputPacket? response = controlLock.HandleIncoming(packet);
        if (response is not null)
        {
            MacProtocolLog.Write($"duplex send {response.Kind} target={response.TargetDeviceId} session={response.ControlSessionId} reason={response.Reason}");
            await hostService.SendPacketAsync(response, cancellationToken).ConfigureAwait(false);
        }
        return;
    }

    if (packet.Kind == InputPacketKind.Clipboard)
    {
        MacProtocolLog.Write($"duplex receive Clipboard kind={packet.ClipboardKind} textBase64Chars={packet.ClipboardTextBase64.Length} textChars={packet.ClipboardText.Length} transfer={packet.TransferId}");
        await clipboardSync.ApplyRemoteClipboardAsync(packet, cancellationToken).ConfigureAwait(false);
        return;
    }

    if (IsFileTransferPacket(packet.Kind))
    {
        if (packet.Kind is InputPacketKind.FileDragPreviewStart or InputPacketKind.FileDragPreviewDrop or InputPacketKind.FileTransferStart)
        {
            MacProtocolLog.Write($"duplex receive {packet.Kind} transfer={packet.TransferId} relative={packet.RelativePath} count={packet.FileCount} bytes={packet.TotalBytes}");
        }
        string endpoint = hostService.ConnectedDevice?.Name ?? "Host";
        await fileTransfers.EnqueueIncomingAsync(packet, endpoint, cancellationToken).ConfigureAwait(false);
        return;
    }

    if (IsRemoteInputPacket(packet.Kind))
    {
        bool accepted = controlLock.TryAcceptRemoteInput(packet);
        MacProtocolLog.Write($"duplex receive input {packet.Kind} accepted={accepted} device={packet.DeviceId} session={packet.ControlSessionId} target={packet.TargetDeviceId}");
        if (!accepted)
        {
            status.SetHostMessage($"已忽略冲突输入：{packet.Kind}");
            return;
        }

        SetInputStatus(packet);
        await injector.ApplyAsync(packet).ConfigureAwait(false);
        if (packet.Kind == InputPacketKind.Release)
        {
            controlLock.NotifyRemoteInputRelease();
        }
        return;
    }

    status.SetHostMessage($"收到远端包：{packet.Kind}");
};

Console.WriteLine($"IPControl Agent listening on 0.0.0.0:{port} (TLS: {(useTls ? "on" : "off")})");
Console.WriteLine($"Platform injector: {injector.Name}");

bool capable = await injector.ProbeAsync();
status.SetInjectorHealth(injector.Name, capable);
bool accessibilityTrusted = MacAccessibilityPermission.IsTrusted();
if (!capable || !accessibilityTrusted)
{
    Console.ForegroundColor = ConsoleColor.Yellow;
    if (!capable)
    {
        Console.WriteLine($"WARNING: The selected platform injector ({injector.Name}) reports that it cannot operate.");
    }
    if (!accessibilityTrusted)
    {
        Console.WriteLine("WARNING: Accessibility permission is not granted. Open System Settings > Privacy & Security > Accessibility and enable this app or terminal.");
        MacAccessibilityPermission.OpenSettings();
    }
    Console.ResetColor();
    Console.WriteLine();
}
else
{
    Console.WriteLine("Injector self-check passed.");
}

MacAgentControlPanel? controlPanel = MacAgentControlPanel.TryStart(status, fileTransfers, hostService, layoutService, inputSharingSettings);
if (controlPanel is not null)
{
    Console.WriteLine($"macOS control panel: {controlPanel.Url}");
    int quitting = 0;
    void QuitAll()
    {
        if (Interlocked.Exchange(ref quitting, 1) != 0) return;
        try { statusBarBridge?.Dispose(); } catch { }
        try { hostWindow?.Dispose(); } catch { }
        try { edgeFileDropBridge.Dispose(); } catch { }
        try { hostInputBridge.Dispose(); } catch { }
        try { controlLock.Dispose(); } catch { }
        Environment.Exit(0);
    }

    void OpenWindow()
    {
        if (hostWindow is null)
        {
            hostWindow = new MacNativeHostWindow(controlPanel.Url, QuitAll);
            hostWindow.Start();
            return;
        }

        hostWindow.Show();
    }

    void UploadFiles(IReadOnlyList<string> paths)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (!fileTransfers.HasConnectedHost)
                {
                    status.SetFileTransferMessage("请先连接并认证 Host 后再上传文件。");
                    return;
                }

                string transferId = "mac-menu-" + Guid.NewGuid().ToString("N");
                await fileTransfers.SendFilePoolPathsAsync(transferId, paths, 0, 0, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                status.SetFileTransferMessage("上传文件失败：" + ex.Message);
            }
        });
    }

    void CancelTransfers()
    {
        _ = Task.Run(fileTransfers.CancelAllTransfersAsync);
    }

    statusBarBridge = new MacStatusBarBridge(status, controlPanel.Url, OpenWindow, QuitAll, UploadFiles, CancelTransfers);
    statusBarBridge.Start();

    string? showWindow = Environment.GetEnvironmentVariable("IPCONTROL_SHOW_WINDOW");
    bool bundled = AppContext.BaseDirectory.TrimEnd('/').EndsWith(".app/Contents/MacOS", StringComparison.OrdinalIgnoreCase);
    if (showWindow == "1" || (showWindow is null && bundled && Environment.GetEnvironmentVariable("IPCONTROL_OPEN_UI") != "1"))
    {
        OpenWindow();
    }
    if (Environment.GetEnvironmentVariable("IPCONTROL_OPEN_UI") == "1")
    {
        controlPanel.OpenInBrowser();
    }
}
edgeFileDropBridge.Start();
hostInputBridge.Start();

CancellationTokenSource discoveryCts = new();
_ = DiscoveryService.AdvertiseAsync(
    port,
    injector.Name,
    screenWidth,
    screenHeight,
    identity.DeviceId,
    identity.DeviceName,
    identity.DeviceIndex,
    layoutService.LayoutVersion,
    layoutService.LayoutHash,
    identity.Capabilities,
    discoveryCts.Token);
Console.WriteLine($"Broadcasting presence on LAN for auto-discovery ({screenWidth} x {screenHeight}).");

Task acceptLoopTask = Task.Run(AcceptLoopAsync);
await acceptLoopTask.ConfigureAwait(false);

async Task AcceptLoopAsync()
{
    while (true)
    {
        TcpClient client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
        client.NoDelay = true;
        client.ReceiveBufferSize = 16 * 1024;
        client.SendBufferSize = 16 * 1024;
        _ = Task.Run(async () =>
        {
            string endpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
            string remoteAddress = GetRemoteAddress(client);

            if (!useTls && BinaryInputProtocol.IsLikelyBinaryChannel(client))
            {
                bool authenticatedBinary =
                    authenticatedHosts.TryGetValue(remoteAddress, out DateTimeOffset authenticatedAt) &&
                    DateTimeOffset.UtcNow - authenticatedAt <= TimeSpan.FromHours(8);
                bool pendingBinary =
                    binaryEligibleHosts.TryGetValue(remoteAddress, out DateTimeOffset eligibleAt) &&
                    DateTimeOffset.UtcNow - eligibleAt <= TimeSpan.FromMinutes(2);
                if (!authenticatedBinary && !pendingBinary)
                {
                    Console.WriteLine($"Rejected binary input channel from unauthenticated host: {endpoint}");
                    client.Dispose();
                    return;
                }

                Console.WriteLine($"Binary input channel connected: {endpoint}");
                status.SetHostMessage($"二进制输入通道已连接：{endpoint}");
                try
                {
                    await BinaryInputProtocol.RunAsync(client, injector, controlLock, status, diagnostics).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Binary input channel disconnected {endpoint}: {ex.Message}");
                    status.SetError($"Binary input disconnected: {endpoint}: {ex.Message}");
                }
                finally
                {
                    client.Dispose();
                }
                return;
            }

            Console.WriteLine($"Connected: {endpoint}");
            MacProtocolLog.Write($"json connected endpoint={endpoint}");
            status.ClientConnected(endpoint);

            LineProtocol protocol = new(client, useTls);
            try
            {
                await protocol.InitializeAsync(isHost: false).ConfigureAwait(false);
                if (useTls)
                {
                    string? fp = protocol.GetRemoteCertificateFingerprint();
                    Console.WriteLine($"TLS established. Remote cert fingerprint: {fp ?? "unknown"}");
                    status.TlsEstablished(fp);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"TLS handshake failed with {endpoint}: {ex.Message}");
                status.SetError($"TLS handshake failed with {endpoint}: {ex.Message}");
                status.ClientDisconnected($"TLS handshake failed: {endpoint}");
                await protocol.DisposeAsync().ConfigureAwait(false);
                return;
            }

            string challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            Console.WriteLine($"Pairing token: {challenge}");
            MacProtocolLog.Write($"send Hello endpoint={endpoint} device={identity.DeviceId} capabilities={string.Join(",", identity.Capabilities)}");
            Console.WriteLine("Verify this token on the Host. The Host must confirm before input is accepted.");
            status.PairingTokenIssued(challenge);
            binaryEligibleHosts[remoteAddress] = DateTimeOffset.UtcNow;

            await protocol.SendAsync(layoutService.CreateHello(
                challenge,
                protocol.GetRemoteCertificateFingerprint() ?? "",
                screenWidth,
                screenHeight,
                !useTls,
                BinaryInputProtocol.Version)).ConfigureAwait(false);

            bool authenticated = false;
            IDisposable? layoutSender = null;
            protocol.ConnectionDead += () => status.SetError($"Connection heartbeat timed out: {endpoint}");
            protocol.StartHeartbeat();

            void MarkAuthenticated(string reason)
            {
                authenticated = true;
                authenticatedHosts[remoteAddress] = DateTimeOffset.UtcNow;
                binaryEligibleHosts[remoteAddress] = DateTimeOffset.UtcNow;
                fileTransfers.SetProtocol(protocol, endpoint);
                clipboardSync.SetProtocol(protocol);
                Console.WriteLine($"Authenticated: {endpoint} ({reason})");
                MacProtocolLog.Write($"authenticated endpoint={endpoint} reason={reason}");
                status.Authenticated(endpoint);
                status.SetHostMessage(reason);
                _ = Task.Run(async () =>
                {
                    await hostService.DiscoverAndAttachDuplexAsync(
                        protocol,
                        remoteAddress,
                        port,
                        CancellationToken.None).ConfigureAwait(false);
                    await Task.Delay(300).ConfigureAwait(false);
                    if (!hostService.HasDuplexSession)
                    {
                        await hostService.EnsureConnectedAsync(remoteAddress, port, CancellationToken.None).ConfigureAwait(false);
                    }
                });
            }

            if (IsLegacyLanAutoAuthAllowed(remoteAddress))
            {
                MarkAuthenticated($"局域网可信设备 {remoteAddress} 已自动认证");
            }

            try
            {
                await foreach (InputPacket packet in protocol.ReadPacketsAsync())
                {
                    if (!authenticated)
                    {
                        string receivedToken = FirstNonEmpty(packet.Challenge, packet.PairingToken, packet.Text);
                        MacProtocolLog.Write($"receive before-auth {packet.Kind} endpoint={endpoint}");
                        if (packet.Kind == InputPacketKind.Auth &&
                            string.Equals(receivedToken, challenge, StringComparison.OrdinalIgnoreCase))
                        {
                            MarkAuthenticated("已通过配对码认证");
                            continue;
                        }

                        if (packet.Kind != InputPacketKind.Auth && IsLegacyLanAutoAuthAllowed(remoteAddress))
                        {
                            MarkAuthenticated($"兼容旧 Host：局域网 {remoteAddress} 未发 Auth，已自动认证");
                        }
                        else
                        {
                            Console.WriteLine($"Ignored unauthenticated packet: {packet.Kind}");
                            status.SetHostMessage(packet.Kind == InputPacketKind.Auth
                                ? $"认证失败：收到 token={MaskToken(receivedToken)}，期望 token={challenge}"
                                : $"配对中：已忽略未认证包 {packet.Kind}");
                            continue;
                        }
                    }

                    diagnostics.PacketReceived();
                    status.PacketReceived(packet.Kind);
                    hostService.AttachDuplexSession(protocol, packet, remoteAddress, port);
                    if (IsLayoutPacket(packet.Kind))
                    {
                        if (layoutSender is null && !string.IsNullOrWhiteSpace(packet.DeviceId) && packet.DeviceId != layoutService.DeviceId)
                        {
                            layoutSender = layoutService.RegisterSender((outgoing, ct) => protocol.SendAsync(outgoing, ct), packet.DeviceId);
                        }

                        InputPacket? response = await layoutService.HandleLayoutPacketAsync(packet, CancellationToken.None).ConfigureAwait(false);
                        if (response is not null)
                        {
                            await protocol.SendAsync(response).ConfigureAwait(false);
                        }
                        continue;
                    }

                    if (IsControlPacket(packet.Kind))
                    {
                        MacProtocolLog.Write($"json receive {packet.Kind} device={packet.DeviceId} target={packet.TargetDeviceId} session={packet.ControlSessionId}");
                        InputPacket? response = controlLock.HandleIncoming(packet);
                        if (response is not null)
                        {
                            MacProtocolLog.Write($"json send {response.Kind} target={response.TargetDeviceId} session={response.ControlSessionId} reason={response.Reason}");
                            await protocol.SendAsync(response).ConfigureAwait(false);
                        }
                        continue;
                    }

                    if (packet.Kind == InputPacketKind.Clipboard)
                    {
                        MacProtocolLog.Write($"json receive Clipboard kind={packet.ClipboardKind} textBase64Chars={packet.ClipboardTextBase64.Length} textChars={packet.ClipboardText.Length} transfer={packet.TransferId}");
                        await clipboardSync.ApplyRemoteClipboardAsync(packet).ConfigureAwait(false);
                        continue;
                    }

                    if (IsFileTransferPacket(packet.Kind))
                    {
                        if (packet.Kind is InputPacketKind.FileDragPreviewStart or InputPacketKind.FileDragPreviewDrop or InputPacketKind.FileTransferStart)
                        {
                            MacProtocolLog.Write($"json receive {packet.Kind} transfer={packet.TransferId} relative={packet.RelativePath} count={packet.FileCount} bytes={packet.TotalBytes}");
                        }
                        await fileTransfers.EnqueueIncomingAsync(packet, endpoint).ConfigureAwait(false);
                        continue;
                    }

                    if (IsRemoteInputPacket(packet.Kind))
                    {
                        bool accepted = controlLock.TryAcceptRemoteInput(packet);
                        MacProtocolLog.Write($"json receive input {packet.Kind} accepted={accepted} device={packet.DeviceId} session={packet.ControlSessionId} target={packet.TargetDeviceId}");
                        if (!accepted)
                        {
                            status.SetHostMessage($"已忽略冲突输入：{packet.Kind}");
                            continue;
                        }
                    }

                    SetInputStatus(packet);
                    await injector.ApplyAsync(packet).ConfigureAwait(false);
                    if (packet.Kind == InputPacketKind.Release)
                    {
                        controlLock.NotifyRemoteInputRelease();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Disconnected {endpoint}: {ex.Message}");
                status.SetError($"Disconnected {endpoint}: {ex.Message}");
            }
            finally
            {
                status.ClientDisconnected($"Disconnected: {endpoint}");
                fileTransfers.ClearProtocol(protocol);
                clipboardSync.ClearProtocol(protocol);
                layoutSender?.Dispose();
                hostService.DetachDuplexSession(protocol);
                binaryEligibleHosts.TryRemove(remoteAddress, out _);
                await protocol.DisposeAsync().ConfigureAwait(false);
            }
        });
    }
}

static FileStream? AcquireInstanceLock()
{
    try
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "IPControl");
        Directory.CreateDirectory(directory);
        // Never unlink a live lock file. All copies and ports must share one inode.
        return File.Open(Path.Combine(directory, "agent.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"IPControl 已在运行或无法获取实例锁，已取消启动。{ex.Message}");
        Environment.ExitCode = 1;
        return null;
    }
}

static string GetRemoteAddress(TcpClient client)
{
    return client.Client.RemoteEndPoint is IPEndPoint endpoint
        ? endpoint.Address.ToString()
        : "";
}

static bool IsFileTransferPacket(InputPacketKind kind)
{
    return kind is InputPacketKind.FileDragPreviewStart or
        InputPacketKind.FileDragPreviewMove or
        InputPacketKind.FileDragPreviewDrop or
        InputPacketKind.FileDragPreviewConsumed or
        InputPacketKind.FileDragPreviewCancel or
        InputPacketKind.FileTransferStart or
        InputPacketKind.FileTransferChunk or
        InputPacketKind.FileTransferEnd or
        InputPacketKind.FileTransferCancel;
}

static bool IsRemoteInputPacket(InputPacketKind kind)
{
    return kind is InputPacketKind.MouseMove or
        InputPacketKind.MouseButton or
        InputPacketKind.MouseWheel or
        InputPacketKind.Key or
        InputPacketKind.Release;
}

void SetInputStatus(InputPacket packet)
{
    switch (packet.Kind)
    {
        case InputPacketKind.MouseButton:
            status.SetHostMessage($"收到鼠标按键：{packet.Button} {(packet.IsDown ? "按下" : "抬起")}");
            break;
        case InputPacketKind.Key:
            status.SetHostMessage($"收到键盘：VK={packet.KeyCode} Scan={packet.ScanCode} {(packet.IsDown ? "按下" : "抬起")}");
            break;
        case InputPacketKind.MouseWheel:
            status.SetHostMessage($"收到滚轮：{packet.WheelDelta}");
            break;
        case InputPacketKind.Release:
            status.SetHostMessage("收到释放控制");
            break;
    }
}

static string FirstNonEmpty(params string[] values)
{
    foreach (string value in values)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value.Trim();
        }
    }

    return "";
}

static string MaskToken(string token)
{
    if (string.IsNullOrWhiteSpace(token)) return "<空>";
    return token.Length <= 2 ? token : token[..Math.Min(2, token.Length)] + "***";
}

static bool IsLegacyLanAutoAuthAllowed(string remoteAddress)
{
    if (string.IsNullOrWhiteSpace(remoteAddress)) return false;
    if (remoteAddress == "127.0.0.1" || remoteAddress == "::1") return true;
    if (remoteAddress.StartsWith("10.", StringComparison.Ordinal)) return true;
    if (remoteAddress.StartsWith("192.168.", StringComparison.Ordinal)) return true;
    if (remoteAddress.StartsWith("172.", StringComparison.Ordinal))
    {
        string[] parts = remoteAddress.Split('.');
        return parts.Length > 1 && int.TryParse(parts[1], out int second) && second is >= 16 and <= 31;
    }

    return false;
}

static bool IsLayoutPacket(InputPacketKind kind) =>
    kind is InputPacketKind.LayoutSyncRequest or
        InputPacketKind.LayoutSync or
        InputPacketKind.LayoutAck or
        InputPacketKind.LayoutConflict;

static bool IsControlPacket(InputPacketKind kind) =>
    kind is InputPacketKind.ControlAcquire or
        InputPacketKind.ControlGranted or
        InputPacketKind.ControlDenied or
        InputPacketKind.ControlRelease or
        InputPacketKind.ControlHeartbeat;
