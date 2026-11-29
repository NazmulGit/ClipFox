// Vault crypto primitives for locked clips / sticky notes. Port of Vault.swift (CryptoKit → System.Security.Cryptography).
//
//  - Data key: random 256-bit AES key. Every locked blob is AES-256-GCM sealed under it, stored as the CryptoKit
//    "combined" representation: 12-byte nonce ‖ ciphertext ‖ 16-byte tag, with AAD that binds the blob to its row.
//  - Password method: the data key is wrapped (AES-GCM, AAD "ClipFox vault wrap v1") under a KEK derived from the
//    user's password with PBKDF2-HMAC-SHA256 (600 000 iterations by default; clamped to 100 000…2 000 000). Keys wrapped
//    with the labels used before the rename (LegacyNames) still open, and come back re-wrapped with the current labels.
//  - Nothing here logs, prints or persists secrets.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core;

public sealed class VaultException : Exception
{
    public enum Reason { InvalidCiphertext, WrongPassword, WeakPassword, InvalidKey, UnsupportedVersion }
    public Reason Kind { get; }
    public VaultException(Reason kind, string? message = null) : base(message ?? kind switch
    {
        Reason.InvalidCiphertext => "The locked data is damaged or was encrypted with a different key.",
        Reason.WrongPassword => "The password is incorrect.",
        Reason.InvalidKey => "The vault key is invalid.",
        Reason.UnsupportedVersion => "The vault was created by a newer version of ClipFox.",
        _ => "The password is too weak.",
    }) { Kind = kind; }
}

