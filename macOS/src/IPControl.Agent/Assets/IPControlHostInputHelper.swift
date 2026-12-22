import AppKit
import ApplicationServices
import Darwin
import Foundation

struct HostInputEvent: Encodable {
    let kind: String
    let edge: String
    let x: Double
    let y: Double
    let deltaX: Int
    let deltaY: Int
    let button: String
    let isDown: Bool
    let keyCode: Int
    let wheelDelta: Int
}

final class HostInputState {
    var remoteActive = false
    var lastPoint: CGPoint?
    var lastEnterAt = Date.distantPast
    var enterPoint: CGPoint?
    var edge = "none"
    var edgeMin = 0.0
    var edgeMax = 1.0
    var cursorHidden = false
    var mouseSharingEnabled = true
    var keyboardSharingEnabled = true
    var keyboardOnlyEnabled = false
    var lastLocalActivityAt = Date.distantPast
    var suppressMouseUntil = Date.distantPast
}

let state = HostInputState()
let ipControlInjectedEventMarker: Int64 = 0x49504354
var signalSources: [DispatchSourceSignal] = []

func send(_ event: HostInputEvent) {
    guard let data = try? JSONEncoder().encode(event) else { return }
    FileHandle.standardOutput.write(data)
    FileHandle.standardOutput.write(Data([0x0a]))
}

func log(_ message: String) {
    let line = "\(Date()) \(message)\n"
    guard let data = line.data(using: .utf8) else { return }
    let url = URL(fileURLWithPath: "/private/tmp/ipcontrol-host-input-helper.log")
    if FileManager.default.fileExists(atPath: url.path),
       let handle = try? FileHandle(forWritingTo: url) {
        defer { try? handle.close() }
        _ = try? handle.seekToEnd()
        try? handle.write(contentsOf: data)
        return
    }
    try? data.write(to: url)
}

func restoreLocalCursor(_ reason: String) {
    CGAssociateMouseAndMouseCursorPosition(boolean_t(1))
    if state.cursorHidden {
        CGDisplayShowCursor(CGMainDisplayID())
        state.cursorHidden = false
    }
    state.remoteActive = false
    state.enterPoint = nil
    state.suppressMouseUntil = Date.distantPast
    log("Restored local cursor: \(reason)")
}

func installShutdownRecovery() {
    atexit {
        restoreLocalCursor("process exit")
    }

    for signalNumber in [SIGTERM, SIGINT, SIGHUP, SIGQUIT] {
        signal(signalNumber, SIG_IGN)
        let source = DispatchSource.makeSignalSource(signal: signalNumber, queue: .main)
        source.setEventHandler {
            restoreLocalCursor("signal \(signalNumber)")
            exit(0)
        }
        source.resume()
        signalSources.append(source)
    }
}

func primaryFrame() -> CGRect {
    return NSScreen.main?.frame ?? CGRect(x: 0, y: 0, width: 1440, height: 900)
}

func screenY(_ point: CGPoint) -> Double {
    let frame = primaryFrame()
    return Double(frame.maxY - point.y)
}

func buttonName(_ type: CGEventType) -> String {
    switch type {
    case .rightMouseDown, .rightMouseUp:
        return "right"
    case .otherMouseDown, .otherMouseUp:
        return "middle"
    default:
        return "left"
    }
}

func edgeProgress(_ point: CGPoint, frame: CGRect, edge: String) -> Double {
    if edge == "left" || edge == "right" {
        return max(0, min(1, screenY(point) / Double(frame.height)))
    }
    return max(0, min(1, Double(point.x - frame.minX) / Double(frame.width)))
}

func isAtConfiguredEdge(_ point: CGPoint, frame: CGRect) -> Bool {
    let progress = edgeProgress(point, frame: frame, edge: state.edge)
    guard progress >= state.edgeMin && progress <= state.edgeMax else { return false }
    switch state.edge {
    case "left": return point.x <= frame.minX + 2
    case "right": return point.x >= frame.maxX - 2
    case "top": return screenY(point) <= 2
    case "bottom": return screenY(point) >= Double(frame.height - 2)
    default: return false
    }
}

func anchorPoint(_ point: CGPoint, frame: CGRect, edge: String) -> CGPoint {
    switch edge {
    case "left": return CGPoint(x: frame.minX + 4, y: point.y)
    case "right": return CGPoint(x: frame.maxX - 4, y: point.y)
    case "top": return CGPoint(x: point.x, y: frame.maxY - 4)
    case "bottom": return CGPoint(x: point.x, y: frame.minY + 4)
    default: return point
    }
}

