// Options, reason codes, rejection errors and the path audit of the history import (HistoryImport).
// Every default is the safe one: custom formats off, bounded rows / bytes / images, short busy timeout.
using System.Collections.Concurrent;

namespace ClipFox.Core;

/// Settings of one history import. The defaults are safe; callers opt in to more.
public sealed class ImportOptions
{
    /// Keep registered / custom clipboard formats (same rules as the "Keep all formats" capture setting). Off by default.
    public bool KeepCustomFormats { get; set; }
    /// The user's excluded-format patterns (wildcards, as for capture); applied when custom formats are kept.
    public IReadOnlyList<string>? ExcludedFormats { get; set; }
    /// Checked per row and between blob reads / image conversions; a cancelled import keeps what it already added.
    public CancellationToken CancellationToken { get; set; }

    /// Clips (non-group rows) read from the source; the rest are counted as "row-cap".
    public int MaxRows { get; set; } = 100_000;
    /// Groups read from the source (more are ignored; their clips go to the top level).
    public int MaxGroups { get; set; } = 10_000;
    /// One stored format larger than this is skipped (never above HistoryImport.MaxImportFormatBytes).
    public int MaxFormatBytes { get; set; } = HistoryImport.MaxImportFormatBytes;
    /// Bytes read from the source per run (format blobs + description / quick-paste characters). When reached the
    /// import stops; the remaining rows are counted as "byte-cap".
    public long MaxTotalBytes { get; set; } = 1L << 30;
    /// Bytes read for one clip (all its formats); a format that would go over is skipped as "blob-too-large".
    public long MaxClipBytes { get; set; } = 2L * HistoryImport.MaxImportFormatBytes;
    /// Format rows read per clip; extra rows are counted as "too-many-formats".
    public int MaxFormatsPerClip { get; set; } = 32;
    /// Largest image (width × height) converted from a DIB; bigger ones are skipped as "image-too-large" before any
    /// pixel buffer is allocated (never above DibCodec.MaxPixels).
    public long MaxImagePixels { get; set; } = 50_000_000;
    /// How long to wait when another program holds a lock on the source (clamped to 1–2 seconds).
    public TimeSpan BusyTimeout { get; set; } = TimeSpan.FromSeconds(2);

    internal int EffectiveFormatBytes => Math.Clamp(MaxFormatBytes, 0, HistoryImport.MaxImportFormatBytes);
    internal long EffectiveImagePixels => Math.Clamp(MaxImagePixels, 1, DibCodec.MaxPixels);
    internal int BusyTimeoutSeconds => (int)Math.Clamp(Math.Ceiling(BusyTimeout.TotalSeconds), 1, 2);
}

/// Reason names of skipped clips / formats (ImportSummary.SkippedByReason, FormatsSkippedByReason). Stable strings.
public static class ImportSkipReasons
{
    public const string NoUsableFormat = "no-usable-format";
    public const string LockedClip = "locked-clip";
    public const string UndecodableImage = "undecodable-image";
    public const string ImageTooLarge = "image-too-large";
    public const string BlobTooLarge = "blob-too-large";
    public const string MalformedFileList = "malformed-file-list";
    public const string UnsupportedFormat = "unsupported-format";
    public const string CustomFormatDisabled = "custom-format-disabled";
    public const string ExcludedFormat = "excluded-format";
    public const string CustomCap = "custom-cap";
    public const string TooManyFormats = "too-many-formats";
    public const string Redundant = "redundant";
    public const string Malformed = "malformed";
    public const string RowCap = "row-cap";
    public const string ByteCap = "byte-cap";
    public const string Cancelled = "cancelled";
    public const string SourceBusy = "source-busy";

    /// Order in which a clip that ended with no format picks its reason (most specific first).
    internal static readonly string[] ClipPriority =
    [
        LockedClip, ImageTooLarge, UndecodableImage, MalformedFileList, BlobTooLarge, CustomCap, ExcludedFormat,
        CustomFormatDisabled, UnsupportedFormat, Malformed, TooManyFormats, Redundant,
    ];
}

/// Why a file was refused before anything was imported.
public enum ImportRejectReason { NotSqlite, AccessDatabase, NotClipboardHistory, Corrupt, Busy, InUse, NeedsRecovery }

/// The chosen file can't be imported. The message is fixed per reason: it never contains clip content or the path.
/// (InvalidDataException is sealed; a Main / Data that is a view still throws a plain InvalidDataException, as before.)
public sealed class ImportRejectedException : Exception
{
    public ImportRejectReason Reason { get; }
    /// SQLite result code that caused the rejection, when there was one (diagnostics only).
    public int? SqliteErrorCode { get; }

    public ImportRejectedException(ImportRejectReason reason, int? sqliteErrorCode = null) : base(MessageFor(reason))
    {
        Reason = reason;
        SqliteErrorCode = sqliteErrorCode;
    }

    public static string MessageFor(ImportRejectReason reason) => reason switch
    {
        ImportRejectReason.NotSqlite => "The chosen file is not a clipboard history database (it is empty or not a SQLite file).",
        ImportRejectReason.AccessDatabase => "This is an older Access-format history file (.mdb). Only the SQLite history database (.db) can be imported.",
        ImportRejectReason.NotClipboardHistory => "The chosen database is not a supported clipboard history (its Main and Data tables are missing or different).",
        ImportRejectReason.Corrupt => "The history database is damaged and can't be read.",
        ImportRejectReason.Busy => "The history database is locked or busy. Close the other clipboard manager and try again.",
        ImportRejectReason.InUse => "The history database is in use and can't be opened read-only. Close the other clipboard manager and try again.",
        ImportRejectReason.NeedsRecovery => "The history database has an unfinished write. Start and close the other clipboard manager once, then try again.",
        _ => "The chosen file can't be imported.",
    };
}

/// Last paths the importer opened (test guard: no test may ever reach another app's real data). Paths only, in memory.
internal static class ImportPathAudit
{
    internal const int Capacity = 64;
    private static readonly ConcurrentQueue<string> Paths = new();

    internal static void Record(string path)
    {
        Paths.Enqueue(path);
        while (Paths.Count > Capacity && Paths.TryDequeue(out _)) { }
    }

    internal static IReadOnlyList<string> Snapshot() => Paths.ToArray();
}
