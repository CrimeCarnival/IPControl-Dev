using System.Runtime.InteropServices;
using System.Text.Json;
using IPControl.Shared;

namespace IPControl.Host;

internal sealed class HostSettings
{
    public int MouseHz { get; set; } = 60;
    public bool UseBinaryInput { get; set; } = true;
    public bool UseTls { get; set; }
    public bool SyncClipboard { get; set; }
    public bool MouseSharingEnabled { get; set; } = true;
    public bool KeyboardSharingEnabled { get; set; } = true;
    public bool KeyboardOnlyEnabled { get; set; }
    public string KeyboardTargetDeviceId { get; set; } = "";
    public int ListenPort { get; set; } = 47477;
    public string LastHost { get; set; } = "";
    public int LastPort { get; set; } = 47477;
    public string DeviceId { get; set; } = "";
    public long LayoutVersion { get; set; } = 1;
    public string LayoutHash { get; set; } = "";
    public string LayoutUpdatedAt { get; set; } = "";
}

internal static class HostSettingsStore
{
    private static readonly string Path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IPControl", "settings.json");

    public static HostSettings Load()
    {
        try
        {
            if (!File.Exists(Path)) return new HostSettings();
            HostSettings? settings = JsonSerializer.Deserialize<HostSettings>(File.ReadAllText(Path));
            return settings ?? new HostSettings();
        }
        catch
        {
            return new HostSettings();
        }
    }

    public static void Save(HostSettings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        WriteJson(Path, settings);
    }

    public static void WriteJson<T>(string path, T data)
    {
        string staging = path + ".tmp";
        File.WriteAllText(staging, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(staging, path, overwrite: true);
    }
}

internal static class LayoutStore
{
    private static readonly string Path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IPControl", "layout.json");

    public static IReadOnlyList<ScreenNode> LoadOrDefault()
    {
        List<ScreenNode> localNodes = CreateLocalNodes();
        try
        {
            if (File.Exists(Path))
            {
                List<ScreenNode>? nodes = JsonSerializer.Deserialize<List<ScreenNode>>(File.ReadAllText(Path));
                if (nodes is { Count: > 0 })
                {
                    ApplySavedLocalLayout(localNodes, nodes.Where(node => node.IsLocal));
                    List<ScreenNode> remoteNodes = nodes
                        .Where(node => !node.IsLocal)
                        .Select(NormalizeRemoteIfNeeded)
                        .ToList();
                    return [.. localNodes, .. remoteNodes];
                }
            }
        }
        catch { }

        return localNodes;
    }

    private static List<ScreenNode> CreateLocalNodes()
    {
        List<ScreenNode> list = [];
        List<DisplaySnapshot> displays = Screen.AllScreens
            .Select(CreateDisplaySnapshot)
            .OrderByDescending(display => display.Screen.Primary)
            .ThenBy(display => display.Bounds.X)
            .ThenBy(display => display.Bounds.Y)
            .ToList();
        int originX = displays.Count > 0 ? displays.Min(display => display.Bounds.X) : 0;
        int originY = displays.Count > 0 ? displays.Min(display => display.Bounds.Y) : 0;

        for (int i = 0; i < displays.Count; i++)
        {
            DisplaySnapshot display = displays[i];
            string displayLabel = display.Screen.Primary ? "主屏幕" : $"副屏 {i + 1}";
            string name = displays.Count == 1 ? $"{Environment.MachineName}（本机）" : $"{Environment.MachineName} {displayLabel}";
            list.Add(new ScreenNode
            {
                Id = $"local:{display.DisplayId}",
                DisplayId = display.DisplayId,
                Name = name,
                IsLocal = true,
                X = display.Bounds.X - originX,
                Y = display.Bounds.Y - originY,
                Width = display.Bounds.Width,
                Height = display.Bounds.Height,
                PhysicalX = display.Bounds.X,
                PhysicalY = display.Bounds.Y,
                PhysicalWidth = display.Bounds.Width,
                PhysicalHeight = display.Bounds.Height
            });
        }

        return list;
    }

    private static DisplaySnapshot CreateDisplaySnapshot(Screen screen)
    {
        string displayId = screen.DeviceName;
        Rectangle bounds = TryGetDisplayBounds(screen.DeviceName, out Rectangle displayBounds)
            ? displayBounds
            : screen.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            bounds = screen.Bounds;
        }

        return new DisplaySnapshot(screen, displayId, bounds);
    }

    private static bool TryGetDisplayBounds(string deviceName, out Rectangle bounds)
    {
        DevMode mode = new();
        mode.dmSize = (ushort)Marshal.SizeOf<DevMode>();
        if (EnumDisplaySettings(deviceName, -1, ref mode) && mode.dmPelsWidth > 0 && mode.dmPelsHeight > 0)
        {
            bounds = new Rectangle(mode.dmPositionX, mode.dmPositionY, (int)mode.dmPelsWidth, (int)mode.dmPelsHeight);
            return true;
        }

        bounds = Rectangle.Empty;
        return false;
    }

    private static void ApplySavedLocalLayout(List<ScreenNode> currentLocals, IEnumerable<ScreenNode> savedLocals)
    {
        List<ScreenNode> saved = savedLocals.ToList();
        foreach (ScreenNode current in currentLocals)
        {
            ScreenNode? match = saved.FirstOrDefault(node =>
                !string.IsNullOrWhiteSpace(current.DisplayId) &&
                (node.DisplayId == current.DisplayId || node.Id == current.Id));
            if (match is null) continue;

            current.X = match.X;
            current.Y = match.Y;
            if (match.PhysicalWidth == current.PhysicalWidth && match.PhysicalHeight == current.PhysicalHeight &&
                IsValidDimension(match.Width) && IsValidDimension(match.Height))
            {
                current.Width = match.Width;
                current.Height = match.Height;
            }
            if (!string.IsNullOrWhiteSpace(match.Name)) current.Name = match.Name;
        }
    }

    private static ScreenNode NormalizeRemoteIfNeeded(ScreenNode node)
    {
        if (node.Width <= 0) node.Width = 1440;
        if (node.Height <= 0) node.Height = 900;
        return node;
    }

    public static void Save(IEnumerable<ScreenNode> nodes)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        HostSettingsStore.WriteJson(Path, nodes);
    }

    private static bool IsValidDimension(int value) => value is > 0 and < 100000;

    private sealed record DisplaySnapshot(Screen Screen, string DisplayId, Rectangle Bounds);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DevMode devMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct DevMode
    {
        private const int CchDevName = 32;
        private const int CchFormName = 32;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchDevName)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchFormName)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }
}