func activateRemoteCursor(at point: CGPoint) {
    state.remoteActive = true
    state.enterPoint = point
    CGWarpMouseCursorPosition(point)
    state.suppressMouseUntil = Date().addingTimeInterval(0.05)
    state.lastPoint = point
}

func deactivateRemoteCursor() {
    guard state.remoteActive || state.cursorHidden else { return }
    state.remoteActive = false
    let frame = primaryFrame()
    let point = state.enterPoint ?? CGPoint(x: frame.maxX - 4, y: frame.midY)
    CGAssociateMouseAndMouseCursorPosition(boolean_t(1))
    CGWarpMouseCursorPosition(point)
    if state.cursorHidden {
        CGDisplayShowCursor(CGMainDisplayID())
        state.cursorHidden = false
    }
    state.lastPoint = point
    state.enterPoint = nil
    state.lastEnterAt = Date.distantPast
    state.suppressMouseUntil = Date.distantPast
}

installShutdownRecovery()

func reportLocalActivity(_ type: CGEventType) {
    let now = Date()
    if now.timeIntervalSince(state.lastLocalActivityAt) < 0.04 { return }
    state.lastLocalActivityAt = now
    send(HostInputEvent(kind: "localActivity", edge: state.edge, x: 0, y: 0, deltaX: 0, deltaY: 0, button: "", isDown: false, keyCode: 0, wheelDelta: 0))
}

func modifierIsDown(keyCode: Int, flags: CGEventFlags) -> Bool {
    switch keyCode {
    case 56, 60: return flags.contains(.maskShift)
    case 59, 62: return flags.contains(.maskControl)
    case 58, 61: return flags.contains(.maskAlternate)
    case 54, 55: return flags.contains(.maskCommand)
    case 57: return flags.contains(.maskAlphaShift)
    default: return false
    }
}

func isKeyboardEvent(_ type: CGEventType) -> Bool {
    return type == .keyDown || type == .keyUp || type == .flagsChanged
}

func sendKeyboardEvent(_ type: CGEventType, event: CGEvent, point: CGPoint) {
    let key = Int(event.getIntegerValueField(.keyboardEventKeycode))
    if type == .flagsChanged {
        send(HostInputEvent(kind: "key", edge: state.edge, x: Double(point.x), y: screenY(point), deltaX: 0, deltaY: 0, button: "", isDown: modifierIsDown(keyCode: key, flags: event.flags), keyCode: key, wheelDelta: 0))
        return
    }
    send(HostInputEvent(kind: "key", edge: state.edge, x: Double(point.x), y: screenY(point), deltaX: 0, deltaY: 0, button: "", isDown: type == .keyDown, keyCode: key, wheelDelta: 0))
}

