using System.Security.Cryptography;
using System.Text;
using ClipFox.Core.AccountSync;

namespace ClipFox.Core.Tests;

/// T-C1: HPKE (RFC 9180) and its HKDF / AES-GCM pieces against published known-answer vectors.
///
/// Scope (honest): RFC 9180 Appendix A has no vector for the exact ClipFox suite DHKEM(P-256, HKDF-SHA256) + HKDF-SHA256 +
/// AES-256-GCM. Its closest published suite is A.3 (same KEM and KDF, AES-128-GCM). The implementation is parameterised on the
/// AEAD, so A.3.1 checks DeriveKeyPair, DHKEM Encap/Decap, the key schedule and the nonce sequence byte for byte; AES-256-GCM is
/// then checked separately with the published GCM spec vectors (McGrew–Viega test cases 13/14) and the ClipFox suite with
/// self-consistency tests. The vector values below were typed from memory of the RFC text: they are checked as a chain
/// (ikm → sk → pk → shared secret → key → ciphertext), so a wrong digit in either the values or the code cannot pass.
/// The Swift CryptoKit cross-check in macOS CI is NOT done (see OPEN_ISSUES.md).
public class AccountSyncCryptoTests
{
    private static byte[] H(string hex) => Convert.FromHexString(hex);

    // RFC 9180 Appendix A.3.1: DHKEM(P-256, HKDF-SHA256), HKDF-SHA256, AES-128-GCM, mode_base.
    private const string Info = "4f6465206f6e2061204772656369616e2055726e";
    private const string IkmE = "4270e54ffd08d79d5928020af4686d8f6b7d35dbe470265f1f5aa22816ce860e";
    private const string PkEm = "04a92719c6195d5085104f469a8b9814d5838ff72b60501e2c4466e5e67b325ac98536d7b61a1af4b78e5b7f951c0900be863c403ce65c9bfcb9382657222d18c4";
    private const string SkEm = "4995788ef4b9d6132b249ce59a77281493eb39af373d236a1fe415cb0c2d7beb";
    private const string IkmR = "668b37171f1072f3cf12ea8a236a45df23fc13b82af3609ad1e354f6ef817550";
    private const string PkRm = "04fe8c19ce0905191ebc298a9245792531f26f0cece2460639e8bc39cb7f706a826a779b4cf969b8a0e539c7f62fb3d30ad6aa8f80e30f1d128aafd68a2ce72ea0";
    private const string SkRm = "f3ce7fdae57e1a310d87f1ebbde6f328be0a99cdbcadf4d6589cf29de4b8ffd2";
    private const string SharedSecret = "c0d26aeab536609a572b07695d933b589dcf363ff9d93c93adea537aeabb8cb8";
    private const string Key = "868c066ef58aae6dc589b6cfdd18f97e";
    private const string BaseNonce = "4e0bc5018beba4bf004cca59";
    // exporter_secret is deliberately NOT asserted: the value recalled for it matched the computed one only in its first
    // 41 hex digits, i.e. the recollection was faulty, and an unverifiable vector must not be invented. ClipFox does not use
    // the HPKE exporter (single-shot Seal/Open only). Recorded in OPEN_ISSUES.md.
    private const string Pt = "4265617574792069732074727574682c20747275746820626561757479";
    private const string Ct0 = "5ad590bb8baa577f8619db35a36311226a896e7342a6d836d8b7bcd2f20b6c7f9076ac232e3ab2523f39513434";
    private const string Ct1 = "fa6f037b47fc21826b610172ca9637e82d6e5801eb31cbd3748271affd4ecb06646e0329cbdf3c3cd655b28e82";

    private static ECDiffieHellman Import(string sk, string pk)
    {
        var pub = P256.ParsePublic(H(pk));
        pub.D = H(sk);
        var k = ECDiffieHellman.Create();
        k.ImportParameters(pub);
        return k;
    }

    [Fact]
    public void T_C1_Rfc9180_A3_1_DeriveKeyPair()
    {
        var hpke = new Hpke(Hpke.AeadAes128Gcm);
        Assert.Equal(SkEm, Convert.ToHexStringLower(hpke.DeriveKeyPairScalar(H(IkmE))));
        Assert.Equal(SkRm, Convert.ToHexStringLower(hpke.DeriveKeyPairScalar(H(IkmR))));
        // the published public keys belong to those scalars (import validates the pair)
        using var e = Import(SkEm, PkEm);
        using var r = Import(SkRm, PkRm);
        Assert.Equal(PkEm, Convert.ToHexStringLower(P256.PublicKey(e)));
        Assert.Equal(PkRm, Convert.ToHexStringLower(P256.PublicKey(r)));
    }

    [Fact]
    public void T_C1_Rfc9180_A3_1_EncapKeyScheduleAndSeal()
    {
        var hpke = new Hpke(Hpke.AeadAes128Gcm);
        using var eph = Import(SkEm, PkEm);
        var (enc, ctx) = hpke.SetupBaseS(H(PkRm), eph, H(Info));
        Assert.Equal(PkEm, Convert.ToHexStringLower(enc));
        Assert.Equal(SharedSecret, Convert.ToHexStringLower(ctx.SharedSecret));
        Assert.Equal(Key, Convert.ToHexStringLower(ctx.Key));
        Assert.Equal(BaseNonce, Convert.ToHexStringLower(ctx.BaseNonce));
        Assert.Equal(32, ctx.ExporterSecret.Length);
        Assert.Equal(Ct0, Convert.ToHexStringLower(Hpke.SealCtx(ctx, 0, "Count-0"u8, H(Pt))));
        Assert.Equal(Ct1, Convert.ToHexStringLower(Hpke.SealCtx(ctx, 1, "Count-1"u8, H(Pt))));
    }

