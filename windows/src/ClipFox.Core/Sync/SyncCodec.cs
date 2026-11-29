// .dmsync container codec, byte-compatible with the macOS SyncCodec:
//
//   "DMSYNC1" | version u8 (=1) | PBKDF2 iterations u32 BE | salt[16] | nonce[12] | AES-256-GCM ciphertext | tag[16]
//
// The 40-byte header is the GCM AAD. Plaintext = raw DEFLATE (RFC 1951, no zlib header — what Apple's
// COMPRESSION_ZLIB produces) of the UTF-8 JSON SyncSnapshot. Key = PBKDF2-HMAC-SHA256(NFC passphrase, salt, iterations).
// The read side accepts 100 000…2 000 000 iterations only and checks this before any key derivation.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ClipFox.Core;

public static class SyncCodec
{
    public readonly record struct Header(int Version, int Iterations, byte[] Salt, byte[] Nonce);

    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// Parses and range-checks the header. Rejects before any key derivation.
    public static Header ParseHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < SyncLimits.HeaderLength + SyncLimits.TagLength) throw new SyncException(SyncException.Reason.NotASnapshot);
        if (!data[..7].SequenceEqual(SyncLimits.Magic)) throw new SyncException(SyncException.Reason.NotASnapshot);
        int version = data[7];
        if (version != SyncLimits.Version) throw new SyncException(SyncException.Reason.UnsupportedVersion, version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var iters = BinaryPrimitives.ReadUInt32BigEndian(data[8..12]);
        if (iters < SyncLimits.MinIterations || iters > SyncLimits.MaxIterations) throw new SyncException(SyncException.Reason.BadIterations);
        if (data.Length - SyncLimits.HeaderLength > SyncLimits.MaxCiphertextBytes + SyncLimits.TagLength) throw new SyncException(SyncException.Reason.TooLarge);
        return new Header(version, (int)iters, data[12..28].ToArray(), data[28..40].ToArray());
    }

    /// Encrypts a snapshot. `salt` may be reused by one device across pushes (fresh random nonce every time).
    public static byte[] Seal(SyncSnapshot snapshot, string passphrase, int iterations = SyncLimits.DefaultIterations, byte[]? salt = null)
    {
        if (passphrase is null || SyncUtil.CharacterCount(passphrase) < SyncLimits.MinPassphraseLength) throw new SyncException(SyncException.Reason.PassphraseTooShort);
        if (iterations < SyncLimits.MinIterations || iterations > SyncLimits.MaxIterations) throw new SyncException(SyncException.Reason.BadIterations);
        byte[] json;
        try { json = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json); }
        catch (Exception e) when (e is JsonException or NotSupportedException) { throw new SyncException(SyncException.Reason.Io, "Could not encode the snapshot."); }
        var compressed = Deflate(json);
        if (compressed.Length > SyncLimits.MaxCiphertextBytes) throw new SyncException(SyncException.Reason.TooLarge);
        var s = salt is { Length: 16 } ? salt : SyncUtil.Random(16);
        var nonce = SyncUtil.Random(12);
        var output = new byte[SyncLimits.HeaderLength + compressed.Length + SyncLimits.TagLength];
        SyncLimits.Magic.CopyTo(output, 0);
        output[7] = SyncLimits.Version;
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(8, 4), (uint)iterations);
        s.CopyTo(output, 12);
        nonce.CopyTo(output, 28);
        var key = SyncKdf.Key(passphrase, s, iterations);
        using var gcm = new AesGcm(key, SyncLimits.TagLength);
        gcm.Encrypt(nonce, compressed, output.AsSpan(SyncLimits.HeaderLength, compressed.Length),
            output.AsSpan(SyncLimits.HeaderLength + compressed.Length, SyncLimits.TagLength), output.AsSpan(0, SyncLimits.HeaderLength));
        return output;
    }

    /// Decrypts, decompresses (capped) and validates a .dmsync file. Never crashes on hostile input: every failure is
    /// a SyncException.
    public static SyncSnapshot Open(byte[] data, string passphrase, int maxDecompressedBytes = SyncLimits.MaxDecompressedBytes, DateTimeOffset? now = null)
    {
        var h = ParseHeader(data);
        if (passphrase is null || SyncUtil.CharacterCount(passphrase) < SyncLimits.MinPassphraseLength) throw new SyncException(SyncException.Reason.PassphraseTooShort);
        var key = SyncKdf.Key(passphrase, h.Salt, h.Iterations);
        var ctLen = data.Length - SyncLimits.HeaderLength - SyncLimits.TagLength;
        var plain = new byte[ctLen];
        try
        {
            using var gcm = new AesGcm(key, SyncLimits.TagLength);
            gcm.Decrypt(h.Nonce, data.AsSpan(SyncLimits.HeaderLength, ctLen), data.AsSpan(data.Length - SyncLimits.TagLength),
                plain, data.AsSpan(0, SyncLimits.HeaderLength));
        }
        catch (CryptographicException) { throw new SyncException(SyncException.Reason.WrongPassphraseOrCorrupt); }
        var json = Inflate(plain, maxDecompressedBytes);
        SyncSnapshot? snap;
        try { snap = JsonSerializer.Deserialize<SyncSnapshot>(json, Json); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or FormatException)
        { throw new SyncException(SyncException.Reason.Malformed, "unreadable contents"); }
        if (snap is null) throw new SyncException(SyncException.Reason.Malformed, "unreadable contents");
        return SyncValidator.Sanitize(snap, now ?? DateTimeOffset.UtcNow);
    }

    // MARK: raw DEFLATE

    internal static byte[] Deflate(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(input);
        return ms.ToArray();
    }

    internal static byte[] Inflate(byte[] input, int maxOutput)
    {
        try
        {
            using var src = new MemoryStream(input, writable: false);
            using var z = new DeflateStream(src, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buf = new byte[64 * 1024];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                if (output.Length + n > maxOutput) throw new SyncException(SyncException.Reason.TooLarge);
                output.Write(buf, 0, n);
            }
            return output.ToArray();
        }
        catch (InvalidDataException) { throw new SyncException(SyncException.Reason.Malformed, "bad compressed data"); }
    }
}

