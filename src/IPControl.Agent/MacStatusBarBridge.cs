using System.Diagnostics;
using System.Text.Json;

namespace IPControl.Agent;

internal sealed class MacStatusBarBridge : IDisposable
{
    private readonly AgentRuntimeStatus _status;
    private readonly string _statusUrl;
    private readonly Action _openWindow;
    private readonly Action _quit;
    private readonly Action<IReadOnlyList<string>> _uploadFiles;
    private readonly Action _cancelTransfers;
    private Process? _helper;

    public MacStatusBarBridge(
        AgentRuntimeStatus status,
        string statusUrl,
        Action openWindow,
        Action quit,
        Action<IReadOnlyList<string>> uploadFiles,
        Action cancelTransfers)
    {
        _status = status;
        _statusUrl = statusUrl.TrimEnd('/') + "/status.json";
        _openWindow = openWindow;
        _quit = quit;
        _uploadFiles = uploadFiles;
        _cancelTransfers = cancelTransfers;
    }

    public void Start()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("IPCONTROL_STATUS_ITEM") == "0")
        {
            return;
        }

        string helperPath = Path.Combine(AppContext.BaseDirectory, "IPControlStatusBarHelper");
        if (!File.Exists(helperPath))
        {
            _status.SetError("Status bar helper not found");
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
                CreateNoWindow = true,
                ArgumentList = { _statusUrl }
            });
            if (_helper is null)
            {
                return;
            }

            _helper.OutputDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data)) return;
                HandleEvent(args.Data);
            };
            _helper.BeginOutputReadLine();
        }
        catch (Exception ex)
        {
            _status.SetError($"Status bar helper failed: {ex.Message}");
        }
    }

    private void HandleEvent(string line)
    {
        try
        {
            StatusEvent? statusEvent = JsonSerializer.Deserialize<StatusEvent>(
                line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            switch (statusEvent?.Kind)
            {
                case "openWindow":
                    _openWindow();
                    break;
                case "quit":
                    _quit();
                    break;
                case "uploadFiles":
                    if (statusEvent.Paths is { Length: > 0 })
                    {
                        _uploadFiles(statusEvent.Paths);
                    }
                    break;
                case "cancelTransfers":
                    _cancelTransfers();
                    break;
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_helper is { HasExited: false })
        {
            try { _helper.Kill(entireProcessTree: true); } catch { }
        }
        try { _helper?.Dispose(); } catch { }
    }

    private sealed record StatusEvent(string Kind, string[]? Paths);
}
