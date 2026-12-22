import AppKit
import Foundation

let args = CommandLine.arguments
guard args.count >= 2 else {
    exit(2)
}

let pasteboard = NSPasteboard.general
let filenamesType = NSPasteboard.PasteboardType("NSFilenamesPboardType")

struct TextInfo: Encodable {
    let textBase64: String
    let changeCount: Int
    let types: [String]
}

switch args[1] {
case "write-text-base64":
    guard args.count >= 3,
          let data = Data(base64Encoded: args[2]),
          let text = String(data: data, encoding: .utf8) else {
        exit(2)
    }
    pasteboard.clearContents()
    guard pasteboard.setString(text, forType: .string) else {
        fputs("failed\n", stderr)
        exit(1)
    }
    print("ok")

case "read-text-info":
    let text = pasteboard.string(forType: .string) ?? ""
    let data = text.data(using: .utf8) ?? Data()
    let info = TextInfo(
        textBase64: data.base64EncodedString(),
        changeCount: pasteboard.changeCount,
        types: pasteboard.types?.map { $0.rawValue } ?? [])
    let encoded = try JSONEncoder().encode(info)
    FileHandle.standardOutput.write(encoded)
    FileHandle.standardOutput.write(Data([0x0a]))

case "read-files":
    if let paths = pasteboard.propertyList(forType: filenamesType) as? [String] {
        for path in paths where FileManager.default.fileExists(atPath: path) {
            print(path)
        }
        exit(0)
    }

    if let fileUrl = pasteboard.string(forType: .fileURL),
       let url = URL(string: fileUrl),
       url.isFileURL,
       FileManager.default.fileExists(atPath: url.path) {
        print(url.path)
        exit(0)
    }

    let classes: [AnyClass] = [NSURL.self]
    let options: [NSPasteboard.ReadingOptionKey: Any] = [
        .urlReadingFileURLsOnly: true
    ]
    guard let urls = pasteboard.readObjects(forClasses: classes, options: options) as? [URL] else {
        exit(0)
    }
    for url in urls where url.isFileURL {
        print(url.path)
    }

case "write-files":
    let paths = Array(args.dropFirst(2))
    let existingPaths = paths.filter { FileManager.default.fileExists(atPath: $0) }
    let urls = existingPaths.map { NSURL(fileURLWithPath: $0) }
    pasteboard.clearContents()
    if !existingPaths.isEmpty {
        pasteboard.declareTypes([filenamesType, .fileURL], owner: nil)
        pasteboard.setPropertyList(existingPaths, forType: filenamesType)
        pasteboard.setString(URL(fileURLWithPath: existingPaths[0]).absoluteString, forType: .fileURL)
        pasteboard.writeObjects(urls)
    }

default:
    exit(2)
}
