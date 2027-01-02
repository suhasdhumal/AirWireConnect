using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Awc.Protocol;

namespace Awc.Windows;

public sealed class StreamSettings
{
    /// <summary>Which monitor to share; null means the AWC screen if installed, else the primary one.</summary>
    public int? Display { get; set; }
    /// <summary>auto: driver frames for the AWC screen, GDI otherwise. shm or gdi force one.</summary>
    public string Source { get; set; } = "auto";
    public long JpegQuality { get; set; } = 70;
    /// <summary>Switch the AWC screen between landscape and portrait modes to match the tablet.</summary>
    public bool FollowTablet { get; set; } = true;
    public Action<string>? Log { get; set; }
}

/// <summary>Streams a Windows monitor to the tablet and turns its touches into mouse input.</summary>
public sealed class WindowsStreamProvider : IStreamProvider
{
    private readonly StreamSettings _s;
    public WindowsStreamProvider(StreamSettings settings) => _s = settings;
    public IVideoSession Open(ClientInfo client) => new Session(_s, client);

    private sealed class Session : IVideoSession
    {
        private readonly StreamSettings _s;
        private readonly ImageCodecInfo _jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        private readonly EncoderParameters _params = new(1);
        private readonly MemoryStream _ms = new(1 << 20);
        private readonly Stopwatch _recheck = Stopwatch.StartNew();
        private readonly object _lock = new();

        private Display _display;
        private IFrameSource? _source;
        private Bitmap? _frame;
        private ClientScreen? _pendingScreen;
        private bool _pressed;

        public Session(StreamSettings s, ClientInfo client)
        {
            _s = s;
            _params.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, s.JpegQuality);
            _display = Display.Select(s.Display);
            if (client.Screen is { } screen) _pendingScreen = screen;
        }

        public EncodedFrame? NextFrame()
        {
            ClientScreen? screen;
            lock (_lock) { screen = _pendingScreen; _pendingScreen = null; }
            if (screen is { } sc) MatchTablet(sc);

            // Monitors can move or change mode (for example after a rotation): check now and then.
            if (_source == null || _recheck.ElapsedMilliseconds > 1000)
            {
                _recheck.Restart();
                Reopen();
            }
            if (_source == null || _frame == null) return null;
            if (!_source.Grab(_frame)) return null;

            _ms.SetLength(0);
            _frame.Save(_ms, _jpeg, _params);
            return new EncodedFrame(_source.Width, _source.Height, _ms.GetBuffer(), (int)_ms.Length);
        }

        private void MatchTablet(ClientScreen sc)
        {
            if (!_s.FollowTablet || !_display.IsAwc) return;
            var err = _display.MatchTablet(sc);
            _s.Log?.Invoke(err == null ? $"Matched the AWC screen to the device ({sc.Width}x{sc.Height})." : err);
            _source?.Dispose();
            _source = null;      // reopen with the new size
        }

        private void Reopen()
        {
            Display current;
            try { current = Display.Select(_s.Display); }
            catch (InvalidOperationException) { return; }

            bool wantShm = _s.Source != "gdi" && current.IsAwc;
            bool sameShape = _source != null && current == _display && _source.Width == current.Bounds.Width
                             && _source.Height == current.Bounds.Height;
            bool shmStale = _source is SharedFrameSource open && open.CurrentSize != new Size(open.Width, open.Height);
            if (sameShape && !shmStale && (_source is SharedFrameSource) == wantShm) return;

            _display = current;
            _source?.Dispose();
            _source = null;

            if (wantShm)
            {
                try
                {
                    var shm = new SharedFrameSource();
                    // Driver frames are only right if they match the monitor as Windows lays it out.
                    if (shm.Width == current.Bounds.Width && shm.Height == current.Bounds.Height) _source = shm;
                    else shm.Dispose();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    if (_s.Source == "shm") throw;
                    _s.Log?.Invoke($"Driver frames unavailable ({ex.Message}); using screen capture.");
                }
            }
            _source ??= new GdiFrameSource(current.Bounds);

            if (_frame == null || _frame.Width != _source.Width || _frame.Height != _source.Height)
            {
                _frame?.Dispose();
                _frame = new Bitmap(_source.Width, _source.Height, PixelFormat.Format32bppRgb);
            }
            _s.Log?.Invoke($"Sharing {current.DeviceName} \"{current.Adapter}\" {current.Bounds} via {_source.GetType().Name}.");
        }

        public void OnClientScreen(ClientScreen screen)
        {
            lock (_lock) _pendingScreen = screen;
        }

        public void OnPointer(PointerEvent e)
        {
            var b = _display.Bounds;
            if (e.X >= 0 && e.Y >= 0)
            {
                int x = b.Left + (int)Math.Round(e.X * (b.Width - 1));
                int y = b.Top + (int)Math.Round(e.Y * (b.Height - 1));
                SetCursorPos(x, y);
            }
            switch (e.Action)
            {
                case PointerAction.Down when !_pressed:
                    mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
                    _pressed = true;
                    break;
                case PointerAction.Up when _pressed:
                    mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
                    _pressed = false;
                    break;
            }
        }

        public void Dispose()
        {
            if (_pressed) mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
            _source?.Dispose();
            _frame?.Dispose();
            _params.Dispose();
            _ms.Dispose();
        }

        private const uint MouseLeftDown = 0x0002;
        private const uint MouseLeftUp = 0x0004;
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    }
}

/// <summary>Encrypts AWC's secrets for the signed-in Windows user (DPAPI).</summary>
public sealed class DpapiProtector : ISecretProtector
{
    private static readonly byte[] Entropy = "AWC pairing v2"u8.ToArray();
    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}

public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\AWC: identity, paired tablets, settings, log.</summary>
    public static string DataDir
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AWC");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static string IdentityFile => Path.Combine(DataDir, "host-identity.bin");
    public static string PairingsFile => Path.Combine(DataDir, "paired-tablets.bin");
    public static string LogFile => Path.Combine(DataDir, "awc.log");

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    /// <summary>Real pixels on every monitor, even when the computer and the AWC screen use different scaling.</summary>
    public static void UsePhysicalPixels()
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
    }
}
