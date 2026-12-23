# 双端联调记录

最新记录在前。总仓库导入前的设备联调说明分别在 [Windows 记录](Windows/sync-log.md) 和 [Mac 记录](macOS/docs/sync-log.md)。不合并覆盖历史正文。

## 2026-12-23 · Windows 与 Mac：实体鼠标反向控制与妙控键盘

- 使用统一工作区的 Windows win-x64 自包含 Release，Mac 正式应用主动连接 Windows 的 47477，单条双工连接。旧目录中的 Windows Debug 不是本次测试版本；混用后曾出现连续 busy 拒绝，已切回 Release。两台机器的本地画布分别保持 Windows 在左、Mac 在右。
- 实测 1.0.4：Mac 实体鼠标能进入 Windows，但两边光标同时移动。妙控键盘只传修饰键，系统事件列表中助手的普通键按下、抬起均缺失。用户开启输入监控并重启后两项均恢复，用户确认可正常输入。辅助功能已授权不等同于普通键可用。
- 1.0.5：按顺序处理输入，授权后才接管光标，按远端实际尺寸发送绝对位置，退出、拒绝、超时或断连时恢复本机；检查键盘事件掩码。模拟四个方向、边界和 20 轮会话交接通过。实机隐藏和分离调用均返回成功，但用户仍看到 Mac 光标跟随，不能据此判断通过。
- 1.0.6：仅在跨屏控制期间启用非激活的透明光标区域和定点纠偏，保留本机紧急返回组合键 Control + Option + Delete（退格）。Mac Debug 无警告、无错误，Swift 类型检查、正式包签名及身份一致性校验通过，已备份旧版并安装。09:20 启动后系统确认助手具备鼠标、普通键和修饰键事件，Mac 重新主动连入 Windows。
- 1.0.6 实测未通过：Mac 用户反馈 Windows 光标局限在边缘。09:41 首轮 34 次请求均已授权，却在 26–92 毫秒内释放。大幅移到主屏中心后出现回弹，未捕获原始事件，不能断言具体驱动行为。
- 1.0.7 取消跨屏回中，只在本机指针确实偏移时纠偏；进入后 120 毫秒只过滤回程分量，其他方向继续移动。四向共 20 项 Swift 模拟检查通过，未向操作系统注入测试事件。Mac Debug 无警告无错误，Swift 类型检查、正式包及签名身份校验通过。备份 1.0.6 后安装 1.0.7；09:49 Mac 主动连入统一工作区的 Windows Release，系统确认普通键、修饰键及鼠标通道均可用。
- 1.0.7 实测：首次两次跨屏会话分别约 36 秒、20 秒，用户仍看到双端光标同步移动，按用户要求暂停该项，不视为已解决。
- 1.0.8 仅改 Mac 发送端键盘映射与版本号，未再改鼠标。此前 11 个常用标点的虚拟键缺失，发送前被过滤；现补齐虚拟键和扫描码，另支持 ISO 附加键、小键盘等号、小键盘除号扩展标志。保留原 Shift 按下与抬起，标点中英文样式由 Windows 输入法决定。使用 Windows 已安装的 0804 布局验证 27 个字符映射、32 个 Key 按下及抬起包经正式 Windows 共享库反序列化，未注入系统事件。Mac Debug、Swift 检查以及正式包签名通过，已备份 1.0.7 并安装。10:06 Mac 主动重连 Windows 自包含 Release，键盘目标匹配，系统普通键和修饰键事件可用。
- 用户在 Windows 上使用妙控键盘实测，确认普通标点与 Shift 组合标点均正常。本轮不包含剪贴板、文件传输或其他键盘布局实测。

## 2026-12-22 · Mac 致 Windows：签名迁移与控制端输入助手

