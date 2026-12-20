using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace PhoneLink;

/// <summary>One connection to a scrcpy server running with control only (no video or audio).
/// The protocol is the same in scrcpy 4.1 and 5.0.1.</summary>
public sealed class ClipboardChannel : IDisposable
{
    const int MaxText = (1 << 18) - 14;
    TcpClient? client;
    readonly SemaphoreSlim writing = new(1);

    public static byte[]? SetClipboard(string text)
    {
        var raw = Encoding.UTF8.GetBytes(text);
        if (raw.Length > MaxText) return null;
        var d = new byte[14 + raw.Length]; // type, 8 bytes of sequence, 1 byte "also paste" (no), length, text
        d[0] = 9;
        BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(10), raw.Length);
        raw.CopyTo(d, 14);
        return d;
    }

    /// <summary>adb accepts the connection before the phone side is listening, then drops it.
    /// The server's first byte is the proof that we really reached it.</summary>
    public async Task<bool> Connect(int port, CancellationToken stop, Func<bool>? alive = null)
    {
        for (int i = 0; i < 80 && !stop.IsCancellationRequested && alive?.Invoke() != false; i++)
        {
            var c = new TcpClient { NoDelay = true };
            try
            {
                await c.ConnectAsync("127.0.0.1", port, stop).ConfigureAwait(false);
                var b = new byte[1];
                if (await c.GetStream().ReadAsync(b, stop).ConfigureAwait(false) == 1 && b[0] == 0) { client = c; return true; }
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException) { }
            c.Dispose();
            try { await Task.Delay(100, stop).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        return false;
    }

    public async Task Send(string text)
    {
        if (SetClipboard(text) is not { } d || client is not { } c) return;
        await writing.WaitAsync().ConfigureAwait(false);
        try { await c.GetStream().WriteAsync(d).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { writing.Release(); }
    }

    /// <summary>Returns when the connection ends.</summary>
    public async Task ReadLoop(Action<string> onText)
    {
        if (client is not { } c) return;
        try
        {
            var s = c.GetStream();
            async Task<byte[]> Read(int n) { var d = new byte[n]; await s.ReadExactlyAsync(d).ConfigureAwait(false); return d; }
            while (true)
            {
                switch ((await Read(1).ConfigureAwait(false))[0])
                {
                    case 0:
                        int n = BinaryPrimitives.ReadInt32BigEndian(await Read(4).ConfigureAwait(false));
                        if (n is < 0 or > 1 << 18) return;
                        if (n > 0) onText(Encoding.UTF8.GetString(await Read(n).ConfigureAwait(false)));
                        break;
                    case 1: await Read(8).ConfigureAwait(false); break;
                    case 2:
                        await Read(2).ConfigureAwait(false);
                        await Read(BinaryPrimitives.ReadUInt16BigEndian(await Read(2).ConfigureAwait(false))).ConfigureAwait(false);
                        break;
                    default: return;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    public void Dispose() => client?.Dispose();
}

/// <summary>Runs the server on the phone and keeps one clipboard session alive.</summary>
public sealed class ClipboardSession(string serial)
{
    readonly ClipboardChannel channel = new();
    readonly CancellationTokenSource stop = new();

    public string Serial => serial;

    /// <summary>Returns why it ended, or null if it was asked to. Callbacks come from another thread.</summary>
    public async Task<string?> Run(Action onReady, Action<string> onText)
    {
        const string jar = "/data/local/tmp/phonelink-server.jar";
        Task<Result> Adb(params string[] args) => Runner.Run(Tools.Adb, ["-s", serial, .. args]);
        Child? server = null;
        string? port = null;
        try
        {
            var push = await Adb("push", Tools.ServerJar, jar).ConfigureAwait(false);
            if (!push.Ok) return Why(push.Tail);
            string scid = Random.Shared.Next(1, int.MaxValue).ToString("x8");
            var forward = await Adb("forward", "tcp:0", $"localabstract:scrcpy_{scid}").ConfigureAwait(false);
            if (!forward.Ok || !ushort.TryParse(forward.Text, out var p)) return Why(forward.Tail);
            port = forward.Text;
            if (stop.IsCancellationRequested) return null;
            try
            {
                server = Child.Start(Tools.Adb, ["-s", serial, "shell", $"CLASSPATH={jar}", "app_process", "/",
                    "com.genymobile.scrcpy.Server", Tools.Version, $"scid={scid}", "log_level=warn", "video=false", "audio=false",
                    "control=true", "tunnel_forward=true", "send_device_meta=false", "cleanup=false", "power_on=false", "clipboard_autosync=true"]);
            }
            catch (System.ComponentModel.Win32Exception e) { return Why(e.Message); }
            if (!await channel.Connect(p, stop.Token, () => server.Running).ConfigureAwait(false))
                return Why("The clipboard helper did not start on the phone");
            onReady();
            using (stop.Token.Register(channel.Dispose)) await channel.ReadLoop(onText).ConfigureAwait(false);
            return Why("Clipboard connection lost");
        }
        finally
        {
            channel.Dispose();
            server?.Kill();
            if (port != null) await Adb("forward", "--remove", "tcp:" + port).ConfigureAwait(false);
        }
    }

    string? Why(string error) => stop.IsCancellationRequested ? null : error;
    public Task Send(string text) => channel.Send(text);
    public void Stop() => stop.Cancel();
}
