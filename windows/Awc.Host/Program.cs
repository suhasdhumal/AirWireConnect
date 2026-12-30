// awc-host: the AWC computer side without the tray app, for scripts and troubleshooting.
// It uses the same identity and paired tablets as AWC.exe, so pair once in either.
using System.Globalization;
using System.Net;
using Awc.Protocol;
using Awc.Windows;

AppPaths.UsePhysicalPixels();

var server = new AwcServerOptions();
var stream = new StreamSettings { Log = Console.WriteLine };
bool list = false, pair = false, forget = false;
try
{
    for (int i = 0; i < args.Length; i++)
    {
        string name = args[i];
        string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"{name} needs a value.");
        switch (name)
        {
            case "--list": list = true; break;
            case "--pair": pair = true; break;
            case "--forget-all": forget = true; break;
            case "--port": server.Port = int.Parse(Value(), CultureInfo.InvariantCulture); break;
            case "--bind": server.Bind = IPAddress.Parse(Value()); break;
            case "--no-discovery": server.Discovery = false; break;
            case "--display": stream.Display = int.Parse(Value(), CultureInfo.InvariantCulture); break;
            case "--fps": server.MaxFps = int.Parse(Value(), CultureInfo.InvariantCulture); break;
            case "--quality": stream.JpegQuality = long.Parse(Value(), CultureInfo.InvariantCulture); break;
            case "--no-follow": stream.FollowTablet = false; break;
            case "--source":
                stream.Source = Value().ToLowerInvariant();
                if (stream.Source is not ("auto" or "shm" or "gdi")) throw new ArgumentException($"Unknown source: {stream.Source}");
                break;
            case "-h" or "--help" or "/?": Usage(); return 0;
            default: throw new ArgumentException($"Unknown argument: {name}");
        }
    }
}
catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    Usage();
    return 1;
}

if (list)
{
    var all = Display.All();
    for (int i = 0; i < all.Count; i++)
        Console.WriteLine($"[{i}] {all[i].DeviceName} \"{all[i].Adapter}\" {all[i].Bounds}" +
                          (all[i].Primary ? " primary" : "") + (all[i].IsAwc ? " <- AWC screen" : ""));
    return 0;
}

var protector = new DpapiProtector();
var store = new PairingStore(AppPaths.PairingsFile, protector);
if (forget)
{
    store.ForgetAll();
    Console.WriteLine("Forgot all paired tablets.");
    return 0;
}

var identity = HostIdentity.LoadOrCreate(AppPaths.IdentityFile, protector);
using var host = new AwcServer(server, identity, store, new WindowsStreamProvider(stream));
host.Event += e => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {e.Message}");
host.Start();
if (pair || store.Devices.Count == 0)
{
    host.OpenPairing(TimeSpan.FromMinutes(5));
    Console.WriteLine($"Pairing code: {host.PairingCode}  (enter it on the tablet within 5 minutes)");
}
Console.WriteLine($"AWC host {identity.HostId} ready on port {server.Port}. Ctrl+C to stop.");

var done = new ManualResetEventSlim();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
done.Wait();
return 0;

static void Usage() => Console.Error.WriteLine(
    "Usage: awc-host [--pair] [--list] [--forget-all] [--display N] [--source auto|shm|gdi]\n" +
    "                [--bind IP] [--port 7878] [--no-discovery] [--fps 30] [--quality 70] [--no-follow]");
