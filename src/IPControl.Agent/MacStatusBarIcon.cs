using System.Runtime.InteropServices;

namespace IPControl.Agent;

internal static class MacStatusBarIcon
{
    private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private const double NSVariableStatusItemLength = -1.0;
    private static IntPtr _statusItem;
    private static IntPtr _portItem;
    private static IntPtr _panelItem;
    private static IntPtr _accessibilityItem;
    private static IntPtr _connectionItem;
    private static IntPtr _remoteItem;
    private static IntPtr _packetsItem;
    private static IntPtr _hostItem;
    private static IntPtr _fileItem;
    private static IntPtr _clipboardItem;
    private static IntPtr _errorItem;

    public static bool IsEnabled =>
        OperatingSystem.IsMacOS() &&
        Environment.GetEnvironmentVariable("IPCONTROL_STATUS_ITEM") != "0";

    public static void Run(AgentRuntimeStatus status)
    {
        if (!IsEnabled)
        {
            return;
        }

        try
        {
            NativeLibrary.Load(AppKit);

            IntPtr app = Send(GetClass("NSApplication"), "sharedApplication");
            if (app == IntPtr.Zero)
            {
                status.SetError("Status bar icon failed: NSApplication unavailable");
                return;
            }

            SendInt(app, "setActivationPolicy:", 1);

            IntPtr statusBar = Send(GetClass("NSStatusBar"), "systemStatusBar");
            if (statusBar == IntPtr.Zero)
            {
                status.SetError("Status bar icon failed: NSStatusBar unavailable");
                return;
            }

            _statusItem = Send(statusBar, "statusItemWithLength:", NSVariableStatusItemLength);
            if (_statusItem == IntPtr.Zero)
            {
                status.SetError("Status bar icon failed: status item unavailable");
                return;
            }

            IntPtr button = Send(_statusItem, "button");
            if (button == IntPtr.Zero)
            {
                status.SetError("Status bar icon failed: status button unavailable");
                return;
            }

            SetString(button, "setTitle:", "IPC");
            if (!TrySetSymbolImage(button))
            {
                SetString(button, "setTitle:", "↔");
            }

            CreateMenu(app, status);
            SetString(button, "setToolTip:", BuildToolTip(status));
            Console.WriteLine("macOS status bar item created.");
            Send(app, "finishLaunching");
            // Do not call [NSApp run] here; it blocks the main thread and may interfere with the menu bar.
            // The status item is visible without the event loop; its menu is non-functional.
        }
        catch (Exception ex)
        {
            status.SetError($"Status bar icon failed: {ex.Message}");
        }
    }

    private static bool TrySetSymbolImage(IntPtr button)
    {
        IntPtr imageName = CreateNSString("cursorarrow.motionlines");
        IntPtr description = CreateNSString("IPControl Agent");
        IntPtr image = Send(GetClass("NSImage"), "imageWithSystemSymbolName:accessibilityDescription:", imageName, description);
        if (image == IntPtr.Zero)
        {
            return false;
        }

        SendBool(image, "setTemplate:", true);
        Send(button, "setImage:", image);
        return true;
    }

    private static void CreateMenu(IntPtr app, AgentRuntimeStatus status)
    {
        IntPtr menu = Send(Send(GetClass("NSMenu"), "alloc"), "init");

        _portItem = AddInfoItem(menu, "");
        _panelItem = AddInfoItem(menu, "");
        _accessibilityItem = AddInfoItem(menu, "");
        _connectionItem = AddInfoItem(menu, "");
        _remoteItem = AddInfoItem(menu, "");
        _packetsItem = AddInfoItem(menu, "");
        _hostItem = AddInfoItem(menu, "");
        _fileItem = AddInfoItem(menu, "");
        _clipboardItem = AddInfoItem(menu, "");
        _errorItem = AddInfoItem(menu, "");

        Send(menu, "addItem:", Send(GetClass("NSMenuItem"), "separatorItem"));

        IntPtr quitItem = CreateMenuItem("退出 IPControl", "terminate:", "q");
        Send(quitItem, "setTarget:", app);
        Send(menu, "addItem:", quitItem);

        Send(_statusItem, "setMenu:", menu);
        RefreshMenuItems(status);
    }

    private static IntPtr AddInfoItem(IntPtr menu, string title)
    {
        IntPtr item = CreateMenuItem(title, null, "");
        SendBool(item, "setEnabled:", false);
        Send(menu, "addItem:", item);
        return item;
    }

