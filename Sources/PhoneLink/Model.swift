import AppKit
import PhoneLinkCore

struct PhoneFile: Identifiable, Hashable {
    let name: String
    let isFolder: Bool
    var id: String { name }
}

@MainActor
final class Model: ObservableObject {
    static let shared = Model()
    static let inbox = "/sdcard/Download/PhoneLink"

    @Published var devices: [Device] = []
    @Published var selected: String?
    @Published var status = "Looking for your phone…"
    @Published var busy = false
    @Published var mirroring = false
    @Published var clipboardLive = false
    @Published var folder = "/sdcard/Download"
    @Published var files: [PhoneFile] = []

    @Published private(set) var recording = false
    @Published private(set) var battery: Battery?
    /// Phone apps open in their own Mac window, by package.
    @Published private(set) var appWindows: [String: Process] = [:]
    @Published private(set) var recentApps = setting("recentApps", [String]()) { didSet { save("recentApps", recentApps) } }
    @Published private(set) var loadingApps = false
    @Published var choosingApp = false
    @Published private(set) var alertsState = "Waiting"

    @Published var alertsOn = setting("alertsOn", true) { didSet { save("alertsOn", alertsOn); tracker = NotificationTracker(); updateAlerts() } }
    @Published var clipboardOn = setting("clipboardOn", true) { didSet { save("clipboardOn", clipboardOn); updateClipboard() } }
    @Published var screenOff = setting("screenOff", false) { didSet { save("screenOff", screenOff) } }
    @Published var onTop = setting("onTop", false) { didSet { save("onTop", onTop) } }
    @Published var sound = setting("sound", true) { didSet { save("sound", sound); updateSound() } }
    @Published var smooth = setting("smooth", false) { didSet { save("smooth", smooth) } }
    @Published var wifiAddress = setting("wifiAddress", "") {
        didSet {
            save("wifiAddress", wifiAddress)
            let old = oldValue
            if !old.isEmpty, old != wifiAddress { Task { _ = await run(Tools.adb, ["disconnect", old], timeout: 8) } }
        }
    }

    /// Serial of the phone set up for Wi-Fi: its address can change, this does not.
    private var wifiSerial = setting("wifiSerial", "") { didSet { save("wifiSerial", wifiSerial) } }
    /// The phone's own rotation mode ("free" or "lock N") while we override it, else empty.
    /// Saved to disk so it can still be put back after a dropped connection.
    @Published private(set) var savedRotation = setting("savedRotation", "") { didSet { save("savedRotation", savedRotation) } }
    @Published private(set) var rotating = false
    private var nextAutoConnect = Date.distantPast
    private var mirror: Process?
    private var stopping = false
    private var closingApps = Set<String>()
    private var soundPlayer: Process?
    private var soundAfter = Date.distantPast, soundFailures = 0
    private var recorder: Process?
    private var recordingFile: URL?
    private var recordingTry = 1
    private var recordingStopped = false
    private var nextBattery = Date.distantPast
    private var lowWarned = false
    private var watcher: NotificationWatcher?
    private var tracker = NotificationTracker()
    private var alertsAllowed: Bool?
    private var alertsRetryAfter = Date.distantPast
    private var checking = false, checkAgain = false
    /// App names by package. Loading them takes the phone up to a minute, so they are kept.
    @Published private(set) var appNames = setting("appNames", [String: String]()) { didSet { save("appNames", appNames) } }
    private var loadedNames = false
    private var session: ClipboardSession?
    private var retryAfter = Date.distantPast
    private var clipboardError: String? // shown until the clipboard works again
    private var lastChange = NSPasteboard.general.changeCount
    private var timers: [Timer] = []
    private var refreshing = false
    private var firstCheck = true

    private static func setting<T>(_ k: String, _ d: T) -> T { UserDefaults.standard.object(forKey: k) as? T ?? d }
    private func save(_ k: String, _ v: Any) { UserDefaults.standard.set(v, forKey: k) }

