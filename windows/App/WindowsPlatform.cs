using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace PhoneLink;

/// <summary>The parts of Windows that the model uses.</summary>
sealed class WindowsPlatform(Toasts toasts, Action clicked) : IPlatform
{
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint process);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint what, uint group);
    [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>The real Downloads folder, which people can move to another drive.</summary>
    public string Downloads { get; } = FindDownloads();

    static string FindDownloads()
    {
        int result = SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out var p);
        string? path = result == 0 ? Marshal.PtrToStringUni(p) : null;
        Marshal.FreeCoTaskMem(p);
        return path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public long ClipboardChange => GetClipboardSequenceNumber();

    /// <summary>Another program may be using the clipboard at this moment, which Windows reports as an error.</summary>
    static T? Try<T>(Func<T?> work)
    {
        for (int i = 0; i < 5; i++)
        {
            try { return work(); } catch (ExternalException) { Thread.Sleep(20); }
        }
        return default;
    }

    public string? ReadClipboard() => Try(() =>
    {
        var d = Clipboard.GetDataObject();
        if (d == null || !d.GetDataPresent(DataFormats.UnicodeText)) return null;
        // Password managers mark secrets with these: never send those.
        if (d.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") || d.GetDataPresent("Clipboard Viewer Ignore")) return null;
        if (d.GetData("CanIncludeInClipboardHistory") is MemoryStream flag && flag.ReadByte() == 0) return null;
        return d.GetData(DataFormats.UnicodeText) as string;
    });

    public void WriteClipboard(string text) => Try(() => { Clipboard.SetText(text); return ""; });

    public void CopyImage(string file)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri(file);
        image.EndInit();
        Try(() => { Clipboard.SetImage(image); return ""; });
    }

    public bool CanNotify => toasts.Allowed;
    public void Notify(string id, string title, string text) => toasts.Show(id, title, text, clicked);
    public void RemoveNotice(string id) => toasts.Remove(id);

    public void Reveal(string file)
    {
        // Explorer reads its command line in its own way, so this cannot be a list of arguments. Names cannot contain quotes.
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = false })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    static IntPtr Handle(Child c)
    {
        try { c.Process.Refresh(); return c.Process.MainWindowHandle; } catch (InvalidOperationException) { return 0; }
    }

    public void BringToFront(Child window)
    {
        var h = Handle(window);
        if (h == 0) return;
        if (IsIconic(h)) ShowWindow(h, 9);
        SetForegroundWindow(h);
    }

    public void Close(Child window)
    {
        try { window.Process.Refresh(); if (window.Process.CloseMainWindow()) return; } catch (InvalidOperationException) { return; }
        Interrupt(window); // no window yet
    }

    /// <summary>Each scrcpy has a hidden console of its own. Joining it for a moment is how Windows lets
    /// one program press Ctrl+C in another.</summary>
    public void Interrupt(Child program)
    {
        if (!program.Running) return;
        FreeConsole();
        if (!AttachConsole((uint)program.Process.Id)) return;
        SetConsoleCtrlHandler(0, true); // do not stop ourselves
        GenerateConsoleCtrlEvent(0, 0);
        Thread.Sleep(100); // the event is delivered to everyone in the console, including us
        FreeConsole();
        SetConsoleCtrlHandler(0, false); // programs started from now on would otherwise ignore Ctrl+C too
    }
}
