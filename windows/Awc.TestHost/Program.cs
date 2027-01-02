// A cross-platform AWC computer stand-in for automated tests. It serves a tiny synthetic picture
// instead of the real screen and prints events, so the tablet's protocol code can be tested on Linux.
//   Awc.TestHost --port 17878 --code 123456 [--state DIR]
using System.Net;
using Awc.Protocol;

int port = 17878;
string? code = null, state = null;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[++i]); break;
        case "--code": code = args[++i]; break;
        case "--state": state = args[++i]; break;
    }
}

var identity = state == null ? HostIdentity.CreateEphemeral()
    : HostIdentity.LoadOrCreate(Path.Combine(state, "host.pfx"), new NoProtection());
var store = new PairingStore(state == null ? null : Path.Combine(state, "paired.json"), new NoProtection());
var server = new AwcServer(new AwcServerOptions { Bind = IPAddress.Loopback, Port = port, Discovery = false, HostName = "TestHost", MaxFps = 20 },
    identity, store, new SyntheticProvider());
server.Event += e => Console.WriteLine($"EVENT {e.Kind} {e.Message}");
server.Start();
if (code != null)
{
    server.OpenPairing(TimeSpan.FromMinutes(10));
    SetCode(server, code);
}
Console.WriteLine($"READY {port} {identity.HostId} {server.PairingCode}");
Console.Out.Flush();
IReadOnlyList<NearbyTablet> nearby = [];
// Runs until stdin closes, so a test can stop it by closing the pipe.
while (Console.In.ReadLine() is { } line)
{
    if (line == "pair") { server.OpenPairing(TimeSpan.FromMinutes(10)); if (code != null) SetCode(server, code); Console.WriteLine($"CODE {server.PairingCode}"); }
    if (line == "find")
    {
        nearby = TabletFinder.Find(identity.HostId, 1000, [IPAddress.Loopback]);
        foreach (var t in nearby) Console.WriteLine($"FOUND {t.Name} known={t.KnowsUs}");
        Console.WriteLine($"FOUND_END {nearby.Count}");
    }
    if (line == "invite") TabletFinder.Invite(nearby[0], identity.HostId, "TestHost", port);
    if (line == "browser")
    {
        server.OpenBrowser(Environment.GetEnvironmentVariable("AWC_TEST_APK"), port + 1000);
        Console.WriteLine($"BROWSER {server.BrowserLink(IPAddress.Loopback)}");
    }
    if (line == "forget") { store.ForgetAll(); Console.WriteLine("FORGOT"); }
    Console.Out.Flush();
}
server.Stop();

static void SetCode(AwcServer server, string code)
{
    // Tests need a known code; production codes are random.
    var f = typeof(AwcServer).GetField("_code", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
    f.SetValue(server, code);
}

sealed class SyntheticProvider : IStreamProvider
{
    public IVideoSession Open(ClientInfo client) => new Session(client);

    sealed class Session(ClientInfo client) : IVideoSession
    {
        // A valid 1x1 JPEG.
        private static readonly byte[] Jpeg = Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAAMCAgICAgMCAgIDAwMDBAYEBAQEBAgGBgUGCQgKCgkICQkKDA8MCgsOCwkJDRENDg8QEBEQCgwSExIQEw8QEBD/yQALCAABAAEBAREA/8wABgAQEAX/2gAIAQEAAD8A0s8g/9k=");
        private int _n;
        public EncodedFrame? NextFrame() => new(320, 200, Jpeg, Jpeg.Length);
        public void OnPointer(PointerEvent e) { Console.WriteLine($"POINTER {e.Action} {e.X:0.###} {e.Y:0.###}"); Console.Out.Flush(); }
        public void OnClientScreen(ClientScreen s) { Console.WriteLine($"SCREEN {s.Width}x{s.Height} rot{s.Rotation}"); Console.Out.Flush(); }
        public void Dispose() { Console.WriteLine($"SESSION_END {client.DeviceName} {++_n}"); Console.Out.Flush(); }
    }
}
