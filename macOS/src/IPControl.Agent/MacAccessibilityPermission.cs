using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IPControl.Agent;

internal static class MacAccessibilityPermission
{
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    public static bool IsTrusted()
    {
        if (!OperatingSystem.IsMacOS()) return true;

        try
        {
            return AXIsProcessTrusted();
        }
        catch
        {
            return false;
        }
    }

    public static void OpenSettings()
    {
        if (!OperatingSystem.IsMacOS()) return;

        try
        {
            ProcessStartInfo info = new("/usr/bin/open") { UseShellExecute = false };
            info.ArgumentList.Add("x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility");
            Process.Start(info);
        }
        catch
        {
        }
    }

    [DllImport(ApplicationServices)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool AXIsProcessTrusted();
}
