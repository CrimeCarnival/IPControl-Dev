using System.Text.Json;

namespace IPControl.Agent;

internal sealed class MacInputSharingSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly object _sync = new();
    private bool _mouseSharingEnabled = true;
    private bool _keyboardSharingEnabled = true;
    private bool _keyboardOnlyEnabled;
    private string _keyboardTargetDeviceId = "";

    public static MacInputSharingSettings Load()
    {
        MacInputSharingSettings settings = new();
        try
        {
            string path = StatePath();
            if (!File.Exists(path)) return settings;

            PersistedSettings? persisted = JsonSerializer.Deserialize<PersistedSettings>(
                File.ReadAllText(path),
                JsonOptions);
            if (persisted is null) return settings;

            settings.Update(
                persisted.MouseSharingEnabled,
                persisted.KeyboardSharingEnabled,
                persisted.KeyboardOnlyEnabled,
                persisted.KeyboardTargetDeviceId,
                save: false);
        }
        catch
        {
        }

        return settings;
    }

    public InputSharingSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new InputSharingSnapshot(
                _mouseSharingEnabled,
                _keyboardSharingEnabled,
                _keyboardOnlyEnabled,
                _keyboardTargetDeviceId);
        }
    }

    public void Update(
        bool mouseSharingEnabled,
        bool keyboardSharingEnabled,
        bool keyboardOnlyEnabled,
        string keyboardTargetDeviceId,
        bool save = true)
    {
        var next = new PersistedSettings(mouseSharingEnabled, keyboardSharingEnabled,
            keyboardOnlyEnabled && keyboardSharingEnabled, keyboardTargetDeviceId ?? "");
        lock (_sync)
        {
            if (save)
            {
                string path = StatePath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(next, JsonOptions));
            }
            _mouseSharingEnabled = next.MouseSharingEnabled;
            _keyboardSharingEnabled = next.KeyboardSharingEnabled;
            _keyboardOnlyEnabled = next.KeyboardOnlyEnabled;
            _keyboardTargetDeviceId = next.KeyboardTargetDeviceId;
        }
    }

    public bool CanSendKeyboardTo(HostDeviceState? device)
    {
        InputSharingSnapshot snapshot = Snapshot();
        if (!snapshot.KeyboardSharingEnabled || device is null) return false;
        return string.IsNullOrWhiteSpace(snapshot.KeyboardTargetDeviceId) ||
            string.Equals(snapshot.KeyboardTargetDeviceId, device.DeviceId, StringComparison.Ordinal);
    }

    private static string StatePath()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "Application Support", "IPControl", "input-sharing.json");
    }

    private sealed record PersistedSettings(
        bool MouseSharingEnabled,
        bool KeyboardSharingEnabled,
        bool KeyboardOnlyEnabled,
        string KeyboardTargetDeviceId);
}

internal sealed record InputSharingSnapshot(
    bool MouseSharingEnabled,
    bool KeyboardSharingEnabled,
    bool KeyboardOnlyEnabled,
    string KeyboardTargetDeviceId);