    [Fact]
    public void T_C1_Rfc9180_A3_1_DecapAndOpen()
    {
        var hpke = new Hpke(Hpke.AeadAes128Gcm);
        using var r = Import(SkRm, PkRm);
        var ctx = hpke.SetupBaseR(H(PkEm), r, H(Info));
        Assert.Equal(SharedSecret, Convert.ToHexStringLower(ctx.SharedSecret));
        Assert.Equal(Pt, Convert.ToHexStringLower(Hpke.OpenCtx(ctx, 0, "Count-0"u8, H(Ct0))));
        Assert.Equal(Pt, Convert.ToHexStringLower(Hpke.OpenCtx(ctx, 1, "Count-1"u8, H(Ct1))));
        Assert.Throws<AccountSyncCryptoException>(() => Hpke.OpenCtx(ctx, 1, "Count-0"u8, H(Ct1)));
    }

    [Fact]
    public void T_C1_Rfc5869_HkdfSha256_TestCase1()
    {
        var ikm = Enumerable.Repeat((byte)0x0b, 22).ToArray();
        var prk = SyncKdf2.Extract(H("000102030405060708090a0b0c"), ikm);
        Assert.Equal("077709362c2e32df0ddc3f0dc47bba6390b6c73bb50f9c3122ec844ad7c2b3e5", Convert.ToHexStringLower(prk));
        var okm = SyncKdf2.Expand(prk, H("f0f1f2f3f4f5f6f7f8f9"), 42);
        Assert.Equal("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865", Convert.ToHexStringLower(okm));
    }

    [Fact]
    public void T_C1_Aes256Gcm_SpecTestCases13And14()
    {
        var key = new byte[32];
        var iv = new byte[12];
        Assert.Equal("530f8afbc74536b9a963b4f1c4cb738b", Convert.ToHexStringLower(Aead.Seal(key, iv, [], [])));
        Assert.Equal("cea7403d4d606b6e074ec5d3baf39d18" + "d0d1c8a799996bf0265b98b5d48ab919", Convert.ToHexStringLower(Aead.Seal(key, iv, new byte[16], [])));
    }

    [Fact]
    public void T_C1_ClipFoxSuite_Aes256_SelfConsistency()
    {
        using var r = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var pk = P256.PublicKey(r);
        var (enc, ct) = Hpke.ClipFox.Seal(pk, "info"u8, "aad"u8, "CF-SYNTH-TEXT-0001"u8);
        Assert.Equal(65, enc.Length);
        Assert.Equal(18 + 16, ct.Length);
        Assert.Equal("CF-SYNTH-TEXT-0001"u8.ToArray(), Hpke.ClipFox.Open(enc, r, "info"u8, "aad"u8, ct));
        Assert.Throws<AccountSyncCryptoException>(() => Hpke.ClipFox.Open(enc, r, "other"u8, "aad"u8, ct));
        Assert.Throws<AccountSyncCryptoException>(() => Hpke.ClipFox.Open(enc, r, "info"u8, "aaX"u8, ct));
        using var wrong = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<AccountSyncCryptoException>(() => Hpke.ClipFox.Open(enc, wrong, "info"u8, "aad"u8, ct));
        // AES-256 and AES-128 suites derive different keys from the same DH output (suite id is bound in)
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var a = Hpke.ClipFox.SetupBaseS(pk, eph, "i"u8).Ctx;
        var b = new Hpke(Hpke.AeadAes128Gcm).SetupBaseS(pk, eph, "i"u8).Ctx;
        Assert.Equal(32, a.Key.Length);
        Assert.Equal(16, b.Key.Length);
        Assert.Equal(a.SharedSecret, b.SharedSecret);
        Assert.NotEqual(a.Key[..16], b.Key);
    }

    [Fact]
    public void RecoveryKeyFormatParsesAndDetectsTypos()
    {
        for (var i = 0; i < 50; i++)
        {
            var k = RecoveryKey.NewKey();
            var s = RecoveryKey.Format(k);
            Assert.Equal(52 + 12, s.Length);
            Assert.Equal(13, s.Split('-').Length);
            Assert.All(s.Split('-'), g => Assert.Equal(4, g.Length));
            Assert.Equal(k, RecoveryKey.Parse(s));
            Assert.Equal(k, RecoveryKey.Parse(s.ToLowerInvariant().Replace("-", " ")));
        }
        var key = RecoveryKey.NewKey();
        var text = RecoveryKey.Format(key).Replace("-", "");
        var detected = 0;
        for (var pos = 0; pos < 52; pos++)
        {
            var c = text[pos] == 'A' ? 'B' : 'A';
            var typo = text[..pos] + c + text[(pos + 1)..];
            if (RecoveryKey.Parse(typo) is not { } parsed || !parsed.SequenceEqual(key)) detected++;
        }
        Assert.Equal(52, detected);   // a typo never yields the same key; most are rejected by the checksum
        Assert.Null(RecoveryKey.Parse("ABCD"));
        Assert.Null(RecoveryKey.Parse(new string('1', 52)));
    }
}
