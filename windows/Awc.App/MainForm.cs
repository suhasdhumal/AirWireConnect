using System.Diagnostics;
using Awc.Protocol;
using Awc.Windows;
using Microsoft.Win32;

namespace Awc.App;

/// <summary>
/// The AWC window and tray icon. Lists the tablets nearby by name; clicking one switches the AWC screen
/// on, starts listening and asks that tablet to connect. Connect does the same and waits for any paired
/// tablet. Nothing listens before that. The first time, it shows the pairing code to type on the tablet.
/// </summary>
internal sealed class MainForm : Form
{
    private const string RepoUrl = "https://github.com/suhasdhumal/AirWireConnect";

    private readonly Color _bg = Color.FromArgb(14, 22, 48);
    private readonly Color _card = Color.FromArgb(24, 34, 70);
    private readonly Color _accent = Color.FromArgb(34, 184, 240);
    private readonly Color _muted = Color.FromArgb(170, 190, 230);

    private readonly NotifyIcon _tray;
    private readonly PictureBox _logo;
    private readonly Label _status, _codeTitle, _code;
    private readonly Button _connect, _disconnect;
    private readonly LinkLabel _pairLink;
    private readonly Panel _list;
    private readonly CheckBox _follow;
    private readonly System.Windows.Forms.Timer _tick, _anim;
    private readonly EventWaitHandle _showEvt;
    private readonly Settings _settings = Settings.Load();
    private readonly DpapiProtector _protector = new();
    private readonly PairingStore _store;
    private HostIdentity? _identity;
    private AwcServer? _server;
    private bool _busy, _exiting, _hadClient;
    private volatile bool _looking;
    private string? _clientName;
    private string _listKey = "-";
    private Tablets _tablets = new([], []);
    private DateTime _lostSince = DateTime.MinValue;
    private int _animStep;
    private readonly float _scale;

    private int S(int v) => (int)Math.Round(v * _scale);

    public MainForm(EventWaitHandle showEvt, bool showNow)
    {
        _showEvt = showEvt;
        _store = new PairingStore(AppPaths.PairingsFile, _protector);

        Text = "AWC - AirWireConnect";
        Icon = LoadIcon();
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = _bg;
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.None;           // laid out in pixels below, scaled by hand
        using (var g = CreateGraphics()) _scale = g.DpiX / 96f;
        ClientSize = new Size(S(360), S(676));
        CenterToScreen();                             // measuring the DPI above placed the window before it had its size

        _logo = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, Image = Icon?.ToBitmap(), BackColor = Color.Transparent };
        try { _logo.Image = new Icon(LoadIconStream(), 256, 256).ToBitmap(); } catch (ArgumentException) { }
        Controls.Add(_logo);
        PlaceLogo(1f);

        AddLabel("AWC", new Font("Segoe UI Semibold", 22f), Color.White, S(104), S(42));
        AddLabel("AirWireConnect\u2122", new Font("Segoe UI", 9.5f), _accent, S(144), S(22));
        _status = AddLabel("", Font, _muted, S(168), S(48));

        _codeTitle = AddLabel("Pairing code. Enter it on the device:", new Font("Segoe UI", 9f), _muted, S(218), S(20));
        _code = AddLabel("", new Font("Consolas", 30f, FontStyle.Bold), Color.White, S(238), S(50));
        _code.BackColor = _card;

        var listTitle = AddLabel("Devices nearby", new Font("Segoe UI Semibold", 10f), Color.White, S(298), S(22));
        listTitle.TextAlign = ContentAlignment.MiddleLeft;
        _list = new Panel { AutoScroll = true, BackColor = _card };
        _list.SetBounds(S(16), S(322), ClientSize.Width - S(32), S(150));
        Controls.Add(_list);

