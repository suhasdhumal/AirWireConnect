# PadBridge (project code name: SecondScreen)

PadBridge connects an OPPO Pad Air to a Microsoft Surface Pro 7 so the tablet works as an extended Windows monitor with touch, over USB or the same Wi-Fi network. Code identifiers (`SecondScreenIdd`, `SecondScreenHost`, package `com.example.secondscreen`) keep the original name; the app label shown on the tablet is PadBridge.

## Status

Checked on Linux, without a Surface or an OPPO Pad.

| Part | Checked | Not checked |
|---|---|---|
| `windows-host/` | Builds with .NET 8. Ran under Wine: GDI capture, shared-memory source, touch to clicks, button release after a dropped connection | Real Windows, mixed display scaling |
| `windows-driver/` | Compiles and links against the WDK 10.0.26100 headers and libraries. INF passes `infverif`, EDID passes `edid-decode`. The frame-writing code was read back by the real host, no torn frames | Never loaded by Windows. `SecondScreenIdd.vcxproj` and `Install-Driver.ps1` have not been run |
| `android-client/` | Gradle builds the APK, lint has no errors. The app ran in a simulated Android 14 (Robolectric) against the host: connect, full-screen stream, touch, Back, failed connection | A real tablet, frame rate and latency on one |

## Security: read this first

The TCP link has **no PIN, no authentication and no encryption**. Anyone who can reach port 7878 can watch the shared screen and click on it. Until there is a PIN, use one of these:

- **USB (preferred):** start the host with `--bind 127.0.0.1` and use `adb reverse` (step 3). Nothing listens on the network, and latency is lower.
- **Home Wi-Fi:** limit the firewall rule to the tablet's IP address (step 3). Never use it on public or office Wi-Fi.

While the driver is running, any user signed in at the PC can read the virtual monitor's frames from shared memory.

## Architecture

```
 Windows (Surface Pro 7)                                   Android (OPPO Pad Air)
 ┌──────────────────────────────────────────┐              ┌────────────────────────┐
 │ Apps/windows on virtual monitor          │              │  SecondScreen client    │
 │        │  DWM composes frames            │              │  - TCP connect          │
 │        ▼                                 │   TCP 7878   │  - read JPEG frames     │
 │ SecondScreenIdd (UMDF IddCx driver)      │  ◀────────▶  │  - draw ImageView       │
 │  - virtual 1920x1080@60 monitor (EDID)   │  frames ──▶  │  - touch ──▶ mouse      │
 │  - AcquireBuffer → CopyResource →        │  ◀── touch   │                        │
 │    Map → write BGRA into shared memory   │              └────────────────────────┘
 │        │  "Global\SecondScreenFrame"     │
 │        ▼                                 │
 │ SecondScreenHost.exe (.NET 8)            │
 │  - reads shared memory (or GDI fallback) │
 │  - encodes JPEG, sends length-prefixed   │
 │  - receives touch, SetCursorPos/click    │
 └──────────────────────────────────────────┘
```

### Wire protocol (TCP, port 7878)

1. Host → client, once: ASCII `SSDK`, then `int32` width, `int32` height (big-endian).
2. Host → client, repeated: `int32` length (big-endian), then that many bytes of JPEG.
3. Client → host, text lines: `<nx> <ny> <down|move|up>\n`, where `nx`/`ny` are normalized 0.0–1.0 on the virtual monitor.

### Shared-memory layout (`Global\SecondScreenFrame`)

| Offset | Type | Meaning |
|---|---|---|
| 0 | u32 | Magic `0x31465353` ("SSF1") |
| 4 | i32 | Width |
| 8 | i32 | Height |
| 12 | i32 | Stride in bytes (width × 4) |
| 16 | i32 | Sequence counter; odd = write in progress, even = frame stable |
| 64 | BGRA pixels | Frame data |

## Build and run

Do steps 1 to 3 first. They work without the driver, by sharing a monitor you already have.

### 1. Windows host (.NET 8 SDK)

```powershell
cd windows-host
dotnet publish -c Release -r win-x64 --self-contained false -o ..\dist\host
..\dist\host\SecondScreenHost.exe --list
```

| Option | Default | Meaning |
|---|---|---|
| `--display N` | PadBridge monitor if installed, else primary | Which monitor to share (index from `--list`) |
| `--source auto\|shm\|gdi` | `auto` | `auto` uses the driver's frames for the PadBridge monitor and GDI for any other |
| `--bind IP` | `0.0.0.0` | Address to listen on. `127.0.0.1` means USB only |
| `--port`, `--fps`, `--quality` | 7878, 30, 65 | |

### 2. Android client

Install the prebuilt `PadBridge-debug.apk` with `adb install PadBridge-debug.apk`. To build it yourself, open `android-client/` in Android Studio, or with the Android SDK installed:

```powershell
cd android-client
.\gradlew.bat installDebug
```

### 3. Connect

USB, with USB debugging on:

```powershell
adb reverse tcp:7878 tcp:7878
SecondScreenHost.exe --bind 127.0.0.1 --source gdi
```

In the app enter `127.0.0.1` and tap **Connect**. Back leaves the stream.

Wi-Fi (admin PowerShell, once; replace the address with the tablet's):

```powershell
New-NetFirewallRule -DisplayName "PadBridge" -Direction Inbound -Protocol TCP -LocalPort 7878 `
  -Profile Private -RemoteAddress 192.168.1.50 -Action Allow
SecondScreenHost.exe --source gdi
```

In the app enter the PC's IPv4 address from `ipconfig`.

### 4. Virtual monitor driver

Needs Visual Studio 2022 (C++ desktop workload) and a matching Windows SDK and WDK. Create a restore point first.

```powershell
# Developer PowerShell
cd windows-driver
msbuild SecondScreenIdd\SecondScreenIdd.vcxproj /p:Configuration=Release /p:Platform=x64

# Admin PowerShell
.\Install-Driver.ps1 -PackageDir .\SecondScreenIdd
.\Install-Driver.ps1 -Uninstall       # removes the device, driver package and certificate
```

**Test signing should not be needed.** The driver is user-mode, and `testsigning` governs kernel-mode code. `Install-Driver.ps1` signs with a one-off certificate, trusts it on this PC only, and deletes the private key. Other IddCx drivers install the same way (for example virtual-display-rs), but it has not been tried on this Surface. Avoid `bcdedit /set testsigning on`: it needs Secure Boot off, which can trigger BitLocker recovery, so save your recovery key before touching either.

Then in Settings > System > Display choose **Extend these displays**, raise the scaling for the PadBridge monitor if text is too small, and run the host without `--source`.

If the device shows an error, look at Device Manager and `C:\Windows\INF\setupapi.dev.log`.

## Known limits

- One monitor, fixed at 1920x1080@60. The stream is JPEG at up to 30 fps.
- Touch is the left mouse button only. Clicks do not reach windows running as administrator unless the host does too.
- With `--source gdi` the mouse cursor is not in the picture.

## Next steps

- PIN on the TCP connection
- H.264 hardware encoding (Media Foundation) instead of JPEG
- Selectable resolutions in the EDID
