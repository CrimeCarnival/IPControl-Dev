# IPControl 双端工作区

同一条 `main` 历史，Windows 与 macOS 各有独立源码和构建目录。以 NAS 的 `App/IPControl-Dev/IPControl.git` 为中央裸仓库，不在其中编辑或编译。旧工程保留为迁移前备份。原 Mac 的 v1.0.0 至 v1.0.3 标签仍指向迁移前的 Mac 工程，不是 Windows 版本号。

| 路径 | 用途 |
| --- | --- |
| [Windows](Windows/README.md) | WinForms 主控及受控端，含 Windows 版 IPControl.Shared |
| [macOS](macOS/README.md) | macOS Agent、Swift 助手、面板和 macOS 版 IPControl.Shared |
| [sync-log.md](sync-log.md) | 新的双端联调记录 |
| tools | Windows 发起 SSH 同步和连接检查 |

## 日常操作

两端在各自的本地工作区编辑。开始前执行 `git pull --ff-only`，提交后执行 `git push origin main`。禁止强推。出现分叉或未提交修改时先核对差异。macOS 端需要在访达挂载 C-Art，并允许所用本地终端访问网络宗卷。SSH 会话未获此权限时由 Windows 运行下列命令。不要用文件同步软件复制正在工作的 .git 目录。

从 Windows 的总仓库根目录打开 PowerShell。脚本使用本机 Git 中的 mac-worktree 远程地址和本机受限目录下的 SSH 密钥，私钥不随仓库分发。

```powershell
.\tools\Invoke-Pair.ps1
.\tools\Invoke-Pair.ps1 -Action Sync
.\tools\Invoke-Pair.ps1 -Action Build
.\tools\Invoke-Pair.ps1 -Action Connect -StartApps
```

- 默认 Check 只读检查两端提交、修改数量、工具及进程。Sync 要求当前两端干净，Windows 主分支已推送 NAS，且 Mac 可快进。Mac 新提交也可以在 Windows 上先 `git fetch mac-worktree`，检查后 `git merge --ff-only mac-worktree/main` 再推送 NAS。不要在有未提交工作时覆盖 Mac。
- Build 编译两端 .NET 工程并发布 Windows 自包含 Release 到 `Windows\artifacts\IPControl-win-x64`。先从托盘退出此工作区的 Host，避免锁定输出。不会替换 Mac 已安装应用。Mac 原生助手打包另见下文。
- Connect 使用正在运行的两个程序。加 -StartApps 时启动缺失的 Windows Release 和 Mac 已安装应用。Windows 只允许有一个 Host 实例。通过 SSH 调 Mac 回环面板，Mac 向 SSH 客户端所在的 Windows 地址发起连接。依赖两端默认明文控制通道、Mac 本机面板和已登录的图形桌面，只在可信局域网使用。工作区版本一致不等于正在运行的程序版本一致。
- 连接测试会应用实际共享偏好，可能同步剪贴板和设备布局。运行前请确认需要测试、剪贴板无敏感内容且没有其他连接。脚本只做握手、状态和布局往返检查，不主动注入输入、写剪贴板或发送文件。完成后断开本次连接，保留程序。SSH 中断时请在 Mac 面板手动确认是否已断开。
- Windows 侧 SSH 客户端默认使用 `%LOCALAPPDATA%\IPControl-Dev\SSH` 下的专用密钥和已验证的主机文件。地址变化时需重新确认主机指纹、来源限制和本地 Git 地址。不要在脚本里关闭主机校验。
- 此 Windows 工作区的 origin 通过本地 remote.origin.receivepack / uploadpack 指定仅信任 NAS 裸仓库的精确路径，不改全局配置。重新克隆后如提示归属不同，先核对 NAS 挂载、仓库所有者和共享权限，不要通配信任所有仓库。

## 单独构建

Windows 使用 .NET 8 SDK，运行 `dotnet build Windows/IPControl.sln`，启动 `Windows\src\IPControl.Host\bin\Debug\net8.0-windows\IPControl.Host.exe`。

Mac 的 SSH 登录没有 Homebrew 路径时，先设置以下仅对当前 shell 生效的环境。独立命令行工具可用时才设置 DEVELOPER_DIR。

```bash
export PATH="/usr/local/bin:/opt/homebrew/bin:$PATH"
export DEVELOPER_DIR=/Library/Developer/CommandLineTools
dotnet build macOS/IPControl.sln
open "/Applications/IPControl Agent.app"
```

命令行启动可用 `dotnet run --project macOS/src/IPControl.Agent`（目标 net8.0，需要对应运行时），不要与 .app 同时启动。仅安装较新 SDK 时，使用 `cd macOS && ./artifacts/pack-macos.sh` 生成自包含版本，再打开 `artifacts/mac-agent/IPControl Agent.app`。编译成功不代表已更新 /Applications 的程序。