    var device: Device? { devices.first { $0.serial == selected } }
    var ready: Bool { device?.ready == true }

    private init() {
        Alerts.shared.start()
        timers = [
            Timer.scheduledTimer(withTimeInterval: 3, repeats: true) { _ in Task { @MainActor in await Model.shared.refresh() } },
            Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { _ in Task { @MainActor in Model.shared.checkPasteboard() } },
        ]
        Task { await refresh() }
    }

    private func adb(_ args: String..., timeout: TimeInterval = 20, mergeErrors: Bool = true) async -> CommandResult {
        await run(Tools.adb, (selected.map { ["-s", $0] } ?? []) + args, timeout: timeout, mergeErrors: mergeErrors)
    }

    // MARK: Connection

    func refresh() async {
        guard !refreshing else { return }
        refreshing = true
        defer { refreshing = false }
        guard Tools.installed else { status = "scrcpy or adb was not found. Install them with Homebrew."; return }
        let found = Device.usable(Device.parse(await run(Tools.adb, ["devices", "-l"]).text))
        if found != devices || firstCheck {
            firstCheck = false
            let (wasReady, previous) = (ready, selected)
            devices = found
            if device?.ready != true {
                let best = found.first { $0.ready && !$0.isWireless } ?? found.first { $0.ready } ?? found.first
                selected = best?.serial
            }
            if !ready { files = [] }
            if let d = device {
                switch d.state {
                case "unauthorized": status = "Unlock the phone and tap Allow on the USB debugging prompt."
                case "offline": status = "The phone is offline. Reconnect it."
                default:
                    // Falling back from Wi-Fi to USB (or the reverse) is a new connection too.
                    if !wasReady || selected != previous {
                        status = "Connected to \(d.model)"
                        if mirror == nil { await restoreRotation() }
                        await list()
                    }
                }
            } else {
                status = "No phone. Plug it in with USB debugging on, or reconnect over Wi-Fi."
            }
        }
        updateClipboard()
        updateAlerts()
        updateSound()
        if !ready { battery = nil; nextBattery = .distantPast } else if Date() > nextBattery {
            nextBattery = Date().addingTimeInterval(60)
            Task { await checkBattery() }
        }
        if !ready, !busy, !wifiAddress.isEmpty, Date() > nextAutoConnect {
            nextAutoConnect = Date().addingTimeInterval(8)
            Task { await autoConnect() }
        }
    }

    /// Quietly reconnects, but only when our own phone is announcing itself.
    private func autoConnect() async {
        guard await findPhone(), !ready, !busy, !wifiAddress.isEmpty else { return }
        busy = true; defer { busy = false }
        if await connect(tries: 1, quiet: true) { status = "Reconnected over Wi-Fi" }
    }

    private func findPhone() async -> Bool {
        let list = await run(Tools.adb, ["mdns", "services"], timeout: 8).text
        guard let found = wirelessAddress(of: wifiSerial, in: list), !wifiAddress.isEmpty else { return false }
        if found != wifiAddress { wifiAddress = found }
        return true
    }

    func goWireless() async {
        guard ready, let d = device, !d.isWireless else { return }
        busy = true; defer { busy = false }
        let out = await adb("shell", "ip", "-f", "inet", "addr", "show", "wlan0").text
        guard let r = out.range(of: #"inet (\d+\.){3}\d+"#, options: .regularExpression) else {
            status = "The phone has no Wi-Fi address. Join the same Wi-Fi as this Mac."; return
        }
        wifiAddress = String(out[r].dropFirst(5)) + ":5555"
        wifiSerial = d.serial
        let t = await adb("tcpip", "5555")
        guard t.ok else { status = t.text; return }
        if await connect(tries: 10) { status = "Wi-Fi is ready. You can unplug the cable." }
    }

    func reconnect() async {
        busy = true; defer { busy = false }
        _ = await findPhone()
        if await connect(tries: 2) { status = "Connected over Wi-Fi" }
    }

