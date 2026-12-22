using System.Diagnostics;
using System.Text.Json;

namespace IPControl.Agent;

internal sealed class MacEdgeFileDropBridge : IDisposable
{
    private readonly AgentRuntimeStatus _status;
    private readonly AgentFileTransferService _fileTransfers;
    private readonly object _sync = new();
    private Process? _helper;

    public MacEdgeFileDropBridge(AgentRuntimeStatus status, AgentFileTransferService fileTransfers)
    {
        _status = status;
        _fileTransfers = fileTransfers;
    }

    public void Start()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        lock (_sync)
        {
            if (_helper is { HasExited: false })
            {
                return;
            }

            string helperPath = Path.Combine(AppContext.BaseDirectory, "IPControlEdgeDropHelper");
            if (!File.Exists(helperPath))
            {
                _status.SetFileTransferMessage("未找到 Mac 边缘文件助手");
                return;
            }

            try
            {
                _helper = Process.Start(new ProcessStartInfo(helperPath)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = false,
                    CreateNoWindow = true
                });

                if (_helper is null)
                {
                    _status.SetFileTransferMessage("Mac 边缘文件助手启动失败");
                    return;
                }

                _helper.OutputDataReceived += (_, args) =>
                {
                    if (!string.IsNullOrWhiteSpace(args.Data))
                    {
                        HandleHelperEvent(args.Data);
                    }
                };
                _helper.BeginOutputReadLine();
                _status.SetFileTransferMessage("Mac 边缘文件助手已就绪");
            }
            catch (Exception ex)
            {
                _status.SetError($"Mac 边缘文件助手失败：{ex.Message}");
                DisposeHelperLocked();
            }
        }
    }

    private void HandleHelperEvent(string line)
    {
        try
        {
            LogDiagnostic($"edge helper stdout {line}");
            EdgeDropEvent? drop = JsonSerializer.Deserialize<EdgeDropEvent>(
                line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (drop?.Kind != "drop" || drop.Paths.Length == 0)
            {
                return;
            }

            string transferId = string.IsNullOrWhiteSpace(drop.TransferId)
                ? $"mac-edge-{Guid.NewGuid():N}"
                : drop.TransferId;
            string[] paths = drop.Paths
                .Where(path => File.Exists(path) || Directory.Exists(path))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (paths.Length == 0)
            {
                _status.SetFileTransferMessage("已忽略边缘文件：没有可读取文件");
                return;
            }

            _status.SetFileTransferMessage($"正在发送到 Win 文件池：{paths.Length} 项");
            _ = Task.Run(async () =>
            {
                try
                {
                    await _fileTransfers.SendFilePoolPathsAsync(
                        transferId,
                        paths,
                        drop.X,
                        drop.Y,
                        CancellationToken.None).ConfigureAwait(false);
                    MacLocalDragCanceller.CancelDrag();
                    LogDiagnostic($"edge local drag cancel requested transferId={transferId}");
                }
                catch (Exception ex)
                {
                    LogDiagnostic($"edge send failed transferId={transferId} error={ex.Message}");
                    await _fileTransfers.SendCancelAsync(transferId, ex.Message).ConfigureAwait(false);
                    _status.SetError($"Mac 边缘文件发送失败：{ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            LogDiagnostic($"edge event parse failed error={ex.Message} line={line}");
        }
    }

    private void DisposeHelperLocked()
    {
        if (_helper is { HasExited: false })
        {
            try { _helper.Kill(entireProcessTree: true); } catch { }
        }
        try { _helper?.Dispose(); } catch { }
        _helper = null;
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

    public void Dispose()
    {
        lock (_sync)
        {
            DisposeHelperLocked();
        }
    }

    private sealed record EdgeDropEvent(
        string Kind,
        string TransferId,
        double X,
        double Y,
        string[] Paths);
}
