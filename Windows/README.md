# IPControl Windows Host

本仓库现在只保留 Windows 端代码，用于开发和构建 `IPControl.Host`。远端 macOS / Linux / Agent 代码已从本仓库移除，避免后续修改时混淆平台边界。

## 项目结构

- `src/IPControl.Host`：Windows WinForms Host，负责屏幕布局、设备连接、键鼠采集、远端控制、剪贴板同步等。
- `src/IPControl.Shared`：Host 需要的共享协议、数据模型、发现服务、心跳与传输类型。

## 构建

```powershell
dotnet build .\src\IPControl.Host\IPControl.Host.csproj
```

或构建整个 Win-only 解决方案：

```powershell
dotnet build .\IPControl.sln
```

## 运行

```powershell
.\src\IPControl.Host\bin\Debug\net8.0-windows\IPControl.Host.exe
```

## 使用控制面板

使用 .NET 8 Windows 桌面运行时。界面基于 WinForms，按系统主题、DPI 和窗口宽度调整，不依赖 WebView2。关闭窗口或最小化会保留托盘进程。双击托盘恢复，右键选择“退出”结束程序。

- 在信任的局域网使用。按 F5 扫描或 Ctrl+N 手动添加，再核对配对码。默认接收 TCP 47477，发现 UDP 47478。主机名相同的设备按设备 ID 区分。
- 鼠标拖动屏幕块排列，松手保存，Esc 取消。点击编辑尺寸，右键可备注或移除远端。中键拖动画布，滚轮缩放，Ctrl+0 适配全部。缩放和平移只影响视图。
- Ctrl+, 打开设置。仅键盘控制按设备 ID 选择目标，选择本机或目标离线时输入留在本机。Ctrl+Alt+Backspace 释放控制，连接与文件传输继续。连接参数在重启后对全部会话生效。
- 选择设备后可查看运行详情、发送文件或文件夹。接入连接由发起方断开。设置及布局在 `%APPDATA%\IPControl`，运行日志为 `host.log`。
- 布局排列归本机所有。发现、Hello、Auth 与认证后的布局请求传递身份，布局 ACK 不代表两端画布同步。详见 [同步日志](sync-log.md)。

## 远端设备说明

远端 macOS 设备仍需要运行兼容的 Agent，但该 Agent 不再属于本仓库。若后续问题需要修改 macOS Agent，请在 macOS 端项目中处理，或先明确告知需要恢复/接入对应代码。

当前 Host 期望远端 Agent 尽量提供真实屏幕尺寸：

- UDP 发现信息：`width` / `height`
- Hello 握手信息：`screenWidth` / `screenHeight`

若远端未提供尺寸，Host 会使用手动设置或默认分辨率。

## 二进制输入通道

Windows Host 支持可回退的独立二进制输入通道，用于减少高频鼠标移动在 JSON line/TCP 控制通道上的分配、解析和小包抖动。

- 仅兼容独立输入通道 V1，须由 Hello 明确声明 `supportsBinaryInput=true` 和 `binaryInputVersion=1`。V2、双工控制或带控制会话标识的输入走 JSON Line，不向 V2 端口试发 V1。
- 旧版无会话标识的 V1 设备可在配对后连接远端 `控制端口 + 1`，例如控制端口 `47477` 对应输入端口 `47478`。
- 若远端未开放该端口、握手失败或发送失败，Host 自动回退到原 JSON 输入通道。
- TLS 控制连接启用时，当前二进制输入通道会保持关闭并使用 JSON 回退。

远端 Agent 需要实现以下握手：

```text
Host -> Agent: IPCONTROL_INPUT_V1 <challenge>\n
Agent -> Host: OK\n
```

握手后每个输入帧固定 20 字节，小端序：

```text
byte 0      type
byte 1      flags
byte 2..3   reserved
int32 4..7  primary
int32 8..11 secondary
int32 12..15 tertiary
int32 16..19 sequence
```

帧类型：

- `1`：相对鼠标移动，`primary=deltaX`，`secondary=deltaY`
- `2`：绝对鼠标移动，`primary=x`，`secondary=y`
- `3`：鼠标按键，`primary=button`，`secondary=isDown`，按钮 `1=left`、`2=right`、`3=middle`
- `4`：滚轮，`primary=wheelDelta`
- `5`：键盘，`primary=keyCode`，`secondary=isDown`，`tertiary=keyMetadata`
- `6`：释放远端控制

键盘事件使用平台中立的 Windows 采集描述，便于 macOS / Windows / Linux 接收端分别转换为本机键码：

- JSON 通道：`keyCode` 为 Windows VK，`scanCode` 为 Windows 扫描码，`isExtendedKey` 表示扩展键。
- 二进制通道：`primary=Windows VK`，`secondary=isDown`，`tertiary` 低 16 位为 `scanCode`，第 16 位为 `isExtendedKey`。
- 接收端应在本机侧完成映射；例如 macOS 转为 `CGKeyCode`，Windows 可直接使用 VK/ScanCode 注入。

## 文件互传

Windows Host 支持通过现有 JSON 控制连接进行文件互传，文件包不会进入鼠标键盘输入队列。Win → 远端的使用方式：

