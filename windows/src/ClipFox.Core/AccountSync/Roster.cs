// Signed, hash-chained, append-only device roster; join requests; signed key wraps; recovery record
// (design SYNC_ARCHITECTURE.md §4, §5.2, §5.3). The relay only stores these; it cannot create a valid entry.
//
// Every signed object is carried as its exact canonical UTF-8 JSON bytes ("Body") plus signature(s), so verification never
// depends on re-serialising. Signatures are ECDSA P-256 / SHA-256 (IEEE P1363) over a domain label + Body.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core.AccountSync;

public sealed class RosterException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public static class RosterTypes
{
    public const string Genesis = "genesis", Add = "add", Revoke = "revoke", Rotate = "rotate", RecoveryRotate = "recovery-rotate";
}

public sealed class RosterEntry
{
    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("account")] public string AccountId { get; set; } = "";
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("prevHash")] public string PrevHash { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("signer")] public string Signer { get; set; } = "";
    [JsonPropertyName("deviceId")] public string? DeviceId { get; set; }
    [JsonPropertyName("dik")] public byte[]? Dik { get; set; }
    [JsonPropertyName("dek")] public byte[]? Dek { get; set; }
    /// Device name sealed with metaKey of `epoch` (the relay cannot read it).
    [JsonPropertyName("name")] public byte[]? NameSealed { get; set; }
    [JsonPropertyName("platform")] public string? Platform { get; set; }
    [JsonPropertyName("epoch")] public uint Epoch { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    /// Recovery signing / encryption public keys (genesis, recovery-rotate).
    [JsonPropertyName("rkSign")] public byte[]? RkSignPub { get; set; }
    [JsonPropertyName("rkEnc")] public byte[]? RkEncPub { get; set; }
    /// Revoke only: the item ids (16-byte big-endian GUIDs, concatenated, sorted) of the revoked device's items that the
    /// revoker had already accepted. Those stay valid history; anything else signed by the revoked key is rejected.
    [JsonPropertyName("kept")] public byte[]? KeptItems { get; set; }
    [JsonPropertyName("createdAt")] public long CreatedAtMs { get; set; }

    public const int MaxKeptItems = 5000;
}

public sealed record SignedRosterEntry(byte[] Body, byte[] Sig, byte[]? CoSig = null)
{
    /// 5000 kept item ids (80 KB, ~107 KB as base64) plus the other fields fit.
    public const int MaxBodyBytes = 128 * 1024;
    internal static readonly byte[] SigLabel = "ClipFox roster v1\n"u8.ToArray();
    internal static readonly byte[] CoSigLabel = "ClipFox roster recovery co-sign v1\n"u8.ToArray();
    public static readonly string GenesisPrevHash = new('0', 64);

    public string Hash => Convert.ToHexStringLower(SHA256.HashData([.. Body, .. Sig, .. CoSig ?? []]));

    public static byte[] SignedBytes(byte[] body) => [.. SigLabel, .. body];
    public static byte[] CoSignedBytes(byte[] body) => [.. CoSigLabel, .. body];

    public RosterEntry Parse()
    {
        if (Body is null || Body.Length == 0 || Body.Length > MaxBodyBytes || Sig is null) throw new RosterException("ENTRY_SIZE");
        try { return JsonSerializer.Deserialize<RosterEntry>(Body, Protocol.Json) ?? throw new RosterException("ENTRY_BAD"); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException)
        { throw new RosterException("ENTRY_BAD"); }
    }

    public static SignedRosterEntry Create(RosterEntry e, Func<byte[], byte[]> sign, Func<byte[], byte[]>? coSign = null)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(e, Protocol.Json);
        return new SignedRosterEntry(body, sign(SignedBytes(body)), coSign?.Invoke(CoSignedBytes(body)));
    }
}

public sealed class RosterDevice
{
    public string Id = "";
    public byte[] Dik = [];
    public byte[] Dek = [];
    public byte[]? NameSealed;
    public uint NameEpoch;
    public string Platform = "";
    public long AddedSeq;
    public string AddedBy = "";
    public long AddedAtMs;
    public long? RevokedSeq;
    public bool ViaRecoveryKey;
    /// After revocation: the items that stay valid (from the revoke entry).
    public HashSet<Guid> KeptItems = [];
    public bool IsActive => RevokedSeq is null;
}

