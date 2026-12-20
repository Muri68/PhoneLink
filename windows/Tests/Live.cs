using System.Collections.Concurrent;
using System.Diagnostics;
using PhoneLink;

/// <summary>Runs the real model against a real phone, on a Mac. It does everything the window does except draw.</summary>
static class Live
{
    /// <summary>Runs everything on one thread, as a window does.</summary>
    sealed class OneThread : SynchronizationContext
    {
        readonly BlockingCollection<(SendOrPostCallback, object?)> queue = [];
        public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));
        public void Run(Func<Task> work)
        {
            SetSynchronizationContext(this);
            var t = work();
            t.ContinueWith(_ => queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (d, state) in queue.GetConsumingEnumerable()) d(state);
            t.GetAwaiter().GetResult();
        }
    }

    sealed class FakePc(string folder) : IPlatform
    {
        public string Text = ""; public int Copies; public List<string> Notices = [], Revealed = [];
        public string Downloads => folder;
        public long ClipboardChange => Copies;
        public string? ReadClipboard() => Text;
        public void WriteClipboard(string t) { Text = t; Copies++; }
        public void CopyImage(string file) => Copies++;
        public bool CanNotify => true;
        public void Notify(string id, string title, string text) => Notices.Add(title);
        public void RemoveNotice(string id) => Notices.Add("removed");
        public void Reveal(string file) => Revealed.Add(file);
        public void BringToFront(Child window) { }
        static void Signal(Child c, string s) => Process.Start("/bin/kill", [s, c.Process.Id.ToString()]).WaitForExit();
        public void Close(Child window) => Signal(window, "-TERM");
        public void Interrupt(Child program) => Signal(program, "-INT");
    }

    public static int Run(string[] what)
    {
        int bad = 0;
        new OneThread().Run(async () =>
        {
            string folder = Directory.CreateTempSubdirectory("phonelink").FullName;
            var pc = new FakePc(folder);
            var settings = Settings.Load(Path.Combine(folder, "settings", "settings.json"));
            settings.Smooth = true; settings.Sound = what.Contains("sound"); settings.AlertsOn = what.Contains("alerts");
            settings.ScrcpyFolder = what.FirstOrDefault(w => w.Contains('/')) ?? ""; // to try another scrcpy
            var m = new Model(pc, settings);
            if (settings.ScrcpyFolder != "") { await m.FindScrcpy(); Console.WriteLine("scrcpy " + Tools.Version); }
            var clock = Stopwatch.StartNew();
            string last = "";
            m.PropertyChanged += (_, _) => { if (m.Status != last) Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0}  {last = m.Status}"); };
            async Task Wait(string name, Func<bool> ok, double seconds = 20)
            {
                var t = Stopwatch.StartNew();
                while (!ok() && t.Elapsed.TotalSeconds < seconds) await Task.Delay(50);
                if (!ok()) bad++;
                Console.WriteLine($"{(ok() ? "PASS" : "FAIL")}  {name} ({t.Elapsed.TotalSeconds:0.0} s)");
            }
            string serial = "";
            async Task<string> Phone(string command) => (await Runner.Run(Tools.Adb, ["-s", serial, "shell", command])).Text;
            _ = m.Run();
            await Wait("connects", () => m.Ready);
            if (!m.Ready) return;
            serial = m.Device!.Serial;
            await Wait("battery", () => m.Battery != null);
            await Wait("file list", () => m.Files.Count > 0);
            await Wait("clipboard connects", () => m.ClipboardState == "Active");
            if (what.Contains("apps"))
            {
                await m.LoadAppNames();
                await Wait($"app list ({m.AppNames.Count})", () => m.AppNames.Count > 20);
            }
            if (what.Contains("files"))
            {
                string name = "PhoneLink ₦ it's.txt", path = Path.Combine(folder, name);
                await File.WriteAllTextAsync(path, "hello from PhoneLink");
                await m.Send([path]); await m.Send([path]);
                m.Open(Model.Inbox);
                await Wait("sent twice without overwriting", () => m.Files.Count(f => f.Name.StartsWith("PhoneLink ₦ it's")) == 2);
                await m.Fetch(m.Files.First(f => f.Name == name));
                await Wait("got it back", () => pc.Revealed is [var r] && File.ReadAllText(r) == "hello from PhoneLink");
                await Phone("rm -f '/sdcard/Download/PhoneLink/PhoneLink ₦ it'\\''s.txt' '/sdcard/Download/PhoneLink/PhoneLink ₦ it'\\''s (2).txt'");
            }
            if (what.Contains("app"))
            {
                const string calculator = "com.coloros.calculator";
                m.OpenApp(calculator);
                string screens = "";
                await Wait("app window runs", () => m.IsOpen(calculator));
                for (int i = 0; i < 40 && !screens.Contains(calculator); i++) screens = await Phone("dumpsys activity activities | grep -E '^Display #|topResumedActivity=' | grep -A1 '^Display #[1-9]'");
                await Wait("app is on its own screen", () => screens.Contains(calculator), 0);
                if (what.Contains("sound")) await Task.Delay(4000);
                m.CloseApp(calculator);
                await Wait("app window closes", () => !m.IsOpen(calculator));
                await Wait("says so", () => m.Status.EndsWith("closed"));
            }
            if (what.Contains("alerts"))
            {
                await Wait("notifications connect", () => m.AlertsState == "Active");
                int before = pc.Notices.Count;
                string tag = "check" + Random.Shared.Next(); // a hidden one would stay hidden when posted again
                await Phone($"cmd notification post -S bigtext -t 'PhoneLink check' {tag} 'You can dismiss this'");
                await Wait("a new notification is shown", () => pc.Notices.Skip(before).Any(n => n.EndsWith("PhoneLink check")), 15);
                string key = $"0|com.android.shell|2020|{tag}|2000";
                await Phone($"cmd notification snooze --for 60000 {Names.Quote(key)}");
                await Wait("it goes away when the phone's does", () => pc.Notices[^1] == "removed", 15);
            }
            if (what.Contains("mirror"))
            {
                m.ToggleMirror();
                await Wait("mirror runs", () => m.Mirroring);
                await Task.Delay(3000);
                await Wait("and stays open", () => m.Mirroring, 0);
                m.ToggleMirror();
                await Wait("mirror closes", () => !m.Mirroring);
            }
            if (what.Contains("sound"))
            {
                const string calculator = "com.coloros.calculator";
                // Asks the phone whether its sound is being sent here, and the Mac whether it arrives.
                async Task<bool> Captured() => (await Phone("dumpsys media.audio_flinger | grep -cE '^ *Input device: .*REMOTE_SUBMIX'")) is not ("0" or "");
                async Task<string> Helper() => (await Runner.Run("/usr/bin/pgrep", ["-f", $"scrcpy --serial {serial} --no-video"])).Text;
                async Task<long> Received(string pid)
                {
                    var line = (await Runner.Run("/usr/bin/nettop", ["-P", "-x", "-L1", "-p", pid])).Text.Split('\n')[^1].Split(',');
                    return line.Length > 4 && long.TryParse(line[4], out var n) ? n : 0;
                }
                async Task<bool> Until(Func<Task<bool>> ok, double seconds = 12)
                {
                    var t = Stopwatch.StartNew();
                    while (t.Elapsed.TotalSeconds < seconds) { if (await ok()) return true; await Task.Delay(100); }
                    return false;
                }
                void Check(string name, bool ok) { if (!ok) bad++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}"); }
                m.OpenApp(calculator);
                Check("sound starts with an app window", await Until(async () => await Helper() != "" && await Captured()));
                string pid = await Helper();
                long start = await Received(pid);
                Check("sound arrives", await Until(async () => await Received(pid) > start + 10000));
                m.ToggleMirror();
                await Wait("mirror opens beside it", () => m.Mirroring);
                await Task.Delay(3000);
                m.CloseApp(calculator);
                await Wait("app window closes", () => !m.IsOpen(calculator));
                start = await Received(pid);
                Check("the same sound carries on through the mirror", await Until(async () => await Received(pid) > start + 10000) && await Helper() == pid && await Captured());
                m.Sound = false;
                Check("the sound switch stops it", await Until(async () => await Helper() == "" && !await Captured()));
                m.Sound = true;
                Check("and starts it again", await Until(async () => await Helper() != "" && await Captured()));
                m.ToggleMirror();
                await Wait("mirror closes", () => !m.Mirroring);
                Check("sound goes back to the phone", await Until(async () => await Helper() == "" && !await Captured()));
            }
            if (what.Contains("rotate"))
            {
                async Task<bool> Sideways() => (await Phone("dumpsys window displays | grep -o 'mCurrentRotation=ROTATION_[0-9]*' | head -1")) is var r && (r.EndsWith("_90") || r.EndsWith("_270"));
                bool turned = false;
                await m.Rotate();
                for (int i = 0; i < 30 && !turned; i++) turned = await Sideways();
                await Wait("turns to landscape", () => turned, 0);
                await m.RestoreRotation();
                for (int i = 0; i < 30 && turned; i++) turned = await Sideways();
                string auto = await Phone("settings get system accelerometer_rotation");
                await Wait("back to auto-rotate", () => !turned && auto == "1" && !m.RotationChanged, 0);
            }
            if (what.Contains("record"))
            {
                m.ToggleRecording();
                await Wait("recording starts", () => m.Status.StartsWith("Recording the phone"), 25);
                await Task.Delay(3000);
                m.ToggleRecording();
                await Wait("recording is saved", () => m.Status.StartsWith("Recording saved"));
                if (what.Contains("keep")) File.Copy(pc.Revealed[^1], Path.Combine(Path.GetTempPath(), "phonelink-live.mp4"), true);
            }
            await m.ShutDown();
            Console.WriteLine($"notices {pc.Notices.Count}");
            Directory.Delete(folder, true);
        });
        Console.WriteLine(bad == 0 ? "all live checks passed" : $"{bad} live checks failed");
        return bad == 0 ? 0 : 1;
    }
}
