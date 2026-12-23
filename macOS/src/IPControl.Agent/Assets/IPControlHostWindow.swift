import AppKit
import WebKit
import SwiftUI

// Offer the running .app, never the window helper or a hard-coded installation path.
struct AppDragSource: NSViewRepresentable {
    let url: URL

    final class DragView: NSView, NSDraggingSource {
        var url: URL?
        private var press: NSEvent?

        override var mouseDownCanMoveWindow: Bool { false }
        override func mouseDown(with event: NSEvent) { press = event }
        override func mouseUp(with event: NSEvent) { press = nil }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

        override func mouseDragged(with event: NSEvent) {
            guard let url, let press else { return }
            self.press = nil
            let pasteboardItem = NSPasteboardItem()
            pasteboardItem.setString(url.absoluteString, forType: .fileURL)
            pasteboardItem.setString("1", forType: .init("com.ipcontrol.accessibility-drag"))
            let item = NSDraggingItem(pasteboardWriter: pasteboardItem)
            let point = convert(press.locationInWindow, from: nil)
            item.setDraggingFrame(NSRect(x: point.x - 28, y: point.y - 28, width: 56, height: 56),
                                  contents: NSWorkspace.shared.icon(forFile: url.path))
            beginDraggingSession(with: [item], event: press, source: self)
        }

        func draggingSession(_ session: NSDraggingSession,
                             sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
            context == .outsideApplication ? [.copy, .link, .generic] : []
        }

        override func resetCursorRects() {
            addCursorRect(bounds, cursor: .openHand)
        }
    }

    func makeNSView(context: Context) -> DragView { DragView() }
    func updateNSView(_ view: DragView, context: Context) { view.url = url }
}

struct AccessibilityGuide: View {
    let appURL: URL
    let openSettings: () -> Void
    let dismiss: () -> Void

    var body: some View {
        VStack(spacing: 16) {
            VStack(spacing: 8) {
                Text("允许远程键鼠控制").font(.title2.bold())
                Text("开启「辅助功能」后，连接的设备可以在这台 Mac 上移动鼠标和输入文字。")
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
            }
            HStack(spacing: 12) {
                Image(nsImage: NSWorkspace.shared.icon(forFile: appURL.path))
                    .resizable().frame(width: 54, height: 54)
                VStack(alignment: .leading, spacing: 4) {
                    Text(appURL.lastPathComponent).font(.headline).lineLimit(1).truncationMode(.middle)
                    Text("拖入「辅助功能」列表").foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
                Image(systemName: "hand.draw").font(.title2).foregroundStyle(.secondary)
            }
            .padding(12)
            .background(Color.accentColor.opacity(0.07), in: RoundedRectangle(cornerRadius: 14))
            .overlay(RoundedRectangle(cornerRadius: 14).strokeBorder(Color.accentColor.opacity(0.5),
                     style: StrokeStyle(lineWidth: 1, dash: [5, 4])))
            .overlay(AppDragSource(url: appURL))
            .help(appURL.path)
            Text("请开启当前应用的开关。若已开启仍未生效，请移除旧条目，拖入上方应用，重新开启并退出重开 IPControl Agent。")
                .lineSpacing(3)
            Button("在访达中显示应用") {
                NSWorkspace.shared.activateFileViewerSelecting([appURL])
            }.buttonStyle(.link)
            Divider()
            HStack {
                Button("稍后", action: dismiss).keyboardShortcut(.cancelAction)
                Spacer()
                Button("打开辅助功能设置", action: openSettings)
                    .keyboardShortcut(.defaultAction)
                    .buttonStyle(.borderedProminent)
            }
            .controlSize(.large)
        }
        .padding(24)
        .frame(width: 378)
        .fixedSize(horizontal: false, vertical: true)
    }
}

final class AccessibilityPanel: NSPanel {
    init(appURL: URL) {
        super.init(contentRect: .zero, styleMask: [.titled, .closable, .fullSizeContentView],
                   backing: .buffered, defer: false)
        title = "辅助功能"
        titleVisibility = .hidden
        titlebarAppearsTransparent = true
        isReleasedWhenClosed = false
        isMovableByWindowBackground = true
        hidesOnDeactivate = false
        level = .floating
        let content = NSHostingView(rootView: AccessibilityGuide(appURL: appURL,
            openSettings: { [weak self] in self?.openSettings() },
            dismiss: { [weak self] in self?.close() }))
        contentView = content
        setContentSize(content.fittingSize)
        center()
    }

    private func openSettings() {
        // Leave the center of the screen free for the system permission list.
        if let area = screen?.visibleFrame {
            setFrameOrigin(NSPoint(x: area.minX + 12, y: area.midY - frame.height / 2))
        }
        let link = "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"
        let workspace = NSWorkspace.shared
        if let url = URL(string: link), !workspace.open(url),
           let settings = workspace.urlForApplication(withBundleIdentifier: "com.apple.systempreferences") {
            workspace.open(settings)
        }
    }
}

final class HostWindowDelegate: NSObject, NSWindowDelegate, NSToolbarDelegate, NSApplicationDelegate, WKScriptMessageHandler {
    let webView = WKWebView()
    private var guide: AccessibilityPanel?
    private let guideHandledKey = "IPControlAccessibilityGuideHandled"
    // v1.0.2 saved the panel frame but had no onboarding flag. Check before window setup.
    private let hadPanel = UserDefaults.standard.object(forKey: "NSWindow Frame IPControlPanel") != nil