/// Verified view of a roster chain.
public sealed class RosterState
{
    public string AccountId = "";
    public Dictionary<string, RosterDevice> Devices = new(StringComparer.Ordinal);
    public uint Epoch;
    public byte[] RkSignPub = [];
    public byte[] RkEncPub = [];
    public long HeadSeq;
    public string HeadHash = SignedRosterEntry.GenesisPrevHash;
    public string GenesisHash = "";
    /// Hash of each entry by seq (index 0 = seq 1).
    public List<string> Hashes = [];
    public int ActiveCount => Devices.Values.Count(d => d.IsActive);
    public bool IsActive(string deviceId) => Devices.TryGetValue(deviceId, out var d) && d.IsActive;
    public string? HashAt(long seq) => seq >= 1 && seq <= Hashes.Count ? Hashes[(int)seq - 1] : null;
}

public static class RosterVerifier
{
    public const int HardMaxDevices = 20;

    /// Verifies a full chain from genesis. Throws RosterException for any forged, unsigned, out-of-order or unauthorised entry.
    public static RosterState Verify(IReadOnlyList<SignedRosterEntry> entries, string accountId, string? pinnedGenesisHash = null, int maxDevices = HardMaxDevices)
    {
        if (entries.Count == 0) throw new RosterException("ROSTER_EMPTY");
        var st = new RosterState { AccountId = accountId };
        foreach (var se in entries) Apply(st, se, pinnedGenesisHash, Math.Min(maxDevices, HardMaxDevices));
        return st;
    }

    /// Applies one more entry to an already verified state (same rules).
    public static void Apply(RosterState st, SignedRosterEntry se, string? pinnedGenesisHash = null, int maxDevices = HardMaxDevices)
    {
        var e = se.Parse();
        if (e.V != 1) throw new RosterException("ENTRY_VERSION");
        if (e.AccountId != st.AccountId) throw new RosterException("ENTRY_ACCOUNT");
        if (e.Seq != st.HeadSeq + 1) throw new RosterException("ENTRY_SEQ");
        if (e.PrevHash != st.HeadHash) throw new RosterException("ENTRY_PREV_HASH");
        var signed = SignedRosterEntry.SignedBytes(se.Body);

        if (e.Seq == 1)
        {
            if (e.Type != RosterTypes.Genesis) throw new RosterException("GENESIS_MISSING");
            if (e.DeviceId is null || e.Signer != e.DeviceId || e.Dik is null || e.Dek is null || e.Epoch != 1 ||
                e.RkSignPub is null || e.RkEncPub is null) throw new RosterException("GENESIS_BAD");
            CheckKeys(e.Dik, e.Dek);
            CheckKey(e.RkSignPub); CheckKey(e.RkEncPub);
            if (!P256.Verify(e.Dik, signed, se.Sig)) throw new RosterException("SIGNATURE_BAD");
            var gh = se.Hash;
            if (pinnedGenesisHash is not null && pinnedGenesisHash != gh) throw new RosterException("GENESIS_PIN_MISMATCH");
            st.Devices[e.DeviceId] = NewDevice(e, 1, e.DeviceId, false);
            st.Epoch = 1;
            st.RkSignPub = e.RkSignPub;
            st.RkEncPub = e.RkEncPub;
            st.GenesisHash = gh;
            Advance(st, e.Seq, gh);
            return;
        }

        switch (e.Type)
        {
            case RosterTypes.Add:
            {
                if (e.DeviceId is null || e.Dik is null || e.Dek is null) throw new RosterException("ADD_BAD");
                CheckKeys(e.Dik, e.Dek);
                if (st.Devices.ContainsKey(e.DeviceId)) throw new RosterException("ADD_DUPLICATE");
                if (e.Epoch != st.Epoch) throw new RosterException("ADD_EPOCH");
                if (st.ActiveCount >= maxDevices) throw new RosterException("DEVICE_LIMIT");
                bool viaRecovery;
                if (e.Signer == e.DeviceId)
                {
                    // recovery-key path: self-signed by the new device AND co-signed by the current recovery signing key
                    if (!P256.Verify(e.Dik, signed, se.Sig)) throw new RosterException("SIGNATURE_BAD");
                    if (se.CoSig is null || !P256.Verify(st.RkSignPub, SignedRosterEntry.CoSignedBytes(se.Body), se.CoSig)) throw new RosterException("COSIGNATURE_BAD");
                    viaRecovery = true;
                }
                else
                {
                    RequireActiveSigner(st, e, signed, se.Sig);
                    viaRecovery = false;
                }
                st.Devices[e.DeviceId] = NewDevice(e, e.Seq, e.Signer, viaRecovery);
                break;
            }
            case RosterTypes.Revoke:
            {
                RequireActiveSigner(st, e, signed, se.Sig);
                if (e.DeviceId is null || !st.IsActive(e.DeviceId)) throw new RosterException("REVOKE_UNKNOWN");
                var kept = e.KeptItems ?? [];
                if (kept.Length % 16 != 0 || kept.Length / 16 > RosterEntry.MaxKeptItems) throw new RosterException("REVOKE_KEPT_BAD");
                var dev = st.Devices[e.DeviceId];
                dev.RevokedSeq = e.Seq;
                for (var i = 0; i < kept.Length; i += 16) dev.KeptItems.Add(new Guid(kept.AsSpan(i, 16), bigEndian: true));
                break;
            }
            case RosterTypes.Rotate:
            {
                RequireActiveSigner(st, e, signed, se.Sig);
                if (e.Epoch != st.Epoch + 1) throw new RosterException("ROTATE_EPOCH");
                st.Epoch = e.Epoch;
                break;
            }
            case RosterTypes.RecoveryRotate:
            {
                RequireActiveSigner(st, e, signed, se.Sig);
                if (e.RkSignPub is null || e.RkEncPub is null) throw new RosterException("RECOVERY_ROTATE_BAD");
                CheckKey(e.RkSignPub); CheckKey(e.RkEncPub);
                st.RkSignPub = e.RkSignPub;
                st.RkEncPub = e.RkEncPub;
                break;
            }
            case RosterTypes.Genesis: throw new RosterException("GENESIS_REPEATED");
            default: throw new RosterException("ENTRY_TYPE");
        }
        Advance(st, e.Seq, se.Hash);
    }

