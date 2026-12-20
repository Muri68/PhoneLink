using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PhoneLink;

public sealed record PhoneFile(string Name, bool IsFolder);

/// <summary>What the model needs from the computer it runs on.</summary>
public interface IPlatform
{
    string Downloads { get; }
    /// <summary>Changes whenever something is copied.</summary>
    long ClipboardChange { get; }
    /// <summary>Copied text, or null if there is none or it is marked as secret.</summary>
    string? ReadClipboard();
    void WriteClipboard(string text);
    void CopyImage(string file);
    /// <summary>False when the user has turned PhoneLink's notifications off in the computer's settings.</summary>
    bool CanNotify { get; }
    void Notify(string id, string title, string text);
    void RemoveNotice(string id);
    void Reveal(string file);
    void BringToFront(Child window);
    /// <summary>Asks a program with a window to close.</summary>
    void Close(Child window);
    /// <summary>Sends Ctrl+C, so that scrcpy finishes the file it is recording.</summary>
    void Interrupt(Child program);
}

/// <summary>Everything PhoneLink does, without its window. Create and use it on one thread that has a
/// SynchronizationContext: every await below comes back to that thread, so nothing here needs a lock.</summary>
public sealed class Model : INotifyPropertyChanged
{
    public const string Inbox = "/sdcard/Download/PhoneLink";

    readonly IPlatform pc;
    readonly Settings settings;
    readonly SynchronizationContext ui;

    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>An empty name tells the window to read everything again.</summary>
    void Changed() => PropertyChanged?.Invoke(this, new(""));
    void Set<T>(ref T field, T value) { if (!EqualityComparer<T>.Default.Equals(field, value)) { field = value; Changed(); } }
    void Save() { settings.Save(); Changed(); }

    public Model(IPlatform platform, Settings saved)
    {
        (pc, settings) = (platform, saved);
        ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Create the model on the window's thread");
        lastChange = pc.ClipboardChange;
    }

    // ---- State shown in the window ----

    List<Device> devices = [];
    string? selected;
    string status = "Looking for your phone…", folder = "/sdcard/Download", alertsState = "Waiting";
    bool busy, clipboardLive, loadingApps, rotating, needsScrcpy;
    List<PhoneFile> files = [];
    Battery? battery;

    public IReadOnlyList<Device> Devices => devices;
    public Device? Device => devices.FirstOrDefault(d => d.Serial == selected);
    public bool Ready => Device?.Ready == true;
    public string Status { get => status; private set => Set(ref status, value); }
    public bool Busy { get => busy; private set => Set(ref busy, value); }
    public bool Idle => Ready && !busy;
    public bool NeedsScrcpy { get => needsScrcpy; private set => Set(ref needsScrcpy, value); }
    public Battery? Battery { get => battery; private set => Set(ref battery, value); }
    public IReadOnlyList<PhoneFile> Files => files;
    public string Folder => folder;
    public bool Mirroring => mirror != null;
    public bool Recording => recorder != null;
    public bool Rotating { get => rotating; private set => Set(ref rotating, value); }
    public bool RotationChanged => settings.SavedRotation != "";
    public bool LoadingApps { get => loadingApps; private set => Set(ref loadingApps, value); }
    public string AlertsState { get => alertsState; private set => Set(ref alertsState, value); }
    public string ClipboardState => !ClipboardOn ? "Off" : clipboardLive ? "Active" : "Waiting";
    public bool CanReconnect => !Ready && settings.WifiAddress != "";
    public IReadOnlyDictionary<string, string> AppNames => settings.AppNames;
    public IReadOnlyList<string> RecentApps => settings.RecentApps;
    public bool IsOpen(string package) => windows.ContainsKey(package);

    public bool AlertsOn { get => settings.AlertsOn; set { settings.AlertsOn = value; tracker = new(); Save(); UpdateAlerts(); } }
    public bool ClipboardOn { get => settings.ClipboardOn; set { settings.ClipboardOn = value; Save(); UpdateClipboard(); } }
    public bool ScreenOff { get => settings.ScreenOff; set { settings.ScreenOff = value; Save(); } }
    public bool OnTop { get => settings.OnTop; set { settings.OnTop = value; Save(); } }
    public bool Sound { get => settings.Sound; set { settings.Sound = value; Save(); UpdateSound(); } }
    public bool Smooth { get => settings.Smooth; set { settings.Smooth = value; Save(); } }