    private func connect(tries: Int, quiet: Bool = false) async -> Bool {
        var last = ""
        // adb reports "already connected" even for a dead entry, so drop it and check for a real answer.
        _ = await run(Tools.adb, ["disconnect", wifiAddress], timeout: 8)
        for _ in 0..<tries {
            last = await run(Tools.adb, ["connect", wifiAddress], timeout: 8).text
            if last.contains("connected to"),
               await run(Tools.adb, ["-s", wifiAddress, "get-state"], timeout: 8).text == "device" {
                await refresh(); return true
            }
            try? await Task.sleep(for: .milliseconds(500))
        }
        if !quiet { status = "Wi-Fi connection failed. Check the phone is on this Wi-Fi, or plug in the cable and press Go wireless again. (\(last))" }
        return false
    }

    func turnOffWireless() async {
        busy = true; defer { busy = false }
        let address = device?.serial ?? wifiAddress
        let r = await adb("usb")
        if r.ok { _ = await run(Tools.adb, ["disconnect", address], timeout: 8) }
        status = r.ok ? "Wi-Fi access is off. Use the cable to connect again." : r.text
        if r.ok { wifiAddress = "" }
    }

    // MARK: Mirroring

    func toggleMirror() {
        if let mirror { stopping = true; stop(mirror) } else { startMirror(attempt: 1) }
    }

    private func startMirror(attempt: Int) {
        guard let d = device, d.ready else { return }
        let p = Process(), started = Date()
        // --stay-awake only works while charging; --keep-active also works on battery.
        var a = ["--serial", d.serial, "--window-title", d.model, "--keep-active", "--no-audio", "--push-target", Self.inbox + "/"]
        if screenOff { a.append("--turn-screen-off") }
        if onTop { a.append("--always-on-top") }
        if smooth { a += ["--max-size", "1024", "--video-bit-rate", "4M"] }
        if clipboardOn { a.append("--no-clipboard-autosync") } // PhoneLink already does it
        prepare(p, a)
        p.terminationHandler = { q in
            let failed = q.terminationReason == .exit && q.terminationStatus != 0
            Task { @MainActor in
                let m = Model.shared
                m.mirror = nil; m.mirroring = false
                let asked = m.stopping
                m.stopping = false
                // Two scrcpys starting at the same moment can trip each other up (see `listApps`).
                if failed, !asked, m.ready, attempt < 3, Date().timeIntervalSince(started) < 10 {
                    m.startMirror(attempt: attempt + 1); return
                }
                m.updateSound()
                await m.restoreRotation()
                if failed, !asked { m.status = "Mirroring stopped (scrcpy code \(q.terminationStatus))" }
            }
        }
        do { try p.run(); mirror = p; mirroring = true } catch { status = error.localizedDescription }
        updateSound()
    }

    /// The phone's sound is one stream and scrcpy cannot hand it from one window to another,
    /// so it has its own scrcpy that runs for as long as any window is open.
    private func updateSound() {
        guard sound, ready, mirror != nil || !appWindows.isEmpty else {
            soundFailures = 0; soundAfter = .distantPast
            if let p = soundPlayer { soundPlayer = nil; stop(p) }
            return
        }
        guard soundPlayer == nil, soundFailures < 4 else { return }
        if soundAfter == .distantPast { soundAfter = Date().addingTimeInterval(1.5) } // let the window start first
        let wait = soundAfter.timeIntervalSinceNow
        guard wait <= 0 else {
            Task { try? await Task.sleep(for: .seconds(wait + 0.05)); updateSound() }
            return
        }
        guard let d = device else { return }
        let p = Process(), started = Date()
        prepare(p, ["--serial", d.serial, "--no-video", "--no-window", "--no-control"])
        p.terminationHandler = { _ in
            Task { @MainActor in
                let m = Model.shared
                guard m.soundPlayer === p else { return }
                m.soundPlayer = nil
                m.soundFailures = Date().timeIntervalSince(started) < 10 ? m.soundFailures + 1 : 0
                m.soundAfter = Date().addingTimeInterval(1)
                if m.soundFailures == 4 { m.status = "The phone's sound could not be played here. Close the windows and try again." }
                m.updateSound()
            }
        }
        do { try p.run(); soundPlayer = p } catch { soundFailures = 4; status = error.localizedDescription }
    }

