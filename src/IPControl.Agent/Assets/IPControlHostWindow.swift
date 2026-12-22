import AppKit
import WebKit

final class HostWindowDelegate: NSObject, NSWindowDelegate, NSToolbarDelegate, NSApplicationDelegate {
    let webView = WKWebView()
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

let webView = delegate.webView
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
