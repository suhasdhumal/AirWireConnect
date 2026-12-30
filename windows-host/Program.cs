using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace SecondScreen.Host;

internal static class Program
{
    private const int DefaultPort = 7878;

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private static readonly IntPtr PerMonitorAwareV2 = new(-4);

    private const int MaxInputLine = 64;                 // "0.12345 0.12345 down" is 20
    private const int WriteTimeoutMs = 5000;

    private sealed class Options
    {
        public int Port = DefaultPort;
        public int? Display;             // null: the PadBridge monitor if installed, else the primary
        public int Fps = 30;
        public long Quality = 65;
        public string Source = "auto";   // auto | shm | gdi
        public IPAddress Bind = IPAddress.Any;
        public bool List;
    }

    private static int Main(string[] args)
    {
        // Real pixels on every monitor, even when the Surface and the tablet use different scaling.
        SetProcessDpiAwarenessContext(PerMonitorAwareV2);

        Options opt;
        try
        {
            opt = ParseArgs(args);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine("Usage: SecondScreenHost [--list] [--display N] [--source auto|shm|gdi] " +
                                    "[--bind IP] [--port 7878] [--fps 30] [--quality 65]");
            return 1;
        }

        if (opt.List)
        {
            var all = Display.All();
            for (int i = 0; i < all.Count; i++)
                Console.WriteLine($"[{i}] {all[i].DeviceName} \"{all[i].Adapter}\" {all[i].Bounds}" +
                                  (all[i].Primary ? " primary" : "") + (all[i].IsPadBridge ? " <- PadBridge" : ""));
            return 0;
        }

        var listener = new TcpListener(opt.Bind, opt.Port);
        listener.Start();
        Console.WriteLine($"Listening on {opt.Bind}:{opt.Port}, source={opt.Source}. Ctrl+C to stop.");
        if (!IPAddress.IsLoopback(opt.Bind))
            Console.WriteLine("WARNING: no authentication or encryption. Anyone who can reach this port can watch " +
                              "the shared screen and click on it. Use USB (--bind 127.0.0.1) or limit the firewall rule to the tablet's IP.");

        while (true)
        {
            using var client = listener.AcceptTcpClient();
            client.NoDelay = true;
            client.SendTimeout = WriteTimeoutMs;         // a tablet that vanished must not block the next one
            client.SendBufferSize = 256 * 1024;          // drop frames here instead of queueing stale ones
            Console.WriteLine($"Client connected: {client.Client.RemoteEndPoint}");
            try
            {
                Serve(client, opt, Display.Select(opt.Display));
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           or InvalidOperationException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Session ended: {ex.Message}");
            }
        }
    }

    private static void Serve(TcpClient client, Options opt, Display display)
    {
        using IFrameSource source = OpenSource(opt, display);
        Console.WriteLine($"Sharing {display.DeviceName} \"{display.Adapter}\" {display.Bounds} via {source.GetType().Name}");
        var stream = client.GetStream();

        // Header: "SSDK" + width + height
        stream.Write(Encoding.ASCII.GetBytes("SSDK"));
        WriteInt32(stream, source.Width);
        WriteInt32(stream, source.Height);
        stream.Flush();

        var session = new Session();
        var inputThread = new Thread(() => ReadInput(stream, display.Bounds, session)) { IsBackground = true };
        inputThread.Start();

        var jpeg = GetJpegEncoder();
        using var encParams = new EncoderParameters(1);
        encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, opt.Quality);

