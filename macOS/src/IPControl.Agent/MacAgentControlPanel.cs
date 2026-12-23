using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace IPControl.Agent;

internal sealed class MacAgentControlPanel : IAsyncDisposable
{
    private readonly AgentRuntimeStatus _status;
    private readonly AgentFileTransferService _fileTransfers;
    private readonly MacHostService _hostService;
    private readonly MacLayoutService _layout;
    private readonly MacInputSharingSettings _inputSharing;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    private MacAgentControlPanel(AgentRuntimeStatus status, AgentFileTransferService fileTransfers, MacHostService hostService, MacLayoutService layout, MacInputSharingSettings inputSharing)
    {
        _status = status;
        _fileTransfers = fileTransfers;
        _hostService = hostService;
        _layout = layout;
        _inputSharing = inputSharing;
    }

    public string Url { get; private set; } = "";

    public void OpenInBrowser()
    {
        if (!string.IsNullOrWhiteSpace(Url))
        {
            OpenSystemSettings(Url);
        }
    }

    public static MacAgentControlPanel? TryStart(AgentRuntimeStatus status, AgentFileTransferService fileTransfers, MacHostService hostService, MacLayoutService layout, MacInputSharingSettings inputSharing)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        int startPort = TryGetConfiguredPort();
        for (int port = startPort; port <= Math.Min(65535, startPort + 9); port++)
        {
            MacAgentControlPanel panel = new(status, fileTransfers, hostService, layout, inputSharing);
            string prefix = $"http://127.0.0.1:{port}/";
            try
            {
                panel._listener.Prefixes.Add(prefix);
                panel._listener.Start();
                panel.Url = prefix;
                status.SetControlPanelUrl(prefix);
                panel._loopTask = Task.Run(panel.ListenAsync);
                return panel;
            }
            catch (HttpListenerException)
            {
                panel._listener.Close();
            }
            catch (InvalidOperationException)
            {
                panel._listener.Close();
            }
        }

