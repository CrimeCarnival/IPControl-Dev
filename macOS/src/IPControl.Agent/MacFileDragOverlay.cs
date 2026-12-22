using System.Diagnostics;
using System.Text.Json;

namespace IPControl.Agent;

internal sealed class MacFileDragOverlay : IDisposable
{
    private readonly object _sync = new();
    private readonly Action<string>? _consumed;
    private readonly Action<string>? _cancelRequested;
    private Process? _helper;
    private StreamWriter? _writer;

    public MacFileDragOverlay(Action<string>? consumed = null, Action<string>? cancelRequested = null)
    {
        _consumed = consumed;
        _cancelRequested = cancelRequested;
    }

    public void Start(string transferId, double x, double y, IReadOnlyList<string> fileNames, int fileCount)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(transferId)) return;
        Send(new OverlayCommand("start", transferId, x, y, BuildTitle(fileNames, fileCount), ""));
    }

    public void Move(string transferId, double x, double y)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(transferId)) return;
        Send(new OverlayCommand("move", transferId, x, y, "", ""));
    }

    public void Drop(string transferId, double x, double y)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(transferId)) return;
        Send(new OverlayCommand("drop", transferId, x, y, "Mac device buffer", ""));
    }

    public void Progress(string transferId, double x, double y, string message, long receivedBytes, long totalBytes)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(transferId)) return;
        string payload = $"{receivedBytes}/{totalBytes}";
        Send(new OverlayCommand("progress", transferId, x, y, message, payload));
    }

    public void Complete(string transferId, string message)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(transferId)) return;
        Send(new OverlayCommand("complete", transferId, 0, 0, message, ""));
    }

    public void BufferReady(string transferId, double x, double y, string title, IEnumerable<string> paths)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(transferId)) return;
        string message = string.Join('\n', paths.Where(path => !string.IsNullOrWhiteSpace(path)));
        Send(new OverlayCommand("buffer", transferId, x, y, title, message));
    }

    public void Cancel(string transferId)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(transferId)) return;
        Send(new OverlayCommand("cancel", transferId, 0, 0, "", ""));
    }

    public void Remove(string transferId)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(transferId)) return;
        Send(new OverlayCommand("remove", transferId, 0, 0, "", ""));
    }

    private void Send(OverlayCommand command)
    {
        lock (_sync)
        {
            if (!EnsureHelperLocked())
            {
                ShowNotification(command);
                return;
            }

            try
            {
                string json = JsonSerializer.Serialize(command, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                _writer!.WriteLine(json);
                _writer.Flush();
            }
            catch
            {
                DisposeHelperLocked();
                ShowNotification(command);
            }
        }
    }

    private bool EnsureHelperLocked()
    {
        if (_helper is { HasExited: false } && _writer is not null)
        {
            return true;
        }

        DisposeHelperLocked();

        string helperPath = Path.Combine(AppContext.BaseDirectory, "IPControlDragOverlayHelper");
        if (!File.Exists(helperPath))
        {
            return false;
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
            _writer = _helper?.StandardInput;
            if (_helper is null || _writer is null)
            {
                return false;
            }

            _helper.OutputDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data))
                {
                    return;
                }
                HandleHelperEvent(args.Data);
            };
            _helper.BeginOutputReadLine();
            return true;
        }
        catch
        {
            DisposeHelperLocked();
            return false;
        }
    }

    private void DisposeHelperLocked()
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        if (_helper is { HasExited: false })
        {
            try { _helper.Kill(entireProcessTree: true); } catch { }
        }
        try { _helper?.Dispose(); } catch { }
        _helper = null;
    }

    private static void ShowNotification(OverlayCommand command)
    {
        if (command.Kind is not ("start" or "drop" or "complete")) return;
        string title = command.Kind == "complete" ? command.Title : "IPControl file drag";
        string message = command.Kind == "start" ? command.Title : command.Title;
        if (string.IsNullOrWhiteSpace(message)) return;

        try
        {
            string script = $"display notification {AppleScriptQuote(message)} with title {AppleScriptQuote(title)}";
            Process.Start(new ProcessStartInfo("/usr/bin/osascript")
            {
                UseShellExecute = false,
                ArgumentList = { "-e", script }
            });
        }
        catch
        {
        }
    }

    private static string AppleScriptQuote(string value)
    {
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static string BuildTitle(IReadOnlyList<string> fileNames, int fileCount)
    {
        string first = fileNames.Count > 0 && !string.IsNullOrWhiteSpace(fileNames[0])
            ? Path.GetFileName(fileNames[0])
            : "Files";
        int count = fileCount > 0 ? fileCount : Math.Max(fileNames.Count, 1);
        return count <= 1 ? first : $"{first} + {count - 1}";
    }

    private void HandleHelperEvent(string line)
    {
        try
        {
            LogDiagnostic($"helper stdout {line}");
            HelperEvent? helperEvent = JsonSerializer.Deserialize<HelperEvent>(
                line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (helperEvent?.Kind == "consumed" && !string.IsNullOrWhiteSpace(helperEvent.TransferId))
            {
                _consumed?.Invoke(helperEvent.TransferId);
            }
            if (helperEvent?.Kind == "cancelRequest" && !string.IsNullOrWhiteSpace(helperEvent.TransferId))
            {
                _cancelRequested?.Invoke(helperEvent.TransferId);
            }
        }
        catch
        {
        }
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

    private sealed record OverlayCommand(
        string Kind,
        string TransferId,
        double X,
        double Y,
        string Title,
        string Message);

    private sealed record HelperEvent(string Kind, string TransferId);
}
