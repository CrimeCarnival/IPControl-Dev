import AppKit
import Foundation

struct OverlayCommand: Decodable {
    let kind: String
    let transferId: String
    let x: Double
    let y: Double
    let title: String
    let message: String
}

struct HelperEvent: Encodable {
    let kind: String
    let transferId: String
}

final class ActionButton: NSButton {
    var onClick: (() -> Void)?

    override func mouseDown(with event: NSEvent) {
        onClick?()
    }
}

final class BufferCardView: NSView, NSDraggingSource {
    private var filePaths: [String] = []
    var onDragCompleted: (([String]) -> Void)?

    func clearFilePaths() {
        filePaths = []
        onDragCompleted = nil
        toolTip = nil
    }

    func setFilePaths(_ paths: [String]) {
        filePaths = paths.filter { path in
            FileManager.default.fileExists(atPath: path)
        }
        toolTip = filePaths.isEmpty ? nil : "Drag to Finder or Desktop"
    }

    override func mouseDown(with event: NSEvent) {
        guard !filePaths.isEmpty else {
            super.mouseDown(with: event)
            return
        }

        var draggingItems: [NSDraggingItem] = []
        for (index, path) in filePaths.prefix(64).enumerated() {
            let url = NSURL(fileURLWithPath: path)
            let item = NSDraggingItem(pasteboardWriter: url)
            let icon = NSWorkspace.shared.icon(forFile: path)
            icon.size = NSSize(width: 48, height: 48)
            let offset = CGFloat(index) * 4
            item.setDraggingFrame(
                NSRect(x: 12 + offset, y: bounds.height - 58 - offset, width: 48, height: 48),
                contents: icon
            )
            draggingItems.append(item)
        }

        beginDraggingSession(with: draggingItems, event: event, source: self)
    }

    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
        return .copy
    }

    func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) {
        guard operation != [], !filePaths.isEmpty else { return }
        onDragCompleted?(filePaths)
    }
}

final class OverlayState {
    let window: NSWindow
    let label: NSTextField
    let hint: NSTextField
    let strip: NSView
    let card: BufferCardView
    let cancelButton: ActionButton
    let progressBar: NSView

    init(window: NSWindow, label: NSTextField, hint: NSTextField, strip: NSView, card: BufferCardView, cancelButton: ActionButton, progressBar: NSView) {
        self.window = window
        self.label = label
        self.hint = hint
        self.strip = strip
        self.card = card
        self.cancelButton = cancelButton
        self.progressBar = progressBar
    }
}

final class OverlayManager {
    private var overlays: [String: OverlayState] = [:]
    private var generations: [String: Int] = [:]
    private let panelSize = NSSize(width: 360, height: 180)
    private let cardSize = NSSize(width: 280, height: 76)
    private let stripWidth: CGFloat = 14

    func handle(_ command: OverlayCommand) {
        switch command.kind {
        case "start":
            start(command)
        case "move":
            move(command)
        case "drop":
            drop(command)
        case "progress":
            progress(command)
        case "complete":
            complete(command)
        case "buffer":
            buffer(command)
        case "remove":
            close(command.transferId)
        case "cancel":
            cancel(command.transferId)
        default:
            break
        }
    }

    private func start(_ command: OverlayCommand) {
        touch(command.transferId)
        if let state = overlays[command.transferId] {
            resetForReceiving(state, title: command.title)
            if !command.title.isEmpty {
                state.label.stringValue = command.title
            }
            move(command)
            state.window.orderFrontRegardless()
            return
        }

        let window = NSWindow(
            contentRect: NSRect(origin: .zero, size: panelSize),
            styleMask: [.borderless],
            backing: .buffered,
            defer: false
        )
        window.level = .screenSaver
        window.isOpaque = false
        window.backgroundColor = .clear
        window.alphaValue = 1.0
        window.ignoresMouseEvents = true
        window.hasShadow = true
        window.hidesOnDeactivate = false
        window.isReleasedWhenClosed = false
        window.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]

        let content = NSView(frame: NSRect(origin: .zero, size: panelSize))
        content.wantsLayer = true