        status.SetError($"Could not start local control panel on 127.0.0.1:{startPort}-{Math.Min(65535, startPort + 9)}");
        return null;
    }

    private async Task ListenAsync()
    {
        while (!_cts.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch when (_cts.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (HttpListenerException)
            {
                return;
            }

            _ = HandleAsync(context);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            string path = context.Request.Url?.AbsolutePath ?? "/";
            string? origin = context.Request.Headers["Origin"];
            if (origin is not null && !string.Equals(origin, Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = 403;
                context.Response.Close();
                return;
            }

            if (context.Request.HttpMethod != "POST" &&
                path is "/host/scan" or "/host/connect" or "/host/disconnect" or "/layout/update" or "/input-sharing/update"
                or "/send-batch-start" or "/send-directory" or "/send-file" or "/send-batch-end")
            {
                context.Response.StatusCode = 405;
                context.Response.Headers["Allow"] = "POST";
                context.Response.Close();
                return;
            }

            switch (path)
            {
                case "/":
                case "/panel.css":
                case "/panel.js":
                case "/transfers.js":
                    await WriteAssetAsync(context.Response, path == "/" ? "index.html" : path[1..]).ConfigureAwait(false);
                    break;
                case "/panel.json":
                    await WriteJsonAsync(context.Response, new
                    {
                        Status = _status.Snapshot(),
                        Layout = _layout.Snapshot(),
                        Devices = _hostService.Devices,
                        CanSend = _fileTransfers.HasConnectedHost,
                        OutgoingId = _hostService.OutgoingDeviceId,
                        Addresses = GetLocalIPv4Addresses().ToArray()
                    }).ConfigureAwait(false);
                    break;
                case "/status.json":
                    await WriteJsonAsync(context.Response, _status.Snapshot()).ConfigureAwait(false);
                    break;
                case "/host/devices.json":
                    await WriteJsonAsync(context.Response, _hostService.Devices).ConfigureAwait(false);
                    break;
                case "/input-sharing.json":
                    var sharing = _inputSharing.Snapshot();
                    await WriteJsonAsync(context.Response, new
                    {
                        sharing.MouseSharingEnabled,
                        sharing.KeyboardSharingEnabled,
                        sharing.KeyboardOnlyEnabled,
                        sharing.KeyboardTargetDeviceId,
                        LoginStartup = MacLoginStartup.Read()
                    }).ConfigureAwait(false);
                    break;
                case "/input-sharing/update":
                    await HandleInputSharingUpdateAsync(context).ConfigureAwait(false);
                    break;
                case "/layout.json":
                    await WriteLayoutAsync(context.Response).ConfigureAwait(false);
                    break;
                case "/layout/update":
                    await HandleLayoutUpdateAsync(context).ConfigureAwait(false);
                    break;
                case "/host/scan":
                    await HandleHostScanAsync(context).ConfigureAwait(false);
                    break;
                case "/host/connect":
                    await HandleHostConnectAsync(context).ConfigureAwait(false);
                    break;
                case "/host/disconnect":
                    await HandleHostDisconnectAsync(context).ConfigureAwait(false);
                    break;
                case "/open-accessibility":
                    MacAccessibilityPermission.OpenSettings();
                    RedirectHome(context.Response);
                    break;
                case "/open-input-monitoring":
                    OpenSystemSettings("x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent");
                    RedirectHome(context.Response);
                    break;
                case "/open-control-panel":
                    OpenSystemSettings(Url);
                    RedirectHome(context.Response);
                    break;
                case "/send-batch-start":
                    await HandleSendBatchStartAsync(context).ConfigureAwait(false);
                    break;
                case "/send-directory":
                    await HandleSendDirectoryAsync(context).ConfigureAwait(false);
                    break;
                case "/send-file":
                    await HandleSendFileAsync(context).ConfigureAwait(false);
                    break;
                case "/send-batch-end":
                    await HandleSendBatchEndAsync(context).ConfigureAwait(false);
                    break;
                default:
                    context.Response.StatusCode = 404;
                    await WriteHtmlAsync(context.Response, "Not found").ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            _status.SetError($"Control panel error: {ex.Message}");
            if (context.Response.OutputStream.CanWrite)
            {
                context.Response.StatusCode = 500;
                await WriteHtmlAsync(context.Response, "Internal server error").ConfigureAwait(false);
            }
        }
    }

    private async Task HandleSendBatchStartAsync(HttpListenerContext context)
    {
        if (!await EnsureConnectedAsync(context.Response).ConfigureAwait(false)) return;
        using JsonDocument doc = await JsonDocument.ParseAsync(context.Request.InputStream).ConfigureAwait(false);
        string transferId = ReadString(doc.RootElement, "transferId");
        int fileCount = ReadInt(doc.RootElement, "fileCount");
        long totalBytes = ReadLong(doc.RootElement, "totalBytes");
        string[] fileNames = ReadStringArray(doc.RootElement, "fileNames");
        await _fileTransfers.SendBatchStartAsync(transferId, fileCount, totalBytes, fileNames, CancellationToken.None).ConfigureAwait(false);
        _status.SetFileTransferMessage($"正在发送 {fileCount} 个文件");
        await WritePlainAsync(context.Response, "ok").ConfigureAwait(false);
    }

    private async Task HandleInputSharingUpdateAsync(HttpListenerContext context)
    {
        using JsonDocument doc = await JsonDocument.ParseAsync(context.Request.InputStream).ConfigureAwait(false);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("loginStartup", out var startup))
        {
            if (context.Request.Headers["Origin"] != Url.TrimEnd('/') ||
                context.Request.ContentType?.Split(';')[0].Trim() != "application/json" ||
                startup.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                context.Response.StatusCode = 400;
                await WritePlainAsync(context.Response, "请从本机设置界面更改开机启动。").ConfigureAwait(false);
                return;
            }

            try
            {
                var state = MacLoginStartup.SetEnabled(startup.GetBoolean());
                if (!state.Available || state.Enabled != startup.GetBoolean())
                    throw new InvalidOperationException(state.Message.Length > 0 ? state.Message : "系统未保存登录项。");
                if (state.NeedsApproval)
                    context.Response.Headers["X-Login-Startup"] = "requires-approval";
            }
            catch (Exception ex)
            {
                context.Response.StatusCode = 409;
                await WritePlainAsync(context.Response, $"无法更改开机启动：{ex.Message}").ConfigureAwait(false);
                return;
            }
        }
        _inputSharing.Update(
            ReadBool(root, "mouseSharingEnabled", defaultValue: true),
            ReadBool(root, "keyboardSharingEnabled", defaultValue: true),
            ReadBool(root, "keyboardOnlyEnabled", defaultValue: false),
            ReadString(root, "keyboardTargetDeviceId"));
        _status.SetHostMessage("键鼠共享设置已更新");
        await WritePlainAsync(context.Response, "ok").ConfigureAwait(false);
    }

    private async Task WriteLayoutAsync(HttpListenerResponse response)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            _layout.Snapshot(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        response.ContentType = "application/json; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private async Task HandleLayoutUpdateAsync(HttpListenerContext context)
    {
        using JsonDocument doc = await JsonDocument.ParseAsync(context.Request.InputStream).ConfigureAwait(false);
        JsonElement root = doc.RootElement;
        string deviceId = ReadString(root, "deviceId");
        bool remove = root.TryGetProperty("isDeleted", out JsonElement deleted) && deleted.ValueKind == JsonValueKind.True;
        if (_layout.GetScreen(deviceId) is not { } screen || (screen.IsLocal && remove) ||
            ReadInt(root, "width") is < 1 or > 65535 || ReadInt(root, "height") is < 1 or > 65535)
        {
            context.Response.StatusCode = 400;
            await WritePlainAsync(context.Response, "屏幕不存在或布局参数无效").ConfigureAwait(false);
            return;
        }
        await _layout.UpdateBlockAsync(
            deviceId,
            ReadInt(root, "x"),
            ReadInt(root, "y"),
            ReadInt(root, "width"),
            ReadInt(root, "height"),
            remove,
            CancellationToken.None).ConfigureAwait(false);
        await WritePlainAsync(context.Response, "ok").ConfigureAwait(false);
    }

    private async Task HandleHostScanAsync(HttpListenerContext context)
    {
        IReadOnlyList<HostDeviceState> devices = await _hostService.ScanAsync(CancellationToken.None).ConfigureAwait(false);
        await WriteJsonAsync(context.Response, devices).ConfigureAwait(false);
    }

    private async Task HandleHostConnectAsync(HttpListenerContext context)
    {
        string host = Query(context, "host");
        string portText = Query(context, "port");
        if (!int.TryParse(portText.Length == 0 ? "47477" : portText, out int port) || port is < 1 or > 65535 || Uri.CheckHostName(host) == UriHostNameType.Unknown ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(host, out var address) && (IPAddress.IsLoopback(address) ||
                (port == _status.Port && GetLocalIPv4Addresses().Contains(address.ToString())))))
        {
            context.Response.StatusCode = 400;
            await WritePlainAsync(context.Response, "请输入其他设备的地址和有效端口").ConfigureAwait(false);
            return;
        }
        await _hostService.ConnectAsync(host, port, CancellationToken.None).ConfigureAwait(false);
        await WritePlainAsync(context.Response, "ok").ConfigureAwait(false);
    }

    private async Task HandleHostDisconnectAsync(HttpListenerContext context)
    {
        await _hostService.DisconnectAsync().ConfigureAwait(false);
        await WritePlainAsync(context.Response, "ok").ConfigureAwait(false);
    }

    private async Task HandleSendDirectoryAsync(HttpListenerContext context)
    {
        if (!await EnsureConnectedAsync(context.Response).ConfigureAwait(false)) return;
        using JsonDocument doc = await JsonDocument.ParseAsync(context.Request.InputStream).ConfigureAwait(false);
        await _fileTransfers.SendDirectoryStartAsync(
            ReadString(doc.RootElement, "transferId"),
            ReadString(doc.RootElement, "relativePath"),
            CancellationToken.None).ConfigureAwait(false);
        await WritePlainAsync(context.Response, "ok").ConfigureAwait(false);
    }

    private async Task HandleSendFileAsync(HttpListenerContext context)
    {
        if (!await EnsureConnectedAsync(context.Response).ConfigureAwait(false)) return;
        string transferId = Query(context, "transferId");
        string relativePath = Query(context, "relativePath");
        string fileName = Query(context, "fileName");
        long fileSize = long.TryParse(Query(context, "fileSize"), out long parsedSize) ? parsedSize : context.Request.ContentLength64;
        await _fileTransfers.SendUploadedFileAsync(
            transferId,
            relativePath,
            fileName,
            fileSize,
            context.Request.InputStream,
            CancellationToken.None).ConfigureAwait(false);
        await WritePlainAsync(context.Response, "ok").ConfigureAwait(false);
    }

    private async Task HandleSendBatchEndAsync(HttpListenerContext context)
    {
        if (!await EnsureConnectedAsync(context.Response).ConfigureAwait(false)) return;
        string transferId = Query(context, "transferId");
        await _fileTransfers.SendBatchEndAsync(transferId, CancellationToken.None).ConfigureAwait(false);
        _status.SetFileTransferMessage("发送完成");
        await WritePlainAsync(context.Response, "ok").ConfigureAwait(false);
    }

    private async Task<bool> EnsureConnectedAsync(HttpListenerResponse response)
    {
        if (!_fileTransfers.HasConnectedHost)
        {
            response.StatusCode = 409;
            await WritePlainAsync(response, "请先连接设备").ConfigureAwait(false);
            return false;
        }
        return true;
    }

    private static async Task WriteHtmlAsync(HttpListenerResponse response, string html)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(html);
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private static async Task WriteAssetAsync(HttpListenerResponse response, string file)
    {
        using Stream asset = typeof(MacAgentControlPanel).Assembly.GetManifestResourceStream("Panel/" + file)
            ?? throw new FileNotFoundException(file);
        response.ContentType = Path.GetExtension(file) switch
        {
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            _ => "text/html; charset=utf-8"
        };
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
        response.ContentLength64 = asset.Length;
        await asset.CopyToAsync(response.OutputStream).ConfigureAwait(false);
        response.Close();
    }

    private static async Task WriteJsonAsync<T>(HttpListenerResponse response, T snapshot)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        response.ContentType = "application/json; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private static async Task WritePlainAsync(HttpListenerResponse response, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        response.ContentType = "text/plain; charset=utf-8";
        response.Headers["Cache-Control"] = "no-store";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private static void RedirectHome(HttpListenerResponse response)
    {
        response.Redirect("/");
        response.Close();
    }

    private static void OpenSystemSettings(string target)
    {
        try
        {
            ProcessStartInfo info = new("/usr/bin/open") { UseShellExecute = false };
            info.ArgumentList.Add(target);
            Process.Start(info);
        }
        catch
        {
        }
    }

    private static int TryGetConfiguredPort()
    {
        string? value = Environment.GetEnvironmentVariable("IPCONTROL_UI_PORT");
        return int.TryParse(value, out int port) && port is > 0 and < 65536 ? port : 47478;
    }

    private static IEnumerable<string> GetLocalIPv4Addresses()
    {
        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (UnicastIPAddressInformation address in ni.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    yield return address.Address.ToString();
                }
            }
        }
    }

    private static string Query(HttpListenerContext context, string name)
    {
        return context.Request.QueryString[name] ?? "";
    }

    private static string ReadString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) ? value.GetString() ?? "" : "";
    }

    private static int ReadInt(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int result) ? result : 0;
    }

    private static long ReadLong(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.TryGetInt64(out long result) ? result : 0;
    }

    private static bool ReadBool(JsonElement element, string name, bool defaultValue)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return defaultValue;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out int number) => number != 0,
            JsonValueKind.String when bool.TryParse(value.GetString(), out bool parsed) => parsed,
            _ => defaultValue
        };
    }

    private static string[] ReadStringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<string> result = [];
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                result.Add(item.GetString() ?? "");
            }
        }
        return result.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Close();
        if (_loopTask is not null)
        {
            await _loopTask.ConfigureAwait(false);
        }
        _cts.Dispose();
    }
}
