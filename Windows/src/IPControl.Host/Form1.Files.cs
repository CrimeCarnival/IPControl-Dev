using System.Collections.Specialized;
using IPControl.Shared;

namespace IPControl.Host;

public partial class Form1
{
    private async ValueTask OnSessionFileTransferPacketReceived(RemoteDeviceSession session, InputPacket packet)
    {
        string id = packet.TransferId;
        if (!Current(session) || string.IsNullOrWhiteSpace(id) || !MatchesPeer(session, packet) ||
            !string.IsNullOrWhiteSpace(packet.TargetDeviceId) && !SameId(packet.TargetDeviceId, _deviceId)) return;
        if (packet.Kind is not (InputPacketKind.FileTransferChunk or InputPacketKind.FileDragPreviewMove)
            && string.IsNullOrEmpty(packet.RelativePath))
            HostLogger.Info($"{packet.Kind} received: inbound={session.IsInbound}, batch={ShortId(id)}.");
        if (packet.Kind == InputPacketKind.FileDragPreviewConsumed)
        {
            BeginInvoke(() =>
            {
                if (_awaitingConsumption.GetValueOrDefault(id) == session)
                {
                    _awaitingConsumption.Remove(id);
                    SetFileStatus($"{session.Node.Name} 已取出文件。");
                }
            });
            return;
        }
        if (packet.Kind is InputPacketKind.FileDragPreviewCancel or InputPacketKind.FileTransferCancel)
        {
            BeginInvoke(() =>
            {
                if (_outgoingFileTransfers.TryGetValue(id, out var outgoing) && outgoing.Session == session)
                    outgoing.Cancellation.Cancel();
                if (_awaitingConsumption.GetValueOrDefault(id) == session) _awaitingConsumption.Remove(id);
                CancelReceive(session, id, false);
                SetFileStatus($"{session.Node.Name} 已取消传输。");
            });
            return;
        }
        if (packet.Kind == InputPacketKind.FileDragPreviewMove) return;
        bool preview = packet.Kind is InputPacketKind.FileDragPreviewStart or InputPacketKind.FileDragPreviewDrop;
        bool start = packet.Kind == InputPacketKind.FileTransferStart && string.IsNullOrEmpty(packet.RelativePath);
        if (preview || start)
        {
            if (_canceledReceives.ContainsKey((session, id))) return;
            if (_incomingFilePoolSessions.GetOrAdd(id, session) != session) return;
            if (!_pendingClipboardTransfers.ContainsKey(id))
                ShowReceivingFilePool(session, id, packet.FileNames);
            if (preview) return;
        }
        if (_incomingFilePoolSessions.GetValueOrDefault(id) != session) return;
        _receiveActivity[id] = Environment.TickCount64;
        await _fileTransferService.HandleIncomingAsync(session, packet).ConfigureAwait(false);
        if (start && _incomingFilePoolSessions.GetValueOrDefault(id) != session)
            _fileTransferService.CancelIncoming(session, id);
    }

    private readonly Dictionary<string, RemoteDeviceSession> _awaitingConsumption = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _receiveActivity = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(RemoteDeviceSession Session, string Id), long> _canceledReceives = [];

    private void OnTransferFailed(RemoteDeviceSession session, string id, string reason)
    {
        if (_allowExit) return;
        BeginInvoke(() =>
        {
            CancelReceive(session, id, true);
            SetFileStatus("接收失败");
            ReportError(reason);
        });
    }

    private void OnFileTransferCompleted(string transferId, IReadOnlyList<string> paths)
    {
        if (_allowExit) return;
        BeginInvoke(() =>
        {
            _receiveActivity.TryRemove(transferId, out _);
            bool clipboard = _pendingClipboardTransfers.TryRemove(transferId, out _);
            if (!_incomingFilePoolSessions.TryRemove(transferId, out var session) || !Current(session)) return;
            if (clipboard)
            {
                if (!_settings.SyncClipboard || !ApplyFileClipboard(paths)) return;
            }
            else ShowReceivedFilePool(session, transferId, paths);
            SetFileStatus($"已接收 {paths.Count} 个项目");
        });
    }

