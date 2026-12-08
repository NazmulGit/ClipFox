using System.Security.Cryptography;
using System.Text;
using ClipFox.Core.AccountSync;

namespace ClipFox.Core.Tests;

/// Roster verifier unit tests (design §4): genesis, approved adds, revoke, rotate, recovery co-signed add, recovery-rotate,
/// and rejection of forged / out-of-order / unsigned entries and entries signed by a device that was not trusted at that point.
public class AccountSyncRosterTests
{
    private const string Account = "acct-alice";

    private sealed class Dev : IDisposable
    {
        public readonly string Id = Guid.NewGuid().ToString("D").ToUpperInvariant();
        public readonly ECDsa Dik = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public readonly ECDiffieHellman Dek = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        public byte[] DikPub => P256.PublicKey(Dik);
        public byte[] DekPub => P256.PublicKey(Dek);
        public byte[] Sign(byte[] d) => P256.Sign(Dik, d);
        public void Dispose() { Dik.Dispose(); Dek.Dispose(); }
    }

    private static readonly ECDsa RkSign = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly ECDiffieHellman RkEnc = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    private static SignedRosterEntry Genesis(Dev d) => SignedRosterEntry.Create(new RosterEntry
    {
        AccountId = Account, Seq = 1, PrevHash = SignedRosterEntry.GenesisPrevHash, Type = RosterTypes.Genesis, Signer = d.Id,
        DeviceId = d.Id, Dik = d.DikPub, Dek = d.DekPub, Platform = "windows", Epoch = 1,
        RkSignPub = P256.PublicKey(RkSign), RkEncPub = P256.PublicKey(RkEnc),
    }, d.Sign);

