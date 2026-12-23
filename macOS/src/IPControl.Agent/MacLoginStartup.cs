using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace IPControl.Agent;

internal sealed record LoginStartupState(bool Enabled, bool Available, string Message = "", bool NeedsApproval = false);

internal static class MacLoginStartup
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string ServiceManagement = "/System/Library/Frameworks/ServiceManagement.framework/ServiceManagement";
    private static readonly Lazy<nint> Framework = new(() => NativeLibrary.Load(ServiceManagement));
    private static readonly object Sync = new();

    private enum ServiceStatus { NotRegistered, Enabled, RequiresApproval, NotFound }

    public static LoginStartupState Read()
    {
        try { return Access(null); }
        catch (Exception ex) { return new(false, false, $"无法读取登录项：{ex.Message}"); }
    }

    public static LoginStartupState SetEnabled(bool enabled) => Access(enabled);

    private static LoginStartupState Access(bool? enabled)
    {
        var bundle = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Parent;
        if (!OperatingSystem.IsMacOS() || bundle is null || !bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(Environment.ProcessPath) != "IPControl.Agent.bin")
            return new(false, false, "请从“应用程序”打开 IPControl Agent.app 后设置。");

        lock (Sync)
        {
            if (!OperatingSystem.IsMacOSVersionAtLeast(13))
                return LegacyLoginItem(bundle.FullName, enabled);

            _ = Framework.Value;
            nint pool = objc_autoreleasePoolPush();
            try
            {
                nint service = Send(objc_getClass("SMAppService"), sel_registerName("mainAppService"));
                if (service == 0) throw new InvalidOperationException("无法访问系统登录项。");

                ServiceStatus Status() => (ServiceStatus)Send(service, sel_registerName("status"));
                var status = Status();
                if ((enabled == true && status is ServiceStatus.NotRegistered or ServiceStatus.NotFound) ||
                    (enabled == false && status is ServiceStatus.Enabled or ServiceStatus.RequiresApproval))
                {
                    string action = enabled.Value ? "registerAndReturnError:" : "unregisterAndReturnError:";
                    bool success = ChangeRegistration(service, sel_registerName(action), out nint error);
                    status = Status();
                    if (!success && !(enabled.Value && status == ServiceStatus.RequiresApproval))
                    {
                        nint description = Send(error, sel_registerName("localizedDescription"));
                        string? reason = Marshal.PtrToStringUTF8(Send(description, sel_registerName("UTF8String")));
                        throw new InvalidOperationException(reason ?? "系统未保存登录项。");
                    }
                }

                return status switch
                {
                    ServiceStatus.Enabled => new(true, true),
                    ServiceStatus.NotRegistered or ServiceStatus.NotFound => new(false, true),
                    ServiceStatus.RequiresApproval => new(true, true,
                        "尚未生效。请在“系统设置 → 通用 → 登录项”中允许 IPControl，或关闭开关取消注册。", true),
                    _ => new(false, false, "无法识别登录项状态，请在系统设置中检查。")
                };
            }
            finally { objc_autoreleasePoolPop(pool); }
        }
    }

    private static LoginStartupState LegacyLoginItem(string bundlePath, bool? enabled)
    {
        const string label = "com.ipcontrol.agent.login";
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
        string path = Path.Combine(directory, label + ".plist");
        if (enabled == true)
        {
            var plist = new XDocument(new XDeclaration("1.0", "utf-8", null),
                new XElement("plist", new XAttribute("version", "1.0"), new XElement("dict",
                    new XElement("key", "Label"), new XElement("string", label),
                    new XElement("key", "ProgramArguments"), new XElement("array",
                        new XElement("string", "/usr/bin/open"), new XElement("string", bundlePath)),
                    new XElement("key", "RunAtLoad"), new XElement("true"))));
            Directory.CreateDirectory(directory);
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                plist.Save(temp);
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        else if (enabled == false)
        {
            File.Delete(path);
        }
        return new(File.Exists(path), true);
    }

    [DllImport(ObjC)] private static extern nint objc_autoreleasePoolPush();
    [DllImport(ObjC)] private static extern void objc_autoreleasePoolPop(nint pool);
    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool ChangeRegistration(nint receiver, nint selector, out nint error);
}
