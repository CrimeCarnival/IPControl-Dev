namespace IPControl.Shared;

public sealed class ScreenNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceId { get; set; } = "";
    public int DeviceIndex { get; set; }
    public string Name { get; set; } = "Device";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 47477;
    public bool IsDeleted { get; set; }
    public bool IsLocal { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public string DisplayId { get; set; } = "";
    public int PhysicalX { get; set; }
    public int PhysicalY { get; set; }
    public int PhysicalWidth { get; set; }
    public int PhysicalHeight { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string UpdatedBy { get; set; } = "";
}
