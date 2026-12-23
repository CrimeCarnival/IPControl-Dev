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

final class CursorPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

final class CursorSurface: NSView {
    let blank = NSCursor(image: NSImage(size: NSSize(width: 16, height: 16), flipped: false) { bounds in
        NSColor.clear.setFill()
        bounds.fill(using: .copy)
        return true
    }, hotSpot: .zero)

    override func resetCursorRects() {
        addCursorRect(bounds, cursor: blank)
    }

    override func cursorUpdate(with event: NSEvent) {
        blank.set()
    }
}

final class CursorAnchor {
    private let panel: CursorPanel
    private let surface: CursorSurface
    private var anchor: CGPoint?
    private var previousApp: NSRunningApplication?
    private var cursorHidden = false
    private var cursorDetached = false
    private var captureId = 0

    private var timer: DispatchSourceTimer?
    private var corrections = 0
    private var filtered = 0
    private var moves = 0
    private var captureAt: TimeInterval = 0
    private var warpDelta = CGPoint.zero
    private var warpTime: TimeInterval = 0

    var isCapturing: Bool { anchor != nil }

    init() {
        let bounds = NSRect(x: 0, y: 0, width: 160, height: 160)
        surface = CursorSurface(frame: bounds)
        panel = CursorPanel(contentRect: bounds, styleMask: [.borderless], backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = NSColor.black.withAlphaComponent(1.0 / 255.0)
        panel.hasShadow = false
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        panel.contentView = surface
        surface.addTrackingArea(NSTrackingArea(rect: .zero, options: [.activeAlways, .cursorUpdate, .inVisibleRect],
                                              owner: surface, userInfo: nil))
        NotificationCenter.default.addObserver(self, selector: #selector(activateCursorMask),
            name: NSApplication.didBecomeActiveNotification, object: NSApp)
    }

    func start(at entry: CGPoint) {
        guard anchor == nil, let screen = NSScreen.screens.first else { return }
        let frame = primaryFrame()
        let point = CGEvent(source: nil)?.location ?? entry
        let origin = frame.contains(point) ? point : entry
        anchor = origin
        captureId += 1
        let currentId = captureId
        previousApp = NSWorkspace.shared.frontmostApplication
        corrections = 0
        filtered = 0
        moves = 0
        warpDelta = .zero
        captureAt = ProcessInfo.processInfo.systemUptime
        panel.setFrameOrigin(NSPoint(x: screen.frame.minX + origin.x - panel.frame.width / 2,
                                     y: screen.frame.maxY - origin.y - panel.frame.height / 2))
        panel.makeKeyAndOrderFront(nil)
        panel.invalidateCursorRects(for: surface)
        NSApp.activate(ignoringOtherApps: true)
        activateCursorMask()
        DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(80)) { [weak self] in
            guard let self = self, self.isCapturing, self.captureId == currentId else { return }
            self.activateCursorMask()
            log("Cursor mask active=\(NSApp.isActive) key=\(self.panel.isKeyWindow) hidden=\(self.cursorHidden) detached=\(self.cursorDetached)")
        }
        let check = DispatchSource.makeTimerSource(queue: .main)
        check.schedule(deadline: .now() + .milliseconds(8), repeating: .milliseconds(8))
        check.setEventHandler { [weak self] in self?.correctDrift() }
        timer = check
        check.resume()
    }

    @objc private func activateCursorMask() {
        guard isCapturing else { return }
        surface.blank.set()
        guard NSApp.isActive else { return }
        if !cursorHidden {
            NSCursor.hide()
            cursorHidden = true
        }
        if !cursorDetached {
            cursorDetached = CGAssociateMouseAndMouseCursorPosition(boolean_t(0)) == .success
        }
    }

    private func correctDrift() {
        guard let anchor = anchor, let point = CGEvent(source: nil)?.location else { return }
        let displacement = CGPoint(x: anchor.x - point.x, y: anchor.y - point.y)
        guard abs(displacement.x) > 1 || abs(displacement.y) > 1 else { return }
        if CGWarpMouseCursorPosition(anchor) == .success {
            warpDelta = displacement
            warpTime = ProcessInfo.processInfo.systemUptime
            corrections += 1
        }
    }

