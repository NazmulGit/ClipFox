// Account sync (preview) crypto building blocks, clean-room on System.Security.Cryptography only:
//   * P-256 key encoding (uncompressed SEC1 points), ECDSA P-256/SHA-256 signatures (IEEE P1363, 64 bytes)
//   * HPKE RFC 9180, mode_base, DHKEM(P-256, HKDF-SHA256) + HKDF-SHA256 + AES-GCM (AES-256-GCM in ClipFox; the
//     AES-128-GCM suite exists only so the RFC 9180 Appendix A.3 published vectors can be checked)
//   * HKDF-SHA256 labels "ClipFox sync v1 <purpose>" (design SYNC_ARCHITECTURE.md §5)
// No network code, no new packages. See docs/kb/account-sync.md.
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace ClipFox.Core.AccountSync;

/// Thrown for every malformed / unauthenticated input. The engine catches it and only counts it.
public sealed class AccountSyncCryptoException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public static class P256
{
    public const int PublicKeyLength = 65;          // 0x04 || X || Y
    public const int SignatureLength = 64;          // IEEE P1363 r || s
    public const int ScalarLength = 32;

    /// Group order n of P-256 (SEC 2 / FIPS 186-4).
    internal static readonly BigInteger Order = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551",
        System.Globalization.NumberStyles.HexNumber);

    public static byte[] Export(ECParameters p)
    {
        var o = new byte[PublicKeyLength];
        o[0] = 4;
        Pad(p.Q.X!).CopyTo(o, 1);
        Pad(p.Q.Y!).CopyTo(o, 33);
        return o;
    }

    public static byte[] PublicKey(ECDsa k) => Export(k.ExportParameters(false));
    public static byte[] PublicKey(ECDiffieHellman k) => Export(k.ExportParameters(false));

    private static byte[] Pad(byte[] v)
    {
        if (v.Length == 32) return v;
        var o = new byte[32];
        v.AsSpan(Math.Max(0, v.Length - 32)).CopyTo(o.AsSpan(Math.Max(0, 32 - v.Length)));
        return o;
    }

    public static ECParameters ParsePublic(ReadOnlySpan<byte> pub)
    {
        if (pub.Length != PublicKeyLength || pub[0] != 4) throw new AccountSyncCryptoException("BAD_PUBLIC_KEY");
        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = pub.Slice(1, 32).ToArray(), Y = pub.Slice(33, 32).ToArray() },
        };
    }

    /// Imports a peer ECDH public key; throws AccountSyncCryptoException for points not on the curve. (Windows CNG reports an
    /// invalid point as PlatformNotSupportedException wrapping CryptographicException; found by the T-C4 fuzz test.)
    public static ECDiffieHellman ImportEcdh(ReadOnlySpan<byte> pub)
    {
        var k = ECDiffieHellman.Create();
        try { k.ImportParameters(ParsePublic(pub)); return k; }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException or AccountSyncCryptoException)
        { k.Dispose(); throw new AccountSyncCryptoException("BAD_PUBLIC_KEY"); }
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SignatureLength || publicKey.Length != PublicKeyLength) return false;
        try
        {
            using var k = ECDsa.Create();
            k.ImportParameters(ParsePublic(publicKey));
            return k.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException or AccountSyncCryptoException) { return false; }
    }

    public static byte[] Sign(ECDsa key, ReadOnlySpan<byte> data) =>
        key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// Raw ECDH shared secret (the X coordinate, 32 bytes), as RFC 9180 DH() for P-256.
    public static byte[] DeriveRaw(ECDiffieHellman priv, ECDiffieHellman peer) => priv.DeriveRawSecretAgreement(peer.PublicKey);
}

/// HKDF-SHA256 (RFC 5869) with the ClipFox label scheme.
public static class SyncKdf2
{
    public static byte[] Extract(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> ikm)
    {
        var prk = new byte[32];
        HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt, prk);
        return prk;
    }

    public static byte[] Expand(ReadOnlySpan<byte> prk, ReadOnlySpan<byte> info, int length)
    {
        var okm = new byte[length];
        HKDF.Expand(HashAlgorithmName.SHA256, prk, okm, info);
        return okm;
    }

    /// HKDF(key, salt = "", info = "ClipFox sync v1 " + purpose).
    public static byte[] Derive(ReadOnlySpan<byte> key, string purpose, int length = 32) =>
        Expand(Extract([], key), Encoding.UTF8.GetBytes("ClipFox sync v1 " + purpose), length);
}