    func userContentController(_ userContentController: WKUserContentController,
                               didReceive message: WKScriptMessage) {
        guard message.frameInfo.isMainFrame, let url = message.frameInfo.request.url,
              url.scheme == "http", url.host == "127.0.0.1", url.port == URL(string: urlString)?.port,
              let action = message.body as? String else { return }
        let defaults = UserDefaults.standard
        switch action {
        case "initial":
            guard !defaults.bool(forKey: guideHandledKey) else { return }
            defaults.set(true, forKey: guideHandledKey)
            guard !hadPanel else { return }
        case "show": // Explicit sidebar request, even after dismissal.
            defaults.set(true, forKey: guideHandledKey)
        case "granted":
            defaults.set(true, forKey: guideHandledKey)
            guide?.close()
            return
        default:
            return
        }
        if guide == nil { guide = AccessibilityPanel(appURL: appURL) }
        guide?.makeKeyAndOrderFront(nil)
    }

    private let controls = [
        ("scanHost", "扫描网络", "antenna.radiowaves.left.and.right"),
        ("addDevice", "添加设备", "plus"),
        ("openSettings", "设置", "gearshape")
    ]

    func toolbarDefaultItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] {
        [.flexibleSpace] + controls.map { NSToolbarItem.Identifier($0.0) }
    }

    func toolbarAllowedItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] {
        toolbarDefaultItemIdentifiers(toolbar)
    }

    func toolbar(_ toolbar: NSToolbar, itemForItemIdentifier id: NSToolbarItem.Identifier,
                 willBeInsertedIntoToolbar flag: Bool) -> NSToolbarItem? {
        guard let (_, title, symbol) = controls.first(where: { $0.0 == id.rawValue }) else { return nil }
        let item = NSToolbarItem(itemIdentifier: id)
        item.label = title
        item.toolTip = title
        item.image = NSImage(systemSymbolName: symbol, accessibilityDescription: title)
        item.target = self
        item.action = #selector(performAction(_:))
        return item
    }

    @objc func performAction(_ sender: NSToolbarItem) {
        webView.evaluateJavaScript("document.getElementById('\(sender.itemIdentifier.rawValue)').click()")
    }

    @objc func settings() {
        webView.evaluateJavaScript("document.getElementById('openSettings').click()")
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        guide?.close()
        sender.orderOut(nil)
        return false
    }

    @objc func show() {
        webView.window?.makeKeyAndOrderFront(nil)
        if #available(macOS 14, *) {
            NSApp.activate()
        } else {
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        show()
        return true
    }
}

let app = NSApplication.shared
app.setActivationPolicy(.regular)
let delegate = HostWindowDelegate()
app.delegate = delegate
let window = NSWindow(
    contentRect: NSRect(x: 0, y: 0, width: 1040, height: 690),
    styleMask: [.titled, .closable, .miniaturizable, .resizable],
    backing: .buffered, defer: false
)
window.title = "IPControl"
window.contentMinSize = NSSize(width: 640, height: 460)
window.isReleasedWhenClosed = false
window.delegate = delegate
let toolbar = NSToolbar(identifier: "IPControl")
toolbar.delegate = delegate
toolbar.displayMode = .iconOnly
window.toolbarStyle = .unified
window.toolbar = toolbar
window.center()
window.setFrameAutosaveName("IPControlPanel")

let appURL = URL(fileURLWithPath: CommandLine.arguments[0]).resolvingSymlinksInPath()
    .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
let webView = delegate.webView
if appURL.pathExtension.lowercased() == "app" {
    webView.configuration.userContentController.add(delegate, name: "accessibilityGuide")
}
webView.configuration.userContentController.addUserScript(WKUserScript(
    source: "document.documentElement.classList.add('native')",
    injectionTime: .atDocumentStart, forMainFrameOnly: true))
window.contentView = webView
let urlString = CommandLine.arguments.dropFirst().first ?? "http://127.0.0.1:47478/"
if let url = URL(string: urlString) {
    webView.load(URLRequest(url: url))
}

let menu = NSMenu()
let appMenu = NSMenu()
menu.addItem(withTitle: "", action: nil, keyEquivalent: "").submenu = appMenu
appMenu.addItem(withTitle: "设置…", action: #selector(HostWindowDelegate.settings), keyEquivalent: ",").target = delegate
appMenu.addItem(.separator())
appMenu.addItem(withTitle: "退出 IPControl", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
let edit = NSMenu(title: "编辑")
menu.addItem(withTitle: "", action: nil, keyEquivalent: "").submenu = edit
edit.addItem(withTitle: "撤销", action: Selector(("undo:")), keyEquivalent: "z")
edit.addItem(.separator())
edit.addItem(withTitle: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
edit.addItem(withTitle: "复制", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
edit.addItem(withTitle: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
edit.addItem(withTitle: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
let windows = NSMenu(title: "窗口")
menu.addItem(withTitle: "", action: nil, keyEquivalent: "").submenu = windows
windows.addItem(withTitle: "显示 IPControl", action: #selector(HostWindowDelegate.show), keyEquivalent: "").target = delegate
windows.addItem(withTitle: "最小化", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
windows.addItem(withTitle: "关闭", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
app.mainMenu = menu
delegate.show()

DispatchQueue.global(qos: .utility).async {
    while let line = readLine() {
        if line == "show" {
            DispatchQueue.main.async { delegate.show() }
        } else if line == "quit" {
            break
        }
    }
    DispatchQueue.main.async { app.terminate(nil) }
}
app.run()
