using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement.JPake;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace Awc.Protocol;

/// <summary>
/// One-time pairing with a short code, using J-PAKE (RFC 8236) so that the code is never sent and
/// cannot be brute-forced offline from what an eavesdropper or a fake computer sees. The shared key is
/// then bound to the computer's TLS certificate, which stops a relay in the middle.
/// The tablet side (Kotlin, BouncyCastle for Java) mirrors this class.
/// </summary>
public sealed class PairingParty
{
    public const string TabletId = "awc-tablet";
    public const string HostId = "awc-host";

    private readonly JPakeParticipant _p;
    private readonly string _partnerId;

    public PairingParty(bool isHost, string code)
    {
        _partnerId = isHost ? TabletId : HostId;
        _p = new JPakeParticipant(isHost ? HostId : TabletId, NormalizeCode(code).ToCharArray(),
            JPakePrimeOrderGroups.NIST_3072, new Sha256Digest(), new SecureRandom());
    }

    public static string NormalizeCode(string code) => new(code.Where(char.IsAsciiDigit).ToArray());

    /// <summary>Six random digits.</summary>
    public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public KvMessage Round1()
    {
        var r = _p.CreateRound1PayloadToSend();
        return new KvMessage().Set("id", r.ParticipantId)
            .Set("gx1", U(r.Gx1)).Set("gx2", U(r.Gx2))
            .Set("zkp1a", U(r.KnowledgeProofForX1[0])).Set("zkp1b", U(r.KnowledgeProofForX1[1]))
            .Set("zkp2a", U(r.KnowledgeProofForX2[0])).Set("zkp2b", U(r.KnowledgeProofForX2[1]));
    }

    public void ReceiveRound1(KvMessage m)
    {
        string id = m.Str("id");
        if (id != _partnerId) throw new PairingException("Unexpected pairing partner.");
        _p.ValidateRound1PayloadReceived(new JPakeRound1Payload(id, B(m, "gx1"), B(m, "gx2"),
            new[] { B(m, "zkp1a"), B(m, "zkp1b") }, new[] { B(m, "zkp2a"), B(m, "zkp2b") }));
    }

    public KvMessage Round2()
    {
        var r = _p.CreateRound2PayloadToSend();
        return new KvMessage().Set("id", r.ParticipantId).Set("a", U(r.A))
            .Set("zkpa", U(r.KnowledgeProofForX2s[0])).Set("zkpb", U(r.KnowledgeProofForX2s[1]));
    }

    public void ReceiveRound2(KvMessage m)
    {
        string id = m.Str("id");
        if (id != _partnerId) throw new PairingException("Unexpected pairing partner.");
        _p.ValidateRound2PayloadReceived(new JPakeRound2Payload(id, B(m, "a"), new[] { B(m, "zkpa"), B(m, "zkpb") }));
    }

    /// <summary>Session key from the J-PAKE result. Equal on both sides only if both used the same code.</summary>
    public byte[] DeriveKey(byte[] serverNonce)
    {
        byte[] km = _p.CalculateKeyingMaterial().ToByteArrayUnsigned();
        return SHA256.HashData(Concat(Encoding.ASCII.GetBytes("AWC2-PAIR-K"), km, serverNonce));
    }

    public static byte[] ConfirmMac(byte[] key, bool fromHost, byte[] hostFingerprint, byte[] serverNonce) =>
        HMACSHA256.HashData(key, Concat(Encoding.ASCII.GetBytes(fromHost ? "AWC2-S" : "AWC2-C"), hostFingerprint, serverNonce));

    /// <summary>Long-term secret for later connections. Derived on both sides, never sent.</summary>
    public static byte[] Token(byte[] key) => HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("AWC2-TOKEN"));

    /// <summary>Proof for a later connection: binds the token to this connection's nonce and computer certificate.</summary>
    public static byte[] AuthProof(byte[] token, byte[] serverNonce, byte[] hostFingerprint) =>
        HMACSHA256.HashData(token, Concat(Encoding.ASCII.GetBytes("AWC2-AUTH"), serverNonce, hostFingerprint));

    internal static byte[] Concat(params byte[][] parts)
    {
        var r = new byte[parts.Sum(p => p.Length)];
        int o = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
        return r;
    }

    private static byte[] U(BigInteger v) => v.ToByteArrayUnsigned();
    private static BigInteger B(KvMessage m, string key) => new(1, m.Bytes(key));
}

public sealed class PairingException(string message) : Exception(message);