    private void ShowReceivedFilePool(RemoteDeviceSession session, string transferId, IReadOnlyList<string> paths)
    {
        IReadOnlyList<string> validPaths = paths.Where(path => File.Exists(path) || Directory.Exists(path)).ToArray();
        if (validPaths.Count == 0) return;

        ReceivedFilePoolWindow pool = GetOrCreateReceivedFilePool(session, transferId, validPaths);
        pool.SetReady(validPaths);
        UpdateStatus($"已接收 {session.Node.Name} 的文件：{validPaths.Count} 个项目。拖出文件池即可放置。");
    }

    private void ShowReceivingFilePool(RemoteDeviceSession session, string transferId, IReadOnlyList<string>? displayNames)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowReceivingFilePool(session, transferId, displayNames));
            return;
        }

        if (_incomingFilePoolSessions.GetValueOrDefault(transferId) != session) return;
        ReceivedFilePoolWindow pool = GetOrCreateReceivedFilePool(session, transferId, []);
        _receiveActivity[transferId] = Environment.TickCount64;
        UpdateDashboard();
        pool.SetReceiving(displayNames);
    }

    private ReceivedFilePoolWindow GetOrCreateReceivedFilePool(
        RemoteDeviceSession session,
        string transferId,
        IReadOnlyList<string> paths)
    {
        if (_incomingFilePoolWindows.TryGetValue(transferId, out ReceivedFilePoolWindow? existing) &&
            !existing.IsDisposed)
        {
            return existing;
        }

        ReceivedFilePoolWindow pool = new(session, transferId, paths);
        pool.CancelRequested += OnReceivedFilePoolCancelRequested;
        pool.FormClosed += (_, _) => _incomingFilePoolWindows.Remove(transferId);
        _incomingFilePoolWindows[transferId] = pool;
        pool.Show();
        return pool;
    }


    private void OnReceivedFilePoolCancelRequested(object? sender, FilePoolCancelRequestedEventArgs e)
    {
        CancelReceive(e.Session, e.TransferId, true);
        CloseReceivingFilePool(e.TransferId);
    }

    private void CancelReceive(RemoteDeviceSession session, string id, bool notify)
    {
        if (_incomingFilePoolSessions.GetValueOrDefault(id) != session) return;
        if (notify) _canceledReceives[(session, id)] = Environment.TickCount64;
        _incomingFilePoolSessions.TryRemove(id, out _);
        _pendingClipboardTransfers.TryRemove(id, out _);
        _receiveActivity.TryRemove(id, out _);
        _fileTransferService.CancelIncoming(session, id);
        if (notify) session.Enqueue(new InputPacket
        {
            Kind = InputPacketKind.FileTransferCancel, TransferId = id, ErrorMessage = "Canceled by receiver"
        });
        CloseReceivingFilePool(id);
        SetFileStatus("已取消接收");
    }

    private void CloseReceivingFilePool(string transferId)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => CloseReceivingFilePool(transferId));
            return;
        }

        if (_incomingFilePoolWindows.Remove(transferId, out ReceivedFilePoolWindow? pool) && !pool.IsDisposed)
        {
            pool.Close();
        }
    }

    private bool ApplyFileClipboard(IReadOnlyList<string> paths)
    {
        try
        {
            StringCollection collection = [];
            foreach (string path in paths.Where(path => File.Exists(path) || Directory.Exists(path)))
            {
                collection.Add(path);
            }
            if (collection.Count == 0) throw new IOException("缓存文件不可用。");

            _applyingRemoteClipboard = true;
            DataObject data = new();
            data.SetFileDropList(collection);
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1)));
            Clipboard.SetDataObject(data, true);
            _clipboardSequence = GetClipboardSequenceNumber();
            _localFileClipboard = null;
            _clipboardStatus = $"已接收 {collection.Count} 个项目";
            UpdateStatus($"已同步文件剪贴板：{collection.Count} 个项目。");
            return true;
        }
        catch (Exception ex)
        {
            HostLogger.Warn($"Remote file clipboard apply skipped: {ex.GetType().Name}.");
            _clipboardStatus = "写入失败";
            SetFileStatus("文件剪贴板写入失败");
            ReportError("无法写入文件剪贴板，请检查剪贴板占用。");
            return false;
        }
        finally
        {
            _applyingRemoteClipboard = false;
        }
    }


    private void OnCanvasFileDropRequested(object? sender, FileDropRequestedEventArgs e) =>
        StartSending(e.Node, e.Paths);

    private void OnFileBridgeDropped(object? sender, FileDragBridgeEventArgs e) =>
        StartSending(e.Remote, e.Paths, e.RemotePoint);

    private void TryStartFileClipboardPasteTransfer(RemoteDeviceSession session, uint sequence)
    {
        if (!_settings.SyncClipboard || !Current(session) || GetClipboardSequenceNumber() != sequence) return;
        if (_clipboardSequence != sequence) CheckClipboard(null, EventArgs.Empty);
        if (_localFileClipboard is not { } clipboard || sequence != clipboard.Sequence) return;
        if (_outgoingFileTransfers.Values.Any(item => item.Session == session && item.Sequence == sequence)) return;
        StartSending(session.Node, clipboard.Paths, clipboardSequence: sequence);
    }

    private async void StartSending(ScreenNode node, IReadOnlyList<string> paths,
        Point point = default, uint? clipboardSequence = null)
    {
        if (GetActiveSession(node) is not { } session || paths.Count == 0)
        {
            UpdateStatus("请先连接要发送到的设备。");
            return;
        }
        string id = Guid.NewGuid().ToString("N");
        using CancellationTokenSource cancel = new();
        if (!_outgoingFileTransfers.TryAdd(id, new OutgoingFileTransfer(session, clipboardSequence, cancel))) return;
        if (clipboardSequence is null)
        {
            if (_awaitingConsumption.Count >= 128) _awaitingConsumption.Remove(_awaitingConsumption.Keys.First());
            _awaitingConsumption[id] = session;
        }
        HostLogger.Info($"File batch sending: inbound={session.IsInbound}, batch={ShortId(id)}, items={paths.Count}, clipboard={clipboardSequence.HasValue}.");
        SetFileStatus($"正在准备 {paths.Count} 个项目");
        try
        {
            await Task.Run(() => _fileTransferService.SendAsync(session, paths, id, clipboardSequence.HasValue,
                point, packet => WithFileRoute(packet, session), cancel.Token));
            cancel.Token.ThrowIfCancellationRequested();
            if (!Current(session)) throw new IOException("发送连接已断开。");
            SetFileStatus($"已发出 {paths.Count} 个项目");
        }
        catch (Exception failure)
        {
            _awaitingConsumption.Remove(id);
            session.Enqueue(WithFileRoute(new InputPacket
            {
                Kind = InputPacketKind.FileTransferCancel, TransferId = id, ErrorMessage = "Transfer aborted"
            }, session));
            if (cancel.IsCancellationRequested) SetFileStatus("传输已取消");
            else { SetFileStatus("发送失败"); ReportError($"发送失败，{failure.Message}"); }
        }
        finally
        {
            _outgoingFileTransfers.TryRemove(id, out _);
            UpdateDashboard();
        }
    }

    private void CancelTransfers(RemoteDeviceSession? session = null)
    {
        foreach (var pair in _outgoingFileTransfers)
            if (session is null || session == pair.Value.Session) pair.Value.Cancellation.Cancel();
        foreach (var pair in _incomingFilePoolSessions)
            if (session is null || session == pair.Value) CancelReceive(pair.Value, pair.Key, session is null);
        if (session is not null)
            foreach (string id in _awaitingConsumption.Where(item => item.Value == session).Select(item => item.Key).ToArray())
                _awaitingConsumption.Remove(id);
    }

    private void CleanupStaleFileReceives()
    {
        long threshold = Environment.TickCount64 - 600000;
        foreach (var entry in _receiveActivity)
            if (entry.Value < threshold && _incomingFilePoolSessions.TryGetValue(entry.Key, out var session))
                CancelReceive(session, entry.Key, true);
        foreach (var entry in _canceledReceives)
            if (entry.Value < threshold || !Current(entry.Key.Session)) _canceledReceives.TryRemove(entry.Key, out _);
    }

    private InputPacket WithFileRoute(InputPacket packet, RemoteDeviceSession session) => packet with
    {
        DeviceId = _deviceId, TargetDeviceId = PeerId(session)
    };

    private void RefreshFileDragBridge()
    {
        if (_allowExit) return;
        _fileDragBridge.Refresh(_nodes.Where(node => node.IsLocal || GetActiveSession(node) is not null));
    }
}