/// PBKDF2 key derivation, cached per (passphrase, salt, iterations) so reading the same peer file repeatedly is cheap.
internal static class SyncKdf
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, byte[]> Cache = new();

    public static string Normalise(string passphrase) => passphrase.Normalize(NormalizationForm.FormC);

    public static byte[] Key(string passphrase, byte[] salt, int iterations)
    {
        if (iterations < SyncLimits.MinIterations || iterations > SyncLimits.MaxIterations) throw new SyncException(SyncException.Reason.BadIterations);
        var pw = Encoding.UTF8.GetBytes(Normalise(passphrase));
        try
        {
            var id = SyncUtil.Hex(SHA256.HashData(pw)) + ":" + SyncUtil.Hex(salt) + ":" + iterations.ToString(System.Globalization.CultureInfo.InvariantCulture);
            lock (Lock) if (Cache.TryGetValue(id, out var k)) return k;
            var key = Rfc2898DeriveBytes.Pbkdf2(pw, salt, iterations, HashAlgorithmName.SHA256, 32);
            lock (Lock)
            {
                if (Cache.Count >= 8) Cache.Clear();
                Cache[id] = key;
            }
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(pw); }
    }

    public static void ClearCache() { lock (Lock) Cache.Clear(); }

    public static string PassKey(string passphrase) => SyncUtil.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(Normalise(passphrase))));
}

