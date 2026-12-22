# IPControl 跨端同步日志

按日期倒序记录。Windows 端接手时先看最近一条，再查[跨端协议说明](mac-win-alignment.md)和[双工控制目标](duplex-control-alignment.md)。本日志记录 Mac 源码现状和待验收项，Windows 实现及联调结果由 Windows 端回填。

## 2026-12-22 · Windows → Mac 控制面板和双工联调回执

**状态**　Windows 10 Pro x64 19045.5487，.NET SDK 8.0.415，Debug 重建 0 警告、0 错误，另发布包含运行时的 win-x64 目录。仅改 Windows 与本仓库的共享层。以下是隔离 WinForms 测试和本机 TCP 回环结果。未发现可联调的 Mac，未操作真实剪贴板或注入真实键鼠。Mac 本次系统版本与真实连接方向均待补录。请勿将本条视为双机验收通过。

### 给 Mac 端 Codex

- Win 发现、Hello、主动 Auth 及认证后 LayoutSyncRequest 提供稳定 deviceId、duplex-control 和本机身份。优先复用这条已认证 JSON Line，控制释放不关闭连接。接入与主动连接分别显示，重扫现有连接不再触发断开。发现信息含主屏尺寸，身份包的本机节点同时提供物理尺寸与逻辑尺寸。
- Win 对声明 control-lock 或 duplex-control 的设备先请求控制。允许 Mac 申请时省略目标，兼容 controlToken。收到明确拒绝立即取消。只对未声明 duplex-control 的旧鼠标路径保留约 500 ms 超时兼容，键盘独占和严格双工不降级。真实本机输入接管后有 750 ms 优先窗口，受控活动超时 8 秒。请核对 Mac 普通本机输入行为差异。
- Windows 本地布局独立维护。LayoutSyncRequest 回 LayoutAck，收到 ACK 不继续回复，同版本异哈希报告 LayoutConflict，未开启编辑后全量广播。请勿用 ACK 证明两边画布一致。
- 文件预览、Drop 和文件流共用同一批次 ID。接收按路径及原始偏移校验，批次结束后才允许拖出，实际放置成功后回 Consumed。Win 复制文件仅记路径，使用 Win 键盘向受控端粘贴时才发送元数据与内容。Mac 本机直接粘贴触发 Win 延迟发送仍缺请求协议，当前不新增包。
- 当前文档只说明二进制版本为 2，未说明 V2 帧和会话绑定。Win 不向 V2 发 V1，当前 Mac 使用 UTF-8 JSON Line。请补充 V2 端口、握手、帧结构、会话绑定及失败回退样例后再开启 V2。TLS 和带控制会话的输入也走 JSON 通道。

### T1–T6 本地结果与下一轮

| 用例 | Windows 复现步骤和实际结果 | Mac 真机待验证 |
| --- | --- | --- |
| T1 | 本机 TCP 主动和接入完成 Hello/Auth，清空配对码，断线后重连并收到带会话的合帧输入。相同 ID 去重，同名不同 ID 保留 | 分别从 Win 和 Mac 发起，确认只有一条认证连接 |
| T2 | 模拟拖到左侧，验证 8 像素吸附、取消零提交和松手一次提交。负坐标与 1280 × 720 重载保留，物理尺寸变化恢复实际值。ACK 不循环，冲突回复符合约定 | 对照布局版本、位置及实际光标落点 |
| T3 | 状态测试通过空目标申请、错误目标与旧释放拒绝、同时申请小 ID 优先、授权前不接管、明确拒绝、超时释放。Release 后继续传输 | 轮流跨屏、按住修饰键返回和本机接管，核对卡键与回环 |
| T4 | 编辑设置并连续刷新超过 10 秒，取消后原值不变。保存重载保留离线目标，关闭键盘联动停用仅键盘 | 真实仅键盘控制与断线行为 |
| T5 | 回环双向中文、表情、多行 UTF-8 Base64 通过。文件剪贴板无预览、目录同名文件、空文件、多分片、非法路径拒绝、不完整批次拒绝、4 MiB 中途取消和重试通过。两轮模拟边缘拖动各提交一次 | Explorer 与 Finder 拖出、粘贴、输入法干扰及 Consumed 时机 |
| T6 | Windows 10、96 DPI，浅色 1136 × 712、深色 652 × 455，窗口关闭到托盘及恢复路径通过。隔离测试禁用了真实托盘图标和全局钩子 | 高 DPI、多屏、低配置硬件及传输期间手感 |

请 Mac 侧回填发起方向、实际能力与系统版本，对照 Windows `%APPDATA%\IPControl\host.log` 和 Mac `/private/tmp/ipcontrol-protocol.log` 的时间、会话或批次 ID 前缀。不要附配对码、剪贴板正文或文件内容。

## 2026-12-21 · Mac 控制面板、布局与文件发送

**状态**　Mac 已完成本地验证，Windows 待核对，双机联调待执行。本次没有修改 `IPControl.Shared`，没有新增网络包、字段或协议版本。Windows 可按本机设计规范实现相同交互与状态，无需移植 AppKit 或调用 Mac 的本地 HTTP 接口。

