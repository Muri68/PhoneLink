using System.Net;
using System.Net.Sockets;
using System.Text;
using PhoneLink;

// dotnet run --project Tests              checks that need no phone
// dotnet run --project Tests -- live      tries the real phone; see Live.cs

if (args is ["live", ..]) return Live.Run(args[1..]);

int failed = 0, passed = 0;
void Is(bool ok, string what) { if (ok) passed++; else { failed++; Console.WriteLine("FAILED: " + what); } }
void Same<T>(IEnumerable<T> got, IEnumerable<T> want, string what) =>
    Is(got.SequenceEqual(want), $"{what}: got [{string.Join(", ", got)}]");

// Devices
var two = Device.Parse("List of devices attached\r\nABC123  device usb:1-1 product:x model:CPH_2743 device:y\r\n192.168.1.5:5555 unauthorized transport_id:2\r\n");
Same(two, [new("ABC123", "device", "CPH 2743"), new("192.168.1.5:5555", "unauthorized", "Phone")], "devices");
Is(two[0].Ready && !two[0].IsWireless && !two[1].Ready && two[1].IsWireless, "device kinds");
string now = "192.168.1.81:5555 device\n", old = "192.168.1.92:5555 offline\n", usb = "ABC123 device\n", other = "XYZ unauthorized\n";
List<string> Usable(string s) => [.. Device.Usable(Device.Parse(s)).Select(d => d.Serial)];
Same(Usable(now + old), ["192.168.1.81:5555"], "old address is hidden");
Same(Usable(usb + now + old), ["ABC123", "192.168.1.81:5555"], "cable and Wi-Fi are both real choices");
Same(Usable(old), ["192.168.1.92:5555"], "an offline phone alone is shown");
Same(Usable(now + other), ["192.168.1.81:5555", "XYZ"], "a phone waiting for Allow is shown");

// Names
Is(Names.Free("a.jpg", new[] { "a.jpg", "a (2).jpg" }.Contains) == "a (3).jpg", "free name");
Is(Names.Free("notes", n => n == "notes") == "notes (2)", "free name without extension");
Is(Names.Free(".hidden", n => n == ".hidden") == ".hidden (2)", "free name of a hidden file");
Is(Names.Quote("it's $(x)") == "'it'\\''s $(x)'", "quoting");
Is(Names.Safe("12:30?.jpg") == "12_30_.jpg" && Names.Safe("con.txt") == "_con.txt" && Names.Safe("end. ") == "end" && Names.Safe("₦ é.jpg") == "₦ é.jpg", "names Windows allows");
string mdns = "List of discovered mdns services\nadb-abcd12341-x\t_adb._tcp\t10.0.0.9:5555\nadb-abcd1234-bT\t_adb-tls-connect._tcp\t10.0.0.7:41000\nadb-abcd1234-bT\t_adb._tcp\t192.168.1.81:5555\n";
Is(Names.WirelessAddress("abcd1234", mdns) == "192.168.1.81:5555" && Names.WirelessAddress("no", mdns) == null && Names.WirelessAddress("", mdns) == null, "finds only our phone");

// Battery
Is(Battery.Parse("  Capacity level: 3\n  AC powered: false\n  USB powered: true\n  level: 87\n") == new Battery(87, true), "battery charging");
Is(Battery.Parse("  AC powered: false\r\n  level: 9") == new Battery(9, false), "battery");
Is(Battery.Parse("error: device offline") == null, "no battery");

// Notifications
string Record(int id, string text, string flags = "0", string importance = "HIGH", string extra = "", int when = 1) => $"""
        NotificationRecord(0x01: pkg=com.chat user=UserHandle id={id} tag=null: Notification(channel=a{extra} vis=PRIVATE))
          flags={flags}
          key=0|com.chat|{id}|null|10
                when={when}/{when}
                    android.title=String (Amina (work))
                    android.text=SpannableString ({text})
                when=9/9
                    android.title=String (Chat)
                    android.text=String (1 new message)
          mImportance={importance}
          mIntercept=false

    """;
List<PhoneNotification> Look(string s) => PhoneNotification.Parse(s + "END")!;
var n2 = Look(Record(1, "x = (y) ₦") + Record(2, "two"));
Same(n2.Select(n => $"{n.Package}/{n.Title}/{n.Text}/{n.When}"), ["com.chat/Amina (work)/x = (y) ₦/1/1", "com.chat/Amina (work)/two/1/1"], "notifications");
Is(PhoneNotification.Parse(Record(1, "cut off")) == null && Look("").Count == 0, "cut-off list");
bool Shows(string s) => Look(s)[0].WorthShowing;
Is(Shows(Record(1, "a")) && !Shows(Record(1, "a", flags: "GROUP_SUMMARY")) && !Shows(Record(1, "a", importance: "LOW"))
    && !Shows(Record(1, "a", flags: "ONGOING_EVENT|NO_CLEAR")) && Shows(Record(1, "a", flags: "ONGOING_EVENT", extra: " category=call"))
    && !Shows(Record(1, "a").Replace("mIntercept=false", "mIntercept=true")), "which notifications are shown");