        let strip = NSView(frame: NSRect(x: 0, y: 10, width: stripWidth, height: panelSize.height - 20))
        strip.wantsLayer = true
        strip.layer?.cornerRadius = stripWidth / 2
        strip.layer?.backgroundColor = NSColor(calibratedRed: 0.34, green: 0.86, blue: 1.0, alpha: 0.9).cgColor
        strip.layer?.shadowColor = NSColor(calibratedRed: 0.34, green: 0.86, blue: 1.0, alpha: 1.0).cgColor
        strip.layer?.shadowOpacity = 0.85
        strip.layer?.shadowRadius = 16
        strip.layer?.shadowOffset = .zero
        content.addSubview(strip)

        let card = BufferCardView(frame: NSRect(x: 28, y: 52, width: cardSize.width, height: cardSize.height))
        card.wantsLayer = true
        card.layer?.cornerRadius = 14
        card.layer?.backgroundColor = NSColor(calibratedWhite: 0.08, alpha: 0.9).cgColor
        card.layer?.borderColor = NSColor(calibratedRed: 0.34, green: 0.86, blue: 1.0, alpha: 0.34).cgColor
        card.layer?.borderWidth = 1
        card.layer?.shadowColor = NSColor.black.cgColor
        card.layer?.shadowOpacity = 0.38
        card.layer?.shadowRadius = 18
        card.layer?.shadowOffset = NSSize(width: 0, height: -2)

        let pulse = NSView(frame: NSRect(x: 3, y: 34, width: 42, height: 42))
        pulse.wantsLayer = true
        pulse.layer?.cornerRadius = 21
        pulse.layer?.backgroundColor = NSColor(calibratedRed: 0.34, green: 0.86, blue: 1.0, alpha: 0.18).cgColor
        content.addSubview(pulse)

        let contentCard = card
        content.wantsLayer = true

        let image = NSImage(systemSymbolName: "doc.on.doc.fill", accessibilityDescription: "Files") ?? NSImage()
        let imageView = NSImageView(image: image)
        imageView.frame = NSRect(x: 18, y: 18, width: 40, height: 40)
        imageView.contentTintColor = NSColor(calibratedRed: 0.45, green: 0.88, blue: 1.0, alpha: 1.0)
        contentCard.addSubview(imageView)

        let label = NSTextField(frame: NSRect(x: 70, y: 30, width: 190, height: 24))
        label.stringValue = command.title
        label.isBezeled = false
        label.drawsBackground = false
        label.isEditable = false
        label.isSelectable = false
        label.textColor = .white
        label.font = NSFont.systemFont(ofSize: 14, weight: .semibold)
        label.lineBreakMode = .byTruncatingMiddle
        contentCard.addSubview(label)

        let hint = NSTextField(frame: NSRect(x: 70, y: 12, width: 190, height: 18))
        hint.stringValue = "Receiving from Windows"
        hint.isBezeled = false
        hint.drawsBackground = false
        hint.isEditable = false
        hint.isSelectable = false
        hint.textColor = NSColor(calibratedWhite: 1.0, alpha: 0.62)
        hint.font = NSFont.systemFont(ofSize: 11, weight: .medium)
        hint.lineBreakMode = .byTruncatingTail
        contentCard.addSubview(hint)

        let progressTrack = NSView(frame: NSRect(x: 70, y: 6, width: 178, height: 3))
        progressTrack.wantsLayer = true
        progressTrack.layer?.cornerRadius = 1.5
        progressTrack.layer?.backgroundColor = NSColor(calibratedWhite: 1.0, alpha: 0.18).cgColor
        contentCard.addSubview(progressTrack)

        let progressBar = NSView(frame: NSRect(x: 0, y: 0, width: 0, height: 3))
        progressBar.wantsLayer = true
        progressBar.layer?.cornerRadius = 1.5
        progressBar.layer?.backgroundColor = NSColor(calibratedRed: 0.34, green: 0.86, blue: 1.0, alpha: 0.95).cgColor
        progressTrack.addSubview(progressBar)

        let cancelButton = ActionButton(frame: NSRect(x: cardSize.width - 28, y: cardSize.height - 28, width: 20, height: 20))
        cancelButton.title = "×"
        cancelButton.isBordered = false
        cancelButton.font = NSFont.systemFont(ofSize: 16, weight: .bold)
        cancelButton.contentTintColor = NSColor(calibratedWhite: 1.0, alpha: 0.75)
        cancelButton.onClick = { [weak self] in
            self?.sendEvent(HelperEvent(kind: "cancelRequest", transferId: command.transferId))
            self?.close(command.transferId)
        }
        contentCard.addSubview(cancelButton)

