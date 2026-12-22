using System.Collections.Concurrent;
using System.Threading.Channels;
using IPControl.Shared;

namespace IPControl.Host;

internal sealed class FileTransferService : IDisposable
{
    private const int ChunkSize = 48 * 1024;
    private static readonly string ReceiveRoot = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "IPControl", "ReceivedFiles");
    private readonly ConcurrentDictionary<string, IncomingTransfer> _incomingTransfers = [];
    private readonly Channel<(IncomingTransfer Transfer, InputPacket Packet)> _incoming =
        Channel.CreateBounded<(IncomingTransfer, InputPacket)>(new BoundedChannelOptions(12) { SingleReader = true });
    public event Action<string>? StatusChanged;
    public event Action<string, IReadOnlyList<string>>? TransferCompleted;
    public event Action<RemoteDeviceSession, string, string>? TransferFailed;

    public FileTransferService() => _ = Task.Run(ReceiveLoopAsync);

    public async Task SendAsync(
        RemoteDeviceSession session,
        IReadOnlyList<string> paths,
        string transferId,
        bool clipboard,
        Point dropPoint,
        Func<InputPacket, InputPacket>? packetTransform = null,
        CancellationToken cancellationToken = default)
    {
        InputPacket Route(InputPacket packet) => packetTransform?.Invoke(packet) ?? packet;
        List<TransferItem> items = CollectItems(paths, cancellationToken);
        if (items.Count == 0) throw new IOException("没有可发送的文件。");
        long totalBytes = items.Sum(item => item.Size);
        int fileCount = items.Count(item => !item.IsDirectory);
        long sentBytes = 0;
        long lastProgress = 0;
        byte[] buffer = new byte[ChunkSize];
        var metadata = Route(new InputPacket
        {
            Kind = clipboard ? InputPacketKind.Clipboard : InputPacketKind.FileDragPreviewStart,
            ClipboardKind = clipboard ? "files" : "", TransferId = transferId, FileCount = paths.Count,
            FileNames = paths.Select(path => Path.GetFileName(Path.TrimEndingDirectorySeparator(path))).ToArray(),
            TotalBytes = totalBytes, DropX = dropPoint.X, DropY = dropPoint.Y
        });
        await session.EnqueueFileAsync(metadata, cancellationToken).ConfigureAwait(false);
        if (!clipboard)
            await session.EnqueueFileAsync(metadata with { Kind = InputPacketKind.FileDragPreviewDrop }, cancellationToken).ConfigureAwait(false);

        await session.EnqueueFileAsync(Route(new InputPacket
        {
            Kind = InputPacketKind.FileTransferStart,
            TransferId = transferId,
            FileName = "IPControl Transfer",
            FileCount = fileCount,
            TotalBytes = totalBytes
        }), cancellationToken).ConfigureAwait(false);

        foreach (TransferItem item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await session.EnqueueFileAsync(Route(new InputPacket
            {
                Kind = InputPacketKind.FileTransferStart,
                TransferId = transferId,
                FileName = item.Name,
                RelativePath = item.RelativePath,
                IsDirectory = item.IsDirectory,
                FileSize = item.Size,
                TotalBytes = totalBytes,
                FileCount = fileCount
            }), cancellationToken).ConfigureAwait(false);

            if (item.IsDirectory)
            {
                continue;
            }

            long offset = 0;
            await using FileStream stream = new(
                item.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                ChunkSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read <= 0) break;

                string data = Convert.ToBase64String(buffer, 0, read);
                await session.EnqueueFileAsync(Route(new InputPacket
                {
                    Kind = InputPacketKind.FileTransferChunk,
                    TransferId = transferId,
                    FileName = item.Name,
                    RelativePath = item.RelativePath,
                    FileSize = item.Size,
                    FileOffset = offset,
                    FileDataBase64 = data
                }), cancellationToken).ConfigureAwait(false);

                offset += read;
                sentBytes += read;
                if (Environment.TickCount64 - lastProgress >= 150)
                {
                    lastProgress = Environment.TickCount64;
                    StatusChanged?.Invoke($"发送中  {FormatBytes(sentBytes)} / {FormatBytes(totalBytes)}");
                }
            }
            if (offset != item.Size) throw new IOException("文件大小在传输时发生变化。");

            await session.EnqueueFileAsync(Route(new InputPacket
            {
                Kind = InputPacketKind.FileTransferEnd,
                TransferId = transferId,
                FileName = item.Name,
                RelativePath = item.RelativePath,
                FileSize = item.Size
            }), cancellationToken).ConfigureAwait(false);
        }

        await session.EnqueueFileAsync(Route(new InputPacket
        {
            Kind = InputPacketKind.FileTransferEnd,
            TransferId = transferId,
            FileName = "IPControl Transfer",
            FileCount = fileCount,
            TotalBytes = totalBytes
        }), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }


    public async ValueTask HandleIncomingAsync(RemoteDeviceSession session, InputPacket packet)
    {
        string id = packet.TransferId;
        if (string.IsNullOrWhiteSpace(id)) return;
        if (packet.Kind == InputPacketKind.FileTransferStart && string.IsNullOrEmpty(packet.RelativePath))
        {
            if (!_incomingTransfers.TryAdd(id, new IncomingTransfer(session, id, packet.TotalBytes)))
            {
                if (CancelIncoming(session, id)) TransferFailed?.Invoke(session, id, "重复的文件批次。");
                return;
            }
        }
        if (_incomingTransfers.TryGetValue(id, out var transfer) && transfer.Session == session)
            await _incoming.Writer.WriteAsync((transfer, packet)).ConfigureAwait(false);
    }

    public bool CancelIncoming(RemoteDeviceSession session, string id)
    {
        if (!_incomingTransfers.TryGetValue(id, out var transfer) || transfer.Session != session || !Remove(transfer)) return false;
        _ = Task.Run(() =>
        {
            lock (transfer)
            {
                try
                {
                    foreach (var file in transfer.OpenFiles.Values) file.Stream.Dispose();
                    transfer.OpenFiles.Clear();
                    string path = Path.GetFullPath(transfer.Root);
                    if (path.StartsWith(Path.GetFullPath(ReceiveRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                        Directory.Exists(path)) Directory.Delete(path, true);
                }
                catch (IOException) { HostLogger.Warn("Unable to clean canceled batch."); }
                catch (UnauthorizedAccessException) { HostLogger.Warn("Unable to clean canceled batch."); }
            }
        });
        return true;
    }

    private bool Remove(IncomingTransfer transfer) =>
        _incomingTransfers.TryRemove(new KeyValuePair<string, IncomingTransfer>(transfer.Id, transfer));

    private async Task ReceiveLoopAsync()
    {
        await foreach (var (transfer, packet) in _incoming.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                lock (transfer)
                {
                    if (_incomingTransfers.GetValueOrDefault(transfer.Id) != transfer) continue;
                    if (transfer.Session.State != SessionState.Active) throw new IOException("连接已断开。");
                    if (packet.Kind == InputPacketKind.FileTransferEnd && string.IsNullOrEmpty(packet.RelativePath))
                    {
                        if (transfer.OpenFiles.Count > 0 || transfer.Items.Count == 0 ||
                            transfer.TotalBytes > 0 && transfer.TotalBytes != transfer.Received ||
                            packet.TotalBytes > 0 && packet.TotalBytes != transfer.Received)
                            throw new InvalidDataException("批次不完整。");
                        if (Remove(transfer)) TransferCompleted?.Invoke(transfer.Id, transfer.Items.ToArray());
                        continue;
                    }
                    ApplyPacket(transfer, packet);
                }
            }
            catch (Exception failure)
            {
                if (CancelIncoming(transfer.Session, transfer.Id))
                {
                    HostLogger.Warn($"Incoming file batch failed: {failure.GetType().Name}.");
                    TransferFailed?.Invoke(transfer.Session, transfer.Id, "文件不完整、路径无效或无法写入缓存。");
                }
            }
        }
    }

    private void ApplyPacket(IncomingTransfer transfer, InputPacket packet)
    {
        if (packet.Kind == InputPacketKind.FileTransferStart && string.IsNullOrEmpty(packet.RelativePath))
        {
            Directory.CreateDirectory(transfer.Root);
            return;
        }
        string target = GetSafeTargetPath(transfer.Root, packet.RelativePath);
        if (packet.Kind == InputPacketKind.FileTransferStart)
        {
            if (packet.IsDirectory) Directory.CreateDirectory(target);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (packet.FileSize < 0 || transfer.OpenFiles.Count >= 32) throw new InvalidDataException();
                var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read, ChunkSize, FileOptions.SequentialScan);
                transfer.OpenFiles.Add(target, new FileProgress(stream, packet.FileSize));
            }
            transfer.Items.Add(Path.Combine(transfer.Root, NormalizeRelativePath(packet.RelativePath).Split('/')[0]));
            return;
        }
        if (!transfer.OpenFiles.TryGetValue(target, out var file)) throw new InvalidDataException();
        if (packet.Kind == InputPacketKind.FileTransferEnd)
        {
            if (file.Size != file.Offset) throw new InvalidDataException();
            file.Stream.Dispose();
            transfer.OpenFiles.Remove(target);
            return;
        }
        if (packet.Kind != InputPacketKind.FileTransferChunk || packet.FileOffset != file.Offset ||
            packet.FileDataBase64.Length > ChunkSize * 4 / 3 ||
            !Convert.TryFromBase64String(packet.FileDataBase64, transfer.Buffer, out int count) ||
            count == 0 || count > file.Size - file.Offset) throw new InvalidDataException();
        file.Stream.Write(transfer.Buffer, 0, count);
        file.Offset += count;
        transfer.Received += count;
        if (Environment.TickCount64 - transfer.LastProgress >= 150)
        {
            transfer.LastProgress = Environment.TickCount64;
            StatusChanged?.Invoke($"接收中  {FormatBytes(transfer.Received)} / {FormatBytes(transfer.TotalBytes)}");
        }
    }

    private static string GetSafeTargetPath(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)) throw new InvalidDataException();
        string[] parts = relativePath.Replace('\\', '/').TrimEnd('/').Split('/');
        foreach (string segment in parts)
        {
            if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." || segment.EndsWith(' ') ||
                segment.EndsWith('.') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException();
        }
        string target = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        if (!target.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        return target;
    }

    public void Dispose()
    {
        _incoming.Writer.TryComplete();
        foreach (var transfer in _incomingTransfers.Values) CancelIncoming(transfer.Session, transfer.Id);
    }

    private static List<TransferItem> CollectItems(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        List<TransferItem> items = [];
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (string path in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                FileInfo file = new(path);
                items.Add(new TransferItem(file.FullName, file.Name, file.Name, false, file.Length));
            }
            else if (Directory.Exists(path))
            {
                DirectoryInfo directory = new(path);
                items.Add(new TransferItem(directory.FullName, directory.Name, directory.Name, true, 0));
                foreach (DirectoryInfo childDirectory in directory.EnumerateDirectories("*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relativePath = Path.GetRelativePath(directory.Parent?.FullName ?? directory.FullName, childDirectory.FullName);
                    items.Add(new TransferItem(childDirectory.FullName, childDirectory.Name, NormalizeRelativePath(relativePath), true, 0));
                }
                foreach (FileInfo childFile in directory.EnumerateFiles("*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relativePath = Path.GetRelativePath(directory.Parent?.FullName ?? directory.FullName, childFile.FullName);
                    items.Add(new TransferItem(childFile.FullName, childFile.Name, NormalizeRelativePath(relativePath), false, childFile.Length));
                }
            }
            else throw new IOException("选中的文件已被移除或不可读取。");
        }

        return items;
    }


    private static string NormalizeRelativePath(string path) => path.Replace('\\', '/').Trim('/');

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }

    private sealed record TransferItem(string FullPath, string Name, string RelativePath, bool IsDirectory, long Size);


    private sealed class FileProgress(FileStream stream, long size)
    {
        public FileStream Stream { get; } = stream;
        public long Size { get; } = size;
        public long Offset { get; set; }
    }

    private sealed class IncomingTransfer(RemoteDeviceSession session, string id, long totalBytes)
    {
        public RemoteDeviceSession Session { get; } = session;
        public string Id { get; } = id;
        public string Root { get; } = Path.Combine(ReceiveRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        public long TotalBytes { get; } = totalBytes;
        public long Received { get; set; }
        public long LastProgress { get; set; }
        public byte[] Buffer { get; } = new byte[ChunkSize];
        public Dictionary<string, FileProgress> OpenFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
