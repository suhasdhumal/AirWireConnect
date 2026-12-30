using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace Awc.Protocol;

public sealed class AwcServerOptions
{
    public IPAddress Bind { get; set; } = IPAddress.Any;
    public int Port { get; set; } = Wire.DefaultPort;
    public int DiscoveryPort { get; set; } = Wire.DiscoveryPort;
    /// <summary>Answer tablets looking for a computer on the local network.</summary>
    public bool Discovery { get; set; } = true;
    public string HostName { get; set; } = Environment.MachineName;
    public int MaxFps { get; set; } = 30;
}

public sealed record ClientInfo(string DeviceId, string DeviceName, string AppVersion, EndPoint? Remote, ClientScreen? Screen);

/// <summary>An encoded picture of the shared screen.</summary>
public sealed record EncodedFrame(int Width, int Height, byte[] Data, int Length, string Codec = "jpeg");

/// <summary>Captures, encodes and injects input for one tablet session. Implemented per platform.</summary>
public interface IVideoSession : IDisposable
{
    /// <summary>
    /// The next frame, or null if the screen did not change. Must return a frame at least about once a
    /// second so that a dead link is noticed.
    /// </summary>
    EncodedFrame? NextFrame();
    void OnPointer(PointerEvent e);
    void OnClientScreen(ClientScreen screen);
}

public interface IStreamProvider
{
    IVideoSession Open(ClientInfo client);
}

public enum AwcEventKind { Listening, Stopped, Connected, Disconnected, Paired, PairingFailed, Rejected, Error }

public sealed record AwcEvent(AwcEventKind Kind, string Message, string? DeviceName = null);

/// <summary>
/// The computer side of AWC: a TLS listener that admits only paired tablets (or a new tablet that knows
/// the current pairing code), streams the screen, and forwards touch. Nothing listens before Start().
/// </summary>
public sealed class AwcServer : IDisposable
{
    private const int HandshakeTimeoutMs = 15000;
    private const int IdleTimeoutMs = 15000;           // the tablet pings every few seconds
    private const int WriteTimeoutMs = 5000;
    private const int MaxFailuresPerCode = 3;
    private const int MaxFailuresPerWindow = 10;

    private readonly AwcServerOptions _opt;
    private readonly HostIdentity _id;
    private readonly PairingStore _store;
    private readonly IStreamProvider _provider;
    private readonly SemaphoreSlim _pairingGate = new(1, 1);
    private readonly object _lock = new();

    private TcpListener? _listener;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Session? _active;

    private string? _code;
    private DateTime _pairingUntil;
    private int _codeFailures, _windowFailures;

    public event Action<AwcEvent>? Event;

    public AwcServer(AwcServerOptions options, HostIdentity identity, PairingStore store, IStreamProvider provider)
    {
        _opt = options;
        _id = identity;
        _store = store;
        _provider = provider;
    }

    public HostIdentity Identity => _id;
    public bool IsRunning => _listener != null;
    public bool HasClient { get { lock (_lock) return _active != null; } }

    /// <summary>The code to show while pairing is open, else null.</summary>
    public string? PairingCode
    {
        get { lock (_lock) return PairingOpenLocked ? _code : null; }
    }

    private bool PairingOpenLocked => _code != null && DateTime.UtcNow < _pairingUntil;

    public void OpenPairing(TimeSpan duration)
    {
        lock (_lock)
        {
            _code = PairingParty.NewCode();
            _pairingUntil = DateTime.UtcNow + duration;
            _codeFailures = 0;
            _windowFailures = 0;
        }
    }

    public void ClosePairing() { lock (_lock) _code = null; }

