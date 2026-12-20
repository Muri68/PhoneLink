using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using Forms = System.Windows.Forms;

// UiTest <PhoneLink.exe> <folder with the fake tools> <folder for pictures> [folder with the real scrcpy | installed]
// Presses PhoneLink's real buttons on Windows and checks what happens.
static class UiTest
{
    static int failed;
    static string pictures = "", state = "", data = "", exe = "";
    static readonly string Downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    static bool Wait(string what, Func<bool> ok, double seconds = 15)
    {
        var t = Stopwatch.StartNew();
        bool Check() { try { return ok(); } catch (Exception e) when (e is ElementNotAvailableException or IOException or ArgumentException or NullReferenceException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; } }
        bool good;
        while (!(good = Check()) && t.Elapsed.TotalSeconds < seconds) Thread.Sleep(50);
        if (!good) { failed++; Picture("failed-" + failed); }
        Console.WriteLine($"{(good ? "PASS" : "FAIL")}  {what} ({t.Elapsed.TotalSeconds:0.0} s){(good ? "" : "   status: " + Status())}");
        return good;
    }

    static void Picture(string name)
    {
        var b = Forms.SystemInformation.VirtualScreen;
        using var image = new System.Drawing.Bitmap(b.Width, b.Height);
        using (var g = System.Drawing.Graphics.FromImage(image)) g.CopyFromScreen(b.Location, System.Drawing.Point.Empty, b.Size);
        image.Save(Path.Combine(pictures, name + ".png"));
    }

