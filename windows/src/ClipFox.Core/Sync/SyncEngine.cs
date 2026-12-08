// Folder-based, end-to-end-encrypted clip sync and backup. Port of SyncEngine (macOS, docs/kb/sync.md).
//
// Each device writes only device-<UUID>.dmsync in the sync folder and additively merges every other device's file
// (content-hash index, tombstones for clips deleted here, never deletes). Pure logic: no network, no provider API.
// Thread-safe (operations are serialised with a lock); call from a background thread — PBKDF2, hashing and
// compression are slow.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core;

internal sealed class SyncImportedEntry
{
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("crc")] public long Crc { get; set; }
}

internal sealed class SyncCacheEntry
{
    [JsonPropertyName("crc")] public long Crc { get; set; }
    [JsonPropertyName("date")] public double Date { get; set; }
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
}

internal sealed class SyncIndexFile
{
    [JsonPropertyName("index")] public Dictionary<string, long> Index { get; set; } = new();                 // content hash -> local clip id
    [JsonPropertyName("imported")] public Dictionary<string, SyncImportedEntry> Imported { get; set; } = new(); // local id -> declared hash + crc
    [JsonPropertyName("cache")] public Dictionary<string, SyncCacheEntry> Cache { get; set; } = new();       // local id -> hash cache by crc/date
    [JsonPropertyName("lastPushDigest")] public string? LastPushDigest { get; set; }
    [JsonPropertyName("lastPushCount")] public int? LastPushCount { get; set; }
}

internal sealed class SyncTombstoneFile
{
    [JsonPropertyName("tombstones")] public Dictionary<string, double> Tombstones { get; set; } = new();     // content hash -> unix time it vanished
}

public sealed class SyncEngine
{
    public const string IndexFileName = "sync-index.json";
    public const string TombstoneFileName = "sync-tombstones.json";
    private const long MaxStateFileBytes = 64 * 1024 * 1024;

    public ClipStore Store { get; }
    public SyncOptions Options { get; }
    public string DeviceId { get; }

    private readonly string? _indexPath;
    private readonly string? _tombstonePath;
    private readonly object _lock = new();
    private SyncIndexFile _st;
    private SyncTombstoneFile _tomb;
    private readonly byte[] _salt = SyncUtil.Random(16);

    private sealed record Seen(DateTimeOffset Modified, long Size, string PassKey, DateTimeOffset? RetryAt, SyncDeviceInfo Info);
    private readonly Dictionary<string, Seen> _seen = new();

    public SyncEngine(ClipStore store, SyncOptions options)
    {
        Store = store;
        Options = options;
        DeviceId = Guid.TryParseExact(options.DeviceId ?? "", "D", out var g) ? g.ToString("D").ToUpperInvariant() : (options.DeviceId ?? "").ToUpperInvariant();
        if (options.StateDirectory is { } dir)
        {
            _indexPath = Path.Combine(dir, IndexFileName);
            _tombstonePath = Path.Combine(dir, TombstoneFileName);
        }
        _st = LoadState<SyncIndexFile>(_indexPath) ?? new SyncIndexFile();
        _tomb = LoadState<SyncTombstoneFile>(_tombstonePath) ?? new SyncTombstoneFile();
    }

    // MARK: state IO

