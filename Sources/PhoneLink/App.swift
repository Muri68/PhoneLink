import SwiftUI
import PhoneLinkCore

final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationShouldTerminateAfterLastWindowClosed(_ app: NSApplication) -> Bool { false }
    /// Files dropped on the Dock icon, or Finder > Open With > PhoneLink.
    func application(_ app: NSApplication, open urls: [URL]) {
        Task { @MainActor in await Model.shared.sendWhenReady(urls.filter(\.isFileURL)) }
    }
    func applicationWillTerminate(_ n: Notification) { MainActor.assumeIsolated { Model.shared.shutDown() } }
}

@main
struct PhoneLinkApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) var delegate
    @StateObject private var model = Model.shared

    var body: some Scene {
        Window("PhoneLink", id: "main") { MainView().environmentObject(model) }
            .defaultSize(width: 460, height: 680)
        MenuBarExtra("PhoneLink", systemImage: model.ready ? "iphone.gen3.radiowaves.left.and.right" : "iphone.gen3.slash") {
            MenuView().environmentObject(model)
        }
    }
}

struct MenuView: View {
    @EnvironmentObject var m: Model
    @Environment(\.openWindow) private var openWindow
    var body: some View {
        Text(m.ready ? (m.device?.model ?? "Phone") + (m.battery.map { " – \($0.level)%\($0.charging ? ", charging" : "")" } ?? "") : "No phone connected")
        Divider()
        Button(m.mirroring ? "Stop mirroring" : "Mirror phone") { m.toggleMirror() }.disabled(!m.ready && !m.mirroring)
        Menu("Open app in its own window") {
            ForEach(m.recentApps, id: \.self) { p in Button(m.appName(p)) { m.openApp(p) } }
            if !m.recentApps.isEmpty { Divider() }
            Button("Choose app…") { openWindow(id: "main"); NSApp.activate(ignoringOtherApps: true); m.choosingApp = true }
        }.disabled(!m.ready)
        Button("Rotate phone") { Task { await m.rotate() } }.disabled(!m.ready || m.rotating)
        if !m.savedRotation.isEmpty { Button("Back to auto-rotate") { Task { await m.restoreRotation() } }.disabled(!m.ready) }
        Button("Take screenshot") { Task { await m.screenshot() } }.disabled(!m.ready)
        Button(m.recording ? "Stop recording" : "Record screen") { m.toggleRecording() }.disabled(!m.ready && !m.recording)
        Button("Send files…") { m.chooseAndSend() }.disabled(!m.ready)
        Toggle("Sync clipboard", isOn: $m.clipboardOn)
        Toggle("Show phone notifications", isOn: $m.alertsOn)
        if !m.ready && !m.wifiAddress.isEmpty { Button("Reconnect over Wi-Fi") { Task { await m.reconnect() } } }
        Divider()
        Button("Open PhoneLink") { openWindow(id: "main"); NSApp.activate(ignoringOtherApps: true) }
        Button("Quit PhoneLink") { NSApp.terminate(nil) }
    }
}