    private static IntPtr CreateMenuItem(string title, string? action, string keyEquivalent)
    {
        IntPtr item = Send(GetClass("NSMenuItem"), "alloc");
        IntPtr titleString = CreateNSString(title);
        IntPtr actionSelector = string.IsNullOrWhiteSpace(action) ? IntPtr.Zero : GetSelector(action);
        IntPtr keyString = CreateNSString(keyEquivalent);
        return Send(item, "initWithTitle:action:keyEquivalent:", titleString, actionSelector, keyString);
    }

    private static void RefreshMenuItems(AgentRuntimeStatus status)
    {
        AgentStatusSnapshot snapshot = status.Snapshot();
        string connection = snapshot.IsAuthenticated
            ? "Authenticated"
            : snapshot.IsConnected ? "Pairing" : "Waiting";
        string remote = string.IsNullOrWhiteSpace(snapshot.RemoteEndpoint)
            ? "Not connected"
            : snapshot.RemoteEndpoint;
        string panel = string.IsNullOrWhiteSpace(snapshot.ControlPanelUrl)
            ? "控制面板: 未启动"
            : $"控制面板: {snapshot.ControlPanelUrl}";

        SetString(_portItem, "setTitle:", $"端口: {snapshot.Port}");
        SetString(_panelItem, "setTitle:", panel);
        SetString(_accessibilityItem, "setTitle:", $"辅助功能: {(snapshot.AccessibilityTrusted ? "已授权" : "需要授权")}");
        SetString(_connectionItem, "setTitle:", $"被控连接: {connection}");
        SetString(_remoteItem, "setTitle:", $"远端: {remote}");
        SetString(_packetsItem, "setTitle:", $"输入包: {snapshot.PacketCount}");
        SetString(_hostItem, "setTitle:", $"Host: {snapshot.HostMessage}");
        SetString(_fileItem, "setTitle:", $"文件: {snapshot.FileTransferMessage}");
        SetString(_clipboardItem, "setTitle:", $"剪贴板: {snapshot.ClipboardMessage}");
        SetString(_errorItem, "setTitle:", $"错误: {(string.IsNullOrWhiteSpace(snapshot.LastError) ? "无" : snapshot.LastError)}");
    }

    private static string BuildToolTip(AgentRuntimeStatus status)
    {
        AgentStatusSnapshot snapshot = status.Snapshot();
        string endpoint = string.IsNullOrWhiteSpace(snapshot.RemoteEndpoint)
            ? "waiting for Host"
            : snapshot.RemoteEndpoint;
        return $"IPControl Agent - {endpoint}";
    }

    private static void SetString(IntPtr receiver, string selectorName, string value)
    {
        IntPtr text = CreateNSString(value);
        Send(receiver, selectorName, text);
    }

    private static IntPtr CreateNSString(string value)
    {
        IntPtr nsString = Send(GetClass("NSString"), "alloc");
        return Send(nsString, "initWithUTF8String:", value);
    }

    private static IntPtr Send(IntPtr receiver, string selectorName)
    {
        return objc_msgSend(receiver, GetSelector(selectorName));
    }

    private static IntPtr Send(IntPtr receiver, string selectorName, double value)
    {
        return objc_msgSend(receiver, GetSelector(selectorName), value);
    }

    private static IntPtr Send(IntPtr receiver, string selectorName, IntPtr value)
    {
        return objc_msgSend(receiver, GetSelector(selectorName), value);
    }

    private static IntPtr Send(IntPtr receiver, string selectorName, IntPtr value1, IntPtr value2)
    {
        return objc_msgSend(receiver, GetSelector(selectorName), value1, value2);
    }

    private static IntPtr Send(IntPtr receiver, string selectorName, IntPtr value1, IntPtr value2, IntPtr value3)
    {
        return objc_msgSend(receiver, GetSelector(selectorName), value1, value2, value3);
    }

    private static IntPtr Send(IntPtr receiver, string selectorName, string value)
    {
        return objc_msgSend(receiver, GetSelector(selectorName), value);
    }

    private static void SendInt(IntPtr receiver, string selectorName, nint value)
    {
        objc_msgSend_int(receiver, GetSelector(selectorName), value);
    }

    private static void SendBool(IntPtr receiver, string selectorName, bool value)
    {
        objc_msgSend_bool(receiver, GetSelector(selectorName), value);
    }

    private static IntPtr GetClass(string name) => objc_getClass(name);

    private static IntPtr GetSelector(string name) => sel_registerName(name);

    [DllImport(ObjCLib)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjCLib)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, double value);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, IntPtr value);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, IntPtr value1, IntPtr value2);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, IntPtr value1, IntPtr value2, IntPtr value3);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_int(IntPtr receiver, IntPtr selector, nint value);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_bool(IntPtr receiver, IntPtr selector, bool value);
}
