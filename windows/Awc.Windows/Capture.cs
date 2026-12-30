using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace Awc.Windows;

public interface IFrameSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    /// <summary>Fills dst (32bpp RGB, Width x Height). Returns false if there is no new frame.</summary>
    bool Grab(Bitmap dst);
}

/// <summary>Captures any monitor with GDI, mouse pointer included. Slower than the driver's frames, needs no driver.</summary>
public sealed class GdiFrameSource : IFrameSource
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
        }
        catch (Win32Exception)
        {
            return false;    // lock screen or an elevation prompt: keep the session and try again
        }
        DrawCursor(g);
        return true;
    }

    private void DrawCursor(Graphics g)
    {
        var ci = new CursorInfo { cbSize = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & 1) == 0 || ci.hCursor == IntPtr.Zero) return;
        if (!_bounds.Contains(ci.x, ci.y)) return;
        int hotX = 0, hotY = 0;
        if (GetIconInfo(ci.hCursor, out var ii))
        {
            hotX = ii.xHotspot; hotY = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
        IntPtr hdc = g.GetHdc();
        try { DrawIconEx(hdc, ci.x - _bounds.Left - hotX, ci.y - _bounds.Top - hotY, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3); }
        finally { g.ReleaseHdc(hdc); }
    }

    public void Dispose() { }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public int cbSize; public int flags; public IntPtr hCursor; public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo pci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out IconInfo info);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr hIcon, int w, int h, int step, IntPtr brush, int flags);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
}

/// <summary>
/// Reads BGRA frames that the AWC driver publishes in shared memory "Global\AwcFrame".
/// Layout: u32 magic "AWF1", i32 width, i32 height, i32 stride, i32 sequence (odd while writing), pixels at 64.
/// </summary>
public sealed class SharedFrameSource : IFrameSource
{
    public const string Name = @"Global\AwcFrame";
    private const uint Magic = 0x31465741;   // "AWF1"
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
                throw new InvalidOperationException("The AWC driver has not published a frame yet.");
            Width = _view.ReadInt32(4);
            Height = _view.ReadInt32(8);
            long bytes = (long)Width * Height * 4;
            if (Width <= 0 || Height <= 0 || PixelOffset + bytes > _view.Capacity)
                throw new InvalidOperationException("The shared frame header is invalid.");
            _buffer = new byte[bytes];
        }
        catch
        {
            _mmf.Dispose();
            throw;
        }
    }

    /// <summary>The size the driver currently writes. Differs from Width/Height after a mode change.</summary>
    public Size CurrentSize => new(_view.ReadInt32(4), _view.ReadInt32(8));

    public bool Grab(Bitmap dst)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int s1 = _view.ReadInt32(SeqOffset);
            if ((s1 & 1) != 0) { Thread.Sleep(1); continue; }

            // Nothing changed on screen: skip, but resend once a second so a dead link is noticed.
            if (s1 == _lastSeq && _sinceSent.ElapsedMilliseconds < 1000) return false;
            if (_view.ReadInt32(4) != Width || _view.ReadInt32(8) != Height) return false;

            _view.ReadArray(PixelOffset, _buffer, 0, _buffer.Length);
            Thread.MemoryBarrier();
            if (s1 != _view.ReadInt32(SeqOffset)) continue;

            var data = dst.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try { Marshal.Copy(_buffer, 0, data.Scan0, _buffer.Length); }
            finally { dst.UnlockBits(data); }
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
