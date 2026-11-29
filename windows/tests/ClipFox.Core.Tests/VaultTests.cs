using System.Text;
using ClipFox.Core;
using Microsoft.Data.Sqlite;
using static ClipFox.Core.Tests.TestUtil;

namespace ClipFox.Core.Tests;

public class VaultCryptoTests
{
    [Fact]
    public void SealOpenRoundTripAndCombinedLayout()
    {
        var key = VaultCrypto.NewKey();
        Assert.Equal(32, key.Length);
        var aad = "clip|1|public.utf8-plain-text"u8.ToArray();
        var sealedData = VaultCrypto.Seal("secret"u8.ToArray(), key, aad);
        Assert.Equal(6 + VaultCrypto.SealOverhead, sealedData.Length);
        Assert.Equal("secret"u8.ToArray(), VaultCrypto.Open(sealedData, key, aad));
        Assert.NotEqual(sealedData, VaultCrypto.Seal("secret"u8.ToArray(), key, aad));   // fresh nonce
    }

    [Fact]
    public void TamperWrongKeyOrAadFail()
    {
        var key = VaultCrypto.NewKey();
        var aad = "a"u8.ToArray();
        var s = VaultCrypto.Seal("x"u8.ToArray(), key, aad);
        Assert.Throws<VaultException>(() => VaultCrypto.Open(s, VaultCrypto.NewKey(), aad));
        Assert.Throws<VaultException>(() => VaultCrypto.Open(s, key, "b"u8.ToArray()));
        var t = (byte[])s.Clone(); t[^1] ^= 1;
        Assert.Throws<VaultException>(() => VaultCrypto.Open(t, key, aad));
        Assert.Throws<VaultException>(() => VaultCrypto.Open(new byte[5], key, aad));
        Assert.Throws<VaultException>(() => VaultCrypto.Seal([], new byte[16], aad));
    }

    [Fact]
    public void Pbkdf2MatchesKnownVectorAndNormalises()
    {
        // RFC 7914 §11 PBKDF2-HMAC-SHA256("passwd", "salt", 1) — checked through the unclamped internal overload.
        var k = VaultCrypto.Pbkdf2("passwd", "salt"u8.ToArray(), 1, minimumIterations: 1);
        Assert.Equal("55ac046e56e3089fec1691c22544b605f94185216dde0465e68b9d57c20dacbc", Convert.ToHexStringLower(k));
        var salt = VaultCrypto.RandomBytes(16);
        // NFC: "é" precomposed vs. e + combining acute derive the same key
        Assert.Equal(VaultCrypto.Pbkdf2("café-password", salt, 100_000), VaultCrypto.Pbkdf2("café-password", salt, 100_000));
    }

    [Fact]
    public void IterationsAreClamped()
    {
        Assert.Equal(100_000, VaultCrypto.ClampIterations(1));
        Assert.Equal(2_000_000, VaultCrypto.ClampIterations(int.MaxValue));
        Assert.Equal(600_000, VaultCrypto.ClampIterations(600_000));
        var salt = new byte[16];
        Assert.Equal(VaultCrypto.Pbkdf2("p", salt, 100_000), VaultCrypto.Pbkdf2("p", salt, 5));   // clamped up to 100k
    }

    [Fact]
    public void WrapUnwrapAndPasswordWrapping()
    {
        var dk = VaultCrypto.NewKey();
        var kek = VaultCrypto.NewKey();
        Assert.Equal(dk, VaultCrypto.Unwrap(VaultCrypto.Wrap(dk, kek), kek));
        Assert.Throws<VaultException>(() => VaultCrypto.Unwrap(VaultCrypto.Wrap(dk, kek), VaultCrypto.NewKey()));

        var w = VaultCrypto.WrapWithPassword(dk, "correct horse", 1000, minimumIterations: 1000);
        Assert.Equal(16, w.Salt.Length);
        var round = VaultCrypto.WrappedKey.Decode(w.Encoded());
        Assert.Equal(dk, VaultCrypto.UnwrapWithPassword(round, "correct horse", minimumIterations: 1000));
        var e = Assert.Throws<VaultException>(() => VaultCrypto.UnwrapWithPassword(round, "wrong horse!", minimumIterations: 1000));
        Assert.Equal(VaultException.Reason.WrongPassword, e.Kind);
        Assert.Equal(VaultException.Reason.WeakPassword, Assert.Throws<VaultException>(() => VaultCrypto.WrapWithPassword(dk, "short")).Kind);
        Assert.True(VaultCrypto.ConstantTimeEquals([1, 2, 3], [1, 2, 3]));
        Assert.False(VaultCrypto.ConstantTimeEquals([1, 2, 3], [1, 2, 4]));
        Assert.False(VaultCrypto.ConstantTimeEquals([1, 2], [1, 2, 3]));
    }

