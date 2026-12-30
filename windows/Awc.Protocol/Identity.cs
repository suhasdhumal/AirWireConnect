using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Awc.Protocol;

/// <summary>Encrypts small secrets at rest. Windows uses DPAPI; tests use <see cref="NoProtection"/>.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

public sealed class NoProtection : ISecretProtector
{
    public byte[] Protect(byte[] data) => data;
    public byte[] Unprotect(byte[] data) => data;
}

/// <summary>The computer's long-term TLS certificate. Tablets pin its SHA-256 fingerprint when they pair.</summary>
public sealed class HostIdentity
{
    public X509Certificate2 Certificate { get; }
    public byte[] Fingerprint { get; }
    /// <summary>Short public id, the first 8 bytes of the fingerprint in hex. Lets a tablet spot its computer.</summary>
    public string HostId => Convert.ToHexString(Fingerprint, 0, 8).ToLowerInvariant();

    private HostIdentity(X509Certificate2 cert)
    {
        Certificate = cert;
        Fingerprint = SHA256.HashData(cert.RawData);
    }

    public static HostIdentity LoadOrCreate(string path, ISecretProtector protector)
    {
        if (File.Exists(path))
        {
            try
            {
                return new HostIdentity(Load(protector.Unprotect(File.ReadAllBytes(path))));
            }
            catch (Exception ex) when (ex is CryptographicException or IOException)
            {
                // Unreadable (for example copied from another PC): make a new one. Tablets must pair again.
            }
        }
        byte[] pfx = CreatePfx();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllBytes(path, protector.Protect(pfx));
        return new HostIdentity(Load(pfx));
    }

    public static HostIdentity CreateEphemeral() => new(Load(CreatePfx()));

    private static byte[] CreatePfx()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=AWC computer", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));   // server authentication
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        return cert.Export(X509ContentType.Pfx);
    }

    // Loaded from PFX bytes, not used straight from CreateSelfSigned: Windows TLS cannot use ephemeral keys.
    private static X509Certificate2 Load(byte[] pfx) => new(pfx, (string?)null, X509KeyStorageFlags.DefaultKeySet);
}

public sealed record PairedDevice(string Id, string Name, byte[] Token, DateTime PairedUtc);

/// <summary>Tablets paired with this computer, stored encrypted.</summary>
public sealed class PairingStore
{
    private readonly string? _path;
    private readonly ISecretProtector _protector;
    private readonly object _lock = new();
    private List<PairedDevice> _devices = new();

    public PairingStore(string? path, ISecretProtector protector)
    {
        _path = path;
        _protector = protector;
        if (path != null && File.Exists(path))
        {
            try
            {
                var json = _protector.Unprotect(File.ReadAllBytes(path));
                _devices = JsonSerializer.Deserialize<List<PairedDevice>>(json) ?? new();
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or JsonException)
            {
                _devices = new();
            }
        }
    }

    public IReadOnlyList<PairedDevice> Devices { get { lock (_lock) return _devices.ToList(); } }

    public PairedDevice? Find(string id) { lock (_lock) return _devices.Find(d => d.Id == id); }

    public PairedDevice Add(string name, byte[] token)
    {
        var d = new PairedDevice(Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
            Sanitize(name), token, DateTime.UtcNow);
        lock (_lock) { _devices.Add(d); Save(); }
        return d;
    }

    public void Forget(string id) { lock (_lock) { _devices.RemoveAll(d => d.Id == id); Save(); } }

    public void ForgetAll() { lock (_lock) { _devices.Clear(); Save(); } }

    private void Save()
    {
        if (_path == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var tmp = _path + ".tmp";
        File.WriteAllBytes(tmp, _protector.Protect(JsonSerializer.SerializeToUtf8Bytes(_devices)));
        File.Move(tmp, _path, overwrite: true);
    }

    internal static string Sanitize(string name)
    {
        var s = new string(name.Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim();
        return s.Length == 0 ? "Tablet" : s;
    }
}