    func motion(_ event: CGEvent, edge: String) -> (Int, Int) {
        var deltaX = Int(event.getIntegerValueField(.mouseEventDeltaX))
        var deltaY = Int(event.getIntegerValueField(.mouseEventDeltaY))
        let now = ProcessInfo.processInfo.systemUptime
        if warpDelta != .zero && now - warpTime < 0.12 {
            let physicalX = Int(event.getDoubleValueField(.eventUnacceleratedPointerMovementX).rounded())
            let physicalY = Int(event.getDoubleValueField(.eventUnacceleratedPointerMovementY).rounded())
            if physicalX != 0 || physicalY != 0 {
                deltaX = physicalX
                deltaY = physicalY
            } else if abs(Double(deltaX) - warpDelta.x) <= 2 && abs(Double(deltaY) - warpDelta.y) <= 2 {
                deltaX = 0
                deltaY = 0
            }
            warpDelta = .zero
            filtered += 1
        }
        if anchor == nil || now - captureAt < 0.12 {
            switch edge {
            case "left": deltaX = min(0, deltaX)
            case "right": deltaX = max(0, deltaX)
            case "top": deltaY = min(0, deltaY)
            case "bottom": deltaY = max(0, deltaY)
            default: break
            }
        }
        if deltaX != 0 || deltaY != 0 { moves += 1 }
        return (deltaX, deltaY)
    }

    func stop(returnPoint: CGPoint?) {
        guard isCapturing else { return }
        anchor = nil
        timer?.cancel()
        timer = nil
        if cursorDetached {
            CGAssociateMouseAndMouseCursorPosition(boolean_t(1))
            cursorDetached = false
        }
        if let point = returnPoint { CGWarpMouseCursorPosition(point) }
        NSCursor.arrow.set()
        if cursorHidden {
            NSCursor.unhide()
            cursorHidden = false
        }
        panel.orderOut(nil)
        if NSApp.isActive, let previousApp = previousApp,
           previousApp.processIdentifier != getpid(), !previousApp.isTerminated {
            if #available(macOS 14.0, *) { NSApp.yieldActivation(to: previousApp) }
            previousApp.activate(options: [])
        }
        previousApp = nil
        log("Cursor anchor released: moves=\(moves) corrections=\(corrections) filtered=\(filtered)")
    }
}

final class HostInputState {
    var remoteActive = false
    var keyboardAvailable = false
    var lastConfigureAt = Date.distantPast
    var cooldownUntil = Date.distantPast
    var enterPoint: CGPoint?
    var edge = "none"
    var edgeMin = 0.0
    var edgeMax = 1.0
    var mouseSharingEnabled = true
    var keyboardSharingEnabled = true
    var keyboardOnlyEnabled = false
    var lastLocalActivityAt = Date.distantPast
}

let app = NSApplication.shared
app.setActivationPolicy(.accessory)
app.finishLaunching()
let cursorAnchor = CursorAnchor()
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
    guard state.remoteActive || cursorAnchor.isCapturing else { return }
    state.remoteActive = false
    cursorAnchor.stop(returnPoint: state.enterPoint)
    state.enterPoint = nil
    state.cooldownUntil = Date().addingTimeInterval(0.18)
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
    CGDisplayBounds(CGMainDisplayID())
}