        content.addSubview(contentCard)

        window.contentView = content
        let state = OverlayState(window: window, label: label, hint: hint, strip: strip, card: contentCard, cancelButton: cancelButton, progressBar: progressBar)
        overlays[command.transferId] = state
        move(command)
        window.setIsVisible(true)
        window.makeKeyAndOrderFront(nil)
        window.orderFrontRegardless()
        log("start \(command.transferId) at \(command.x),\(command.y)")
    }

    private func resetForReceiving(_ state: OverlayState, title: String) {
        state.card.clearFilePaths()
        state.label.stringValue = title.isEmpty ? "Receiving from Windows" : title
        state.hint.stringValue = "Receiving from Windows"
        state.window.ignoresMouseEvents = true
        state.window.level = .screenSaver
        state.progressBar.frame.size.width = 0
        state.cancelButton.isHidden = false
    }

    private func move(_ command: OverlayCommand) {
        touch(command.transferId)
        guard let state = overlays[command.transferId] else { return }
        let screen = NSScreen.main?.frame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
        let nearest = nearestEdge(command, screen: screen)
        let frame: NSRect
        switch nearest {
        case .left:
            frame = NSRect(
                x: screen.minX,
                y: clamp(screen.maxY - command.y - panelSize.height / 2, screen.minY + 8, screen.maxY - panelSize.height - 8),
                width: panelSize.width,
                height: panelSize.height)
            state.strip.frame = NSRect(x: 0, y: 10, width: stripWidth, height: panelSize.height - 20)
            state.card.frame.origin = NSPoint(x: 28, y: 52)
        case .right:
            frame = NSRect(
                x: screen.maxX - panelSize.width,
                y: clamp(screen.maxY - command.y - panelSize.height / 2, screen.minY + 8, screen.maxY - panelSize.height - 8),
                width: panelSize.width,
                height: panelSize.height)
            state.strip.frame = NSRect(x: panelSize.width - stripWidth, y: 10, width: stripWidth, height: panelSize.height - 20)
            state.card.frame.origin = NSPoint(x: panelSize.width - cardSize.width - 28, y: 52)
        case .top:
            frame = NSRect(
                x: clamp(command.x - panelSize.width / 2, screen.minX + 8, screen.maxX - panelSize.width - 8),
                y: screen.maxY - panelSize.height,
                width: panelSize.width,
                height: panelSize.height)
            state.strip.frame = NSRect(x: 18, y: panelSize.height - stripWidth, width: panelSize.width - 36, height: stripWidth)
            state.card.frame.origin = NSPoint(x: 40, y: panelSize.height - cardSize.height - 28)
        case .bottom:
            frame = NSRect(
                x: clamp(command.x - panelSize.width / 2, screen.minX + 8, screen.maxX - panelSize.width - 8),
                y: screen.minY,
                width: panelSize.width,
                height: panelSize.height)
            state.strip.frame = NSRect(x: 18, y: 0, width: panelSize.width - 36, height: stripWidth)
            state.card.frame.origin = NSPoint(x: 40, y: 28)
        }
        state.window.setFrame(frame, display: true, animate: false)
        state.window.setIsVisible(true)
        state.window.orderFrontRegardless()
    }

    private func drop(_ command: OverlayCommand) {
        touch(command.transferId)
        guard let state = overlays[command.transferId] else { return }
        state.label.stringValue = command.title.isEmpty ? "Mac device buffer" : command.title
        state.hint.stringValue = "Receiving files..."
        state.window.ignoresMouseEvents = false
        move(command)
    }

    private func progress(_ command: OverlayCommand) {
        touch(command.transferId)
        if overlays[command.transferId] == nil {
            start(command)
        }
        guard let state = overlays[command.transferId] else { return }
        if !command.title.isEmpty {
            state.hint.stringValue = command.title
        }
        let parts = command.message.split(separator: "/", maxSplits: 1).compactMap { Double($0) }
        if parts.count == 2, parts[1] > 0 {
            let ratio = min(max(parts[0] / parts[1], 0), 1)
            state.progressBar.frame.size.width = CGFloat(178.0 * ratio)
        }
        move(command)
    }

    private func complete(_ command: OverlayCommand) {
        touch(command.transferId)
        guard let state = overlays[command.transferId] else { return }
        state.label.stringValue = command.title.isEmpty ? "Complete" : command.title
        state.hint.stringValue = "Complete"
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.4) {
            self.close(command.transferId)
        }
    }

    private func buffer(_ command: OverlayCommand) {
        touch(command.transferId)
        if overlays[command.transferId] == nil {
            start(command)
        }
        guard let state = overlays[command.transferId] else { return }
        let paths = command.message
            .split(separator: "\n", omittingEmptySubsequences: true)
            .map { String($0) }
        state.card.setFilePaths(paths)
        state.cancelButton.isHidden = true
        state.progressBar.frame.size.width = 178
        state.card.onDragCompleted = { [weak self] draggedPaths in
            self?.log("consumed \(command.transferId)")
            self?.sendEvent(HelperEvent(kind: "consumed", transferId: command.transferId))
            self?.close(command.transferId)
            self?.deleteCacheItems(draggedPaths)
        }
        state.label.stringValue = command.title.isEmpty ? "Drag to place files" : command.title
        state.hint.stringValue = "Drag this card to Finder or Desktop"
        state.window.ignoresMouseEvents = false
        state.window.level = .floating
        state.window.orderFrontRegardless()
    }

    private func cancel(_ transferId: String) {
        let generation = touch(transferId)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.35) {
            guard self.generations[transferId] == generation else { return }
            self.close(transferId)
        }
    }

    private func close(_ transferId: String) {
        guard let state = overlays.removeValue(forKey: transferId) else { return }
        generations.removeValue(forKey: transferId)
        state.window.close()
    }

    @discardableResult
    private func touch(_ transferId: String) -> Int {
        let next = (generations[transferId] ?? 0) + 1
        generations[transferId] = next
        return next
    }

    private enum Edge {
        case left
        case right
        case top
        case bottom
    }

    private func nearestEdge(_ command: OverlayCommand, screen: NSRect) -> Edge {
        let left = abs(command.x - screen.minX)
        let right = abs(screen.maxX - command.x)
        let top = abs(command.y - screen.minY)
        let bottom = abs(screen.maxY - command.y)
        let value = min(left, right, top, bottom)
        if value == left { return .left }
        if value == right { return .right }
        if value == top { return .top }
        return .bottom
    }

    private func clamp(_ value: CGFloat, _ minValue: CGFloat, _ maxValue: CGFloat) -> CGFloat {
        return min(max(value, minValue), maxValue)
    }

    private func log(_ message: String) {
        let line = "\(Date()) \(message)\n"
        guard let data = line.data(using: .utf8) else { return }
        let url = URL(fileURLWithPath: "/private/tmp/ipcontrol-overlay-helper.log")
        if FileManager.default.fileExists(atPath: url.path),
           let handle = try? FileHandle(forWritingTo: url) {
            defer { try? handle.close() }
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
            return
        }
        try? data.write(to: url)
    }

    private func sendEvent(_ event: HelperEvent) {
        guard let data = try? JSONEncoder().encode(event) else { return }
        FileHandle.standardOutput.write(data)
        FileHandle.standardOutput.write(Data([0x0a]))
    }

    private func deleteCacheItems(_ paths: [String]) {
        DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 5.0) {
            for path in paths {
                try? FileManager.default.removeItem(atPath: path)
            }
        }
    }
}

let app = NSApplication.shared
app.setActivationPolicy(.accessory)
app.finishLaunching()
let manager = OverlayManager()

DispatchQueue.global(qos: .userInteractive).async {
    let decoder = JSONDecoder()
    while let line = readLine() {
        guard let data = line.data(using: .utf8),
              let command = try? decoder.decode(OverlayCommand.self, from: data) else {
            continue
        }
        DispatchQueue.main.async {
            manager.handle(command)
        }
    }
    DispatchQueue.main.async {
        app.terminate(nil)
    }
}

app.run()