        int half = (ClientSize.Width - S(40)) / 2;
        _connect = MakeButton("Connect", S(484), primary: true);
        _disconnect = MakeButton("Disconnect", S(484), primary: false);
        _connect.SetBounds(S(16), S(484), half, S(44));
        _disconnect.SetBounds(S(24) + half, S(484), half, S(44));
        _connect.Click += (_, _) => StartSharing();
        _disconnect.Click += (_, _) => StopSharing("Disconnected.");

        _pairLink = new LinkLabel
        {
            Text = "Pair a new device",
            LinkColor = _accent, ActiveLinkColor = Color.White, VisitedLinkColor = _accent,
            TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.Transparent,
        };
        _pairLink.SetBounds(0, S(564), ClientSize.Width, S(24));
        _pairLink.LinkClicked += (_, _) => OpenPairing();
        Controls.Add(_pairLink);

        var noApp = new LinkLabel
        {
            Text = "No app on the device? Show a QR code",
            LinkColor = _accent, ActiveLinkColor = Color.White, VisitedLinkColor = _accent,
            TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.Transparent,
        };
        noApp.SetBounds(0, S(538), ClientSize.Width, S(24));
        noApp.LinkClicked += (_, _) => ShowQr();
        Controls.Add(noApp);

        _follow = new CheckBox
        {
            Text = "Turn the AWC screen to match the device",
            Checked = _settings.FollowTablet, ForeColor = _muted, BackColor = Color.Transparent,
        };
        _follow.SetBounds(S(40), S(596), ClientSize.Width - S(60), S(26));
        _follow.CheckedChanged += (_, _) => { _settings.FollowTablet = _follow.Checked; _settings.Save(); };
        Controls.Add(_follow);

        var feedback = new LinkLabel
        {
            Text = "Send feedback", LinkColor = _muted, ActiveLinkColor = Color.White,
            TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.Transparent, Font = new Font("Segoe UI", 8.5f),
        };
        feedback.SetBounds(0, S(636), ClientSize.Width, S(20));
        feedback.LinkClicked += (_, _) => SendFeedback();
        Controls.Add(feedback);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open AWC", null, (_, _) => ShowMe());
        menu.Items.Add("Connect", null, (_, _) => StartSharing());
        menu.Items.Add("Disconnect", null, (_, _) => StopSharing("Disconnected."));
        menu.Items.Add("Pair a new device", null, (_, _) => { ShowMe(); OpenPairing(); });
        menu.Items.Add("Connect without the app", null, (_, _) => { ShowMe(); ShowQr(); });
        menu.Items.Add("Forget paired devices", null, (_, _) => ForgetTablets());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Send feedback", null, (_, _) => SendFeedback());
        menu.Items.Add("Exit", null, (_, _) => { _exiting = true; StopSharing(null); Close(); });

        _tray = new NotifyIcon { Icon = Icon, Text = "AWC", ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMe(); };

        _tick = new System.Windows.Forms.Timer { Interval = 1000 };
        _tick.Tick += (_, _) => Tick();
        _tick.Start();
        new Thread(LookLoop) { IsBackground = true, Name = "awc-look" }.Start();
        _anim = new System.Windows.Forms.Timer { Interval = 16 };
        _anim.Tick += (_, _) => AnimTick();

        new Thread(() =>
        {
            while (true)
            {
                _showEvt.WaitOne();
                try { BeginInvoke(ShowMe); } catch (InvalidOperationException) { }
            }
        }) { IsBackground = true }.Start();