public static class SyncValidator
{
    /// Returns a copy that is safe to import: invalid clips/groups are dropped, text is cleaned and truncated, dates are
    /// clamped. Throws only for structural problems (too many items, bad device id).
    public static SyncSnapshot Sanitize(SyncSnapshot s, DateTimeOffset now, int perFormatBytes = SyncLimits.MaxFormatBytes)
    {
        var clipsIn = s.Clips ?? [];
        var groupsIn = s.Groups ?? [];
        if (clipsIn.Count > SyncLimits.MaxClips) throw new SyncException(SyncException.Reason.Malformed, "too many clips");
        if (groupsIn.Count > SyncLimits.MaxGroups) throw new SyncException(SyncException.Reason.Malformed, "too many groups");
        if (!Guid.TryParseExact(s.DeviceId ?? "", "D", out var uuid)) throw new SyncException(SyncException.Reason.Malformed, "bad device id");
        var nowSec = now.ToUnixTimeMilliseconds() / 1000.0;
        var maxDate = nowSec + 2 * 86_400;
        double ClampDate(double d, double fallback) => !double.IsFinite(d) || d < SyncLimits.EarliestDate ? fallback : Math.Min(d, maxDate);

        var output = new SyncSnapshot
        {
            DeviceId = uuid.ToString("D").ToUpperInvariant(),
            DeviceName = SyncUtil.CleanText(s.DeviceName ?? "", SyncLimits.MaxDeviceNameChars, keepNewlines: false),
            CreatedAt = ClampDate(s.CreatedAt, nowSec),
        };
        static bool ValidUid(string? u)
        {
            if (u is null || u.Length < 1 || u.Length > 64) return false;
            foreach (var c in u) if (!(c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '-' or '_' or '.')) return false;
            return true;
        }
        // groups
        var byUid = new Dictionary<string, SyncGroup>(StringComparer.Ordinal);
        foreach (var g in groupsIn)
        {
            if (g is null || !ValidUid(g.Uid) || byUid.ContainsKey(g.Uid)) continue;
            var name = SyncUtil.CleanText(g.Name ?? "", SyncLimits.MaxNameChars, keepNewlines: false);
            if (name.Length == 0) continue;
            byUid[g.Uid] = new SyncGroup(g.Uid, name, g.ParentUid);
        }
        // Cycle / depth checks use the original parent links (Swift iterates a value copy of the dictionary).
        var parents = byUid.ToDictionary(kv => kv.Key, kv => kv.Value.ParentUid, StringComparer.Ordinal);
        foreach (var (uid, parentUid) in parents)
        {
            if (parentUid is not { } p) continue;
            string? cur = p;
            var depth = 0;
            var ok = parents.ContainsKey(p);
            while (ok && cur is not null)
            {
                depth++;
                if (cur == uid || depth > SyncLimits.MaxGroupDepth) { ok = false; break; }
                cur = parents.TryGetValue(cur, out var cp) ? cp : null;
            }
            if (!ok) byUid[uid].ParentUid = null;
        }
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in groupsIn)
            if (g?.Uid is { } u && byUid.TryGetValue(u, out var v) && added.Add(u)) output.Groups.Add(v);
        // clips
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in clipsIn)
        {
            if (c is null || c.ContentHash is null || !SyncUtil.IsHash(c.ContentHash) || !seen.Add(c.ContentHash)) continue;
            var formats = new List<SyncFormat>();
            foreach (var f in (c.Formats ?? []).Take(SyncLimits.MaxFormatsPerClip))
            {
                if (f is null || !SyncUti.IsValid(f.Type) || f.Data is null || f.Data.Length == 0 ||
                    f.Data.Length > Math.Min(perFormatBytes, SyncLimits.MaxFormatBytes)) continue;
                formats.Add(f);
            }
            if (formats.Count == 0) { seen.Remove(c.ContentHash); continue; }
            var date = ClampDate(c.Date, nowSec);
            var gid = c.GroupUid;
            if (gid is not null && !byUid.ContainsKey(gid)) gid = null;
            output.Clips.Add(new SyncClip
            {
                ContentHash = c.ContentHash,
                Date = date,
                LastPasteDate = Math.Max(date, ClampDate(c.LastPasteDate, date)),
                Description = SyncUtil.CleanText(c.Description ?? "", SyncLimits.MaxTextChars),
                QuickPasteText = SyncUtil.CleanText(c.QuickPasteText ?? "", SyncLimits.MaxTextChars),
                NeverAutoDelete = c.NeverAutoDelete,
                StickyTop = c.StickyTop,
                StickyLast = c.StickyLast && !c.StickyTop,
                GroupUid = gid,
                Formats = formats,
            });
        }
        return output;
    }
}
