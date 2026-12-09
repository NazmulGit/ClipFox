// Decisions of a user-started history import, kept out of the App so they can be tested without a window:
// which ImportOptions the user's choices produce, which texts the dialogs show, and which path-free message a failure
// gets. The App (App.xaml.cs OfferHistoryImport) is a thin shell: it shows the texts, reads the check box, owns the
// CancellationTokenSource behind the Cancel button, and calls Run / FailureMessage.
// Design note: the custom-format opt-in is asked at import time and starts unchecked. It does NOT follow the live
// "Keep all clipboard formats" setting: that setting governs what future copies keep, while an import pulls in years
// of another app's private format data at once, so it needs its own explicit yes (docs/kb/rich-formats.md, D02).
namespace ClipFox.Core;

/// What the user chose in the import dialog.
public readonly record struct ImportChoice(bool KeepCustomFormats);

public static class ImportPlan
{
    /// Check box in the import dialog. Starts unchecked (CustomFormatsOptInDefault).
    public const string CustomFormatsOptInLabel = "Also keep custom clipboard formats (local only, never synced)";
    /// Initial state of the check box: never pre-checked, whatever the capture settings say.
    public const bool CustomFormatsOptInDefault = false;
    /// Explanation under the check box.
    public const string CustomFormatsOptInHint =
        "App-specific data stored next to text and images (for example a design tool's own object format), byte for byte. " +
        "It stays on this PC: it is never synced, exported or shared. Privacy markers, password-manager formats and the " +
        "formats in \"Never keep these formats\" are skipped either way.";

    public const string ConfirmTitle = "Import your history from another clipboard manager?";
    public const string ConfirmFoundMessage =
        "ClipFox found another clipboard manager's history on this PC. Import its clips and groups into ClipFox? The other app's data isn't changed.";
    public const string ConfirmChosenMessage =
        "Import the clips and groups of the chosen history database into ClipFox? The other app's data isn't changed.";
    public const string ProgressTitle = "Importing clipboard history";
    public const string ProgressMessage = "Importing clipboard history… Clips imported before you cancel are kept.";
    public const string CancelLabel = "Cancel";
    public const string ResultTitle = "Import finished";
    public const string FailureTitle = "Import failed";

    public const string NotFoundMessage = "The history database was not found. Choose its file in Settings › General › Import.";
    public const string UnsupportedLayoutMessage = "The chosen database is not a supported clipboard history (its Main or Data table is not a real table).";
    public const string GenericFailureMessage =
        "The database couldn't be imported. If the other clipboard manager is running, close it and try again from Settings › General.";

    /// The options of one import: the custom-format opt-in exactly as the user chose it, the user's excluded-format list
    /// (a snapshot: the same list live capture uses; editing the setting later does not change a running import), and the
    /// token behind the Cancel button. Every other limit keeps its safe default.
    public static ImportOptions BuildOptions(ImportChoice choice, IEnumerable<string>? excludedFormats, CancellationToken cancel)
    {
        var excluded = excludedFormats is null
            ? []
            : excludedFormats.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToArray();
        return new ImportOptions
        {
            KeepCustomFormats = choice.KeepCustomFormats,
            ExcludedFormats = excluded,
            CancellationToken = cancel,
        };
    }

    /// Runs the import with the options BuildOptions makes (never the option-less overload).
    public static ImportSummary Run(string sourceDbPath, ClipStore into, ImportChoice choice, IEnumerable<string>? excludedFormats, CancellationToken cancel) =>
        HistoryImport.ImportDetailed(sourceDbPath, into, BuildOptions(choice, excludedFormats, cancel));

    /// Text of the "Import finished" notification: counts and reason names only (ImportSummary.ToUserMessage).
    public static string ResultMessage(ImportSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return summary.ToUserMessage();
    }

    /// The message shown when an import fails. Never contains the path, a SQLite message or clip content: a rejection
    /// keeps its fixed per-reason text, everything else gets a fixed text.
    public static string FailureMessage(Exception error) => error switch
    {
        ImportRejectedException r => ImportRejectedException.MessageFor(r.Reason),
        FileNotFoundException or DirectoryNotFoundException => NotFoundMessage,
        InvalidDataException => UnsupportedLayoutMessage,
        _ => GenericFailureMessage,
    };
}
