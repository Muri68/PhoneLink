using System.Buffers.Binary;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Forms;

// Stands in for adb and scrcpy, so that the window can be tested on a computer without a phone.
// Everything it is asked to do is written to state\log.txt.
static class Fake
{
    static readonly string State = Path.Combine(AppContext.BaseDirectory, "state");
    static string F(string name) => Path.Combine(State, name);

    static void Log(string line)
    {
        using var only = new Mutex(false, @"Local\PhoneLinkFakeLog");
        try { only.WaitOne(); } catch (AbandonedMutexException) { }
        File.AppendAllText(F("log.txt"), line + "\n");
        only.ReleaseMutex();
    }

    static string Read(string name) { try { return File.ReadAllText(F(name)); } catch (IOException) { return ""; } }
    static void Say(string text) { using var o = Console.OpenStandardOutput(); o.Write(Encoding.UTF8.GetBytes(text)); }

    [STAThread]
    static int Main(string[] args)
    {
        Directory.CreateDirectory(State);
        string me = Path.GetFileNameWithoutExtension(Environment.ProcessPath)!, all = string.Join(' ', args);
        Log($"{me} {all}");
        return me == "adb" ? Adb(args, all) : Scrcpy(args, all);
    }

    static int Scrcpy(string[] args, string all)
    {
        if (all == "--version") { Say("scrcpy 5.0.1 <https://github.com/Genymobile/scrcpy>\r\n\r\nDependencies\r\n"); return 0; }
        var ctrlC = new ManualResetEvent(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; ctrlC.Set(); };
        int record = Array.IndexOf(args, "--record");
        if (record >= 0)
        {
            string file = args[record + 1];
            Thread.Sleep(300);
            File.WriteAllText(file, "video ");
            ctrlC.WaitOne();
            File.AppendAllText(file, "finished");
            return 0;
        }
        if (all.Contains("--no-window")) { ctrlC.WaitOne(); return 0; }
        string title = args[Array.IndexOf(args, "--window-title") + 1];
        using var window = new Form { Text = title, Size = new(260, 480), BackColor = Color.SteelBlue, StartPosition = FormStartPosition.Manual, Location = new(20, 120) };
        window.FormClosed += (_, e) => Log($"window closed: {title}");
        Application.Run(window);
        return 0;
    }

    static int Adb(string[] args, string all)
    {
        if (args is ["-s", _, .. var rest]) (args, all) = (rest, string.Join(' ', rest));
        switch (args[0])
        {
            case "devices": Say("List of devices attached\r\n" + Read("devices.txt")); break;
            case "get-state": Say("device\r\n"); break;
            case "forward" when args[1] == "tcp:0":
                var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
                int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
                File.WriteAllText(F("port"), port.ToString());
                Say($"{port}\r\n"); break;
            case "pull": File.WriteAllText(args[^1], "from the phone"); break;
            case "exec-out":
                using (var picture = new Bitmap(90, 200)) using (var m = new MemoryStream())
                {
                    using (var g = Graphics.FromImage(picture)) g.Clear(Color.Teal);
                    picture.Save(m, System.Drawing.Imaging.ImageFormat.Png);
                    using var o = Console.OpenStandardOutput(); o.Write(m.ToArray());
                }
                break;
            case "shell": return Shell(string.Join(' ', args[1..]));
        }
        return 0;
    }

    static int Shell(string command)
    {
        if (command.Contains("dumpsys battery")) Say("  AC powered: false\n  level: 64\n");
        else if (command.Contains("list_apps=true")) Say("[server] INFO: List of apps:\n - Calculator      com.test.calculator\n * Settings & more com.test.settings\n - WhatsApp        com.whatsapp\n");
        else if (command.Contains("dumpsys notification")) Say(Read("notifications.txt") + "END\n");
        else if (command.Contains("logcat")) { string seen = Read("notifications.txt"); while (true) { Thread.Sleep(200); if (Read("notifications.txt") is var n && n != seen) { seen = n; Say("notification_enqueue\n"); } } }
        else if (command.StartsWith("ls -1tp")) Say(command.Contains("Camera") ? "IMG_1.jpg\n" : "Camera/\n12:30?.jpg\nphoto ₦ é.jpg\n");
        else if (command.Contains("wm user-rotation")) Say("free\n");
        else if (command.Contains("scrcpy.Server")) Clipboard();
        return 0;
    }

    /// <summary>Speaks the phone's side of the clipboard protocol.</summary>
    static void Clipboard()
    {
        var l = new TcpListener(IPAddress.Loopback, int.Parse(Read("port"))); l.Start();
        using var c = l.AcceptTcpClient();
        var s = c.GetStream();
        s.WriteByte(0);
        new Thread(() =>
        {
            string sent = "";
            while (true)
            {
                Thread.Sleep(100);
                string now = Read("phone-clipboard.txt");
                if (now == sent || now == "") continue;
                sent = now;
                var raw = Encoding.UTF8.GetBytes(now);
                var head = new byte[5];
                BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(1), raw.Length);
                s.Write([.. head, .. raw]);
            }
        }) { IsBackground = true }.Start();
        try
        {
            while (true)
            {
                var head = new byte[14]; s.ReadExactly(head);
                var text = new byte[BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(10))]; s.ReadExactly(text);
                Log("clipboard from PC: " + Encoding.UTF8.GetString(text).Replace("\r", "<CR>").Replace("\n", "<LF>"));
            }
        }
        catch (IOException) { }
    }
}
