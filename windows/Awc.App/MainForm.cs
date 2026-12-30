using System.Diagnostics;
using Awc.Protocol;
using Awc.Windows;
using Microsoft.Win32;

namespace Awc.App;

/// <summary>
/// The AWC window and tray icon. One Connect button switches the AWC screen on and starts listening
/// for the tablet over Wi-Fi and USB; nothing listens before that. The first time, it shows the
/// pairing code to type on the tablet.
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
    private readonly CheckBox _follow;
    private readonly System.Windows.Forms.Timer _tick, _anim;
    private readonly EventWaitHandle _showEvt;
    private readonly Settings _settings = Settings.Load();
    private readonly DpapiProtector _protector = new();
    private readonly PairingStore _store;
    private HostIdentity? _identity;
    private AwcServer? _server;
    private bool _busy, _exiting, _hadClient;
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
        ClientSize = new Size(S(360), S(600));

        _logo = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, Image = Icon?.ToBitmap(), BackColor = Color.Transparent };
        try { _logo.Image = new Icon(LoadIconStream(), 256, 256).ToBitmap(); } catch (ArgumentException) { }
        Controls.Add(_logo);
        PlaceLogo(1f);

        AddLabel("AWC", new Font("Segoe UI Semibold", 22f), Color.White, S(150), S(46));
        AddLabel("AirWireConnect\u2122", new Font("Segoe UI", 9.5f), _accent, S(194), S(22));
        _status = AddLabel("", Font, _muted, S(220), S(48));

        _codeTitle = AddLabel("Pairing code. Enter it on the tablet:", new Font("Segoe UI", 9f), _muted, S(272), S(20));
        _code = AddLabel("", new Font("Consolas", 30f, FontStyle.Bold), Color.White, S(292), S(56));
        _code.BackColor = _card;

        _connect = MakeButton("Connect", S(360), primary: true);
        _disconnect = MakeButton("Disconnect", S(416), primary: false);
        _connect.Click += (_, _) => StartSharing();
        _disconnect.Click += (_, _) => StopSharing("Disconnected.");

        _pairLink = new LinkLabel
        {
            Text = "Pair a new tablet",
            LinkColor = _accent, ActiveLinkColor = Color.White, VisitedLinkColor = _accent,
            TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.Transparent,
        };
        _pairLink.SetBounds(0, S(472), ClientSize.Width, S(24));
        _pairLink.LinkClicked += (_, _) => OpenPairing();
        Controls.Add(_pairLink);

        _follow = new CheckBox
        {
            Text = "Turn the AWC screen to match the tablet",
            Checked = _settings.FollowTablet, ForeColor = _muted, BackColor = Color.Transparent,
        };
        _follow.SetBounds(S(40), S(506), ClientSize.Width - S(60), S(26));
        _follow.CheckedChanged += (_, _) => { _settings.FollowTablet = _follow.Checked; _settings.Save(); };
        Controls.Add(_follow);

        var feedback = new LinkLabel
        {
            Text = "Send feedback", LinkColor = _muted, ActiveLinkColor = Color.White,
            TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.Transparent, Font = new Font("Segoe UI", 8.5f),
        };
        feedback.SetBounds(0, S(560), ClientSize.Width, S(20));
        feedback.LinkClicked += (_, _) => SendFeedback();
        Controls.Add(feedback);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open AWC", null, (_, _) => ShowMe());
        menu.Items.Add("Connect", null, (_, _) => StartSharing());
        menu.Items.Add("Disconnect", null, (_, _) => StopSharing("Disconnected."));
        menu.Items.Add("Pair a new tablet", null, (_, _) => { ShowMe(); OpenPairing(); });
        menu.Items.Add("Forget paired tablets", null, (_, _) => ForgetTablets());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Send feedback", null, (_, _) => SendFeedback());
        menu.Items.Add("Exit", null, (_, _) => { _exiting = true; StopSharing(null); Close(); });

        _tray = new NotifyIcon { Icon = Icon, Text = "AWC", ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMe(); };

        _tick = new System.Windows.Forms.Timer { Interval = 1000 };
        _tick.Tick += (_, _) => Tick();
        _tick.Start();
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

        SetStatus("Not connected. Click Connect, then tap Connect on the tablet.");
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
        int full = S(120);
        int sz = (int)(full * k);
        _logo.SetBounds((ClientSize.Width - sz) / 2, S(24) + (full - sz) / 2, sz, sz);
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
    }

    private static void Log(string msg)
    {
        try { File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}{Environment.NewLine}"); }
        catch (IOException) { }
    }

    // ---------- Sharing ----------

    private void StartSharing()
    {
        if (_busy || _server != null) return;
        _busy = true;
        Refresh2();
        SetStatus("Starting...");
        bool follow = _follow.Checked;
        new Thread(() =>
        {
            try
            {
                if (!ScreenSwitch.SetOn(true, Log))
                    SetStatus("The AWC screen didn't switch on, so your main screen will be shared. Reinstall AWC if this keeps happening.");

                _identity ??= HostIdentity.LoadOrCreate(AppPaths.IdentityFile, _protector);
                var server = new AwcServer(new AwcServerOptions { HostName = Environment.MachineName }, _identity, _store,
                    new WindowsStreamProvider(new StreamSettings { FollowTablet = follow, Log = Log }));
                server.Event += OnServerEvent;
                server.Start();
                if (_store.Devices.Count == 0) server.OpenPairing(TimeSpan.FromMinutes(10));
                _server = server;

                bool usb = Adb.Reverse(Wire.DefaultPort, Log);
                _hadClient = false;
                _lostSince = DateTime.MinValue;
                SetStatus(_store.Devices.Count == 0
                    ? "Ready. On the tablet, tap Connect and enter this code:"
                    : "Ready. On the tablet, tap Connect." + (usb ? " USB and Wi-Fi both work." : ""));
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
        SetStatus("On the tablet, tap Connect and enter this code:");
        Refresh2();
    }

    private void ForgetTablets()
    {
        if (MessageBox.Show(this, "Forget all paired tablets? They will need the pairing code again.", "AWC",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        _store.ForgetAll();
        Log("Forgot paired tablets.");
        SetStatus("Paired tablets forgotten.");
    }

    private void OnServerEvent(AwcEvent e)
    {
        Log(e.Message);
        switch (e.Kind)
        {
            case AwcEventKind.Connected:
                _hadClient = true;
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
                SetStatus("Tablet disconnected. Waiting for it to come back...");
                break;
        }
        Refresh2();
    }

    private void Tick()
    {
        Refresh2();
        var server = _server;
        if (server == null || _busy) return;
        if (server.HasClient) { _lostSince = DateTime.MinValue; return; }
        if (!_hadClient) return;
        // The tablet reconnects by itself within a few seconds. If it doesn't, take the extra screen away
        // so windows don't stay stranded on a screen nobody can see.
        if (_lostSince == DateTime.MinValue) _lostSince = DateTime.Now;
        else if ((DateTime.Now - _lostSince).TotalSeconds >= 10) StopSharing("Tablet disconnected, so the extra screen was removed.");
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
            p.WaitForExit(timeoutMs);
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

    public static bool Reverse(int port, Action<string> log)
    {
        var adb = Find();
        if (adb == null) return false;
        var devices = ScreenSwitch.Run(adb, "devices", log);
        bool any = devices.Split('\n').Skip(1).Any(l => l.Trim().EndsWith("device", StringComparison.Ordinal));
        if (any) ScreenSwitch.Run(adb, $"reverse tcp:{port} tcp:{port}", log);
        return any;
    }

    public static void RemoveReverse(Action<string> log)
    {
        var adb = Find();
        if (adb != null) ScreenSwitch.Run(adb, $"reverse --remove tcp:{Wire.DefaultPort}", log);
    }
}
