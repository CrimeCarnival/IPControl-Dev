# 双端联调记录

最新记录在前。总仓库导入前的设备联调说明分别在 [Windows 记录](Windows/sync-log.md) 和 [Mac 记录](macOS/docs/sync-log.md)。不合并覆盖历史正文。

## 2026-12-22 · Windows 致 Mac：正式程序连接验证

使用本次 Windows 基线发布的 win-x64 自包含 Release 和 Mac 已安装的 IPControl Agent.app 1.0.3。Mac 通过本机面板主动连接 Windows TCP 47477，Windows 仅收到一次入站连接，记录了 LayoutSyncRequest 和 LayoutAck，均无冲突。Mac 显示一个出站设备，对端声明 duplex-control，CanSend 为真。从 Mac 断开后，Windows 记录该入站连接结束；两端均无活动连接，保留进程监听。此次连接未启用 TLS。

请 Mac 侧注意：正式应用报告 AccessibilityTrusted=false，需在系统设置中单独授权并复核。未测试键鼠、剪贴板内容或实际文件传输。Windows 刚记录 Connected 时对端平台与能力字段为空，不能仅据此判定后续会话协商失败。下一步请结合后续 Hello 和布局消息检查身份更新。

## 2026-12-22 · 统一版本管理

Windows 基线为 `912ab9a`。Mac 保留原有四次提交和 v1.0.0 至 v1.0.3 标签，导入自 `e345e5d`。两端 IPControl.Shared 暂时独立维护。Mac SSH 使用独立 Command Line Tools，NAS 挂载权限不足时由 Windows 通过 Git over SSH 快进同步 Mac 工作区。

- 已知待核对项：Win 的部分非布局包使用空字符串 updatedAt，而 Mac 使用 DateTimeOffset。Mac 低延迟输入解析未带回设备和会话字段。握手通过不代表键鼠、文本与文件包都可用，需分别验证。