- 先连接远端设备。
- 将 Windows 文件或文件夹拖到 Host 窗口里的远端屏幕块上。
- 也可使用窗口中的文件传输区或托盘菜单。拖动到相邻屏幕边缘时直接交给远端文件池，无需松手。
- Host 会递归发送文件夹内容，并在状态栏显示进度。

远端 → Win 时，远端 Agent 发送同样的文件传输包；Host 会先写入本机应用缓存作为临时数据源：

```text
%LOCALAPPDATA%\IPControl\ReceivedFiles\<时间戳>-<随机批次目录>\
```

缓存目录不是最终接收位置。最终位置只由用户后续的文件池拖拽落点或 Explorer 剪贴板粘贴目标决定。

Mac → Win 拖移文件时，Mac Agent 应先发送 `FileDragPreviewDrop`，再使用同一个 `transferId` 发送 `FileTransferStart/Chunk/End`。Win Host 收到拖入或传输开始后会弹出本机文件池并显示“正在接收”；接收完成后文件池变为可拖动，用户可从文件池拖到桌面或任意 Explorer 文件夹；拖放成功后 Win Host 会回发 `FileDragPreviewConsumed`。

文件传输包类型：

- `FileTransferStart`：开始传输或开始一个目录/文件。批次开始包 `relativePath` 为空，携带 `transferId`、`fileCount`、`totalBytes`；目录包 `isDirectory=true`；文件包携带 `relativePath`、`fileName`、`fileSize`。
- `FileTransferChunk`：文件分片，携带 `transferId`、`relativePath`、`fileOffset`、`fileDataBase64`。
- `FileTransferEnd`：文件结束或批次结束。批次结束包 `relativePath` 为空。
- `FileTransferCancel`：取消传输，携带 `transferId` 和可选 `errorMessage`。
- `FileDragPreviewStart`：开始跨屏拖拽预览，携带 `transferId`、`dropX`、`dropY`、`fileCount`、`fileNames`。
- `FileDragPreviewMove`：拖拽预览移动，携带 `transferId`、`dropX`、`dropY`。
- `FileDragPreviewDrop`：文件进入设备文件池，携带 `transferId`、`dropX`、`dropY`，后续文件流使用同一个 `transferId`。
- `FileDragPreviewCancel`：取消拖拽预览。
- `FileDragPreviewConsumed`：远端用户已从文件池拖出或放置文件，携带 `transferId`；发送方收到后更新该批次状态。

拖拽状态规则：

- 文件进入边缘触发区后可立即 Drop 到设备文件池，不必等待鼠标松开。
- Drop 时必须沿用当前 active preview 的 `transferId`。
- `FileDragPreviewDrop` 使用最后一次有效预览坐标，而不是重新计算一个新坐标。
- Drop 后立即发送 `FileTransferStart/Chunk/End` 到远端缓冲区，远端可让用户继续从设备缓冲区拖到目标位置；不要再发送 `FileDragPreviewCancel`。
- 远端用户从设备文件池拖出文件后，远端应发送 `FileDragPreviewConsumed`，让发送方清理对应文件池状态。
- 只有拖拽离开边缘缓冲区并超过滞回距离、系统取消拖拽、用户按 `Esc`、文件列表失效或读取失败时才发送 Cancel。

Win 端边缘文件池：

- Win 端不显示文件池动画或预览卡片，只在 Explorer 文件拖拽进入边缘触发区时接管文件列表并发送。
- 交付边缘文件列表后若仍按住左键，Win 端发出一次 `Esc` 结束 Explorer/OLE 拖拽，避免在后台传输完成时影响其他窗口。
- 文件 IO 与 base64 编码在后台执行，不阻塞 RawInput/键鼠热路径。
- 为避免 Windows OLE 拖拽在屏幕边缘卡住，Host 不再尝试让 Windows 拖拽会话物理跨屏，而是将文件交给远端设备缓冲区。

## 剪贴板同步

Windows Host 支持文本和文件剪贴板双向同步：

- Win 复制文本 → Mac 可粘贴文本。
- Mac 复制文本 → Win 可粘贴文本。
- Win 复制文件或文件夹只暂存路径。用 Windows 键盘控制远端并触发粘贴快捷键时才发 `Clipboard` 元数据和同 ID 的文件流。仅在 Mac 本机键盘按粘贴不会通知 Windows，接收完成后可在 Finder 再次粘贴。
- Mac 复制文件/文件夹 → Mac 端发送同样的 `Clipboard` 元数据包和文件传输流，Win Host 接收完成后写入 Windows 文件剪贴板。

剪贴板元数据包：

- 文本：`kind=Clipboard`，`clipboardKind=text`，`clipboardText=<文本>`，`clipboardTextBase64=<UTF-8 Base64>`。接收端应优先解码 `clipboardTextBase64`，避免中文等 Unicode 文本被错误编码成问号。
- 文件：`kind=Clipboard`，`clipboardKind=files`，`transferId=<id>`，`fileCount=<数量>`，`fileNames=<文件名列表>`，`totalBytes=<总字节数>`；后续文件传输包必须使用同一个 `transferId`。