    private static T? LoadState<T>(string? path) where T : class
    {
        try
        {
            if (path is null || !File.Exists(path) || new FileInfo(path).Length > MaxStateFileBytes) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void SaveState<T>(T value, string? path)
    {
        if (path is null) return;
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(dir)) ClipStore.CreatePrivateDirectory(dir);
            var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(value));
            ClipStore.RestrictToUser(tmp, false);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void SaveState()
    {
        SaveState(_st, _indexPath);
        SaveState(_tomb, _tombstonePath);
    }

    /// Forget which remote files were already read (call when the passphrase or folder changes).
    public void ResetSeen() { lock (_lock) _seen.Clear(); }

    // MARK: static codec API (contract)

    /// Decrypts and validates a .dmsync file (throws SyncException).
    public static SyncSnapshot Decode(byte[] file, string passphrase) => SyncCodec.Open(file, passphrase);

    /// Encrypts a snapshot with the default 600 000 PBKDF2 iterations (throws SyncException).
    public static byte[] Encode(SyncSnapshot s, string passphrase) => SyncCodec.Seal(s, passphrase);

    public static byte[] Encode(SyncSnapshot s, string passphrase, int iterations) => SyncCodec.Seal(s, passphrase, iterations);

    // MARK: local scan

    private readonly record struct Local(Clip Clip, string Hash);

    private static double Unix(DateTimeOffset d) => d.ToUnixTimeSeconds();
    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

    /// Hashes local clips (cached), maintains the hash→id index and records tombstones for clips that vanished.
    private List<Local> Scan(DateTimeOffset now)
    {
        var all = Store.Clips(new ClipFilter { ParentId = null, ShowAllClipsInMainList = true, ShowGroupsInMainList = false, Limit = 0 });
        var present = all.Select(c => c.Id).ToHashSet();
        var t = Unix(now);
        foreach (var (hash, id) in _st.Index.ToList())
        {
            if (present.Contains(id)) continue;
            if (Store.Clip(id) is null)
            {
                _tomb.Tombstones[hash] = t;
                _st.Index.Remove(hash);
                _st.Imported.Remove(Key(id));
                _st.Cache.Remove(Key(id));
            }
        }
        var locals = new List<Local>();
        foreach (var c in all)
            if (!c.IsLocked && c.SourceApp != "copybuffer") locals.Add(new Local(c, HashFor(c)));
        var presentKeys = present.Select(Key).ToHashSet();
        if (_st.Cache.Count > present.Count) _st.Cache = _st.Cache.Where(kv => presentKeys.Contains(kv.Key)).ToDictionary();
        if (_st.Imported.Count > present.Count) _st.Imported = _st.Imported.Where(kv => presentKeys.Contains(kv.Key)).ToDictionary();
        foreach (var l in locals)
        {
            if (!(_st.Index.TryGetValue(l.Hash, out var id) && present.Contains(id))) _st.Index[l.Hash] = l.Clip.Id;
            _tomb.Tombstones.Remove(l.Hash);
        }
        _tomb.Tombstones = _tomb.Tombstones.Where(kv => t - kv.Value <= SyncLimits.TombstoneTtlSeconds).ToDictionary();
        SaveState();
        locals.Sort((a, b) => a.Clip.Date != b.Clip.Date ? b.Clip.Date.CompareTo(a.Clip.Date) : b.Clip.Id.CompareTo(a.Clip.Id));
        var seenHashes = new HashSet<string>();
        return locals.Where(l => seenHashes.Add(l.Hash)).ToList();
    }

    private string HashFor(Clip c)
    {
        var key = Key(c.Id);
        if (_st.Imported.TryGetValue(key, out var imp) && imp.Crc == c.Crc) return imp.Hash;
        if (_st.Cache.TryGetValue(key, out var e) && e.Crc == c.Crc && e.Date == Unix(c.Date)) return e.Hash;
        var h = SyncHash.ContentHash(Store.Formats(c.Id));
        _st.Cache[key] = new SyncCacheEntry { Crc = c.Crc, Date = Unix(c.Date), Hash = h };
        return h;
    }

    // MARK: snapshot

    private sealed record Item(Clip Clip, string Hash, HashSet<string> Types);
    private sealed record Plan(List<Item> Items, List<Clip> Groups, string Digest);

    /// Clipboard types that reference files on one machine (or promise them). Never exported and never imported.
    internal static readonly HashSet<string> FileReferenceTypes =
    [
        ClipTypes.FileUrl, "NSFilenamesPboardType", "com.apple.pasteboard.promised-file-url",
        "com.apple.pasteboard.promised-file-content-type", "com.apple.NSFilePromiseItemMetaData",
        "com.apple.pasteboard.promised-suggested-file-name", ClipTypes.InternalMarker,
    ];

    internal static bool Includes(string type, int size, SyncOptions o)
    {
        // Windows-only custom formats and capture metadata (ClipTypes.IsLocalOnly) never leave this PC.
        if (!SyncUti.IsValid(type) || FileReferenceTypes.Contains(type) || ClipTypes.IsLocalOnly(type) || size <= 0 || size > Math.Min(o.PerFormatBytes, SyncLimits.MaxFormatBytes)) return false;
        if (!o.IncludeImages && (ClipTypes.ImageTypes.Contains(type) || type == ClipTypes.Pdf)) return false;
        if (!o.IncludeRichFormats && (ClipTypes.RichTextTypes.Contains(type) || type == "Apple Web Archive pasteboard type")) return false;
        return true;
    }

    private Plan MakePlan(SyncOptions o, DateTimeOffset now)
    {
        var locals = Scan(now);
        var groups = Store.Groups().Where(g => !g.IsLocked).Take(SyncLimits.MaxGroups).ToList();
        var items = new List<Item>();
        long total = 0;
        var maxClips = Math.Min(o.MaxClips, SyncLimits.MaxClips);
        foreach (var l in locals)
        {
            if (items.Count >= maxClips) break;
            var kept = Store.FormatTypes(l.Clip.Id).Where(f => Includes(f.Type, f.Size, o)).ToList();
            if (kept.Count == 0) continue;
            var bytes = kept.Sum(k => (long)k.Size);
            if (total + bytes > o.MaxTotalBytes) continue;
            total += bytes;
            items.Add(new Item(l.Clip, l.Hash, kept.Select(k => k.Type).ToHashSet()));
        }
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string s) { h.AppendData(Encoding.UTF8.GetBytes(s)); h.AppendData([10]); }
        Add(o.Digest());
        foreach (var g in groups.OrderBy(g => g.Id)) Add(string.Create(CultureInfo.InvariantCulture, $"g|{g.Id}|{g.Text}|{g.ParentId}"));
        foreach (var i in items)
        {
            var c = i.Clip;
            Add(string.Create(CultureInfo.InvariantCulture,
                $"c|{i.Hash}|{c.Date.ToUnixTimeSeconds()}|{c.LastPasteDate.ToUnixTimeSeconds()}|{(c.DontAutoDelete ? "true" : "false")}|{c.ParentId}|{StickyFlags(c)}|{c.Text}|{c.QuickPasteText}"));
            Add(string.Join(",", i.Types.OrderBy(x => x, StringComparer.Ordinal)));
        }
        return new Plan(items, groups, SyncUtil.Hex(h.GetHashAndReset()));
    }