    private static void Advance(RosterState st, long seq, string hash)
    {
        st.HeadSeq = seq;
        st.HeadHash = hash;
        st.Hashes.Add(hash);
    }

    private static void RequireActiveSigner(RosterState st, RosterEntry e, byte[] signed, byte[] sig)
    {
        if (!st.Devices.TryGetValue(e.Signer, out var signer) || !signer.IsActive) throw new RosterException("SIGNER_NOT_TRUSTED");
        if (!P256.Verify(signer.Dik, signed, sig)) throw new RosterException("SIGNATURE_BAD");
    }

    private static RosterDevice NewDevice(RosterEntry e, long seq, string addedBy, bool viaRecovery) => new()
    {
        Id = e.DeviceId!, Dik = e.Dik!, Dek = e.Dek!, NameSealed = e.NameSealed, NameEpoch = e.Epoch,
        Platform = Protocol.CleanLabel(e.Platform, 32), AddedSeq = seq, AddedBy = addedBy, AddedAtMs = e.CreatedAtMs, ViaRecoveryKey = viaRecovery,
    };

    private static void CheckKeys(byte[] dik, byte[] dek) { CheckKey(dik); CheckKey(dek); }

    private static void CheckKey(byte[] k)
    {
        try { using var e = P256.ImportEcdh(k); }
        catch (AccountSyncCryptoException) { throw new RosterException("KEY_BAD"); }
    }
}

// MARK: join requests, safety code, QR

public sealed class JoinRequest
{
    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("account")] public string AccountId { get; set; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("dik")] public byte[] Dik { get; set; } = [];
    [JsonPropertyName("dek")] public byte[] Dek { get; set; } = [];
    [JsonPropertyName("nonce")] public byte[] Nonce { get; set; } = [];
    [JsonPropertyName("createdAt")] public long CreatedAtMs { get; set; }
}

public sealed record SignedJoinRequest(byte[] Body, byte[] Sig)
{
    internal static readonly byte[] SigLabel = "ClipFox join request v1\n"u8.ToArray();
    public const int MaxBodyBytes = 8 * 1024;

    public static SignedJoinRequest Create(JoinRequest r, Func<byte[], byte[]> sign)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(r, Protocol.Json);
        return new SignedJoinRequest(body, sign([.. SigLabel, .. body]));
    }

    /// Parses and checks the self-signature (by the DIK inside). Throws RosterException.
    public JoinRequest Verify()
    {
        if (Body is null || Body.Length == 0 || Body.Length > MaxBodyBytes || Sig is null) throw new RosterException("JOIN_SIZE");
        JoinRequest r;
        try { r = JsonSerializer.Deserialize<JoinRequest>(Body, Protocol.Json) ?? throw new RosterException("JOIN_BAD"); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException)
        { throw new RosterException("JOIN_BAD"); }
        if (r.V != 1 || r.Nonce.Length != 32 || !Guid.TryParseExact(r.DeviceId, "D", out _)) throw new RosterException("JOIN_BAD");
        try { using var a = P256.ImportEcdh(r.Dik); using var b = P256.ImportEcdh(r.Dek); }
        catch (AccountSyncCryptoException) { throw new RosterException("KEY_BAD"); }
        if (!P256.Verify(r.Dik, [.. SigLabel, .. Body], Sig)) throw new RosterException("JOIN_SIGNATURE_BAD");
        return r;
    }

    public byte[] Hash => SHA256.HashData(Body);
}