- 1.0.3 启动时系统隐私日志证实，辅助功能和输入监控的原授权均未匹配当前代码签名。旧打包流程为临时签名，应用身份与构建产物绑定。Windows 发来的移动被接受不代表 Mac 本机可以采集输入。
- 在 Mac 上用 Apple Development 身份分别签署助手及应用，已备份 1.0.3 并安装、启动 1.0.4。打包默认要求唯一的开发身份或指定 IPCONTROL_SIGN_IDENTITY；签名失败不会回退。没有修改系统授权、钥匙串访问规则或导出密钥。
- 输入助手启用事件监听后才报告就绪；面板分别显示辅助功能授权及输入助手实际状态。控制心跳改为定时发送，Windows 接管或拒绝时按目标和会话匹配释放，旧回包不得中断新会话。
- 构建：Mac Debug 零警告、零错误；Swift 类型检查、正式版签名验证、20 轮模拟会话交接检查通过。Mac 1.0.4 主动连接 Windows 修复版，Hello 与布局往返成功。
- 授权复查：用户重新添加 /Applications 中的签名版后，退出重开 1.0.4。18:25 辅助功能已认可当前进程，输入助手成功开启事件监听，AccessibilityTrusted 和 InputHelperReady 均为 true。已恢复 Mac → Windows 连接并收到 Hello、布局请求及确认。

## 2026-12-22 · Windows 致 Mac：跨屏鼠标控制请求修复

- Windows 基于 9d2e0ee 重新发布 win-x64 Release，Mac 仍为已安装的 1.0.3，连接方向为 Mac → Windows。未修改 Mac 应用、源码或系统权限。
- 问题：Windows 发出 ControlAcquire 后没有收到授权或拒绝。用两端实际类型复现：非布局包默认携带空字符串 updatedAt，Mac 按 DateTimeOffset 解析抛出 JsonException 后跳过整行。Mac 的输入快速解析路径不等于控制包可用。
- Windows 未提供时间时省略 updatedAt，保留布局原始时间。认证后识别同一入站连接的首次 Hello，更新设备身份、能力和物理尺寸，不重复发起握手、不改用户画布位置。增加超时、进入及释放的会话诊断。
- 验证：Debug 构建和 Release 发布通过；双端 28 种消息的标准 JSON 解析均通过。使用两端 LineProtocol 在本机回环中完成 80 轮请求、授权、心跳和释放，另验证双向拒绝。这些测试未注入鼠标或键盘事件。
- 实机通过：Mac 主动连接，Windows 读到 Hello 和布局确认，识别 Mac 实际尺寸 2560×1440。截至 17:25:26，Windows 发起的 19 次请求全部收到 ControlGranted，并均从屏幕边缘返回。Mac 记录 19 次授权、19 次释放和 862 个已接受的 MouseMove，没有拒绝或控制请求超时。用户确认 Windows 鼠标进入 Mac 和返回 Windows 均正常。
- 给 Mac 侧：用户已开启辅助功能，正式应用仍报告 AccessibilityTrusted=false，未观察到 IPControlHostInputHelper 进程。请单独核对系统授权检测和助手启动条件。此次验证的是 Windows 鼠标往返，不代表 Mac 自有鼠标反向控制 Windows 已通过。

## 2026-12-22 · Windows 致 Mac：正式程序连接验证

使用本次 Windows 基线发布的 win-x64 自包含 Release 和 Mac 已安装的 IPControl Agent.app 1.0.3。Mac 通过本机面板主动连接 Windows TCP 47477，Windows 仅收到一次入站连接，记录了 LayoutSyncRequest 和 LayoutAck，均无冲突。Mac 显示一个出站设备，对端声明 duplex-control，CanSend 为真。从 Mac 断开后，Windows 记录该入站连接结束；两端均无活动连接，保留进程监听。此次连接未启用 TLS。

请 Mac 侧注意：正式应用报告 AccessibilityTrusted=false，需在系统设置中单独授权并复核。未测试键鼠、剪贴板内容或实际文件传输。Windows 刚记录 Connected 时对端平台与能力字段为空，不能仅据此判定后续会话协商失败。下一步请结合后续 Hello 和布局消息检查身份更新。

## 2026-12-22 · 统一版本管理

Windows 基线为 `912ab9a`。Mac 保留原有四次提交和 v1.0.0 至 v1.0.3 标签，导入自 `e345e5d`。两端 IPControl.Shared 暂时独立维护。Mac SSH 使用独立 Command Line Tools，NAS 挂载权限不足时由 Windows 通过 Git over SSH 快进同步 Mac 工作区。

- 已知待核对项：Win 的部分非布局包使用空字符串 updatedAt，而 Mac 使用 DateTimeOffset。Mac 低延迟输入解析未带回设备和会话字段。握手通过不代表键鼠、文本与文件包都可用，需分别验证。