    internal static string StickyFlags(Clip c)
    {
        var v = c.ParentId == ClipConstants.TopLevelParent ? c.StickyClipOrder : c.StickyClipGroupOrder;
        if (v == ClipConstants.StickySentinel) return "-";
        return v > 0 ? "T" : "L";
    }

    /// Digest of what would be pushed (metadata only). Equal digests mean the file need not be rewritten.
    public string CurrentDigest(DateTimeOffset? now = null)
    {
        lock (_lock) return MakePlan(Options, now ?? DateTimeOffset.UtcNow).Digest;
    }

    /// Builds this device's snapshot: unlocked clips, newest first, within the size caps.
    public SyncSnapshot MakeSnapshot(DateTimeOffset? now = null, SyncOptions? options = null)
    {
        var o = options ?? Options;
        lock (_lock) return SnapshotLocked(o.DeviceName, o, now ?? DateTimeOffset.UtcNow).Snapshot;
    }

    private (SyncSnapshot Snapshot, string Digest) SnapshotLocked(string deviceName, SyncOptions o, DateTimeOffset now)
    {
        var p = MakePlan(o, now);
        var snap = new SyncSnapshot
        {
            DeviceId = DeviceId,
            DeviceName = SyncUtil.CleanText(deviceName ?? "", SyncLimits.MaxDeviceNameChars, keepNewlines: false),
            CreatedAt = now.ToUnixTimeMilliseconds() / 1000.0,
        };
        var groupIds = p.Groups.Select(g => g.Id).ToHashSet();
        string Uid(long id) => "g" + id.ToString(CultureInfo.InvariantCulture);
        snap.Groups = p.Groups.Select(g => new SyncGroup(Uid(g.Id), g.Text, groupIds.Contains(g.ParentId) ? Uid(g.ParentId) : null)).ToList();
        foreach (var item in p.Items)
        {
            var c = item.Clip;
            // Re-checked atomically: a clip locked since the plan listed it would otherwise be read back as plaintext.
            if (Store.UnlockedFormats(c.Id) is not { } stored) continue;
            var formats = stored.Where(f => item.Types.Contains(f.Type) && Includes(f.Type, f.Data.Length, o))
                .Select(f => new SyncFormat(f.Type, f.Data)).ToList();
            if (formats.Count == 0) continue;
            var flags = StickyFlags(c);
            snap.Clips.Add(new SyncClip
            {
                ContentHash = item.Hash,
                Date = Unix(c.Date),
                LastPasteDate = Unix(c.LastPasteDate),
                Description = c.Text,
                QuickPasteText = c.QuickPasteText,
                NeverAutoDelete = c.DontAutoDelete,
                StickyTop = flags == "T",
                StickyLast = flags == "L",
                GroupUid = groupIds.Contains(c.ParentId) ? Uid(c.ParentId) : null,
                Formats = formats,
            });
        }
        return (snap, p.Digest);
    }