    [Fact]
    public void KeyWrappedBeforeTheRenameOpensAndIsUpgraded()
    {
        Assert.Equal("ClipFox vault wrap v1", Encoding.UTF8.GetString(VaultCrypto.WrapAad));
        var dk = VaultCrypto.NewKey();
        var salt = VaultCrypto.RandomBytes(VaultCrypto.SaltByteCount);
        var kek = VaultCrypto.Pbkdf2("correct horse", salt, 1000, minimumIterations: 1000);
        var legacy = new VaultCrypto.WrappedKey
        {
            Salt = salt, Iterations = 1000,
            Wrapped = VaultCrypto.Seal(dk, kek, VaultCrypto.LegacyWrapAad),
            Verifier = VaultCrypto.PasswordVerifier(kek, VaultCrypto.LegacyVerifierLabel),
        };
        var opened = VaultCrypto.UnlockWithPassword(legacy, "correct horse", minimumIterations: 1000);
        Assert.Equal(dk, opened.Key);
        Assert.NotNull(opened.Upgraded);
        Assert.Equal(salt, opened.Upgraded!.Salt);
        Assert.Equal(VaultCrypto.PasswordVerifier(kek), opened.Upgraded.Verifier);
        var again = VaultCrypto.UnlockWithPassword(VaultCrypto.WrappedKey.Decode(opened.Upgraded.Encoded()), "correct horse", minimumIterations: 1000);
        Assert.Equal(dk, again.Key);
        Assert.Null(again.Upgraded);
        Assert.Equal(VaultException.Reason.WrongPassword,
            Assert.Throws<VaultException>(() => VaultCrypto.UnlockWithPassword(legacy, "wrong horse!", minimumIterations: 1000)).Kind);
    }
}

public class VaultStoreTests
{
    private static (ClipStore Store, byte[] Key) NewStore()
    {
        var s = ClipStore.InMemory();
        var key = VaultCrypto.NewKey();
        s.VaultKey = key;
        return (s, key);
    }

    [Fact]
    public void LockHidesAndEncryptsAndRemoveLockRestores()
    {
        var (s, key) = NewStore();
        using var _ = s;
        var id = s.AddClip([Text("top secret"), new ClipFormat(ClipTypes.Png, [9, 9, 9])], "top secret", "").Id;
        var c = s.Clip(id)!; c.QuickPasteText = "qp"; s.Update(c);
        var crcBefore = s.Clip(id)!.Crc;
        Assert.Equal(1, s.Lock([id]));
        Assert.Equal(ClipStore.LockedPlaceholder, s.RawText(id));
        Assert.Equal("top secret", s.Clip(id)!.Text);       // unlocked session reads transparently
        Assert.Equal("qp", s.Clip(id)!.QuickPasteText);
        Assert.Equal("top secret"u8.ToArray(), s.Data(id, ClipTypes.PlainText));
        Assert.Equal(2, s.FormatTypes(id).Count);
        Assert.Equal(10, s.FormatTypes(id).First(f => f.Type == ClipTypes.PlainText).Size);

        s.VaultKey = null;
        var locked = s.Clip(id)!;
        Assert.True(locked.IsLocked);
        Assert.Equal(ClipStore.LockedPlaceholder, locked.Text);
        Assert.Equal("", locked.QuickPasteText);
        Assert.Empty(s.Formats(id));
        Assert.Empty(s.FormatTypes(id));
        Assert.Null(s.Data(id, ClipTypes.PlainText));
        Assert.Null(s.UnlockedFormats(id));
        Assert.Equal(1, s.LockedCount());
        Assert.Equal([id], s.LockedIds());
        Assert.Throws<ClipStoreException>(() => s.Lock([id]));
        Assert.Throws<ClipStoreException>(() => s.RemoveLock([id]));
        Assert.Throws<ClipStoreException>(() => s.ReplaceFormats(id, [Text("x")], null));
        // search never sees locked content
        Assert.Empty(s.Clips(new ClipFilter { Search = new SearchQuery("secret") { SearchFullText = true } }));

        s.VaultKey = key;
        Assert.Equal(1, s.RemoveLock([id]));
        var back = s.Clip(id)!;
        Assert.False(back.IsLocked);
        Assert.Equal("top secret", back.Text);
        Assert.Equal("qp", back.QuickPasteText);
        Assert.Equal(crcBefore, back.Crc);
        Assert.Equal("top secret", s.RawText(id));
    }

    [Fact]
    public void LockUsesSameAadAndPlaceholderAsMac()
    {
        var (s, key) = NewStore();
        using var _ = s;
        var id = Add(s, "abc");
        s.Lock([id]);
        s.VaultKey = null;
        // A raw blob decrypts with AAD "clip|<id>|<type>" and the lockedText with "text|<id>" (JSON description/quickPasteText).
        var blob = RawBlob(s, $"SELECT ooData FROM Data WHERE lParentID = {id}");
        Assert.Equal("abc"u8.ToArray(), VaultCrypto.Open(blob, key, Encoding.UTF8.GetBytes($"clip|{id}|public.utf8-plain-text")));
        var text = RawBlob(s, $"SELECT lockedText FROM Main WHERE lID = {id}");
        var json = Encoding.UTF8.GetString(VaultCrypto.Open(text, key, Encoding.UTF8.GetBytes($"text|{id}")));
        Assert.Contains("\"description\":\"abc\"", json);
        Assert.Contains("\"quickPasteText\":\"\"", json);
    }

