# Contributing to AWC

Thanks for helping. Bug reports, fixes and ideas are all welcome.

## Reporting

- Bugs and ideas: [open an issue](https://github.com/suhasdhumal/AirWireConnect/issues/new/choose).
  The apps' **Send feedback** item fills in the version and OS for you.
- Security problems: report them privately, see [SECURITY.md](SECURITY.md).

## Building

| Part | Folder | Needs |
|---|---|---|
| Tablet app | `android/` | JDK 17, Android SDK 36. `./gradlew :app:assembleDebug` |
| Protocol tests | `android/protocol`, `windows/Awc.TestHost` | JDK 17, .NET 8 SDK. See below |
| Windows app and host | `windows/` | .NET 8 SDK. `dotnet build windows/AWC.sln` |
| Screen driver | `windows/driver/` | Visual Studio 2022 with the WDK |
| Installer | `windows/installer/` | Inno Setup 6 |

The interop test runs the tablet's protocol code against the real computer protocol code:

```bash
dotnet build windows/Awc.TestHost -c Release -o out/testhost
cd android && AWC_TESTHOST="dotnet ../out/testhost/Awc.TestHost.dll" ./gradlew :protocol:test
```

CI runs all of this on every pull request.

## Pull requests

- Keep each pull request to one change, and explain what a user would see before and after.
- If you change the wire protocol, change both sides, bump `ProtocolVersion`, and update
  [docs/PROTOCOL.md](docs/PROTOCOL.md).
- Never commit keys, certificates, keystores or personal data.
- By contributing you agree that your contribution is licensed under the Apache License 2.0.

## Automated fixes

A maintainer can add the `autofix` label to a bug report. If the repository owner did that and
an API key is configured, an AI agent proposes a fix as a pull request. A person reviews every
such pull request; nothing is merged or released automatically.