    private func prepare(_ p: Process, _ arguments: [String]) {
        p.executableURL = URL(fileURLWithPath: Tools.scrcpy)
        p.arguments = arguments
        p.environment = ProcessInfo.processInfo.environment.merging(["ADB": Tools.adb]) { $1 }
        p.standardInput = FileHandle.nullDevice
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
    }

    /// scrcpy does not notice a request to stop while the phone's picture is still, so end it if needed.
    private func stop(_ p: Process) {
        p.terminate()
        Task {
            try? await Task.sleep(for: .seconds(1))
            if p.isRunning { kill(p.processIdentifier, SIGKILL) }
        }
    }

    // MARK: Apps in their own window

    func appName(_ package: String) -> String {
        appNames[package] ?? package.split(separator: ".").last.map { $0.capitalized } ?? package
    }

    /// Runs one app on an extra screen that exists only while its window is open,
    /// so the phone's own screen stays free for something else.
    func openApp(_ package: String) { openApp(package, attempt: 1) }

    private func openApp(_ package: String, attempt: Int) {
        choosingApp = false
        if let p = appWindows[package] { NSRunningApplication(processIdentifier: p.processIdentifier)?.activate(); return }
        guard let d = device, d.ready else { status = "The phone is not connected"; return }
        let name = appName(package)
        var a = ["--serial", d.serial, "--window-title", name, "--new-display", "--start-app", package,
                 "--no-vd-system-decorations", "--display-ime-policy=local", "--keep-active", "--no-audio",
                 "--push-target", Self.inbox + "/"]
        if onTop { a.append("--always-on-top") }
        if smooth { a += ["--max-size", "1024", "--video-bit-rate", "4M"] }
        if clipboardOn { a.append("--no-clipboard-autosync") }
        let p = Process(), started = Date()
        prepare(p, a)
        p.terminationHandler = { q in
            let failed = q.terminationReason == .exit && q.terminationStatus != 0
            Task { @MainActor in
                let m = Model.shared
                guard m.appWindows[package] === q else { return }
                m.appWindows[package] = nil
                let asked = m.closingApps.remove(package) != nil
                // Two windows starting at the same moment can trip each other up (see `listApps`).
                if failed, !asked, m.ready, attempt < 3, Date().timeIntervalSince(started) < 10 {
                    m.openApp(package, attempt: attempt + 1); return
                }
                m.updateSound()
                m.status = failed && !asked ? "\(name) closed unexpectedly. Check the phone is connected and try again." : "\(name) closed"
            }
        }
        do { try p.run() } catch { status = error.localizedDescription; return }
        appWindows[package] = p
        updateSound()
        recentApps = Array(([package] + recentApps.filter { $0 != package }).prefix(5))
        status = "Opening \(name) in its own window"
    }

    func closeApp(_ package: String) { if let p = appWindows[package] { closingApps.insert(package); stop(p) } }

    // MARK: Recording

    /// Records in its own scrcpy, so it works with or without the mirror and neither stops the other.
    func toggleRecording() {
        if let recorder { recordingStopped = true; status = "Finishing the recording…"; recorder.interrupt(); return }
        recordingStopped = false
        startRecording(attempt: 1)
    }

