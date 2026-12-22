# IPControl Windows Host 对齐说明

本文档给 macOS 端使用，用于理解当前 Windows 端的能力边界、协议颗粒度和需要对齐的行为。

## 项目边界

- 本仓库只保留 Windows Host / Windows Agent 一体端，以及双端共用的协议模型。
- macOS Agent 不在本仓库内，Mac 端实现请在独立 macOS 项目中完成。
- Windows 端既可以主动连接 Mac，也可以接受 Mac 主动连接。
- 连接角色不等于控制角色：同一条 JSON Line 连接可以承载控制、受控、剪贴板、文件池和文件流。

## 连接与握手

Windows 在 `Hello` 中声明：

- `deviceId`
- `deviceName`
- `platform = "windows"`
- `screenWidth` / `screenHeight`
- `capabilities`

当前关键能力：

- `duplex-control`
- `remote-input`
- `clipboard-base64`
- `file-clipboard`
- `file-pool`
- `binary-input`

Mac 端如果看到 `duplex-control`，应优先复用当前已认证 JSON Line 会话，不要再假设必须另开反向连接。

## 控制协议

控制锁包：

- `ControlAcquire`
- `ControlGranted`
- `ControlDenied`
- `ControlRelease`
- `ControlHeartbeat`

规则：

- 输入方向由控制锁决定，不由 TCP 连接发起方决定。
- `ControlRelease` 只释放控制权，不能关闭 JSON Line 连接。
- 文件传输和剪贴板不依赖当前是否正在控制鼠标。
- Mac 控制 Win 时，鼠标和键盘包必须带当前 `controlSessionId`。

## 文件拖拽协议

Win → Mac 文件拖拽使用同一个 `transferId`：

1. `FileDragPreviewStart`
2. `FileDragPreviewMove`
3. `FileDragPreviewDrop`
4. `FileTransferStart`
5. `FileTransferChunk`
6. `FileTransferEnd`

取消才发送：

- `FileDragPreviewCancel`
- `FileTransferCancel`

Mac 端要求：

- 收到 `FileDragPreviewDrop` 后创建/保持 Mac 文件池。
- 后续 `FileTransferStart/Chunk/End` 必须按同一个 `transferId` 归档到该文件池。
- 用户从 Mac 文件池拖出成功后，发送 `FileDragPreviewConsumed`。
- `FileDragPreviewConsumed.transferId` 必须等于原始 `FileDragPreviewDrop.transferId`。

Windows 端路由规则：

- 文件拖拽包必须走当前 active 的 JSON Line 会话。
- 优先选择支持 `duplex-control` 的会话。
- 如果屏幕块与会话 `deviceId` / IP 不完全一致，Win 会 fallback 到唯一 active duplex 会话。
- 文件传输不依赖 `_activeRemote`，也不依赖鼠标当前是否跨屏。

## 文件剪贴板协议

文本剪贴板：

- `kind = Clipboard`
- `clipboardKind = text`
- 优先使用 `clipboardTextBase64`
- `clipboardText` 作为兼容字段

文件剪贴板：

1. 先发 `Clipboard` 元数据：
   - `clipboardKind = files`
   - `transferId`
   - `fileCount`
   - `fileNames`
   - `totalBytes`
2. 后续发送同一 `transferId` 的 `FileTransferStart/Chunk/End`。

## Mac 端需要严格对齐

- 所有文件池、剪贴板文件和拖拽文件都按 `transferId` 聚合。
- 不要把 `FileDragPreviewStart` 的 ID、文件流 ID、UI 文件池 ID 分开生成。
- Drop 后不要再发送 `FileDragPreviewCancel`。
- `FileDragPreviewCancel` 只用于真正取消或文件列表失效。
- Mac 端写剪贴板时需要防止本地轮询立即回发。

## Windows 端日志

Windows 日志会记录：

- 文件拖拽桥刷新数量
- 文件路由选择结果
- 找不到 active JSON 会话时的 active session 列表
- 文件池 drop / transfer start / transfer completed

如果 Mac 端仍收不到 Win 文件拖拽包，优先检查：

1. Mac 是否已经完成 JSON Line 认证。
2. Mac 是否声明或接受 `duplex-control` / `file-pool`。
3. Mac 是否按 `targetDeviceId` 错误过滤了文件包。
4. Mac 是否把 `FileDragPreviewDrop` 和 `FileTransferStart` 当成两个不同传输。