let callback: CGEventTapCallBack = { _, type, event, userInfo in
    if event.getIntegerValueField(.eventSourceUserData) == ipControlInjectedEventMarker {
        return Unmanaged.passUnretained(event)
    }

    let point = event.location
    let frame = primaryFrame()
    let previous = state.lastPoint ?? point
    let pointDx = Int(round(point.x - previous.x))
    let pointDy = Int(round(point.y - previous.y))
    state.lastPoint = point

    if state.remoteActive,
       (type == .mouseMoved || type == .leftMouseDragged || type == .rightMouseDragged || type == .otherMouseDragged),
       Date() < state.suppressMouseUntil {
        return nil
    }

    if !state.remoteActive,
       (type == .mouseMoved || type == .leftMouseDragged || type == .rightMouseDragged || type == .otherMouseDragged),
       state.mouseSharingEnabled,
       isAtConfiguredEdge(point, frame: frame),
       Date().timeIntervalSince(state.lastEnterAt) > 0.8 {
        state.lastEnterAt = Date()
        activateRemoteCursor(at: anchorPoint(point, frame: frame, edge: state.edge))
        send(HostInputEvent(kind: "enter", edge: state.edge, x: Double(point.x), y: screenY(point), deltaX: 0, deltaY: 0, button: "", isDown: false, keyCode: 0, wheelDelta: 0))
        return nil
    }

    guard state.remoteActive else {
        if state.keyboardOnlyEnabled && state.keyboardSharingEnabled && isKeyboardEvent(type) {
            sendKeyboardEvent(type, event: event, point: point)
            return nil
        }

        switch type {
        case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged,
             .leftMouseDown, .leftMouseUp, .rightMouseDown, .rightMouseUp,
             .otherMouseDown, .otherMouseUp, .scrollWheel, .keyDown, .keyUp, .flagsChanged:
            reportLocalActivity(type)
        default:
            break
        }
        return Unmanaged.passUnretained(event)
    }

    switch type {
    case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
        if !state.mouseSharingEnabled {
            return Unmanaged.passUnretained(event)
        }
        let rawDx = Int(event.getIntegerValueField(.mouseEventDeltaX))
        let rawDy = Int(event.getIntegerValueField(.mouseEventDeltaY))
        let dx = rawDx == 0 ? pointDx : rawDx
        let dy = rawDy == 0 ? pointDy : rawDy
        send(HostInputEvent(kind: "mouse", edge: state.edge, x: Double(point.x), y: screenY(point), deltaX: dx, deltaY: dy, button: "", isDown: false, keyCode: 0, wheelDelta: 0))
        return nil
    case .leftMouseDown, .rightMouseDown, .otherMouseDown:
        if !state.mouseSharingEnabled {
            return Unmanaged.passUnretained(event)
        }
        send(HostInputEvent(kind: "button", edge: state.edge, x: Double(point.x), y: screenY(point), deltaX: 0, deltaY: 0, button: buttonName(type), isDown: true, keyCode: 0, wheelDelta: 0))
        return nil
    case .leftMouseUp, .rightMouseUp, .otherMouseUp:
        if !state.mouseSharingEnabled {
            return Unmanaged.passUnretained(event)
        }
        send(HostInputEvent(kind: "button", edge: state.edge, x: Double(point.x), y: screenY(point), deltaX: 0, deltaY: 0, button: buttonName(type), isDown: false, keyCode: 0, wheelDelta: 0))
        return nil
    case .scrollWheel:
        if !state.mouseSharingEnabled {
            return Unmanaged.passUnretained(event)
        }
        let delta = Int(event.getIntegerValueField(.scrollWheelEventDeltaAxis1)) * 120
        send(HostInputEvent(kind: "wheel", edge: state.edge, x: Double(point.x), y: screenY(point), deltaX: 0, deltaY: 0, button: "", isDown: false, keyCode: 0, wheelDelta: delta))
        return nil
    case .keyDown, .keyUp:
        if !state.keyboardSharingEnabled {
            return Unmanaged.passUnretained(event)
        }
        sendKeyboardEvent(type, event: event, point: point)
        return nil
    case .flagsChanged:
        if !state.keyboardSharingEnabled {
            return Unmanaged.passUnretained(event)
        }
        sendKeyboardEvent(type, event: event, point: point)
        return nil
    default:
        return nil
    }
}

DispatchQueue.global(qos: .userInitiated).async {
    while let line = readLine() {
        let command = line.trimmingCharacters(in: .whitespacesAndNewlines)
        let parts = command.split(separator: " ")
        if parts.count == 4 && parts[0] == "configure" {
            state.edge = String(parts[1])
            state.edgeMin = Double(parts[2]) ?? 0
            state.edgeMax = Double(parts[3]) ?? 1
            if state.edge == "none" {
                deactivateRemoteCursor()
            }
        } else if parts.count == 4 && parts[0] == "sharing" {
            state.mouseSharingEnabled = parts[1] == "1"
            state.keyboardSharingEnabled = parts[2] == "1"
            state.keyboardOnlyEnabled = parts[3] == "1"
            if !state.mouseSharingEnabled {
                deactivateRemoteCursor()
            }
        } else if command == "leave" {
            deactivateRemoteCursor()
        }
    }
    // The existing atexit handler restores the cursor when the Agent disappears.
    DispatchQueue.main.async { exit(0) }
}

let eventTypes: [CGEventType] = [
    .mouseMoved,
    .leftMouseDragged,
    .rightMouseDragged,
    .otherMouseDragged,
    .leftMouseDown,
    .leftMouseUp,
    .rightMouseDown,
    .rightMouseUp,
    .otherMouseDown,
    .otherMouseUp,
    .scrollWheel,
    .keyDown,
    .keyUp,
    .flagsChanged
]
let mask = eventTypes.reduce(CGEventMask(0)) { partial, eventType in
    partial | CGEventMask(1 << eventType.rawValue)
}

guard let tap = CGEvent.tapCreate(
    tap: .cgSessionEventTap,
    place: .headInsertEventTap,
    options: .defaultTap,
    eventsOfInterest: mask,
    callback: callback,
    userInfo: nil) else {
    restoreLocalCursor("event tap create failed")
    log("Unable to create event tap; grant Accessibility and Input Monitoring to IPControl Agent.app")
    fputs("Unable to create event tap\n", stderr)
    exit(1)
}

log("Host input helper started")
CFMachPortSetInvalidationCallBack(tap) { _, _ in
    restoreLocalCursor("event tap invalidated")
}
let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
CFRunLoopAddSource(CFRunLoopGetCurrent(), source, .commonModes)
CGEvent.tapEnable(tap: tap, enable: true)
CFRunLoopRun()