    private func startRecording(attempt: Int) {
        guard let d = device, d.ready else { status = "Recording failed: the phone is not connected"; return }
        // scrcpy writes to a temporary file: macOS can block it from Downloads until the user allows
        // PhoneLink there, and it would then record nothing.
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("Phone recording \(stamp()).mp4")
        let p = Process()
        // Sound is copied, so the phone keeps playing it. AAC because QuickTime cannot play Opus in MP4.
        var a = ["--serial", d.serial, "--no-window", "--no-playback", "--keep-active", "--no-clipboard-autosync",
                 "--audio-source=playback", "--audio-dup", "--audio-codec=aac",
                 "--capture-orientation=@", // QuickTime cannot play a video whose shape changes when the phone turns
                 "--record", file.path]
        if smooth { a += ["--max-size", "1024", "--video-bit-rate", "4M"] }
        if attempt == 3 { a.append("--no-audio") }
        prepare(p, a)
        // Kept only until the recording ends, to explain a failure.
        FileManager.default.createFile(atPath: Self.recordingLog.path, contents: nil)
        if let h = try? FileHandle(forWritingTo: Self.recordingLog) { p.standardOutput = h; p.standardError = h }
        p.terminationHandler = { q in
            Task { @MainActor in Model.shared.finishRecording(q) }
        }
        do { try p.run() } catch { status = error.localizedDescription; return }
        recorder = p; recordingFile = file; recordingTry = attempt; recording = true
        status = "Starting to record…"
        Task { await watchStart(p, file) }
    }

    private func size(_ file: URL) -> Int {
        (try? FileManager.default.attributesOfItem(atPath: file.path)[.size] as? Int) ?? 0
    }

    /// scrcpy writes nothing until both picture and sound arrive, and now and then one never does.
    /// Starting again cures that, so stop it here and let `finishRecording` retry.
    private func watchStart(_ p: Process, _ file: URL) async {
        let end = Date().addingTimeInterval(6)
        while recorder === p, !recordingStopped {
            if size(file) > 0 {
                status = recordingTry == 3 ? "Recording the phone's screen, without sound…" : "Recording the phone's screen…"
                return
            }
            if Date() > end { p.interrupt(); return }
            try? await Task.sleep(for: .milliseconds(200))
        }
    }

    private static let recordingLog = FileManager.default.temporaryDirectory.appendingPathComponent("PhoneLink recording.log")

    /// Moves the finished video to Downloads. Also called when quitting, so it may run only once.
    private func finishRecording(_ p: Process) {
        guard recorder === p, let file = recordingFile else { return }
        recorder = nil; recordingFile = nil; recording = false
        guard size(file) > 0 else {
            try? FileManager.default.removeItem(at: file)
            if recordingStopped { status = "Stopped before anything was recorded"; return }
            if ready, recordingTry < 3 { startRecording(attempt: recordingTry + 1); return }
            let log = (try? String(contentsOf: Self.recordingLog, encoding: .utf8)) ?? ""
            let why = log.split(whereSeparator: \.isNewline).last { $0.contains("ERROR") || $0.contains("WARN") }
            status = "Recording failed" + (why.map { ": \($0)" } ?? " (scrcpy code \(p.terminationStatus))"); return
        }
        var dest = freeDownload(file.lastPathComponent)
        do {
            try FileManager.default.moveItem(at: file, to: dest)
            status = p.terminationStatus == 0 ? "Recording saved to Downloads" + (recordingTry == 3 ? ", without sound" : "")
                : "The phone disconnected. The recording up to then is in Downloads."
        } catch {
            dest = file
            status = "Could not save to Downloads, so the recording is shown in Finder. Move it somewhere safe."
        }
        NSWorkspace.shared.activateFileViewerSelecting([dest])
    }

    // MARK: Battery

    private func checkBattery() async {
        guard let b = Battery.parse(await adb("shell", "dumpsys battery").text), ready else { return }
        battery = b
        if b.charging || b.level > 25 { lowWarned = false }
        if b.level <= 20, !b.charging, !lowWarned {
            lowWarned = true
            if await Alerts.shared.allowed() {
                Alerts.shared.show(id: "battery", title: "Phone battery is low", text: "\(b.level)% left. Plug in your phone.")
            }
        }
    }

    // MARK: Phone notifications

