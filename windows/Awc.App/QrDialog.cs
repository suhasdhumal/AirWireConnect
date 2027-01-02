using System.Net;
using Awc.Protocol;
using QRCoder;

namespace Awc.App;

/// <summary>The QR code that opens the screen in a browser, or downloads the Android app. No install needed.</summary>
internal sealed class QrDialog : Form
{
    private readonly Func<string?> _link;
    private readonly PictureBox _qr;
    private readonly Label _text;
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 500 };
    private string? _shown = "";

    public QrDialog(Func<string?> link, Func<int, int> scale, Color back, Color fore, Color muted)
    {
        _link = link;
        Text = "Connect without the app";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = back;
        Font = new Font("Segoe UI", 10f);
        ClientSize = new Size(scale(360), scale(500));

        _text = new Label { ForeColor = fore, TextAlign = ContentAlignment.MiddleCenter };
        _text.SetBounds(scale(20), scale(14), scale(320), scale(66));
        _qr = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.White };
        _qr.SetBounds(scale(40), scale(90), scale(280), scale(280));
        var note = new Label
        {
            ForeColor = muted, Font = new Font("Segoe UI", 9f), TextAlign = ContentAlignment.TopCenter,
            Text = "Both devices must be on the same Wi-Fi.\nThe browser connection is not encrypted, so use it only on Wi-Fi you trust. " +
                   "The app is encrypted and finds this computer by name.",
        };
        note.SetBounds(scale(20), scale(384), scale(320), scale(104));
        Controls.AddRange([_text, _qr, note]);
        _tick.Tick += (_, _) => UpdateCode();
        _tick.Start();
        UpdateCode();
    }

    /// <summary>Each code works once, so a new one appears after a device has used it.</summary>
    private void UpdateCode()
    {
        string? link = _link();
        if (link == _shown) return;
        _shown = link;
        _text.Text = link == null
            ? "No network found. Connect this computer to Wi-Fi."
            : "Scan this with any phone or tablet, open the link, and tap Start.";
        var old = _qr.Image;
        _qr.Image = null;
        old?.Dispose();
        if (link == null) return;
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(link, QRCodeGenerator.ECCLevel.M);
        using var ms = new MemoryStream(new PngByteQRCode(data).GetGraphic(8));
        using var png = Image.FromStream(ms);
        _qr.Image = new Bitmap(png);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tick.Dispose(); _qr.Image?.Dispose(); }
        base.Dispose(disposing);
    }
}
