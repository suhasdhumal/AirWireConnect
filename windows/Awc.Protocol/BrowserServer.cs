using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Awc.Protocol;

/// <summary>
/// Shows the screen in a browser, so a device needs no app. Off until the user asks for the QR code.
/// The QR code holds the address and a key that works once. Plain HTTP: browsers accept HTTPS only with a
/// certificate from a public authority, which a computer on a home network can't have. So unlike the
/// app, this is not encrypted, and the window that shows the QR code says so.
/// </summary>
internal sealed class BrowserServer : IDisposable
{
    private const int MaxHeader = 8192, SetupTimeoutMs = 10000;
    private readonly TcpListener _listener;
    private readonly string? _apkPath;
    private readonly Action<Link, ClientInfo> _serve;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _slots = new(16);
    private readonly object _lock = new();
    private string _key = NewKey();

    public BrowserServer(IPAddress bind, int port, string? apkPath, Action<Link, ClientInfo> serve)
    {
        _apkPath = apkPath;
        _serve = serve;
        _listener = new TcpListener(bind, port);
        _listener.Start();
        new Thread(AcceptLoop) { IsBackground = true, Name = "awc-browser" }.Start();
    }

    public string Key { get { lock (_lock) return _key; } }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
    }

    private void AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = _listener.AcceptTcpClient(); }
            catch (Exception) when (_cts.IsCancellationRequested) { return; }
            catch (SocketException) { continue; }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { return; }
            if (!_slots.Wait(0)) { tcp.Dispose(); continue; }
            new Thread(() =>
            {
                try { using (tcp) Handle(tcp); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                               or ObjectDisposedException or WebSocketException or InvalidOperationException) { }
                finally { _slots.Release(); }
            }) { IsBackground = true, Name = "awc-browser-client" }.Start();
        }
    }

    private void Handle(TcpClient tcp)
    {
        tcp.NoDelay = true;
        tcp.SendBufferSize = 512 * 1024;
        var s = tcp.GetStream();
        s.WriteTimeout = SetupTimeoutMs;
        string[] lines;
        using (var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            t.CancelAfter(SetupTimeoutMs);       // for the whole header, so a slow drip can't hold a slot
            lines = ReadHeader(s, t.Token).GetAwaiter().GetResult();
        }
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET") { Reply(s, "405 Method Not Allowed", "text/plain", "Only GET"u8.ToArray()); return; }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
            if (line.IndexOf(':') is > 0 and var i) headers[line[..i]] = line[(i + 1)..].Trim();

        switch (request[1].Split('?')[0])
        {
            case "/":
                var page = Encoding.UTF8.GetString(Resource("viewer.html"));
                Reply(s, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(page.Replace("data-apk=\"\"", HasApk ? "" : "hidden")));
                break;
            case "/awc.apk" when HasApk:
                Reply(s, "200 OK", "application/vnd.android.package-archive", File.ReadAllBytes(_apkPath!),
                    "Content-Disposition: attachment; filename=\"AWC.apk\"\r\n");
                break;
            case "/ws":
                // Another web site open on the tablet must not be able to use this socket.
                if (!headers.TryGetValue("Sec-WebSocket-Key", out var wsKey) || !headers.TryGetValue("Host", out var host)
                    || headers.GetValueOrDefault("Origin") != "http://" + host)
                {
                    Reply(s, "403 Forbidden", "text/plain", "Forbidden"u8.ToArray());
                    break;
                }
#pragma warning disable CA5350 // The WebSocket handshake is defined with SHA-1; it protects nothing here.
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
                s.Write(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
                View(tcp, WebSocket.CreateFromStream(s, new WebSocketCreationOptions { IsServer = true }));
                break;
            default:
                Reply(s, "404 Not Found", "text/plain", "Not found"u8.ToArray());
                break;
        }
    }

    private bool HasApk => _apkPath != null && File.Exists(_apkPath);

    private void View(TcpClient tcp, WebSocket ws)
    {
        var link = new WebLink(tcp, ws);
        var hello = link.Read();
        if (hello is not { Type: MessageType.Hello } || !UseKey(hello.Value.Payload))
        {
            using var t = new CancellationTokenSource(3000);
            ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "This code was already used.", t.Token).GetAwaiter().GetResult();
            return;
        }
        _serve(link, new ClientInfo("browser", "Web browser", "browser", tcp.Client.RemoteEndPoint, null));
    }

    private bool UseKey(byte[] key)
    {
        lock (_lock)
        {
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(_key), key)) return false;
            _key = NewKey();
            return true;
        }
    }

    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static async Task<string[]> ReadHeader(Stream s, CancellationToken ct)
    {
        var buf = new byte[MaxHeader];
        int n = 0;
        while (n < buf.Length)
        {
            int got = await s.ReadAsync(buf.AsMemory(n), ct).ConfigureAwait(false);
            if (got == 0) break;
            n += got;
            int end = buf.AsSpan(0, n).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.ASCII.GetString(buf, 0, end).Split("\r\n");
        }
        throw new IOException("Bad request.");
    }

    private static void Reply(Stream s, string status, string type, byte[] body, string extra = "")
    {
        s.Write(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n" +
            "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src blob:; connect-src 'self' ws:; frame-ancestors 'none'\r\n" +
            extra + "\r\n"));
        s.Write(body);
        s.Flush();
    }

    private static byte[] Resource(string name)
    {
        using var s = typeof(BrowserServer).Assembly.GetManifestResourceStream(name)!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
