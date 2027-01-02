<p align="center">
  <img src="brand/awc-logo-512.png" width="160" alt="AWC logo">
</p>

<h1 align="center">AWC (AirWireConnect™)</h1>

<p align="center">Use any tablet or phone as an extra touch screen for your computer, over Wi-Fi or a USB cable.</p>

<p align="center">
  <a href="https://github.com/suhasdhumal/AirWireConnect/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/suhasdhumal/AirWireConnect/actions/workflows/ci.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="License: Apache 2.0" src="https://img.shields.io/badge/license-Apache%202.0-blue.svg"></a>
</p>

AWC adds a real extra monitor to your computer, streams it to your tablet or phone, and turns touches
there into clicks on the computer. It is not tied to any brand or model. Today the computer side runs on Windows;
an iPad app and Mac support are planned.

## Platforms

| | Today | Planned |
|---|---|---|
| **Screen, with the app** | Android tablets and phones, Android 8 or later | iPad and iPhone app |
| **Screen, in a browser** | Any device with a current browser: Android, iPad, iPhone, Chromebook, another computer | |
| **Computer (shares a screen)** | Windows 10 version 1903 or later, Windows 11, x64 | macOS |

The AWC screen takes the shape of each device, upright or on its side: 5:3, 16:10, 16:9, 7:5, 3:2, 4:3,
iPad (23:16) and tall phones (20:9). Other shapes get the closest one, with thin black bars. The largest size is
2560x1600; sharper devices scale it up.

There is no iPad, iPhone or Mac app in this repository yet. The protocol is
documented in [docs/PROTOCOL.md](docs/PROTOCOL.md) so that they can be added.

## How it works

1. Open **AWC** on the device and on the computer. The computer lists nearby devices by name.
2. Click the device's name. The AWC screen appears in Windows and the device connects by itself.
   You can also click **Connect** on both; the device looks for USB first, then Wi-Fi.
3. The first time only, type the 6-digit code the computer shows on the device.

**No app on the device?** Click **Show a QR code** and scan it. It can show the screen in its
browser with nothing to install, or, on Android, download the app from the computer. The browser mode is not
encrypted, so use it only on Wi-Fi you trust.

The device must have AWC or the QR link open to be reachable: Android has no way for a computer to
open or install something on a device that hasn't allowed it. AWC doesn't use Windows' own **Cast**
panel (Miracast), so devices don't appear there.

Drag windows onto the AWC screen as on any monitor. When the device disconnects, the picture is
cleared and the AWC screen is removed from Windows, so nothing is left stranded on it.

## Install

Download from the [latest release](https://github.com/suhasdhumal/AirWireConnect/releases), or
from the artifacts of a [CI run](https://github.com/suhasdhumal/AirWireConnect/actions/workflows/ci.yml).

| Device | File |
|---|---|
| Windows computer | `AWC-Setup-<version>-x64.exe`. Asks for administrator rights once, to install the AWC screen driver |
| Android tablet or phone | `AWC-<version>-android.apk` (from a CI run: `AWC-android-debug.apk`) |

The Windows installer:
- installs `AWC.exe` (no separate .NET install needed) and the AWC screen driver;
- removes the old PadBridge driver, tasks and shortcuts if it finds them;
- puts the Android app next to AWC, so a device can get it by USB or QR code;
- lets AWC through Windows Firewall on **Private** networks only;
- optionally starts AWC in the tray when you sign in.

On Android, allow installing from your browser or file manager when Android asks.

### USB

- **With adb:** turn on USB debugging on the device and install
  [Android platform tools](https://developer.android.com/tools/releases/platform-tools) on the
  computer. The device then appears in the list. Click it, and AWC installs the app if it is missing,
  opens it and connects.
- **Without adb:** turn on **USB tethering** on the device. The computer then sees it as a
  network, and discovery works over the cable.

## Security

Read [SECURITY.md](SECURITY.md) for the full picture. In short:

- Nothing listens until you connect on the computer.
- Devices using the app pair once with a code, using J-PAKE, so the code is never sent and can't be guessed offline.
- Video and touch are encrypted and authenticated with TLS, and the app pins the computer's certificate.
- Report security problems privately: [new security advisory](https://github.com/suhasdhumal/AirWireConnect/security/advisories/new).

## Repository

```
android/            Android app (Kotlin). protocol/ is the plain-JVM protocol module.
windows/
  Awc.Protocol/     Computer protocol: TLS server, pairing, discovery (cross-platform .NET 8)
  Awc.Windows/      Screen capture, input, display modes, DPAPI storage
  Awc.App/          AWC.exe: the window and tray app
  Awc.Host/         awc-host.exe: the same, from the command line
  Awc.TestHost/     Fake-screen computer for the interop tests
  driver/           AwcIdd: IddCx virtual display driver (C++)
  installer/        Inno Setup script and the machine setup script
brand/              Logo and icons
docs/PROTOCOL.md    Wire protocol
```

### Status

| Part | Checked | Not yet checked |
|---|---|---|
| Protocol | Tablet and computer code tested against each other in CI: pairing, wrong code, reconnect, forgotten tablet, touch, rotation | Real networks with client isolation |
| Android app | Built and linted in CI. Layout and the whole connect flow run in a simulator at tablet and phone sizes | On real tablets and phones |
| Browser mode | Headless Chrome, with iPad and phone screen shapes | Safari, Firefox, and real devices |
| Screen shapes | The choice of mode for common tablets and phones | The new modes on real Windows |
| Windows app and host | Built in CI | On real Windows |
| Driver | Built and signed in CI. EDID checked | Loaded by Windows with the new modes |
| Installer | Built in CI | Run on a real PC |

### Command line

`awc-host.exe` does what the app does, for scripts and troubleshooting. It uses the same pairing.

```powershell
awc-host --list                  # monitors, the AWC screen is marked
awc-host --pair                  # start and show a pairing code
awc-host --source gdi --fps 30 --quality 70 --display 1
awc-host --bind 127.0.0.1        # USB only: nothing listens on the network
```

### Build from source

See [CONTRIBUTING.md](CONTRIBUTING.md). Every pull request is built and tested by GitHub Actions,
and releases are built from a version tag into a draft for review.

## Known limits

- The stream is JPEG at up to 30 frames a second. Hardware H.264 is planned.
- Touch acts as the left mouse button.
- Clicks don't reach windows that run as administrator.
- Browser mode is not encrypted, and the device may dim or lock its screen by its own settings.
- On an iPhone the browser may not offer full screen, so its address bar stays visible.
- The computer side is Windows only for now.

## Feedback

Use **Send feedback** in either app, or [open an issue](https://github.com/suhasdhumal/AirWireConnect/issues/new/choose).

## License

[Apache License 2.0](LICENSE). "AWC" and "AirWireConnect" are this project's names and are not
registered trademarks; the license doesn't grant use of them (see [NOTICE](NOTICE)).
