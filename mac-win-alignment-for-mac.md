# IPControl macOS Agent 对齐文档

> 这是 Windows 侧给 Mac 的对齐目标。布局请求、编辑广播、冲突裁决与控制锁仍存在实现差异。Windows 端请先查阅[跨端同步日志](docs/sync-log.md)及[Mac 当前实现](docs/mac-win-alignment.md)。

本文档用于让 macOS Agent 与当前 Windows Host 对齐。Windows 仓库只实现 Win 端与共享协议；macOS 端请在独立 macOS Agent 项目中修改。

## 目标

- macOS Agent 既能作为 Windows Host 的受控端，也能逐步具备 Host 能力。
- 两端共享同一套设备身份、屏幕画布、控制锁、剪贴板、文件池协议。
- 新协议必须兼容旧 Windows Host：未知字段可忽略，未知 `Kind` 不应导致连接断开。

## 连接与能力握手

macOS Agent 在 `Hello` 包中补充以下字段：

```json
{
  "kind": "Hello",
  "deviceId": "stable-device-id",
  "deviceName": "MacBook",
  "deviceIndex": 2,
  "platform": "macos",
  "screenWidth": 3024,
  "screenHeight": 1964,
  "layoutVersion": 1,
  "layoutHash": "sha256-lower-hex",
  "updatedAt": "2026-06-14T10:00:00.0000000Z",
  "updatedBy": "stable-device-id",
  "capabilities": [
    "layout-sync",
    "control-lock",
    "remote-input",
    "clipboard-base64",
    "file-clipboard",
    "file-pool",
    "binary-input"
  ]
}
```

要求：

- `deviceId` 必须稳定保存，不能每次启动变化。
- `screenWidth/screenHeight` 使用 macOS 主显示器实际像素坐标，不能用点坐标误报。
- `capabilities` 只声明已实现能力；未实现不要声明。
- Windows Host 只有在看到对应能力后才启用新功能，因此可分阶段实现。

## 新增协议 Kind

macOS Agent 需要识别并可发送：

- `LayoutSyncRequest`
- `LayoutSync`
- `LayoutAck`
- `LayoutConflict`
- `ControlAcquire`
- `ControlGranted`
- `ControlDenied`
- `ControlRelease`
- `ControlHeartbeat`

已有文件与剪贴板协议继续保留：

- `Clipboard`
- `FileDragPreviewStart`
- `FileDragPreviewMove`
- `FileDragPreviewDrop`
- `FileDragPreviewCancel`
- `FileDragPreviewConsumed`
- `FileTransferStart`
- `FileTransferChunk`
- `FileTransferEnd`
- `FileTransferCancel`

## 屏幕画布同步

Windows Host 会在连接激活后发送：

1. `LayoutSyncRequest`
2. `LayoutSync`

macOS Agent 行为：

- 收到 `LayoutSyncRequest`：回发当前 macOS 端 `LayoutSync`。
- 收到 `LayoutSync`：按 `layoutVersion/layoutHash` 判断是否应用。
- 应用后回发 `LayoutAck`。
- 若本地布局版本更高，可回发本地 `LayoutSync`，不要直接覆盖高版本布局。

`LayoutSync` 字段：

```json
{
  "kind": "LayoutSync",
  "deviceId": "sender-device-id",
  "deviceName": "MacBook",
  "deviceIndex": 2,
  "platform": "macos",
  "layoutVersion": 12,
  "layoutHash": "sha256-lower-hex",
  "updatedAt": "2026-06-14T10:00:00.0000000Z",
  "updatedBy": "sender-device-id",
  "layoutNodes": [
    {
      "id": "local-or-remote-node-id",
      "deviceId": "stable-device-id",
      "deviceIndex": 1,
      "name": "Windows 主屏幕",
      "isLocal": false,
      "x": 0,
      "y": 0,
      "width": 2560,
      "height": 1440,
      "updatedAt": "2026-06-14T10:00:00.0000000Z",
      "updatedBy": "sender-device-id"
    }
  ]
}
```

坐标规则：

- 画布坐标是逻辑布局坐标，不是窗口坐标。
- 每个设备使用 `deviceId` 匹配，不要依赖名称。
- `deviceIndex` 用于 UI 编号，例如 1 号、2 号设备。
- 两端都可以拖动屏幕块；拖动后递增本地 `layoutVersion` 并广播 `LayoutSync`。
- 收到远端同步时必须保留本机真实物理显示器信息，只同步画布位置和逻辑分辨率。

冲突规则：

- `layoutVersion` 高者优先。
- 版本相同且 `layoutHash` 相同：忽略。
- 版本相同但 hash 不同：按 `updatedAt` 较新的布局应用；如仍相同，用 `deviceId` 字典序做稳定裁决。

## 双端控制锁

目的：避免 Win 控制 Mac、Mac 同时控制 Win 导致循环或抢控制。

进入远端前发送：

```json
{
  "kind": "ControlAcquire",
  "deviceId": "local-device-id",
  "targetDeviceId": "remote-device-id",
  "controlSessionId": "guid-no-dash"
}
```

目标端响应：

- 空闲：`ControlGranted`
- 正在控制别人或被别人控制：`ControlDenied`

