# Security policy

AWC shares your screen and turns tablet touches into mouse clicks, so security problems matter.

## Reporting a problem

Please report security problems **privately**:
[open a private security advisory](https://github.com/suhasdhumal/AirWireConnect/security/advisories/new).
Don't open a public issue, and don't include working exploit code in public places.

You'll get an answer within a week. Fixes ship as a patch release; the advisory is published
after the fix is available, with credit if you want it.

## Supported versions

Only the latest release gets security fixes.

## What AWC protects, and what it doesn't

Protected:

- **Nothing listens until you click Connect** on the computer. Disconnect, or exiting AWC, closes
  the listener and switches the AWC screen off. While its window is open, AWC broadcasts a question
  to find tablets by name and reads the answers, but accepts no connections.
- **Pairing.** A tablet must be paired once with the 6-digit code the computer shows. Pairing uses
  J-PAKE (RFC 8236): the code is never sent, and someone watching the network, or pretending to
  be the computer, can't work it out offline. Each code allows 3 wrong tries, then changes; pairing
  closes after 10 wrong tries or a few minutes.
- **Encryption and authentication.** Video and touch travel inside TLS 1.2/1.3. The tablet pins
  the computer's certificate when it pairs and refuses a different one later. The pairing result
  is bound to that certificate, so a relay in the middle fails. Later connections prove the
  tablet's pairing with an HMAC over a fresh nonce; the secret itself is never sent.
- **Secrets at rest.** On Windows the computer's key and the paired tablets are encrypted for the
  signed-in user with DPAPI. On Android the pairing secret is encrypted with a key held in the
  Android Keystore and is excluded from backups.
- **Firewall.** The installer allows AWC in only on *Private* networks (TCP 7878, UDP 7879, and TCP 7881
  from the local subnet only).

Not protected, or limits to know:

- **Anyone signed in to the same Windows PC** can read the AWC screen's frames from the driver's
  shared memory while it is switched on, and can start the two "AWC Display" tasks that switch
  the AWC screen on and off.
- **The browser mode is not encrypted.** Browsers accept HTTPS only with a certificate from a public
  authority, which a home computer can't have. Someone on the same network who can read or change its
  traffic can see the screen and send clicks. It is off until you show the QR code, each code admits
  one browser once, and no new browser can join after the QR window closes. Use the app on networks
  you don't trust.
- **The app offered in browser mode** is downloaded over the same unencrypted connection. Android checks
  only that it is signed, not by whom, on first install. Install over USB if that matters to you.
- **Invitations are unauthenticated.** While the tablet app is on screen, a device on the network can see
  the tablet's name and make it ask for a pairing code. Without the right code nothing connects.
- **Discovery is unauthenticated.** Any device on the network can see that a computer runs AWC
  (its name and a short id) while AWC is connected. It can't connect without pairing.
- **A paired tablet has the mouse.** Treat pairing a tablet like plugging in a mouse.
- **The driver certificate.** Until the project has a commercial code-signing certificate, each
  release signs the screen driver with a throwaway certificate whose private key is deleted when
  the build finishes. The installer adds that certificate to the PC's trusted stores so Windows
  accepts the driver; uninstalling removes it.
- **USB with adb** forwards a port on the tablet to the computer; any app on the tablet can reach
  it, but it still needs a pairing.

## For maintainers

- Keep secret scanning and push protection on (Settings > Code security), and Dependabot alerts.
- Turn on private vulnerability reporting (Settings > Code security > Private vulnerability reporting).
- Signing keys live only in repository secrets used by the `release` environment, which should
  require your approval.
