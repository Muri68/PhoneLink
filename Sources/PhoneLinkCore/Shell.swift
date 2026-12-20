import Foundation

public struct CommandResult {
    public let status: Int32
    public let data: Data
    public var ok: Bool { status == 0 }
    public var text: String {
        String(decoding: data, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

public enum Tools {
    static func locate(_ name: String) -> String {
        ["/opt/homebrew/bin/", "/usr/local/bin/"].map { $0 + name }
            .first { FileManager.default.isExecutableFile(atPath: $0) } ?? "/opt/homebrew/bin/" + name
    }
    public static let adb = locate("adb")
    public static let scrcpy = locate("scrcpy")
    public static var serverJar: String {
        URL(fileURLWithPath: scrcpy).deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("share/scrcpy/scrcpy-server").path
    }
    static func scrcpyVersion() -> String? {
        let words = runSync(scrcpy, ["--version"]).text.split(separator: " ")
        return words.count > 1 && words[0] == "scrcpy" ? String(words[1]) : nil
    }
    public static var installed: Bool {
        [adb, scrcpy].allSatisfy { FileManager.default.isExecutableFile(atPath: $0) }
    }
}

/// Runs a program directly (no local shell). Blocks, so never call it on the main thread.
public func runSync(_ exe: String, _ args: [String], timeout: TimeInterval = 20,
                    mergeErrors: Bool = true) -> CommandResult {
    let p = Process()
    p.executableURL = URL(fileURLWithPath: exe)
    p.arguments = args
    let out = Pipe()
    p.standardOutput = out
    p.standardError = mergeErrors ? out : FileHandle.nullDevice
    p.standardInput = FileHandle.nullDevice
    do { try p.run() } catch {
        return CommandResult(status: -1, data: Data(error.localizedDescription.utf8))
    }
    let killer = DispatchWorkItem { if p.isRunning { p.terminate() } }
    DispatchQueue.global().asyncAfter(deadline: .now() + timeout, execute: killer)
    let data = out.fileHandleForReading.readDataToEndOfFile()
    p.waitUntilExit()
    killer.cancel()
    return CommandResult(status: p.terminationStatus, data: data)
}

public func run(_ exe: String, _ args: [String], timeout: TimeInterval = 20,
                mergeErrors: Bool = true) async -> CommandResult {
    await withCheckedContinuation { c in
        DispatchQueue.global(qos: .userInitiated).async {
            c.resume(returning: runSync(exe, args, timeout: timeout, mergeErrors: mergeErrors))
        }
    }
}

/// `adb shell` hands its arguments to a shell on the phone, so paths must be quoted.
public func shellQuote(_ s: String) -> String {
    "'" + s.replacingOccurrences(of: "'", with: "'\\''") + "'"
}

/// "a.jpg" -> "a (2).jpg" until `exists` says the name is free.
public func freeName(_ name: String, exists: (String) -> Bool) -> String {
    guard exists(name) else { return name }
    let ns = name as NSString
    let ext = ns.pathExtension.isEmpty ? "" : "." + ns.pathExtension
    var n = 2
    while exists("\(ns.deletingPathExtension) (\(n))\(ext)") { n += 1 }
    return "\(ns.deletingPathExtension) (\(n))\(ext)"
}

/// Finds one phone's current address in `adb mdns services`, where it is listed as
/// "adb-<serial>-<random>  _adb._tcp  <ip>:<port>". Other phones are ignored.
public func wirelessAddress(of serial: String, in output: String) -> String? {
    guard !serial.isEmpty else { return nil }
    for line in output.split(whereSeparator: \.isNewline) {
        let f = line.split(whereSeparator: \.isWhitespace).map(String.init)
        guard f.count >= 3, f[1].hasPrefix("_adb._tcp") else { continue }
        if f[0] == "adb-\(serial)" || f[0].hasPrefix("adb-\(serial)-") { return f[2] }
    }
    return nil
}

public struct Device: Identifiable, Hashable {
    public let serial: String
    public let state: String
    public let model: String
    public var id: String { serial }
    public var isWireless: Bool { serial.contains(":") || serial.contains("._tcp") }
    public var ready: Bool { state == "device" }

    public static func parse(_ output: String) -> [Device] {
        output.split(whereSeparator: \.isNewline).compactMap { line in
            let f = line.split(whereSeparator: \.isWhitespace).map(String.init)
            guard f.count >= 2, ["device", "unauthorized", "offline"].contains(f[1]) else { return nil }
            let model = f.first { $0.hasPrefix("model:") }?.dropFirst(6)
                .replacingOccurrences(of: "_", with: " ")
            return Device(serial: f[0], state: f[1], model: model ?? "Phone")
        }
    }

    /// Drops dead entries while something works: adb keeps a phone's old Wi-Fi address as "offline"
    /// after it changes, which would list the same phone twice.
    public static func usable(_ all: [Device]) -> [Device] {
        all.contains(where: \.ready) ? all.filter { $0.state != "offline" } : all
    }
}
