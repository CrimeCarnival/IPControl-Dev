using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class AgentFileTransferService : IAsyncDisposable
{
    private const int ChunkSize = 48 * 1024;
    private readonly AgentRuntimeStatus _status;
    private readonly Channel<ReceiveWorkItem> _receiveQueue = Channel.CreateBounded<ReceiveWorkItem>(
        new BoundedChannelOptions(512)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    private readonly ConcurrentDictionary<string, ReceiveTransferState> _receiveTransfers = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _canceledTransfers = new();
    private readonly ConcurrentDictionary<string, CompletedBuffer> _completedBuffers = new();
    private readonly ConcurrentDictionary<string, DropTarget> _dropTargets = new();
    private readonly MacFileDragOverlay _overlay;
    private readonly object _protocolSync = new();
    private readonly object _outgoingCancelSync = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource _outgoingCancelCts = new();
    private readonly ConcurrentDictionary<string, byte> _activeOutgoingTransfers = new();
    private readonly Task _receiveTask;
    private LineProtocol? _protocol;
    private string _remoteEndpoint = "";
    private Func<InputPacket, CancellationToken, Task>? _fallbackSender;
    private Func<bool>? _fallbackConnected;

    public event Action<string, IReadOnlyList<string>>? FilesReceived;

    public AgentFileTransferService(AgentRuntimeStatus status)
    {
        _status = status;
        _overlay = new MacFileDragOverlay(OnBufferConsumed, OnBufferCancelRequested);
        _receiveTask = Task.Run(ProcessReceiveQueueAsync);
    }

    public bool HasConnectedHost
    {
        get
        {
            lock (_protocolSync)
            {
                return _protocol is not null || (_fallbackConnected?.Invoke() ?? false);
            }
        }
    }

    public void ConfigureFallbackSender(
        Func<InputPacket, CancellationToken, Task> sender,
        Func<bool> isConnected)
    {
        lock (_protocolSync)
        {
            _fallbackSender = sender;
            _fallbackConnected = isConnected;
        }
    }

    public void SetProtocol(LineProtocol protocol, string remoteEndpoint)
    {
        lock (_protocolSync)
        {
            _protocol = protocol;
            _remoteEndpoint = remoteEndpoint;
        }
    }

    public void ClearProtocol(LineProtocol protocol)
    {
        lock (_protocolSync)
        {
            if (ReferenceEquals(_protocol, protocol))
            {
                _protocol = null;
                _remoteEndpoint = "";
            }
        }
    }

    public ValueTask EnqueueIncomingAsync(InputPacket packet, string remoteEndpoint, CancellationToken cancellationToken = default)
    {
        return _receiveQueue.Writer.WriteAsync(new ReceiveWorkItem(packet, remoteEndpoint), cancellationToken);
    }

    public async Task SendBatchStartAsync(
        string transferId,
        int fileCount,
        long totalBytes,
        IReadOnlyList<string> fileNames,
        CancellationToken cancellationToken,
        double dropX = 0,
        double dropY = 0)
    {
        LogDiagnostic($"send Mac file-pool preview/drop/start transferId={transferId} fileCount={fileCount} totalBytes={totalBytes}");
        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileDragPreviewStart,
            TransferId = transferId,
            FileCount = fileCount,
            FileNames = fileNames.ToArray(),
            DropX = dropX,
            DropY = dropY
        }, cancellationToken).ConfigureAwait(false);
        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileDragPreviewDrop,
            TransferId = transferId,
            DropX = dropX,
            DropY = dropY
        }, cancellationToken).ConfigureAwait(false);
        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileTransferStart,
            TransferId = transferId,
            FileCount = fileCount,
            TotalBytes = totalBytes
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task SendFilePoolPathsAsync(
        string transferId,
        IReadOnlyList<string> paths,
        double dropX,
        double dropY,
        CancellationToken cancellationToken)
    {
        return ExecuteOutgoingAsync(
            transferId,
            cancellationToken,
            effectiveToken => SendFilePoolPathsCoreAsync(transferId, paths, dropX, dropY, effectiveToken));
    }

    private async Task SendFilePoolPathsCoreAsync(
        string transferId,
        IReadOnlyList<string> paths,
        double dropX,
        double dropY,
        CancellationToken cancellationToken)
    {
        List<LocalTransferEntry> entries = BuildLocalTransferEntries(paths);
        long totalBytes = entries.Where(entry => !entry.IsDirectory).Sum(entry => entry.Size);
        string[] fileNames = paths
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToArray();

        await SendBatchStartAsync(
            transferId,
            paths.Count,
            totalBytes,
            fileNames,
            cancellationToken,
            dropX,
            dropY).ConfigureAwait(false);

        foreach (LocalTransferEntry entry in entries)
        {
            if (entry.IsDirectory)
            {
                await SendPacketAsync(new InputPacket
                {
                    Kind = InputPacketKind.FileTransferStart,
                    TransferId = transferId,
                    RelativePath = entry.RelativePath,
                    FileName = Path.GetFileName(entry.RelativePath),
                    IsDirectory = true
                }, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await using FileStream stream = new(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
            await SendUploadedFileAsync(
                transferId,
                entry.RelativePath,
                Path.GetFileName(entry.RelativePath),
                entry.Size,
                stream,
                cancellationToken).ConfigureAwait(false);
        }

        await SendBatchEndAsync(transferId, cancellationToken).ConfigureAwait(false);
        _status.SetFileTransferMessage($"Sent to Win file pool: {paths.Count} item(s)");
    }

    public async Task SendUploadedFileAsync(
        string transferId,
        string relativePath,
        string fileName,
        long fileSize,
        Stream content,
        CancellationToken cancellationToken)
    {
        string safeRelativePath = NormalizeRelativePathForSend(relativePath, fileName);
        string safeFileName = Path.GetFileName(fileName);

        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileTransferStart,
            TransferId = transferId,
            RelativePath = safeRelativePath,
            FileName = safeFileName,
            FileSize = fileSize,
            IsDirectory = false
        }, cancellationToken).ConfigureAwait(false);

        byte[] buffer = new byte[ChunkSize];
        long offset = 0;
        while (true)
        {
            int read = await content.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            string base64 = Convert.ToBase64String(buffer, 0, read);
            await SendPacketAsync(new InputPacket
            {
                Kind = InputPacketKind.FileTransferChunk,
                TransferId = transferId,
                RelativePath = safeRelativePath,
                FileName = safeFileName,
                FileOffset = offset,
                FileDataBase64 = base64
            }, cancellationToken).ConfigureAwait(false);

            offset += read;
        }

        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileTransferEnd,
            TransferId = transferId,
            RelativePath = safeRelativePath,
            FileName = safeFileName,
            FileSize = fileSize
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendDirectoryStartAsync(string transferId, string relativePath, CancellationToken cancellationToken)
    {
        string safeRelativePath = NormalizeRelativePathForSend(relativePath, Path.GetFileName(relativePath));
        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileTransferStart,
            TransferId = transferId,
            RelativePath = safeRelativePath,
            FileName = Path.GetFileName(safeRelativePath),
            IsDirectory = true
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendBatchEndAsync(string transferId, CancellationToken cancellationToken)
    {
        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileTransferEnd,
            TransferId = transferId
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendCancelAsync(string transferId, string message)
    {
        try
        {
            await SendPacketAsync(new InputPacket
            {
                Kind = InputPacketKind.FileTransferCancel,
                TransferId = transferId,
                ErrorMessage = message
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void OnBufferConsumed(string transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return;
        }

        LogDiagnostic($"helper consumed event transferId={transferId}");

        if (_completedBuffers.TryRemove(transferId, out CompletedBuffer? completed))
        {
            _status.SetFileTransferMessage($"Mac file pool consumed: {completed.Root}");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendPacketAsync(new InputPacket
                {
                    Kind = InputPacketKind.FileDragPreviewConsumed,
                    TransferId = transferId
                }, CancellationToken.None).ConfigureAwait(false);
                LogDiagnostic($"sent FileDragPreviewConsumed transferId={transferId}");
            }
            catch (Exception ex)
            {
                LogDiagnostic($"failed FileDragPreviewConsumed transferId={transferId} error={ex.Message}");
                _status.SetError($"File pool consumed notify failed: {ex.Message}");
            }
        });
    }

    private void OnBufferCancelRequested(string transferId)
    {
        _ = Task.Run(async () =>
        {
            await CancelIncomingAsync(transferId, "File transfer canceled by user").ConfigureAwait(false);
            await SendCancelAsync(transferId, "Canceled by user").ConfigureAwait(false);
        });
    }

    public Task SendLocalPathsAsync(string transferId, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        return ExecuteOutgoingAsync(
            transferId,
            cancellationToken,
            effectiveToken => SendLocalPathsCoreAsync(transferId, paths, effectiveToken));
    }

    private async Task SendLocalPathsCoreAsync(string transferId, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        List<LocalTransferEntry> entries = BuildLocalTransferEntries(paths);
        long totalBytes = entries.Where(entry => !entry.IsDirectory).Sum(entry => entry.Size);
        int fileCount = paths.Count;

        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileTransferStart,
            TransferId = transferId,
            FileCount = fileCount,
            TotalBytes = totalBytes
        }, cancellationToken).ConfigureAwait(false);

        foreach (LocalTransferEntry entry in entries)
        {
            if (entry.IsDirectory)
            {
                await SendPacketAsync(new InputPacket
                {
                    Kind = InputPacketKind.FileTransferStart,
                    TransferId = transferId,
                    RelativePath = entry.RelativePath,
                    FileName = Path.GetFileName(entry.RelativePath),
                    IsDirectory = true
                }, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await using FileStream stream = new(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
            await SendUploadedFileAsync(
                transferId,
                entry.RelativePath,
                Path.GetFileName(entry.RelativePath),
                entry.Size,
                stream,
                cancellationToken).ConfigureAwait(false);
        }

        await SendPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.FileTransferEnd,
            TransferId = transferId
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteOutgoingAsync(
        string transferId,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task> action)
    {
        CancellationToken globalToken;
        lock (_outgoingCancelSync)
        {
            globalToken = _outgoingCancelCts.Token;
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            globalToken,
            _cts.Token);
        _activeOutgoingTransfers[transferId] = 0;
        try
        {
            await action(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            await SendCancelAsync(transferId, "Canceled by Mac user").ConfigureAwait(false);
            _status.SetFileTransferMessage($"已取消文件传输：{transferId}");
        }
        finally
        {
            _activeOutgoingTransfers.TryRemove(transferId, out _);
        }
    }

    public async Task CancelAllTransfersAsync()
    {
        CancellationTokenSource previous;
        lock (_outgoingCancelSync)
        {
            previous = _outgoingCancelCts;
            _outgoingCancelCts = new CancellationTokenSource();
        }
        previous.Cancel();
        previous.Dispose();

        string[] outgoing = _activeOutgoingTransfers.Keys.ToArray();
        foreach (string transferId in outgoing)
        {
            await SendCancelAsync(transferId, "Canceled by Mac user").ConfigureAwait(false);
        }

        string[] incoming = _receiveTransfers.Keys.ToArray();
        foreach (string transferId in incoming)
        {
            await CancelIncomingAsync(transferId, "用户已取消文件传输").ConfigureAwait(false);
            await SendCancelAsync(transferId, "Canceled by Mac user").ConfigureAwait(false);
        }

        _status.SetFileTransferMessage("已取消全部文件传输");
    }

    private async Task SendPacketAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        LineProtocol? protocol;
        Func<InputPacket, CancellationToken, Task>? fallbackSender;
        lock (_protocolSync)
        {
            protocol = _protocol;
            fallbackSender = _fallbackSender;
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (protocol is not null)
            {
                try
                {
                    await protocol.SendAsync(packet, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch when (fallbackSender is not null && (_fallbackConnected?.Invoke() ?? false))
                {
                    LogDiagnostic($"primary file protocol failed, retry duplex kind={packet.Kind} transferId={packet.TransferId}");
                }
            }

            if (fallbackSender is null || !(_fallbackConnected?.Invoke() ?? false))
            {
                throw new InvalidOperationException("No authenticated Host connection.");
            }

            await fallbackSender(packet, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ProcessReceiveQueueAsync()
    {
        await foreach (ReceiveWorkItem item in _receiveQueue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
        {
            try
            {
                await HandleIncomingAsync(item.Packet, item.RemoteEndpoint, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _status.SetError($"File transfer error: {ex.Message}");
            }
        }
    }

    private async Task HandleIncomingAsync(InputPacket packet, string remoteEndpoint, CancellationToken cancellationToken)
    {
        string transferId = string.IsNullOrWhiteSpace(packet.TransferId) ? "default" : packet.TransferId;
        if (packet.Kind is InputPacketKind.FileDragPreviewStart or
            InputPacketKind.FileDragPreviewMove or
            InputPacketKind.FileDragPreviewDrop or
            InputPacketKind.FileDragPreviewCancel or
            InputPacketKind.FileTransferStart or
            InputPacketKind.FileTransferEnd or
            InputPacketKind.FileTransferCancel)
        {
            LogDiagnostic(
                $"receive {packet.Kind} transferId={transferId} path={packet.RelativePath} files={packet.FileCount} endpoint={remoteEndpoint}");
        }
        if (_canceledTransfers.TryGetValue(transferId, out DateTimeOffset canceledAt))
        {
            if (DateTimeOffset.UtcNow - canceledAt < TimeSpan.FromMinutes(10))
            {
                return;
            }
            _canceledTransfers.TryRemove(transferId, out _);
        }

        switch (packet.Kind)
        {
            case InputPacketKind.FileDragPreviewStart:
                if (_completedBuffers.TryRemove(transferId, out CompletedBuffer? previous))
                {
                    _ = Task.Run(() => DeleteCompletedBuffer(previous));
                }
                _dropTargets[transferId] = new DropTarget(packet.DropX, packet.DropY, false);
                _overlay.Start(transferId, packet.DropX, packet.DropY, packet.FileNames, packet.FileCount);
                _status.SetFileTransferMessage($"File pool pending: {DescribeFiles(packet.FileNames, packet.FileCount)}");
                return;

            case InputPacketKind.FileDragPreviewMove:
                if (_dropTargets.TryGetValue(transferId, out DropTarget moveTarget))
                {
                    _dropTargets[transferId] = moveTarget with { X = packet.DropX, Y = packet.DropY };
                }
                return;

            case InputPacketKind.FileDragPreviewDrop:
                _dropTargets[transferId] = new DropTarget(packet.DropX, packet.DropY, true);
                _overlay.Start(
                    transferId,
                    packet.DropX,
                    packet.DropY,
                    packet.FileNames.Length > 0 ? packet.FileNames : ["来自 Windows 的文件"],
                    packet.FileCount > 0 ? packet.FileCount : Math.Max(packet.FileNames.Length, 1));
                _overlay.Drop(transferId, packet.DropX, packet.DropY);
                _status.SetFileTransferMessage("Entered Mac device buffer, waiting for files...");
                return;

            case InputPacketKind.FileDragPreviewConsumed:
                _status.SetFileTransferMessage($"Win file pool consumed: {transferId}");
                LogDiagnostic($"received FileDragPreviewConsumed transferId={transferId}");
                return;

            case InputPacketKind.FileDragPreviewCancel:
                await CancelIncomingAsync(transferId, "Drag canceled").ConfigureAwait(false);
                return;

            case InputPacketKind.FileTransferStart:
                if (string.IsNullOrWhiteSpace(packet.RelativePath))
                {
                    if (_completedBuffers.TryRemove(transferId, out CompletedBuffer? previousBatch))
                    {
                        _ = Task.Run(() => DeleteCompletedBuffer(previousBatch));
                    }
                    string device = string.IsNullOrWhiteSpace(packet.Source) ? remoteEndpoint : packet.Source;
                    DropTarget? dropTarget = _dropTargets.TryGetValue(transferId, out DropTarget target) ? target : null;
                    ReceiveTransferState state = new(CreateReceiveRoot(device, dropTarget), packet.FileCount, packet.TotalBytes, dropTarget);
                    _receiveTransfers[transferId] = state;
                    if (dropTarget is not null)
                    {
                        _overlay.Start(
                            transferId,
                            dropTarget.Value.X,
                            dropTarget.Value.Y,
                            packet.FileNames.Length > 0 ? packet.FileNames : ["来自 Windows 的文件"],
                            packet.FileCount > 0 ? packet.FileCount : Math.Max(packet.FileNames.Length, 1));
                        _overlay.Drop(transferId, dropTarget.Value.X, dropTarget.Value.Y);
                        _overlay.Progress(transferId, dropTarget.Value.X, dropTarget.Value.Y, "Receiving files...", 0, packet.TotalBytes);
                    }
                    _status.SetFileTransferMessage($"Receiving {packet.FileCount} item(s) to {state.Root}");
                    return;
                }

                ReceiveTransferState startState = GetOrCreateReceiveState(transferId, packet.Source, remoteEndpoint);
                string targetPath = ResolveSafeTargetPath(startState.Root, packet.RelativePath);
                if (packet.IsDirectory)
                {
                    Directory.CreateDirectory(targetPath);
                    startState.TrackTopLevel(packet.RelativePath);
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? startState.Root);
                FileStream stream = new(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true);
                startState.Files[packet.RelativePath] = stream;
                startState.TrackTopLevel(packet.RelativePath);
                return;

            case InputPacketKind.FileTransferChunk:
                ReceiveTransferState chunkState = GetOrCreateReceiveState(transferId, packet.Source, remoteEndpoint);
                FileStream file = await GetOrOpenReceiveFileAsync(chunkState, packet.RelativePath, cancellationToken).ConfigureAwait(false);
                byte[] data = Convert.FromBase64String(packet.FileDataBase64);
                file.Seek(packet.FileOffset, SeekOrigin.Begin);
                await file.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                chunkState.ReceivedBytes += data.Length;
                if (chunkState.ShouldReportProgress())
                {
                    DropTarget? progressTarget = chunkState.DropTarget;
                    _overlay.Progress(
                        transferId,
                        progressTarget?.X ?? 0,
                        progressTarget?.Y ?? 0,
                        $"Receiving {FormatBytes(chunkState.ReceivedBytes)} / {FormatBytes(chunkState.TotalBytes)}",
                        chunkState.ReceivedBytes,
                        chunkState.TotalBytes);
                    _status.SetFileTransferMessage($"Receiving {FormatBytes(chunkState.ReceivedBytes)} / {FormatBytes(chunkState.TotalBytes)}");
                }
                return;

            case InputPacketKind.FileTransferEnd:
                if (string.IsNullOrWhiteSpace(packet.RelativePath))
                {
                    if (_receiveTransfers.TryRemove(transferId, out ReceiveTransferState? completed))
                    {
                        await completed.DisposeAsync().ConfigureAwait(false);
                        List<string> receivedPaths = completed.TopLevelItems.ToList();
                        if (completed.HasDragDrop)
                        {
                            string title = BuildBufferTitle(receivedPaths, completed.FileCount);
                            _completedBuffers[transferId] = new CompletedBuffer(completed.Root, receivedPaths);
                            DropTarget? dropTarget = completed.DropTarget;
                            _overlay.BufferReady(
                                transferId,
                                dropTarget?.X ?? 0,
                                dropTarget?.Y ?? 0,
                                title,
                                receivedPaths);
                        }
                        _dropTargets.TryRemove(transferId, out _);
                        _status.SetFileTransferMessage(completed.HasDragDrop
                            ? $"Ready in Mac file pool: {completed.Root}"
                            : $"Received files in cache: {completed.Root}");
                        FilesReceived?.Invoke(transferId, receivedPaths);
                    }
                    return;
                }

                if (_receiveTransfers.TryGetValue(transferId, out ReceiveTransferState? endState) &&
                    endState.Files.TryRemove(packet.RelativePath, out FileStream? endFile))
                {
                    await endFile.DisposeAsync().ConfigureAwait(false);
                }
                return;

            case InputPacketKind.FileTransferCancel:
                await CancelIncomingAsync(
                    transferId,
                    string.IsNullOrWhiteSpace(packet.ErrorMessage) ? "File transfer canceled" : $"File transfer canceled: {packet.ErrorMessage}").ConfigureAwait(false);
                return;
        }
    }

    private async Task CancelIncomingAsync(string transferId, string message)
    {
        _canceledTransfers[transferId] = DateTimeOffset.UtcNow;
        if (_receiveTransfers.TryRemove(transferId, out ReceiveTransferState? receiving))
        {
            await receiving.DisposeAsync().ConfigureAwait(false);
        }

        if (_completedBuffers.TryRemove(transferId, out CompletedBuffer? completed))
        {
            _overlay.Remove(transferId);
            _ = Task.Run(() => DeleteCompletedBuffer(completed));
        }
        else
        {
            _overlay.Cancel(transferId);
        }

        _dropTargets.TryRemove(transferId, out _);
        _status.SetFileTransferMessage(message);
    }

    private ReceiveTransferState GetOrCreateReceiveState(string transferId, string source, string remoteEndpoint)
    {
        return _receiveTransfers.GetOrAdd(transferId, _ =>
        {
            string device = string.IsNullOrWhiteSpace(source) ? remoteEndpoint : source;
            DropTarget? dropTarget = _dropTargets.TryGetValue(transferId, out DropTarget target) ? target : null;
            return new ReceiveTransferState(CreateReceiveRoot(device, dropTarget), 0, 0, dropTarget);
        });
    }

    private static async Task<FileStream> GetOrOpenReceiveFileAsync(
        ReceiveTransferState state,
        string relativePath,
        CancellationToken cancellationToken)
    {
        if (state.Files.TryGetValue(relativePath, out FileStream? existing))
        {
            return existing;
        }

        string targetPath = ResolveSafeTargetPath(state.Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? state.Root);
        FileStream stream = new(targetPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true);
        state.Files[relativePath] = stream;
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return stream;
    }

    private static string CreateReceiveRoot(string deviceName, DropTarget? dropTarget)
    {
        string cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library",
            "Caches",
            "IPControl",
            "ReceivedFiles");
        string safeDevice = SanitizePathSegment(deviceName);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        string root = Path.Combine(cacheRoot, safeDevice, stamp);
        Directory.CreateDirectory(root);
        return root;
    }

    private static string DescribeFiles(IReadOnlyList<string> fileNames, int fileCount)
    {
        string first = fileNames.Count > 0 ? Path.GetFileName(fileNames[0]) : "Files";
        int count = fileCount > 0 ? fileCount : Math.Max(fileNames.Count, 1);
        return count <= 1 ? first : $"{first} + {count - 1}";
    }

    private static string BuildBufferTitle(IEnumerable<string> paths, int fileCount)
    {
        string first = paths.Select(Path.GetFileName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "Files";
        int count = fileCount > 0 ? fileCount : Math.Max(paths.Count(), 1);
        return count <= 1 ? $"Drag to place: {first}" : $"Drag to place: {first} + {count - 1}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }

    private static void DeleteCompletedBuffer(CompletedBuffer buffer)
    {
        foreach (string path in buffer.Paths)
        {
            try
            {
                if (File.Exists(path) || Directory.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    if (Directory.Exists(path))
                    {
                        Directory.Delete(path, recursive: true);
                    }
                    else
                    {
                        File.Delete(path);
                    }
                }
            }
            catch
            {
            }
        }

        TryDeleteEmptyParents(buffer.Root, levels: 3);
    }

    private static void LogDiagnostic(string message)
    {
        try
        {
            File.AppendAllText(
                "/private/tmp/ipcontrol-file-transfer.log",
                $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private static void TryDeleteEmptyParents(string startPath, int levels)
    {
        string? current = startPath;
        for (int i = 0; i < levels && !string.IsNullOrWhiteSpace(current); i++)
        {
            try
            {
                if (Directory.Exists(current) && !Directory.EnumerateFileSystemEntries(current).Any())
                {
                    Directory.Delete(current);
                }
            }
            catch
            {
                return;
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private static List<LocalTransferEntry> BuildLocalTransferEntries(IReadOnlyList<string> paths)
    {
        List<LocalTransferEntry> entries = new();
        foreach (string path in paths)
        {
            if (File.Exists(path))
            {
                string relativePath = NormalizeRelativePath(Path.GetFileName(path));
                entries.Add(new LocalTransferEntry(path, relativePath, false, new FileInfo(path).Length));
                continue;
            }

            if (!Directory.Exists(path)) continue;

            string rootName = NormalizeRelativePath(Path.GetFileName(path));
            entries.Add(new LocalTransferEntry(path, rootName, true, 0));

            foreach (string directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
            {
                string relativePath = NormalizeRelativePath(Path.Combine(
                    rootName,
                    Path.GetRelativePath(path, directory)));
                entries.Add(new LocalTransferEntry(directory, relativePath, true, 0));
            }

            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                string relativePath = NormalizeRelativePath(Path.Combine(
                    rootName,
                    Path.GetRelativePath(path, file)));
                entries.Add(new LocalTransferEntry(file, relativePath, false, new FileInfo(file).Length));
            }
        }

        return entries;
    }

    private static string ResolveSafeTargetPath(string root, string relativePath)
    {
        string safeRelative = NormalizeRelativePath(relativePath);
        string rootFull = Path.GetFullPath(root);
        string full = Path.GetFullPath(Path.Combine(rootFull, safeRelative));
        string prefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.Ordinal) && !string.Equals(full, rootFull, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Unsafe file transfer path.");
        }
        return full;
    }

    private static string NormalizeRelativePathForSend(string relativePath, string fallbackFileName)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            relativePath = fallbackFileName;
        }
        return NormalizeRelativePath(relativePath);
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        string path = relativePath.Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
        {
            throw new InvalidOperationException("Invalid file transfer path.");
        }

        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        List<string> safeParts = new(parts.Length);
        foreach (string part in parts)
        {
            if (part is "." or "..")
            {
                throw new InvalidOperationException("Unsafe file transfer path.");
            }
            safeParts.Add(SanitizePathSegment(part));
        }

        return Path.Combine(safeParts.ToArray());
    }

    private static string SanitizePathSegment(string value)
    {
        StringBuilder builder = new(value.Length);
        foreach (char c in value)
        {
            builder.Append(Path.GetInvalidFileNameChars().Contains(c) || c == '/' || c == '\\' || char.IsControl(c) ? '_' : c);
        }

        string result = builder.ToString().Trim();
        return string.IsNullOrWhiteSpace(result) ? "Unknown" : result;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _receiveQueue.Writer.TryComplete();
        try
        {
            await _receiveTask.ConfigureAwait(false);
        }
        catch
        {
        }
        foreach (ReceiveTransferState state in _receiveTransfers.Values)
        {
            await state.DisposeAsync().ConfigureAwait(false);
        }
        lock (_outgoingCancelSync)
        {
            _outgoingCancelCts.Cancel();
            _outgoingCancelCts.Dispose();
        }
        _sendLock.Dispose();
        _cts.Dispose();
    }

    private sealed record ReceiveWorkItem(InputPacket Packet, string RemoteEndpoint);
    private readonly record struct DropTarget(double X, double Y, bool IsDrop);
    private sealed record CompletedBuffer(string Root, IReadOnlyList<string> Paths);
    private sealed record LocalTransferEntry(string FullPath, string RelativePath, bool IsDirectory, long Size);

    private sealed class ReceiveTransferState(string root, int fileCount, long totalBytes, DropTarget? dropTarget) : IAsyncDisposable
    {
        public string Root { get; } = root;
        public int FileCount { get; } = fileCount;
        public long TotalBytes { get; } = totalBytes;
        public DropTarget? DropTarget { get; } = dropTarget;
        public bool HasDragDrop { get; } = dropTarget is not null && dropTarget.Value.IsDrop;
        public long ReceivedBytes { get; set; }
        private long _lastProgressTicks;
        public ConcurrentDictionary<string, FileStream> Files { get; } = new();
        public ConcurrentDictionary<string, byte> TopLevelItemMap { get; } = new();
        public IEnumerable<string> TopLevelItems => TopLevelItemMap.Keys;

        public void TrackTopLevel(string relativePath)
        {
            string normalized = NormalizeRelativePath(relativePath);
            string top = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? normalized;
            string full = Path.Combine(Root, top);
            TopLevelItemMap.TryAdd(full, 0);
        }

        public bool ShouldReportProgress()
        {
            long now = Environment.TickCount64;
            long previous = Interlocked.Read(ref _lastProgressTicks);
            if (now - previous < 250)
            {
                return false;
            }
            Interlocked.Exchange(ref _lastProgressTicks, now);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (FileStream stream in Files.Values)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            Files.Clear();
        }
    }
}
