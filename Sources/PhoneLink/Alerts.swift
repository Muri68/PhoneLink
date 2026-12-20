import AppKit
import UserNotifications
import PhoneLinkCore

/// Shows banners on the Mac. Clicking one opens the mirror.
final class Alerts: NSObject, UNUserNotificationCenterDelegate {
    static let shared = Alerts()
    private var center: UNUserNotificationCenter { .current() }

    func start() { center.delegate = self }

    /// Asks the first time only; afterwards macOS answers from its settings.
    func allowed() async -> Bool { (try? await center.requestAuthorization(options: [.alert, .sound])) ?? false }

    func show(id: String, title: String, subtitle: String = "", text: String) {
        let c = UNMutableNotificationContent()
        c.title = title; c.subtitle = subtitle; c.body = text; c.sound = .default
        c.threadIdentifier = title
        center.add(UNNotificationRequest(identifier: id, content: c, trigger: nil))
    }

    func remove(_ ids: [String]) { if !ids.isEmpty { center.removeDeliveredNotifications(withIdentifiers: ids) } }

    func userNotificationCenter(_ c: UNUserNotificationCenter, willPresent n: UNNotification) async -> UNNotificationPresentationOptions {
        [.banner, .list, .sound]
    }

    func userNotificationCenter(_ c: UNUserNotificationCenter, didReceive r: UNNotificationResponse) async {
        guard r.actionIdentifier == UNNotificationDefaultActionIdentifier else { return }
        await MainActor.run { if !Model.shared.mirroring { Model.shared.toggleMirror() } }
    }
}

/// Follows the phone's event log and reports whenever a notification is posted or removed.
/// Only the fact that something happened is used, so nothing has to be polled.
final class NotificationWatcher {
    let serial: String
    private let process = Process()
    init(serial: String) { self.serial = serial }

    func start(onEvent: @escaping () -> Void, onEnd: @escaping () -> Void) {
        let out = Pipe()
        process.executableURL = URL(fileURLWithPath: Tools.adb)
        // "canceled" is what dismissing one by hand is called; "cancel" is an app taking its own back.
        process.arguments = ["-s", serial, "shell", "logcat -b events -T 1 -s notification_enqueue:I notification_cancel:I notification_canceled:I notification_cancel_all:I"]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = out
        process.standardError = FileHandle.nullDevice
        out.fileHandleForReading.readabilityHandler = { h in
            if h.availableData.isEmpty { h.readabilityHandler = nil } else { onEvent() }
        }
        process.terminationHandler = { _ in onEnd() }
        do { try process.run() } catch { onEnd() }
    }

    func stop() { if process.isRunning { process.terminate() } }
}
