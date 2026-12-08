// "CFIT" v1 item envelope (design SYNC_ARCHITECTURE.md §5.4). DMSYNC1 (.dmsync folder sync) is not touched.
//
//   "CFIT" | ver u8=1 | epoch u32 BE | itemId[16] | senderDeviceId[16] | createdAt u64 BE (unix ms) | sizeBucket u8 |
//   wrapNonce[12] | wrappedIK[32+16] | nonce[12] | AES-256-GCM(IK, padded plaintext, AAD = all 122 bytes above) | tag[16] |
//   sig[64] = ECDSA-P256-SHA256(DIK_sender, all bytes above), IEEE P1363
//
//   wrappedIK = AES-256-GCM(itemWrapKey_e, IK, nonce = wrapNonce, AAD = itemId || epoch u32 BE)
//   padded plaintext = u32 BE length L || raw-deflate(JSON ItemBody)[L] || zeros up to the bucket size
//   buckets: 1, 4, 16, 64, 256 KiB, 1, 4, 16 MiB (index 0…7)
//
// Ids are UUIDs in RFC 4122 (big-endian) byte order. The 4-byte length prefix is the one addition to the design text: zero
// padding after a raw DEFLATE stream is otherwise ambiguous to strip (documented in DESIGN_AS_BUILT / account-sync.md).
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core.AccountSync;

/// Plaintext body of an item (encrypted inside the envelope).
public sealed class ItemBody
{
    public const string KindClip = "clip", KindTombstone = "tombstone";

    [JsonPropertyName("kind")] public string Kind { get; set; } = KindClip;
    /// The clip, in the existing folder-sync model (SyncModel.cs), validated by SyncValidator.Sanitize on receipt.
    [JsonPropertyName("clip")] public SyncClip? Clip { get; set; }
    /// Name of the clip's group (top level only), or null.
    [JsonPropertyName("group")] public string? GroupName { get; set; }
    /// Sender's sensitive flag (detector match sent manually after confirmation); receivers keep it and never re-send.
    [JsonPropertyName("sensitive")] public bool Sensitive { get; set; }
    /// Device that first sent the item (differs from the envelope sender after "Re-encrypt history").
    [JsonPropertyName("origin")] public string? OriginDeviceId { get; set; }
    /// Optional "send to <device>" hint (the item is still readable by every trusted device).
    [JsonPropertyName("target")] public string? TargetDeviceId { get; set; }
    /// Tombstone: item ids and content hash of the deleted clip.
    [JsonPropertyName("deletedItem")] public string? DeletedItemId { get; set; }
    [JsonPropertyName("deletedHash")] public string? DeletedContentHash { get; set; }
    /// Sender's roster view when it sealed the item (fork / withholding detection, design §7 T3).
    [JsonPropertyName("rosterSeq")] public long RosterSeq { get; set; }
    [JsonPropertyName("rosterHead")] public string RosterHead { get; set; } = "";
    /// Newest epoch the sender knew (downgrade check: an item sealed under an older epoch is rejected).
    [JsonPropertyName("knownEpoch")] public uint KnownEpoch { get; set; }
}

public static class ItemEnvelope
{
    public static ReadOnlySpan<byte> Magic => "CFIT"u8;
    public const byte Version = 1;
    public const int HeaderLength = 4 + 1 + 4 + 16 + 16 + 8 + 1 + 12 + 48 + 12;   // 122
    public const int TagLength = 16, SigLength = 64;
    public const int MaxBucketIndex = 7;
    public static readonly int[] Buckets = [1 << 10, 4 << 10, 16 << 10, 64 << 10, 256 << 10, 1 << 20, 4 << 20, 16 << 20];
    public const int MaxEnvelopeBytes = HeaderLength + (16 << 20) + TagLength + SigLength;
    /// Inflate cap for one item body: one SyncClip can hold several formats (base64 in JSON), but never more than this.
    public const int MaxInflatedBytes = 24 << 20;
    private const int MaxBodyJsonDepth = 16;

    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        MaxDepth = MaxBodyJsonDepth,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed record Header(uint Epoch, Guid ItemId, Guid Sender, ulong CreatedAtMs, int Bucket)
    {
        public int Length => HeaderLength + Buckets[Bucket] + TagLength + SigLength;
    }

    public static byte[] GuidBytes(Guid g) => g.ToByteArray(bigEndian: true);
    public static Guid GuidFrom(ReadOnlySpan<byte> b) => new(b, bigEndian: true);