        SetStatus("Open AWC on the device, then click its name below.");
        Refresh2();
        Log("App started.");
        if (!showNow)
        {
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
            Load += (_, _) => { Hide(); ShowInTaskbar = true; WindowState = FormWindowState.Normal; };
        }
        else
        {
            Shown += (_, _) => PlayIntro();
        }
    }

    // ---------- Look ----------

    private static Stream LoadIconStream() =>
        typeof(MainForm).Assembly.GetManifestResourceStream("AWC.ico") ?? throw new ArgumentException("icon");

    private static Icon? LoadIcon()
    {
        try { return new Icon(LoadIconStream()); } catch (ArgumentException) { return null; }
    }

    private Label AddLabel(string text, Font font, Color color, int y, int h)
    {
        var l = new Label { Text = text, Font = font, ForeColor = color, TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.Transparent };
        l.SetBounds(S(16), y, ClientSize.Width - S(32), h);
        Controls.Add(l);
        return l;
    }

    private Button MakeButton(string text, int y, bool primary)
    {
        var b = new Button
        {
            Text = text, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            BackColor = primary ? _accent : _card, ForeColor = primary ? Color.FromArgb(8, 20, 40) : Color.White,
            Font = new Font("Segoe UI Semibold", 11f),
        };
        b.FlatAppearance.BorderSize = primary ? 0 : 1;
        b.FlatAppearance.BorderColor = Color.FromArgb(60, 80, 130);
        b.SetBounds(S(40), y, ClientSize.Width - S(80), S(46));
        Controls.Add(b);
        return b;
    }

    private void PlaceLogo(float k)
    {
        int full = S(84);
        int sz = (int)(full * k);
        _logo.SetBounds((ClientSize.Width - sz) / 2, S(16) + (full - sz) / 2, sz, sz);
    }

    private void PlayIntro() { _animStep = 0; _anim.Start(); }

    private void AnimTick()
    {
        double t = Math.Min(1.0, ++_animStep / 30.0);
        const double c1 = 1.70158, c3 = c1 + 1;          // ease-out-back: pops past full size, then settles
        double e = 1 + c3 * Math.Pow(t - 1, 3) + c1 * Math.Pow(t - 1, 2);
        PlaceLogo((float)(0.55 + 0.45 * e));
        if (t >= 1) { _anim.Stop(); PlaceLogo(1f); }
    }

    private void ShowMe()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        PlayIntro();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;      // closing the window keeps AWC in the tray
            Hide();
            return;
        }
        _tray.Visible = false;
        base.OnFormClosing(e);
    }

    private void SetStatus(string text)
    {
        if (InvokeRequired) { BeginInvoke(() => SetStatus(text)); return; }
        _status.Text = text;
        string t = "AWC - " + text;
        _tray.Text = t.Length > 63 ? t[..63] : t;
    }

    private void Refresh2()
    {
        if (InvokeRequired) { BeginInvoke(Refresh2); return; }
        bool on = _server != null;
        _connect.Enabled = !_busy && !on;
        _disconnect.Enabled = !_busy && on;
        _pairLink.Visible = on;
        string? code = _server?.PairingCode;
        _codeTitle.Visible = _code.Visible = code != null;
        if (code != null) _code.Text = code[..3] + " " + code[3..];
        ShowTablets();
    }

    // ---------- Tablets nearby ----------

    private sealed record Tablets(IReadOnlyList<NearbyTablet> Wifi, IReadOnlyList<UsbTablet> Usb);

    /// <summary>Looks for tablets while the window is open. In the tray, AWC sends nothing.</summary>
    private void LookLoop()
    {
        IReadOnlyList<UsbTablet> usb = [];
        for (int round = 0; !_exiting; round++)
        {
            if (_looking)
            {
                try
                {
                    if (round % 3 == 0) usb = Adb.Tablets();      // starts a process, so less often
                    _tablets = new Tablets(TabletFinder.Find(LoadIdentity().HostId), usb);
                    Refresh2();
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or InvalidOperationException
                                               or System.Security.Cryptography.CryptographicException)
                {
                    Log("Looking for devices failed: " + ex.Message);
                }
            }
            Thread.Sleep(1500);
        }
    }

    private HostIdentity LoadIdentity()
    {
        lock (_protector) return _identity ??= HostIdentity.LoadOrCreate(AppPaths.IdentityFile, _protector);
    }

    private void ShowTablets()
    {
        var t = _tablets;
        string? connected = _server?.HasClient == true ? _clientName : null;
        bool enabled = !_busy;
        string key = string.Join("\n", t.Wifi.Select(w => $"{w.Address} {w.Name} {w.KnowsUs}").Concat(t.Usb.Select(u => u.ToString())))
                     + $"|{connected}|{enabled}";
        if (key == _listKey) return;                // rebuilding would lose focus and flicker
        _listKey = key;

        _list.SuspendLayout();
        foreach (Control c in _list.Controls.Cast<Control>().ToArray()) c.Dispose();
        int y = 0;
        foreach (var u in t.Usb)
        {
            string note = u.Ready ? "USB cable" : "Allow USB debugging on it";
            AddRow(u.Model, note, "Connect", enabled && u.Ready && connected == null, ref y, () => ConnectUsb(u));
        }
        foreach (var w in t.Wifi)
        {
            bool on = connected == w.Name;
            AddRow(w.Name, on ? "Connected" : w.KnowsUs ? "Wi-Fi" : "Wi-Fi, new. Needs a code once", "Connect",
                enabled && !on, ref y, () => ConnectWifi(w));
        }
        if (y == 0)
        {
            var hint = new Label
            {
                Text = "Looking for devices...\n\nOpen AWC on the device. Both need the same Wi-Fi, and Windows must have that Wi-Fi set to Private.",
                ForeColor = _muted, Font = new Font("Segoe UI", 9f), TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill,
                Padding = new Padding(S(10)),
            };
            _list.Controls.Add(hint);
        }
        _list.ResumeLayout();
    }

    private void AddRow(string name, string note, string action, bool enabled, ref int y, Action click)
    {
        int w = _list.ClientSize.Width - S(18);
        var title = new Label { Text = name, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 10f), AutoEllipsis = true, UseMnemonic = false };
        title.SetBounds(S(10), y + S(6), w - S(110), S(20));
        var sub = new Label { Text = note, ForeColor = _muted, Font = new Font("Segoe UI", 8.5f), AutoEllipsis = true };
        sub.SetBounds(S(10), y + S(26), w - S(110), S(18));
        var b = new Button
        {
            Text = action, AccessibleName = $"{action} {name}", Enabled = enabled, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            BackColor = enabled ? _accent : _card, ForeColor = Color.FromArgb(8, 20, 40), Font = new Font("Segoe UI Semibold", 9f),
        };
        b.FlatAppearance.BorderSize = enabled ? 0 : 1;
        b.FlatAppearance.BorderColor = Color.FromArgb(60, 80, 130);
        b.SetBounds(w - S(90), y + S(9), S(90), S(32));
        b.Click += (_, _) => click();
        _list.Controls.AddRange([title, sub, b]);
        y += S(50);
    }

    /// <summary>Starts sharing if needed, then asks this tablet to connect. It needs no tap on the tablet.</summary>
    private void ConnectWifi(NearbyTablet t) => StartSharing(server =>
    {
        bool known = t.KnowsUs && server.HasPairedTablets;
        if (!known) server.OpenPairing(TimeSpan.FromMinutes(5));
        SetStatus(known ? $"Connecting to {t.Name}..." : $"Enter this code on {t.Name}:");
        TabletFinder.Invite(t, server.Identity.HostId, Environment.MachineName, Wire.DefaultPort);
    });

    /// <summary>Over USB, AWC can also put its app on the tablet first. Android's own USB debugging permission covers this.</summary>
    private void ConnectUsb(UsbTablet t) => StartSharing(server =>
    {
        string apk = ApkPath;
        string? package = Adb.InstalledApp(t, Log);
        bool fresh = package == null;
        if (package == null)
        {
            if (!File.Exists(apk)) { SetStatus("AWC.apk is missing here. Install AWC on the device, or use the QR code."); return; }
            SetStatus($"Installing AWC on {t.Model}. If the device asks, allow it...");
            string result = Adb.Install(t, apk, Log);
            package = Adb.InstalledApp(t, Log);
            if (package == null) { SetStatus("The device refused the app: " + result); return; }
        }
        if (fresh || !server.HasPairedTablets) server.OpenPairing(TimeSpan.FromMinutes(5));
        Adb.Reverse(t, Wire.DefaultPort, Log);
        Adb.Open(t, package, Log);
        SetStatus($"Opening AWC on {t.Model}." + (server.PairingCode != null ? " If it asks, enter this code:" : " If it asks for a code, click Pair a new device."));
    });

    private static string ApkPath => Path.Combine(AppContext.BaseDirectory, "AWC.apk");

    private void ShowQr() => StartSharing(server =>
    {
        try { server.OpenBrowser(ApkPath); }
        catch (System.Net.Sockets.SocketException ex) { SetStatus($"Couldn't open the browser connection: {ex.Message}"); return; }
        BeginInvoke(() =>
        {
            using (var d = new QrDialog(() => Lan.Address() is { } a ? server.BrowserLink(a) : null, S, _bg, Color.White, _muted))
            {
                // Done once a device has connected; the code it used no longer works.
                server.Event += Close;
                d.ShowDialog(this);
                server.Event -= Close;
                void Close(AwcEvent e)
                {
                    if (e.Kind is AwcEventKind.Connected or AwcEventKind.Stopped && d.IsHandleCreated)
                        try { d.BeginInvoke(d.Close); } catch (InvalidOperationException) { }
                }
            }
            server.CloseBrowser();                   // a running browser session goes on; no new one can start
        });
    });

    private static void Log(string msg)
    {
        try { File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}{Environment.NewLine}"); }
        catch (IOException) { }
    }

    // ---------- Sharing ----------

    /// <param name="then">Runs on a background thread once sharing is on, also if it already was.</param>
    private void StartSharing(Action<AwcServer>? then = null)
    {
        if (_busy || (_server != null && then == null)) return;
        _busy = true;
        Refresh2();
        if (_server == null) SetStatus("Starting...");
        bool follow = _follow.Checked;
        new Thread(() =>
        {
            try
            {
                if (_server is { } running) { then!(running); return; }
                if (!ScreenSwitch.SetOn(true, Log))
                    SetStatus("The AWC screen didn't switch on, so your main screen will be shared. Reinstall AWC if this keeps happening.");

                var server = new AwcServer(new AwcServerOptions { HostName = Environment.MachineName }, LoadIdentity(), _store,
                    new WindowsStreamProvider(new StreamSettings { FollowTablet = follow, Log = Log }));
                server.Event += OnServerEvent;
                server.Start();
                _server = server;
                _hadClient = false;
                _lostSince = DateTime.MinValue;
                if (then != null) { then(server); return; }

                if (!server.HasPairedTablets) server.OpenPairing(TimeSpan.FromMinutes(10));
                bool usb = Adb.Reverse(Wire.DefaultPort, Log);
                SetStatus(_store.Devices.Count == 0
                    ? "Ready. On the device, tap Connect and enter this code:"
                    : "Ready. On the device, tap Connect." + (usb ? " USB and Wi-Fi both work." : ""));
            }
            catch (Exception ex)
            {
                Log("Start failed: " + ex);
                SetStatus("Couldn't start: " + ex.Message);
                _server?.Dispose();
                _server = null;
                ScreenSwitch.SetOn(false, Log);
            }
            finally
            {
                _busy = false;
                Refresh2();
            }
        }) { IsBackground = true }.Start();
    }

    private void StopSharing(string? message)
    {
        var server = _server;
        _server = null;
        Refresh2();
        void Work()
        {
            server?.Dispose();
            Adb.RemoveReverse(Log);
            ScreenSwitch.SetOn(false, Log);
            if (message != null) SetStatus(message);
            Log("Stopped: " + (message ?? "exit"));
        }
        if (message == null) Work();                    // exiting: finish before the process ends
        else new Thread(Work) { IsBackground = true }.Start();
    }

    private void OpenPairing()
    {
        if (_server == null) { StartSharing(); return; }
        _server.OpenPairing(TimeSpan.FromMinutes(5));
        SetStatus("On the device, tap Connect and enter this code:");
        Refresh2();
    }

    private void ForgetTablets()
    {
        if (MessageBox.Show(this, "Forget all paired devices? They will need the pairing code again.", "AWC",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        _store.ForgetAll();
        Log("Forgot paired devices.");
        SetStatus("Paired devices forgotten.");
    }

    private void OnServerEvent(AwcEvent e)
    {
        Log(e.Message);
        switch (e.Kind)
        {
            case AwcEventKind.Connected:
                _hadClient = true;
                _clientName = e.DeviceName;
                _lostSince = DateTime.MinValue;
                SetStatus($"Connected to {e.DeviceName}.");
                break;
            case AwcEventKind.Paired:
                SetStatus($"Paired with {e.DeviceName}.");
                break;
            case AwcEventKind.PairingFailed:
                SetStatus("That code didn't match. Try the code shown here again.");
                break;
            case AwcEventKind.Disconnected:
                SetStatus("Device disconnected. Waiting for it to come back...");
                break;
        }
        Refresh2();
    }

    private void Tick()
    {
        _looking = Visible && WindowState != FormWindowState.Minimized;
        Refresh2();
        var server = _server;
        if (server == null || _busy) return;
        if (server.HasClient) { _lostSince = DateTime.MinValue; return; }
        if (!_hadClient) return;
        // The tablet reconnects by itself within a few seconds. If it doesn't, take the extra screen away
        // so windows don't stay stranded on a screen nobody can see.
        if (_lostSince == DateTime.MinValue) _lostSince = DateTime.Now;
        else if ((DateTime.Now - _lostSince).TotalSeconds >= 10) StopSharing("Device disconnected, so the extra screen was removed.");
    }

    private static void SendFeedback()
    {
        string v = typeof(MainForm).Assembly.GetName().Version?.ToString(3) ?? "?";
        string q = $"template=bug_report.yml&component={Uri.EscapeDataString("Windows app")}&version={Uri.EscapeDataString(v)}" +
                   $"&platform={Uri.EscapeDataString("Windows " + Environment.OSVersion.Version)}";
        try { Process.Start(new ProcessStartInfo($"{RepoUrl}/issues/new?{q}") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }
}

/// <summary>User settings in %LOCALAPPDATA%\AWC\settings.txt.</summary>
internal sealed class Settings
{
    public bool FollowTablet { get; set; } = true;
    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.txt");

    public static Settings Load()
    {
        var s = new Settings();
        try
        {
            foreach (var line in File.ReadAllLines(FilePath))
                if (line.StartsWith("follow=", StringComparison.Ordinal)) s.FollowTablet = line.EndsWith('1');
        }
        catch (IOException) { }
        return s;
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, $"follow={(FollowTablet ? 1 : 0)}{Environment.NewLine}"); } catch (IOException) { }
    }
}

/// <summary>
/// Switches the AWC screen on and off. The device can only be enabled by an administrator, so the
/// installer registers two SYSTEM tasks that do only that, which this user may start.
/// </summary>
internal static class ScreenSwitch
{
    public static bool SetOn(bool on, Action<string> log)
    {
        if ((Display.FindAwc() != null) == on) return true;
        if (!DriverInstalled())
        {
            log("AWC display driver not installed.");
            return !on;
        }
        Run("schtasks.exe", $"/run /tn \"AWC Display{(on ? "On" : "Off")}\"", log);
        for (int i = 0; i < 24; i++)
        {
            Thread.Sleep(500);
            if ((Display.FindAwc() != null) == on) { log("AWC screen " + (on ? "on" : "off")); return true; }
        }
        log("AWC screen did not switch " + (on ? "on" : "off"));
        return false;
    }

    private static bool DriverInstalled()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AWC");
        return k?.GetValue("DisplayInstanceId") is string s && s.Length > 0;
    }

    internal static string Run(string file, string args, Action<string> log, int timeoutMs = 15000)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) p.Kill(entireProcessTree: true);
            // A background process it started (adb's server) may keep the pipes open: don't wait for that.
            if (!Task.WaitAll([stdout, stderr], 3000)) { log($"{Path.GetFileName(file)} {args}: output not finished"); return ""; }
            string o = (stdout.Result + stderr.Result).Trim();
            log($"{Path.GetFileName(file)} {args} -> {o.Replace(Environment.NewLine, " | ")}");
            return o;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log($"{file} {args} failed: {ex.Message}");
            return "";
        }
    }
}

