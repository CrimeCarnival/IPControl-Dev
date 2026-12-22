# IPControl macOS Agent 与 Windows Host 对齐说明

> 2026-12-21 更新。请先阅读[跨端同步日志](sync-log.md)，按其中的 Windows 对齐清单和双机用例验收。

本文档用于给 Windows 端 Codex 对齐当前 macOS Agent 已实现的协议和行为颗粒度。当前仓库只维护 macOS 端，不修改 Windows 仓库。

## 当前 macOS 端角色

macOS 端同时包含两类能力：

- 作为 Agent 被 Windows Host 控制：监听 TCP `47477`，完成 Hello/Auth 后接收键鼠、剪贴板、文件传输和文件池协议包。
- 作为轻量 Host 控制远端 Agent：原生画布中扫描、连接远端，Mac 鼠标触控板跨屏进入远端后发送键鼠输入包。

macOS 端使用 AppKit 工具栏和 WKWebView 加载本机面板，浏览器入口仍可用。

- 打包的应用默认显示原生画布窗口，命令行启动默认在后台运行。
- 菜单栏小图标常驻，可查看端口、连接、文件、剪贴板、错误等状态。
- 菜单栏包含“显示 IPControl”“发送文件或文件夹…”“取消所有文件传输”“退出 IPControl”。

## JSON Line 协议包

macOS 端当前识别并发送这些 `kind`：

- `Hello`
- `Auth`
- `Ping`
- `Pong`
- `MouseMove`
- `MouseButton`
- `MouseWheel`
- `Key`
- `Release`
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

## Hello 与发现

macOS Agent 广播和 Hello 会带主屏尺寸：

- UDP discovery JSON: `width`, `height`
- TCP Hello: `screenWidth`, `screenHeight`
- TCP Hello 还会带：
  - `deviceId`
  - `deviceName`
  - `deviceIndex`
  - `platform`
  - `layoutVersion`
  - `layoutHash`
  - `updatedAt`
  - `updatedBy`
  - `capabilities`

Windows Host 应直接使用这些尺寸创建屏幕块。

macOS 当前 capabilities：

- `layout-sync`
- `control-lock`
- `remote-input`
- `clipboard`
- `clipboard-sync`
- `clipboard-base64`
- `file-pool`
- `binary-input`

## 布局同步

新增协议包：

- `LayoutSyncRequest`
- `LayoutSync`
- `LayoutAck`
- `LayoutConflict`

`LayoutSync` 携带所有屏幕块。当前 Mac 端的全量发布方法会同时填充 `layoutNodes` 和兼容字段 `layoutScreens`；接收时优先读取 `layoutNodes`。

- `id`
- `deviceId`
- `deviceIndex`
- `name`
- `x`
- `y`
- `width`
- `height`
- `isLocal`
- `physicalWidth`
- `physicalHeight`
- `updatedAt`
- `updatedBy`
- `isDeleted`

macOS 行为：

- 本机首次启动生成稳定 `deviceId`，保存到 `~/Library/Application Support/IPControl/agent-identity.json`。
- 布局保存到 `~/Library/Application Support/IPControl/layout.json`。
- 布局表以 `deviceId` 为键。解析已有设备时先匹配端点，再匹配规范化名称，均未命中才使用传入的 ID。同名设备可能被合并，联调时需单独检查。
- 拖动、修改尺寸或移除远端屏幕后在本机保存，`layoutVersion + 1` 并重算 `layoutHash`。当前编辑路径未调用 `PublishLayoutAsync`。
- 收到 `LayoutSyncRequest` 返回 `LayoutAck`。收到低版本 `LayoutSync` 保留本地布局并回 ACK。
- 同版本且对端哈希非空、与本机不同时合并并回 `LayoutConflict`，未按时间戳裁决。其余同版本或更高版本合并后回 ACK。
- 合并时已有节点沿用本地坐标。已有本机节点保留本机位置、逻辑尺寸和物理尺寸。
- 收到 `LayoutAck` 只更新状态，不继续回 ACK，避免 ACK 循环。

旧协议兼容：