public static class SafetyCode
{
    /// 6 groups of 4 digits = trunc(SHA-256("ClipFox join v1" || joinRequest || approverRosterHead)).
    public static string Compute(SignedJoinRequest request, string rosterHeadHash)
    {
        var h = SHA256.HashData([.. "ClipFox join v1"u8, .. request.Body, .. request.Sig, .. Encoding.ASCII.GetBytes(rosterHeadHash)]);
        var groups = new string[6];
        for (var i = 0; i < 6; i++)
        {
            var v = (uint)(h[i * 4] << 24 | h[i * 4 + 1] << 16 | h[i * 4 + 2] << 8 | h[i * 4 + 3]);
            groups[i] = (v % 10_000).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
        }
        return string.Join(' ', groups);
    }

    public static bool Matches(string expected, string? entered)
    {
        if (entered is null) return false;
        var a = new string(expected.Where(char.IsDigit).ToArray());
        var b = new string(entered.Where(char.IsDigit).ToArray());
        return a.Length == 24 && b.Length == 24 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
    }

    /// Key fingerprint shown as "This device" (6×4 digits of SHA-256 over DIK || DEK).
    public static string Fingerprint(byte[] dik, byte[] dek)
    {
        var h = SHA256.HashData([.. "ClipFox device v1"u8, .. dik, .. dek]);
        return string.Join(' ', Enumerable.Range(0, 6).Select(i =>
            ((uint)(h[i * 4] << 24 | h[i * 4 + 1] << 16 | h[i * 4 + 2] << 8 | h[i * 4 + 3]) % 10_000).ToString("D4", System.Globalization.CultureInfo.InvariantCulture)));
    }
}

/// QR approval payload: SHA-256(joinRequest body) || oneTimeSecret[32] (64 bytes, base64url in the QR code).
public static class QrPayload
{
    public const int Length = 64;

    public static byte[] Create(SignedJoinRequest request, byte[] oneTimeSecret)
    {
        if (oneTimeSecret.Length != 32) throw new ArgumentException("The one-time secret is 32 bytes.", nameof(oneTimeSecret));
        return [.. request.Hash, .. oneTimeSecret];
    }

    public static bool Matches(byte[]? payload, SignedJoinRequest request) =>
        payload is { Length: Length } && CryptographicOperations.FixedTimeEquals(payload.AsSpan(0, 32), request.Hash);

    /// Acknowledgement the approver puts in the SRK wrap so the new device knows its own QR code was scanned.
    public static byte[] Ack(byte[] payload) => HMACSHA256.HashData(payload.AsSpan(32, 32), [.. "ClipFox join ack v1"u8, .. payload.AsSpan(0, 32)]);
}

// MARK: key wraps

public sealed class KeyWrapBody
{
    public const string ToRecovery = "recovery";
    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("account")] public string AccountId { get; set; } = "";
    [JsonPropertyName("to")] public string ToDeviceId { get; set; } = "";
    [JsonPropertyName("from")] public string FromDeviceId { get; set; } = "";
    [JsonPropertyName("epoch")] public uint Epoch { get; set; }
    [JsonPropertyName("enc")] public byte[] Enc { get; set; } = [];
    [JsonPropertyName("ct")] public byte[] Ct { get; set; } = [];
    [JsonPropertyName("qrAck")] public byte[]? QrAck { get; set; }
    [JsonPropertyName("createdAt")] public long CreatedAtMs { get; set; }
}

/// SRK_e HPKE-wrapped to one device's DEK (or to the recovery encryption key), signed by the wrapping device's DIK.
/// The signature matters: anyone (including the relay) can HPKE-encrypt to a public key, so an unsigned wrap could plant a
/// relay-chosen SRK.
public sealed record KeyWrap(byte[] Body, byte[] Sig)
{
    internal static readonly byte[] SigLabel = "ClipFox key wrap v1\n"u8.ToArray();
    public const int MaxBodyBytes = 4 * 1024;