    private static SignedRosterEntry Entry(List<SignedRosterEntry> chain, string type, Dev signer, Dev? target = null, uint epoch = 1,
        Func<byte[], byte[]>? coSign = null, string? signerIdOverride = null, long? seqOverride = null)
    {
        var e = new RosterEntry
        {
            AccountId = Account, Seq = seqOverride ?? chain.Count + 1, PrevHash = chain[^1].Hash, Type = type, Signer = signerIdOverride ?? signer.Id,
            DeviceId = target?.Id, Dik = target?.DikPub, Dek = target?.DekPub, Epoch = epoch,
        };
        if (type == RosterTypes.RecoveryRotate)
        {
            e.RkSignPub = P256.PublicKey(ECDsa.Create(ECCurve.NamedCurves.nistP256));
            e.RkEncPub = P256.PublicKey(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));
        }
        return SignedRosterEntry.Create(e, signer.Sign, coSign);
    }

    [Fact]
    public void ValidChainVerifies_AddRevokeRotateRecoveryRotate()
    {
        using Dev a = new(), b = new(), c = new();
        var chain = new List<SignedRosterEntry> { Genesis(a) };
        chain.Add(Entry(chain, RosterTypes.Add, a, b));
        chain.Add(Entry(chain, RosterTypes.Add, b, c));       // approved by b, which a trusted
        chain.Add(Entry(chain, RosterTypes.Revoke, c, b));
        chain.Add(Entry(chain, RosterTypes.Rotate, c, epoch: 2));
        chain.Add(Entry(chain, RosterTypes.RecoveryRotate, a, epoch: 2));
        var st = RosterVerifier.Verify(chain, Account);
        Assert.Equal(6, st.HeadSeq);
        Assert.Equal(2u, st.Epoch);
        Assert.True(st.IsActive(a.Id));
        Assert.False(st.IsActive(b.Id));
        Assert.Equal(4, st.Devices[b.Id].RevokedSeq);
        Assert.Equal(chain[^1].Hash, st.HeadHash);
        Assert.Equal(chain[0].Hash, st.GenesisHash);
        Assert.NotEqual(P256.PublicKey(RkSign), st.RkSignPub);
    }

    [Fact]
    public void RejectsForgedOutOfOrderUnsignedAndUntrustedEntries()
    {
        using Dev a = new(), b = new(), mallory = new();
        var chain = new List<SignedRosterEntry> { Genesis(a), };
        chain.Add(Entry(chain, RosterTypes.Add, a, b));

        // signed by a device that is not in the roster (relay or attacker)
        Assert.Equal("SIGNER_NOT_TRUSTED", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, mallory, mallory, signerIdOverride: "relay")], Account)).Code);
        // claims a trusted signer but signed with another key
        Assert.Equal("SIGNATURE_BAD", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, mallory, mallory, signerIdOverride: a.Id)], Account)).Code);
        // unsigned (empty signature)
        var unsigned = Entry(chain, RosterTypes.Add, a, mallory) with { Sig = [] };
        Assert.Equal("SIGNATURE_BAD", Assert.Throws<RosterException>(() => RosterVerifier.Verify([.. chain, unsigned], Account)).Code);
        // body changed after signing
        var forged = Entry(chain, RosterTypes.Add, a, mallory);
        var body = (byte[])forged.Body.Clone();
        body[^5] ^= 1;
        Assert.Throws<RosterException>(() => RosterVerifier.Verify([.. chain, forged with { Body = body }], Account));
        // out of order / gap / wrong prevHash
        var e4 = Entry(chain, RosterTypes.Add, a, mallory, seqOverride: 4);
        Assert.Equal("ENTRY_SEQ", Assert.Throws<RosterException>(() => RosterVerifier.Verify([.. chain, e4], Account)).Code);
        Assert.Equal("ENTRY_PREV_HASH", Assert.Throws<RosterException>(() => RosterVerifier.Verify([chain[0], Entry(chain, RosterTypes.Add, a, b, seqOverride: 2)], Account)).Code);
        Assert.Throws<RosterException>(() => RosterVerifier.Verify([chain[1], chain[0]], Account));
        // other account
        Assert.Equal("ENTRY_ACCOUNT", Assert.Throws<RosterException>(() => RosterVerifier.Verify(chain, "acct-bob")).Code);
        // pinned genesis
        Assert.Equal("GENESIS_PIN_MISMATCH", Assert.Throws<RosterException>(() => RosterVerifier.Verify([Genesis(b)], Account, pinnedGenesisHash: chain[0].Hash)).Code);
    }

    [Fact]
    public void RevokedDeviceCannotSignLaterEntries()
    {
        using Dev a = new(), b = new(), c = new();
        var chain = new List<SignedRosterEntry> { Genesis(a) };
        chain.Add(Entry(chain, RosterTypes.Add, a, b));
        chain.Add(Entry(chain, RosterTypes.Revoke, a, b));
        chain.Add(Entry(chain, RosterTypes.Rotate, a, epoch: 2));
        Assert.Equal("SIGNER_NOT_TRUSTED", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, b, c, epoch: 2)], Account)).Code);
        Assert.Equal("ADD_DUPLICATE", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, a, b, epoch: 2)], Account)).Code);
        Assert.Equal("ADD_EPOCH", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, a, c, epoch: 1)], Account)).Code);
        Assert.Equal("ROTATE_EPOCH", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Rotate, a, epoch: 4)], Account)).Code);
    }

    [Fact]
    public void RecoveryAddNeedsTheCurrentRecoveryCoSignature()
    {
        using Dev a = new(), fresh = new();
        var chain = new List<SignedRosterEntry> { Genesis(a) };
        var ok = Entry(chain, RosterTypes.Add, fresh, fresh, coSign: d => P256.Sign(RkSign, d));
        var st = RosterVerifier.Verify([.. chain, ok], Account);
        Assert.True(st.Devices[fresh.Id].ViaRecoveryKey);
        Assert.Equal("COSIGNATURE_BAD", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, fresh, fresh)], Account)).Code);
        using var otherRk = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal("COSIGNATURE_BAD", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, fresh, fresh, coSign: d => P256.Sign(otherRk, d))], Account)).Code);
        // after recovery-rotate the old recovery key no longer co-signs
        chain.Add(Entry(chain, RosterTypes.RecoveryRotate, a));
        Assert.Equal("COSIGNATURE_BAD", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, fresh, fresh, coSign: d => P256.Sign(RkSign, d))], Account)).Code);
    }

    [Fact]
    public void DeviceLimitIsEnforced()
    {
        var devs = Enumerable.Range(0, 22).Select(_ => new Dev()).ToList();
        var chain = new List<SignedRosterEntry> { Genesis(devs[0]) };
        for (var i = 1; i < 20; i++) chain.Add(Entry(chain, RosterTypes.Add, devs[0], devs[i]));
        Assert.Equal(20, RosterVerifier.Verify(chain, Account).ActiveCount);
        Assert.Equal("DEVICE_LIMIT", Assert.Throws<RosterException>(() =>
            RosterVerifier.Verify([.. chain, Entry(chain, RosterTypes.Add, devs[0], devs[20])], Account)).Code);
        Assert.Equal("DEVICE_LIMIT", Assert.Throws<RosterException>(() => RosterVerifier.Verify(chain.Take(11).ToList(), Account, maxDevices: 10)).Code);
        foreach (var d in devs) d.Dispose();
    }

    [Fact]
    public void JoinRequestSafetyCodeAndQr()
    {
        using var d = new Dev();
        var req = SignedJoinRequest.Create(new JoinRequest
        {
            AccountId = Account, DeviceId = d.Id, Platform = "android", Name = "alice-android", Dik = d.DikPub, Dek = d.DekPub,
            Nonce = RandomNumberGenerator.GetBytes(32), CreatedAtMs = 1,
        }, data => P256.Sign(d.Dik, data));
        Assert.Equal(d.Id, req.Verify().DeviceId);
        var code = SafetyCode.Compute(req, new string('a', 64));
        Assert.Matches(@"^\d{4}( \d{4}){5}$", code);
        Assert.Equal(code, SafetyCode.Compute(req, new string('a', 64)));
        Assert.NotEqual(code, SafetyCode.Compute(req, new string('b', 64)));
        Assert.True(SafetyCode.Matches(code, code.Replace(" ", "")));
        Assert.False(SafetyCode.Matches(code, code[..^1] + (code[^1] == '0' ? '1' : '0')));
        Assert.False(SafetyCode.Matches(code, code[..20]));
        var secret = RandomNumberGenerator.GetBytes(32);
        var qr = QrPayload.Create(req, secret);
        Assert.True(QrPayload.Matches(qr, req));
        var body = (byte[])req.Body.Clone();
        body[10] ^= 1;
        Assert.False(QrPayload.Matches(qr, req with { Body = body }));
        Assert.Throws<RosterException>(() => (req with { Body = body }).Verify());
        Assert.Equal("JOIN_SIGNATURE_BAD", Assert.Throws<RosterException>(() => (req with { Sig = new byte[64] }).Verify()).Code);
    }

    [Fact]
    public void KeyWrapsAreSignedAndBoundToRecipient()
    {
        using Dev from = new(), to = new();
        var srk = RandomNumberGenerator.GetBytes(32);
        var w = KeyWrap.Create(Account, from.Id, to.Id, 3, srk, to.DekPub, from.Sign, DateTimeOffset.UnixEpoch);
        var b = w.Parse();
        Assert.True(w.VerifyFrom(from.DikPub));
        Assert.False(w.VerifyFrom(to.DikPub));
        Assert.Equal(srk, Hpke.ClipFox.Open(b.Enc, to.Dek, KeyWrap.Info(Account, to.Id, 3), [], b.Ct));
        Assert.Throws<AccountSyncCryptoException>(() => Hpke.ClipFox.Open(b.Enc, to.Dek, KeyWrap.Info(Account, to.Id, 4), [], b.Ct));
        Assert.Throws<AccountSyncCryptoException>(() => Hpke.ClipFox.Open(b.Enc, from.Dek, KeyWrap.Info(Account, to.Id, 3), [], b.Ct));
    }

    [Fact]
    public void RecoveryBoxOpensOnlyWithTheRightKey()
    {
        var rk = RecoveryKey.NewKey();
        var box = RecoveryRecord.SealBox(rk, Account, RkSign, RkEnc);
        var (s, e) = RecoveryRecord.OpenBox(rk, Account, box);
        Assert.Equal(P256.PublicKey(RkSign), P256.PublicKey(s));
        Assert.Equal(P256.PublicKey(RkEnc), P256.PublicKey(e));
        Assert.Equal("RECOVERY_KEY_WRONG", Assert.Throws<AccountSyncCryptoException>(() => RecoveryRecord.OpenBox(RecoveryKey.NewKey(), Account, box)).Code);
        Assert.Equal("RECOVERY_KEY_WRONG", Assert.Throws<AccountSyncCryptoException>(() => RecoveryRecord.OpenBox(rk, "acct-bob", box)).Code);
        Assert.NotNull(Encoding.UTF8.GetString(box));
    }
}