    private static byte[] RawBlob(ClipStore s, string sql) => s.RawBlob(sql);

    [Fact]
    public void RandomCrcOnLockDefeatsDedupe()
    {
        var (s, _) = NewStore();
        using var __ = s;
        var id = Add(s, "dup");
        s.Lock([id]);
        Assert.NotEqual(Crc32.ClipCrc([Text("dup")]), s.Clip(id)!.Crc);
        // Copying the same content again creates a new (unlocked) clip instead of bumping the locked one.
        var r = s.AddClip([Text("dup")], "dup", "");
        Assert.Equal(AddResultKind.Inserted, r.Kind);
        Assert.NotEqual(id, r.Id);
    }

    [Fact]
    public void LockedClipsSurviveEveryDeletePath()
    {
        var (s, key) = NewStore();
        using var __ = s;
        var g = s.CreateGroup("G");
        var inGroup = Add(s, "locked in group", g);
        var top = Add(s, "locked top");
        var plain = Add(s, "plain");
        s.Lock([inGroup, top]);
        s.VaultKey = null;

        Assert.Equal(1, s.Delete([top, plain]));                   // skips locked
        Assert.NotNull(s.Clip(top));
        s.Delete([g]);                                              // group goes, locked child re-parented
        Assert.Equal(-1, s.Clip(inGroup)!.ParentId);
        Assert.Equal(0, s.ApplyRetention(1, null));                 // max entries
        Assert.Equal(0, s.ApplyRetention(null, 1, DateTimeOffset.UtcNow.AddDays(30)));  // expiry
        Assert.Equal(0, s.DeleteNonUsedClips());
        Assert.Equal(0, s.DeleteAll());
        s.DeleteData([top], [ClipTypes.PlainText]);
        s.DeleteData([top], null);
        var formatId = RawLong(s, $"SELECT lID FROM Data WHERE lParentID = {top}");
        s.DeleteFormat(formatId);                                   // no-op while locked
        Assert.Empty(s.CopyClips([top], -1));
        Assert.Throws<ClipStoreException>(() => s.DeleteLocked([top]));
        Assert.Equal(2, s.LockedCount());
        Assert.Equal(1L, RawLong(s, $"SELECT COUNT(*) FROM Data WHERE lParentID = {top}"));

        s.VaultKey = key;
        Assert.Equal(1, s.DeleteLocked([top]));                     // the deliberate path
        Assert.Equal(1, s.PurgeLockedClips());                      // vault reset
        Assert.Equal(0, s.LockedCount());
    }

    private static long RawLong(ClipStore s, string sql) => s.RawScalar(sql) ?? -1;

    [Fact]
    public void UpdateNeverWritesPlaintextForLockedClip()
    {
        var (s, key) = NewStore();
        using var __ = s;
        var id = Add(s, "orig");
        s.Lock([id]);
        var c = s.Clip(id)!;
        c.Text = "changed while unlocked";
        c.DontAutoDelete = true;
        s.Update(c);
        Assert.Equal(ClipStore.LockedPlaceholder, s.RawText(id));
        Assert.Equal("changed while unlocked", s.Clip(id)!.Text);
        Assert.True(s.Clip(id)!.DontAutoDelete);
        s.VaultKey = null;
        var p = s.Clip(id)!;          // placeholder read
        p.Shortcut = 5;
        s.Update(p);                  // keeps the stored (encrypted) text
        s.VaultKey = key;
        Assert.Equal("changed while unlocked", s.Clip(id)!.Text);
        Assert.Equal(5, s.Clip(id)!.Shortcut);
        Assert.True(s.Clip(id)!.IsLocked);
    }

    [Fact]
    public void LockWithExplicitKeyKeepsSessionLocked()
    {
        using var s = ClipStore.InMemory();
        var key = VaultCrypto.NewKey();
        var id = Add(s, "x");
        Assert.Equal(1, s.Lock([id], key));
        Assert.Null(s.VaultKey);
        Assert.Equal(ClipStore.LockedPlaceholder, s.Clip(id)!.Text);
        s.VaultKey = VaultCrypto.NewKey();       // wrong key: still placeholder, removeLock fails and changes nothing
        Assert.Equal(ClipStore.LockedPlaceholder, s.Clip(id)!.Text);
        Assert.Throws<ClipStoreException>(() => s.RemoveLock([id]));
        Assert.True(s.Clip(id)!.IsLocked);
    }

    [Fact]
    public void PlaintextDoesNotLingerInDatabaseFile()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "v.db");
        try
        {
            const string marker = "PLAINTEXT-MARKER-0123456789";
            using (var s = new ClipStore(path))
            {
                s.VaultKey = VaultCrypto.NewKey();
                var id = Add(s, marker);
                s.Lock([id]);
            }
            SqliteConnection.ClearAllPools();
            var bytes = File.ReadAllBytes(path);
            if (File.Exists(path + "-wal")) bytes = [.. bytes, .. File.ReadAllBytes(path + "-wal")];
            Assert.DoesNotContain(marker, Encoding.UTF8.GetString(bytes));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
