import AppKit
import Foundation

struct StatusSnapshot: Decodable {
    let Port: Int?
    let IsAuthenticated: Bool?
    let IsConnected: Bool?
    let RemoteEndpoint: String?
    let PacketCount: Int?
    let FileTransferMessage: String?
    let ClipboardMessage: String?
    let HostMessage: String?
    let LastError: String?
    let AccessibilityTrusted: Bool?
}

struct StatusEvent: Encodable {
    let kind: String
    let paths: [String]?
}

final class StatusBarController: NSObject, NSMenuDelegate {
    private let statusUrl: URL
    private let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    private let menu = NSMenu()
    private let portItem = NSMenuItem(title: "端口：--", action: nil, keyEquivalent: "")
    private let connectionItem = NSMenuItem(title: "接入：--", action: nil, keyEquivalent: "")
    private let remoteItem = NSMenuItem(title: "远端：--", action: nil, keyEquivalent: "")
    private let hostItem = NSMenuItem(title: "设备：--", action: nil, keyEquivalent: "")
    private let fileItem = NSMenuItem(title: "文件：--", action: nil, keyEquivalent: "")
    private let clipboardItem = NSMenuItem(title: "剪贴板：--", action: nil, keyEquivalent: "")
    private let errorItem = NSMenuItem(title: "错误：无", action: nil, keyEquivalent: "")

    init(statusUrl: URL) {
        self.statusUrl = statusUrl
        super.init()
        buildMenu()
        refresh()
    }

    func menuWillOpen(_ menu: NSMenu) {
        refresh()
    }

    private func buildMenu() {
        if let button = item.button {
            if let image = NSImage(systemSymbolName: "cursorarrow.motionlines", accessibilityDescription: "IPControl") {
                image.isTemplate = true
                button.image = image
            } else {
                button.title = "IPC"
            }
            button.toolTip = "IPControl"
        }

        menu.delegate = self
        menu.addItem(NSMenuItem(title: "显示 IPControl", action: #selector(openWindow), keyEquivalent: ""))
        menu.addItem(.separator())
        [connectionItem, remoteItem, portItem, hostItem, fileItem, clipboardItem, errorItem].forEach {
            $0.isEnabled = false
            menu.addItem($0)
        }
        menu.addItem(NSMenuItem.separator())
        menu.addItem(NSMenuItem(title: "发送文件或文件夹…", action: #selector(uploadFiles), keyEquivalent: ""))
        menu.addItem(NSMenuItem(title: "取消所有文件传输", action: #selector(cancelTransfers), keyEquivalent: ""))
        menu.addItem(NSMenuItem.separator())
        menu.addItem(NSMenuItem(title: "退出 IPControl", action: #selector(quit), keyEquivalent: "q"))
        menu.items.forEach { $0.target = self }
        item.menu = menu
    }

    private func refresh() {
        URLSession.shared.dataTask(with: statusUrl) { [weak self] data, _, _ in
            guard let self, let data,
                  let snapshot = try? JSONDecoder().decode(StatusSnapshot.self, from: data) else {
                return
            }
            DispatchQueue.main.async {
                let connection = snapshot.IsAuthenticated == true ? "已认证" : (snapshot.IsConnected == true ? "配对中" : "等待")
                self.portItem.title = "端口：\(snapshot.Port ?? 0)"
                self.connectionItem.title = "接入：\(connection)"
                self.remoteItem.title = "远端：\(snapshot.RemoteEndpoint?.isEmpty == false ? snapshot.RemoteEndpoint! : "未连接")"
                self.hostItem.title = "设备：\(snapshot.HostMessage ?? "空闲")"
                self.fileItem.title = "文件：\(snapshot.FileTransferMessage ?? "空闲")"
                self.clipboardItem.title = "剪贴板：\(snapshot.ClipboardMessage ?? "空闲")"
                self.errorItem.isHidden = snapshot.LastError?.isEmpty != false
                self.errorItem.title = "错误：\(snapshot.LastError?.isEmpty == false ? snapshot.LastError! : "无")"
            }
        }.resume()
    }

    @objc private func openWindow() {
        emit("openWindow")
    }

    @objc private func uploadFiles() {
        let panel = NSOpenPanel()
        panel.title = "选择要发送的文件或文件夹"
        panel.prompt = "发送"
        panel.canChooseFiles = true
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = true
        panel.begin { [weak self] response in
            guard response == .OK else { return }
            self?.emit("uploadFiles", paths: panel.urls.map { $0.path })
        }
    }

    @objc private func cancelTransfers() {
        emit("cancelTransfers")
    }

    @objc private func quit() {
        emit("quit")
    }

    private func emit(_ kind: String, paths: [String]? = nil) {
        guard let data = try? JSONEncoder().encode(StatusEvent(kind: kind, paths: paths)) else { return }
        FileHandle.standardOutput.write(data)
        FileHandle.standardOutput.write(Data([0x0a]))
    }
}

let app = NSApplication.shared
app.setActivationPolicy(.accessory)
app.finishLaunching()

let urlString = CommandLine.arguments.dropFirst().first ?? "http://127.0.0.1:47478/status.json"
let controller = StatusBarController(statusUrl: URL(string: urlString)!)
_ = controller
// The Agent owns the writing end. EOF also covers crashes and forced quits.
DispatchQueue.global(qos: .utility).async {
    while readLine() != nil {}
    DispatchQueue.main.async { app.terminate(nil) }
}
app.run()
