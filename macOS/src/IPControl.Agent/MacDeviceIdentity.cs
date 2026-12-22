using System.Text.Json;

namespace IPControl.Agent;

internal sealed record MacDeviceIdentity(
    string DeviceId,
    string DeviceName,
    int DeviceIndex,
    string Platform,
    string[] Capabilities)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static MacDeviceIdentity LoadOrCreate()
    {
        string path = StatePath();
        try
        {
            if (File.Exists(path))
            {
                PersistedIdentity? persisted = JsonSerializer.Deserialize<PersistedIdentity>(
                    File.ReadAllText(path),
                    JsonOptions);
                if (!string.IsNullOrWhiteSpace(persisted?.DeviceId))
                {
                    return new MacDeviceIdentity(
                        persisted.DeviceId,
                        string.IsNullOrWhiteSpace(persisted.DeviceName) ? Environment.MachineName : persisted.DeviceName,
                        Math.Max(persisted.DeviceIndex, 1),
                        "macos",
                        CurrentCapabilities());
                }
            }
        }
        catch
        {
        }

        MacDeviceIdentity identity = new(
            Guid.NewGuid().ToString("N"),
            Environment.MachineName,
            1,
            "macos",
            CurrentCapabilities());
        identity.Save();
        return identity;
    }

    public void Save()
    {
        try
        {
            string path = StatePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(
                path,
                JsonSerializer.Serialize(new PersistedIdentity(DeviceId, DeviceName, DeviceIndex), JsonOptions));
        }
        catch
        {
        }
    }

    private static string[] CurrentCapabilities() =>
    [
        "layout-sync",
        "control-lock",
        "remote-input",
        "clipboard",
        "clipboard-sync",
        "clipboard-base64",
        "file-pool",
        "binary-input"
    ];

    private static string StatePath()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "Application Support", "IPControl", "agent-identity.json");
    }

    private sealed record PersistedIdentity(string DeviceId, string DeviceName, int DeviceIndex);
}