/// <summary>USB without Wi-Fi: forwards the tablet's port 7878 to this computer when adb is installed.</summary>
internal static class Adb
{
    private static string? Find()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            try
            {
                var f = Path.Combine(dir.Trim('"'), "adb.exe");
                if (File.Exists(f)) return f;
            }
            catch (ArgumentException) { }
        }
        string[] guesses =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Android\Sdk\platform-tools\adb.exe"),
            @"C:\platform-tools\adb.exe",
        };
        return guesses.FirstOrDefault(File.Exists);
    }

    private static readonly string[] Packages = { "io.github.suhasdhumal.awc", "io.github.suhasdhumal.awc.debug" };

    /// <summary>Tablets on a USB cable with USB debugging on. Empty when adb isn't installed here.</summary>
    public static IReadOnlyList<UsbTablet> Tablets()
    {
        var adb = Find();
        return adb == null ? [] : Parse(ScreenSwitch.Run(adb, "devices -l", _ => { }));
    }

    internal static IReadOnlyList<UsbTablet> Parse(string devices)
    {
        var list = new List<UsbTablet>();
        foreach (var line in devices.Split('\n'))
        {
            // SERIAL  device usb:1-1 product:X model:Some_Model device:Y transport_id:1
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 2 || f[1] is not ("device" or "unauthorized")) continue;
            // Serials go on a command line, so take only ones that look like a serial. Wireless adb has a colon.
            if (!f[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) continue;
            string model = f.FirstOrDefault(x => x.StartsWith("model:", StringComparison.Ordinal))?[6..].Replace('_', ' ') ?? "Android device";
            list.Add(new UsbTablet(f[0], model, f[1] == "device"));
        }
        return list;
    }

    private static string Run(UsbTablet t, string args, Action<string> log, int timeoutMs = 15000) =>
        Find() is { } adb ? ScreenSwitch.Run(adb, $"-s {t.Serial} {args}", log, timeoutMs) : "";

    /// <summary>The package name of AWC on the tablet, or null if it isn't installed.</summary>
    public static string? InstalledApp(UsbTablet t, Action<string> log) =>
        Packages.FirstOrDefault(p => Run(t, $"shell pm path {p}", log).Contains("package:", StringComparison.Ordinal));

    public static string Install(UsbTablet t, string apk, Action<string> log)
    {
        string o = Run(t, $"install \"{apk}\"", log, 120000);
        return o.Length == 0 ? "no answer" : o.Split('\n')[^1].Trim();
    }

    public static void Open(UsbTablet t, string package, Action<string> log) =>
        Run(t, $"shell am start -n {package}/io.github.suhasdhumal.awc.MainActivity", log);

    public static void Reverse(UsbTablet t, int port, Action<string> log) => Run(t, $"reverse tcp:{port} tcp:{port}", log);

    public static bool Reverse(int port, Action<string> log)
    {
        var ready = Tablets().Where(t => t.Ready).ToList();
        foreach (var t in ready) Reverse(t, port, log);
        return ready.Count > 0;
    }

    public static void RemoveReverse(Action<string> log)
    {
        foreach (var t in Tablets().Where(t => t.Ready)) Run(t, $"reverse --remove tcp:{Wire.DefaultPort}", log);
    }
}

internal sealed record UsbTablet(string Serial, string Model, bool Ready);
