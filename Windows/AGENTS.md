# AGENTS.md

## Scope

These instructions apply to the entire `IPcontrol` project.

## Editing Rules

- Only modify Windows-side code by default, including the Windows Host app and shared code needed by the Windows Host.
- This repository intentionally contains only the Windows Host side plus shared Host protocol code.
- Do not add macOS/Linux/remote Agent code back into this repository unless the user explicitly requests it.
- If a requested fix appears to require macOS-side Agent changes, stop and explain that the change belongs in the external macOS Agent project before editing anything here.
- Prefer keeping shared protocol changes backward-compatible with the existing remote Agent behavior.
- After every code change, rebuild the affected project before reporting completion.
- If `IPControl.Host` is already running and blocks the Windows Host build output, close/stop the running Host process first, then rebuild the Debug Host project.

## Project Notes

- Windows Host code lives under `src/IPControl.Host`.
- Shared protocol/model code lives under `src/IPControl.Shared`.
- macOS/Linux/remote Agent code is not part of this repository.