struct MainView: View {
    @EnvironmentObject var m: Model
    @State private var dropping = false
    @State private var confirmOff = false

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            header
            HStack {
                Button { m.toggleMirror() } label: {
                    Label(m.mirroring ? "Stop mirroring" : "Mirror phone", systemImage: "rectangle.on.rectangle").frame(maxWidth: .infinity)
                }.buttonStyle(.borderedProminent).disabled(!m.ready && !m.mirroring)
                Button { Task { await m.screenshot() } } label: {
                    Label("Screenshot", systemImage: "camera.viewfinder").frame(maxWidth: .infinity)
                }.disabled(!m.ready || m.busy)
                Button { m.toggleRecording() } label: {
                    Label(m.recording ? "Stop recording" : "Record", systemImage: m.recording ? "stop.circle.fill" : "record.circle")
                        .foregroundStyle(m.recording ? Color.red : Color.primary).frame(maxWidth: .infinity)
                }.disabled(!m.ready && !m.recording).help("Record the phone's screen and sound to Downloads")
            }.controlSize(.large)
            HStack {
                Button { Task { await m.rotate() } } label: { Label("Rotate", systemImage: "rotate.right").frame(maxWidth: .infinity) }
                    .disabled(!m.ready || m.rotating).help("Turn the phone between portrait and landscape")
                Button { Task { await m.restoreRotation() } } label: { Text("Back to auto-rotate").frame(maxWidth: .infinity) }
                    .disabled(!m.ready || m.rotating || m.savedRotation.isEmpty)
                Button { m.choosingApp = true } label: { Label("Open app", systemImage: "macwindow.badge.plus").frame(maxWidth: .infinity) }
                    .disabled(!m.ready).help("Open one phone app in its own window, separate from the phone's screen")
            }.controlSize(.large)
            GroupBox("Window options (sound changes now, the rest next time you start)") {
                Grid(alignment: .leading, horizontalSpacing: 24, verticalSpacing: 6) {
                    GridRow { Toggle("Play phone sound here", isOn: $m.sound); Toggle("Keep window on top", isOn: $m.onTop) }
                    GridRow { Toggle("Phone screen off", isOn: $m.screenOff); Toggle("Smoother on slow Wi-Fi", isOn: $m.smooth) }
                }.frame(maxWidth: .infinity, alignment: .leading).padding(4)
            }
            HStack {
                Toggle("Sync clipboard both ways", isOn: $m.clipboardOn).toggleStyle(.switch)
                Spacer()
                Text(!m.clipboardOn ? "Off" : m.clipboardLive ? "Active" : "Waiting").foregroundStyle(.secondary)
            }
            HStack {
                Toggle("Show phone notifications", isOn: $m.alertsOn).toggleStyle(.switch)
                Spacer()
                if m.alertsState.hasPrefix("Blocked") {
                    Button("Open settings…") {
                        NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.Notifications-Settings.extension?id=local.phonelink")!)
                    }.controlSize(.small)
                }
                Text(m.alertsState).foregroundStyle(.secondary)
            }
            dropZone
            browser
        }
        .padding(20)
        .frame(minWidth: 460, minHeight: 640)
        .sheet(isPresented: $m.choosingApp) { AppPicker().environmentObject(m) }
    }

    private var header: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Image(nsImage: NSApp.applicationIconImage).resizable().frame(width: 44, height: 44).accessibilityHidden(true)
                Circle().fill(m.ready ? Color.green : Color.secondary).frame(width: 10, height: 10)
                if m.devices.count > 1 {
                    Picker("Phone", selection: $m.selected) {
                        ForEach(m.devices) { Text("\($0.model) (\($0.isWireless ? "Wi-Fi" : "USB"))").tag(Optional($0.serial)) }
                    }.labelsHidden().fixedSize()
                } else {
                    Text(m.device?.model ?? "No phone").font(.title2.bold())
                    if let d = m.device { Text(d.isWireless ? "Wi-Fi" : "USB").foregroundStyle(.secondary) }
                }
                if let b = m.battery {
                    Label("\(b.level)%", systemImage: b.charging ? "battery.100percent.bolt"
                          : b.level > 75 ? "battery.100percent" : b.level > 50 ? "battery.75percent"
                          : b.level > 20 ? "battery.50percent" : "battery.25percent")
                        .foregroundStyle(b.level <= 20 && !b.charging ? Color.red : .secondary)
                        .accessibilityLabel("Phone battery \(b.level)%\(b.charging ? ", charging" : "")")
                }
                Spacer()
                if m.busy { ProgressView().controlSize(.small) }
                if m.ready && m.device?.isWireless == false {
                    Button("Go wireless") { Task { await m.goWireless() } }.disabled(m.busy)
                } else if m.ready {
                    Button("Turn off Wi-Fi access") { confirmOff = true }.disabled(m.busy)
                        .confirmationDialog("Turn off Wi-Fi access?", isPresented: $confirmOff) {
                            Button("Turn off") { Task { await m.turnOffWireless() } }
                        } message: { Text("You will need the cable to go wireless again.") }
                } else if !m.wifiAddress.isEmpty {
                    Button("Reconnect over Wi-Fi") { Task { await m.reconnect() } }.disabled(m.busy)
                }
            }
            Text(m.status).font(.callout).foregroundStyle(.secondary).lineLimit(3).textSelection(.enabled)
        }
    }

    private var dropZone: some View {
        Button { m.chooseAndSend() } label: {
            Label("Drop files here to send them, or click to choose", systemImage: "arrow.up.doc")
                .frame(maxWidth: .infinity, minHeight: 64)
                .background(RoundedRectangle(cornerRadius: 10).fill(Color.accentColor.opacity(dropping ? 0.2 : 0.06)))
                .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Color.accentColor.opacity(0.5), style: StrokeStyle(dash: [6])))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain).disabled(!m.ready || m.busy)
        .dropDestination(for: URL.self) { urls, _ in
            guard m.ready, !m.busy else { return false }
            Task { await m.send(urls.filter(\.isFileURL)) }
            return true
        } isTargeted: { dropping = $0 }
    }

    private var browser: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Button { m.up() } label: { Image(systemName: "chevron.left") }
                    .disabled(m.folder == "/sdcard").help("Up one folder").accessibilityLabel("Up one folder")
                Text(m.folder == "/sdcard" ? "Phone storage" : (m.folder as NSString).lastPathComponent).font(.headline).lineLimit(1)
                Spacer()
                Menu("Go to") {
                    Button("Downloads") { m.open("/sdcard/Download") }
                    Button("Camera") { m.open("/sdcard/DCIM/Camera") }
                    Button("Pictures") { m.open("/sdcard/Pictures") }
                    Button("All storage") { m.open("/sdcard") }
                }.fixedSize()
                Button { Task { await m.list() } } label: { Image(systemName: "arrow.clockwise") }
                    .help("Refresh").accessibilityLabel("Refresh")
            }.disabled(!m.ready)
            List(m.files) { f in
                HStack {
                    Image(systemName: f.isFolder ? "folder.fill" : "doc").foregroundStyle(f.isFolder ? Color.accentColor : .secondary)
                    if f.isFolder {
                        Button(f.name) { m.open(m.folder + "/" + f.name) }.buttonStyle(.plain)
                    } else { Text(f.name).lineLimit(1).truncationMode(.middle) }
                    Spacer()
                    Button("Get") { Task { await m.fetch(f) } }.controlSize(.small).disabled(m.busy)
                }
            }
            .overlay { if m.files.isEmpty { Text(m.ready ? "Nothing here" : "Connect your phone to see its files").foregroundStyle(.secondary) } }
            .clipShape(RoundedRectangle(cornerRadius: 8))
        }
    }
}

