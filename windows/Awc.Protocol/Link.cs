using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace Awc.Protocol;

/// <summary>A viewer that may already see the screen: a paired tablet over TLS, or a browser that used the one-time key.</summary>
internal abstract class Link
{
    private readonly object _writeLock = new();
    public volatile bool Running = true;

    public void Send(MessageType type, ReadOnlyMemory<byte> payload) { lock (_writeLock) Write(type, payload); }
    protected abstract void Write(MessageType type, ReadOnlyMemory<byte> payload);
    /// <summary>The next message, or null at the end. Throws IOException when the viewer went silent.</summary>
    public abstract (MessageType Type, byte[] Payload)? Read();
    public virtual void Close() => Running = false;
}

internal sealed class TlsLink(TcpClient tcp, SslStream ssl) : Link
{
    protected override void Write(MessageType type, ReadOnlyMemory<byte> payload) => Wire.WriteFrame(ssl, type, payload.Span);
    public override (MessageType Type, byte[] Payload)? Read() => Wire.ReadFrame(ssl);
    public override void Close()
    {
        base.Close();
        try { ssl.Dispose(); } catch { }
        try { tcp.Dispose(); } catch { }
    }
}

/// <summary>The same messages as binary WebSocket messages: one type byte, then the payload.</summary>
internal sealed class WebLink(TcpClient tcp, WebSocket ws) : Link
{
    private static readonly byte[][] TypeByte = Enumerable.Range(0, 256).Select(i => new[] { (byte)i }).ToArray();

    protected override void Write(MessageType type, ReadOnlyMemory<byte> payload)
    {
        using var t = new CancellationTokenSource(AwcServer.WriteTimeoutMs);
        try
        {
            ws.SendAsync(TypeByte[(int)type].AsMemory(), WebSocketMessageType.Binary, false, t.Token).AsTask().GetAwaiter().GetResult();
            ws.SendAsync(payload, WebSocketMessageType.Binary, true, t.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidOperationException) { throw new IOException("Browser gone.", ex); }
    }

    public override (MessageType Type, byte[] Payload)? Read()
    {
        var buf = new byte[1024];                // a browser only sends touches, its screen size and pings
        int n = 0;
        using var t = new CancellationTokenSource(AwcServer.IdleTimeoutMs);
        try
        {
            while (true)
            {
                var r = ws.ReceiveAsync(buf.AsMemory(n), t.Token).AsTask().GetAwaiter().GetResult();
                if (r.MessageType == WebSocketMessageType.Close) return null;
                n += r.Count;
                if (r.EndOfMessage) break;
                if (n == buf.Length) throw new InvalidDataException("Message too long.");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidOperationException) { throw new IOException("Browser gone.", ex); }
        if (n == 0) throw new InvalidDataException("Empty message.");
        return ((MessageType)buf[0], buf[1..n]);
    }

    public override void Close()
    {
        base.Close();
        try { ws.Dispose(); } catch { }
        try { tcp.Dispose(); } catch { }
    }
}