- 如果对端没有 `layout-sync` capability，macOS 仍允许本地手动布局。
- 如果对端 Hello 没有 `deviceId`，macOS 会生成 `legacy:<name>:<width>x<height>` 作为兼容 key。

## 双向控制锁

新增协议包：

- `ControlAcquire`
- `ControlGranted`
- `ControlDenied`
- `ControlRelease`
- `ControlHeartbeat`

macOS 行为：

- 状态机：`Idle` / `PendingLocal` / `ControllingRemote` / `ControlledByRemote`。
- Mac 主控 Win 时，跨屏进入会先发 `ControlAcquire`。
- 控制会话字段按 Win 端文档使用 `controlSessionId`；Mac 同时填充兼容字段 `controlToken`。
- 目标设备字段使用 `targetDeviceId`。Mac 主动申请时该字段可为空，授权和拒绝包会带上对端 ID。
- 收到 `ControlGranted` 后进入 `ControllingRemote`。
- 收到 `ControlDenied` 后退出本次控制。
- 控制期间 Mac 会发送 `ControlHeartbeat`。
- 返回本机边缘时发送 `ControlRelease`。
- Win 控制 Mac 时，如果 Mac 处于 `Idle`，收到 `ControlAcquire` 会回 `ControlGranted` 并进入 `ControlledByRemote`。
- 有效申请到达时，`ControllingRemote` 允许对端接管，`ControlledByRemote` 则拒绝新申请。普通本机活动保留会话，跨屏接管会发 `ControlRelease`。
- 如果双方同时申请，按 `deviceId` 字典序决定优先级。macOS 当前实现为字典序更小者优先。
- 受控状态下，约 8 秒未刷新活动时间会释放控制锁。心跳、接受的远端输入和本机活动均可刷新该时间。

旧协议兼容：

- 如果旧 Win 端不识别 `ControlAcquire`，macOS 会在短暂超时后按旧逻辑继续控制，避免旧端完全不可用。

## 键鼠输入

Win 控制 Mac：

- macOS 端使用 CoreGraphics `CGEvent` 注入输入。
- 鼠标移动支持绝对坐标和 delta。
- 鼠标事件补 `kCGMouseEventDeltaX` / `kCGMouseEventDeltaY`。
- 键盘映射支持 F1-F12、方向键、小键盘、CapsLock 等常用 Windows VK/ScanCode 到 macOS key code。
- 文件传输、剪贴板和 UI 都不应阻塞输入注入热路径。

Mac 控制 Win：

- macOS 原生输入助手通过 event tap 捕获本机鼠标/触控板/键盘事件。
- Mac 端画布里的屏幕块位置决定跨屏关系。
- 进入远端后发送 `MouseMove` / `MouseButton` / `MouseWheel` / `Key`。
- 返回 Mac 时发送 `Release`，并让本机光标回到对应边缘。
- `KeyCode` 使用 Windows VK。
- `ScanCode` 使用 Windows 扫描码，不再发送 macOS key code。
- 方向键会标记 `isExtendedKey=true`。
- 如果 event tap 创建失败，Mac 状态会提示需要给 `IPControl Agent.app` 授权“辅助功能”和“输入监控”。

## 剪贴板同步

文本剪贴板：

- 包类型：`Clipboard`
- 字段：
  - `clipboardKind`: `text`
  - `clipboardText`: 原文
  - `clipboardTextBase64`: `UTF8(text).base64`
- 接收端必须优先解 `clipboardTextBase64`，没有时再回退 `clipboardText`。
- macOS 端已修复：Mac 作为 Host 控制 Win 时，Mac 复制文本会通过 MacHostService 的现有 JSON Line 控制连接发送到 Win。
- macOS 端接收 Win 文本时会优先按 Base64 解码，避免中文变问号。

文件剪贴板：

- 先发 `Clipboard` 元数据：
  - `clipboardKind`: `files`
  - `transferId`
  - `fileCount`
  - `fileNames`
  - `totalBytes`
