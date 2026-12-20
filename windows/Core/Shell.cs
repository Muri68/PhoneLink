using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace PhoneLink;

public sealed record Result(int Status, byte[] Data)
{
    public bool Ok => Status == 0;
    public string Text => Encoding.UTF8.GetString(Data).Trim();
    public string Tail => Text.Length <= 150 ? Text : Text[^150..];
}

/// <summary>Finds scrcpy and adb. Both come in the same folder in scrcpy's Windows download.</summary>
public static class Tools
{
    public static string Adb { get; private set; } = "";
    public static string Scrcpy { get; private set; } = "";
    public static string ServerJar { get; private set; } = "";
    public static string Version { get; private set; } = "";
    public static bool Installed => Adb != "" && Scrcpy != "" && ServerJar != "";
    /// <summary>The oldest scrcpy that has every option PhoneLink uses.</summary>
    public static readonly Version Oldest = new(4, 1);

    static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    static IEnumerable<string> Folders(string chosen)
    {
        if (chosen != "") yield return chosen;
        yield return Path.Combine(AppContext.BaseDirectory, "scrcpy");
        if (!OperatingSystem.IsWindows())
        {
            yield return "/opt/homebrew/bin"; yield return "/usr/local/bin"; yield return "/usr/bin"; yield break;
        }
        // Looked up directly, because a running program does not see a PATH that winget has just changed.
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
               files = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
               home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var root in new[] { Path.Combine(local, "Microsoft", "WinGet", "Packages"), Path.Combine(files, "WinGet", "Packages") })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var package in Directory.GetDirectories(root, "Genymobile.scrcpy*"))
                foreach (var f in Directory.GetDirectories(package).OrderByDescending(Directory.GetLastWriteTimeUtc).Prepend(package))
                    yield return f;
        }
        yield return Path.Combine(home, "scoop", "apps", "scrcpy", "current");
        foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return p.Trim('"');
    }

    /// <summary>Links lead to the folder that also holds the rest of scrcpy.</summary>
    static string Real(string file)
    {
        try { return File.ResolveLinkTarget(file, true)?.FullName ?? file; } catch (IOException) { return file; }
    }

    public static bool Find(string chosen = "")
    {
        Adb = Scrcpy = ServerJar = Version = "";
        foreach (var folder in Folders(chosen))
        {
            string scrcpy = Path.Combine(folder, Exe("scrcpy"));
            if (!File.Exists(scrcpy)) continue;
            string home = Path.GetDirectoryName(Real(scrcpy))!;
            string? jar = new[] { Path.Combine(home, "scrcpy-server"), Path.Combine(home, "..", "share", "scrcpy", "scrcpy-server") }
                .FirstOrDefault(File.Exists);
            if (jar == null) continue;
            string? adb = new[] { home, folder }.Concat(Folders(""))
                .Select(f => Path.Combine(f, Exe("adb"))).FirstOrDefault(File.Exists);
            if (adb == null) continue;
            (Scrcpy, ServerJar, Adb) = (scrcpy, Path.GetFullPath(jar), adb);
            return true;
        }
        return false;
    }

    /// <summary>The phone side refuses to run unless it is told scrcpy's exact version.</summary>
    public static async Task<string> ReadVersion()
    {
        var m = Regex.Match((await Runner.Run(Scrcpy, ["--version"])).Text, @"^scrcpy (\S+)");
        return Version = m.Success ? m.Groups[1].Value : "";
    }

    public static bool TooOld => System.Version.TryParse(Regex.Match(Version, @"^\d+(\.\d+)+").Value, out var v) && v < Oldest;
}

public static class Runner
{
    internal static ProcessStartInfo Info(string exe, IEnumerable<string> args)
    {
        var i = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) i.ArgumentList.Add(a);
        if (Tools.Adb != "") i.Environment["ADB"] = Tools.Adb;
        return i;
    }

    internal static async Task Pump(Stream from, Action<byte[], int> got)
    {
        var buffer = new byte[32768];
        try { for (int n; (n = await from.ReadAsync(buffer).ConfigureAwait(false)) > 0;) got(buffer, n); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
    }

    /// <summary>Runs a program and waits for it. Never throws: a program that cannot start is a failed result.</summary>
    public static async Task<Result> Run(string exe, IEnumerable<string> args, double timeout = 20, bool mergeErrors = true)
    {
        using var p = new Process { StartInfo = Info(exe, args) };
        try { p.Start(); } catch (Exception e) { return new Result(-1, Encoding.UTF8.GetBytes(e.Message)); }
        var data = new MemoryStream();
        void Keep(byte[] b, int n) { lock (data) data.Write(b, 0, n); }
        try { p.StandardInput.Close(); } catch (IOException) { }
        var pumps = Task.WhenAll(Pump(p.StandardOutput.BaseStream, Keep),
                                 Pump(p.StandardError.BaseStream, mergeErrors ? Keep : (_, _) => { }));
        bool late = false;
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(timeout)))
            try { await p.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { late = true; Child.Kill(p); }
        // If this command started adb's background server, the server keeps the pipe open on Windows.
        await Task.WhenAny(pumps, Task.Delay(1000)).ConfigureAwait(false);
        lock (data) return new Result(late ? -1 : p.ExitCode, data.ToArray());
    }

    /// <summary>Starts adb's background server on its own, so it does not hold on to another command's output.</summary>
    public static async Task StartAdb()
    {
        var i = new ProcessStartInfo(Tools.Adb, "start-server") { UseShellExecute = false, CreateNoWindow = true };
        try
        {
            using var p = Process.Start(i)!;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await p.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or System.ComponentModel.Win32Exception) { }
    }
}