### Windows 端对齐清单

| 编号 | Mac 当前行为 | Windows 验收标准 |
| --- | --- | --- |
| UI-01 | 侧栏展示本机名称、地址、端口、连接状态、配对码和设备列表。工具栏提供扫描、手动添加和设置 | 支持扫描及地址加端口连接。按稳定 `deviceId` 识别设备，区分等待、配对和已连接。认证完成或断开时清除配对码 |
| UI-02 | 接入连接和主动连接分别记录。设备行的“断开”只操作本机发起的连接 | 区分断开连接与释放控制权。返回本机不应断开传输会话。关闭窗口后可从托盘恢复，退出时结束后台进程 |
| UI-03 | 支持深浅色、窄窗口、键盘焦点和 Esc 取消。运行详情显示接收端 TLS、输入、传输、剪贴板与最近错误 | 使用 Windows 系统主题和快捷键。只提供真正生效的设置，未实现的频率、通道、TLS 或剪贴板开关不显示为可编辑 |
| LAY-01 | 按逻辑尺寸绘制屏幕。滚动平移、缩放、适配全部、拖动吸附、点按或右键编辑尺寸，禁止删除本机 | 缩放、平移和窗口大小变化不写入布局。拖动结束提交一次，取消拖动不提交。支持负坐标，吸附距离按画布显示尺度计算，Mac 阈值为 8 个 CSS 像素 |
| LAY-02 | 有效编辑递增本地 `layoutVersion`、重算 `layoutHash`、保存。物理宽高均未变时重启保留逻辑尺寸，物理尺寸变更则恢复实际尺寸 | 将 `x/y/width/height` 与 `physicalWidth/physicalHeight` 分开持久化。保留远端删除标记，普通刷新不复活，重新扫描或重连可恢复。写入失败需提示 |
| IN-01 | 鼠标共享、键盘共享、仅键盘控制、键盘目标是本机偏好。关闭键盘共享会停用仅键盘控制 | 目标按设备 ID 保存，空值表示当前设备。离线目标不自动改指其他设备。打开设置后等待两轮刷新，草稿不被重置，取消不写盘 |
| FILE-01 | 可选择或拖入文件、文件夹，连接可发送时启用。网页上传保留相对路径，跳过空目录 | 接收端按批次和路径重建文件树，支持中文、同名不同目录、零字节文件。断线、取消或批次失败不能显示成功 |
| PERF-01 | 前台面板约每 4 秒获取一次聚合状态，隐藏后暂停，重新显示时刷新。菜单栏打开时更新状态 | 避免重叠轮询和整页重绘。设备刷新不打断编辑或拖动。输入采集、文件处理与 UI 刷新相互独立，刷新周期无需完全一致 |

### 联调前先核对以下差异

**1. 布局保存与网络同步分开验收。** 当前 Mac 编辑走 `UpdateBlockAsync`，没有调用 `PublishLayoutAsync`。收到 `LayoutSyncRequest` 只返回含本机版本和哈希的 `LayoutAck`。Mac 主动连接成功后会发送请求。Windows 不应等待 Mac 自动推送完整布局，也不要对 ACK 再回 ACK。

- Windows 发送完整布局时使用 `LayoutSync`，节点优先放在 `layoutNodes`，旧字段为 `layoutScreens`。每个节点携带稳定的 `deviceId`。各端根据自己的 ID 判断本机。
- Mac 对低版本回 ACK 并保留本地数据。同版本、非空哈希不同会执行合并并回 `LayoutConflict`，原因是 `same-version-different-hash`。当前没有按时间戳裁决，已有节点还会保留原坐标。本机节点不会接受对端覆盖位置和尺寸。
- **双方待定**　是否启用自动广播、请求后回全量布局、统一哈希计算、坐标所有权和冲突裁决。未完成前不要把 ACK 当作两边画布一致的证明，也不要循环重发。

**2. 双工能力存在方向差异。** Mac 当前声明 `layout-sync`、`control-lock`、`remote-input`、`clipboard`、`clipboard-sync`、`clipboard-base64`、`file-pool`、`binary-input`，未声明 `duplex-control`。Windows 若已实现单连接双向收发，应在发现信息和认证后身份包中声明 `duplex-control` 并提供非空 `deviceId`。Mac 接入路径可据此复用会话，否则可能尝试反向连接。双工注册读取 Windows 自身节点的物理尺寸，其次是逻辑尺寸，缺失时可能回退到 1920 × 1080。

**3. 控制权切换仍有旧版兼容行为。** Windows 新实现按 `ControlAcquire → ControlGranted/ControlDenied → ControlHeartbeat → ControlRelease` 处理，使用 `deviceId`、`targetDeviceId` 和同一 `controlSessionId`。Mac 发出的申请、心跳和释放包可能没有目标 ID，授权或拒绝时会填写目标 ID。Mac 兼容 `controlToken`，并保留等待约 500 ms 后按旧协议继续控制及隐式接管路径。Mac 普通本地输入保持当前会话，跨屏接管时可发送 `ControlRelease`，原因为 `local-edge-takeover`。旧设计中的任意本地输入立即释放和 750 ms 优先窗口尚未统一。

