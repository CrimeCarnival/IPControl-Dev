using Microsoft.Win32;

namespace IPControl.Host;

internal static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Entry = "IPControl.Host";

    private static string Command()
    {
        string host = Path.Combine(AppContext.BaseDirectory, "IPControl.Host.exe");
        if (!File.Exists(host) || host.Length + 2 > 260)
            throw new InvalidOperationException("请使用路径不超过 258 个字符的 IPControl.Host.exe。");
        return $"\"{host}\"";
    }

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(Entry) as string, Command(), StringComparison.OrdinalIgnoreCase);
    }

    public static void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            string command = Command();
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            key.SetValue(Entry, command, RegistryValueKind.String);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (string.Equals(key?.GetValue(Entry) as string, Command(), StringComparison.OrdinalIgnoreCase))
                key!.DeleteValue(Entry, throwOnMissingValue: false);
        }

        if (IsEnabled() != enabled) throw new IOException("Windows 未保存启动项。");
    }
}
