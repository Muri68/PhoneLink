import Foundation

public struct Battery: Equatable {
    public let level: Int
    public let charging: Bool

    /// Reads `dumpsys battery`. Phone makers add their own lines ("Capacity level"), so names must match exactly.
    public static func parse(_ output: String) -> Battery? {
        var f: [String: String] = [:]
        for line in output.split(whereSeparator: \.isNewline) {
            let p = line.split(separator: ":", maxSplits: 1).map { $0.trimmingCharacters(in: .whitespaces) }
            if p.count == 2 { f[p[0]] = p[1] }
        }
        guard let level = f["level"].flatMap(Int.init) else { return nil }
        let powered = ["AC powered", "USB powered", "Wireless powered", "Dock powered"].contains { f[$0] == "true" }
        return Battery(level: level, charging: powered)
    }
}

public struct PhoneNotification: Equatable {
    public let key: String
    public let package: String
    public var title = "", text = "", when = "", flags = "", importance = ""
    public var silenced = false, isCall = false

    /// Prints only the lines `parse` needs: the full dump is over 1 MB. END proves the output is complete.
    public static let command = "dumpsys notification --noredact | grep -E "
        + "'^ +(NotificationRecord\\(|flags=|key=|when=|mImportance=|mIntercept=|android\\.(title|text)=)'; echo END"

    /// Nil when the output was cut short, so a bad connection is not mistaken for an empty list.
    public static func parse(_ output: String) -> [PhoneNotification]? {
        var lines = output.split(whereSeparator: \.isNewline).map(String.init)
        guard lines.popLast() == "END" else { return nil }
        var all: [PhoneNotification] = []
        var package: String?, isCall = false, flags = "", got = Set<String>()
        for raw in lines {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.hasPrefix("NotificationRecord(") {
                package = line.range(of: "pkg=").map { String(line[$0.upperBound...].prefix { !$0.isWhitespace }) }
                isCall = line.contains(" category=call ")
                flags = ""; got = []
                continue
            }
            guard let eq = line.firstIndex(of: "=") else { continue }
            let name = String(line[..<eq]), value = String(line[line.index(after: eq)...])
            // Each record repeats some fields for its lock-screen version: keep the first.
            guard got.insert(name).inserted else { continue }
            if name == "key", let p = package {
                var n = PhoneNotification(key: value, package: p)
                n.isCall = isCall; n.flags = flags // printed before the key
                all.append(n); continue
            }
            if name == "flags" { flags = value }
            guard !all.isEmpty, got.contains("key") else { continue }
            let i = all.count - 1
            switch name {
            case "android.title": all[i].title = content(value)
            case "android.text": all[i].text = content(value)
            case "when": all[i].when = value
            case "mImportance": all[i].importance = value
            case "mIntercept": all[i].silenced = value == "true"
            default: break
            }
        }
        return all
    }

    /// "String (Hello)" -> "Hello"
    private static func content(_ v: String) -> String {
        guard let open = v.range(of: " (") else { return "" }
        let s = v[open.upperBound...]
        return String(s.hasSuffix(")") ? s.dropLast() : s)
    }

    /// Leaves out what the phone itself keeps quiet, group headers, and permanent ones like "app is running".
    public var worthShowing: Bool {
        !silenced && !flags.contains("GROUP_SUMMARY") && !(title.isEmpty && text.isEmpty)
            && ["DEFAULT", "HIGH", "MAX"].contains(importance)
            && (isCall || !(flags.contains("ONGOING_EVENT") || flags.contains("FOREGROUND_SERVICE")))
    }
    var signature: String { [title, text, when].joined(separator: "\u{1}") }
}

/// Works out what is new between two looks at the phone's notifications.
public struct NotificationTracker {
    private var seen: [String: String] = [:]
    private var shown = Set<String>()
    private var primed = false
    public init() {}

    /// The first look only records what is already there, so connecting does not replay old ones.
    public mutating func update(_ now: [PhoneNotification]) -> (new: [PhoneNotification], gone: [String]) {
        var new: [PhoneNotification] = []
        for n in now where n.worthShowing && seen[n.key] != n.signature {
            seen[n.key] = n.signature
            if primed { new.append(n); shown.insert(n.key) }
        }
        let gone = shown.subtracting(now.map(\.key))
        shown.subtract(gone)
        primed = true
        return (new, Array(gone))
    }
}

/// Asks the phone for its apps. `scrcpy --list-apps` would do the same, but every scrcpy puts its helper
/// in one shared file and deletes it once started, so a window opened meanwhile would fail. This uses its own.
public func listApps(serial: String) -> [String: String] {
    guard let version = Tools.scrcpyVersion() else { return [:] }
    let jar = "/data/local/tmp/phonelink-apps.jar"
    guard runSync(Tools.adb, ["-s", serial, "push", Tools.serverJar, jar], timeout: 60).ok else { return [:] }
    return parseApps(runSync(Tools.adb, ["-s", serial, "shell",
        "CLASSPATH=\(jar) app_process / com.genymobile.scrcpy.Server \(version) list_apps=true cleanup=false; rm -f \(jar)"], timeout: 120).text)
}

/// Reads `scrcpy --list-apps` lines such as " - WhatsApp    com.whatsapp" into [package: name].
public func parseApps(_ output: String) -> [String: String] {
    var apps: [String: String] = [:]
    for line in output.split(whereSeparator: \.isNewline) where line.hasPrefix(" - ") || line.hasPrefix(" * ") {
        let s = line.dropFirst(3).trimmingCharacters(in: .whitespaces)
        guard let gap = s.lastIndex(where: \.isWhitespace) else { continue }
        let package = String(s[s.index(after: gap)...]), name = s[..<gap].trimmingCharacters(in: .whitespaces)
        if package.contains("."), !name.isEmpty { apps[package] = name }
    }
    return apps
}

/// Packages whose app name matches the search, in alphabetical order, recently used ones first.
public func matchApps(_ names: [String: String], _ search: String, recent: [String]) -> [String] {
    let q = search.trimmingCharacters(in: .whitespaces)
    let found = names.filter { q.isEmpty || $0.value.localizedStandardContains(q) }
    let top = recent.filter { found[$0] != nil }
    let rest = found.filter { !top.contains($0.key) }.sorted {
        let o = $0.value.localizedStandardCompare($1.value)
        return o == .orderedSame ? $0.key < $1.key : o == .orderedAscending
    }
    return top + rest.map(\.key)
}