    private func updateAlerts() {
        let want = alertsOn && ready ? selected : nil
        if let w = watcher, w.serial != want { watcher = nil; w.stop() }
        guard alertsOn else { alertsState = "Off"; return }
        guard want != nil else { alertsState = "Waiting"; return }
        guard watcher == nil, let want, Date() > alertsRetryAfter else { return }
        let w = NotificationWatcher(serial: want)
        watcher = w
        alertsState = "Waiting"
        Task {
            let ok = await Alerts.shared.allowed()
            guard watcher === w else { return }
            guard ok else {
                watcher = nil; alertsState = "Blocked by macOS"; alertsRetryAfter = Date().addingTimeInterval(10); return
            }
            w.start(onEvent: { Task { @MainActor in if Model.shared.watcher === w { await Model.shared.checkNotifications() } } },
                    onEnd: { Task { @MainActor in
                        let m = Model.shared
                        guard m.watcher === w else { return }
                        m.watcher = nil; m.alertsState = "Waiting"; m.alertsRetryAfter = Date().addingTimeInterval(5)
                    } })
            if appNames.isEmpty { Task { await loadAppNames() } }
            await checkNotifications() // what is there now, or what was missed while disconnected
        }
    }

    /// One look at a time, at most every 2 seconds, and always one more after the latest event.
    private func checkNotifications() async {
        checkAgain = true
        guard !checking else { return }
        checking = true; defer { checking = false }
        while checkAgain, let w = watcher {
            checkAgain = false
            try? await Task.sleep(for: .milliseconds(300)) // apps often post several at once
            let r = await adb("shell", PhoneNotification.command, mergeErrors: false)
            guard watcher === w else { return }
            if let now = PhoneNotification.parse(r.text) {
                alertsState = "Active"
                let (new, gone) = tracker.update(now)
                Alerts.shared.remove(gone)
                for n in new { await show(n) }
            }
            try? await Task.sleep(for: .milliseconds(1700))
        }
    }

    private func show(_ n: PhoneNotification) async {
        if appNames[n.package] == nil { Task { await loadAppNames() } }
        Alerts.shared.show(id: n.key, title: appName(n.package), subtitle: n.title, text: n.text)
    }

    /// Once per run is enough, unless it fails or the user asks again.
    func loadAppNames(again: Bool = false) async {
        guard !loadingApps, again || !loadedNames, ready, let s = selected else { return }
        loadingApps = true; defer { loadingApps = false }
        let found = await runAppList(s)
        if !found.isEmpty { loadedNames = true; appNames = found } // replaced, so removed apps go away
    }

    private nonisolated func runAppList(_ serial: String) async -> [String: String] {
        await Task.detached { listApps(serial: serial) }.value
    }

    // MARK: Rotation

    /// Turns the phone between portrait and landscape. Apps that insist on one orientation
    /// ignore a plain lock, so fixed-to-user-rotation is needed as well.
    ///
    /// The settings are written directly: quick `wm user-rotation` calls race each other on
    /// ColorOS and can leave auto-rotate off.
    func rotate() async {
        guard ready, !rotating else { return }
        rotating = true; defer { rotating = false }
        let now = await adb("shell", "dumpsys window displays | grep -o 'mCurrentRotation=ROTATION_[0-9]*'").text
        let sideways = now.contains("ROTATION_90") || now.contains("ROTATION_270")
        if savedRotation.isEmpty {
            let mode = await adb("shell", "wm user-rotation").text
            savedRotation = mode.range(of: "^lock [0-3]$", options: .regularExpression) != nil ? mode : "free"
        }
        let r = await adb("shell", "wm fixed-to-user-rotation enabled && settings put system user_rotation \(sideways ? 0 : 1) && settings put system accelerometer_rotation 0")
        status = r.ok ? (sideways ? "Phone turned to portrait" : "Phone turned to landscape") : "Could not rotate: \(r.text.suffix(150))"
    }

