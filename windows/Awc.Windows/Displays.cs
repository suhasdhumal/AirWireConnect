using System.Drawing;
using System.Runtime.InteropServices;
using Awc.Protocol;

namespace Awc.Windows;

/// <summary>One active monitor, in physical pixels. Queried fresh, so monitors added later are seen.</summary>
public sealed record Display(string DeviceName, string Adapter, Rectangle Bounds, bool Primary)
{
    /// <summary>DeviceName in windows/driver/AwcIdd/AwcIdd.inf.</summary>
    public const string AwcAdapter = "AWC Virtual Display";

    public bool IsAwc => Adapter.Equals(AwcAdapter, StringComparison.OrdinalIgnoreCase);

    public static Display Select(int? index)
    {
        var all = All();
        if (index is int i)
            return i >= 0 && i < all.Count ? all[i]
                : throw new InvalidOperationException($"Invalid display {i}. Run awc-host --list.");
        return all.Find(d => d.IsAwc) ?? all.Find(d => d.Primary)
            ?? throw new InvalidOperationException("No active display.");
    }

    public static Display? FindAwc() => All().Find(d => d.IsAwc);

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

    /// <summary>
    /// Sets the AWC screen to the driver mode that best matches the tablet: same orientation, closest
    /// shape, then the most pixels. The driver offers portrait modes too, so no rotation is needed and
    /// the fast shared-memory capture keeps working. Returns null on success, else a message.
    /// </summary>
    public string? MatchTablet(ClientScreen tablet)
    {
        if (tablet.Width <= 0 || tablet.Height <= 0) return null;
        bool portrait = tablet.IsPortrait;
        double aspect = (double)tablet.Width / tablet.Height;
        long tabletPixels = (long)tablet.Width * tablet.Height;

        int bestW = 0, bestH = 0;
        double bestScore = double.MaxValue;
        for (int i = 0; i < 1000; i++)
        {
            var m = NewDevMode();
            if (!EnumDisplaySettingsW(DeviceName, i, ref m)) break;
            int w = m.dmPelsWidth, h = m.dmPelsHeight;
            if (w <= 0 || h <= 0 || (h > w) != portrait) continue;
            long px = (long)w * h;
            // Shape matters most; then prefer the largest mode not bigger than the tablet.
            double score = Math.Abs((double)w / h - aspect) * 1e6 + (px > tabletPixels ? 1e5 : 0) - px / 1e3;
            if (score < bestScore) { bestScore = score; bestW = w; bestH = h; }
        }
        if (bestW == 0) return portrait ? "The AWC screen has no portrait mode. Update the AWC driver." : null;

        var cur = NewDevMode();
        if (!EnumDisplaySettingsW(DeviceName, EnumCurrentSettings, ref cur)) return "Couldn't read the AWC screen settings.";
        if (cur.dmPelsWidth == bestW && cur.dmPelsHeight == bestH && cur.dmDisplayOrientation == 0) return null;

        cur.dmPelsWidth = bestW;
        cur.dmPelsHeight = bestH;
        cur.dmDisplayOrientation = 0;
        cur.dmFields = DmPelsWidth | DmPelsHeight | DmDisplayOrientation;
        int r = ChangeDisplaySettingsExW(DeviceName, ref cur, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero);
        return r == 0 ? null : $"Windows refused the screen change (code {r}).";
    }

    private const int EnumCurrentSettings = -1;
    private const int DmDisplayOrientation = 0x80, DmPelsWidth = 0x80000, DmPelsHeight = 0x100000;
    private const int CdsUpdateRegistry = 1;

    private static DevMode NewDevMode() => new() { dmSize = (short)Marshal.SizeOf<DevMode>() };

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevicesW(string? device, uint index, ref DisplayDevice info, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsW(string device, int mode, ref DevMode dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettingsExW(string device, ref DevMode dm, IntPtr hwnd, int flags, IntPtr param);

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
}
