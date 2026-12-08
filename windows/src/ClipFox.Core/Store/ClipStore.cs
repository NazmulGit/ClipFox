// Clip database: schema, migrations, CRUD, dedupe, ordering, groups, stickies, retention, stats, vault.
// Port of Sources/ClipFoxCore/ClipStore.swift — same schema v2, same rules.
//
// Security invariant: every value reaches SQLite through a bound parameter. SQL text is assembled only from constant
// fragments defined in this file and in SearchQuery (fixed column names).
//
// Vault (schema v2): locked clips keep their formats AES-GCM encrypted (`Data.encrypted = 1`) and their description /
// quick-paste text in `Main.lockedText`; `Main.mText` holds only a placeholder. Without `VaultKey` they read as
// placeholders with no formats, and no delete path except `DeleteLocked` (which needs an unlocked session) or
// `PurgeLockedClips` (vault reset) removes them.
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClipFox.Core;

public sealed class ClipStore : IDisposable
{
    /// Schema version stored in PRAGMA user_version (same as macOS). The additive account-sync columns (NoCloud,
    /// SyncState, SyncItemId) do not change it; see Migrate().
    public const long SchemaVersion = 2;
    /// What a locked clip's description reads as (and what `Main.mText` holds for it).
    public const string LockedPlaceholder = "Locked note";
    /// Gap below which ordering values are renormalised before computing a midpoint.
    internal const double MinOrderGap = 1e-6;

    public string Path { get; }
    private readonly SqliteDb _db;
    private readonly object _lock = new();
    private readonly bool _isMemory;
    private byte[]? _vaultKey;
    private bool _disposed;

    /// Raised after any mutation (on the mutating thread, outside the store lock).
    public event EventHandler? Changed;

    /// The vault data key while the vault is unlocked, null while locked. With a key, locked clips read transparently
    /// decrypted; without one they read as placeholders with no formats.
    public byte[]? VaultKey
    {
        get { lock (_lock) return _vaultKey; }
        set
        {
            if (value is not null && value.Length != VaultCrypto.KeyByteCount) throw new VaultException(VaultException.Reason.InvalidKey);
            lock (_lock) _vaultKey = value is null ? null : (byte[])value.Clone();
            RaiseChanged();
        }
    }

    internal static DateTimeOffset Now() => DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToLocalTime();

    // MARK: - init