    public static byte[] Info(string accountId, string to, uint epoch) =>
        Encoding.UTF8.GetBytes($"ClipFox sync v1 srk-wrap|{accountId}|{to}|{epoch.ToString(System.Globalization.CultureInfo.InvariantCulture)}");

    public static KeyWrap Create(string accountId, string from, string to, uint epoch, byte[] srk, byte[] recipientPub, Func<byte[], byte[]> sign,
        DateTimeOffset now, byte[]? qrAck = null)
    {
        var (enc, ct) = Hpke.ClipFox.Seal(recipientPub, Info(accountId, to, epoch), [], srk);
        var body = JsonSerializer.SerializeToUtf8Bytes(new KeyWrapBody
        {
            AccountId = accountId, ToDeviceId = to, FromDeviceId = from, Epoch = epoch, Enc = enc, Ct = ct, QrAck = qrAck,
            CreatedAtMs = now.ToUnixTimeMilliseconds(),
        }, Protocol.Json);
        return new KeyWrap(body, sign([.. SigLabel, .. body]));
    }

    public KeyWrapBody Parse()
    {
        if (Body is null || Body.Length == 0 || Body.Length > MaxBodyBytes || Sig is null) throw new RosterException("WRAP_SIZE");
        try { return JsonSerializer.Deserialize<KeyWrapBody>(Body, Protocol.Json) ?? throw new RosterException("WRAP_BAD"); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException)
        { throw new RosterException("WRAP_BAD"); }
    }

    public bool VerifyFrom(byte[] signerDik) => P256.Verify(signerDik, [.. SigLabel, .. Body], Sig);
}

// MARK: recovery record

/// Contents of the recovery box (AES-256-GCM under HKDF(RK, "recovery-kek")): the recovery signing and encryption private keys.
public sealed class RecoveryBoxContents
{
    [JsonPropertyName("sign")] public byte[] SignPkcs8 { get; set; } = [];
    [JsonPropertyName("enc")] public byte[] EncPkcs8 { get; set; } = [];
}

/// What the relay stores for recovery: the RK-sealed box plus SRK wraps to the recovery encryption key. Devices can add a wrap
/// for each new epoch without knowing RK (deviation from the single AES-GCM envelope sketched in design §5.2: that envelope
/// could not be updated on rotation by a device that does not hold RK).
public sealed class RecoveryRecord
{
    public byte[] Box = [];
    public List<KeyWrap> Wraps = [];
    public RecoveryRecord Clone() => new() { Box = (byte[])Box.Clone(), Wraps = [.. Wraps] };

    public static byte[] BoxAad(string accountId) => Encoding.UTF8.GetBytes("ClipFox recovery box v1|" + accountId);

    public static byte[] SealBox(byte[] rk, string accountId, ECDsa sign, ECDiffieHellman enc) =>
        Aead.SealWithNonce(RecoveryKey.Kek(rk), JsonSerializer.SerializeToUtf8Bytes(new RecoveryBoxContents
        {
            SignPkcs8 = sign.ExportPkcs8PrivateKey(), EncPkcs8 = enc.ExportPkcs8PrivateKey(),
        }, Protocol.Json), BoxAad(accountId));

    public static (ECDsa Sign, ECDiffieHellman Enc) OpenBox(byte[] rk, string accountId, byte[] box)
    {
        var json = Aead.OpenWithNonce(RecoveryKey.Kek(rk), box, BoxAad(accountId), "RECOVERY_KEY_WRONG");
        RecoveryBoxContents c;
        try { c = JsonSerializer.Deserialize<RecoveryBoxContents>(json, Protocol.Json) ?? throw new AccountSyncCryptoException("RECOVERY_BAD"); }
        catch (JsonException) { throw new AccountSyncCryptoException("RECOVERY_BAD"); }
        var s = ECDsa.Create();
        var e = ECDiffieHellman.Create();
        try
        {
            s.ImportPkcs8PrivateKey(c.SignPkcs8, out _);
            e.ImportPkcs8PrivateKey(c.EncPkcs8, out _);
            return (s, e);
        }
        catch (CryptographicException) { s.Dispose(); e.Dispose(); throw new AccountSyncCryptoException("RECOVERY_BAD"); }
    }
}

public static class Protocol
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        MaxDepth = 8,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string CleanLabel(string? s, int max) => SyncUtil.CleanText(s ?? "", max, keepNewlines: false);
}
