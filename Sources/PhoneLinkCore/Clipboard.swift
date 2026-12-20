import Foundation

/// The clipboard part of scrcpy's control protocol (checked against v4.1).
public enum ClipboardProtocol {
    static let maxText = (1 << 18) - 14

    public static func setClipboard(_ text: String, sequence: UInt64 = 0) -> Data? {
        let raw = Data(text.utf8)
        guard raw.count <= maxText else { return nil }
        var d = Data([9])
        withUnsafeBytes(of: sequence.bigEndian) { d.append(contentsOf: $0) }
        d.append(0) // 0 = only set the clipboard, do not press paste
        withUnsafeBytes(of: UInt32(raw.count).bigEndian) { d.append(contentsOf: $0) }
        d.append(raw)
        return d
    }
}

/// One connection to a scrcpy server running with control only (no video or audio).
public final class ClipboardChannel {
    private var fd: Int32 = -1
    private let lock = NSLock()
    private let writes = DispatchQueue(label: "phonelink.clipboard.write")

    public init() {}

    /// adb accepts the connection before the phone side is listening, then drops it.
    /// The server's first byte is the proof that we really reached it.
    public func connect(port: UInt16, attempts: Int = 80, cancelled: () -> Bool = { false }) -> Bool {
        for _ in 0..<attempts {
            if cancelled() { return false }
            let s = socket(AF_INET, SOCK_STREAM, 0)
            var on: Int32 = 1
            setsockopt(s, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
            var a = sockaddr_in()
            a.sin_family = sa_family_t(AF_INET)
            a.sin_port = port.bigEndian
            a.sin_addr.s_addr = inet_addr("127.0.0.1")
            let r = withUnsafePointer(to: &a) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.connect(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
            var b: UInt8 = 1
            if r == 0, recv(s, &b, 1, 0) == 1, b == 0 {
                lock.withLock { fd = s }
                return true
            }
            Darwin.close(s)
            usleep(100_000)
        }
        return false
    }

    public func send(_ text: String) {
        guard let d = ClipboardProtocol.setClipboard(text) else { return }
        writes.async { [self] in
            let s = lock.withLock { fd }
            guard s >= 0 else { return }
            d.withUnsafeBytes { p in
                var off = 0
                while off < p.count {
                    let n = Darwin.send(s, p.baseAddress! + off, p.count - off, 0)
                    if n <= 0 { return }
                    off += n
                }
            }
        }
    }

    private func read(_ n: Int) -> Data? {
        let s = lock.withLock { fd }
        guard s >= 0 else { return nil }
        var d = Data(count: n)
        var off = 0
        while off < n {
            let got = d.withUnsafeMutableBytes { recv(s, $0.baseAddress! + off, n - off, 0) }
            if got <= 0 { return nil }
            off += got
        }
        return d
    }

    private func readInt(_ n: Int) -> Int? { read(n)?.reduce(0) { $0 << 8 | Int($1) } }

    /// Blocks until the connection ends.
    public func readLoop(_ onText: (String) -> Void) {
        while let type = readInt(1) {
            switch type {
            case 0:
                guard let n = readInt(4), n <= 1 << 18 else { return }
                guard n > 0 else { continue }
                guard let d = read(n) else { return }
                onText(String(decoding: d, as: UTF8.self))
            case 1: guard read(8) != nil else { return }
            case 2:
                guard readInt(2) != nil, let n = readInt(2) else { return }
                if n > 0, read(n) == nil { return }
            default: return
            }
        }
    }

    /// Unblocks readLoop.
    public func shutdown() { lock.withLock { if fd >= 0 { _ = Darwin.shutdown(fd, SHUT_RDWR) } } }
    public func close() { lock.withLock { if fd >= 0 { _ = Darwin.close(fd); fd = -1 } } }
}

/// Runs the server on the phone and keeps one clipboard session alive.
public final class ClipboardSession {
    public let serial: String
    private let channel = ClipboardChannel()
    private let lock = NSLock()
    private var stopped = false
    private var server: Process?
    private var port: String?

    public init(serial: String) { self.serial = serial }
    private var isStopped: Bool { lock.withLock { stopped } }

    public func start(onReady: @escaping () -> Void, onText: @escaping (String) -> Void,
                      onEnd: @escaping (String?) -> Void) {
        Thread.detachNewThread { [self] in
            let error = work(onReady, onText)
            cleanUp()
            onEnd(isStopped ? nil : error)
        }
    }

    private func adb(_ args: [String]) -> CommandResult { runSync(Tools.adb, ["-s", serial] + args) }

    private func work(_ onReady: () -> Void, _ onText: (String) -> Void) -> String {
        // The server refuses to run unless the client names its exact version.
        guard let version = Tools.scrcpyVersion() else { return "Could not read the scrcpy version" }
        let jar = "/data/local/tmp/phonelink-server.jar"
        let push = adb(["push", Tools.serverJar, jar])
        guard push.ok else { return push.text }
        let scid = String(format: "%08x", UInt32.random(in: 1...0x7fff_ffff))
        let fwd = adb(["forward", "tcp:0", "localabstract:scrcpy_\(scid)"])
        guard fwd.ok, let p = UInt16(fwd.text) else { return fwd.text }
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: Tools.adb)
        proc.arguments = ["-s", serial, "shell", "CLASSPATH=\(jar)", "app_process", "/",
                          "com.genymobile.scrcpy.Server", version, "scid=\(scid)",
                          "log_level=warn", "video=false", "audio=false", "control=true",
                          "tunnel_forward=true", "send_device_meta=false", "cleanup=false",
                          "power_on=false", "clipboard_autosync=true"]
        proc.standardInput = FileHandle.nullDevice
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = FileHandle.nullDevice
        lock.lock()
        port = String(p)
        if stopped { lock.unlock(); return "" }
        do { try proc.run(); server = proc } catch { lock.unlock(); return error.localizedDescription }
        lock.unlock()
        guard channel.connect(port: p, cancelled: { self.isStopped || !proc.isRunning }) else {
            return "The clipboard helper did not start on the phone"
        }
        if isStopped { return "" }
        onReady()
        channel.readLoop(onText)
        return "Clipboard connection lost"
    }

    public func send(_ text: String) { channel.send(text) }

    public func stop() {
        lock.withLock { stopped = true; server?.terminate() }
        channel.shutdown()
    }

    private func cleanUp() {
        channel.close()
        let (s, p) = lock.withLock { (server, port) }
        if let s, s.isRunning { s.terminate() }
        if let p { _ = adb(["forward", "--remove", "tcp:\(p)"]) }
    }
}
