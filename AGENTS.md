# AGENTS.md

## 项目概览

这个仓库现在只保留 IPControl 的 macOS 受控端：

- `src/IPControl.Agent`：macOS 受控端，监听 TCP `47477`，接收外部 Host 发来的输入包并在本机注入输入。
- `src/IPControl.Shared`：macOS Agent 与外部 Host 对接所需的协议、数据模型、心跳、TLS 和 UDP 发现逻辑。
- `artifacts/pack-macos.sh`：macOS Agent 打包脚本，输出 `artifacts/mac-agent/IPControl Agent.app`。

## 当前协作规则

本仓库只维护 macOS 受控端代码。不要重新加入 Windows Host、Windows 注入器或其他非 macOS 端实现；如果外部 Host 协议变化，只在本仓库补 Mac Agent 的发送/接收对接。

## mac 端可修改范围

优先把 macOS 相关变更限制在这些文件：

- `src/IPControl.Agent/NativeMacInputInjector.cs`
- `src/IPControl.Agent/MacLegacyInputInjector.cs`
- `src/IPControl.Agent/IInputInjector.cs` 中 macOS injector 选择逻辑
- `src/IPControl.Agent/PrimaryScreenInfo.cs`
- `src/IPControl.Agent/Program.cs`
- `src/IPControl.Agent/MacAgentControlPanel.cs`
- `src/IPControl.Agent/AgentRuntimeStatus.cs`
- `artifacts/pack-macos.sh`
- `artifacts/mac-agent/com.ipcontrol.agent.plist`
- README 中 macOS Agent 使用说明

修改 `src/IPControl.Agent/Program.cs` 时要特别小心，尽量只放启动、配对、广播、控制面板和 macOS Agent 生命周期逻辑。能放进 macOS injector 的逻辑，不要放到入口里。

## 不应重新加入的范围

以下内容已从仓库移除，不要恢复：

- `src/IPControl.Host/**`
- `src/IPControl.Agent/WindowsInputInjector.cs`
- `src/IPControl.Agent/LinuxInputInjector.cs`
- `IPControl.sln` 中的 Host 项目引用

如果 macOS bug 看起来源自外部 Host 发送的数据，说明诊断结果和 Mac 侧可兼容的改法，不在本仓库添加 Host 实现。

## 平台实现要点

- macOS 首选 `NativeMacInputInjector`，通过 CoreGraphics `CGEvent` 注入鼠标、键盘和滚轮。
- `MacLegacyInputInjector` 是 Python Quartz / AppleScript 兜底方案，只在 native injector 不可用时使用。
- macOS 输入通常需要系统权限：Accessibility；若键盘被拦截，还需要 Input Monitoring。
- 当前 macOS 键盘映射是 Windows VK 到 macOS key code，改映射时要考虑 US 布局和修饰键行为。
- 剪贴板同步在 macOS 侧通过 `/usr/bin/pbcopy`。

## 构建与验证

常用命令：

```bash
dotnet build IPControl.sln
dotnet run --project ./src/IPControl.Agent
./artifacts/pack-macos.sh
```

如果只验证 macOS Agent，可优先运行：

```bash
dotnet build ./src/IPControl.Agent/IPControl.Agent.csproj
dotnet run --project ./src/IPControl.Agent
```

运行 macOS Agent 前确认：

1. 已在 `System Settings > Privacy & Security > Accessibility` 授权终端或 `IPControl Agent.app`。
2. 若键盘输入无效，也在 `Input Monitoring` 中授权。
3. Host 连接后，终端会显示 pairing token，需要与 Host 弹窗中的 token 对上。

## 代码风格与维护约定

- macOS P/Invoke 常量和映射表应集中在 macOS injector 内，避免泄漏到共享层。
- 不提交或改动 `artifacts/mac-agent` 中由发布命令生成的大型二进制产物，除非用户明确要求重新打包并保留产物。
- 做窄范围修复：能只改 macOS injector 的，不改 Agent 入口；能不改 Shared 协议的，不改协议。
- 每次完成修改或构建后，在最终回复里告诉用户如何启动 Mac 端，包括命令行启动方式和 `.app` 启动方式。
