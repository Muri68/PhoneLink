using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace PhoneLink;

/// <summary>Windows notifications. They stay in the notification centre until dismissed here or on the phone.</summary>
sealed class Toasts
{
    public const string Id = "Muri68.PhoneLink";
    const string Group = "phone";
    readonly ToastNotifier? notifier;
    readonly Dictionary<string, ToastNotification> shown = []; // also keeps their click handlers alive

    /// <summary>A program without an installer introduces itself to Windows in the registry.</summary>
    public Toasts(string folder)
    {
        try
        {
            string icon = Path.Combine(folder, "icon.png");
            Directory.CreateDirectory(folder);
            using (var from = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/PhoneLink.png")).Stream)
            using (var to = File.Create(icon)) from.CopyTo(to);
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + Id);
            key.SetValue("DisplayName", "PhoneLink");
            key.SetValue("IconUri", icon);
            notifier = ToastNotificationManager.CreateToastNotifier(Id);
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Windows gives an error instead of an answer until the first notification has been shown.</summary>
    public bool Allowed { get { try { return notifier != null && notifier.Setting == NotificationSetting.Enabled; } catch (Exception e) when (e is COMException or ArgumentException) { return true; } } }

    /// <summary>Windows limits how long a name can be.</summary>
    static string Tag(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32];
    static string Clean(string s) => new([.. s.Where(c => c >= ' ' || c == '\n')]);

    public void Show(string id, string title, string text, Action clicked)
    {
        try
        {
            var xml = new XmlDocument();
            xml.LoadXml(new XElement("toast", new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("text", Clean(title)), new XElement("text", Clean(text))))).ToString());
            var t = new ToastNotification(xml) { Tag = Tag(id), Group = Group };
            t.Activated += (_, _) => clicked();
            shown[id] = t;
            notifier?.Show(t);
        }
        catch (Exception e) when (e is COMException or ArgumentException) { } // text that XML cannot hold, or notifications are unavailable
    }

    public void Remove(string id)
    {
        if (!shown.Remove(id)) return;
        try { ToastNotificationManager.History.Remove(Tag(id), Group, Id); }
        catch (Exception e) when (e is COMException or ArgumentException) { } // already gone
    }
}
