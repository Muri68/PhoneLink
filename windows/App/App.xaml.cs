using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace PhoneLink;

public partial class App : Application
{
    Mutex? only;
    EventWaitHandle? showAgain;
    Forms.NotifyIcon? tray;
    MainWindow? window;
    Model? model;
    Settings? settings;
    bool quitting;

    /// <summary>Tests use a folder of their own so that they never touch the user's settings.</summary>
    static string Folder => Environment.GetEnvironmentVariable("PHONELINK_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneLink");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        only = new Mutex(true, @"Local\PhoneLink", out bool first);
        showAgain = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PhoneLink.Show");
        var quitNow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PhoneLink.Quit");
        bool quit = e.Args.Contains("--quit");
        if (!first || quit) { if (!first) (quit ? quitNow : showAgain).Set(); Shutdown(); return; } // already running: tell that one
        ThreadPool.RegisterWaitForSingleObject(quitNow, (_, _) => Dispatcher.BeginInvoke(() => _ = Quit()), null, -1, true);
        ThreadPool.RegisterWaitForSingleObject(showAgain, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, -1, false);

        DispatcherUnhandledException += (_, x) =>
        {
            try { File.AppendAllText(Path.Combine(Folder, "errors.log"), $"{DateTime.Now:s} {x.Exception}\n\n"); } catch (IOException) { }
            x.Handled = true;
        };
        settings = Settings.Load(Path.Combine(Folder, "settings.json"));
        model = new Model(new WindowsPlatform(Notify), settings);
        window = new MainWindow(model);
        MainWindow = window;
        window.Closing += (_, c) =>
        {
            if (quitting) return;
            c.Cancel = true; // keep syncing in the background, like the Mac app
            window.Hide();
            if (settings.ToldAboutTray) return;
            settings.ToldAboutTray = true; settings.Save();
            Notify("PhoneLink is still running", "Find it next to the clock. Right-click its icon to quit.");
        };
        MakeTray();
        SessionEnding += (_, _) => _ = model.ShutDown();
        if (!e.Args.Contains("--hidden")) window.Show();
        _ = model.Run();
    }

    void ShowWindow()
    {
        window!.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    bool trayNews; // what clicking the current message should do

    void Notify(string title, string text)
    {
        trayNews = !title.StartsWith("PhoneLink");
        static string Cut(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
        if (Environment.GetEnvironmentVariable("PHONELINK_DATA") != null) File.AppendAllText(Path.Combine(Folder, "notified.txt"), $"{title}|{text}\n"); // for UiTest
        tray?.ShowBalloonTip(5000, Cut(title, 63), Cut(text == "" ? " " : text, 255), Forms.ToolTipIcon.None);
    }

    void MakeTray()
    {
        using var icon = GetResourceStream(new Uri("pack://application:,,,/PhoneLink.ico")).Stream;
        tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(icon, Forms.SystemInformation.SmallIconSize), Text = "PhoneLink", Visible = true };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
        tray.BalloonTipClicked += (_, _) => { if (trayNews) model!.ShowPhone(); else ShowWindow(); };
        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, e) => { e.Cancel = false; FillMenu(menu); };
        menu.Items.Add(""); // an empty menu would never open
        tray.ContextMenuStrip = menu;
    }

    void FillMenu(Forms.ContextMenuStrip menu)
    {
        var m = model!;
        menu.Items.Clear();
        Forms.ToolStripMenuItem Item(string text, Action act, bool enabled = true, bool tick = false)
        {
            var i = new Forms.ToolStripMenuItem(text.Replace("&", "&&")) { Enabled = enabled, Checked = tick };
            i.Click += (_, _) => act();
            return i;
        }
        void Add(Forms.ToolStripItem i) => menu.Items.Add(i);
        Add(Item(m.Ready ? m.Device!.Model + (m.Battery is { } b ? $" – {b.Level}%{(b.Charging ? ", charging" : "")}" : "") : "No phone connected", () => { }, false));
        Add(new Forms.ToolStripSeparator());
        Add(Item(m.Mirroring ? "Stop mirroring" : "Mirror phone", m.ToggleMirror, m.Ready || m.Mirroring));
        var apps = new Forms.ToolStripMenuItem("Open app in its own window") { Enabled = m.Ready };
        foreach (var p in m.RecentApps) apps.DropDownItems.Add(Item(m.AppName(p), () => m.OpenApp(p)));
        if (m.RecentApps.Count > 0) apps.DropDownItems.Add(new Forms.ToolStripSeparator());
        apps.DropDownItems.Add(Item("Choose app…", () => { ShowWindow(); window!.ChooseApp(); }));
        Add(apps);
        Add(Item("Rotate phone", () => _ = m.Rotate(), m.Ready && !m.Rotating));
        if (m.RotationChanged) Add(Item("Back to auto-rotate", () => _ = m.RestoreRotation(), m.Ready));
        Add(Item("Take screenshot", () => _ = m.Screenshot(), m.Ready));
        Add(Item(m.Recording ? "Stop recording" : "Record screen", m.ToggleRecording, m.Ready || m.Recording));
        Add(Item("Send files…", () => window!.ChooseFiles(), m.Ready));
        Add(Item("Sync clipboard", () => m.ClipboardOn = !m.ClipboardOn, tick: m.ClipboardOn));
        Add(Item("Show phone notifications", () => m.AlertsOn = !m.AlertsOn, tick: m.AlertsOn));
        if (m.CanReconnect) Add(Item("Reconnect over Wi-Fi", () => _ = m.Reconnect()));
        Add(new Forms.ToolStripSeparator());
        Add(Item("Open PhoneLink", ShowWindow));
        Add(Item("Quit PhoneLink", () => _ = Quit()));
    }

    public async Task Quit()
    {
        if (quitting) return;
        quitting = true;
        window!.Hide();
        tray!.Visible = false;
        try { await model!.ShutDown(); } finally { tray.Dispose(); Shutdown(); }
    }
}