    // MARK: merge

    /// Additively imports clips whose content hash this device doesn't have (and hasn't tombstoned). Idempotent.
    /// Groups are matched by name under the same parent (created only when needed). Never deletes.
    public MergeSummary Merge(SyncSnapshot snapshot, bool honourTombstones = true, int? maxNewClips = null, DateTimeOffset? now = null)
    {
        var t = now ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            var snap = SyncValidator.Sanitize(snapshot, t);
            return MergeLocked(snap, honourTombstones, maxNewClips, t);
        }
    }

    private MergeSummary MergeLocked(SyncSnapshot snap, bool honourTombstones, int? maxNewClips, DateTimeOffset now)
    {
        Scan(now);   // index every local clip first (incl. ones added since the last scan)
        var summary = new MergeSummary();
        try
        {
            var groupsByUid = new Dictionary<string, SyncGroup>(StringComparer.Ordinal);
            foreach (var g in snap.Groups) groupsByUid.TryAdd(g.Uid, g);
            var localGroups = Store.Groups().ToList();
            var resolved = new Dictionary<string, long>(StringComparer.Ordinal);
            long Resolve(string uid, int depth = 0)
            {
                if (resolved.TryGetValue(uid, out var r)) return r;
                if (depth > SyncLimits.MaxGroupDepth || !groupsByUid.TryGetValue(uid, out var g)) return ClipConstants.TopLevelParent;
                var parent = g.ParentUid is { } pu ? Resolve(pu, depth + 1) : ClipConstants.TopLevelParent;
                long id;
                if (localGroups.FirstOrDefault(x => x.ParentId == parent && x.Text == g.Name) is { } existing) id = existing.Id;
                else
                {
                    id = Store.CreateGroup(g.Name, parent);
                    if (Store.Clip(id) is { } c) localGroups.Add(c);
                    summary.GroupsCreated++;
                }
                resolved[uid] = id;
                return id;
            }

            // chronological placement among existing clips (by clipOrder, descending)
            var order = Store.Clips(new ClipFilter { Limit = 0 })
                .Select(c => (Date: Unix(c.Date), Order: c.ClipOrder)).OrderByDescending(x => x.Order).ToList();

            var candidates = snap.Clips.OrderByDescending(c => c.Date).ToList();
            var newCount = 0;
            foreach (var sc in candidates)
            {
                if (_st.Index.ContainsKey(sc.ContentHash)) { summary.AlreadyPresent++; continue; }
                if (honourTombstones && _tomb.Tombstones.ContainsKey(sc.ContentHash)) { summary.Tombstoned++; continue; }
                if (maxNewClips is { } cap && newCount >= cap) { summary.Limited++; continue; }
                var formats = sc.Formats.Where(f => !FileReferenceTypes.Contains(f.Type) && !ClipTypes.IsLocalOnly(f.Type)).Select(f => new ClipFormat(f.Type, f.Data)).ToList();
                if (formats.Count == 0) continue;
                var parent = sc.GroupUid is { } gu ? Resolve(gu) : ClipConstants.TopLevelParent;
                var opts = new AddOptions { AllowDuplicates = true, AllowBackToBackDuplicates = true, MakeTopSticky = sc.StickyTop, MakeLastSticky = sc.StickyLast };
                var result = Store.AddClip(formats, sc.Description, "", parent, opts);
                if (result.Kind != AddResultKind.Inserted || Store.Clip(result.Id) is not { } clip) continue;
                var id = result.Id;
                clip.Date = ClipStore.FromSeconds((long)Math.Floor(sc.Date));
                clip.LastPasteDate = ClipStore.FromSeconds((long)Math.Floor(sc.LastPasteDate));
                clip.DontAutoDelete = sc.NeverAutoDelete;
                clip.QuickPasteText = sc.QuickPasteText;
                // slot the clip in by date instead of on top
                var p = order.FindIndex(x => x.Date <= sc.Date);
                if (p < 0) p = order.Count;
                if (p > 0)
                {
                    var upper = order[p - 1].Order;
                    if (p < order.Count)
                    {
                        var lower = order[p].Order;
                        if (upper - lower > 1e-6) clip.ClipOrder = (upper + lower) / 2; else p = 0;
                    }
                    else clip.ClipOrder = upper - 1;
                }
                order.Insert(p, (sc.Date, clip.ClipOrder));
                if (parent == ClipConstants.TopLevelParent) clip.ClipGroupOrder = clip.ClipOrder;
                Store.Update(clip);
                _st.Index[sc.ContentHash] = id;
                _st.Imported[Key(id)] = new SyncImportedEntry { Hash = sc.ContentHash, Crc = clip.Crc };
                summary.Imported++;
                newCount++;
            }
            return summary;
        }
        finally { SaveState(); }
    }

    /// Local clip id indexed for a content hash (used by account sync after a merge); null when unknown or deleted.
    internal long? LocalIdForHash(string hash)
    {
        lock (_lock) return _st.Index.TryGetValue(hash, out var id) && Store.Clip(id) is not null ? id : null;
    }

    // MARK: folder runs

    /// True when a remote device file changed (cheap: stat only).
    public bool HasRemoteChanges(SyncFolder folder)
    {
        lock (_lock)
        {
            foreach (var f in folder.DeviceFiles().Where(f => f.DeviceId != DeviceId))
            {
                if (!_seen.TryGetValue(f.Name, out var s)) return true;
                if (s.Modified != f.Modified || s.Size != f.Size) return true;
            }
            return false;
        }
    }

    /// One sync pass on the cloud folder the user picked (contract API): resolves the sync sub-folder ("ClipFox Sync",
    /// created when missing; see SyncFolder.Open for the legacy-name rename), pulls (merges) changed remote files, pushes this
    /// device's snapshot, writes the optional daily backup. Never throws; problems are reported in the result.
    public SyncResult SyncNow(string folder, string passphrase) => SyncNow(folder, passphrase, DateTimeOffset.UtcNow);

    public SyncResult SyncNow(string folder, string passphrase, DateTimeOffset now)
    {
        SyncFolder f;
        try { f = SyncFolder.Open(folder); }
        catch (SyncException e) { return new SyncResult { HardError = e.Message }; }
        return Run(f, passphrase, now);
    }

    public SyncResult Run(SyncFolder folder, string passphrase, DateTimeOffset? nowOpt = null)
    {
        var now = nowOpt ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            var o = Options;
            var rep = new SyncResult();
            if (passphrase is null || SyncUtil.CharacterCount(passphrase) < SyncLimits.MinPassphraseLength)
            {
                rep.HardError = new SyncException(SyncException.Reason.PassphraseTooShort).Message;
                return rep;
            }
            var pk = SyncKdf.PassKey(passphrase);
            var ownName = SyncFolder.DeviceFileName(DeviceId);

            // pull
            var infos = new List<SyncDeviceInfo>();
            if (o.Pull != SyncPullMode.None)
            {
                var budget = o.MaxNewClips;
                foreach (var f in folder.DeviceFiles().Where(f => f.DeviceId != DeviceId))
                {
                    if (o.Pull == SyncPullMode.ChangedOnly && _seen.TryGetValue(f.Name, out var s) && s.Modified == f.Modified && s.Size == f.Size &&
                        s.PassKey == pk && (s.RetryAt is not { } ra || now < ra))
                    {
                        infos.Add(s.Info.Copy());
                        continue;
                    }
                    var info = new SyncDeviceInfo { FileName = f.Name, DeviceId = f.DeviceId, Modified = f.Modified, SizeBytes = f.Size, Status = SyncDeviceInfo.DeviceStatus.Unreadable };
                    DateTimeOffset? retryAt = null;
                    try
                    {
                        var data = SyncFolder.ReadLimited(f.FullPath);
                        var snap = SyncCodec.Open(data, passphrase, now: now);
                        if (!string.Equals(snap.DeviceId, f.DeviceId, StringComparison.OrdinalIgnoreCase)) throw new SyncException(SyncException.Reason.Malformed, "device mismatch");
                        info.DeviceName = snap.DeviceName.Length == 0 ? null : snap.DeviceName;
                        info.ClipCount = snap.Clips.Count;
                        info.Status = SyncDeviceInfo.DeviceStatus.Ok;
                        var m = MergeLocked(snap, true, budget, now);
                        if (budget is { } b) budget = Math.Max(0, b - m.Imported);
                        rep.Merge.Imported += m.Imported; rep.Merge.AlreadyPresent += m.AlreadyPresent;
                        rep.Merge.Tombstoned += m.Tombstoned; rep.Merge.Limited += m.Limited; rep.Merge.GroupsCreated += m.GroupsCreated;
                    }
                    catch (SyncException e) when (e.Kind == SyncException.Reason.WrongPassphraseOrCorrupt)
                    {
                        info.Status = SyncDeviceInfo.DeviceStatus.WrongPassphrase;
                        retryAt = now.AddSeconds(300);
                        rep.Warnings.Add($"{f.Name}: wrong passphrase or damaged file");
                    }
                    catch (Exception e) when (e is SyncException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        info.Status = SyncDeviceInfo.DeviceStatus.Unreadable;
                        retryAt = now.AddSeconds(300);
                        rep.Warnings.Add($"{f.Name}: {(e is SyncException se ? se.Message : "unreadable")}");
                    }
                    _seen[f.Name] = new Seen(f.Modified, f.Size, pk, retryAt, info.Copy());
                    infos.Add(info);
                }
            }

            // push
            SyncDeviceInfo? ownInfo = null;
            if (o.Push)
            {
                try
                {
                    var digest = MakePlan(o, now).Digest;
                    var ownFile = folder.DeviceFiles().FirstOrDefault(f => f.Name == ownName);
                    if (digest == _st.LastPushDigest && ownFile is not null)
                    {
                        rep.PushSkippedUnchanged = true;
                        ownInfo = new SyncDeviceInfo { FileName = ownName, DeviceId = DeviceId, DeviceName = o.DeviceName, Modified = ownFile.Modified,
                            SizeBytes = ownFile.Size, ClipCount = _st.LastPushCount, Status = SyncDeviceInfo.DeviceStatus.ThisDevice };
                    }
                    else
                    {
                        var (snap, d) = SnapshotLocked(o.DeviceName, o, now);
                        var blob = SyncCodec.Seal(snap, passphrase, o.Iterations, _salt);
                        folder.Write(blob, ownName);
                        _st.LastPushDigest = d;
                        _st.LastPushCount = snap.Clips.Count;
                        SaveState();
                        rep.Pushed = true;
                        ownInfo = new SyncDeviceInfo { FileName = ownName, DeviceId = DeviceId, DeviceName = o.DeviceName, Modified = now,
                            SizeBytes = blob.Length, ClipCount = snap.Clips.Count, Status = SyncDeviceInfo.DeviceStatus.ThisDevice };
                    }
                }
                catch (Exception e) when (e is SyncException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    rep.HardError = e is SyncException se ? se.Message : "Could not write the snapshot.";
                }
            }
            if (ownInfo is null && folder.DeviceFiles().FirstOrDefault(f => f.Name == ownName) is { } own)
                ownInfo = new SyncDeviceInfo { FileName = ownName, DeviceId = DeviceId, DeviceName = o.DeviceName, Modified = own.Modified,
                    SizeBytes = own.Size, ClipCount = _st.LastPushCount, Status = SyncDeviceInfo.DeviceStatus.ThisDevice };

            // backup
            if (o.BackupKeep is { } keep && rep.HardError is null)
            {
                try { rep.BackupFile = BackupLocked(folder, passphrase, keep, now); }
                catch (Exception e) when (e is SyncException or IOException or UnauthorizedAccessException)
                { rep.Warnings.Add("Backup failed: " + (e is SyncException se ? se.Message : "unknown error")); }
            }

            var devices = (ownInfo is null ? new List<SyncDeviceInfo>() : [ownInfo]).Concat(infos).ToList();
            devices.Sort((a, b) => a.IsThisDevice != b.IsThisDevice ? (a.IsThisDevice ? -1 : 1)
                : string.CompareOrdinal(a.DeviceName ?? a.FileName, b.DeviceName ?? b.FileName));
            rep.Devices = devices;
            return rep;
        }
    }

    // MARK: backups

    internal static string BackupSafeName(string n)
    {
        var sb = new StringBuilder();
        foreach (var r in (n ?? "").EnumerateRunes())
        {
            if (sb.Length >= 40) break;
            var ok = r.IsAscii && (Rune.IsLetter(r) || Rune.IsDigit(r)) || r.Value is '-' or '_';
            sb.Append(ok ? (char)r.Value : '-');
        }
        return sb.Length == 0 ? "PC" : sb.ToString();
    }

    internal static string BackupName(DateTimeOffset date, string deviceName) =>
        "backup-" + date.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-" + BackupSafeName(deviceName) + ".dmsync";

    /// Writes today's rolling backup if it doesn't exist yet and prunes this device's old ones. Returns the new file name.
    public string? Backup(SyncFolder folder, string passphrase, int keep, DateTimeOffset? now = null)
    {
        lock (_lock) return BackupLocked(folder, passphrase, keep, now ?? DateTimeOffset.UtcNow);
    }

    private string? BackupLocked(SyncFolder folder, string passphrase, int keep, DateTimeOffset now)
    {
        var name = BackupName(now, Options.DeviceName);
        string? written = null;
        if (!File.Exists(Path.Combine(folder.Path, name)))
        {
            var (snap, _) = SnapshotLocked(Options.DeviceName, Options, now);
            folder.Write(SyncCodec.Seal(snap, passphrase, Options.Iterations, _salt), name);
            written = name;
        }
        // prune: this device's backups only, newest `keep` stay
        var suffix = "-" + BackupSafeName(Options.DeviceName) + ".dmsync";
        var names = Directory.EnumerateFiles(folder.Path).Select(Path.GetFileName).OfType<string>()
            .Where(x => x.StartsWith("backup-", StringComparison.Ordinal) && x.EndsWith(suffix, StringComparison.Ordinal) &&
                        x.Length == "backup-yyyy-MM-dd".Length + suffix.Length)
            .OrderByDescending(x => x, StringComparer.Ordinal).ToList();
        foreach (var old in names.Skip(Math.Max(1, keep)))
        {
            try { File.Delete(Path.Combine(folder.Path, old)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return written;
    }

    // MARK: restore

    /// Merges a .dmsync file chosen by the user (a backup or another device's file). Tombstones are ignored on purpose.
    public MergeSummary Restore(string filePath, string passphrase, DateTimeOffset? now = null)
    {
        var t = now ?? DateTimeOffset.UtcNow;
        var data = SyncFolder.ReadLimited(filePath);
        var snap = SyncCodec.Open(data, passphrase, now: t);
        lock (_lock) return MergeLocked(snap, false, null, t);
    }
}
