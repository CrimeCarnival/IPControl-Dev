using System.Diagnostics;
using System.Text;
using System.Text.Json;
using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class MacClipboardSyncService : IAsyncDisposable
{
    private const int PollIntervalMilliseconds = 600;
    private const int MaxClipboardTextBytes = 1024 * 1024;

    private readonly AgentRuntimeStatus _status;
    private readonly AgentFileTransferService _fileTransfers;
    private readonly MacHostService _hostService;
    private readonly object _protocolSync = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pollTask;
    private readonly HashSet<string> _pendingFileClipboardTransfers = new(StringComparer.Ordinal);
    private static readonly object ClipboardLogSync = new();
    private LineProtocol? _protocol;
    private string _lastText = "";
    private string _lastFilesSignature = "";
    private int _applyingRemoteClipboard;

    public MacClipboardSyncService(AgentRuntimeStatus status, AgentFileTransferService fileTransfers, MacHostService hostService)
    {
        _status = status;
        _fileTransfers = fileTransfers;
        _hostService = hostService;
        _fileTransfers.FilesReceived += OnFilesReceived;
        _pollTask = OperatingSystem.IsMacOS()
            ? Task.Run(PollLoopAsync)
            : Task.CompletedTask;
    }

    public void SetProtocol(LineProtocol protocol)
    {
        lock (_protocolSync)
        {
            _protocol = protocol;
        }
    }

    public void ClearProtocol(LineProtocol protocol)
    {
        lock (_protocolSync)
        {
            if (ReferenceEquals(_protocol, protocol))
            {
                _protocol = null;
            }
        }
    }

    public async Task ApplyRemoteClipboardAsync(InputPacket packet, CancellationToken cancellationToken = default)
    {
        string kind = string.IsNullOrWhiteSpace(packet.ClipboardKind) ? "text" : packet.ClipboardKind;
        LogClipboard($"收到 Clipboard 包：kind={kind}, base64Chars={packet.ClipboardTextBase64.Length}, plainChars={packet.ClipboardText.Length}");
        if (string.Equals(kind, "files", StringComparison.OrdinalIgnoreCase))
        {
            RegisterIncomingFileClipboard(packet.TransferId);
            return;
        }

        Interlocked.Increment(ref _applyingRemoteClipboard);
        try
        {
            ClipboardTextDecodeResult decoded = DecodeClipboardText(packet);
            string text = decoded.Text;
            LogClipboard($"文本解码完成：encoding={decoded.EncodingName}, chars={text.Length}, bytes={decoded.SourceByteCount}");

            bool written = await WriteClipboardAsync(text, cancellationToken).ConfigureAwait(false);
            if (!written)
            {
                LogClipboard("NSPasteboard 写入失败");
                _status.SetError("远端文字剪贴板写入 NSPasteboard 失败");
                return;
            }

            _lastText = text;
            LogClipboard($"NSPasteboard 写入成功：chars={text.Length}");
            _status.SetClipboardMessage($"已接收远端文字剪贴板：{text.Length} 字符（{decoded.EncodingName}）");
        }
        catch (Exception ex)
        {
            LogClipboard($"远端剪贴板处理失败：{ex.Message}");
            _status.SetError($"远端剪贴板处理失败：{ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _applyingRemoteClipboard);
        }
    }

    public void RegisterIncomingFileClipboard(string transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return;
        }

        lock (_pendingFileClipboardTransfers)
        {
            _pendingFileClipboardTransfers.Add(transferId);
        }
        _status.SetClipboardMessage("等待文件剪贴板传输");
    }

    private async Task PollLoopAsync()
    {
        try
        {
            _lastText = (await ReadTextClipboardSnapshotAsync(_cts.Token).ConfigureAwait(false))?.Text ?? "";
            IReadOnlyList<string> initialFiles = await ReadFileClipboardAsync(_cts.Token).ConfigureAwait(false);
            _lastFilesSignature = BuildFilesSignature(initialFiles);
        }
        catch (Exception ex)
        {
            _lastText = "";
            _status.SetError($"剪贴板初始读取失败，将自动重试：{ex.Message}");
        }

        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollIntervalMilliseconds, _cts.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _applyingRemoteClipboard) != 0) continue;
                if (!HasProtocol()) continue;

                IReadOnlyList<string> files = await ReadFileClipboardAsync(_cts.Token).ConfigureAwait(false);
                string fileSignature = BuildFilesSignature(files);
                if (files.Count > 0 && fileSignature != _lastFilesSignature)
                {
                    await SendFileClipboardAsync(files, _cts.Token).ConfigureAwait(false);
                    _lastFilesSignature = fileSignature;
                    continue;
                }

                ClipboardTextSnapshot? snapshot = await ReadStableTextClipboardSnapshotAsync(_cts.Token).ConfigureAwait(false);
                if (snapshot is null) continue;

                if (HasInputMethodClipboardTypes(snapshot.Types))
                {
                    LogClipboard($"已跳过疑似输入法剪贴板：changeCount={snapshot.ChangeCount}, types={FormatPasteboardTypes(snapshot.Types)}, chars={snapshot.Text.Length}, nonAsciiChars={CountNonAscii(snapshot.Text)}, questionMarks={CountQuestionMarks(snapshot.Text)}");
                    _status.SetClipboardMessage("已跳过疑似输入法剪贴板");
                    continue;
                }

                string current = snapshot.Text;
                if (current is null || current == _lastText) continue;

                if (string.IsNullOrEmpty(current))
                {
                    _lastText = current;
                    continue;
                }

                int byteCount = System.Text.Encoding.UTF8.GetByteCount(current);
                if (byteCount > MaxClipboardTextBytes)
                {
                    _lastText = current;
                    _status.SetClipboardMessage($"剪贴板过大，已跳过：{byteCount} 字节");
                    continue;
                }

                await SendTextClipboardAsync(current, _cts.Token).ConfigureAwait(false);
                _lastText = current;
                _status.SetClipboardMessage($"文字剪贴板已发送：{byteCount} 字节");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _status.SetError($"剪贴板同步错误：{ex.Message}");
            }
        }
    }

    private bool HasProtocol()
    {
        lock (_protocolSync)
        {
            return _protocol is not null || _hostService.IsConnected;
        }
    }

    private async Task SendTextClipboardAsync(string text, CancellationToken cancellationToken)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(text);
        LogClipboard($"发送文字剪贴板前统计：chars={text.Length}, utf8Bytes={utf8.Length}, nonAsciiChars={CountNonAscii(text)}, questionMarks={CountQuestionMarks(text)}, replacementChars={CountReplacementChars(text)}");
        string base64 = Convert.ToBase64String(utf8);
        await SendClipboardPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.Clipboard,
            DeviceId = _hostService.LocalDeviceId,
            ClipboardKind = "text",
            ClipboardText = text,
            ClipboardTextBase64 = base64
        }, cancellationToken).ConfigureAwait(false);
    }

    private static int CountNonAscii(string text)
    {
        int count = 0;
        foreach (char c in text)
        {
            if (c > 0x7F) count++;
        }
        return count;
    }

    private static int CountQuestionMarks(string text)
    {
        int count = 0;
        foreach (char c in text)
        {
            if (c == '?') count++;
        }
        return count;
    }

    private static int CountReplacementChars(string text)
    {
        int count = 0;
        foreach (char c in text)
        {
            if (c == '\uFFFD') count++;
        }
        return count;
    }

    private async Task SendFileClipboardAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        string transferId = $"mac-clipboard-{Guid.NewGuid():N}";
        FileTransferSummary summary = SummarizeLocalPaths(paths);
        await SendClipboardPacketAsync(new InputPacket
        {
            Kind = InputPacketKind.Clipboard,
            DeviceId = _hostService.LocalDeviceId,
            ClipboardKind = "files",
            TransferId = transferId,
            FileCount = paths.Count,
            TotalBytes = summary.TotalBytes,
            FileNames = paths
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .ToArray()
        }, cancellationToken).ConfigureAwait(false);

        await _fileTransfers.SendLocalPathsAsync(transferId, paths, cancellationToken).ConfigureAwait(false);
        _status.SetClipboardMessage($"File clipboard sent to Host: {paths.Count} item(s)");
    }

    private async Task SendClipboardPacketAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LineProtocol? protocol;
            lock (_protocolSync)
            {
                protocol = _protocol;
            }

            if (protocol is not null)
            {
                try
                {
                    await protocol.SendAsync(packet, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch when (_hostService.IsConnected)
                {
                    // The inbound Host connection may be closing while the
                    // duplex session is already available. Retry on the active
                    // duplex/outbound protocol before marking the clipboard sent.
                }
            }

            await _hostService.SendPacketAsync(packet, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async void OnFilesReceived(string transferId, IReadOnlyList<string> paths)
    {
        bool shouldApply;
        lock (_pendingFileClipboardTransfers)
        {
            shouldApply = _pendingFileClipboardTransfers.Remove(transferId);
        }

        if (!shouldApply)
        {
            return;
        }

        Interlocked.Increment(ref _applyingRemoteClipboard);
        try
        {
            // Record before writing NSPasteboard so the polling loop can never
            // observe this remote payload as a new local file copy.
            _lastFilesSignature = BuildFilesSignature(paths);
            await WriteFileClipboardAsync(paths, _cts.Token).ConfigureAwait(false);
            IReadOnlyList<string> appliedPaths = await ReadFileClipboardAsync(_cts.Token).ConfigureAwait(false);
            _lastFilesSignature = BuildFilesSignature(appliedPaths.Count > 0 ? appliedPaths : paths);
            LogClipboard($"远端文件剪贴板写入成功：transferId={transferId}, items={paths.Count}");
            _status.SetClipboardMessage($"已接收远端文件剪贴板：{paths.Count} 项");
        }
        catch (Exception ex)
        {
            LogClipboard($"远端文件剪贴板写入失败：transferId={transferId}, error={ex.Message}");
            _status.SetError($"File clipboard error: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _applyingRemoteClipboard);
        }
    }

    private static ClipboardTextDecodeResult DecodeClipboardText(InputPacket packet)
    {
        if (!string.IsNullOrWhiteSpace(packet.ClipboardTextBase64))
        {
            try
            {
                byte[] data = Convert.FromBase64String(packet.ClipboardTextBase64);
                Encoding utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                return new ClipboardTextDecodeResult(
                    utf8Strict.GetString(data).TrimEnd('\0'),
                    "utf-8-base64",
                    data.Length);
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
            {
                LogClipboard($"UTF-8 Base64 解码失败，回退 clipboardText：{ex.Message}");
            }
        }

        return new ClipboardTextDecodeResult(packet.ClipboardText, "plain", 0);
    }

    private static async Task<ClipboardTextSnapshot?> ReadStableTextClipboardSnapshotAsync(CancellationToken cancellationToken)
    {
        ClipboardTextSnapshot? first = await ReadTextClipboardSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (first is null) return null;

        await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        ClipboardTextSnapshot? second = await ReadTextClipboardSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (second is null) return null;

        if (first.ChangeCount != second.ChangeCount || first.Text != second.Text)
        {
            LogClipboard($"已跳过不稳定剪贴板：firstChange={first.ChangeCount}, secondChange={second.ChangeCount}, firstChars={first.Text.Length}, secondChars={second.Text.Length}, firstTypes={FormatPasteboardTypes(first.Types)}, secondTypes={FormatPasteboardTypes(second.Types)}");
            return null;
        }

        return second;
    }

    private static async Task<ClipboardTextSnapshot?> ReadTextClipboardSnapshotAsync(CancellationToken cancellationToken)
    {
        string helper = ClipboardToolPath();
        if (File.Exists(helper))
        {
            string? output = await RunProcessAsync(helper, ["read-text-info"], null, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(output))
            {
                try
                {
                    ClipboardTextInfo? info = JsonSerializer.Deserialize<ClipboardTextInfo>(
                        output,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if (info is not null)
                    {
                        string decodedText = "";
                        if (!string.IsNullOrWhiteSpace(info.TextBase64))
                        {
                            decodedText = Encoding.UTF8.GetString(Convert.FromBase64String(info.TextBase64));
                        }
                        return new ClipboardTextSnapshot(decodedText, info.ChangeCount, info.Types ?? []);
                    }
                }
                catch (Exception ex) when (ex is JsonException or FormatException or DecoderFallbackException)
                {
                    LogClipboard($"读取 NSPasteboard 信息失败，回退 pbpaste：{ex.Message}");
                }
            }
        }

        string? text = await ReadTextClipboardAsync(cancellationToken).ConfigureAwait(false);
        return text is null ? null : new ClipboardTextSnapshot(text, 0, []);
    }

    private static async Task<string?> ReadTextClipboardAsync(CancellationToken cancellationToken)
    {
        return await RunProcessAsync("/usr/bin/pbpaste", [], null, cancellationToken).ConfigureAwait(false);
    }

    private static bool HasInputMethodClipboardTypes(IReadOnlyList<string> types)
    {
        foreach (string type in types)
        {
            string normalized = type.ToLowerInvariant();
            if (normalized.Contains("wetype", StringComparison.Ordinal) ||
                normalized.Contains("wechat", StringComparison.Ordinal) ||
                normalized.Contains("weixin", StringComparison.Ordinal) ||
                normalized.Contains("tencent", StringComparison.Ordinal) ||
                normalized.Contains("inputmethod", StringComparison.Ordinal) ||
                normalized.Contains("input-method", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static string FormatPasteboardTypes(IReadOnlyList<string> types)
    {
        if (types.Count == 0) return "none";
        return string.Join(",", types.Take(12).Select(type => type.Length > 80 ? type[..80] : type));
    }

    private static async Task<bool> WriteClipboardAsync(string text, CancellationToken cancellationToken)
    {
        string helper = ClipboardToolPath();
        if (File.Exists(helper))
        {
            string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
            string? result = await RunProcessAsync(helper, ["write-text-base64", base64], null, cancellationToken).ConfigureAwait(false);
            return string.Equals(result?.Trim(), "ok", StringComparison.Ordinal);
        }

        return await RunProcessWithBytesAsync(
            "/usr/bin/pbcopy",
            [],
            Encoding.UTF8.GetBytes(text),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> RunProcessWithBytesAsync(
        string fileName,
        IReadOnlyList<string> args,
        byte[] stdin,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

        ProcessStartInfo startInfo = new(fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process? process = Process.Start(startInfo);
        if (process is null) return false;

        await process.StandardInput.BaseStream.WriteAsync(stdin, timeoutCts.Token).ConfigureAwait(false);
        process.StandardInput.Close();
        await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        return process.ExitCode == 0;
    }

    private static void LogClipboard(string message)
    {
        string line = $"{DateTimeOffset.Now:O} {message}";
        Console.WriteLine(line);
        try
        {
            lock (ClipboardLogSync)
            {
                File.AppendAllText("/private/tmp/ipcontrol-clipboard.log", line + Environment.NewLine);
            }
        }
        catch
        {
        }
    }

    private static async Task<IReadOnlyList<string>> ReadFileClipboardAsync(CancellationToken cancellationToken)
    {
        string helper = ClipboardToolPath();
        if (!File.Exists(helper)) return [];

        string? output = await RunProcessAsync(helper, ["read-files"], null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(output)) return [];

        return output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(path => File.Exists(path) || Directory.Exists(path))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task WriteFileClipboardAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        string helper = ClipboardToolPath();
        if (!File.Exists(helper))
        {
            throw new FileNotFoundException("IPControlClipboardTool is not bundled.", helper);
        }

        string[] existingPaths = paths
            .Where(path => File.Exists(path) || Directory.Exists(path))
            .ToArray();
        if (existingPaths.Length == 0) return;

        await RunProcessAsync(helper, ["write-files", .. existingPaths], null, cancellationToken).ConfigureAwait(false);
    }

    private static string ClipboardToolPath()
    {
        return Path.Combine(AppContext.BaseDirectory, "IPControlClipboardTool");
    }

    private static string BuildFilesSignature(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return "";
        return string.Join('\n', paths.Select(path =>
        {
            try
            {
                DateTime modified = File.Exists(path)
                    ? File.GetLastWriteTimeUtc(path)
                    : Directory.GetLastWriteTimeUtc(path);
                return $"{path}|{modified.Ticks}";
            }
            catch
            {
                return path;
            }
        }));
    }

    private static FileTransferSummary SummarizeLocalPaths(IReadOnlyList<string> paths)
    {
        long totalBytes = 0;
        foreach (string path in paths)
        {
            if (File.Exists(path))
            {
                totalBytes += new FileInfo(path).Length;
            }
            else if (Directory.Exists(path))
            {
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    totalBytes += new FileInfo(file).Length;
                }
            }
        }
        return new FileTransferSummary(totalBytes);
    }

    private static async Task<string?> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string? stdin,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

        ProcessStartInfo startInfo = new(fileName)
        {
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = stdin is null,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process? process = Process.Start(startInfo);
        if (process is null) return null;

        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            process.StandardInput.Close();
        }

        string? output = stdin is null
            ? await process.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false)
            : null;
        await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        return process.ExitCode == 0 ? output : null;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            await _pollTask.ConfigureAwait(false);
        }
        catch
        {
        }
        _sendLock.Dispose();
        _cts.Dispose();
    }

    private sealed record FileTransferSummary(long TotalBytes);
    private sealed record ClipboardTextDecodeResult(string Text, string EncodingName, int SourceByteCount);
    private sealed record ClipboardTextSnapshot(string Text, int ChangeCount, string[] Types);
    private sealed record ClipboardTextInfo(string TextBase64, int ChangeCount, string[]? Types);
}
