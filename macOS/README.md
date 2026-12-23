# IPControl Mac Agent

For Windows integration, start with the [Mac–Windows sync log and test checklist](docs/sync-log.md) and the [protocol notes](docs/mac-win-alignment.md).

This repository now contains only the macOS controlled-side Agent for IPControl. The Windows Host is maintained outside this Mac-side workspace.

## Projects

- `src/IPControl.Agent`: macOS receiver that listens on TCP port `47477`, reports screen size, and injects input through CoreGraphics.
- `src/IPControl.Shared`: JSON line protocol, shared packet models, heartbeat, TLS, and UDP discovery contracts needed by the Mac Agent.

## Features

- Native macOS input injection via CoreGraphics `CGEvent`.
- Optional TLS transport.
- Pairing token challenge/response before input is accepted.
- Low-latency binary input channel with automatic JSON line fallback.
- Heartbeat ping/pong for dead connection detection.
- UDP LAN discovery.
- Host-to-agent clipboard sync.
- Local macOS control panel at `http://127.0.0.1:47478/`.
- Cross-screen file drag preview and file/folder transfer with safe receive paths.

## Build

The Agent targets .NET 8. Use a .NET 8 or later SDK to build it. The app bundle includes its own .NET runtime and targets macOS 12 or later. Packaging requires Xcode Command Line Tools and builds for the current architecture (Intel or Apple silicon).

```bash
dotnet build ./IPControl.sln
```

## Run

```bash
dotnet run --project ./src/IPControl.Agent
```

For the browser panel, set `IPCONTROL_OPEN_UI=1`. A source run uses the installed .NET runtime and does not build the Swift helpers. If only .NET 10 is installed, you can opt in to runtime roll-forward for this command.

```bash
DOTNET_ROLL_FORWARD=Major IPCONTROL_OPEN_UI=1 dotnet run --project ./src/IPControl.Agent
```

## Build and open the app

Starting with 1.0.4, packaging uses the unique valid Apple Development identity in the Mac user's keychain, or the identity selected by `IPCONTROL_SIGN_IDENTITY`. Run from a local Terminal if Keychain requires confirmation. Helpers are signed before the app. A signing failure stops installation instead of silently switching to ad hoc signing. For temporary builds only, explicitly set `IPCONTROL_SIGN_IDENTITY=-`; do not install these over a trusted build.

When migrating from an ad hoc build, quit the old copy, launch the installed app and check **Privacy & Security → Accessibility**. If the old entry is checked but the running app still reports no access, remove the stale entry, add the installed app again, enable it and relaunch. Check **Input Monitoring** separately if the input helper fails. **运行详情 → 控制端输入助手** shows whether the helper actually enabled its event tap.

```bash
./artifacts/pack-macos.sh
open "artifacts/mac-agent/IPControl Agent.app"
```

The app opens a native window with an AppKit toolbar. The toolbar adopts the system appearance on each OS version. Build with the macOS 26 SDK or newer for Liquid Glass on supported systems. Closing the window keeps the Agent running. Use the menu bar item to reopen it or quit.

### Single instance

Starting with v1.0.1, the app and CLI share a per-user lock at `~/Library/Application Support/IPControl/agent.lock`, even when launched from different directories or with different TCP ports. A second launch exits before starting any helpers. To switch builds, quit from the menu bar or stop the CLI with Control-C first.

The lock file may remain after exit. macOS releases the lock when the process ends. Leave the file in place. Older builds do not participate in this lock.

### Local version history

The local `main` branch tracks source, UI assets, scripts and documentation. Build output and local settings stay outside Git. The initial tags are `v1.0.0` (baseline) and `v1.0.1` (single instance). To inspect releases or open the baseline in a separate directory without changing the active checkout, use:

```bash
git log --oneline --decorate --all
git diff --stat v1.0.0 v1.0.1
git worktree add --detach ../IPControl-v1.0.0 v1.0.0
```

## Install To Applications

```bash
./artifacts/install-macos-app.sh
open "/Applications/IPControl Agent.app"
```

The macOS Agent exposes a local control panel while it is running:

```text
http://127.0.0.1:47478/
```

If the default port is busy, use the URL printed on startup. The panel binds to loopback only.

