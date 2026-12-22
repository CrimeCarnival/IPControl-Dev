# IPControl 单连接双向控制对齐

> 这是双工控制的设计目标。Mac 当前保留旧版隐式接管路径，普通本机输入不会立即释放控制权，且 Mac 本身尚未声明 `duplex-control`。实际行为和验收项见[跨端同步日志](sync-log.md)。

## 目标

同一对设备只保留一个已认证 JSON Line 会话。该会话同时承载：

- Hello/Auth/Ping/Pong
- ControlAcquire/Granted/Denied/Release/Heartbeat
- 双向 MouseMove/MouseButton/MouseWheel/Key/Release
- 剪贴板、布局身份和文件控制包

输入方向由控制锁决定，不由“Host/Agent”连接角色决定。

## 会话规则

1. 任一端连接成功并认证后，双方都把该连接注册为当前 peer session。
2. 收到输入包时：
   - 本机状态为 `ControlledByRemote`，且 sessionId/ownerDeviceId 匹配时才注入。
   - 其他状态下丢弃输入，避免双向回环。
3. 本机要跨屏控制对端时：
   - 仅在 `Idle` 发送 `ControlAcquire`。
   - 收到 `ControlGranted` 后进入 `ControllingRemote` 并开始发送输入。
4. `ControllingRemote` 和 `ControlledByRemote` 状态下都拒绝新的 Acquire。
5. 同时申请时按 deviceId 字典序决定优先级。
6. `ControlRelease`、连接断开或 8 秒未收到 ControlHeartbeat 时恢复 `Idle`。

## 本地设备随时接管

最后一次真实本地输入拥有优先权：

1. 设备处于 `ControlledByRemote` 时，只要检测到本机物理鼠标、键盘或触控板输入，立即：
   - 停止注入后续远端输入；
   - 清理远端按键和鼠标按下状态；
   - 向对端发送 `ControlRelease`，`reason=local-input-takeover`；
   - 进入约 750ms 的本地优先窗口，期间拒绝旧会话继续发送的输入包。
2. 设备处于 `ControllingRemote` 时，本机输入继续发送给远端，不触发本地接管；只有远端设备的物理输入可接管远端本机。
3. Windows 必须从 RawInput/低级 Hook 区分真实硬件输入与 IPControl 注入输入。带 IPControl `dwExtraInfo` 标记的事件不能触发本地接管。
4. macOS 已使用 CGEvent `eventSourceUserData=0x49504354` 区分注入事件。

## 输入回环保护

- macOS 注入的 CGEvent 已写入 `eventSourceUserData=0x49504354`，本机输入捕获器会忽略。
- Windows 注入端也应使用 `dwExtraInfo` 写固定标记，RawInput/Hook 捕获层忽略带该标记的注入事件。
- 被远端控制期间，本机边缘检测不得触发新的反向控制。

## Windows Host 必须调整

当前 Windows Host 的 `RemoteDeviceSession` 不能只把连接视为“Host 发输入、Agent 收输入”。需要：

1. 在同一读循环中接收 MouseMove/MouseButton/MouseWheel/Key/Release。
2. 仅在控制锁状态为 `ControlledByRemote` 时调用 Windows 输入注入器。
3. 在同一写队列中允许本机捕获器发送反向输入。
4. 不再要求另开 Windows Agent TCP 连接才能被 Mac 控制。
5. 二进制输入通道可继续作为可选高速子通道，但必须绑定同一个 controlSessionId。

## 兼容策略

Mac 当前保留自动反向连接作为旧 Win 兼容方案：

- Win 只支持单向 Host 会话时，Mac 自动连接 Win Agent 端口。
- Win 声明 `duplex-control` capability 后，Mac 应停止建立反向 TCP，直接复用当前 peer session。