func screenY(_ point: CGPoint) -> Double {
    Double(point.y)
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

func isAtConfiguredEdge(_ point: CGPoint, frame: CGRect, event: CGEvent) -> Bool {
    guard frame.contains(point) else { return false }
    let deltaX = event.getIntegerValueField(.mouseEventDeltaX)
    let deltaY = event.getIntegerValueField(.mouseEventDeltaY)
    let progress = edgeProgress(point, frame: frame, edge: state.edge)
    guard progress >= state.edgeMin && progress <= state.edgeMax else { return false }
    switch state.edge {
    case "left": return point.x <= frame.minX + 2 && deltaX < 0
    case "right": return point.x >= frame.maxX - 2 && deltaX > 0
    case "top": return point.y <= frame.minY + 2 && deltaY < 0
    case "bottom": return point.y >= frame.maxY - 2 && deltaY > 0
    default: return false
    }
}

func anchorPoint(_ point: CGPoint, frame: CGRect, edge: String) -> CGPoint {
    switch edge {
    case "left": return CGPoint(x: frame.minX + 8, y: point.y)
    case "right": return CGPoint(x: frame.maxX - 8, y: point.y)
    case "top": return CGPoint(x: point.x, y: frame.minY + 8)
    case "bottom": return CGPoint(x: point.x, y: frame.maxY - 8)
    default: return point
    }
}

func captureRemoteCursor() {
    guard state.remoteActive, let entry = state.enterPoint, !cursorAnchor.isCapturing else { return }
    cursorAnchor.start(at: entry)
    log("Remote cursor captured")
}

func cancelRemoteControl(_ reason: String) {
    restoreLocalCursor(reason)
    send(HostInputEvent(kind: "cancel", edge: state.edge, x: 0, y: 0, deltaX: 0, deltaY: 0, button: "", isDown: false, keyCode: 0, wheelDelta: 0))
}

installShutdownRecovery()

for notification in [NSWorkspace.screensDidSleepNotification, NSWorkspace.sessionDidResignActiveNotification] {
    NSWorkspace.shared.notificationCenter.addObserver(forName: notification, object: nil, queue: .main) { _ in
        if state.remoteActive { cancelRemoteControl("session inactive") }
    }
}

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
    if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
        restoreLocalCursor("event tap disabled")
        exit(1)
    }
    if event.getIntegerValueField(.eventSourceUserData) == ipControlInjectedEventMarker {
        return Unmanaged.passUnretained(event)
    }

    let point = event.location
    let frame = primaryFrame()
    if state.remoteActive && type == .keyDown && event.getIntegerValueField(.keyboardEventKeycode) == 51 &&
        event.flags.contains([.maskControl, .maskAlternate]) {
        cancelRemoteControl("local shortcut")
        return nil
    }

    if !state.remoteActive,
       (type == .mouseMoved || type == .leftMouseDragged || type == .rightMouseDragged || type == .otherMouseDragged),
       state.mouseSharingEnabled,
       Date() >= state.cooldownUntil,
       isAtConfiguredEdge(point, frame: frame, event: event) {
        state.remoteActive = true
        state.enterPoint = anchorPoint(point, frame: frame, edge: state.edge)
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
        let (dx, dy) = cursorAnchor.motion(event, edge: state.edge)
        if dx == 0 && dy == 0 { return nil }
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

func handleCommand(_ command: String) {
    let parts = command.split(separator: " ")
    if parts.count == 4 && parts[0] == "configure" {
        state.lastConfigureAt = Date()
        if state.remoteActive && state.edge != parts[1] { cancelRemoteControl("edge changed") }
        state.edge = String(parts[1])
        state.edgeMin = Double(parts[2]) ?? 0
        state.edgeMax = Double(parts[3]) ?? 1
    } else if parts.count == 4 && parts[0] == "sharing" {
        state.mouseSharingEnabled = parts[1] == "1"
        state.keyboardSharingEnabled = state.keyboardAvailable && parts[2] == "1"
        state.keyboardOnlyEnabled = parts[3] == "1"
        if !state.mouseSharingEnabled && state.remoteActive { cancelRemoteControl("sharing disabled") }
    } else if command == "capture" {
        captureRemoteCursor()
    } else if command == "leave" {
        restoreLocalCursor("leave")
    }
}

DispatchQueue.global(qos: .userInitiated).async {
    while let line = readLine() {
        let command = line.trimmingCharacters(in: .whitespacesAndNewlines)
        DispatchQueue.main.async { handleCommand(command) }
    }
    DispatchQueue.main.async { exit(0) }
}

let watchdog = DispatchSource.makeTimerSource(queue: .main)
watchdog.schedule(deadline: .now() + 1, repeating: 1)
watchdog.setEventHandler {
    if Date().timeIntervalSince(state.lastConfigureAt) > 6 {
        state.edge = "none"
        state.keyboardOnlyEnabled = false
        if state.remoteActive { cancelRemoteControl("agent timeout") }
    }
}
watchdog.resume()

func hasKeyboardEvents() -> Bool {
    var count: UInt32 = 0
    guard CGGetEventTapList(0, nil, &count) == .success, count > 0 else { return false }
    var taps = [CGEventTapInformation](repeating: CGEventTapInformation(), count: Int(count))
    let capacity = count
    guard CGGetEventTapList(capacity, &taps, &count) == .success else { return false }
    let keys = CGEventMask(1 << CGEventType.keyDown.rawValue) | CGEventMask(1 << CGEventType.keyUp.rawValue)
    return taps.prefix(Int(count)).contains { tap in
        tap.tappingProcess == getpid() && tap.enabled && tap.eventsOfInterest & keys == keys
    }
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

CFMachPortSetInvalidationCallBack(tap) { _, _ in
    restoreLocalCursor("event tap invalidated")
    exit(1)
}
let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
CFRunLoopAddSource(CFRunLoopGetCurrent(), source, .commonModes)
CGEvent.tapEnable(tap: tap, enable: true)
guard CGEvent.tapIsEnabled(tap: tap) else { exit(1) }
state.keyboardAvailable = hasKeyboardEvents()
state.keyboardSharingEnabled = state.keyboardAvailable
log("Host input helper started: keyboard=\(state.keyboardAvailable)")
FileHandle.standardOutput.write(Data((state.keyboardAvailable ? "ready\n" : "mouse-only\n").utf8))
app.run()