- 后续同一 `transferId` 发送 `FileTransferStart` / `FileTransferChunk` / `FileTransferEnd`。
- macOS 接收完成后把缓存文件写入系统文件剪贴板，最终位置由用户在 Finder 中粘贴决定。
- macOS 接收缓存目录：`~/Library/Caches/IPControl/ReceivedFiles/<device>/<timestamp>/`。
- 不主动保存到 Downloads。

文件传输优先使用已认证的接入连接，另有 `MacHostService` 发送回退路径。两种连接方向仍需双机联调。

## 文件池与拖拽

Win 到 Mac：

1. Win 发送 `FileDragPreviewStart` / `FileDragPreviewMove` / `FileDragPreviewDrop`。
2. macOS 显示边缘/文件池 overlay。
3. `FileTransferStart` 批次开始时，macOS 写入缓存目录。
4. `FileTransferChunk` 进入后台队列解 Base64 并写文件，接收队列为 bounded channel，避免大文件把进程撑爆。
5. 大文件接收时 overlay 显示进度，并提供取消按钮。
6. 接收完成后文件池变为可拖出。
7. 用户真正从 Mac 文件池拖出并成功放置后，macOS 发送：

```json
{
  "kind": "FileDragPreviewConsumed",
  "transferId": "<same transferId>"
}
```

8. 如果用户取消或放置失败，不发送 `FileDragPreviewConsumed`。

Mac 到 Win：

1. 用户在 Finder 拖文件到 Mac 与 Win 相邻屏幕边缘。
2. Mac 端边缘触发后自动发送，不要求松开鼠标。
3. 发送 `FileDragPreviewStart`、`FileDragPreviewDrop`。
4. 随后发送 `FileTransferStart` / `FileTransferChunk` / `FileTransferEnd`。
5. 所有包必须沿用同一个 `transferId`。
6. 发送完成后 Mac 端会尝试取消本机 Finder 拖拽状态。

文件分片：

- 建议分片大小约 `48KB`。
- `fileDataBase64` 放 Base64 内容。
- 路径必须安全处理，禁止 `../` 和绝对路径逃逸缓存根目录。

## UI 已实现点

屏幕画布：

- 本机和远端屏幕块显示在网格画布中。
- 屏幕块可鼠标拖动，位置用于跨屏判断。
- 支持缩放、平移、适配全部屏幕及拖动吸附。点按或右键打开尺寸编辑，支持常用分辨率：
  - `1280x720`
  - `1366x768`
  - `1600x900`
  - `1920x1080`
  - `2560x1440`
- 支持自定义屏幕块分辨率。
- 支持删除远端屏幕块，删除后不会因刷新重新弹出。
- 侧栏显示设备、配对码和权限，运行详情显示接收端 TLS、传输与错误信息。文件区支持点选和拖入文件或文件夹。
- 画布窗口关闭不会退出程序。
- `Command+Q` 或菜单栏“退出 IPControl”会退出 Agent 和相关 helper 进程。

菜单栏：

- 可查看端口、连接状态、远端、Host 状态、文件状态、剪贴板状态、错误信息。
- 可打开屏幕画布窗口。
- 可从系统文件选择器上传文件到当前已认证 Host。
- 可退出全部 IPControl 进程。

## Windows 端需要重点确认

1. 收到 macOS 发出的文本剪贴板包时，优先解 `clipboardTextBase64`，没有再使用 `clipboardText`。
2. Mac 主控 Win 模式下，Win Agent/Host 需要在当前 JSON Line 控制连接上接收 `Clipboard` 包并写入 Windows 剪贴板。
3. 文件池动画关闭应以 `FileDragPreviewConsumed` 为准，且必须按同一 `transferId` 匹配。
4. 对 Mac 发送的 `FileDragPreviewStart` / `FileDragPreviewDrop` / `FileTransferStart` / `FileTransferChunk` / `FileTransferEnd`，Win 端必须按同一 `transferId` 聚合。
5. 大文件接收不要阻塞 RawInput 或 UI 线程，文件 IO 和 Base64 解码应进入后台队列。
6. 两个连接方向分别验收文件剪贴板与文件池。按相对路径区分单文件结束与批次结束，见[同步日志](sync-log.md)。