/// AES-GCM helpers (96-bit nonce, 128-bit tag).
public static class Aead
{
    public const int NonceLength = 12, TagLength = 16;

    public static byte[] Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad)
    {
        var o = new byte[plain.Length + TagLength];
        using var g = new AesGcm(key, TagLength);
        g.Encrypt(nonce, plain, o.AsSpan(0, plain.Length), o.AsSpan(plain.Length), aad);
        return o;
    }

    /// Opens ciphertext||tag; throws AccountSyncCryptoException(code) when it doesn't authenticate.
    public static byte[] Open(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> aad, string code = "AEAD_FAIL")
    {
        if (sealedData.Length < TagLength) throw new AccountSyncCryptoException(code);
        var plain = new byte[sealedData.Length - TagLength];
        try
        {
            using var g = new AesGcm(key, TagLength);
            g.Decrypt(nonce, sealedData[..^TagLength], sealedData[^TagLength..], plain, aad);
            return plain;
        }
        catch (CryptographicException) { throw new AccountSyncCryptoException(code); }
    }

    /// Nonce-prefixed seal: nonce[12] || ct || tag.
    public static byte[] SealWithNonce(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        return [.. nonce, .. Seal(key, nonce, plain, aad)];
    }

    public static byte[] OpenWithNonce(ReadOnlySpan<byte> key, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> aad, string code = "AEAD_FAIL")
    {
        if (blob.Length < NonceLength + TagLength) throw new AccountSyncCryptoException(code);
        return Open(key, blob[..NonceLength], blob[NonceLength..], aad, code);
    }
}

/// HPKE (RFC 9180) mode_base, single-shot, DHKEM(P-256, HKDF-SHA256) (kem_id 0x0010), HKDF-SHA256 (kdf_id 0x0001),
/// AES-128-GCM (aead_id 0x0001) or AES-256-GCM (aead_id 0x0002). Written from the RFC text; checked against the
/// Appendix A.3 published vectors in AccountSyncCryptoTests (T-C1).
public sealed class Hpke
{
    public const ushort KemP256 = 0x0010, KdfSha256 = 0x0001, AeadAes128Gcm = 0x0001, AeadAes256Gcm = 0x0002;
    private const int Nsecret = 32, Nh = 32, Nn = 12, Npk = 65;
    private static readonly byte[] V1 = "HPKE-v1"u8.ToArray();

    public ushort AeadId { get; }
    private readonly int _nk;
    private readonly byte[] _kemSuite;
    private readonly byte[] _suite;

    /// The ClipFox suite: DHKEM(P-256, HKDF-SHA256), HKDF-SHA256, AES-256-GCM.
    public static readonly Hpke ClipFox = new(AeadAes256Gcm);

    public Hpke(ushort aeadId)
    {
        if (aeadId is not (AeadAes128Gcm or AeadAes256Gcm)) throw new ArgumentOutOfRangeException(nameof(aeadId));
        AeadId = aeadId;
        _nk = aeadId == AeadAes128Gcm ? 16 : 32;
        _kemSuite = [.. "KEM"u8, (byte)(KemP256 >> 8), (byte)KemP256];
        _suite = [.. "HPKE"u8, (byte)(KemP256 >> 8), (byte)KemP256, (byte)(KdfSha256 >> 8), (byte)KdfSha256, (byte)(aeadId >> 8), (byte)aeadId];
    }

    private static byte[] LabeledExtract(byte[] suite, ReadOnlySpan<byte> salt, string label, ReadOnlySpan<byte> ikm) =>
        SyncKdf2.Extract(salt, [.. V1, .. suite, .. Encoding.ASCII.GetBytes(label), .. ikm]);

    private static byte[] LabeledExpand(byte[] suite, ReadOnlySpan<byte> prk, string label, ReadOnlySpan<byte> info, int length)
    {
        Span<byte> l = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(l, (ushort)length);
        return SyncKdf2.Expand(prk, [.. l, .. V1, .. suite, .. Encoding.ASCII.GetBytes(label), .. info], length);
    }

