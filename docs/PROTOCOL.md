# AWC protocol, version 2

Implemented in `windows/Awc.Protocol` (computer) and `android/protocol` (tablet). The CI interop
test runs one against the other.

## Discovery (UDP 7879)

The tablet broadcasts a key-value message `{q: "awc", v: 2, nonce: 16 random bytes}` to every
IPv4 broadcast address it has. A computer with AWC connected answers to the sender with
`{awc: 2, host: <host id>, name, port, pairing: 0|1, nonce: <echo>}`. The host id is the first
8 bytes (hex) of the SHA-256 of the computer's certificate. Discovery is a hint only: everything
that matters is checked inside TLS.

Over USB, `adb reverse tcp:7878 tcp:7878` makes the computer reachable at `127.0.0.1:7878` on the
tablet; the tablet tries that first.

### Finding tablets by name (UDP 7880 on the tablet)

While the AWC window is open, the computer broadcasts
`{q: "awc-tablet", v: 2, host: <host id>, nonce: 16 random bytes}` from a temporary port. A tablet with
the app on screen answers the sender with `{awc: 2, tablet: <name>, paired: 0|1, nonce: <echo>}`.
`paired` says whether the tablet knows that host id; it only changes the text in the list.

When the user clicks a tablet, the computer starts listening and sends that tablet
`{q: "awc-connect", v: 2, host, name, port, nonce}` three times (UDP can lose it; the tablet ignores
repeats by nonce). The tablet then connects to the sender's address as if the user had tapped Connect.
An invitation carries no authority: the pinned certificate or a pairing code decides, as below.

## Connection (TCP 7878, TLS 1.2 or 1.3)

The computer has a long-lived self-signed ECDSA P-256 certificate. During the handshake the tablet
computes its SHA-256 fingerprint `fpH` and accepts it only if it is pinned from an earlier pairing,
or if the user has just typed a pairing code (the pairing then binds the code to `fpH`).

Every message inside TLS is `u8 type | u32 length (big-endian) | payload`. Most payloads are
key-value maps: `u16 count`, then per entry `u16 key length | UTF-8 key | u32 value length | value`.

| Type | Name | Direction | Payload |
|---|---|---|---|
| 0x01 | Hello | tablet → computer | `v`=2, `device`, `app`, `sw`, `sh`, `rot` |
| 0x02 | ServerHello | computer → tablet | `v`, `host`, `name`, `nonce` (32 bytes), `pairing` |
| 0x03 | Auth | tablet → computer | `pid`, `proof` |
| 0x10 | PairRound1 | both | J-PAKE round 1 (`id`, `gx1`, `gx2`, `zkp1a`, `zkp1b`, `zkp2a`, `zkp2b`) |
| 0x11 | PairRound2 | both | J-PAKE round 2 (`id`, `a`, `zkpa`, `zkpb`) |
| 0x12 | PairConfirm | both | `mac`; from the computer also `pid` |
| 0x20 | Result | computer → tablet | `ok`, `error`, `message` |
| 0x30 | VideoConfig | computer → tablet | `w`, `h`, `codec`=`jpeg` |
| 0x31 | VideoFrame | computer → tablet | encoded frame (≤ 16 MiB) |
| 0x40 | Pointer | tablet → computer | `u8 action (0 down, 1 move, 2 up) | f32 x | f32 y`, normalized 0..1 |
| 0x41 | ClientScreen | tablet → computer | `sw`, `sh`, `rot` after a rotation |
| 0x50/0x51 | Ping/Pong | both | empty; the tablet pings every 3 s, the computer drops it after 15 s of silence |
| 0x5F | Bye | both | optional `reason` |

### Known computer (resume)

`proof = HMAC-SHA256(token, "AWC2-AUTH" || nonce || fpH)`. The computer looks up `pid`, checks the
proof in constant time and answers `Result ok`, or `UNKNOWN_DEVICE` / `BAD_PROOF`.

### New computer (pairing)

Only while the computer shows a code. J-PAKE over the NIST 3072-bit group with SHA-256
(BouncyCastle on both sides), participant ids `awc-tablet` and `awc-host`, password = the 6 digits.
Then `K = SHA-256("AWC2-PAIR-K" || keyingMaterial || nonce)`.

1. Tablet → `PairConfirm{mac = HMAC(K, "AWC2-C" || fpH || nonce)}`. The computer computes the same
   with its own fingerprint. A relay in the middle presents a different certificate, so the
   values differ, and it can't fix them without `K`.
2. Computer → `PairConfirm{mac = HMAC(K, "AWC2-S" || fpH || nonce), pid}`, then `Result ok`.
3. Both store `token = HMAC(K, "AWC2-TOKEN")`. The tablet pins `fpH`.

A wrong code gives `BAD_CODE`. Three wrong tries change the code; ten close pairing.

### Unknown computer, no code

The tablet refuses the certificate, so the TLS handshake fails before anything is sent, and the
app asks the user for the code. If pairing is not open on the computer, the pairing attempt gets
`PAIRING_CLOSED` and the app tells the user to click Pair a new tablet there.

## Browser (HTTP and WebSocket, TCP 7881)

Open only while the computer shows its QR code. The code holds `http://<address>:7881/#<key>`; the key
is 128 random bits, works once, and stays out of requests because it is in the fragment. `GET /` is the
viewer page, `GET /awc.apk` the Android app if it is installed next to AWC.exe, and `/ws` a WebSocket
that must come from the same origin. Each binary WebSocket message is `u8 type | payload` with the
types above. The browser sends Hello with the key as its payload, then ClientScreen, Pointer and Ping;
the computer sends VideoConfig, VideoFrame and Pong. There is no TLS, see [SECURITY.md](../SECURITY.md).

## Shared memory (driver → app)

`Global\AwcFrame`: `u32 magic "AWF1"`, `i32 width`, `i32 height`, `i32 stride`, `i32 sequence`
(odd while a frame is being written), BGRA pixels from offset 64. Sized for the largest mode
(2560×1600).

## Changes from version 1 (PadBridge)

Version 1 was plain TCP with an `SSDK` header, no pairing and no encryption. A version 1 tablet
can't talk to a version 2 computer or the other way round: update both.
