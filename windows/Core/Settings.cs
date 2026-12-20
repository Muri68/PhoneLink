using System.Text.Json;

namespace PhoneLink;

public sealed class Settings
{
    public bool AlertsOn { get; set; } = true;
    public bool ClipboardOn { get; set; } = true;
    public bool ScreenOff { get; set; }
    public bool OnTop { get; set; }
    public bool Sound { get; set; } = true;
    public bool Smooth { get; set; }
    public string WifiAddress { get; set; } = "";
    /// <summary>Serial of the phone set up for Wi-Fi: its address can change, this does not.</summary>
    public string WifiSerial { get; set; } = "";
    /// <summary>The phone's own rotation mode ("free" or "lock N") while we override it, else empty.
    /// Kept on disk so it can still be put back after a dropped connection.</summary>
    public string SavedRotation { get; set; } = "";
    public string ScrcpyFolder { get; set; } = "";
    public bool ToldAboutTray { get; set; }
    public List<string> RecentApps { get; set; } = [];
    public Dictionary<string, string> AppNames { get; set; } = [];

    string path = "";

    public static Settings Load(string path)
    {
        Settings s;
        try { s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { s = new(); }
        s.path = path;
        return s;
    }

    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".new", JsonSerializer.Serialize(this, Pretty));
            File.Move(path + ".new", path, true); // never leaves a half-written file
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