    /// Waits for the phone to be upright before releasing it: one lying flat would
    /// otherwise stay in landscape once auto-rotate is back. Android may write its own value over
    /// auto-rotate when released in the middle of a turn, so that is checked and set again.
    private var restoreCommand: String {
        let locked = savedRotation.hasPrefix("lock ") ? String(savedRotation.suffix(1)) : nil
        let turn = locked ?? "0"
        let degrees = (Int(turn) ?? 0) * 90
        let auto = locked == nil ? 1 : 0
        return "settings put system user_rotation \(turn) && { i=0; while [ $i -lt 25 ]; do "
            + "[ \"$(dumpsys window displays | grep -o 'mCurrentRotation=ROTATION_[0-9]*')\" = mCurrentRotation=ROTATION_\(degrees) ] && break; "
            + "sleep 0.1; i=$((i+1)); done; wm fixed-to-user-rotation default; } "
            + "&& { i=0; while [ $i -lt 10 ]; do settings put system accelerometer_rotation \(auto); sleep 0.3; "
            + "[ \"$(settings get system accelerometer_rotation)\" = \(auto) ] && break; i=$((i+1)); done; "
            + "[ \"$(settings get system accelerometer_rotation)\" = \(auto) ]; }"
    }

    func restoreRotation() async {
        while rotating { try? await Task.sleep(for: .milliseconds(50)) }
        guard ready, !savedRotation.isEmpty else { return }
        rotating = true; defer { rotating = false }
        if await adb("shell", restoreCommand).ok { savedRotation = ""; status = "Phone is back to its own rotation setting" }
    }

    // MARK: Clipboard

    private func updateClipboard() {
        let want = clipboardOn && ready ? selected : nil
        if let s = session, s.serial != want { s.stop(); session = nil; clipboardLive = false }
        guard session == nil, let want, Date() > retryAfter else { return }
        let s = ClipboardSession(serial: want)
        session = s
        lastChange = NSPasteboard.general.changeCount // only send what is copied from now on
        s.start(onReady: { Task { @MainActor in 
                    let m = Model.shared
                    guard m.session === s else { return }
                    m.clipboardLive = true
                    if let e = m.clipboardError, m.status == e, let d = m.device { m.status = "Connected to \(d.model)" }
                    m.clipboardError = nil
                } },
                onText: { t in Task { @MainActor in Model.shared.fromPhone(t, s) } },
                onEnd: { e in Task { @MainActor in
                    let m = Model.shared
                    guard m.session === s else { return }
                    m.session = nil; m.clipboardLive = false
                    m.retryAfter = Date().addingTimeInterval(10)
                    if let e, m.ready { m.status = e; m.clipboardError = e }
                } })
    }

    private func fromPhone(_ text: String, _ from: ClipboardSession) {
        let pb = NSPasteboard.general
        guard session === from, pb.string(forType: .string) != text else { return }
        pb.clearContents()
        pb.setString(text, forType: .string)
        lastChange = pb.changeCount
    }

    private func checkPasteboard() {
        let pb = NSPasteboard.general
        guard pb.changeCount != lastChange else { return }
        lastChange = pb.changeCount
        // Password managers mark secrets with these types: never send those.
        let hidden = ["org.nspasteboard.ConcealedType", "org.nspasteboard.TransientType"]
        guard clipboardLive, !(pb.types ?? []).contains(where: { hidden.contains($0.rawValue) }),
              let t = pb.string(forType: .string), !t.isEmpty else { return }
        session?.send(t)
    }

    // MARK: Files

    func send(_ urls: [URL]) async {
        guard ready, !urls.isEmpty else { return }
        busy = true; defer { busy = false }
        _ = await adb("shell", "mkdir -p \(shellQuote(Self.inbox))")
        var taken = Set(await adb("shell", "ls -1A \(shellQuote(Self.inbox))").text.components(separatedBy: .newlines))
        var sent = 0
        for u in urls {
            status = "Sending \(u.lastPathComponent)…"
            let name = freeName(u.lastPathComponent) { taken.contains($0) }
            let target = Self.inbox + "/" + name
            let r = await adb("push", u.path, target, timeout: 3600)
            guard r.ok else { status = "Could not send \(name): \(r.text.suffix(150))"; return }
            taken.insert(name); sent += 1
            // Ask Android to index it, so pictures show up in the gallery.
            let uri = URL(fileURLWithPath: target).absoluteString
            _ = await adb("shell", "am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d \(shellQuote(uri))")
        }
        status = "Sent \(sent) item\(sent == 1 ? "" : "s") to Download/PhoneLink"
        await list()
    }

