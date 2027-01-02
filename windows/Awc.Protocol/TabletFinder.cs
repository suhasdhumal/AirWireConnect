using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Awc.Protocol;

/// <summary>A tablet on this network with the AWC app open. <see cref="KnowsUs"/> is the tablet's own claim: a hint for the list only.</summary>
public sealed record NearbyTablet(string Name, IPAddress Address, bool KnowsUs);

/// <summary>
/// Finds tablets by name and asks one to connect. Nothing stays listening on the computer for this: it
/// broadcasts a question and reads the answers for a moment. An invitation carries no authority. The
/// tablet then opens the normal TLS connection, with the pinned certificate or a pairing code.
/// </summary>
public static class TabletFinder
{
    public static IReadOnlyList<NearbyTablet> Find(string hostId, int timeoutMs = 1200, IEnumerable<IPAddress>? targets = null)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(16);
        byte[] probe = new KvMessage().Set("q", "awc-tablet").Set("v", Wire.ProtocolVersion)
            .Set("host", hostId).Set("nonce", nonce).ToBytes();
        var to = (targets ?? Lan.BroadcastAddresses()).ToList();
        var found = new Dictionary<IPAddress, NearbyTablet>();

        using var udp = OpenSocket();
        udp.Client.ReceiveTimeout = 200;
        long end = Environment.TickCount64 + timeoutMs, nextSend = 0;
        while (Environment.TickCount64 < end)
        {
            if (Environment.TickCount64 >= nextSend)
            {
                SendAll(udp, probe, to);
                nextSend = Environment.TickCount64 + 500;
            }
            try
            {
                IPEndPoint? from = null;
                byte[] data = udp.Receive(ref from);
                if (data.Length > 512 || from == null) continue;
                var m = KvMessage.Parse(data);
                if (m.IntOr("awc", 0) != Wire.ProtocolVersion || !m.Has("tablet")
                    || !CryptographicOperations.FixedTimeEquals(m.Bytes("nonce"), nonce)) continue;
                found.TryAdd(from.Address, new NearbyTablet(PairingStore.Sanitize(m.Str("tablet")), from.Address, m.StrOrNull("paired") == "1"));
                if (found.Count >= 50) break;
            }
            catch (InvalidDataException) { }
            catch (SocketException) { }          // timeout, or "port unreachable" from a device without AWC
        }
        return found.Values.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Asks a tablet to connect to this computer, which must already be listening.</summary>
    public static void Invite(NearbyTablet tablet, string hostId, string hostName, int port, int tabletPort = Wire.TabletPort)
    {
        byte[] msg = new KvMessage().Set("q", "awc-connect").Set("v", Wire.ProtocolVersion).Set("host", hostId)
            .Set("name", hostName).Set("port", port).Set("nonce", RandomNumberGenerator.GetBytes(16)).ToBytes();
        using var udp = OpenSocket();
        for (int i = 0; i < 3; i++)              // UDP may be lost; the tablet ignores repeats
        {
            if (i > 0) Thread.Sleep(150);
            try { udp.Send(msg, msg.Length, new IPEndPoint(tablet.Address, tabletPort)); } catch (SocketException) { }
        }
    }

    private static UdpClient OpenSocket() => new(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };

    private static void SendAll(UdpClient udp, byte[] data, IEnumerable<IPAddress> to)
    {
        foreach (var a in to)
            try { udp.Send(data, data.Length, new IPEndPoint(a, Wire.TabletPort)); } catch (SocketException) { }
    }
}

/// <summary>This computer's IPv4 networks.</summary>
public static class Lan
{
    private static IEnumerable<IPInterfaceProperties> Up()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetIPProperties()).ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

    public static IEnumerable<IPAddress> BroadcastAddresses()
    {
        var all = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var u in Up().SelectMany(p => p.UnicastAddresses))
        {
            if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.PrefixLength is < 8 or > 30) continue;
            byte[] a = u.Address.GetAddressBytes(), m = u.IPv4Mask.GetAddressBytes();
            all.Add(new IPAddress(a.Select((b, i) => (byte)(b | ~m[i])).ToArray()));
        }
        return all;
    }

    /// <summary>The address other devices on the Wi-Fi or Ethernet network can reach, or null when offline.</summary>
    public static IPAddress? Address()
    {
        var a = Up().Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
            .SelectMany(p => p.UnicastAddresses).Select(u => u.Address)
            .FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
        if (a != null) return a;
        // No gateway listed: ask the routing table. Connecting a UDP socket sends nothing.
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { s.Connect(IPAddress.Parse("192.0.2.1"), 9); } catch (SocketException) { return null; }
        return ((IPEndPoint)s.LocalEndPoint!).Address;
    }
}