public static class VaultCrypto
{
    public const int KeyByteCount = 32;
    public const int SaltByteCount = 16;
    public const int NonceByteCount = 12;
    public const int TagByteCount = 16;
    public const int DefaultIterations = 600_000;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 2_000_000;
    public const int MinPasswordLength = 8;
    /// AES-GCM combined-representation overhead (nonce + tag).
    public const int SealOverhead = NonceByteCount + TagByteCount;
    public static readonly byte[] WrapAad = Encoding.UTF8.GetBytes("ClipFox vault wrap v1");
    internal static readonly byte[] VerifierLabel = Encoding.UTF8.GetBytes("ClipFox vault verifier v1");
    /// Labels of keys wrapped before the rename: accepted by UnlockWithPassword only to upgrade such keys.
    internal static readonly byte[] LegacyWrapAad = Encoding.UTF8.GetBytes(LegacyNames.VaultWrapAad);
    internal static readonly byte[] LegacyVerifierLabel = Encoding.UTF8.GetBytes(LegacyNames.VaultVerifierLabel);

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeyByteCount);

    public static byte[] RandomBytes(int count) => RandomNumberGenerator.GetBytes(count);

    /// Seals `data` (AES-256-GCM, random nonce) and returns nonce ‖ ciphertext ‖ tag.
    public static byte[] Seal(byte[] data, byte[] key, byte[] aad)
    {
        if (key is not { Length: KeyByteCount }) throw new VaultException(VaultException.Reason.InvalidKey);
        var output = new byte[NonceByteCount + data.Length + TagByteCount];
        var nonce = output.AsSpan(0, NonceByteCount);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, TagByteCount);
        gcm.Encrypt(nonce, data, output.AsSpan(NonceByteCount, data.Length), output.AsSpan(NonceByteCount + data.Length), aad);
        return output;
    }

    /// Opens a combined AES-GCM blob. Throws VaultException(InvalidCiphertext) on tampering, wrong key or wrong AAD.
    public static byte[] Open(byte[] sealedData, byte[] key, byte[] aad)
    {
        if (key is not { Length: KeyByteCount }) throw new VaultException(VaultException.Reason.InvalidKey);
        if (sealedData is null || sealedData.Length < SealOverhead) throw new VaultException(VaultException.Reason.InvalidCiphertext);
        var len = sealedData.Length - SealOverhead;
        var plain = new byte[len];
        try
        {
            using var gcm = new AesGcm(key, TagByteCount);
            gcm.Decrypt(sealedData.AsSpan(0, NonceByteCount), sealedData.AsSpan(NonceByteCount, len),
                sealedData.AsSpan(NonceByteCount + len, TagByteCount), plain, aad);
            return plain;
        }
        catch (CryptographicException)
        {
            throw new VaultException(VaultException.Reason.InvalidCiphertext);
        }
    }

    public static bool TryOpen(byte[] sealedData, byte[] key, byte[] aad, out byte[] plain)
    {
        try { plain = Open(sealedData, key, aad); return true; }
        catch (VaultException) { plain = []; return false; }
    }

    public static int ClampIterations(int n) => ClampIterations(n, MinIterations);
    internal static int ClampIterations(int n, int minimum) => Math.Min(Math.Max(n, minimum), MaxIterations);

    /// PBKDF2-HMAC-SHA256 → 256-bit key. The password is NFC-normalised (same visible password → same key) and the
    /// iteration count is clamped into 100 000…2 000 000.
    public static byte[] Pbkdf2(string password, byte[] salt, int iterations = DefaultIterations) =>
        Pbkdf2(password, salt, iterations, MinIterations);

    internal static byte[] Pbkdf2(string password, byte[] salt, int iterations, int minimumIterations)
    {
        var rounds = ClampIterations(iterations, minimumIterations);
        var pw = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        try { return Rfc2898DeriveBytes.Pbkdf2(pw, salt, rounds, HashAlgorithmName.SHA256, KeyByteCount); }
        finally { CryptographicOperations.ZeroMemory(pw); }
    }

    /// Wraps (AES-GCM, AAD WrapAad) a data key under a key-encryption key.
    public static byte[] Wrap(byte[] dataKey, byte[] kek) => Seal(dataKey, kek, WrapAad);

    public static byte[] Unwrap(byte[] wrapped, byte[] kek)
    {
        var raw = Open(wrapped, kek, WrapAad);
        if (raw.Length != KeyByteCount) throw new VaultException(VaultException.Reason.InvalidKey);
        return raw;
    }

    /// HMAC-SHA256(KEK, label): lets unlock reject a wrong password before attempting AES-GCM.
    public static byte[] PasswordVerifier(byte[] kek) => HMACSHA256.HashData(kek, VerifierLabel);
    internal static byte[] PasswordVerifier(byte[] kek, byte[] label) => HMACSHA256.HashData(kek, label);

    public static bool ConstantTimeEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        CryptographicOperations.FixedTimeEquals(a, b);

    /// nil when acceptable, otherwise a user-facing reason.
    public static string? PasswordProblem(string password)
    {
        if (new System.Globalization.StringInfo(password).LengthInTextElements < MinPasswordLength)
            return $"The password must have at least {MinPasswordLength} characters.";
        if (string.IsNullOrWhiteSpace(password)) return "The password can't be only spaces.";
        return null;
    }

    /// Everything stored for the password method. Contains no plaintext key and no password.
    public sealed class WrappedKey
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("salt")] public byte[] Salt { get; set; } = [];
        [JsonPropertyName("iterations")] public int Iterations { get; set; }
        [JsonPropertyName("wrapped")] public byte[] Wrapped { get; set; } = [];
        [JsonPropertyName("verifier")] public byte[] Verifier { get; set; } = [];

        public byte[] Encoded() => JsonSerializer.SerializeToUtf8Bytes(this);
        public static WrappedKey Decode(byte[] data) =>
            JsonSerializer.Deserialize<WrappedKey>(data) ?? throw new VaultException(VaultException.Reason.InvalidKey);
    }

    public static WrappedKey WrapWithPassword(byte[] dataKey, string password, int iterations = DefaultIterations) =>
        WrapWithPassword(dataKey, password, iterations, MinIterations);

    internal static WrappedKey WrapWithPassword(byte[] dataKey, string password, int iterations, int minimumIterations)
    {
        if (PasswordProblem(password) is { } problem) throw new VaultException(VaultException.Reason.WeakPassword, problem);
        var salt = RandomBytes(SaltByteCount);
        var rounds = ClampIterations(iterations, minimumIterations);
        var kek = Pbkdf2(password, salt, rounds, minimumIterations);
        try
        {
            return new WrappedKey { Salt = salt, Iterations = rounds, Wrapped = Wrap(dataKey, kek), Verifier = PasswordVerifier(kek) };
        }
        finally { CryptographicOperations.ZeroMemory(kek); }
    }

    public static byte[] UnwrapWithPassword(WrappedKey w, string password) => UnwrapWithPassword(w, password, MinIterations);

    internal static byte[] UnwrapWithPassword(WrappedKey w, string password, int minimumIterations) =>
        UnlockWithPassword(w, password, minimumIterations).Key;

    /// Result of UnlockWithPassword: the data key, plus, when `w` was wrapped with the labels used before the rename,
    /// the same key re-wrapped with the current labels (same salt and iterations, fresh nonce) to store right away.
    public sealed record Unlocked(byte[] Key, WrappedKey? Upgraded);

    public static Unlocked UnlockWithPassword(WrappedKey w, string password) => UnlockWithPassword(w, password, MinIterations);

    /// Current labels first; if the verifier does not match, the previous labels with the same KEK (no second PBKDF2).
    internal static Unlocked UnlockWithPassword(WrappedKey w, string password, int minimumIterations)
    {
        if (w.Version != 1) throw new VaultException(VaultException.Reason.UnsupportedVersion);
        var kek = Pbkdf2(password, w.Salt, w.Iterations, minimumIterations);
        try
        {
            if (ConstantTimeEquals(PasswordVerifier(kek), w.Verifier)) return new Unlocked(OpenWrapped(w, kek, WrapAad), null);
            if (!ConstantTimeEquals(PasswordVerifier(kek, LegacyVerifierLabel), w.Verifier)) throw new VaultException(VaultException.Reason.WrongPassword);
            var key = OpenWrapped(w, kek, LegacyWrapAad);
            var upgraded = new WrappedKey { Version = w.Version, Salt = w.Salt, Iterations = w.Iterations, Wrapped = Wrap(key, kek), Verifier = PasswordVerifier(kek) };
            return new Unlocked(key, upgraded);
        }
        finally { CryptographicOperations.ZeroMemory(kek); }
    }

    private static byte[] OpenWrapped(WrappedKey w, byte[] kek, byte[] aad)
    {
        byte[] raw;
        try { raw = Open(w.Wrapped, kek, aad); }
        catch (VaultException e) when (e.Kind == VaultException.Reason.InvalidCiphertext) { throw new VaultException(VaultException.Reason.WrongPassword); }
        if (raw.Length != KeyByteCount) throw new VaultException(VaultException.Reason.InvalidKey);
        return raw;
    }

    // AAD helpers (used by ClipStore) — identical strings to the macOS app.
    internal static byte[] DataAad(long clipId, string type) => Encoding.UTF8.GetBytes("clip|" + clipId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + type);
    internal static byte[] TextAad(long clipId) => Encoding.UTF8.GetBytes("text|" + clipId.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
