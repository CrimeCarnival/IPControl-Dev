using System.Text.Json.Serialization;

namespace IPControl.Shared;

[JsonConverter(typeof(JsonStringEnumConverter<InputPacketKind>))]
public enum InputPacketKind
{
    Hello,
    Auth,
    MouseMove,
    MouseButton,
    MouseWheel,
    Key,
    Release,
    Ping,
    Pong,
    Clipboard,
    FileDragPreviewStart,
    FileDragPreviewMove,
    FileDragPreviewDrop,
    FileDragPreviewConsumed,
    FileDragPreviewCancel,
    FileTransferStart,
    FileTransferChunk,
    FileTransferEnd,
    FileTransferCancel,
    LayoutSyncRequest,
    LayoutSync,
    LayoutAck,
    LayoutConflict,
    ControlAcquire,
    ControlGranted,
    ControlDenied,
    ControlRelease,
    ControlHeartbeat
}

public sealed record InputPacket
{
    public InputPacketKind Kind { get; init; }
    public string Source { get; init; } = Environment.MachineName;
    public double X { get; init; }
    public double Y { get; init; }
    public int DeltaX { get; init; }
    public int DeltaY { get; init; }
    public int WheelDelta { get; init; }
    public string Button { get; init; } = "";
    public bool IsDown { get; init; }
    public int KeyCode { get; init; }
    public int ScanCode { get; init; }
    public bool IsExtendedKey { get; init; }
    public string Text { get; init; } = "";
    public bool IsAbsolute { get; init; }

    /// <summary>
    /// Challenge token sent by the Agent in the Hello packet (8 hex chars).
    /// </summary>
    public string Challenge { get; init; } = "";
    public string PairingToken { get; init; } = "";

    /// <summary>
    /// SHA-256 fingerprint of the TLS certificate presented by the Host.
    /// </summary>
    public string CertFingerprint { get; init; } = "";

    /// <summary>
    /// Primary screen width reported by the Agent in the Hello packet.
    /// </summary>
    public int ScreenWidth { get; init; }

    /// <summary>
    /// Primary screen height reported by the Agent in the Hello packet.
    /// </summary>
    public int ScreenHeight { get; init; }
    public string DeviceId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public int DeviceIndex { get; init; }
    public string Platform { get; init; } = "";
    public long LayoutVersion { get; init; }
    public string LayoutHash { get; init; } = "";
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string UpdatedBy { get; init; } = "";
    public string[] Capabilities { get; init; } = [];

    /// <summary>
    /// Agent can accept the low-latency binary input channel after JSON pairing.
    /// </summary>
    public bool SupportsBinaryInput { get; init; }

    /// <summary>
    /// Binary input protocol version supported by the Agent.
    /// </summary>
    public int BinaryInputVersion { get; init; }

    /// <summary>
    /// Clipboard text content (Host → Agent sync).
    /// </summary>
    public string ClipboardText { get; init; } = "";
    public string ClipboardTextBase64 { get; init; } = "";
    public string ClipboardKind { get; init; } = "";

    public string TransferId { get; init; } = "";
    public double DropX { get; init; }
    public double DropY { get; init; }
    public string[] FileNames { get; init; } = [];
    public string FileName { get; init; } = "";
    public string RelativePath { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long FileSize { get; init; }
    public long TotalBytes { get; init; }
    public int FileCount { get; init; }
    public long FileOffset { get; init; }
    public string FileDataBase64 { get; init; } = "";
    public string ErrorMessage { get; init; } = "";

    public ScreenLayoutBlock[] LayoutScreens { get; init; } = [];
    public ScreenLayoutBlock[] LayoutNodes { get; init; } = [];
    public string ControlToken { get; init; } = "";
    public string ControlOwnerDeviceId { get; init; } = "";
    public string ControlSessionId { get; init; } = "";
    public string TargetDeviceId { get; init; } = "";
    public string Reason { get; init; } = "";
}

public sealed record ScreenLayoutBlock
{
    public string Id { get; init; } = "";
    public string DeviceId { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public int DeviceIndex { get; init; }
    public string Name { get; init; } = "";
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool IsLocal { get; init; }
    public int PhysicalWidth { get; init; }
    public int PhysicalHeight { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string UpdatedBy { get; init; } = "";
    public bool IsDeleted { get; init; }
}