    public void Start()
    {
        if (_listener != null) return;
        _cts = new CancellationTokenSource();
        var listener = new TcpListener(_opt.Bind, _opt.Port);
        listener.Start();
        _listener = listener;
        new Thread(() => AcceptLoop(listener, _cts.Token)) { IsBackground = true, Name = "awc-accept" }.Start();

        if (_opt.Discovery && !IPAddress.IsLoopback(_opt.Bind))
        {
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, _opt.DiscoveryPort));
                _udp = udp;
                new Thread(() => DiscoveryLoop(udp, _cts.Token)) { IsBackground = true, Name = "awc-discovery" }.Start();
            }
            catch (SocketException ex)
            {
                Raise(AwcEventKind.Error, $"Discovery unavailable ({ex.SocketErrorCode}). Tablets can still use the address.");
            }
        }
        Raise(AwcEventKind.Listening, $"Listening on port {_opt.Port}.");
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch (SocketException) { }
        try { _udp?.Dispose(); } catch (SocketException) { }
        _listener = null;
        _udp = null;
        Session? s;
        lock (_lock) { s = _active; _active = null; }
        s?.Close();
        Raise(AwcEventKind.Stopped, "Stopped.");
    }

    public void Dispose() => Stop();

    private void Raise(AwcEventKind kind, string message, string? device = null)
    {
        try { Event?.Invoke(new AwcEvent(kind, message, device)); } catch { /* a listener's bug must not kill the server */ }
    }

    // ---------- Discovery ----------

    private void DiscoveryLoop(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                IPEndPoint? from = null;
                byte[] data = udp.Receive(ref from);
                if (data.Length > 512 || from == null) continue;
                var q = KvMessage.Parse(data);
                if (q.StrOrNull("q") != "awc") continue;
                bool open;
                lock (_lock) open = PairingOpenLocked;
                var reply = new KvMessage().Set("awc", Wire.ProtocolVersion).Set("host", _id.HostId)
                    .Set("name", _opt.HostName).Set("port", _opt.Port).Set("pairing", open)
                    .Set("nonce", q.Has("nonce") ? q.Bytes("nonce") : Array.Empty<byte>()).ToBytes();
                udp.Send(reply, reply.Length, from);
            }
            catch (InvalidDataException) { }
            catch (SocketException) when (!ct.IsCancellationRequested) { Thread.Sleep(200); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) { return; }
        }
    }

    // ---------- Connections ----------

    private void AcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            new Thread(() => Handle(client, ct)) { IsBackground = true, Name = "awc-client" }.Start();
        }
    }

    private void Handle(TcpClient tcp, CancellationToken ct)
    {
        var remote = tcp.Client.RemoteEndPoint;
        Session? session = null;
        try
        {
            tcp.NoDelay = true;
            tcp.SendBufferSize = 512 * 1024;
            var ns = tcp.GetStream();
            ns.ReadTimeout = HandshakeTimeoutMs;
            ns.WriteTimeout = WriteTimeoutMs;
            var ssl = new SslStream(ns, leaveInnerStreamOpen: false);
            ssl.AuthenticateAsServer(new SslServerAuthenticationOptions
            {
                ServerCertificate = _id.Certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            });

            var client = Handshake(ssl, remote);
            if (client == null) return;
            if (ct.IsCancellationRequested) return;

            ns.ReadTimeout = IdleTimeoutMs;
            session = new Session(tcp, ssl);
            Session? previous;
            lock (_lock) { previous = _active; _active = session; }
            previous?.Close();            // the newest tablet wins, e.g. after it lost Wi-Fi and came back

            Raise(AwcEventKind.Connected, $"{client.DeviceName} connected.", client.DeviceName);
            Stream(session, client);
            Raise(AwcEventKind.Disconnected, $"{client.DeviceName} disconnected.", client.DeviceName);
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException
                                       or InvalidDataException or ObjectDisposedException or EndOfStreamException)
        {
            if (session != null) Raise(AwcEventKind.Disconnected, "Tablet disconnected.");
            else Debug.WriteLine($"AWC: connection from {remote} ended during setup: {ex.Message}");
        }
        catch (Exception ex)
        {
            // Never let one bad connection take the whole app down.
            Raise(AwcEventKind.Error, $"Connection from {remote} failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (session != null)
            {
                lock (_lock) { if (_active == session) _active = null; }
                session.Close();
            }
            else
            {
                tcp.Dispose();
            }
        }
    }


    private static void Reply(Stream s, bool ok, string? error = null, string? message = null)
    {
        var m = new KvMessage().Set("ok", ok);
        if (error != null) m.Set("error", error);
        if (message != null) m.Set("message", message);
        Wire.WriteFrame(s, MessageType.Result, m);
    }

    private ClientInfo? Handshake(SslStream ssl, EndPoint? remote)
    {
        var hello = KvMessage.Parse(Wire.Expect(ssl, MessageType.Hello).Payload);
        if (hello.IntOr("v", 0) != Wire.ProtocolVersion)
        {
            Reply(ssl, false, "VERSION", "Update AWC on the tablet and the computer to the same version.");
            return null;
        }
        string name = PairingStore.Sanitize(hello.StrOrNull("device") ?? "Tablet");
        string appVersion = hello.StrOrNull("app") ?? "?";
        ClientScreen? screen = hello.Has("sw")
            ? new ClientScreen(hello.Int("sw"), hello.Int("sh"), hello.IntOr("rot", 0)) : null;

        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        bool open;
        lock (_lock) open = PairingOpenLocked;
        Wire.WriteFrame(ssl, MessageType.ServerHello, new KvMessage().Set("v", Wire.ProtocolVersion)
            .Set("host", _id.HostId).Set("name", _opt.HostName).Set("nonce", nonce).Set("pairing", open));

        // The tablet checks our certificate before it decides: proof for a computer it knows, pairing otherwise.
        var next = Wire.Expect(ssl, MessageType.Auth, MessageType.PairRound1, MessageType.Bye);
        if (next.Type == MessageType.Bye) return null;          // it needs a code from the user first

        if (next.Type == MessageType.Auth)
        {
            var auth = KvMessage.Parse(next.Payload);
            var device = _store.Find(auth.Str("pid"));
            if (device == null)
            {
                Reply(ssl, false, "UNKNOWN_DEVICE", "This computer doesn't know this tablet any more. Pair again.");
                Raise(AwcEventKind.Rejected, $"Unknown tablet from {remote}.");
                return null;
            }
            var expected = PairingParty.AuthProof(device.Token, nonce, _id.Fingerprint);
            if (!CryptographicOperations.FixedTimeEquals(expected, auth.Bytes("proof")))
            {
                Reply(ssl, false, "BAD_PROOF", "The tablet's pairing is not valid. Pair again.");
                Raise(AwcEventKind.Rejected, $"Bad pairing proof from {remote}.");
                return null;
            }
            Reply(ssl, true);
            return new ClientInfo(device.Id, device.Name, appVersion, remote, screen);
        }

        var paired = Pair(ssl, nonce, name, remote, KvMessage.Parse(next.Payload));
        return paired == null ? null : new ClientInfo(paired.Id, paired.Name, appVersion, remote, screen);
    }

    private PairedDevice? Pair(SslStream ssl, byte[] nonce, string name, EndPoint? remote, KvMessage round1)
    {
        // One pairing at a time, so guesses can't run in parallel.
        if (!_pairingGate.Wait(0))
        {
            Reply(ssl, false, "BUSY", "Another tablet is pairing. Try again in a moment.");
            return null;
        }
        try
        {
            string? code;
            lock (_lock) code = PairingOpenLocked ? _code : null;
            if (code == null)
            {
                Reply(ssl, false, "PAIRING_CLOSED", "On the computer, open AWC and click Pair a new tablet.");
                return null;
            }

            var party = new PairingParty(isHost: true, code);
            // J-PAKE wants each side's own payload created before it checks the other side's.
            var myRound1 = party.Round1();
            party.ReceiveRound1(round1);
            Wire.WriteFrame(ssl, MessageType.PairRound1, myRound1);
            var myRound2 = party.Round2();
            party.ReceiveRound2(KvMessage.Parse(Wire.Expect(ssl, MessageType.PairRound2).Payload));
            Wire.WriteFrame(ssl, MessageType.PairRound2, myRound2);
            byte[] key = party.DeriveKey(nonce);

            var confirm = KvMessage.Parse(Wire.Expect(ssl, MessageType.PairConfirm).Payload);
            var expected = PairingParty.ConfirmMac(key, fromHost: false, _id.Fingerprint, nonce);
            if (!CryptographicOperations.FixedTimeEquals(expected, confirm.Bytes("mac")))
            {
                RecordFailure();
                Reply(ssl, false, "BAD_CODE", "That code didn't match. Check the code on the computer and try again.");
                Raise(AwcEventKind.PairingFailed, $"Wrong pairing code from {remote}.");
                return null;
            }

            var device = _store.Add(name, PairingParty.Token(key));
            lock (_lock) _code = null;                         // one code pairs one tablet
            Wire.WriteFrame(ssl, MessageType.PairConfirm, new KvMessage()
                .Set("mac", PairingParty.ConfirmMac(key, fromHost: true, _id.Fingerprint, nonce))
                .Set("pid", device.Id));
            Reply(ssl, true);
            Raise(AwcEventKind.Paired, $"Paired with {device.Name}.", device.Name);
            return device;
        }
        catch (Org.BouncyCastle.Crypto.CryptoException ex)
        {
            RecordFailure();
            Reply(ssl, false, "BAD_CODE", "Pairing failed. Try again.");
            Raise(AwcEventKind.PairingFailed, $"Pairing failed from {remote}: {ex.Message}");
            return null;
        }
        catch (Exception ex) when (ex is PairingException or InvalidOperationException)
        {
            RecordFailure();
            Reply(ssl, false, "BAD_CODE", "Pairing failed. Try again.");
            Raise(AwcEventKind.PairingFailed, $"Pairing failed from {remote}: {ex.Message}");
            return null;
        }
        finally
        {
            _pairingGate.Release();
        }
    }

    private void RecordFailure()
    {
        lock (_lock)
        {
            _windowFailures++;
            if (_windowFailures >= MaxFailuresPerWindow) { _code = null; return; }
            if (++_codeFailures >= MaxFailuresPerCode)
            {
                _code = PairingParty.NewCode();      // limit guesses per code
                _codeFailures = 0;
            }
        }
    }

    // ---------- Streaming ----------

    private void Stream(Session session, ClientInfo client)
    {
        using var video = _provider.Open(client);
        var ssl = session.Ssl;

        var reader = new Thread(() =>
        {
            try
            {
                while (session.Running)
                {
                    var f = Wire.ReadFrame(ssl);
                    if (f == null) break;
                    switch (f.Value.Type)
                    {
                        case MessageType.Pointer:
                            video.OnPointer(Wire.ParsePointer(f.Value.Payload));
                            break;
                        case MessageType.ClientScreen:
                            var m = KvMessage.Parse(f.Value.Payload);
                            video.OnClientScreen(new ClientScreen(m.Int("sw"), m.Int("sh"), m.IntOr("rot", 0)));
                            break;
                        case MessageType.Ping:
                            session.Send(MessageType.Pong, Array.Empty<byte>());
                            break;
                        case MessageType.Bye:
                            return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException
                                           or EndOfStreamException or SocketException) { }
            finally
            {
                // The tablet is gone: release any held button before anything else.
                try { video.OnPointer(new PointerEvent(PointerAction.Up, -1, -1)); } catch { }
                session.Running = false;
                session.Close();
            }
        }) { IsBackground = true, Name = "awc-input" };
        reader.Start();

        var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, _opt.MaxFps));
        var clock = Stopwatch.StartNew();
        int w = 0, h = 0;
        while (session.Running)
        {
            var t0 = clock.Elapsed;
            var frame = video.NextFrame();
            if (frame != null)
            {
                if (frame.Width != w || frame.Height != h)
                {
                    w = frame.Width; h = frame.Height;
                    session.Send(MessageType.VideoConfig, new KvMessage().Set("w", w).Set("h", h)
                        .Set("codec", frame.Codec).ToBytes());
                }
                session.Send(MessageType.VideoFrame, frame.Data.AsSpan(0, frame.Length));
            }
            var spent = clock.Elapsed - t0;
            if (spent < interval) Thread.Sleep(interval - spent);
        }
    }

    private sealed class Session
    {
        private readonly TcpClient _tcp;
        private readonly object _writeLock = new();
        public SslStream Ssl { get; }
        public volatile bool Running = true;

        public Session(TcpClient tcp, SslStream ssl) { _tcp = tcp; Ssl = ssl; }

        public void Send(MessageType type, ReadOnlySpan<byte> payload)
        {
            lock (_writeLock) Wire.WriteFrame(Ssl, type, payload);
        }

        public void Close()
        {
            Running = false;
            try { Ssl.Dispose(); } catch { }
            try { _tcp.Dispose(); } catch { }
        }
    }
}