    static AutomationElement? Window(string title) => AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.NameProperty, title));
    static AutomationElement? In(AutomationElement? w, AutomationProperty p, object v) => w?.FindFirst(TreeScope.Descendants, new PropertyCondition(p, v));
    static AutomationElement? App => Window("PhoneLink");
    static AutomationElement? Id(string id) => In(App, AutomationElement.AutomationIdProperty, id);
    static string Text(string id) => Id(id)?.Current.Name ?? "";
    static string Status() { try { return Text("StatusText"); } catch (Exception) { return "?"; } }
    static void Press(AutomationElement? e) => ((InvokePattern)e!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    static void Press(string id) { if (Wait($"  {id} can be pressed", () => Id(id)!.Current.IsEnabled)) Press(Id(id)); }
    static void Tick(string name) => ((TogglePattern)In(App, AutomationElement.NameProperty, name)!.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
    static string Log() { using var f = new FileStream(Path.Combine(state, "log.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return new StreamReader(f).ReadToEnd(); }
    static int Count(string s) => Log().Split(s).Length - 1;

    static Process Start(params string[] args)
    {
        var i = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in args) i.ArgumentList.Add(a);
        i.Environment["PHONELINK_DATA"] = data;
        return Process.Start(i)!;
    }

    static void Fresh(string scrcpyFolder)
    {
        if (Directory.Exists(data)) Directory.Delete(data, true);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { ScrcpyFolder = scrcpyFolder, ToldAboutTray = true }));
    }

    static void Quit(Process app)
    {
        Start("--quit").WaitForExit(10000);
        Wait("quits", () => app.HasExited);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, nint extra);
    static void OpenCentre() { keybd_event(0x5B, 0, 0, 0); keybd_event(0x4E, 0, 0, 0); keybd_event(0x4E, 0, 2, 0); keybd_event(0x5B, 0, 2, 0); Thread.Sleep(1500); }

    /// <summary>Looks in the banner or the notification centre, which are windows of Windows itself.</summary>
    static bool AnyWindowHas(string text) => AutomationElement.RootElement.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition).Cast<AutomationElement>()
        .Any(w => { try { return w.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, text)) != null; } catch (Exception) { return false; } });

    /// <summary>GitHub's computers have it on, which hides every banner.</summary>
    static void TurnOffDoNotDisturb()
    {
        OpenCentre();
        foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition))
            foreach (AutomationElement b in w.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
                try
                {
                    if (!b.Current.Name.Contains("disturb", StringComparison.OrdinalIgnoreCase)) continue;
                    Console.WriteLine($"      found \"{b.Current.Name}\"");
                    if (b.TryGetCurrentPattern(TogglePattern.Pattern, out var t)) { if (((TogglePattern)t).Current.ToggleState == ToggleState.On) ((TogglePattern)t).Toggle(); }
                    else Press(b);
                }
                catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException) { }
        Picture("4-do-not-disturb");
        OpenCentre();
    }

    static string NewestDownload(string pattern) => new DirectoryInfo(Downloads).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName ?? "";

    [STAThread]
    static int Main(string[] args)
    {
        (exe, string fake, pictures) = (Path.GetFullPath(args[0]), Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
        (state, data) = (Path.Combine(fake, "state"), Path.Combine(Path.GetTempPath(), "PhoneLinkTest"));
        Directory.CreateDirectory(pictures); Directory.CreateDirectory(Downloads);
        if (Directory.Exists(state)) Directory.Delete(state, true);
        Directory.CreateDirectory(state);
        void Phone(string file, string text) => File.WriteAllText(Path.Combine(state, file), text);

        Process app;
        if (args is [_, _, _, "installed"])
        {
            Console.WriteLine("---- with scrcpy installed by winget");
            Fresh("");
            app = Start();
            Wait("finds it by itself", () => Status().StartsWith("No phone"), 60);
            Picture("7-winget");
            Quit(app);
            return failed == 0 ? 0 : 1;
        }

        Console.WriteLine("---- with the stand-in phone");
        Phone("devices.txt", "TEST1 device model:Test_Phone\r\n");
        Fresh(fake);
        app = Start();
        if (!Wait("window opens", () => App != null, 60)) return 1;
        Wait("connects", () => Text("PhoneName") == "Test Phone");
        Wait("battery", () => Text("BatteryText") == "64%");
        Wait("files are listed", () => In(App, AutomationElement.NameProperty, "photo ₦ é.jpg") != null);
        Wait("clipboard connects", () => Text("ClipboardState") == "Active");
        Wait("notifications connect", () => Text("AlertsState") == "Active");
        Wait("the window fits on the screen", () => App!.Current.BoundingRectangle is var w && w.Top >= -8 && w.Bottom <= Forms.Screen.PrimaryScreen!.WorkingArea.Bottom + 8, 0);
        Picture("1-main");

        Phone("phone-clipboard.txt", "from phone ₦ é");
        Wait("phone to PC clipboard", () => Clipboard.GetText() == "from phone ₦ é");
        Clipboard.SetText("from PC ₦\r\nline 2");
        Wait("PC to phone clipboard", () => Count("clipboard from PC: from PC ₦<LF>line 2") == 1);
        var secret = new DataObject(DataFormats.UnicodeText, "my password");
        secret.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream([0, 0, 0, 0]));
        Clipboard.SetDataObject(secret, true);
        Thread.Sleep(1500);
        Clipboard.SetText("after the secret");
        Wait("the next copy is sent", () => Count("from PC: after the secret") == 1);
        Wait("a password is not sent", () => Count("my password") == 0, 0);
        Wait("text from the phone is not sent back", () => Count("from PC: from phone") == 0, 0);

        Press("MirrorButton");
        Wait("mirror window opens", () => Window("Test Phone") != null);
        Wait("sound starts after it", () => Count("--no-video --no-window") == 1);
        Wait("button says Stop", () => Text("MirrorButton") == "Stop mirroring");
        Picture("2-mirror");

        Press("AppButton");
        Wait("app list opens", () => Window("Open an app in its own window") != null || In(App, AutomationElement.NameProperty, "Open an app in its own window") != null);
        AutomationElement? Picker() => Window("Open an app in its own window") ?? In(App, AutomationElement.NameProperty, "Open an app in its own window");
        AutomationElement? InPicker(string id) => In(Picker(), AutomationElement.AutomationIdProperty, id);
        Wait("apps are listed", () => In(Picker(), AutomationElement.NameProperty, "WhatsApp") != null);
        Picture("3-apps");
        ((ValuePattern)InPicker("Search")!.GetCurrentPattern(ValuePattern.Pattern)).SetValue("calc");
        Wait("search narrows the list", () => In(Picker(), AutomationElement.NameProperty, "WhatsApp") == null && In(Picker(), AutomationElement.NameProperty, "Calculator") != null);
        InPicker("Search")!.SetFocus();
        Forms.SendKeys.SendWait("{ENTER}");
        Wait("the app's window opens", () => Window("Calculator") != null);
        Wait("on its own screen", () => Count("--new-display --start-app com.test.calculator") == 1);
        Press("MirrorButton");
        Wait("mirror closes properly", () => Count("window closed: Test Phone") == 1 && Window("Test Phone") == null);
        Wait("sound carries on", () => Process.GetProcessesByName("scrcpy").Length == 2, 2);
        Press("AppButton");
        Wait("Close is offered", () => InPicker("CloseButton") != null);
        Press(InPicker("CloseButton"));
        Wait("the app closes properly", () => Count("window closed: Calculator") == 1);
        Wait("sound stops with the last window", () => Process.GetProcessesByName("scrcpy").Length == 0);
        Wait("status says closed", () => Status() == "Calculator closed");
        Press(In(Picker(), AutomationElement.NameProperty, "Cancel"));

        for (int i = 1; i <= 2; i++) // twice: Ctrl+C must keep working for programs started later
        {
            Press("RecordButton");
            Wait($"recording {i} starts", () => Status().StartsWith("Recording the phone's screen"));
            Press("RecordButton");
            Wait($"recording {i} is finished properly", () => File.ReadAllText(NewestDownload("Phone recording*.mp4")) == "video finished" && Status() == "Recording saved to Downloads");
            Wait("  one try was enough", () => Count("--record") == i, 0);
            Thread.Sleep(1100); // the name has the time in it
        }

        Press("ScreenshotButton");
        Wait("screenshot is saved", () => NewestDownload("Phone 2*.png") != "" && Status().StartsWith("Screenshot saved"));
        Wait("screenshot is copied", () => Clipboard.ContainsImage());

        AutomationElement Row(string name) => TreeWalker.ControlViewWalker.GetParent(In(App, AutomationElement.NameProperty, name))!;
        Press(In(Row("12:30?.jpg"), AutomationElement.NameProperty, "Get"));
        Wait("a name Windows does not allow is changed", () => File.ReadAllText(Path.Combine(Downloads, "12_30_.jpg")) == "from the phone");

        Press("RotateButton");
        Wait("rotates", () => Status() == "Phone turned to landscape");
        Press("AutoRotateButton");
        Wait("back to auto-rotate", () => Status() == "Phone is back to its own rotation setting");

        TurnOffDoNotDisturb();
        Phone("notifications.txt", "NotificationRecord(0x1: pkg=com.whatsapp user=0)\n flags=0\n key=1\n when=1\n android.title=String (Amina)\n android.text=String (Hello from the test)\n mImportance=HIGH\n mIntercept=false\n");
        Wait("PhoneLink announces it", () => File.ReadAllText(Path.Combine(data, "notified.txt")) == "WhatsApp: Amina|Hello from the test\n");
        Wait("Windows shows it", () => AnyWindowHas("Hello from the test"), 6);
        Picture("4-notification");
        Tick("Sync clipboard both ways");
        Wait("clipboard can be turned off", () => Text("ClipboardState") == "Off");
        Phone("devices.txt", "");
        Wait("notices the phone is gone", () => Text("PhoneName") == "No phone");
        Wait("buttons are off without a phone", () => !Id("MirrorButton")!.Current.IsEnabled && !Id("AppButton")!.Current.IsEnabled);
        Picture("5-no-phone");

        Start().WaitForExit(10000);
        Wait("starting it twice keeps one", () => Process.GetProcessesByName("PhoneLink").Length == 1);
        ((WindowPattern)App!.GetCurrentPattern(WindowPattern.Pattern)).Close();
        Wait("closing hides it", () => App == null && !app.HasExited);
        Start().WaitForExit(10000);
        Wait("starting it again shows it", () => App != null);
        Phone("devices.txt", "TEST1 device model:Test_Phone\r\n");
        Wait("finds the phone again", () => Text("PhoneName") == "Test Phone");
        Press("MirrorButton");
        Wait("mirror opens", () => Window("Test Phone") != null);
        Quit(app);
        Wait("nothing is left running", () => Process.GetProcessesByName("scrcpy").Length + Process.GetProcessesByName("adb").Length == 0);
        Wait("no errors were logged", () => !File.Exists(Path.Combine(data, "errors.log")), 0);
        if (File.Exists(Path.Combine(data, "errors.log"))) Console.WriteLine(File.ReadAllText(Path.Combine(data, "errors.log")));
        Wait("settings were kept", () => File.ReadAllText(Path.Combine(data, "settings.json")).Contains("com.test.calculator"), 0);

        if (args.Length > 3)
        {
            Console.WriteLine("---- with the real scrcpy, without a phone");
            Fresh(Path.GetFullPath(args[3]));
            app = Start();
            Wait("the real adb and scrcpy start", () => Status().StartsWith("No phone"), 60);
            Picture("6-real-scrcpy");
            Quit(app);
        }
        else
        {
            Console.WriteLine("---- without scrcpy");
            Fresh("");
            app = Start();
            Wait("offers to install scrcpy", () => Id("InstallButton") is { Current.IsOffscreen: false } && Status().Contains("needs scrcpy"));
            Picture("6-needs-scrcpy");
            Quit(app);
        }
        Console.WriteLine(failed == 0 ? "all checks passed" : $"{failed} checks failed");
        return failed == 0 ? 0 : 1;
    }
}