    private byte[] ExtractAndExpand(ReadOnlySpan<byte> dh, ReadOnlySpan<byte> kemContext)
    {
        var prk = LabeledExtract(_kemSuite, [], "eae_prk", dh);
        return LabeledExpand(_kemSuite, prk, "shared_secret", kemContext, Nsecret);
    }

    /// RFC 9180 §7.1.3 DeriveKeyPair for P-256 (bitmask 0xFF): returns the 32-byte private scalar.
    public byte[] DeriveKeyPairScalar(ReadOnlySpan<byte> ikm)
    {
        var dkpPrk = LabeledExtract(_kemSuite, [], "dkp_prk", ikm);
        for (var counter = 0; counter < 256; counter++)
        {
            var bytes = LabeledExpand(_kemSuite, dkpPrk, "candidate", [(byte)counter], 32);
            bytes[0] &= 0xFF;
            var sk = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            if (!sk.IsZero && sk < P256.Order) return bytes;
        }
        throw new AccountSyncCryptoException("DERIVE_KEY_PAIR_ERROR");
    }

    public sealed record Context(byte[] Key, byte[] BaseNonce, byte[] ExporterSecret, byte[] SharedSecret);

    private Context KeySchedule(byte[] sharedSecret, ReadOnlySpan<byte> info)
    {
        var pskIdHash = LabeledExtract(_suite, [], "psk_id_hash", []);
        var infoHash = LabeledExtract(_suite, [], "info_hash", info);
        byte[] ctx = [0x00 /* mode_base */, .. pskIdHash, .. infoHash];
        var secret = LabeledExtract(_suite, sharedSecret, "secret", []);
        return new Context(
            LabeledExpand(_suite, secret, "key", ctx, _nk),
            LabeledExpand(_suite, secret, "base_nonce", ctx, Nn),
            LabeledExpand(_suite, secret, "exp", ctx, Nh),
            sharedSecret);
    }

    /// Encap with a caller-supplied ephemeral key (tests use the RFC's skE); returns enc and the sender context.
    public (byte[] Enc, Context Ctx) SetupBaseS(ReadOnlySpan<byte> pkR, ECDiffieHellman ephemeral, ReadOnlySpan<byte> info)
    {
        using var peer = P256.ImportEcdh(pkR);
        var dh = P256.DeriveRaw(ephemeral, peer);
        var enc = P256.PublicKey(ephemeral);
        var shared = ExtractAndExpand(dh, [.. enc, .. pkR]);
        return (enc, KeySchedule(shared, info));
    }

    /// Decap with the recipient's private key (pkR is its own public key).
    public Context SetupBaseR(ReadOnlySpan<byte> enc, ECDiffieHellman recipient, ReadOnlySpan<byte> info)
    {
        if (enc.Length != Npk) throw new AccountSyncCryptoException("HPKE_BAD_ENC");
        using var peer = P256.ImportEcdh(enc);
        byte[] dh;
        try { dh = P256.DeriveRaw(recipient, peer); }
        catch (CryptographicException) { throw new AccountSyncCryptoException("HPKE_DH_FAIL"); }
        var pkR = P256.PublicKey(recipient);
        var shared = ExtractAndExpand(dh, [.. enc, .. pkR]);
        return KeySchedule(shared, info);
    }

    public static byte[] Nonce(Context c, ulong seq)
    {
        var n = (byte[])c.BaseNonce.Clone();
        Span<byte> s = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(s, seq);
        for (var i = 0; i < 8; i++) n[Nn - 8 + i] ^= s[i];
        return n;
    }

    public static byte[] SealCtx(Context c, ulong seq, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> pt) => Aead.Seal(c.Key, Nonce(c, seq), pt, aad);
    public static byte[] OpenCtx(Context c, ulong seq, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ct) => Aead.Open(c.Key, Nonce(c, seq), ct, aad, "HPKE_OPEN_FAIL");

    /// Single-shot seal with a fresh ephemeral key: returns (enc, ciphertext||tag).
    public (byte[] Enc, byte[] Ct) Seal(ReadOnlySpan<byte> pkR, ReadOnlySpan<byte> info, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> pt)
    {
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var (enc, ctx) = SetupBaseS(pkR, eph, info);
        return (enc, SealCtx(ctx, 0, aad, pt));
    }