    func sendWhenReady(_ urls: [URL]) async {
        for _ in 0..<40 where !ready || busy { try? await Task.sleep(for: .milliseconds(250)) }
        guard ready, !busy else { status = "Files not sent: the phone is not connected or is busy."; return }
        await send(urls)
    }

    func chooseAndSend() {
        let p = NSOpenPanel()
        p.allowsMultipleSelection = true
        p.canChooseDirectories = true
        NSApp.activate(ignoringOtherApps: true)
        if p.runModal() == .OK { let u = p.urls; Task { await send(u) } }
    }

    func list() async {
        guard ready else { return }
        let asked = folder
        let r = await adb("shell", "ls -1tp \(shellQuote(asked + "/"))", mergeErrors: false)
        guard asked == folder else { return }
        files = r.text.split(whereSeparator: \.isNewline).map {
            $0.hasSuffix("/") ? PhoneFile(name: String($0.dropLast()), isFolder: true) : PhoneFile(name: String($0), isFolder: false)
        }
    }

    func open(_ path: String) { folder = path; files = []; Task { await list() } }
    func up() { if folder != "/sdcard" { open((folder as NSString).deletingLastPathComponent) } }

    private func freeDownload(_ name: String) -> URL {
        let dir = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask)[0]
        return dir.appendingPathComponent(freeName(name) {
            FileManager.default.fileExists(atPath: dir.appendingPathComponent($0).path)
        })
    }

    func fetch(_ f: PhoneFile) async {
        guard ready else { return }
        busy = true; defer { busy = false }
        status = "Getting \(f.name)…"
        let dest = freeDownload(f.name)
        let r = await adb("pull", "-a", folder + "/" + f.name, dest.path, timeout: 3600)
        status = r.ok ? "Saved \(dest.lastPathComponent) to Downloads" : "Could not get \(f.name): \(r.text.suffix(150))"
        if r.ok { NSWorkspace.shared.activateFileViewerSelecting([dest]) }
    }

    private func stamp() -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX") // otherwise a 12-hour Mac changes the format
        f.dateFormat = "yyyy-MM-dd HH.mm.ss"
        return f.string(from: Date())
    }

    func screenshot() async {
        guard ready else { return }
        busy = true; defer { busy = false }
        let r = await adb("exec-out", "screencap", "-p", mergeErrors: false)
        guard r.ok, let image = NSImage(data: r.data) else { status = "Screenshot failed"; return }
        let dest = freeDownload("Phone \(stamp()).png")
        do {
            try r.data.write(to: dest)
            NSPasteboard.general.clearContents()
            NSPasteboard.general.writeObjects([image])
            status = "Screenshot saved to Downloads and copied"
        } catch { status = error.localizedDescription }
    }

    func shutDown() {
        watcher?.stop()
        if let recorder { // the video is only playable once scrcpy has finished the file
            recordingStopped = true
            recorder.interrupt()
            let end = Date().addingTimeInterval(8)
            while recorder.isRunning, Date() < end { usleep(50_000) }
            if !recorder.isRunning { finishRecording(recorder) }
        }
        let windows = Array(appWindows.values) + [mirror, soundPlayer].compactMap { $0 }
        windows.forEach { $0.terminate() }
        let end = Date().addingTimeInterval(1)
        while windows.contains(where: \.isRunning), Date() < end { usleep(50_000) }
        for p in windows where p.isRunning { kill(p.processIdentifier, SIGKILL) }
        session?.stop()
        if ready, let s = selected, !savedRotation.isEmpty,
           runSync(Tools.adb, ["-s", s, "shell", restoreCommand], timeout: 8).ok { savedRotation = "" }
    }
}