释放时发送：

```json
{
  "kind": "ControlRelease",
  "deviceId": "local-device-id",
  "targetDeviceId": "remote-device-id",
  "controlSessionId": "same-id"
}
```

macOS Agent 要求：

- 声明 `control-lock` 后必须实现 acquire/granted/denied/release。
- 收到 `ControlAcquire` 且允许后，才接受该连接后续输入包控制本机。
- 收到 `ControlRelease` 或 `Release` 后清理控制状态。
- 双端同时请求时使用稳定裁决：可按 `deviceId` 字典序决定一方拒绝，避免死锁。
- 注入到 macOS 的本地事件不能再被 macOS Host 侧输入采集线程重新发送出去。

## Mac 控制 Win 的输入发送

若 macOS Agent/Host 要控制 Windows，应在获得 `ControlGranted` 后，通过 JSON Line 或二进制输入通道发送：

- `MouseMove`
- `MouseButton`
- `MouseWheel`
- `Key`
- `Release`

Windows Host 已支持接收这些输入包并注入本机。

键盘要求：

- `KeyCode` 使用 Windows VK。
- `ScanCode` 使用 Windows 扫描码。
- `IsExtendedKey` 必须正确标记方向键、Insert/Delete、Home/End、PageUp/PageDown、小键盘扩展键等。
- F1-F12、小键盘、CapsLock 必须完整映射。

鼠标要求：

- 相对移动优先：`DeltaX/DeltaY`。
- 绝对移动仅用于跨屏进入初始定位：`IsAbsolute=true, X/Y=Win屏幕坐标`。

## 剪贴板

文本剪贴板：

- 优先使用 `clipboardTextBase64`，UTF-8 编码。
- `clipboardText` 可保留兼容旧端。
- 不允许把非 ASCII 文本降级成问号。

```json
{
  "kind": "Clipboard",
  "clipboardKind": "text",
  "clipboardTextBase64": "5Lit5paH"
}
```

文件剪贴板：

1. 先发 `Clipboard` 元数据：

```json
{
  "kind": "Clipboard",
  "clipboardKind": "files",
  "transferId": "guid-no-dash",
  "fileCount": 2,
  "fileNames": ["a.png", "b.txt"],
  "totalBytes": 123456
}
```

2. 再按同一个 `transferId` 发送 `FileTransferStart/Chunk/End`。
3. `FileTransferChunk.fileDataBase64` 每片建议约 48KB 原始字节再 base64。

## 文件池与跨端拖拽

Win → Mac：

- Windows 将文件拖入边缘后自动发送到 Mac 文件池。
- Mac 收完后显示文件池窗口或边缘文件池 UI。
- 用户从 Mac 文件池拖出成功后，Mac 必须发送：

```json
{
  "kind": "FileDragPreviewConsumed",
  "transferId": "same-transfer-id"
}
```

Mac → Win：

- Mac 拖文件到与 Win 相邻边缘时，发送 `FileDragPreviewDrop`，再发送文件传输。
- Windows 收到 `FileDragPreviewDrop` 或批量 `FileTransferStart` 后会显示“来自 Mac 的文件池”。
- Windows 用户从文件池拖出后，Win 会发送 `FileDragPreviewConsumed`。
- Mac 收到 `FileDragPreviewConsumed` 后必须关闭对应文件池动画，按 `transferId` 匹配。

取消规则：

- 只有拖拽取消、离开缓冲区超过滞回距离、文件列表失效、连接断开时才发 `FileDragPreviewCancel` 或 `FileTransferCancel`。
- 已经发送 `FileDragPreviewDrop` 后不要再发 `FileDragPreviewCancel`。

## 性能约束

- RawInput/CGEvent 采集、鼠标合帧发送、键盘发送不得被 UI、剪贴板、心跳、文件 IO 阻塞。
- 鼠标移动使用固定节拍发送，建议 120Hz；网络差时可降到 60/90Hz。
- 文件 IO、base64 编码、缩略图生成必须后台异步。
- 输入通道应禁用 Nagle，并优先独立于控制/文件通道。

## Mac 端实现顺序建议

1. 在 `Hello` 中补齐 `deviceId/deviceName/platform/capabilities/screenWidth/screenHeight`。
2. 实现 `LayoutSyncRequest/LayoutSync/LayoutAck`，先只同步画布位置和逻辑分辨率。
3. 实现 `ControlAcquire/Granted/Denied/Release`，防止双端抢控制。
4. 实现 Mac 控制 Win 的输入发送，严格使用 Windows VK/ScanCode。
5. 对齐剪贴板：文本走 UTF-8 base64，文件走元数据 + 分片传输。
6. 对齐文件池：按 `transferId` 处理 `FileDragPreviewConsumed`，拖出后关闭动画。

## Win 端当前兼容点

- 未声明 `layout-sync`：Win 不发送布局同步。
- 未声明 `control-lock`：Win 继续使用旧的单向控制逻辑。
- 未声明 `remote-input`：Win 不要求 Mac 控制 Win。
- 未声明 `clipboard-base64`：Win 仍保留 `clipboardText`。
- 文件传输协议保持 JSON Line 兼容。