/// <summary>A program that keeps running, such as a mirror window.</summary>
public sealed class Child
{
    public Process Process { get; }
    readonly StringBuilder log = new();

    Child(Process p) => Process = p;

    public static Child Start(string exe, IEnumerable<string> args, Action? onOutput = null)
    {
        var p = new Process { StartInfo = Runner.Info(exe, args) };
        p.Start();
        var c = new Child(p);
        try { p.StandardInput.Close(); } catch (IOException) { }
        void Keep(byte[] b, int n)
        {
            lock (c.log) { if (c.log.Length < 20000) c.log.Append(Encoding.UTF8.GetString(b, 0, n)); }
            onOutput?.Invoke();
        }
        _ = Runner.Pump(p.StandardOutput.BaseStream, Keep);
        _ = Runner.Pump(p.StandardError.BaseStream, Keep);
        return c;
    }

    public bool Running { get { try { return !Process.HasExited; } catch (InvalidOperationException) { return false; } } }
    public int ExitCode => Process.ExitCode;
    public Task Exited => Process.WaitForExitAsync();
    public void Kill() => Kill(Process);

    /// <summary>The last thing scrcpy complained about, if anything.</summary>
    public string? Problem
    {
        get { lock (log) return log.ToString().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains("ERROR")); }
    }

    internal static void Kill(Process p)
    {
        try { p.Kill(entireProcessTree: OperatingSystem.IsWindows()); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }
}

public static class Names
{
    /// <summary>adb shell hands its arguments to a shell on the phone, so paths must be quoted.</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>"a.jpg" becomes "a (2).jpg", and so on until the name is free.</summary>
    public static string Free(string name, Func<string, bool> exists)
    {
        if (!exists(name)) return name;
        string ext = Path.GetExtension(name), stem = name[..^ext.Length];
        if (stem == "") (stem, ext) = (name, "");
        int n = 2;
        while (exists($"{stem} ({n}){ext}")) n++;
        return $"{stem} ({n}){ext}";
    }

    static readonly Regex Reserved = new(@"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase);

    /// <summary>Phones allow file names that Windows does not, such as "12:30?.jpg".</summary>
    public static string Safe(string name)
    {
        var s = new string([.. name.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c)]).TrimEnd(' ', '.');
        return s == "" ? "file" : Reserved.IsMatch(s) ? "_" + s : s;
    }

    /// <summary>Finds one phone's current address in "adb mdns services". Other phones are ignored.</summary>
    public static string? WirelessAddress(string serial, string output)
    {
        if (serial == "") return null;
        foreach (var line in output.Split('\n'))
        {
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 3 || !f[1].StartsWith("_adb._tcp")) continue;
            if (f[0] == $"adb-{serial}" || f[0].StartsWith($"adb-{serial}-")) return f[2];
        }
        return null;
    }
}

public sealed record Device(string Serial, string State, string Model)
{
    public bool IsWireless => Serial.Contains(':') || Serial.Contains("._tcp");
    public bool Ready => State == "device";
    public string Label => $"{Model} ({(IsWireless ? "Wi-Fi" : "USB")})";

    public static List<Device> Parse(string output)
    {
        var all = new List<Device>();
        foreach (var line in output.Split('\n'))
        {
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 2 || f[1] is not ("device" or "unauthorized" or "offline")) continue;
            var model = f.FirstOrDefault(x => x.StartsWith("model:"))?[6..].Replace('_', ' ');
            all.Add(new Device(f[0], f[1], model ?? "Phone"));
        }
        return all;
    }

    /// <summary>adb keeps a phone's old Wi-Fi address as "offline" after it changes, which would list the phone twice.</summary>
    public static List<Device> Usable(List<Device> all) =>
        all.Any(d => d.Ready) ? [.. all.Where(d => d.State != "offline")] : all;
}
