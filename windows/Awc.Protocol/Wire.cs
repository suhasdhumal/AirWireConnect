using System.Buffers.Binary;
using System.Text;

namespace Awc.Protocol;

/// <summary>Message types of AWC protocol version 2. Every message travels inside TLS.</summary>
public enum MessageType : byte
{
    Hello = 0x01,           // tablet -> computer: who it is and whether it resumes or pairs
    ServerHello = 0x02,     // computer -> tablet: host id, name, nonce, whether pairing is open
    Auth = 0x03,            // tablet -> computer: proof that it holds the pairing token

    PairRound1 = 0x10,      // J-PAKE round 1, both directions
    PairRound2 = 0x11,      // J-PAKE round 2, both directions
    PairConfirm = 0x12,     // key confirmation bound to the computer's certificate, both directions

    Result = 0x20,          // computer -> tablet: ok, or an error code

    VideoConfig = 0x30,     // computer -> tablet: width, height, codec
    VideoFrame = 0x31,      // computer -> tablet: one encoded frame

    Pointer = 0x40,         // tablet -> computer: down/move/up at normalized x, y
    ClientScreen = 0x41,    // tablet -> computer: tablet screen size and rotation changed

    Ping = 0x50,
    Pong = 0x51,
    Bye = 0x5F,
}

public static class Wire
{
    public const int ProtocolVersion = 2;
    public const int DefaultPort = 7878;
    public const int DiscoveryPort = 7879;      // UDP on the computer: tablets looking for computers
    public const int TabletPort = 7880;         // UDP on the tablet: computers looking for tablets
    public const int BrowserPort = 7881;        // TCP on the computer: the page behind the QR code

    public const int MaxControlLength = 64 * 1024;
    public const int MaxVideoLength = 16 * 1024 * 1024;

    public static void WriteFrame(Stream s, MessageType type, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(header[1..], (uint)payload.Length);
        s.Write(header);
        if (payload.Length > 0) s.Write(payload);      // an empty write would still cost a TLS record
        s.Flush();
    }

    public static void WriteFrame(Stream s, MessageType type, KvMessage message) =>
        WriteFrame(s, type, message.ToBytes());

    /// <summary>Reads one frame. Returns null at a clean end of stream.</summary>
    public static (MessageType Type, byte[] Payload)? ReadFrame(Stream s)
    {
        var header = new byte[5];
        if (!ReadExactly(s, header, allowEof: true)) return null;
        var type = (MessageType)header[0];
        uint len = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
        int max = type == MessageType.VideoFrame ? MaxVideoLength : MaxControlLength;
        if (len > max) throw new InvalidDataException($"Message {type} too long ({len} bytes).");
        var payload = new byte[len];
        ReadExactly(s, payload, allowEof: false);
        return (type, payload);
    }

    public static (MessageType Type, byte[] Payload) Expect(Stream s, params MessageType[] types)
    {
        var f = ReadFrame(s) ?? throw new EndOfStreamException("Connection closed.");
        if (Array.IndexOf(types, f.Type) < 0)
            throw new InvalidDataException($"Unexpected message {f.Type}.");
        return f;
    }

    private static bool ReadExactly(Stream s, byte[] buf, bool allowEof)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = s.Read(buf, read, buf.Length - read);
            if (n == 0)
            {
                if (allowEof && read == 0) return false;
                throw new EndOfStreamException("Connection closed mid-message.");
            }
            read += n;
        }
        return true;
    }

    public static byte[] Pointer(byte action, float x, float y)
    {
        var b = new byte[9];
        b[0] = action;
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(1), x);
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(5), y);
        return b;
    }

    public static PointerEvent ParsePointer(byte[] p)
    {
        if (p.Length != 9) throw new InvalidDataException("Bad pointer message.");
        var action = p[0] switch
        {
            0 => PointerAction.Down,
            1 => PointerAction.Move,
            2 => PointerAction.Up,
            _ => throw new InvalidDataException("Bad pointer action."),
        };
        float x = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(1));
        float y = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(5));
        if (!float.IsFinite(x) || !float.IsFinite(y)) throw new InvalidDataException("Bad pointer position.");
        return new PointerEvent(action, Math.Clamp(x, 0f, 1f), Math.Clamp(y, 0f, 1f));
    }
}

