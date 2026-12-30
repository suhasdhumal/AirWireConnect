<p align="center">
  <img src="brand/awc-logo-512.png" width="160" alt="AWC logo">
</p>

<h1 align="center">AWC (AirWireConnect™)</h1>

<p align="center">Use a tablet as an extra touch screen for your computer, over Wi-Fi or a USB cable.</p>

<p align="center">
  <a href="https://github.com/suhasdhumal/AirWireConnect/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/suhasdhumal/AirWireConnect/actions/workflows/ci.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="License: Apache 2.0" src="https://img.shields.io/badge/license-Apache%202.0-blue.svg"></a>
</p>

AWC adds a real extra monitor to your computer, streams it to your tablet, and turns touches on
the tablet into clicks on the computer. Today it runs on Android tablets and Windows PCs;
iPad and Mac support are planned.

## Platforms

| | Today | Planned |
|---|---|---|
| **Tablet (shows the screen)** | Android 8 or later | iPad (iPadOS) |
| **Computer (shares a screen)** | Windows 10 version 1903 or later, Windows 11, x64 | macOS |

iPad and Mac are not supported yet: there is no app for them in this repository. The protocol is
documented in [docs/PROTOCOL.md](docs/PROTOCOL.md) so that they can be added.

## How it works

1. On the computer, open **AWC** and click **Connect**. The AWC screen appears in Windows.
2. On the tablet, open **AWC** and tap **Connect**. The tablet finds the computer by itself:
   USB first, then Wi-Fi.
3. The first time only, type the 6-digit code the computer shows. After that, Connect is one tap.

Drag windows onto the AWC screen as on any monitor. When the tablet disconnects, the picture is
cleared and the AWC screen is removed from Windows, so nothing is left stranded on it.

## Install

Download from the [latest release](https://github.com/suhasdhumal/AirWireConnect/releases), or
from the artifacts of a [CI run](https://github.com/suhasdhumal/AirWireConnect/actions/workflows/ci.yml).

| Device | File |
|---|---|
| Windows computer | `AWC-Setup-<version>-x64.exe`. Asks for administrator rights once, to install the AWC screen driver |
| Android tablet | `AWC-<version>-android.apk` (from a CI run: `AWC-android-debug.apk`) |

The Windows installer:
- installs `AWC.exe` (no separate .NET install needed) and the AWC screen driver;
- removes the old PadBridge driver, tasks and shortcuts if it finds them;
- lets AWC through Windows Firewall on **Private** networks only;
- optionally starts AWC in the tray when you sign in.

On the tablet, allow installing from your browser or file manager when Android asks.

### USB

- **With adb:** turn on USB debugging on the tablet and install
  [Android platform tools](https://developer.android.com/tools/releases/platform-tools) on the
  computer. AWC sets up `adb reverse` by itself when you click Connect.
- **Without adb:** turn on **USB tethering** on the tablet. The computer then sees the tablet as a
  network, and discovery works over the cable.

## Security

Read [SECURITY.md](SECURITY.md) for the full picture. In short:

- Nothing listens until you click Connect on the computer.
- Tablets pair once with a code, using J-PAKE, so the code is never sent and can't be guessed offline.
- Video and touch are encrypted and authenticated with TLS, and the tablet pins the computer's certificate.
- Report security problems privately: [new security advisory](https://github.com/suhasdhumal/AirWireConnect/security/advisories/new).

## Repository

```
android/            Tablet app (Kotlin). protocol/ is the plain-JVM protocol module.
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
| Tablet app | Built and linted in CI | On a real tablet |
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
- Android tablets and Windows computers only for now. iPad and Mac apps are planned.

## Feedback

Use **Send feedback** in either app, or [open an issue](https://github.com/suhasdhumal/AirWireConnect/issues/new/choose).

## License

[Apache License 2.0](LICENSE). "AWC" and "AirWireConnect" are this project's names and are not
registered trademarks; the license doesn't grant use of them (see [NOTICE](NOTICE)).