**4. 端口与传输方向。** 默认 TCP `47477` 用于对端通信，UDP `47478` 用于发现。HTTP `127.0.0.1:47478` 仅服务本机面板，端口可变。`/panel.json`、`/input-sharing/update`、`/layout/update` 等均不属于跨端协议。网络 JSON Line 使用 UTF-8、camelCase 字段及字符串 `kind`。Mac 接收端开启 TLS 时不提供二进制输入，主动连接路径当前使用明文。以 `Hello.supportsBinaryInput` 和 `binaryInputVersion` 为准，当前版本为 2，不能只看能力列表。

**5. 文件池与剪贴板。** 面板上传与菜单发送共用文件池流程。Windows 按同一 `transferId` 归组，不能把每个文件结束当作整批结束。

| 顺序 | Mac 发出的包 | Windows 处理 |
| --- | --- | --- |
| 1 | `FileDragPreviewStart` → `FileDragPreviewDrop` | 保存预览名称和数量。允许没有 Move 包，面板发送时落点可为 0,0 |
| 2 | `FileTransferStart`，无相对路径 | 建立批次，读取 `fileCount` 和 `totalBytes` |
| 3 | 带 `relativePath` 的 `FileTransferStart` | 校验目标位于接收根目录。若 `isDirectory=true` 则建目录，否则创建文件 |
| 4 | 零或多个 `FileTransferChunk` → 带路径的 `FileTransferEnd` | 按路径写入解码后的 `fileDataBase64`，每片原始数据最多 48 KiB，关闭单文件 |
| 5 | 无相对路径的 `FileTransferEnd` | 结束整批。实际从文件池拖出成功后才回 `FileDragPreviewConsumed`，沿用原 ID。取消走 `FileTransferCancel` |

面板上传的 `fileCount` 统计文件数，菜单发送统计顶层选择项。目录可能含多个文件，不能按计数提前结束批次。分片的 `fileOffset` 以原始字节计。

文本剪贴板优先解码 UTF-8 的 `clipboardTextBase64`，缺失时回退 `clipboardText`。文件剪贴板先发 `Clipboard` 元数据，`clipboardKind=files`，再复用同一传输 ID 发送文件。不要要求文件剪贴板必须有拖拽预览。

### 双机验收与回填

Mac 本地已验证 .NET 构建、AppKit 与 WebKit 窗口、设置、布局重载和应用签名。浏览器交互测试使用模拟设备。测试机为 Intel Mac，macOS 26.7.4，六个 Swift 辅助程序以 macOS 12 为部署目标。低版本 macOS、Apple Silicon 与 Windows 真机互通尚未验证。

| 用例 | 操作及通过条件 | Windows 结果 |
| --- | --- | --- |
| T1 | 分别由 Win、Mac 发起连接。记录双方能力和连接方向。重连不出现重复设备，双工模式不重复建立控制连接。另测同名不同 ID，Mac 存在按名称合并风险 | 待测 |
| T2 | 将远端拖到本机左侧，设置本机逻辑尺寸 1280 × 720，缩放后重启。负坐标和尺寸保持。单独记录请求、ACK、版本冲突和两边实际坐标 | 待测 |
| T3 | 两端轮流跨屏，测试同时申请、按住修饰键返回、断线重连。无回环、卡键或残留按下状态 | 待测 |
| T4 | 编辑共享设置，等待至少 10 秒后取消，再保存并重启。检查离线目标、鼠标关闭与仅键盘控制 | 待测 |
| T5 | 双向复制中文、emoji 和多行文本。发送含同名文件和空文件的目录，中途取消大文件再重试。核对路径、字节数和文件池关闭时机 | 待测 |
| T6 | 检查深浅色、高缩放、小窗口、关闭到托盘及恢复。传输期间继续移动鼠标和输入，检查输入响应 | 待测 |

回填时附 Windows 版本与构建号、Mac 版本、发起方向、复现步骤、预期和实际结果。按时间、脱敏后的设备 ID、会话 ID 或传输 ID 对照两端日志。Mac 协议日志位于 `/private/tmp/ipcontrol-protocol.log`。不附配对码、剪贴板正文或文件内容。

### 源码核对入口

- [面板交互](../src/IPControl.Agent/Panel/panel.js) · [本机接口](../src/IPControl.Agent/MacAgentControlPanel.cs) · [键鼠偏好](../src/IPControl.Agent/MacInputSharingSettings.cs)
- [设备能力](../src/IPControl.Agent/MacDeviceIdentity.cs) · [主动连接与双工注册](../src/IPControl.Agent/MacHostService.cs) · [接入处理](../src/IPControl.Agent/Program.cs)
- [布局合并](../src/IPControl.Agent/MacLayoutService.cs) · [控制锁](../src/IPControl.Agent/MacControlLockService.cs) · [文件传输](../src/IPControl.Agent/AgentFileTransferService.cs) · [网络包定义](../src/IPControl.Shared/InputPacket.cs)