- Check the sidebar for the local address, connection state and pairing code. Use **运行详情** for diagnostics, TLS status and permission shortcuts.
- Use **扫描网络** to find devices or **添加设备** to enter a remote address. Use **设置** (⌘,) to configure mouse and keyboard sharing.
- Drag displays to arrange them. Click a display to change its layout size. Changes are saved on this Mac. The center button between the zoom controls fits all displays in the canvas.
- After a mouse handoff is granted, the Mac input helper temporarily requests foreground status to hide the local pointer. Return across the shared edge or press Control + Option + Delete (Backspace) to release it. Keyboard-only control does not hide the mouse.
- Once connected, drop files or folders in **发送文件** or select them with the file picker.
- Set `IPCONTROL_SHOW_WINDOW=0` to run the packaged app in the background. Set `IPCONTROL_OPEN_UI=1` to use the browser panel instead.

### Accessibility setup

Starting with v1.0.3, the native window offers the Accessibility guide only on first use if permission is missing. Upgrades with a saved window frame skip this prompt. The sidebar continues to show the current macOS permission state. This permission lets connected devices operate the Mac's mouse and keyboard. Grant it only on a trusted network.

1. Choose **打开辅助功能设置** in the guide. The guide stays visible beside System Settings.
2. Enable the running app. If it is missing, drag its icon from the guide into the list or use **+** to add it. **在访达中显示应用** selects the exact running copy in Finder.
3. The guide closes when the Agent detects permission. After **稍后** or closing the guide, it stays dismissed across restarts. Choose **授权辅助功能** in the sidebar to reopen it manually.

The browser and CLI do not show this native guide. For a terminal launch, grant the terminal app access in `System Settings > Privacy & Security > Accessibility` (macOS 12 uses `System Preferences > Security & Privacy > Privacy`). If keyboard input is blocked, also check `Input Monitoring`.

Optional macOS environment variables:

```bash
export IPCONTROL_UI_PORT=47478
export IPCONTROL_OPEN_UI=1
export IPCONTROL_STATUS_ITEM=0
```

## TLS

Set this on the Agent before starting it:

```bash
export IPCONTROL_USE_TLS=1
dotnet run --project ./src/IPControl.Agent
```

The Host must connect with TLS enabled as well.

## Binary Input Channel

The Agent first completes the existing JSON pairing flow. In the `Hello` packet it reports:

```json
{
  "supportsBinaryInput": true,
  "binaryInputVersion": 2
}
```

After the Host has authenticated over JSON, it may open a second TCP connection to the same Agent port and immediately send one of these ASCII magic headers:

```text
IPCBIN1\n
IPCONTROL_BINARY_V1\n
```

The Agent accepts that binary channel only from a remote IP address that has already authenticated through JSON. If the magic header is absent, the connection falls back to the original JSON line protocol.

Binary frames are little-endian and intentionally fixed-width:

| Kind | Payload | Meaning |
| --- | --- | --- |
| `1` | `int16 dx`, `int16 dy` | Relative mouse move |
| `2` | `int32 x`, `int32 y` | Absolute mouse move |
| `3` | `byte button`, `byte isDown` | Mouse button, where button is `0` left, `1` right, `2` middle |
| `4` | `int16 wheelDelta` | Mouse wheel delta |
| `5` | `uint16 windowsVk`, `uint16 windowsScanCode`, `byte isDown` | Keyboard event using Windows VK and ScanCode |
| `6` | none | Release all modifiers |

## File Transfer

Windows Host can send `FileDragPreviewStart`, `FileDragPreviewMove`, `FileDragPreviewDrop`, and `FileDragPreviewCancel` packets before the existing file transfer packets. The macOS Agent shows an always-on-top edge buffer preview near the closest screen edge to `dropX/dropY`, including a glowing transfer strip and file card, without blocking input injection.

When a transfer is dropped on the primary macOS screen, the Agent saves files to `~/Desktop` and tries to set Finder desktop icon positions near the drop point. If no drop point is available, files are saved under:

```text
~/Downloads/IPControl Transfers/<device>/<timestamp>/
```

All received relative paths are normalized and rejected if they are absolute or contain `..`.

## Known Limitations

- macOS key mapping is optimized for common US-layout keys.
- The browser upload form transfers files and their relative paths. Empty folders are skipped.