    public byte[] Open(ReadOnlySpan<byte> enc, ECDiffieHellman recipient, ReadOnlySpan<byte> info, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ct) =>
        OpenCtx(SetupBaseR(enc, recipient, info), 0, aad, ct);
}

/// Per-epoch keys derived from the Sync Root Key (design §5.2).
public sealed class EpochKeys
{
    public uint Epoch { get; }
    public byte[] ItemWrapKey { get; }
    public byte[] DedupeKey { get; }
    public byte[] MetaKey { get; }

    public EpochKeys(uint epoch, ReadOnlySpan<byte> srk)
    {
        if (srk.Length != 32) throw new AccountSyncCryptoException("BAD_SRK");
        Epoch = epoch;
        ItemWrapKey = SyncKdf2.Derive(srk, "item-wrap");
        DedupeKey = SyncKdf2.Derive(srk, "dedupe");
        MetaKey = SyncKdf2.Derive(srk, "meta");
    }

    /// HMAC(dedupeKey, contentHash): lets the relay drop duplicates without learning the hash.
    public string DedupeTag(string contentHash) => Convert.ToHexStringLower(HMACSHA256.HashData(DedupeKey, Encoding.UTF8.GetBytes(contentHash)));

    /// Encrypts small metadata (device / group names) with metaKey (AAD = purpose label).
    public byte[] SealMeta(string value, string purpose) =>
        Aead.SealWithNonce(MetaKey, Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes("ClipFox sync v1 meta " + purpose));

    public string? OpenMeta(byte[] blob, string purpose)
    {
        try { return Encoding.UTF8.GetString(Aead.OpenWithNonce(MetaKey, blob, Encoding.UTF8.GetBytes("ClipFox sync v1 meta " + purpose))); }
        catch (AccountSyncCryptoException) { return null; }
    }
}

/// Recovery key: 256 random bits shown as 52 base32 characters (RFC 4648 alphabet) in 13 groups of 4. The 52 characters
/// carry 260 bits: the 256 key bits followed by a 4-bit checksum (the top 4 bits of SHA-256(key)).
public static class RecoveryKey
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    public const int Chars = 52, Groups = 13, GroupSize = 4;

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    public static string Format(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32) throw new ArgumentException("A recovery key is 32 bytes.", nameof(key));
        byte[] bits = [.. key, (byte)(SHA256.HashData(key)[0] & 0xF0)];   // 264 bits, last 4 unused
        var sb = new StringBuilder(Chars + Groups);
        for (var i = 0; i < Chars; i++)
        {
            var bit = i * 5;
            var v = 0;
            for (var b = 0; b < 5; b++) v = (v << 1) | ((bits[(bit + b) / 8] >> (7 - (bit + b) % 8)) & 1);
            if (i > 0 && i % GroupSize == 0) sb.Append('-');
            sb.Append(Alphabet[v]);
        }
        return sb.ToString();
    }

    /// Parses user input (case-insensitive; spaces and dashes ignored). Null when the length or checksum is wrong.
    public static byte[]? Parse(string? text)
    {
        if (text is null) return null;
        var clean = new StringBuilder();
        foreach (var c in text)
        {
            if (c is ' ' or '-' or '\t' or '\r' or '\n') continue;
            clean.Append(char.ToUpperInvariant(c));
        }
        if (clean.Length != Chars) return null;
        var bits = new byte[33];
        for (var i = 0; i < Chars; i++)
        {
            var v = Alphabet.IndexOf(clean[i]);
            if (v < 0) return null;
            for (var b = 0; b < 5; b++)
                if (((v >> (4 - b)) & 1) == 1) { var bit = i * 5 + b; bits[bit / 8] |= (byte)(1 << (7 - bit % 8)); }
        }
        var key = bits[..32];
        if ((SHA256.HashData(key)[0] & 0xF0) != (bits[32] & 0xF0)) return null;
        return key;
    }

    /// The group at a 0-based index of the formatted key (used for "type groups 3 and 9 back to confirm").
    public static string Group(string formatted, int index) => formatted.Split('-')[index];

    /// KEK for the recovery box: HKDF(RK, "recovery-kek"). No password KDF: RK is 256 random bits.
    public static byte[] Kek(ReadOnlySpan<byte> key) => SyncKdf2.Derive(key, "recovery-kek");
}