    public void Select(string serial)
    {
        if (serial == selected) return;
        selected = serial;
        files = [];
        Changed();
        Go(Refresh());
        Go(List());
    }

    Task<Result> Adb(string[] args, double timeout = 20, bool mergeErrors = true) =>
        Runner.Run(Tools.Adb, selected == null ? args : ["-s", selected, .. args], timeout, mergeErrors);
    Task<Result> Shell(string command, double timeout = 20, bool mergeErrors = true) => Adb(["shell", command], timeout, mergeErrors);

    /// <summary>Starts work without waiting for it. An unexpected error reaches the window's error log instead of vanishing.</summary>
    public static async void Go(Task? work) { if (work != null) await work; }

    static async Task After(double seconds, Action then) { await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, seconds))); then(); }

    // ---- Connection ----

    bool refreshing, firstCheck = true, quitting;
    DateTime nextAutoConnect, nextBattery;

    /// <summary>Looks for the phone every 3 seconds and at the clipboard every half second.</summary>
    public async Task Run()
    {
        while (!quitting)
        {
            Go(Refresh());
            for (int i = 0; i < 6 && !quitting; i++) { CheckClipboard(); await Task.Delay(500); }
        }
    }

    /// <summary>Finds scrcpy again, after it was installed or a folder was chosen.</summary>
    public async Task FindScrcpy(string? chosen = null)
    {
        if (chosen != null)
        {
            if (!Tools.Find(chosen) || Path.GetDirectoryName(Tools.Scrcpy) != Path.TrimEndingDirectorySeparator(chosen))
            { Status = "That folder does not have both scrcpy and scrcpy-server in it."; return; }
            settings.ScrcpyFolder = chosen;
            Save();
        }
        Tools.Find(settings.ScrcpyFolder);
        await Prepare();
    }

    async Task<bool> Prepare()
    {
        if (!Tools.Installed && !Tools.Find(settings.ScrcpyFolder))
        {
            NeedsScrcpy = true;
            Status = "PhoneLink needs scrcpy, a free program that shows the phone's screen.";
            return false;
        }
        if (Tools.Version == "")
        {
            await Runner.StartAdb();
            await Tools.ReadVersion();
            if (Tools.Version == "") { NeedsScrcpy = true; Status = "scrcpy was found but does not start: " + Tools.Scrcpy; return false; }
        }
        if (Tools.TooOld)
        {
            NeedsScrcpy = true;
            Status = $"scrcpy {Tools.Version} is too old. PhoneLink needs {Tools.Oldest} or later.";
            return false;
        }
        NeedsScrcpy = false;
        return true;
    }

    public async Task Refresh()
    {
        if (refreshing || quitting) return;
        refreshing = true;
        try
        {
            if (!await Prepare()) { Tools.Find(settings.ScrcpyFolder); return; }
            var found = Device.Usable(Device.Parse((await Runner.Run(Tools.Adb, ["devices", "-l"])).Text));
            if (firstCheck || !found.SequenceEqual(devices))
            {
                firstCheck = false;
                var (wasReady, previous) = (Ready, selected);
                devices = found;
                if (!Ready) selected = (found.Find(d => d.Ready && !d.IsWireless) ?? found.Find(d => d.Ready) ?? found.FirstOrDefault())?.Serial;
                if (!Ready) files = [];
                Changed();
                switch (Device?.State)
                {
                    case null: Status = "No phone. Plug it in with USB debugging on, or reconnect over Wi-Fi."; break;
                    case "unauthorized": Status = "Unlock the phone and tap Allow on the USB debugging prompt."; break;
                    case "offline": Status = "The phone is offline. Reconnect it."; break;
                    // Falling back from Wi-Fi to USB (or the reverse) is a new connection too.
                    case var _ when !wasReady || selected != previous:
                        Status = $"Connected to {Device!.Model}";
                        if (mirror == null) await RestoreRotation();
                        await List();
                        break;
                }
            }
            UpdateClipboard();
            UpdateAlerts();
            UpdateSound();
            if (!Ready) { Battery = null; nextBattery = default; }
            else if (DateTime.UtcNow > nextBattery) { nextBattery = DateTime.UtcNow.AddMinutes(1); Go(CheckBattery()); }
            if (!Ready && !Busy && settings.WifiAddress != "" && DateTime.UtcNow > nextAutoConnect)
            {
                nextAutoConnect = DateTime.UtcNow.AddSeconds(8);
                Go(AutoConnect());
            }
        }
        finally { refreshing = false; }
    }

    async Task Working(Func<Task> work)
    {
        Busy = true;
        try { await work(); } finally { Busy = false; }
    }

    /// <summary>Quietly reconnects, but only when our own phone is announcing itself.</summary>
    async Task AutoConnect()
    {
        if (!await FindPhone() || Ready || Busy || settings.WifiAddress == "") return;
        await Working(async () => { if (await Connect(1, quiet: true)) Status = "Reconnected over Wi-Fi"; });
    }

    async Task<bool> FindPhone()
    {
        var found = Names.WirelessAddress(settings.WifiSerial, (await Runner.Run(Tools.Adb, ["mdns", "services"], 8)).Text);
        if (found == null || settings.WifiAddress == "") return false;
        SetAddress(found);
        return true;
    }

    void SetAddress(string address)
    {
        string old = settings.WifiAddress;
        if (old == address) return;
        settings.WifiAddress = address;
        Save();
        if (old != "") Go(Runner.Run(Tools.Adb, ["disconnect", old], 8));
    }

    public async Task GoWireless()
    {
        if (!Ready || Device is not { IsWireless: false } d) return;
        await Working(async () =>
        {
            var m = Regex.Match((await Shell("ip -f inet addr show wlan0")).Text, @"inet ((\d+\.){3}\d+)");
            if (!m.Success) { Status = "The phone has no Wi-Fi address. Join the same Wi-Fi as this computer."; return; }
            SetAddress(m.Groups[1].Value + ":5555");
            settings.WifiSerial = d.Serial;
            Save();
            var t = await Adb(["tcpip", "5555"]);
            if (!t.Ok) { Status = t.Tail; return; }
            if (await Connect(10)) Status = "Wi-Fi is ready. You can unplug the cable.";
        });
    }

    public Task Reconnect() => Working(async () =>
    {
        await FindPhone();
        if (await Connect(2)) Status = "Connected over Wi-Fi";
    });

    async Task<bool> Connect(int tries, bool quiet = false)
    {
        string last = "", address = settings.WifiAddress;
        // adb reports "already connected" even for a dead entry, so drop it and check for a real answer.
        await Runner.Run(Tools.Adb, ["disconnect", address], 8);
        for (int i = 0; i < tries; i++)
        {
            last = (await Runner.Run(Tools.Adb, ["connect", address], 8)).Text;
            if (last.Contains("connected to") && (await Runner.Run(Tools.Adb, ["-s", address, "get-state"], 8)).Text == "device")
            {
                while (refreshing) await Task.Delay(50);
                await Refresh();
                return true;
            }
            await Task.Delay(500);
        }
        if (!quiet) Status = $"Wi-Fi connection failed. Check the phone is on this Wi-Fi, or plug in the cable and press Go wireless again. ({last})";
        return false;
    }

    public Task TurnOffWireless() => Working(async () =>
    {
        string address = Device?.Serial ?? settings.WifiAddress;
        var r = await Adb(["usb"]);
        if (!r.Ok) { Status = r.Tail; return; }
        await Runner.Run(Tools.Adb, ["disconnect", address], 8);
        settings.WifiAddress = "";
        Save();
        Status = "Wi-Fi access is off. Use the cable to connect again.";
    });

    // ---- Mirroring ----

    Child? mirror, soundPlayer;
    bool stoppingMirror;
    readonly Dictionary<string, Child> windows = [];
    readonly HashSet<string> closing = [];
    DateTime? soundAfter;
    int soundFailures;

    /// <summary>Options shared by the mirror and the app windows. The sound has its own scrcpy.</summary>
    List<string> WindowOptions(string title)
    {
        // --stay-awake only works while charging; --keep-active also works on battery.
        List<string> a = ["--serial", Device!.Serial, "--window-title", title, "--keep-active", "--no-audio", "--push-target", Inbox + "/"];
        if (OnTop) a.Add("--always-on-top");
        if (Smooth) a.AddRange(["--max-size", "1024", "--video-bit-rate", "4M"]);
        if (ClipboardOn) a.Add("--no-clipboard-autosync"); // PhoneLink already does it
        return a;
    }

    Child? Start(IEnumerable<string> args)
    {
        try { return Child.Start(Tools.Scrcpy, args); }
        catch (Win32Exception e) { Status = "scrcpy could not start: " + e.Message; return null; }
    }

    static bool Early(DateTime started) => DateTime.UtcNow - started < TimeSpan.FromSeconds(10);

    public void ToggleMirror()
    {
        if (mirror != null) { stoppingMirror = true; Go(Stop(mirror)); }
        else Go(Mirror(1));
    }

    async Task Mirror(int attempt)
    {
        if (!Ready) return;
        var a = WindowOptions(Device!.Model);
        if (ScreenOff) a.Add("--turn-screen-off");
        var started = DateTime.UtcNow;
        if (Start(a) is not { } p) return;
        mirror = p;
        Changed();
        UpdateSound();
        await p.Exited;
        mirror = null;
        bool failed = p.ExitCode != 0 && !stoppingMirror;
        stoppingMirror = false;
        Changed();
        if (quitting) return;
        // Two scrcpys starting at the same moment can trip each other up (see Apps.List).
        if (failed && Ready && attempt < 3 && Early(started)) { Go(Mirror(attempt + 1)); return; }
        UpdateSound();
        await RestoreRotation();
        if (failed) Status = "Mirroring stopped. " + (p.Problem ?? $"(scrcpy code {p.ExitCode})");
    }

    /// <summary>The phone's sound is one stream and scrcpy cannot hand it from one window to another,
    /// so it has its own scrcpy that runs for as long as any window is open.</summary>
    void UpdateSound()
    {
        if (!Sound || !Ready || quitting || (mirror == null && windows.Count == 0))
        {
            soundFailures = 0; soundAfter = null;
            if (soundPlayer is { } old) { soundPlayer = null; old.Kill(); }
            return;
        }
        if (soundPlayer != null || soundFailures >= 4) return;
        soundAfter ??= DateTime.UtcNow.AddSeconds(1.5); // let the window start first
        double wait = (soundAfter.Value - DateTime.UtcNow).TotalSeconds;
        if (wait > 0) Go(After(wait + 0.05, UpdateSound));
        else Go(PlaySound());
    }

    async Task PlaySound()
    {
        var started = DateTime.UtcNow;
        if (Start(["--serial", Device!.Serial, "--no-video", "--no-window", "--no-control"]) is not { } p) { soundFailures = 4; return; }
        soundPlayer = p;
        await p.Exited;
        if (soundPlayer != p) return;
        soundPlayer = null;
        soundFailures = Early(started) ? soundFailures + 1 : 0;
        soundAfter = DateTime.UtcNow.AddSeconds(1);
        if (soundFailures == 4) Status = "The phone's sound could not be played here. Close the windows and try again.";
        UpdateSound();
    }

    async Task Stop(Child p)
    {
        pc.Close(p);
        await Task.WhenAny(p.Exited, Task.Delay(1000));
        if (p.Running) p.Kill();
    }

    // ---- Apps in their own window ----

    bool loadedNames;

    public string AppName(string package) => settings.AppNames.GetValueOrDefault(package)
        ?? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(package.Split('.')[^1]);

    /// <summary>Runs one app on an extra screen that exists only while its window is open,
    /// so the phone's own screen stays free for something else.</summary>
    public void OpenApp(string package)
    {
        if (windows.TryGetValue(package, out var open)) pc.BringToFront(open);
        else Go(OpenApp(package, 1));
    }

    async Task OpenApp(string package, int attempt)
    {
        if (!Ready) { Status = "The phone is not connected"; return; }
        string name = AppName(package);
        var started = DateTime.UtcNow;
        if (Start([.. WindowOptions(name), "--new-display", "--start-app", package,
                   "--no-vd-system-decorations", "--display-ime-policy=local"]) is not { } p) return;
        windows[package] = p;
        settings.RecentApps = [.. settings.RecentApps.Where(x => x != package).Prepend(package).Take(5)];
        Save();
        Status = $"Opening {name} in its own window";
        UpdateSound();
        await p.Exited;
        windows.Remove(package);
        bool failed = p.ExitCode != 0 && !closing.Remove(package);
        closing.Remove(package);
        Changed();
        if (quitting) return;
        if (failed && Ready && attempt < 3 && Early(started)) { Go(OpenApp(package, attempt + 1)); return; }
        UpdateSound();
        Status = failed ? $"{name} closed unexpectedly. Check the phone is connected and try again." : $"{name} closed";
    }

    public void CloseApp(string package)
    {
        if (windows.TryGetValue(package, out var p) && closing.Add(package)) Go(Stop(p));
    }

    /// <summary>Once per run is enough, unless it fails or the user asks again.</summary>
    public async Task LoadAppNames(bool again = false)
    {
        if (LoadingApps || (loadedNames && !again) || !Ready) return;
        LoadingApps = true;
        try
        {
            var found = await Apps.List(selected!);
            if (found.Count == 0) return;
            loadedNames = true;
            settings.AppNames = found; // replaced, so removed apps go away
            Save();
        }
        finally { LoadingApps = false; }
    }

    // ---- Recording ----

    Child? recorder;
    string recordingFile = "";
    int recordingTry;
    bool recordingStopped;

    /// <summary>Records in its own scrcpy, so it works with or without the mirror and neither stops the other.</summary>
    public void ToggleRecording()
    {
        if (recorder != null) { recordingStopped = true; Status = "Finishing the recording…"; pc.Interrupt(recorder); return; }
        recordingStopped = false;
        Go(Record(1));
    }

    static long Size(string file) { var f = new FileInfo(file); return f.Exists ? f.Length : 0; }

    async Task Record(int attempt)
    {
        if (!Ready) { Status = "Recording failed: the phone is not connected"; return; }
        recordingFile = Path.Combine(Path.GetTempPath(), $"Phone recording {Stamp()}.mp4");
        // Sound is copied, so the phone keeps playing it. Most players expect AAC rather than Opus in MP4.
        List<string> a = ["--serial", Device!.Serial, "--no-window", "--no-playback", "--keep-active", "--no-clipboard-autosync",
            "--audio-source=playback", "--audio-dup", "--audio-codec=aac",
            "--capture-orientation=@", // many players cannot show a video whose shape changes when the phone turns
            "--record", recordingFile];
        if (Smooth) a.AddRange(["--max-size", "1024", "--video-bit-rate", "4M"]);
        if (attempt == 3) a.Add("--no-audio");
        if (Start(a) is not { } p) return;
        recorder = p; recordingTry = attempt;
        Changed();
        Status = "Starting to record…";
        Go(WatchStart(p));
        await p.Exited;
        FinishRecording(p);
    }

    /// <summary>scrcpy writes nothing until both picture and sound arrive, and now and then one never does.
    /// Starting again cures that, so stop it here and let FinishRecording retry.</summary>
    async Task WatchStart(Child p)
    {
        var end = DateTime.UtcNow.AddSeconds(6);
        while (recorder == p && !recordingStopped)
        {
            if (Size(recordingFile) > 0)
            {
                Status = recordingTry == 3 ? "Recording the phone's screen, without sound…" : "Recording the phone's screen…";
                return;
            }
            if (DateTime.UtcNow > end)
            {
                pc.Interrupt(p);
                await Task.WhenAny(p.Exited, Task.Delay(3000));
                if (p.Running) p.Kill();
                return;
            }
            await Task.Delay(200);
        }
    }

    /// <summary>Moves the finished video to Downloads. Also called when quitting, so it may run only once.</summary>
    void FinishRecording(Child p)
    {
        if (recorder != p) return;
        recorder = null;
        Changed();
        if (Size(recordingFile) == 0)
        {
            try { File.Delete(recordingFile); } catch (IOException) { }
            if (recordingStopped) Status = "Stopped before anything was recorded";
            else if (Ready && recordingTry < 3 && !quitting) Go(Record(recordingTry + 1));
            else Status = "Recording failed. " + (p.Problem ?? $"(scrcpy code {p.ExitCode})");
            return;
        }
        string dest = FreeDownload(Path.GetFileName(recordingFile));
        try
        {
            File.Move(recordingFile, dest);
            Status = p.ExitCode == 0 ? "Recording saved to Downloads" + (recordingTry == 3 ? ", without sound" : "")
                : "The phone disconnected. The recording up to then is in Downloads.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            dest = recordingFile;
            Status = "Could not save to Downloads, so the recording is shown where it is. Move it somewhere safe.";
        }
        if (!quitting) pc.Reveal(dest);
    }

    // ---- Battery ----

    bool lowWarned;

    async Task CheckBattery()
    {
        if (Battery.Parse((await Shell("dumpsys battery")).Text) is not { } b || !Ready) return;
        Battery = b;
        if (b.Charging || b.Level > 25) lowWarned = false;
        if (b.Level > 20 || b.Charging || lowWarned) return;
        lowWarned = true;
        pc.Notify("battery", "Phone battery is low", $"{b.Level}% left. Plug in your phone.");
    }

    // ---- Phone notifications ----

    Child? watcher;
    string? watched;
    NotificationTracker tracker = new();
    DateTime alertsRetryAfter;
    bool checking, checkAgain;

    void UpdateAlerts()
    {
        string? want = AlertsOn && Ready && !quitting ? selected : null;
        if (watcher != null && watched != want) { var old = watcher; watcher = null; old.Kill(); }
        if (!AlertsOn) { AlertsState = "Off"; return; }
        if (want == null) { AlertsState = "Waiting"; return; }
        if (watcher == null && DateTime.UtcNow > alertsRetryAfter) Go(WatchNotifications(want));
    }

    /// <summary>Follows the phone's event log, which says when a notification is posted or removed.
    /// Only the fact that something happened is used, so nothing has to be polled.</summary>
    async Task WatchNotifications(string serial)
    {
        AlertsState = "Waiting";
        Child p;
        try
        {
            p = Child.Start(Tools.Adb, ["-s", serial, "shell",
                // "canceled" is what dismissing one by hand is called; "cancel" is an app taking its own back.
                "logcat -b events -T 1 -s notification_enqueue:I notification_cancel:I notification_canceled:I notification_cancel_all:I"],
                () => ui.Post(_ => { if (watcher != null && watched == serial) Go(CheckNotifications()); }, null));
        }
        catch (Win32Exception) { alertsRetryAfter = DateTime.UtcNow.AddSeconds(5); return; }
        (watcher, watched) = (p, serial);
        if (settings.AppNames.Count == 0) Go(LoadAppNames());
        Go(CheckNotifications()); // what is there now, or what was missed while disconnected
        await p.Exited;
        if (watcher != p) return;
        watcher = null;
        AlertsState = "Waiting";
        alertsRetryAfter = DateTime.UtcNow.AddSeconds(5);
    }

    /// <summary>One look at a time, at most every 2 seconds, and always one more after the latest event.</summary>
    async Task CheckNotifications()
    {
        checkAgain = true;
        if (checking) return;
        checking = true;
        try
        {
            while (checkAgain && watcher is { } w)
            {
                checkAgain = false;
                await Task.Delay(300); // apps often post several at once
                var r = await Shell(PhoneNotification.Command, mergeErrors: false);
                if (watcher != w) continue;
                if (PhoneNotification.Parse(r.Text) is { } now)
                {
                    AlertsState = pc.CanNotify ? "Active" : "Blocked in this computer's settings";
                    var (fresh, gone) = tracker.Update(now);
                    foreach (var key in gone) pc.RemoveNotice(key);
                    foreach (var n in fresh)
                    {
                        if (!settings.AppNames.ContainsKey(n.Package)) Go(LoadAppNames());
                        string app = AppName(n.Package);
                        pc.Notify(n.Key, n.Title == "" || n.Title == app ? app : $"{app}: {n.Title}", n.Text);
                    }
                }
                await Task.Delay(1700);
            }
        }
        finally { checking = false; }
    }

    /// <summary>Clicking a notification shows the phone.</summary>
    public void ShowPhone() { if (mirror == null) Go(Mirror(1)); else pc.BringToFront(mirror); }

    // ---- Rotation ----

    /// <summary>Turns the phone between portrait and landscape. Apps that insist on one orientation ignore a plain
    /// lock, so fixed-to-user-rotation is needed as well. The settings are written directly: quick
    /// "wm user-rotation" calls race each other on some phones and can leave auto-rotate off.</summary>
    public async Task Rotate()
    {
        if (!Ready || Rotating) return;
        Rotating = true;
        try
        {
            string now = (await Shell("dumpsys window displays | grep -o 'mCurrentRotation=ROTATION_[0-9]*'")).Text;
            bool sideways = now.Contains("ROTATION_90") || now.Contains("ROTATION_270");
            if (settings.SavedRotation == "")
            {
                string mode = (await Shell("wm user-rotation")).Text;
                settings.SavedRotation = Regex.IsMatch(mode, "^lock [0-3]$") ? mode : "free";
                Save();
            }
            var r = await Shell($"wm fixed-to-user-rotation enabled && settings put system user_rotation {(sideways ? 0 : 1)} && settings put system accelerometer_rotation 0");
            Status = !r.Ok ? "Could not rotate: " + r.Tail : sideways ? "Phone turned to portrait" : "Phone turned to landscape";
        }
        finally { Rotating = false; }
    }

    /// <summary>Waits for the phone to be upright before releasing it: one lying flat would
    /// otherwise stay in landscape once auto-rotate is back. Android may write its own value over auto-rotate
    /// when released in the middle of a turn, so that is checked and set again.</summary>
    string RestoreCommand
    {
        get
        {
            bool locked = settings.SavedRotation.StartsWith("lock ");
            int turn = locked ? settings.SavedRotation[^1] - '0' : 0, auto = locked ? 0 : 1;
            return $"settings put system user_rotation {turn} && {{ i=0; while [ $i -lt 25 ]; do "
                + $"[ \"$(dumpsys window displays | grep -o 'mCurrentRotation=ROTATION_[0-9]*')\" = mCurrentRotation=ROTATION_{turn * 90} ] && break; "
                + "sleep 0.1; i=$((i+1)); done; wm fixed-to-user-rotation default; } "
                + $"&& {{ i=0; while [ $i -lt 10 ]; do settings put system accelerometer_rotation {auto}; sleep 0.3; "
                + $"[ \"$(settings get system accelerometer_rotation)\" = {auto} ] && break; i=$((i+1)); done; "
                + $"[ \"$(settings get system accelerometer_rotation)\" = {auto} ]; }}";
        }
    }

    public async Task RestoreRotation()
    {
        while (Rotating) await Task.Delay(50);
        if (!Ready || settings.SavedRotation == "") return;
        Rotating = true;
        try
        {
            if (!(await Shell(RestoreCommand)).Ok) return;
            settings.SavedRotation = "";
            Save();
            Status = "Phone is back to its own rotation setting";
        }
        finally { Rotating = false; }
    }

    // ---- Clipboard ----

    ClipboardSession? session;
    DateTime clipboardRetryAfter;
    string? clipboardError; // shown until the clipboard works again
    long lastChange;

    void UpdateClipboard()
    {
        string? want = ClipboardOn && Ready && !quitting ? selected : null;
        if (session is { } s && s.Serial != want) { session = null; clipboardLive = false; s.Stop(); Changed(); }
        if (session == null && want != null && DateTime.UtcNow > clipboardRetryAfter) Go(SyncClipboard(want));
    }

    async Task SyncClipboard(string serial)
    {
        var s = session = new ClipboardSession(serial);
        lastChange = pc.ClipboardChange; // only send what is copied from now on
        string? error = await s.Run(
            () => ui.Post(_ =>
            {
                if (session != s) return;
                clipboardLive = true;
                if (clipboardError != null && Status == clipboardError && Device != null) Status = $"Connected to {Device.Model}";
                clipboardError = null;
                Changed();
            }, null),
            text => ui.Post(_ =>
            {
                if (session != s || pc.ReadClipboard() is { } mine && Plain(mine) == Plain(text)) return;
                pc.WriteClipboard(text);
                lastChange = pc.ClipboardChange;
            }, null));
        if (session != s) return;
        session = null; clipboardLive = false;
        clipboardRetryAfter = DateTime.UtcNow.AddSeconds(10);
        if (error != null && Ready) Status = clipboardError = error;
        Changed();
    }

    /// <summary>Windows ends lines with two characters, phones with one.</summary>
    static string Plain(string s) => s.Replace("\r\n", "\n");

    void CheckClipboard()
    {
        if (pc.ClipboardChange is var now && now == lastChange) return;
        lastChange = now;
        if (clipboardLive && pc.ReadClipboard() is { Length: > 0 } text) Go(session?.Send(Plain(text)));
    }

    // ---- Files ----

    public async Task Send(IReadOnlyList<string> paths)
    {
        if (!Ready || Busy || paths.Count == 0) return;
        await Working(async () =>
        {
            await Shell("mkdir -p " + Names.Quote(Inbox));
            // Phone storage ignores capital letters, so A.jpg and a.jpg are the same file.
            var taken = new HashSet<string>((await Shell("ls -1A " + Names.Quote(Inbox))).Text.Split('\n').Select(l => l.Trim()), StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                string original = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                Status = $"Sending {original}…";
                string name = Names.Free(original, taken.Contains), target = Inbox + "/" + name;
                var r = await Adb(["push", path, target], 3600);
                if (!r.Ok) { Status = $"Could not send {name}: {r.Tail}"; return; }
                taken.Add(name);
                // Ask Android to index it, so pictures show up in the gallery.
                string uri = "file://" + string.Join('/', target.Split('/').Select(Uri.EscapeDataString));
                await Shell("am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d " + Names.Quote(uri));
            }
            Status = $"Sent {paths.Count} item{(paths.Count == 1 ? "" : "s")} to Download/PhoneLink";
            await List();
        });
    }

    public async Task List()
    {
        if (!Ready) return;
        string asked = folder;
        var r = await Shell("ls -1tp " + Names.Quote(asked + "/"), mergeErrors: false);
        if (asked != folder) return;
        files = [.. r.Text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l != "")
            .Select(l => l.EndsWith('/') ? new PhoneFile(l[..^1], true) : new PhoneFile(l, false))];
        Changed();
    }

    public void Open(string path) { folder = path; files = []; Changed(); Go(List()); }
    public void Up() { if (folder != "/sdcard") Open(folder[..folder.LastIndexOf('/')]); }

    string FreeDownload(string name) => Path.Combine(pc.Downloads, Names.Free(Names.Safe(name), n => Path.Exists(Path.Combine(pc.Downloads, n))));

    public async Task Fetch(PhoneFile f)
    {
        if (!Ready || Busy) return;
        await Working(async () =>
        {
            Status = $"Getting {f.Name}…";
            string dest = FreeDownload(f.Name);
            var r = await Adb(["pull", "-a", folder + "/" + f.Name, dest], 3600);
            Status = r.Ok ? $"Saved {Path.GetFileName(dest)} to Downloads" : $"Could not get {f.Name}: {r.Tail}";
            if (r.Ok) pc.Reveal(dest);
        });
    }

    static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture);

    public async Task Screenshot()
    {
        if (!Ready || Busy) return;
        await Working(async () =>
        {
            var r = await Adb(["exec-out", "screencap", "-p"], mergeErrors: false);
            if (!r.Ok || !r.Data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G'])) { Status = "Screenshot failed"; return; }
            string dest = FreeDownload($"Phone {Stamp()}.png");
            try
            {
                await File.WriteAllBytesAsync(dest, r.Data);
                pc.CopyImage(dest);
                Status = "Screenshot saved to Downloads and copied";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = e.Message; }
        });
    }

    // ---- Quitting ----

    /// <summary>Finishes a recording, closes every window and gives the phone its own rotation back.</summary>
    public async Task ShutDown()
    {
        if (quitting) return;
        quitting = true;
        UpdateAlerts(); UpdateClipboard(); UpdateSound();
        if (recorder is { } r) // the video is only playable once scrcpy has finished the file
        {
            recordingStopped = true;
            pc.Interrupt(r);
            await Task.WhenAny(r.Exited, Task.Delay(8000));
            if (r.Running) { r.Kill(); await Task.WhenAny(r.Exited, Task.Delay(1000)); }
            if (!r.Running) FinishRecording(r);
        }
        stoppingMirror = true;
        await Task.WhenAll(windows.Values.Append(mirror).OfType<Child>().ToList().Select(Stop));
        if (Ready && settings.SavedRotation != "" && (await Shell(RestoreCommand, 8)).Ok) { settings.SavedRotation = ""; Save(); }
    }
}
