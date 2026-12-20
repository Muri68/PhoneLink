using System.Globalization;

namespace PhoneLink;

public sealed record Battery(int Level, bool Charging)
{
    /// <summary>Phone makers add their own lines ("Capacity level"), so names must match exactly.</summary>
    public static Battery? Parse(string output)
    {
        var f = new Dictionary<string, string>();
        foreach (var line in output.Split('\n'))
        {
            int c = line.IndexOf(':');
            if (c > 0) f[line[..c].Trim()] = line[(c + 1)..].Trim();
        }
        if (!f.TryGetValue("level", out var l) || !int.TryParse(l, out int level)) return null;
        return new Battery(level, new[] { "AC powered", "USB powered", "Wireless powered", "Dock powered" }
            .Any(k => f.GetValueOrDefault(k) == "true"));
    }
}

public sealed record PhoneNotification(string Key, string Package)
{
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public string When { get; set; } = "";
    public string Flags { get; set; } = "";
    public string Importance { get; set; } = "";
    public bool Silenced { get; set; }
    public bool IsCall { get; set; }

    /// <summary>Prints only the lines Parse needs: the full dump is over 1 MB. END proves the output is complete.</summary>
    public const string Command = "dumpsys notification --noredact | grep -E "
        + "'^ +(NotificationRecord\\(|flags=|key=|when=|mImportance=|mIntercept=|android\\.(title|text)=)'; echo END";

    /// <summary>Null when the output was cut short, so a bad connection is not mistaken for an empty list.</summary>
    public static List<PhoneNotification>? Parse(string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l != "").ToList();
        if (lines.Count == 0 || lines[^1] != "END") return null;
        lines.RemoveAt(lines.Count - 1);
        var all = new List<PhoneNotification>();
        string? package = null;
        string flags = "";
        bool isCall = false;
        var got = new HashSet<string>();
        foreach (var line in lines)
        {
            if (line.StartsWith("NotificationRecord("))
            {
                int p = line.IndexOf("pkg=");
                package = p < 0 ? null : new string([.. line[(p + 4)..].TakeWhile(c => !char.IsWhiteSpace(c))]);
                isCall = line.Contains(" category=call ");
                flags = ""; got.Clear();
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            string name = line[..eq], value = line[(eq + 1)..];
            // Each record repeats some fields for its lock-screen version: keep the first.
            if (!got.Add(name)) continue;
            if (name == "key" && package != null)
            {
                all.Add(new PhoneNotification(value, package) { IsCall = isCall, Flags = flags }); // flags come before the key
                continue;
            }
            if (name == "flags") flags = value;
            if (all.Count == 0 || !got.Contains("key")) continue;
            var n = all[^1];
            switch (name)
            {
                case "android.title": n.Title = Content(value); break;
                case "android.text": n.Text = Content(value); break;
                case "when": n.When = value; break;
                case "mImportance": n.Importance = value; break;
                case "mIntercept": n.Silenced = value == "true"; break;
            }
        }
        return all;
    }

    /// <summary>"String (Hello)" becomes "Hello".</summary>
    static string Content(string v)
    {
        int open = v.IndexOf(" (");
        if (open < 0) return "";
        var s = v[(open + 2)..];
        return s.EndsWith(')') ? s[..^1] : s;
    }

    /// <summary>Leaves out what the phone itself keeps quiet, group headers, and permanent ones like "app is running".</summary>
    public bool WorthShowing => !Silenced && !Flags.Contains("GROUP_SUMMARY") && !(Title == "" && Text == "")
        && (Importance is "DEFAULT" or "HIGH" or "MAX")
        && (IsCall || !(Flags.Contains("ONGOING_EVENT") || Flags.Contains("FOREGROUND_SERVICE")));

    internal string Signature => string.Join('\u0001', Title, Text, When);
}

/// <summary>Works out what is new between two looks at the phone's notifications.</summary>
public sealed class NotificationTracker
{
    readonly Dictionary<string, string> seen = [];
    readonly HashSet<string> shown = [];
    bool primed;

    /// <summary>The first look only records what is already there, so connecting does not replay old ones.</summary>
    public (List<PhoneNotification> New, List<string> Gone) Update(List<PhoneNotification> now)
    {
        var fresh = new List<PhoneNotification>();
        foreach (var n in now.Where(n => n.WorthShowing && seen.GetValueOrDefault(n.Key) != n.Signature))
        {
            seen[n.Key] = n.Signature;
            if (primed) { fresh.Add(n); shown.Add(n.Key); }
        }
        List<string> gone = [.. shown.Except(now.Select(n => n.Key))];
        shown.ExceptWith(gone);
        primed = true;
        return (fresh, gone);
    }
}

public static class Apps
{
    /// <summary>Reads lines such as " - WhatsApp    com.whatsapp" into package and name.</summary>
    public static Dictionary<string, string> Parse(string output)
    {
        var apps = new Dictionary<string, string>();
        foreach (var line in output.Split('\n'))
        {
            if (!line.StartsWith(" - ") && !line.StartsWith(" * ")) continue;
            var s = line[3..].Trim();
            int gap = s.LastIndexOf(' ');
            if (gap < 0) continue;
            string package = s[(gap + 1)..], name = s[..gap].Trim();
            if (package.Contains('.') && name != "") apps[package] = name;
        }
        return apps;
    }

    /// <summary>"scrcpy --list-apps" would do the same, but every scrcpy puts its helper in one shared file and
    /// deletes it once started, so a window opened meanwhile would fail. This uses its own.</summary>
    public static async Task<Dictionary<string, string>> List(string serial)
    {
        const string jar = "/data/local/tmp/phonelink-apps.jar";
        if (!(await Runner.Run(Tools.Adb, ["-s", serial, "push", Tools.ServerJar, jar], 60)).Ok) return [];
        return Parse((await Runner.Run(Tools.Adb, ["-s", serial, "shell",
            $"CLASSPATH={jar} app_process / com.genymobile.scrcpy.Server {Tools.Version} list_apps=true cleanup=false; rm -f {jar}"], 120)).Text);
    }

    /// <summary>Packages whose app name matches the search, recently used ones first, then alphabetical.</summary>
    public static List<string> Match(IReadOnlyDictionary<string, string> names, string search, IReadOnlyList<string> recent)
    {
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        const CompareOptions loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        string q = search.Trim();
        var found = names.Where(n => q == "" || compare.IndexOf(n.Value, q, loose) >= 0).ToDictionary();
        var top = recent.Where(found.ContainsKey).ToList();
        var rest = found.Where(n => !top.Contains(n.Key)).ToList();
        rest.Sort((a, b) => compare.Compare(a.Value, b.Value, loose) is var o and not 0 ? o : string.CompareOrdinal(a.Key, b.Key));
        return [.. top, .. rest.Select(n => n.Key)];
    }
}