public enum PointerAction { Down, Move, Up }

public readonly record struct PointerEvent(PointerAction Action, float X, float Y);

/// <summary>Tablet screen in pixels and its rotation in quarter turns (0..3), as Android reports it.</summary>
public readonly record struct ClientScreen(int Width, int Height, int Rotation)
{
    public bool IsPortrait => Height > Width;
}

/// <summary>
/// A small key-value message: u16 count, then for each entry u16 key length, UTF-8 key,
/// u32 value length, value bytes. Simple to implement identically in Kotlin and C#.
/// </summary>
public sealed class KvMessage
{
    private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);

    public KvMessage Set(string key, string value) { _values[key] = Encoding.UTF8.GetBytes(value); return this; }
    public KvMessage Set(string key, byte[] value) { _values[key] = value; return this; }
    public KvMessage Set(string key, int value) => Set(key, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public KvMessage Set(string key, bool value) => Set(key, value ? "1" : "0");

    public bool Has(string key) => _values.ContainsKey(key);
    public byte[] Bytes(string key) => _values.TryGetValue(key, out var v) ? v : throw new InvalidDataException($"Missing field {key}.");
    public string Str(string key) => Encoding.UTF8.GetString(Bytes(key));
    public string? StrOrNull(string key) => _values.TryGetValue(key, out var v) ? Encoding.UTF8.GetString(v) : null;
    public int Int(string key) => int.TryParse(Str(key), System.Globalization.NumberStyles.Integer,
        System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : throw new InvalidDataException($"Bad number in {key}.");
    public int IntOr(string key, int fallback) => Has(key) ? Int(key) : fallback;
    public bool Bool(string key) => Has(key) && Str(key) == "1";

    public byte[] ToBytes()
    {
        using var ms = new MemoryStream();
        Span<byte> b4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(b4, (ushort)_values.Count);
        ms.Write(b4[..2]);
        foreach (var (k, v) in _values)
        {
            var kb = Encoding.UTF8.GetBytes(k);
            BinaryPrimitives.WriteUInt16BigEndian(b4, (ushort)kb.Length);
            ms.Write(b4[..2]);
            ms.Write(kb);
            BinaryPrimitives.WriteUInt32BigEndian(b4, (uint)v.Length);
            ms.Write(b4);
            ms.Write(v);
        }
        return ms.ToArray();
    }

    public static KvMessage Parse(byte[] data)
    {
        var m = new KvMessage();
        int pos = 0;
        int count = Read16(data, ref pos);
        for (int i = 0; i < count; i++)
        {
            string key = Encoding.UTF8.GetString(Take(data, ref pos, Read16(data, ref pos)));
            m._values[key] = Take(data, ref pos, Read32(data, ref pos));
        }
        if (pos != data.Length) throw new InvalidDataException("Trailing bytes in message.");
        return m;
    }

    private static int Read16(byte[] d, ref int pos)
    {
        if (pos + 2 > d.Length) throw new InvalidDataException("Truncated message.");
        int v = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(pos));
        pos += 2;
        return v;
    }

    private static long Read32(byte[] d, ref int pos)
    {
        if (pos + 4 > d.Length) throw new InvalidDataException("Truncated message.");
        long v = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(pos));
        pos += 4;
        return v;
    }

    private static byte[] Take(byte[] d, ref int pos, long n)
    {
        if (n > d.Length - pos) throw new InvalidDataException("Truncated message.");
        var v = d.AsSpan(pos, (int)n).ToArray();
        pos += (int)n;
        return v;
    }
}
