import AppKit
import Foundation

struct EdgeDropEvent: Encodable {
    let kind: String
    let transferId: String
    let x: Double
    let y: Double
    let paths: [String]
}

final class EdgeDropView: NSView {
    private static var recentSends: [String: Date] = [:]
    private let edgeName: String
    private var active = false

    init(frame frameRect: NSRect, edgeName: String) {
        self.edgeName = edgeName
        super.init(frame: frameRect)
        wantsLayer = true
        layer?.backgroundColor = NSColor(calibratedWhite: 0, alpha: 0.01).cgColor
        registerForDraggedTypes([.fileURL])
    }

    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation {
        let paths = filePaths(from: sender.draggingPasteboard)
        guard paths.isEmpty == false else {
            return []
        }
        setActive(true)
        sendDrop(paths: paths, sender: sender, phase: "entered")
        return .copy
    }

    override func draggingUpdated(_ sender: NSDraggingInfo) -> NSDragOperation {
        return filePaths(from: sender.draggingPasteboard).isEmpty ? [] : .copy
    }

    override func draggingExited(_ sender: NSDraggingInfo?) {
        setActive(false)
        log("exited \(edgeName)")
    }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        let paths = filePaths(from: sender.draggingPasteboard)
        guard paths.isEmpty == false else {
            setActive(false)
            return false
        }

        sendDrop(paths: paths, sender: sender, phase: "drop")
        setActive(false)
        return true
    }

    override func concludeDragOperation(_ sender: NSDraggingInfo?) {
        setActive(false)
    }

    private func sendDrop(paths: [String], sender: NSDraggingInfo, phase: String) {
        let signature = paths.sorted().joined(separator: "\u{1f}")
        let now = Date()
        Self.recentSends = Self.recentSends.filter { now.timeIntervalSince($0.value) < 4.0 }
        if let previous = Self.recentSends[signature], now.timeIntervalSince(previous) < 1.5 {
            log("skip duplicate \(phase) \(edgeName) count=\(paths.count)")
            return
        }
        Self.recentSends[signature] = now

        let point = sender.draggingLocation
        let screenFrame = window?.screen?.frame ?? NSScreen.main?.frame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
        let windowFrame = window?.frame ?? .zero
        let screenPoint = NSPoint(x: windowFrame.minX + point.x, y: windowFrame.minY + point.y)
        let event = EdgeDropEvent(
            kind: "drop",
            transferId: UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased(),
            x: Double(screenPoint.x - screenFrame.minX),
            y: Double(screenFrame.maxY - screenPoint.y),
            paths: paths
        )
        send(event)
        log("\(phase) send \(edgeName) count=\(paths.count)")
    }

    private func setActive(_ value: Bool) {
        guard active != value else { return }
        active = value
        layer?.backgroundColor = value
            ? NSColor(calibratedRed: 0.34, green: 0.86, blue: 1.0, alpha: 0.42).cgColor
            : NSColor(calibratedWhite: 0, alpha: 0.01).cgColor
    }

    private func filePaths(from pasteboard: NSPasteboard) -> [String] {
        // A permission-guide drag must never trigger an automatic cross-screen upload.
        if pasteboard.types?.contains(.init("com.ipcontrol.accessibility-drag")) == true { return [] }
        guard let urls = pasteboard.readObjects(
            forClasses: [NSURL.self],
            options: [.urlReadingFileURLsOnly: true]) as? [URL] else {
            return []
        }

        return urls
            .filter { $0.isFileURL }
            .map { $0.path }
            .filter { FileManager.default.fileExists(atPath: $0) }
    }

    private func send(_ event: EdgeDropEvent) {
        guard let data = try? JSONEncoder().encode(event) else { return }
        FileHandle.standardOutput.write(data)
        FileHandle.standardOutput.write(Data([0x0a]))
    }

    private func log(_ message: String) {
        let line = "\(Date()) edge \(message)\n"
        guard let data = line.data(using: .utf8) else { return }
        let url = URL(fileURLWithPath: "/private/tmp/ipcontrol-edge-drop-helper.log")
        if FileManager.default.fileExists(atPath: url.path),
           let handle = try? FileHandle(forWritingTo: url) {
            defer { try? handle.close() }
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
            return
        }
        try? data.write(to: url)
    }
}

final class EdgeDropManager {
    private var windows: [NSWindow] = []
    private let thickness: CGFloat = 8

    func start() {
        rebuildWindows()
        DistributedNotificationCenter.default().addObserver(
            self,
            selector: #selector(screenParametersChanged),
            name: NSNotification.Name("AppleInterfaceThemeChangedNotification"),
            object: nil)
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(screenParametersChanged),
            name: NSApplication.didChangeScreenParametersNotification,
            object: nil)
    }

    @objc private func screenParametersChanged() {
        rebuildWindows()
    }

    private func rebuildWindows() {
        for window in windows {
            window.close()
        }
        windows.removeAll()

        for screen in NSScreen.screens {
            let frame = screen.frame
            addWindow(frame: NSRect(x: frame.minX, y: frame.minY, width: thickness, height: frame.height), edgeName: "left")
            addWindow(frame: NSRect(x: frame.maxX - thickness, y: frame.minY, width: thickness, height: frame.height), edgeName: "right")
        }
    }

    private func addWindow(frame: NSRect, edgeName: String) {
        let window = NSWindow(
            contentRect: frame,
            styleMask: [.borderless],
            backing: .buffered,
            defer: false
        )
        window.level = .floating
        window.isOpaque = false
        window.backgroundColor = .clear
        window.hasShadow = false
        window.ignoresMouseEvents = false
        window.hidesOnDeactivate = false
        window.isReleasedWhenClosed = false
        window.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        window.contentView = EdgeDropView(frame: NSRect(origin: .zero, size: frame.size), edgeName: edgeName)
        window.orderFrontRegardless()
        windows.append(window)
    }
}

let app = NSApplication.shared
app.setActivationPolicy(.accessory)
app.finishLaunching()

let manager = EdgeDropManager()
manager.start()

// The Agent owns the writing end. EOF also covers crashes and forced quits.
DispatchQueue.global(qos: .utility).async {
    while readLine() != nil {}
    DispatchQueue.main.async { app.terminate(nil) }
}
app.run()