    public ClipStore(string path)
    {
        Path = path;
        _isMemory = path is "" or ":memory:";
        if (!_isMemory)
        {
            var full = System.IO.Path.GetFullPath(path);
            var dir = System.IO.Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) CreatePrivateDirectory(dir);
            if (!File.Exists(full)) CreatePrivateFile(full);
            RestrictToUser(full, isDirectory: false);
        }
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _isMemory ? ":memory:" : path,
            Mode = _isMemory ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30,
        };
        _db = new SqliteDb(csb.ToString());
        _db.RegisterRegexp(new RegexCache());
        _db.Exec("PRAGMA busy_timeout = 5000");
        _db.Exec("PRAGMA foreign_keys = ON");
        // Overwrite freed pages/cells so plaintext replaced by Lock (or deleted clips) doesn't linger in the file.
        _db.Exec("PRAGMA secure_delete = ON");
        if (!_isMemory) _db.Exec("PRAGMA journal_mode = WAL");
        Migrate();
        UpgradeLegacyNoteMarkers();
        if (!_isMemory)
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(path + suffix)) RestrictToUser(path + suffix, isDirectory: false);
    }

    public static ClipStore InMemory() => new(":memory:");

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _db.Dispose();
        }
    }

    // MARK: file permissions (user-only)

    internal static void CreatePrivateDirectory(string dir)
    {
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(dir); RestrictToUser(dir, isDirectory: true); }
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal static void CreatePrivateFile(string file)
    {
        using (new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite)) { }
        RestrictToUser(file, isDirectory: false);
    }

    /// Unix: 0600 / 0700. Windows: protected DACL granting full control to the current user only.
    internal static void RestrictToUser(string path, bool isDirectory)
    {
        try
        {
            if (OperatingSystem.IsWindows()) RestrictWindows(path, isDirectory);
            else File.SetUnixFileMode(path, isDirectory
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException or InvalidOperationException) { }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictWindows(string path, bool isDirectory)
    {
        var user = WindowsIdentity.GetCurrent().User;
        if (user is null) return;
        if (isDirectory)
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(sec);
        }
        else
        {
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(sec);
        }
    }

    // MARK: schema

    /// Gives sticky notes created before the rename (LegacyNames.NoteSourceApp) the current StickyNoteMarker.SourceApp,
    /// as the macOS app does. Idempotent: runs on every open and changes nothing once done. Returns the rows changed.
    public int UpgradeLegacyNoteMarkers()
    {
        lock (_lock) return _db.Run("UPDATE Main SET sourceApp = ? WHERE sourceApp = ?", StickyNoteMarker.SourceApp, LegacyNames.NoteSourceApp);
    }

    private void Migrate()
    {
        var version = _db.ScalarLong("PRAGMA user_version") ?? 0;
        if (version < 1)
        {
            _db.Transaction(() => _db.Exec("""
                CREATE TABLE IF NOT EXISTS Main(
                  lID INTEGER PRIMARY KEY AUTOINCREMENT,
                  lDate INTEGER NOT NULL,
                  mText TEXT NOT NULL DEFAULT '',
                  lShortCut INTEGER NOT NULL DEFAULT 0,
                  lDontAutoDelete INTEGER NOT NULL DEFAULT 0,
                  CRC INTEGER NOT NULL DEFAULT 0,
                  bIsGroup INTEGER NOT NULL DEFAULT 0,
                  lParentID INTEGER NOT NULL DEFAULT -1,
                  QuickPasteText TEXT NOT NULL DEFAULT '',
                  clipOrder REAL NOT NULL DEFAULT 0,
                  clipGroupOrder REAL NOT NULL DEFAULT 0,
                  globalShortCut INTEGER NOT NULL DEFAULT 0,
                  lastPasteDate INTEGER NOT NULL DEFAULT 0,
                  stickyClipOrder REAL NOT NULL DEFAULT -2147483647,
                  stickyClipGroupOrder REAL NOT NULL DEFAULT -2147483647,
                  MoveToGroupShortCut INTEGER NOT NULL DEFAULT 0,
                  GlobalMoveToGroupShortCut INTEGER NOT NULL DEFAULT 0,
                  sourceApp TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE IF NOT EXISTS Data(
                  lID INTEGER PRIMARY KEY AUTOINCREMENT,
                  lParentID INTEGER NOT NULL REFERENCES Main(lID) ON DELETE CASCADE,
                  strClipBoardFormat TEXT NOT NULL,
                  ooData BLOB NOT NULL
                );
                CREATE TABLE IF NOT EXISTS CopyBuffers(lID INTEGER PRIMARY KEY AUTOINCREMENT, lClipID INTEGER, lCopyBuffer INTEGER);
                CREATE INDEX IF NOT EXISTS Main_TopLevel ON Main(stickyClipOrder DESC, bIsGroup, clipOrder DESC);
                CREATE INDEX IF NOT EXISTS Main_InGroup2 ON Main(lParentID, stickyClipGroupOrder DESC, bIsGroup, clipGroupOrder DESC);
                CREATE INDEX IF NOT EXISTS Main_CRC ON Main(CRC);
                CREATE INDEX IF NOT EXISTS Main_ParentId ON Main(lParentID);
                CREATE INDEX IF NOT EXISTS Main_ClipOrder ON Main(clipOrder DESC);
                CREATE INDEX IF NOT EXISTS Data_ParentId_Format ON Data(lParentID, strClipBoardFormat);
                PRAGMA user_version = 1;
                """));
        }
        if (version < 2)
        {
            _db.Transaction(() =>
            {
                if (!HasColumn(true, "isLocked")) _db.Exec("ALTER TABLE Main ADD COLUMN isLocked INTEGER NOT NULL DEFAULT 0");
                if (!HasColumn(true, "lockedText")) _db.Exec("ALTER TABLE Main ADD COLUMN lockedText BLOB");
                if (!HasColumn(false, "encrypted")) _db.Exec("ALTER TABLE Data ADD COLUMN encrypted INTEGER NOT NULL DEFAULT 0");
                _db.Exec("PRAGMA user_version = 2");
            });
        }
        // Account sync (preview) columns: additive only, idempotent, checked on every open. PRAGMA user_version stays 2
        // on purpose: older builds (2.0.0–2.0.2) select explicit columns (MainColumns), ignore these and see the same
        // schema version, so rolling back to a 2.0.x build needs no downgrade step (docs/kb/account-sync.md, "Rollback").
        if (!HasColumn(true, "NoCloud") || !HasColumn(true, "SyncState") || !HasColumn(true, "SyncItemId"))
        {
            _db.Transaction(() =>
            {
                if (!HasColumn(true, "NoCloud")) _db.Exec("ALTER TABLE Main ADD COLUMN NoCloud INTEGER NOT NULL DEFAULT 0");
                if (!HasColumn(true, "SyncState")) _db.Exec("ALTER TABLE Main ADD COLUMN SyncState INTEGER NOT NULL DEFAULT 0");
                if (!HasColumn(true, "SyncItemId")) _db.Exec("ALTER TABLE Main ADD COLUMN SyncItemId TEXT NULL");
            });
        }
        // Future migrations: if (version < 3) { … PRAGMA user_version = 3 }.
    }

    private bool HasColumn(bool mainTable, string name)
    {
        using var r = _db.Query(mainTable ? "PRAGMA table_info(Main)" : "PRAGMA table_info(Data)");
        while (r.Read()) if (SqliteDb.Text(r, 1) == name) return true;
        return false;
    }

    private T Locked<T>(Func<T> body)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return body();
        }
    }

    private void Locked(Action body) => Locked(() => { body(); return 0; });

    /// Runs a mutation under the lock in a transaction, then raises Changed.
    private T Mutate<T>(Func<T> body)
    {
        var r = Locked(() => _db.Transaction(body));
        RaiseChanged();
        return r;
    }

    private void Mutate(Action body) => Mutate(() => { body(); return 0; });

    private void RaiseChanged()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); } catch { /* subscribers must not break the store */ }
    }

    // MARK: - SQL fragments (constants only)

    internal const string MainColumns =
        "Main.lID, Main.lDate, Main.mText, Main.lShortCut, Main.lDontAutoDelete, Main.CRC, Main.bIsGroup, " +
        "Main.lParentID, Main.QuickPasteText, Main.clipOrder, Main.clipGroupOrder, Main.globalShortCut, " +
        "Main.lastPasteDate, Main.stickyClipOrder, Main.stickyClipGroupOrder, Main.MoveToGroupShortCut, " +
        "Main.GlobalMoveToGroupShortCut, Main.sourceApp, Main.isLocked, Main.lockedText";
    internal const int MainColumnCount = 20;
    internal const string HistoryOrder = " ORDER BY Main.stickyClipOrder DESC, Main.bIsGroup ASC, Main.clipOrder DESC";
    internal const string GroupOrder = " ORDER BY Main.stickyClipGroupOrder DESC, Main.bIsGroup ASC, Main.clipGroupOrder DESC";
    /// Auto-delete protection: two binds (sentinel, sentinel).
    internal const string DeletableWhere =
        "bIsGroup = 0 AND lShortCut = 0 AND lParentID <= 0 AND lDontAutoDelete = 0 " +
        "AND stickyClipOrder = ? AND stickyClipGroupOrder = ? AND isLocked = 0";
    internal const string FullTextJoin =
        " LEFT JOIN Data ft ON ft.lID = (SELECT d.lID FROM Data d WHERE d.lParentID = Main.lID " +
        "AND d.strClipBoardFormat = ? AND d.encrypted = 0 ORDER BY d.lID LIMIT 1)";

    internal static long Seconds(DateTimeOffset d) => d.ToUnixTimeSeconds();
    internal static DateTimeOffset FromSeconds(long s)
    {
        s = Math.Clamp(s, -62135596800L, 253402300799L);
        return DateTimeOffset.FromUnixTimeSeconds(s).ToLocalTime();
    }

    private Clip ReadClip(SqliteDataReader r, int o = 0)
    {
        var c = ReadPlainClip(r, o);
        if (c.IsLocked)
        {
            c.Text = LockedPlaceholder;
            c.QuickPasteText = "";
            if (_vaultKey is { } key && OpenLockedText(SqliteDb.Blob(r, o + 19), key, c.Id) is { } t)
            {
                c.Text = t.Description;
                c.QuickPasteText = t.QuickPasteText;
            }
        }
        return c;
    }

    private static Clip ReadPlainClip(SqliteDataReader r, int o) => new()
    {
        Id = SqliteDb.Long(r, o),
        Date = FromSeconds(SqliteDb.Long(r, o + 1)),
        Text = SqliteDb.Text(r, o + 2),
        Shortcut = (int)SqliteDb.Long(r, o + 3),
        DontAutoDelete = SqliteDb.Long(r, o + 4) != 0,
        Crc = unchecked((int)SqliteDb.Long(r, o + 5)),
        IsGroup = SqliteDb.Long(r, o + 6) != 0,
        ParentId = SqliteDb.Long(r, o + 7),
        QuickPasteText = SqliteDb.Text(r, o + 8),
        ClipOrder = SqliteDb.Double(r, o + 9),
        ClipGroupOrder = SqliteDb.Double(r, o + 10),
        GlobalShortcut = SqliteDb.Long(r, o + 11) != 0,
        LastPasteDate = FromSeconds(SqliteDb.Long(r, o + 12)),
        StickyClipOrder = SqliteDb.Double(r, o + 13),
        StickyClipGroupOrder = SqliteDb.Double(r, o + 14),
        MoveToGroupShortcut = (int)SqliteDb.Long(r, o + 15),
        GlobalMoveToGroupShortcut = SqliteDb.Long(r, o + 16) != 0,
        SourceApp = SqliteDb.Text(r, o + 17),
        IsLocked = SqliteDb.Long(r, o + 18) != 0,
    };

    // MARK: vault helpers

    private sealed record LockedText(
        [property: System.Text.Json.Serialization.JsonPropertyName("description")] string Description,
        [property: System.Text.Json.Serialization.JsonPropertyName("quickPasteText")] string QuickPasteText);

    private static byte[] SealLockedText(string description, string quickPasteText, byte[] key, long clipId) =>
        VaultCrypto.Seal(JsonSerializer.SerializeToUtf8Bytes(new LockedText(description, quickPasteText)), key, VaultCrypto.TextAad(clipId));

    private static LockedText? OpenLockedText(byte[] blob, byte[] key, long clipId)
    {
        if (blob.Length == 0 || !VaultCrypto.TryOpen(blob, key, VaultCrypto.TextAad(clipId), out var json)) return null;
        try { return JsonSerializer.Deserialize<LockedText>(json); } catch (JsonException) { return null; }
    }

    private bool RowIsLocked(long id) => (_db.ScalarLong("SELECT isLocked FROM Main WHERE lID = ?", id) ?? 0) != 0;

    private byte[] LockedTextBlob(long id)
    {
        using var r = _db.Query("SELECT lockedText FROM Main WHERE lID = ?", id);
        return r.Read() ? SqliteDb.Blob(r, 0) : [];
    }

    private static long RandomCrc() => System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue);

    /// Flushes the WAL into the main file and truncates it so old plaintext page images don't linger there.
    private void CheckpointQuietly()
    {
        if (_isMemory) return;
        try { _db.Exec("PRAGMA wal_checkpoint(TRUNCATE)"); } catch (SqliteException) { }
    }

    private List<Clip> FetchClips(string sql, params object?[] binds)
    {
        using var r = _db.Query(sql, binds);
        var list = new List<Clip>();
        while (r.Read()) list.Add(ReadClip(r));
        return list;
    }

    private static object?[] MainValues(Clip c) =>
    [
        Seconds(c.Date), c.Text ?? "", (long)c.Shortcut, c.DontAutoDelete, (long)c.Crc, c.IsGroup, c.ParentId, c.QuickPasteText ?? "",
        c.ClipOrder, c.ClipGroupOrder, c.GlobalShortcut, Seconds(c.LastPasteDate), c.StickyClipOrder, c.StickyClipGroupOrder,
        (long)c.MoveToGroupShortcut, c.GlobalMoveToGroupShortcut, c.SourceApp ?? "",
    ];

    private long InsertMain(Clip c)
    {
        _db.Run("INSERT INTO Main(lDate, mText, lShortCut, lDontAutoDelete, CRC, bIsGroup, lParentID, QuickPasteText, " +
                "clipOrder, clipGroupOrder, globalShortCut, lastPasteDate, stickyClipOrder, stickyClipGroupOrder, " +
                "MoveToGroupShortCut, GlobalMoveToGroupShortCut, sourceApp) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)", MainValues(c));
        return _db.ScalarLong("SELECT last_insert_rowid()") ?? 0;
    }

    /// Inserts formats; with `encryptWith` each blob is sealed (AAD binds clip id + type) and flagged encrypted.
    private void InsertFormats(long clipId, IEnumerable<ClipFormat> formats, byte[]? encryptWith = null)
    {
        foreach (var f in formats)
        {
            if (encryptWith is { } key)
                _db.Run("INSERT INTO Data(lParentID, strClipBoardFormat, ooData, encrypted) VALUES(?,?,?,?)",
                    clipId, f.Type, VaultCrypto.Seal(f.Data ?? [], key, VaultCrypto.DataAad(clipId, f.Type)), 1L);
            else
                _db.Run("INSERT INTO Data(lParentID, strClipBoardFormat, ooData, encrypted) VALUES(?,?,?,?)",
                    clipId, f.Type, f.Data ?? [], 0L);
        }
    }

    private Clip? ClipUnlocked(long id) => FetchClips("SELECT " + MainColumns + " FROM Main WHERE Main.lID = ?", id).FirstOrDefault();

    /// Formats of a clip. Encrypted rows are decrypted with the vault key; without a key (or when a row fails to
    /// authenticate) they are left out, so a locked clip reads as having no formats.
    private List<ClipFormat> FormatsUnlocked(long clipId)
    {
        var list = new List<ClipFormat>();
        using var r = _db.Query("SELECT lID, strClipBoardFormat, ooData, encrypted FROM Data WHERE lParentID = ? ORDER BY lID", clipId);
        while (r.Read())
        {
            var type = SqliteDb.Text(r, 1);
            if (SqliteDb.Long(r, 3) != 0)
            {
                if (_vaultKey is not { } key || !VaultCrypto.TryOpen(SqliteDb.Blob(r, 2), key, VaultCrypto.DataAad(clipId, type), out var plain)) continue;
                list.Add(new ClipFormat(SqliteDb.Long(r, 0), type, plain));
            }
            else list.Add(new ClipFormat(SqliteDb.Long(r, 0), type, SqliteDb.Blob(r, 2)));
        }
        return list;
    }

    private double MaxClipOrder() => _db.ScalarDouble("SELECT MAX(clipOrder) FROM Main") ?? 0;
    private double MinClipOrder() => _db.ScalarDouble("SELECT MIN(clipOrder) FROM Main") ?? 0;
    private double MaxGroupOrder(long parent) => _db.ScalarDouble("SELECT MAX(clipGroupOrder) FROM Main WHERE lParentID = ?", parent) ?? 0;
    private double MinGroupOrder(long parent) => _db.ScalarDouble("SELECT MIN(clipGroupOrder) FROM Main WHERE lParentID = ?", parent) ?? 0;

    private void RecomputeCrc(long clipId)
    {
        if (RowIsLocked(clipId))   // never store a CRC that could confirm a locked clip's content
        {
            _db.Run("UPDATE Main SET CRC = ? WHERE lID = ?", RandomCrc(), clipId);
            return;
        }
        _db.Run("UPDATE Main SET CRC = ? WHERE lID = ?", (long)Crc32.ClipCrc(FormatsUnlocked(clipId)), clipId);
    }

    private void CleanCopyBuffers() =>
        _db.Run("DELETE FROM CopyBuffers WHERE lClipID IS NOT NULL AND lClipID NOT IN (SELECT lID FROM Main)");

    // MARK: - capture

    public AddResult AddClip(IReadOnlyList<ClipFormat> formats, string description, string sourceApp, long parentId = -1, AddOptions? options = null)
    {
        if (formats is null || formats.Count == 0) return AddResult.Rejected;
        var o = options ?? new AddOptions();
        return Mutate(() =>
        {
            var crc = Crc32.ClipCrc(formats);
            var topLevel = parentId == ClipConstants.TopLevelParent;
            if (topLevel)
            {
                long? dupId = null;
                if (!o.AllowDuplicates)
                {
                    dupId = _db.ScalarLong("SELECT lID FROM Main WHERE CRC = ? AND bIsGroup = 0 AND lParentID = ? AND isLocked = 0 " +
                                           "ORDER BY clipOrder DESC LIMIT 1", (long)crc, ClipConstants.TopLevelParent);
                }
                else if (!o.AllowBackToBackDuplicates)
                {
                    using var r = _db.Query("SELECT lID, CRC, isLocked FROM Main WHERE bIsGroup = 0 ORDER BY lID DESC LIMIT 1");
                    if (r.Read() && SqliteDb.Long(r, 2) == 0 && unchecked((int)SqliteDb.Long(r, 1)) == crc) dupId = SqliteDb.Long(r, 0);
                }
                if (dupId is { } dup)
                {
                    _db.Run("UPDATE Main SET clipOrder = ? WHERE lID = ?", MaxClipOrder() + 1, dup);
                    ApplyStickyOptions(dup, parentId, o);
                    return new AddResult(AddResultKind.DuplicateBumped, dup);
                }
            }
            var now = Now();
            var clip = new Clip
            {
                Date = now, Text = description ?? "", Crc = crc, ParentId = parentId,
                ClipOrder = MaxClipOrder() + 1, LastPasteDate = now, SourceApp = sourceApp ?? "",
            };
            clip.ClipGroupOrder = topLevel ? clip.ClipOrder : MaxGroupOrder(parentId) + 1;
            var id = InsertMain(clip);
            InsertFormats(id, formats);
            ApplyStickyOptions(id, parentId, o);
            return new AddResult(AddResultKind.Inserted, id);
        });
    }

    private void ApplyStickyOptions(long id, long parent, AddOptions o)
    {
        var inGroup = parent != ClipConstants.TopLevelParent;
        if (o.ReplaceTopSticky)
        {
            ClearTopSticky(id, inGroup, parent);
            MakeStickyUnlocked(id, top: true, inGroup);
        }
        else if (o.MakeTopSticky) MakeStickyUnlocked(id, top: true, inGroup);
        else if (o.MakeLastSticky) MakeStickyUnlocked(id, top: false, inGroup);
    }

    private void ClearTopSticky(long id, bool inGroup, long parent)
    {
        if (StickyExtreme(max: true, inGroup, parent, excluding: id) is not { } top) return;
        if (inGroup)
            _db.Run("UPDATE Main SET stickyClipGroupOrder = ? WHERE lParentID = ? AND stickyClipGroupOrder = ? AND lID <> ?",
                ClipConstants.StickySentinel, parent, top, id);
        else
            _db.Run("UPDATE Main SET stickyClipOrder = ? WHERE stickyClipOrder = ? AND lID <> ?", ClipConstants.StickySentinel, top, id);
    }

    // MARK: - reading

    /// Builds FROM/WHERE for a filter. Returns SQL starting at " FROM" and its binds.
    private static (string Sql, List<object?> Binds) FilterSql(ClipFilter f)
    {
        var sql = " FROM Main";
        var binds = new List<object?>();
        var search = f.Search is { IsEmpty: false } s ? s : null;
        if (search is { UsesFullText: true })
        {
            sql += FullTextJoin;
            binds.Add(ClipTypes.PlainText);
        }
        if (f.ParentId is { } parent)
        {
            sql += " WHERE Main.lParentID = ?";
            binds.Add(parent);
        }
        else
        {
            var b = f.ShowAllClipsInMainList ? "(Main.bIsGroup = 0)" : "(Main.bIsGroup = 0 AND Main.lParentID = ?)";
            if (!f.ShowAllClipsInMainList) binds.Add(ClipConstants.TopLevelParent);
            if (f.ShowGroupsInMainList)
            {
                b += " OR (Main.bIsGroup = 1 AND Main.lParentID = ?)";
                binds.Add(ClipConstants.TopLevelParent);
            }
            sql += " WHERE (" + b + ")";
        }
        if (search is not null)
        {
            var (w, wb) = search.SqlWhere();
            sql += " AND " + w;
            binds.AddRange(wb);
        }
        return (sql, binds);
    }

    public IReadOnlyList<Clip> Clips(ClipFilter filter) => Locked(() =>
    {
        var (sql, binds) = FilterSql(filter);
        sql = "SELECT " + MainColumns + sql + (filter.ParentId is null ? HistoryOrder : GroupOrder) + " LIMIT ? OFFSET ?";
        binds.Add(filter.Limit > 0 ? filter.Limit : -1L);
        binds.Add((long)Math.Max(0, filter.Offset));
        return (IReadOnlyList<Clip>)FetchClips(sql, binds.ToArray());
    });

    public int Count(ClipFilter filter) => Locked(() =>
    {
        var (sql, binds) = FilterSql(filter);
        return (int)(_db.ScalarLong("SELECT COUNT(*)" + sql, binds.ToArray()) ?? 0);
    });

    public Clip? Clip(long id) => Locked(() => ClipUnlocked(id));

    public IReadOnlyList<ClipFormat> Formats(long clipId) => Locked(() => FormatsUnlocked(clipId));

    /// Formats of a clip that is NOT locked, read atomically with the lock check (null for a locked clip, even while
    /// the vault is unlocked). Background readers (sync) use this so a clip locked after they listed it is never read.
    public IReadOnlyList<ClipFormat>? UnlockedFormats(long clipId) => Locked(() => RowIsLocked(clipId) ? null : FormatsUnlocked(clipId));

    /// Stored types and (plaintext) sizes. Encrypted formats are listed only while the vault key is set.
    public IReadOnlyList<(string Type, int Size)> FormatTypes(long clipId) => Locked(() =>
    {
        var list = new List<(string, int)>();
        using var r = _db.Query("SELECT strClipBoardFormat, LENGTH(ooData), encrypted FROM Data WHERE lParentID = ? ORDER BY lID", clipId);
        while (r.Read())
        {
            if (SqliteDb.Long(r, 2) != 0)
            {
                if (_vaultKey is null) continue;
                list.Add((SqliteDb.Text(r, 0), Math.Max(0, (int)SqliteDb.Long(r, 1) - VaultCrypto.SealOverhead)));
            }
            else list.Add((SqliteDb.Text(r, 0), (int)SqliteDb.Long(r, 1)));
        }
        return (IReadOnlyList<(string Type, int Size)>)list;
    });

    /// Distinct stored type names that start with `prefix` (type names are plaintext, also for locked clips).
    public IReadOnlyList<string> TypesWithPrefix(string prefix) => Locked(() =>
    {
        var list = new List<string>();
        using var r = _db.Query("SELECT DISTINCT strClipBoardFormat FROM Data WHERE substr(strClipBoardFormat, 1, ?) = ? ORDER BY strClipBoardFormat",
            (long)prefix.Length, prefix);
        while (r.Read()) list.Add(SqliteDb.Text(r, 0));
        return (IReadOnlyList<string>)list;
    });

    public byte[]? Data(long clipId, string type) => Locked(() =>
    {
        using var r = _db.Query("SELECT ooData, encrypted FROM Data WHERE lParentID = ? AND strClipBoardFormat = ? ORDER BY lID LIMIT 1", clipId, type);
        if (!r.Read()) return null;
        if (SqliteDb.Long(r, 1) != 0)
        {
            if (_vaultKey is not { } key) return null;
            return VaultCrypto.TryOpen(SqliteDb.Blob(r, 0), key, VaultCrypto.DataAad(clipId, type), out var plain) ? plain : null;
        }
        return SqliteDb.Blob(r, 0);
    });

    public IReadOnlyList<Clip> Groups() => Locked(() =>
        (IReadOnlyList<Clip>)FetchClips("SELECT " + MainColumns + " FROM Main WHERE Main.bIsGroup = 1 ORDER BY Main.mText COLLATE NOCASE, Main.lID"));

    public IReadOnlyList<Clip> Children(long groupId) => Locked(() =>
        (IReadOnlyList<Clip>)FetchClips("SELECT " + MainColumns + " FROM Main WHERE Main.lParentID = ?" + GroupOrder, groupId));

    public IReadOnlyList<Clip> ClipsWithShortcuts() => Locked(() =>
        (IReadOnlyList<Clip>)FetchClips("SELECT " + MainColumns + " FROM Main WHERE Main.lShortCut <> 0 OR Main.MoveToGroupShortCut <> 0 ORDER BY Main.lID"));

    /// Finds a group by exact name under `parentId` (used by import to preserve groups by name).
    public long? FindGroup(string name, long parentId) => Locked(() =>
        _db.ScalarLong("SELECT lID FROM Main WHERE bIsGroup = 1 AND mText = ? AND lParentID = ? ORDER BY lID LIMIT 1", name, parentId));

    /// Inserts a clip row and its formats verbatim (all columns except id and lock state).
    internal long InsertRaw(Clip clip, IReadOnlyList<ClipFormat> formats) => Mutate(() =>
    {
        var id = InsertMain(clip);
        InsertFormats(id, formats);
        return id;
    });

    // MARK: - mutation

    private const string UpdateMainSql =
        "UPDATE Main SET lDate = ?, mText = ?, lShortCut = ?, lDontAutoDelete = ?, CRC = ?, bIsGroup = ?, " +
        "lParentID = ?, QuickPasteText = ?, clipOrder = ?, clipGroupOrder = ?, globalShortCut = ?, " +
        "lastPasteDate = ?, stickyClipOrder = ?, stickyClipGroupOrder = ?, MoveToGroupShortCut = ?, " +
        "GlobalMoveToGroupShortCut = ?, sourceApp = ? WHERE lID = ?";

    /// Writes every Main column of `clip` except the lock state. For a locked clip the plaintext never reaches
    /// `mText`: with the vault key the new description / quick-paste text are re-encrypted into `lockedText`; without
    /// it text changes are ignored. A clip still carrying the placeholder text (read while locked) keeps its stored text.
    public void Update(Clip clip) => Mutate(() =>
    {
        if (!RowIsLocked(clip.Id))
        {
            _db.Run(UpdateMainSql, [.. MainValues(clip), clip.Id]);
            return;
        }
        var c = clip.Clone();
        c.Crc = unchecked((int)(_db.ScalarLong("SELECT CRC FROM Main WHERE lID = ?", clip.Id) ?? 0));
        c.Text = LockedPlaceholder;
        c.QuickPasteText = "";
        c.IsGroup = false;
        _db.Run(UpdateMainSql, [.. MainValues(c), clip.Id]);
        var unchanged = clip.Text == LockedPlaceholder && string.IsNullOrEmpty(clip.QuickPasteText);
        if (_vaultKey is { } key && !unchanged)
            _db.Run("UPDATE Main SET lockedText = ? WHERE lID = ?", SealLockedText(clip.Text, clip.QuickPasteText, key, clip.Id), clip.Id);
    });

    /// Replaces a clip's formats. For a locked clip this needs the vault key (throws ClipStoreException(Locked)
    /// otherwise); the new formats and description are stored encrypted.
    public void ReplaceFormats(long clipId, IReadOnlyList<ClipFormat> formats, string? description) => Mutate(() =>
    {
        if (RowIsLocked(clipId))
        {
            if (_vaultKey is not { } key) throw new ClipStoreException(ClipStoreException.Reason.Locked);
            _db.Run("DELETE FROM Data WHERE lParentID = ?", clipId);
            InsertFormats(clipId, formats, key);
            _db.Run("UPDATE Main SET CRC = ? WHERE lID = ?", RandomCrc(), clipId);
            if (description is not null)
            {
                var old = OpenLockedText(LockedTextBlob(clipId), key, clipId);
                _db.Run("UPDATE Main SET lockedText = ? WHERE lID = ?",
                    SealLockedText(description, old?.QuickPasteText ?? "", key, clipId), clipId);
            }
            return;
        }
        _db.Run("DELETE FROM Data WHERE lParentID = ?", clipId);
        InsertFormats(clipId, formats);
        _db.Run("UPDATE Main SET CRC = ? WHERE lID = ?", (long)Crc32.ClipCrc(formats), clipId);
        if (description is not null) _db.Run("UPDATE Main SET mText = ? WHERE lID = ?", description, clipId);
    });

    /// Deletes one stored format. Formats of a locked clip are only removed while the vault is unlocked.
    public void DeleteFormat(long formatId) => Mutate(() =>
    {
        if (_db.ScalarLong("SELECT lParentID FROM Data WHERE lID = ?", formatId) is not { } parent) return;
        if (_vaultKey is null && RowIsLocked(parent)) return;
        _db.Run("DELETE FROM Data WHERE lID = ?", formatId);
        RecomputeCrc(parent);
    });

    /// Deletes clips/groups (group children are re-parented to top level). Locked clips are skipped unless includeLocked.
    private int DeleteUnlocked(IEnumerable<long> ids, bool includeLocked = false)
    {
        var deleted = 0;
        foreach (var id in ids)
        {
            if (!includeLocked && RowIsLocked(id)) continue;
            _db.Run("UPDATE Main SET lParentID = ?, stickyClipGroupOrder = ? WHERE lParentID = ?", ClipConstants.TopLevelParent, ClipConstants.StickySentinel, id);
            deleted += _db.Run("DELETE FROM Main WHERE lID = ?", id);
        }
        CleanCopyBuffers();
        return deleted;
    }

    /// Deletes clips and groups. Locked clips are never deleted here (silently skipped; use DeleteLocked).
    /// Group children are re-parented to top level. Returns the number of rows deleted.
    public int Delete(IEnumerable<long> ids)
    {
        var list = ids.ToList();
        return Mutate(() => DeleteUnlocked(list));
    }

    public long CreateGroup(string name, long parentId = -1) => Mutate(() =>
    {
        var now = Now();
        return InsertMain(new Clip
        {
            Date = now, Text = name ?? "", IsGroup = true, ParentId = parentId,
            ClipOrder = MaxClipOrder() + 1, ClipGroupOrder = MaxGroupOrder(parentId) + 1, LastPasteDate = now,
        });
    });

    /// True when `ancestor` is `id` itself or one of its parent groups (cycle guard).
    private bool IsAncestor(long ancestor, long id)
    {
        var cur = id;
        var seen = new HashSet<long>();
        while (cur != ClipConstants.TopLevelParent && cur > 0 && seen.Add(cur))
        {
            if (cur == ancestor) return true;
            if (_db.ScalarLong("SELECT lParentID FROM Main WHERE lID = ?", cur) is not { } p) break;
            cur = p;
        }
        return false;
    }

    public void Move(IEnumerable<long> ids, long toGroup)
    {
        var list = ids.ToList();
        Mutate(() =>
        {
            foreach (var id in list)
            {
                if (ClipUnlocked(id) is not { } c) continue;
                if (c.IsGroup && toGroup != ClipConstants.TopLevelParent && IsAncestor(id, toGroup)) continue;
                var order = toGroup == ClipConstants.TopLevelParent ? c.ClipOrder : MaxGroupOrder(toGroup) + 1;
                _db.Run("UPDATE Main SET lParentID = ?, clipGroupOrder = ?, stickyClipGroupOrder = ? WHERE lID = ?",
                    toGroup, order, ClipConstants.StickySentinel, id);
            }
        });
    }

    /// Copies clips into a group (not deduped; copies lose sticky and shortcut values; locked clips are skipped).
    public IReadOnlyList<long> CopyClips(IEnumerable<long> ids, long toGroup)
    {
        var list = ids.ToList();
        return Mutate(() =>
        {
            var output = new List<long>();
            foreach (var id in list)
            {
                if (ClipUnlocked(id) is not { IsGroup: false, IsLocked: false } c) continue;
                var formats = FormatsUnlocked(id);
                c.ParentId = toGroup;
                c.ClipOrder = MaxClipOrder() + 1;
                c.ClipGroupOrder = toGroup == ClipConstants.TopLevelParent ? c.ClipOrder : MaxGroupOrder(toGroup) + 1;
                c.StickyClipOrder = ClipConstants.StickySentinel;
                c.StickyClipGroupOrder = ClipConstants.StickySentinel;
                c.Shortcut = 0;
                c.GlobalShortcut = false;
                var newId = InsertMain(c);
                InsertFormats(newId, formats);
                output.Add(newId);
            }
            return (IReadOnlyList<long>)output;
        });
    }

    public void MarkPasted(long id, bool moveToTop) => Mutate(() =>
    {
        _db.Run("UPDATE Main SET lastPasteDate = ? WHERE lID = ?", Seconds(Now()), id);
        if (moveToTop) MoveToTopUnlocked(id);
    });

    private void MoveToTopUnlocked(long id)
    {
        if (ClipUnlocked(id) is not { } c) return;
        _db.Run("UPDATE Main SET clipOrder = ? WHERE lID = ?", MaxClipOrder() + 1, id);
        if (c.ParentId != ClipConstants.TopLevelParent)
            _db.Run("UPDATE Main SET clipGroupOrder = ? WHERE lID = ?", MaxGroupOrder(c.ParentId) + 1, id);
    }

    public void MoveToTop(long id) => Mutate(() => MoveToTopUnlocked(id));

    public void MoveToBottom(long id) => Mutate(() =>
    {
        if (ClipUnlocked(id) is not { } c) return;
        _db.Run("UPDATE Main SET clipOrder = ? WHERE lID = ?", MinClipOrder() - 1, id);
        if (c.ParentId != ClipConstants.TopLevelParent)
            _db.Run("UPDATE Main SET clipGroupOrder = ? WHERE lID = ?", MinGroupOrder(c.ParentId) - 1, id);
    });

    // MARK: ordering helpers

    /// One of the four ordering columns plus the WHERE that defines the list it orders (constants only).
    private readonly record struct OrderScope(string Column, string ScopeWhere, object?[] Binds);

    private static OrderScope ScopeFor(Clip c, long? inGroup)
    {
        if (inGroup is { } g)
        {
            if (c.StickyClipGroupOrder != ClipConstants.StickySentinel)
                return new("stickyClipGroupOrder", "lParentID = ? AND stickyClipGroupOrder <> ?", [g, ClipConstants.StickySentinel]);
            return new("clipGroupOrder", "lParentID = ? AND stickyClipGroupOrder = ?", [g, ClipConstants.StickySentinel]);
        }
        if (c.StickyClipOrder != ClipConstants.StickySentinel)
            return new("stickyClipOrder", "stickyClipOrder <> ?", [ClipConstants.StickySentinel]);
        return new("clipOrder", "bIsGroup = 0 AND stickyClipOrder = ?", [ClipConstants.StickySentinel]);
    }

    private static double OrderValue(Clip c, string column) => column switch
    {
        "stickyClipGroupOrder" => c.StickyClipGroupOrder,
        "clipGroupOrder" => c.ClipGroupOrder,
        "stickyClipOrder" => c.StickyClipOrder,
        _ => c.ClipOrder,
    };

    /// Reassigns 1…n in current order to every row in the scope.
    private void Renormalise(OrderScope s)
    {
        var ids = new List<long>();
        using (var r = _db.Query("SELECT lID FROM Main WHERE " + s.ScopeWhere + " ORDER BY " + s.Column + " ASC, lID ASC", s.Binds))
            while (r.Read()) ids.Add(SqliteDb.Long(r, 0));
        for (var i = 0; i < ids.Count; i++)
            _db.Run("UPDATE Main SET " + s.Column + " = ? WHERE lID = ?", (double)(i + 1), ids[i]);
    }

    private void Shift(long id, long? inGroup, bool up)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (ClipUnlocked(id) is not { } c) return;
            var s = ScopeFor(c, inGroup);
            var cur = OrderValue(c, s.Column);
            var cmp = up ? " > ?" : " < ?";
            var dir = up ? " ASC" : " DESC";
            var n = new List<double>();
            using (var r = _db.Query("SELECT " + s.Column + " FROM Main WHERE " + s.ScopeWhere + " AND lID <> ? AND " + s.Column + cmp +
                                     " ORDER BY " + s.Column + dir + " LIMIT 2", [.. s.Binds, id, cur]))
                while (r.Read()) n.Add(SqliteDb.Double(r, 0));
            if (n.Count == 0) return;
            var first = n[0];
            double newValue;
            if (n.Count == 1) newValue = up ? first + 1 : first - 1;
            else if (Math.Abs(n[1] - first) < MinOrderGap || Math.Abs(first - cur) < MinOrderGap)
            {
                if (attempt == 0) { Renormalise(s); continue; }
                newValue = (first + n[1]) / 2;
            }
            else newValue = (first + n[1]) / 2;
            _db.Run("UPDATE Main SET " + s.Column + " = ? WHERE lID = ?", newValue, id);
            return;
        }
    }

    public void MoveUp(long id, long? inGroup) => Mutate(() => Shift(id, inGroup, up: true));
    public void MoveDown(long id, long? inGroup) => Mutate(() => Shift(id, inGroup, up: false));

    // MARK: stickies

    private double? StickyExtreme(bool max, bool inGroup, long parent, long excluding)
    {
        var fn = max ? "SELECT MAX" : "SELECT MIN";
        return inGroup
            ? _db.ScalarDouble(fn + "(stickyClipGroupOrder) FROM Main WHERE lParentID = ? AND stickyClipGroupOrder <> ? AND lID <> ?",
                parent, ClipConstants.StickySentinel, excluding)
            : _db.ScalarDouble(fn + "(stickyClipOrder) FROM Main WHERE stickyClipOrder <> ? AND lID <> ?", ClipConstants.StickySentinel, excluding);
    }

    private void MakeStickyUnlocked(long id, bool top, bool inGroup)
    {
        if (ClipUnlocked(id) is not { } c) return;
        var ext = StickyExtreme(top, inGroup, c.ParentId, id);
        var value = top ? (ext ?? 0) + 1 : (ext ?? 0) - 1;
        _db.Run(inGroup ? "UPDATE Main SET stickyClipGroupOrder = ? WHERE lID = ?" : "UPDATE Main SET stickyClipOrder = ? WHERE lID = ?", value, id);
    }

    public void MakeTopSticky(long id, bool inGroup) => Mutate(() => MakeStickyUnlocked(id, true, inGroup));
    public void MakeLastSticky(long id, bool inGroup) => Mutate(() => MakeStickyUnlocked(id, false, inGroup));

    /// "Replace top sticky": the current top sticky at this level loses its sticky status and this clip
    /// becomes the top sticky.
    public void ReplaceTopSticky(long id, bool inGroup) => Mutate(() =>
    {
        if (ClipUnlocked(id) is not { } c) return;
        ClearTopSticky(id, inGroup, c.ParentId);
        MakeStickyUnlocked(id, true, inGroup);
    });

    public void RemoveSticky(long id) => Mutate(() =>
    {
        _db.Run("UPDATE Main SET stickyClipOrder = ?, stickyClipGroupOrder = ? WHERE lID = ?", ClipConstants.StickySentinel, ClipConstants.StickySentinel, id);
    });

    // MARK: - retention / maintenance

    /// Deletes unprotected clips beyond `maxEntries` (ordered by clipOrder DESC) and those whose lastPasteDate is older
    /// than `expireDays`. null or values &lt;= 0 disable a rule. Locked clips are never deleted.
    public int ApplyRetention(int? maxEntries, int? expireDays) => ApplyRetention(maxEntries, expireDays, DateTimeOffset.UtcNow);

    public int ApplyRetention(int? maxEntries, int? expireDays, DateTimeOffset now)
    {
        var n = Locked(() => _db.Transaction(() =>
        {
            var deleted = 0;
            if (maxEntries is > 0)
                deleted += _db.Run("DELETE FROM Main WHERE lID IN (SELECT lID FROM Main WHERE " + DeletableWhere +
                                   " ORDER BY clipOrder DESC LIMIT -1 OFFSET ?)", ClipConstants.StickySentinel, ClipConstants.StickySentinel, (long)maxEntries.Value);
            if (expireDays is > 0)
            {
                var cutoff = Seconds(now) - (long)expireDays.Value * 86_400;
                deleted += _db.Run("DELETE FROM Main WHERE " + DeletableWhere + " AND lastPasteDate < ?", ClipConstants.StickySentinel, ClipConstants.StickySentinel, cutoff);
            }
            if (deleted > 0) CleanCopyBuffers();
            return deleted;
        }));
        if (n > 0) RaiseChanged();
        return n;
    }

    /// DeleteNonUsedClips: deletes every unprotected clip, then orphan Data rows and empty clips.
    public int DeleteNonUsedClips() => Mutate(() =>
    {
        var n = _db.Run("DELETE FROM Main WHERE bIsGroup = 0 AND lShortCut = 0 AND lParentID <= 0 AND lDontAutoDelete = 0 AND stickyClipOrder = -2147483647 AND stickyClipGroupOrder = -2147483647 AND isLocked = 0");
        _db.Run("DELETE FROM Data WHERE lParentID NOT IN (SELECT lID FROM Main)");
        n += _db.Run("DELETE FROM Main WHERE bIsGroup = 0 AND isLocked = 0 AND NOT EXISTS (SELECT 1 FROM Data WHERE Data.lParentID = Main.lID)");
        CleanCopyBuffers();
        return n;
    });

    /// Deletes every clip and group except locked clips (which move to top level when their group goes).
    public int DeleteAll() => Mutate(() =>
    {
        _db.Run("UPDATE Main SET lParentID = ?, stickyClipGroupOrder = ? WHERE isLocked = 1 AND lParentID <> ?",
            ClipConstants.TopLevelParent, ClipConstants.StickySentinel, ClipConstants.TopLevelParent);
        var n = _db.Run("DELETE FROM Main WHERE isLocked = 0");
        _db.Run("DELETE FROM Data WHERE lParentID NOT IN (SELECT lID FROM Main)");
        CleanCopyBuffers();
        return n;
    });

    /// Deletes the given format types from the clips (clips left without formats are deleted); `types == null`
    /// deletes the whole clips. Locked clips are skipped.
    public void DeleteData(IEnumerable<long> clipIds, IReadOnlyList<string>? types)
    {
        var ids = clipIds.ToList();
        Mutate(() =>
        {
            if (types is null) { DeleteUnlocked(ids); return; }
            var empty = new List<long>();
            foreach (var id in ids)
            {
                if (RowIsLocked(id)) continue;
                foreach (var t in types) _db.Run("DELETE FROM Data WHERE lParentID = ? AND strClipBoardFormat = ?", id, t);
                var remaining = _db.ScalarLong("SELECT COUNT(*) FROM Data WHERE lParentID = ?", id) ?? 0;
                var isGroup = (_db.ScalarLong("SELECT bIsGroup FROM Main WHERE lID = ?", id) ?? 0) != 0;
                if (remaining == 0 && !isGroup) empty.Add(id); else RecomputeCrc(id);
            }
            if (empty.Count > 0) DeleteUnlocked(empty);
        });
    }

    /// Compacts the database. For file databases VACUUM runs on a separate short-lived connection.
    public void Vacuum()
    {
        if (_isMemory) { Locked(() => _db.Exec("VACUUM")); return; }
        Locked(() => _db.Exec("PRAGMA wal_checkpoint(TRUNCATE)"));
        using var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false, DefaultTimeout = 30 }.ToString());
        other.Open();
        using var cmd = other.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 30000; VACUUM;";
        cmd.ExecuteNonQuery();
    }

    /// Online backup of the whole database to `destinationPath` (user-only permissions; locked clips stay encrypted).
    public void Backup(string destinationPath) => Locked(() =>
    {
        if (!File.Exists(destinationPath)) CreatePrivateFile(destinationPath);
        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString());
        dest.Open();
        _db.Connection.BackupDatabase(dest);
        RestrictToUser(destinationPath, false);
    });

    public (int Clips, int Groups, int Formats, long DatabaseBytes) Stats() => Locked(() =>
    {
        var clips = (int)(_db.ScalarLong("SELECT COUNT(*) FROM Main WHERE bIsGroup = 0") ?? 0);
        var groups = (int)(_db.ScalarLong("SELECT COUNT(*) FROM Main WHERE bIsGroup = 1") ?? 0);
        var formats = (int)(_db.ScalarLong("SELECT COUNT(*) FROM Data") ?? 0);
        long bytes = 0;
        if (!_isMemory)
            foreach (var p in new[] { Path, Path + "-wal" })
                if (File.Exists(p)) bytes += new FileInfo(p).Length;
        return (clips, groups, formats, bytes);
    });

    // MARK: - vault (locked clips)

    /// Locks clips with the session's VaultKey (throws ClipStoreException(Locked) when none is set).
    /// Groups and already-locked clips are skipped. Returns the number of clips locked.
    public int Lock(IEnumerable<long> ids)
    {
        var list = ids.ToList();
        var n = Locked(() =>
        {
            if (_vaultKey is not { } key) throw new ClipStoreException(ClipStoreException.Reason.Locked);
            return LockUnlocked(list, key);
        });
        if (n > 0) RaiseChanged();
        return n;
    }

    /// Locks clips with an explicit data key without unlocking the session (locking reveals nothing).
    public int Lock(IEnumerable<long> ids, byte[] key)
    {
        if (key is not { Length: VaultCrypto.KeyByteCount }) throw new VaultException(VaultException.Reason.InvalidKey);
        var list = ids.ToList();
        var n = Locked(() => LockUnlocked(list, key));
        if (n > 0) RaiseChanged();
        return n;
    }

    private int LockUnlocked(List<long> ids, byte[] key)
    {
        var n = _db.Transaction(() =>
        {
            var count = 0;
            foreach (var id in ids)
            {
                string description, quickPaste;
                using (var r = _db.Query("SELECT bIsGroup, isLocked, mText, QuickPasteText FROM Main WHERE lID = ?", id))
                {
                    if (!r.Read() || SqliteDb.Long(r, 0) != 0 || SqliteDb.Long(r, 1) != 0) continue;
                    description = SqliteDb.Text(r, 2);
                    quickPaste = SqliteDb.Text(r, 3);
                }
                var plain = new List<(long Row, string Type, byte[] Data)>();
                using (var r = _db.Query("SELECT lID, strClipBoardFormat, ooData FROM Data WHERE lParentID = ? AND encrypted = 0", id))
                    while (r.Read()) plain.Add((SqliteDb.Long(r, 0), SqliteDb.Text(r, 1), SqliteDb.Blob(r, 2)));
                foreach (var (row, type, data) in plain)
                    _db.Run("UPDATE Data SET ooData = ?, encrypted = 1 WHERE lID = ?", VaultCrypto.Seal(data, key, VaultCrypto.DataAad(id, type)), row);
                _db.Run("UPDATE Main SET isLocked = 1, lockedText = ?, mText = ?, QuickPasteText = ?, CRC = ? WHERE lID = ?",
                    SealLockedText(description, quickPaste, key, id), LockedPlaceholder, "", RandomCrc(), id);
                count++;
            }
            return count;
        });
        if (n > 0) CheckpointQuietly();
        return n;
    }

    /// Permanently removes the lock: decrypts formats and text back to their original form (CRC recomputed).
    /// Needs VaultKey; throws ClipStoreException(DecryptionFailed) (and changes nothing) if any blob fails to open.
    public int RemoveLock(IEnumerable<long> ids)
    {
        var list = ids.ToList();
        return Mutate(() =>
        {
            if (_vaultKey is not { } key) throw new ClipStoreException(ClipStoreException.Reason.Locked);
            var n = 0;
            foreach (var id in list)
            {
                if (!RowIsLocked(id)) continue;
                var sealedRows = new List<(long Row, string Type, byte[] Blob)>();
                using (var r = _db.Query("SELECT lID, strClipBoardFormat, ooData FROM Data WHERE lParentID = ? AND encrypted = 1", id))
                    while (r.Read()) sealedRows.Add((SqliteDb.Long(r, 0), SqliteDb.Text(r, 1), SqliteDb.Blob(r, 2)));
                foreach (var (row, type, blob) in sealedRows)
                {
                    if (!VaultCrypto.TryOpen(blob, key, VaultCrypto.DataAad(id, type), out var plain))
                        throw new ClipStoreException(ClipStoreException.Reason.DecryptionFailed);
                    _db.Run("UPDATE Data SET ooData = ?, encrypted = 0 WHERE lID = ?", plain, row);
                }
                if (OpenLockedText(LockedTextBlob(id), key, id) is not { } text)
                    throw new ClipStoreException(ClipStoreException.Reason.DecryptionFailed);
                _db.Run("UPDATE Main SET isLocked = 0, lockedText = NULL, mText = ?, QuickPasteText = ? WHERE lID = ?",
                    text.Description, text.QuickPasteText, id);
                RecomputeCrc(id);
                n++;
            }
            return n;
        });
    }

    public int LockedCount() => Locked(() => (int)(_db.ScalarLong("SELECT COUNT(*) FROM Main WHERE isLocked = 1") ?? 0));

    public IReadOnlyList<long> LockedIds() => Locked(() =>
    {
        var list = new List<long>();
        using var r = _db.Query("SELECT lID FROM Main WHERE isLocked = 1 ORDER BY lID");
        while (r.Read()) list.Add(SqliteDb.Long(r, 0));
        return (IReadOnlyList<long>)list;
    });

    /// Deliberate deletion that may include locked clips. Needs an unlocked session (VaultKey set), otherwise
    /// throws ClipStoreException(Locked). Returns the number of rows deleted.
    public int DeleteLocked(IEnumerable<long> ids)
    {
        var list = ids.ToList();
        return Mutate(() =>
        {
            if (_vaultKey is null) throw new ClipStoreException(ClipStoreException.Reason.Locked);
            return DeleteUnlocked(list, includeLocked: true);
        });
    }

    /// Vault reset (forgotten password / lost key): permanently deletes every locked clip without the key.
    /// The app must confirm with the user first. Returns the number of clips deleted.
    public int PurgeLockedClips()
    {
        var n = Mutate(() =>
        {
            var count = _db.Run("DELETE FROM Main WHERE isLocked = 1");
            _db.Run("DELETE FROM Data WHERE lParentID NOT IN (SELECT lID FROM Main)");
            CleanCopyBuffers();
            return count;
        });
        Locked(CheckpointQuietly);
        return n;
    }

    // MARK: - account sync metadata (additive columns; see Migrate)

    /// Marks a clip "never leaves this device" (captured with CanUploadToCloudClipboard = 0). Metadata only: does not
    /// raise Changed and does not change folder sync, which keeps its 2.0.x behaviour.
    public void SetNoCloud(long id, bool noCloud) => Locked(() => { _db.Run("UPDATE Main SET NoCloud = ? WHERE lID = ?", noCloud, id); });

    /// Account-sync state of a clip, or null when the row doesn't exist.
    public ClipSyncMeta? SyncMeta(long id) => Locked(() =>
    {
        using var r = _db.Query("SELECT NoCloud, SyncState, SyncItemId FROM Main WHERE lID = ?", id);
        if (!r.Read()) return (ClipSyncMeta?)null;
        return new ClipSyncMeta(SqliteDb.Long(r, 0) != 0, (ClipSyncState)Math.Clamp(SqliteDb.Long(r, 1), 0, 3),
            r.IsDBNull(2) ? null : SqliteDb.Text(r, 2));
    });

    /// Records the account-sync state (and the item id for sent / received clips). Metadata only: no Changed event.
    public void SetSyncState(long id, ClipSyncState state, string? itemId) =>
        Locked(() => { _db.Run("UPDATE Main SET SyncState = ?, SyncItemId = ? WHERE lID = ?", (long)state, itemId, id); });

    /// Local clip carrying an account-sync item id (sent or received), or null.
    public long? ClipIdForSyncItem(string itemId) => Locked(() =>
        _db.ScalarLong("SELECT lID FROM Main WHERE SyncItemId = ? AND bIsGroup = 0 ORDER BY lID LIMIT 1", itemId));

    /// Ids of non-group clips with id > afterId, oldest first (account-sync outbound scan).
    public IReadOnlyList<long> ClipIdsAfter(long afterId, int limit = 0) => Locked(() =>
    {
        var list = new List<long>();
        using var r = _db.Query("SELECT lID FROM Main WHERE bIsGroup = 0 AND lID > ? ORDER BY lID LIMIT ?", afterId, limit > 0 ? limit : -1L);
        while (r.Read()) list.Add(SqliteDb.Long(r, 0));
        return (IReadOnlyList<long>)list;
    });

    /// Highest clip row id (0 when empty).
    public long MaxClipId() => Locked(() => _db.ScalarLong("SELECT MAX(lID) FROM Main") ?? 0);

    // MARK: - test hooks

    /// Raw `Main.mText` / `Data.ooData` access for tests (verifies plaintext never lingers).
    internal string RawText(long id) => Locked(() =>
    {
        using var r = _db.Query("SELECT mText FROM Main WHERE lID = ?", id);
        return r.Read() ? SqliteDb.Text(r, 0) : "";
    });

    internal long? RawScalar(string constantSql) => Locked(() => _db.ScalarLong(constantSql));

    internal byte[] RawBlob(string constantSql) => Locked(() =>
    {
        using var r = _db.Query(constantSql);
        return r.Read() ? SqliteDb.Blob(r, 0) : [];
    });
}