        var frameInterval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, opt.Fps));
        using var frame = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppRgb);
        using var ms = new MemoryStream(1 << 20);
        var clock = Stopwatch.StartNew();

        while (session.Running)
        {
            var t0 = clock.Elapsed;

            if (source.Grab(frame))
            {
                ms.SetLength(0);
                frame.Save(ms, jpeg, encParams);
                WriteInt32(stream, (int)ms.Length);
                ms.WriteTo(stream);
                stream.Flush();
            }

            var spent = clock.Elapsed - t0;
            if (spent < frameInterval)
                Thread.Sleep(frameInterval - spent);
        }
    }

    private static void ReadInput(NetworkStream stream, Rectangle b, Session session)
    {
        bool pressed = false;
        try
        {
            string? line;
            while ((line = ReadLine(stream)) != null)
            {
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length != 3) continue;
                if (!float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var nx) || !float.IsFinite(nx)) continue;
                if (!float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ny) || !float.IsFinite(ny)) continue;

                nx = Math.Clamp(nx, 0f, 1f);
                ny = Math.Clamp(ny, 0f, 1f);
                int x = b.Left + (int)Math.Round(nx * (b.Width - 1));
                int y = b.Top + (int)Math.Round(ny * (b.Height - 1));
                SetCursorPos(x, y);

                switch (p[2])
                {
                    case "down" when !pressed:
                        mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
                        pressed = true;
                        break;
                    case "up" when pressed:
                        mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
                        pressed = false;
                        break;
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            // The tablet dropped off mid-drag: do not leave Windows with the button held down.
            if (pressed) mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
            session.Running = false;
        }
    }

    /// <summary>Reads one ASCII line. Returns null at end of stream or if a line is too long to be ours.</summary>
    private static string? ReadLine(Stream s)
    {
        var line = new StringBuilder(32);
        while (line.Length < MaxInputLine)
        {
            int c = s.ReadByte();
            if (c < 0) return null;
            if (c == '\n') return line.ToString();
            line.Append((char)c);
        }
        return null;
    }

    private static IFrameSource OpenSource(Options opt, Display display)
    {
        // The driver only publishes its own monitor, so shared memory is right only for that display.
        // Using it for another one would show one screen and click on a different one.
        if (opt.Source == "shm" && !display.IsPadBridge)
            throw new InvalidOperationException("--source shm needs the PadBridge virtual display. Check --list.");

        if (opt.Source != "gdi" && display.IsPadBridge)
        {
            try
            {
                return new SharedFrameSource();
            }
            catch (Exception ex) when (opt.Source == "auto" &&
                                       (ex is IOException or InvalidOperationException or UnauthorizedAccessException))
            {
                Console.WriteLine($"Shared frame source unavailable ({ex.Message}); falling back to GDI.");
            }
        }
        return new GdiFrameSource(display.Bounds);
    }

    private static ImageCodecInfo GetJpegEncoder() =>
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static void WriteInt32(Stream s, int v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static Options ParseArgs(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"{name} needs a value.");
            switch (name)
            {
                case "--list": o.List = true; break;
                case "--port": o.Port = int.Parse(Value()); break;
                case "--bind": o.Bind = IPAddress.Parse(Value()); break;
                case "--display": o.Display = int.Parse(Value()); break;
                case "--fps": o.Fps = int.Parse(Value()); break;
                case "--quality": o.Quality = long.Parse(Value()); break;
                case "--source":
                    o.Source = Value().ToLowerInvariant();
                    if (o.Source is not ("auto" or "shm" or "gdi"))
                        throw new ArgumentException($"Unknown source: {o.Source}");
                    break;
                default: throw new ArgumentException($"Unknown argument: {name}");
            }
        }
        return o;
    }

    private sealed class Session
    {
        public volatile bool Running = true;
    }
}

/// <summary>One active monitor, in physical pixels. Queried fresh so monitors added later are seen.</summary>
internal sealed record Display(string DeviceName, string Adapter, Rectangle Bounds, bool Primary)
{
    private const string PadBridgeAdapter = "PadBridge Virtual Display";   // DeviceName in SecondScreenIdd.inf
    public bool IsPadBridge => Adapter == PadBridgeAdapter;

    public static Display Select(int? index)
    {
        var all = All();
        if (index is int i)
            return i >= 0 && i < all.Count ? all[i]
                : throw new InvalidOperationException($"Invalid --display {i}. Run with --list.");
        return all.Find(d => d.IsPadBridge) ?? all.Find(d => d.Primary)
            ?? throw new InvalidOperationException("No active display.");
    }

