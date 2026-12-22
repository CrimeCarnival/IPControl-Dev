using System.Diagnostics;

namespace IPControl.Agent;

internal sealed class MacNativeHostWindow : IDisposable
{
    private readonly string _url;
    private readonly Action? _closed;
    private Process? _helper;
    private StreamWriter? _writer;

    public MacNativeHostWindow(string url, Action? closed = null)
    {
        _url = url;
        _closed = closed;
    }

    public void Start()
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(_url))
        {
            return;
        }

        string helperPath = Path.Combine(AppContext.BaseDirectory, "IPControlHostWindow");
        if (!File.Exists(helperPath))
        {
            OpenUrlFallback();
            return;
        }

        try
        {
            _helper = Process.Start(new ProcessStartInfo(helperPath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true,
                ArgumentList = { _url }
            });
            _writer = _helper?.StandardInput;
            if (_helper is not null && _closed is not null)
            {
                _helper.EnableRaisingEvents = true;
                _helper.Exited += (_, _) => _closed();
            }
        }
        catch
        {
            OpenUrlFallback();
        }
    }

    public void Show()
    {
        if (_helper is null || _helper.HasExited)
        {
            Start();
            return;
        }

        try
        {
            _writer?.WriteLine("show");
            _writer?.Flush();
        }
        catch
        {
        }
    }

    private void OpenUrlFallback()
    {
        try
        {
            ProcessStartInfo info = new("/usr/bin/open") { UseShellExecute = false };
            info.ArgumentList.Add(_url);
            Process.Start(info);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        try { _writer?.Dispose(); } catch { }
        if (_helper is { HasExited: false })
        {
            try { _helper.Kill(entireProcessTree: true); } catch { }
        }
        try { _helper?.Dispose(); } catch { }
    }
}