var tracker = new NotificationTracker();
Same(tracker.Update(Look(Record(1, "old"))).New, [], "old notifications are not replayed");
Same(tracker.Update(Look(Record(1, "old") + Record(2, "hi"))).New.Select(n => n.Text), ["hi"], "a new notification");
Same(tracker.Update(Look(Record(1, "old") + Record(2, "hi"))).New, [], "shown once");
Same(tracker.Update(Look(Record(1, "old") + Record(2, "hi", when: 2))).New.Select(n => n.Text), ["hi"], "sent twice");
var after = tracker.Update(Look(Record(1, "old")));
Same(after.Gone, ["0|com.chat|2|null|10"], "a dismissed notification is reported");
Same(after.New, [], "and nothing else");

// Apps
var apps = Apps.Parse("[server] INFO: List of apps:\r\n * App Market      com.heytap.market\r\n - WhatsApp        com.whatsapp\r\n");
Is(apps.Count == 2 && apps["com.heytap.market"] == "App Market" && apps["com.whatsapp"] == "WhatsApp", "app list");
var names = new Dictionary<string, string> { ["b.x"] = "Clock", ["a.x"] = "Clock", ["c.x"] = "WhatsApp", ["d.x"] = "Café" };
Same(Apps.Match(names, "", []), ["d.x", "a.x", "b.x", "c.x"], "apps in order");
Same(Apps.Match(names, "", ["c.x", "gone.x"]), ["c.x", "d.x", "a.x", "b.x"], "recent apps first");
Same(Apps.Match(names, " cafe ", ["c.x"]), ["d.x"], "search ignores accents");
Same(Apps.Match(names, "zzz", ["c.x"]), [], "search finds nothing");

// Settings
string file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "settings.json");
var s1 = Settings.Load(file); s1.Smooth = true; s1.RecentApps = ["a.b"]; s1.Save();
var s2 = Settings.Load(file);
Is(s2.Smooth && s2.Sound && s2.RecentApps is ["a.b"], "settings are kept");
File.WriteAllText(file, "{ broken"); Is(Settings.Load(file).Sound, "broken settings start afresh");
Directory.Delete(Path.GetDirectoryName(file)!, true);

// Programs
var sleeper = OperatingSystem.IsWindows() ? ("ping", new[] { "-n", "20", "127.0.0.1" }) : ("/bin/sleep", ["20"]);
var clock = System.Diagnostics.Stopwatch.StartNew();
Is(!(await Runner.Run(sleeper.Item1, sleeper.Item2, 0.3)).Ok && clock.Elapsed.TotalSeconds < 8, "a stuck program is stopped");
Is(!(await Runner.Run("no-such-program", [])).Ok, "a missing program is a failed result");

// Clipboard: a fake phone that drops the first connection like adb does, then speaks the real format.
{
    string toPhone = "PC → phone ₦ 🙂", fromPhone = "phone → PC é";
    var expected = ClipboardChannel.SetClipboard(toPhone)!;
    Same<byte>(expected[..10], [9, 0, 0, 0, 0, 0, 0, 0, 0, 0], "clipboard message starts right");
    Is(ClipboardChannel.SetClipboard(new string('x', 1 << 18)) == null, "too much text is refused");
    var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
    var phone = Task.Run(async () =>
    {
        (await listener.AcceptTcpClientAsync()).Dispose();
        using var c = await listener.AcceptTcpClientAsync();
        var raw = Encoding.UTF8.GetBytes(fromPhone);
        byte[] message = [0, 1, .. new byte[8], 0, 0, 0, 0, (byte)raw.Length, .. raw]; // first byte, an ack, the text
        await c.GetStream().WriteAsync(message.AsMemory(0, message.Length - 5));
        await Task.Delay(50);
        await c.GetStream().WriteAsync(message.AsMemory(message.Length - 5));
        var got = new byte[expected.Length];
        await c.GetStream().ReadExactlyAsync(got);
        return got;
    });
    using var channel = new ClipboardChannel();
    Is(await channel.Connect(((IPEndPoint)listener.LocalEndpoint).Port, default), "clipboard connects on the second try");
    await channel.Send(toPhone);
    string? heard = null;
    await channel.ReadLoop(t => heard = t).WaitAsync(TimeSpan.FromSeconds(10));
    Is(heard == fromPhone, "text from the phone");
    Same<byte>(await phone, expected, "text to the phone");
    listener.Stop();
}

Console.WriteLine($"{passed} checks passed, {failed} failed");
return failed == 0 ? 0 : 1;