    public static byte[] WrapAad(Guid itemId, uint epoch)
    {
        var a = new byte[20];
        GuidBytes(itemId).CopyTo(a, 0);
        BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(16), epoch);
        return a;
    }

    /// Smallest bucket holding `length` bytes, or -1.
    public static int BucketFor(long length, int maxBucketBytes = 16 << 20)
    {
        for (var i = 0; i <= MaxBucketIndex; i++) if (Buckets[i] >= length && Buckets[i] <= maxBucketBytes) return i;
        return -1;
    }

    internal static byte[] Deflate(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(input);
        return ms.ToArray();
    }

    internal static byte[] Inflate(ReadOnlySpan<byte> input, int maxOutput)
    {
        try
        {
            using var src = new MemoryStream(input.ToArray(), writable: false);
            using var z = new DeflateStream(src, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buf = new byte[64 * 1024];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                if (output.Length + n > maxOutput) throw new AccountSyncCryptoException("INFLATE_CAP");
                output.Write(buf, 0, n);
            }
            return output.ToArray();
        }
        catch (InvalidDataException) { throw new AccountSyncCryptoException("INFLATE_BAD"); }
    }

    /// Seals and signs one item. Throws AccountSyncCryptoException("ITEM_TOO_LARGE") when it doesn't fit the cap.
    public static byte[] Seal(ItemBody body, EpochKeys keys, Guid itemId, Guid sender, DateTimeOffset createdAt,
        Func<byte[], byte[]> sign, int maxBucketBytes = 16 << 20)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        var compressed = Deflate(json);
        var bucket = BucketFor(4L + compressed.Length, maxBucketBytes);
        if (bucket < 0) throw new AccountSyncCryptoException("ITEM_TOO_LARGE");
        var padded = new byte[Buckets[bucket]];
        BinaryPrimitives.WriteUInt32BigEndian(padded, (uint)compressed.Length);
        compressed.CopyTo(padded, 4);

        var ik = RandomNumberGenerator.GetBytes(32);
        var output = new byte[HeaderLength + padded.Length + TagLength + SigLength];
        var s = output.AsSpan();
        Magic.CopyTo(s);
        s[4] = Version;
        BinaryPrimitives.WriteUInt32BigEndian(s[5..], keys.Epoch);
        GuidBytes(itemId).CopyTo(s[9..]);
        GuidBytes(sender).CopyTo(s[25..]);
        BinaryPrimitives.WriteUInt64BigEndian(s[41..], (ulong)Math.Max(0, createdAt.ToUnixTimeMilliseconds()));
        s[49] = (byte)bucket;
        var wrapNonce = RandomNumberGenerator.GetBytes(12);
        wrapNonce.CopyTo(s[50..]);
        Aead.Seal(keys.ItemWrapKey, wrapNonce, ik, WrapAad(itemId, keys.Epoch)).CopyTo(s[62..]);
        var nonce = RandomNumberGenerator.GetBytes(12);
        nonce.CopyTo(s[110..]);
        using (var g = new AesGcm(ik, TagLength))
            g.Encrypt(nonce, padded, s.Slice(HeaderLength, padded.Length), s.Slice(HeaderLength + padded.Length, TagLength), s[..HeaderLength]);
        CryptographicOperations.ZeroMemory(ik);
        var sig = sign(output[..^SigLength]);
        if (sig.Length != SigLength) throw new AccountSyncCryptoException("BAD_SIGNATURE_LENGTH");
        sig.CopyTo(s[^SigLength..]);
        return output;
    }

    /// Parses and size-checks the clear header. No key is needed; nothing is decrypted.
    public static Header ParseHeader(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < HeaderLength + Buckets[0] + TagLength + SigLength || blob.Length > MaxEnvelopeBytes) throw new AccountSyncCryptoException("ENVELOPE_SIZE");
        if (!blob[..4].SequenceEqual(Magic)) throw new AccountSyncCryptoException("ENVELOPE_MAGIC");
        if (blob[4] != Version) throw new AccountSyncCryptoException("ENVELOPE_VERSION");
        int bucket = blob[49];
        if (bucket > MaxBucketIndex) throw new AccountSyncCryptoException("ENVELOPE_BUCKET");
        var h = new Header(BinaryPrimitives.ReadUInt32BigEndian(blob[5..]), GuidFrom(blob.Slice(9, 16)), GuidFrom(blob.Slice(25, 16)),
            BinaryPrimitives.ReadUInt64BigEndian(blob[41..]), bucket);
        if (blob.Length != h.Length) throw new AccountSyncCryptoException("ENVELOPE_SIZE");
        return h;
    }

    public static bool VerifySignature(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> senderDik) =>
        blob.Length > SigLength && P256.Verify(senderDik, blob[..^SigLength], blob[^SigLength..]);

    /// Unwraps the item key and opens the body (call after ParseHeader + VerifySignature + the epoch check).
    public static ItemBody Open(ReadOnlySpan<byte> blob, EpochKeys keys, int maxInflate = MaxInflatedBytes)
    {
        var h = ParseHeader(blob);
        if (h.Epoch != keys.Epoch) throw new AccountSyncCryptoException("EPOCH_MISMATCH");
        var ik = Aead.Open(keys.ItemWrapKey, blob.Slice(50, 12), blob.Slice(62, 48), WrapAad(h.ItemId, h.Epoch), "UNWRAP_FAIL");
        var size = Buckets[h.Bucket];
        var padded = new byte[size];
        try
        {
            using var g = new AesGcm(ik, TagLength);
            g.Decrypt(blob.Slice(110, 12), blob.Slice(HeaderLength, size), blob.Slice(HeaderLength + size, TagLength), padded, blob[..HeaderLength]);
        }
        catch (CryptographicException) { throw new AccountSyncCryptoException("OPEN_FAIL"); }
        finally { CryptographicOperations.ZeroMemory(ik); }
        var len = BinaryPrimitives.ReadUInt32BigEndian(padded);
        if (len > size - 4) throw new AccountSyncCryptoException("PADDING_BAD");
        for (var i = 4 + (int)len; i < size; i++) if (padded[i] != 0) throw new AccountSyncCryptoException("PADDING_BAD");
        var json = Inflate(padded.AsSpan(4, (int)len), maxInflate);
        try { return JsonSerializer.Deserialize<ItemBody>(json, Json) ?? throw new AccountSyncCryptoException("BODY_BAD"); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException)
        { throw new AccountSyncCryptoException("BODY_BAD"); }
    }
}