    public static List<Display> All()
    {
        var adapters = new Dictionary<string, string>();
        var dd = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref dd, 0); i++)
            adapters[dd.DeviceName] = dd.DeviceString;

        var result = new List<Display>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var mi = new MonitorInfoEx { cbSize = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfoW(monitor, ref mi))
                result.Add(new Display(mi.szDevice, adapters.GetValueOrDefault(mi.szDevice, "?"),
                    Rectangle.FromLTRB(mi.Left, mi.Top, mi.Right, mi.Bottom), (mi.dwFlags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        result.Sort((a, b) => string.CompareOrdinal(a.DeviceName, b.DeviceName));
        return result;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevicesW(string? device, uint index, ref DisplayDevice info, uint flags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int cbSize;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }
}

internal interface IFrameSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    /// <summary>Fills dst (32bpp RGB, Width x Height). Returns false if no new frame is available.</summary>
    bool Grab(Bitmap dst);
}

/// <summary>Captures any monitor on the desktop with GDI. Slower than shared memory, needs no driver.</summary>
internal sealed class GdiFrameSource : IFrameSource
{
    private readonly Rectangle _bounds;
    public GdiFrameSource(Rectangle bounds) => _bounds = bounds;
    public int Width => _bounds.Width;
    public int Height => _bounds.Height;

    public bool Grab(Bitmap dst)
    {
        using var g = Graphics.FromImage(dst);
        try
        {
            g.CopyFromScreen(_bounds.Location, Point.Empty, _bounds.Size);
            return true;
        }
        catch (Win32Exception)
        {
            return false;    // lock screen or UAC prompt: keep the session and try again next frame
        }
    }

    public void Dispose() { }
}

/// <summary>Reads BGRA frames published by the SecondScreenIdd driver.</summary>
internal sealed class SharedFrameSource : IFrameSource
{
    private const string Name = @"Global\SecondScreenFrame";
    private const uint Magic = 0x31465353; // "SSF1"
    private const long PixelOffset = 64;
    private const int SeqOffset = 16;

    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte[] _buffer;
    private readonly Stopwatch _sinceSent = Stopwatch.StartNew();
    private int? _lastSeq;

    public int Width { get; }
    public int Height { get; }

    public SharedFrameSource()
    {
        _mmf = MemoryMappedFile.OpenExisting(Name, MemoryMappedFileRights.Read);
        try
        {
            _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (_view.ReadUInt32(0) != Magic)
                throw new InvalidOperationException("Driver has not published a frame yet.");
            Width = _view.ReadInt32(4);
            Height = _view.ReadInt32(8);
            long bytes = (long)Width * Height * 4;
            if (Width <= 0 || Height <= 0 || PixelOffset + bytes > _view.Capacity)
                throw new InvalidOperationException("Shared frame header is invalid.");
            _buffer = new byte[bytes];
        }
        catch
        {
            _mmf.Dispose();
            throw;
        }
    }

    public bool Grab(Bitmap dst)
    {
        // Seqlock: retry if the driver is mid-write (odd seq) or changed the frame while we copied.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int s1 = _view.ReadInt32(SeqOffset);
            if ((s1 & 1) != 0) { Thread.Sleep(1); continue; }

            // Nothing changed on screen: skip it, but repeat once a second so a dead link is noticed.
            if (s1 == _lastSeq && _sinceSent.ElapsedMilliseconds < 1000) return false;

            _view.ReadArray(PixelOffset, _buffer, 0, _buffer.Length);

            Thread.MemoryBarrier();
            int s2 = _view.ReadInt32(SeqOffset);
            if (s1 != s2) continue;

            var data = dst.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                Marshal.Copy(_buffer, 0, data.Scan0, _buffer.Length);
            }
            finally
            {
                dst.UnlockBits(data);
            }
            _lastSeq = s1;
            _sinceSent.Restart();
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        _view.Dispose();
        _mmf.Dispose();
    }
}