struct AppPicker: View {
    @EnvironmentObject var m: Model
    @State private var search = ""
    @FocusState private var searching: Bool

    var body: some View {
        let apps = matchApps(m.appNames, search, recent: m.recentApps)
        VStack(alignment: .leading, spacing: 12) {
            Text("Open an app in its own window").font(.headline)
            TextField("Search apps", text: $search).textFieldStyle(.roundedBorder).focused($searching)
                .onSubmit { if let first = apps.first { m.openApp(first) } }
            List(apps, id: \.self) { p in
                HStack {
                    Button { m.openApp(p) } label: {
                        HStack {
                            Text(m.appName(p)).lineLimit(1)
                            Spacer()
                            if m.appWindows[p] != nil { Text("Open").foregroundStyle(.secondary) }
                            else if m.recentApps.contains(p) { Image(systemName: "clock").foregroundStyle(.secondary).accessibilityLabel("Recent") }
                        }.contentShape(Rectangle())
                    }.buttonStyle(.plain)
                    if m.appWindows[p] != nil { Button("Close") { m.closeApp(p) }.controlSize(.small) }
                }
            }
            .overlay {
                if apps.isEmpty { Text(m.loadingApps ? "Getting your apps from the phone…" : "No apps found").foregroundStyle(.secondary) }
            }
            .clipShape(RoundedRectangle(cornerRadius: 8))
            HStack {
                Button("Refresh list") { Task { await m.loadAppNames(again: true) } }.disabled(m.loadingApps || !m.ready)
                if m.loadingApps { ProgressView().controlSize(.small); Text("Updating, up to a minute…").font(.callout).foregroundStyle(.secondary) }
                Spacer()
                Button("Cancel") { m.choosingApp = false }.keyboardShortcut(.cancelAction)
            }
        }
        .padding(20).frame(width: 400, height: 480)
        .onAppear {
            searching = true
            // An open sheet otherwise makes macOS refuse to quit the app.
            DispatchQueue.main.async { NSApp.windows.filter(\.isSheet).forEach { $0.preventsApplicationTerminationWhenModal = false } }
        }
        .task { await m.loadAppNames() } // picks up newly installed apps
    }
}
