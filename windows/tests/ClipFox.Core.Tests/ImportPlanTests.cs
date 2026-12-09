using System.Text;
using System.Text.RegularExpressions;
using ClipFox.Core;
using Xunit.Abstractions;
using static ClipFox.Core.Tests.HistoryImportKit;

namespace ClipFox.Core.Tests;

/// CF-D02B goal 1: the decisions behind the App's "Import from …" flow (ImportPlan). The WPF dialogs can't run on the
/// build host, so every decision lives in Core and is tested here: options from the user's explicit choice, the excluded
/// list, the cancel token, the result text and path-free failure messages; then end to end over a synthetic source.
public class ImportPlanTests : HistoryImportTestBase
{
    private const string Designer = "SYNTHETIC Designer Object";
    private static readonly byte[] DesignerBytes = Encoding.UTF8.GetBytes("SYNTHETIC-DESIGNER-BYTES");

    // ---- options

    [Fact]
    public void CustomFormatsOptIn_StartsUnchecked_AndIsOffInTheOptions()
    {
        Assert.False(ImportPlan.CustomFormatsOptInDefault);
        var o = ImportPlan.BuildOptions(new ImportChoice(KeepCustomFormats: ImportPlan.CustomFormatsOptInDefault), null, CancellationToken.None);
        Assert.False(o.KeepCustomFormats);
        Assert.False(ImportPlan.BuildOptions(default, null, CancellationToken.None).KeepCustomFormats);
        Assert.Contains("local only", ImportPlan.CustomFormatsOptInLabel, StringComparison.Ordinal);
        Assert.Contains("never synced", ImportPlan.CustomFormatsOptInLabel, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomFormatsOptIn_WhenChecked_IsPassedThrough()
    {
        Assert.True(ImportPlan.BuildOptions(new ImportChoice(true), null, CancellationToken.None).KeepCustomFormats);
    }

    [Fact]
    public void ExcludedFormats_AreTheUsersList_TrimmedAndCopied()
    {
        var list = new List<string> { " SYNTHETIC Secret*", "", "  ", "SYNTHETIC Other " };
        var o = ImportPlan.BuildOptions(new ImportChoice(true), list, CancellationToken.None);
        Assert.Equal(["SYNTHETIC Secret*", "SYNTHETIC Other"], o.ExcludedFormats);
        list.Add("SYNTHETIC Added Later");   // a snapshot: later edits don't reach a running import
        Assert.Equal(2, o.ExcludedFormats!.Count);
        Assert.Empty(ImportPlan.BuildOptions(new ImportChoice(true), null, CancellationToken.None).ExcludedFormats!);
    }

    [Fact]
    public void ExcludedFormats_ComeFromTheSameSettingAsCapture()
    {
        var settings = new AppSettings { ExcludedFormats = "SYNTHETIC A*; SYNTHETIC B\nSYNTHETIC C" };
        var o = ImportPlan.BuildOptions(new ImportChoice(true), settings.ExcludedFormatList, CancellationToken.None);
        Assert.Equal(settings.ExcludedFormatList, o.ExcludedFormats);
    }

    [Fact]
    public void CancelToken_IsPassedThrough()
    {
        using var cts = new CancellationTokenSource();
        var o = ImportPlan.BuildOptions(default, null, cts.Token);
        Assert.Equal(cts.Token, o.CancellationToken);
        Assert.False(o.CancellationToken.IsCancellationRequested);
        cts.Cancel();
        Assert.True(o.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public void OtherLimits_KeepTheirSafeDefaults()
    {
        var o = ImportPlan.BuildOptions(new ImportChoice(true), ["SYNTHETIC"], CancellationToken.None);
        var d = new ImportOptions();
        Assert.Equal(d.MaxRows, o.MaxRows);
        Assert.Equal(d.MaxGroups, o.MaxGroups);
        Assert.Equal(d.MaxFormatBytes, o.MaxFormatBytes);
        Assert.Equal(d.MaxTotalBytes, o.MaxTotalBytes);
        Assert.Equal(d.MaxClipBytes, o.MaxClipBytes);
        Assert.Equal(d.MaxFormatsPerClip, o.MaxFormatsPerClip);
        Assert.Equal(d.MaxImagePixels, o.MaxImagePixels);
        Assert.Equal(d.BusyTimeout, o.BusyTimeout);
    }

    // ---- messages

    private const string SecretPath = @"D:\SYNTHETIC-PRIVATE-FOLDER\SYNTHETIC-user\history.db";

    private static void AssertPathFree(string message)
    {
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.DoesNotContain("SYNTHETIC", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(new Regex(@"[A-Za-z]:\\|\\\\|/[A-Za-z0-9_-]+/"), message);
        Assert.DoesNotContain("history.db", message, StringComparison.OrdinalIgnoreCase);   // the synthetic file name
        Assert.DoesNotContain("SQLite Error", message, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<ImportRejectReason> AllReasons => new(Enum.GetValues<ImportRejectReason>());

    [Theory]
    [MemberData(nameof(AllReasons))]
    public void Rejection_ShowsItsFixedReasonText_PathFree(ImportRejectReason reason)
    {
        var msg = ImportPlan.FailureMessage(new ImportRejectedException(reason, 11));
        Assert.Equal(ImportRejectedException.MessageFor(reason), msg);
        AssertPathFree(msg);
    }

    [Fact]
    public void MissingFile_ShowsAFixedText_WithoutThePath()
    {
        var msg = ImportPlan.FailureMessage(new FileNotFoundException("Database to import not found: " + SecretPath, SecretPath));
        Assert.Equal(ImportPlan.NotFoundMessage, msg);
        AssertPathFree(msg);
        Assert.Equal(ImportPlan.NotFoundMessage, ImportPlan.FailureMessage(new DirectoryNotFoundException(SecretPath)));
    }

    [Fact]
    public void OtherFailures_ShowFixedTexts_NeverTheExceptionMessage()
    {
        var view = ImportPlan.FailureMessage(new InvalidDataException("source Data is not a table " + SecretPath));
        Assert.Equal(ImportPlan.UnsupportedLayoutMessage, view);
        AssertPathFree(view);
        foreach (var e in new Exception[]
                 {
                     new IOException("SYNTHETIC io " + SecretPath), new UnauthorizedAccessException(SecretPath),
                     new InvalidOperationException("SYNTHETIC-CLIP-CONTENT"), new Exception(SecretPath),
                 })
        {
            var msg = ImportPlan.FailureMessage(e);
            Assert.Equal(ImportPlan.GenericFailureMessage, msg);
            AssertPathFree(msg);
        }
    }

    [Fact]
    public void DialogTexts_AreContentFree()
    {
        foreach (var t in new[]
                 {
                     ImportPlan.CustomFormatsOptInLabel, ImportPlan.CustomFormatsOptInHint, ImportPlan.ConfirmTitle,
                     ImportPlan.ConfirmFoundMessage, ImportPlan.ConfirmChosenMessage, ImportPlan.ProgressTitle,
                     ImportPlan.ProgressMessage, ImportPlan.CancelLabel, ImportPlan.ResultTitle, ImportPlan.FailureTitle,
                     ImportPlan.NotFoundMessage, ImportPlan.UnsupportedLayoutMessage, ImportPlan.GenericFailureMessage,
                 })
            AssertPathFree(t);
    }

    // ---- end to end: choice -> options -> import of a synthetic source with a custom format

    private string SourceWithCustomFormat()
    {
        using var f = new SourceFixture(Dir);
        var a = f.Row("SYNTHETIC-TEXT-AND-CUSTOM");
        f.Data(a, "CF_UNICODETEXT", Utf16("SYNTHETIC-TEXT-AND-CUSTOM"));
        f.Data(a, Designer, DesignerBytes);
        var b = f.Row("SYNTHETIC-CUSTOM-ONLY");
        f.Data(b, Designer, DesignerBytes);
        var c = f.Row("SYNTHETIC-EXCLUDED-ONLY");
        f.Data(c, "SYNTHETIC Excluded Thing", DesignerBytes);
        return f.Path;
    }

    [Fact]
    public void EndToEnd_DefaultChoice_StoresNoCustomFormat()
    {
        var path = SourceWithCustomFormat();
        using var store = ClipStore.InMemory();
        var s = ImportPlan.Run(path, store, new ImportChoice(ImportPlan.CustomFormatsOptInDefault), ["SYNTHETIC Excluded*"], CancellationToken.None);
        Assert.Equal(1, s.ClipsImported);
        Assert.Empty(store.TypesWithPrefix(ClipTypes.WinFormatPrefix));
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.CustomFormatDisabled]);
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.ExcludedFormat]);
        Assert.Equal(s.ToUserMessage(), ImportPlan.ResultMessage(s));
        Assert.DoesNotContain("SYNTHETIC", ImportPlan.ResultMessage(s), StringComparison.Ordinal);
    }

    [Fact]
    public void EndToEnd_OptIn_StoresTheCustomFormat_LocalOnly_AndHonoursTheExclusionList()
    {
        var path = SourceWithCustomFormat();
        using var store = ClipStore.InMemory();
        var s = ImportPlan.Run(path, store, new ImportChoice(true), ["SYNTHETIC Excluded*"], CancellationToken.None);
        Assert.Equal(2, s.ClipsImported);
        Assert.Equal(1, s.SkippedByReason[ImportSkipReasons.ExcludedFormat]);
        var type = WinFormats.TypeFor(Designer)!;
        Assert.True(ClipTypes.IsLocalOnly(type));
        Assert.Equal([type], store.TypesWithPrefix(ClipTypes.WinFormatPrefix).Distinct());
        Assert.DoesNotContain(store.TypesWithPrefix(ClipTypes.WinFormatPrefix), t => t == WinFormats.TypeFor("SYNTHETIC Excluded Thing"));
        // Local only: the folder-sync snapshot carries no imported custom format.
        var snap = new SyncEngine(store, new SyncOptions { DeviceName = "SYNTHETIC-PC", Iterations = 1000 }).MakeSnapshot();
        Assert.All(snap.Clips, c => Assert.DoesNotContain(c.Formats, x => ClipTypes.IsLocalOnly(x.Type)));
        Assert.DoesNotContain(snap.Clips, c => c.Description == "SYNTHETIC-CUSTOM-ONLY");
    }

    [Fact]
    public void EndToEnd_WithoutTheExclusionList_TheSameNameIsKept()
    {
        var path = SourceWithCustomFormat();
        using var store = ClipStore.InMemory();
        var s = ImportPlan.Run(path, store, new ImportChoice(true), null, CancellationToken.None);
        Assert.Equal(3, s.ClipsImported);   // proves the list above was really applied
    }

    [Fact]
    public void EndToEnd_CancelledToken_StopsTheImport_AndSaysSo()
    {
        var path = SourceWithCustomFormat();
        using var store = ClipStore.InMemory();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var s = ImportPlan.Run(path, store, new ImportChoice(true), null, cts.Token);
        Assert.True(s.Cancelled);
        Assert.Equal(0, s.ClipsImported);
        Assert.Contains("cancelled", ImportPlan.ResultMessage(s), StringComparison.Ordinal);
    }

    [Fact]
    public void EndToEnd_Failures_GivePathFreeMessages()
    {
        using var store = ClipStore.InMemory();
        var missing = Path.Combine(Dir, "SYNTHETIC-missing.db");
        var e1 = Record.Exception(() => ImportPlan.Run(missing, store, default, null, CancellationToken.None));
        Assert.IsType<FileNotFoundException>(e1);
        AssertPathFree(ImportPlan.FailureMessage(e1));

        var text = Path.Combine(Dir, "SYNTHETIC-not-a-db.db");
        File.WriteAllText(text, "SYNTHETIC plain text, not a database");
        var e2 = Record.Exception(() => ImportPlan.Run(text, store, default, null, CancellationToken.None));
        Assert.IsType<ImportRejectedException>(e2);
        AssertPathFree(ImportPlan.FailureMessage(e2));
    }
}

/// HONEST REGRESSION PIN, NOT A UI TEST: reads App.xaml.cs as text and checks that the App's import call goes through
/// ImportPlan (options from the user's choice, excluded list, cancel token, ToUserMessage, FailureMessage) and no longer
/// calls the option-less 2-argument ImportDetailed overload. The WPF code itself is compiled by the solution build but is
/// not executed on this host.
public class AppImportWiringSourcePinTests(ITestOutputHelper output)
{
    private string? AppSource()
    {
        if (RepoSource.Root is null) { output.WriteLine(RepoSource.NotFound); return null; }
        return RepoSource.Read("windows/src/ClipFox.App/App.xaml.cs");
    }

    [Fact]
    public void AppImport_DoesNotCallTheOptionLessOverload()
    {
        if (AppSource() is not { } src) return;
        Assert.DoesNotMatch(new Regex(@"HistoryImport\.ImportDetailed\(\s*\w+\s*,\s*\w+\s*\)"), src);
        Assert.DoesNotMatch(new Regex(@"HistoryImport\.Import\(\s*\w+\s*,\s*\w+\s*\)"), src);
    }

    [Fact]
    public void AppImport_GoesThroughImportPlan_WithChoiceExclusionsAndCancel()
    {
        if (AppSource() is not { } src) return;
        Assert.Matches(new Regex(@"ImportPlan\.Run\(\s*\w+\s*,\s*\w+\s*,\s*new ImportChoice\(\s*\w+\s*\)\s*,\s*[\w.]+\s*,\s*\w+\.Token\s*\)"), src);
        Assert.Matches(new Regex(@"=\s*AppServices\.Settings\.ExcludedFormatList\s*;"), src);   // same list as live capture
        Assert.Contains("ImportPlan.CustomFormatsOptInDefault", src, StringComparison.Ordinal);
        Assert.Contains("ImportPlan.CustomFormatsOptInLabel", src, StringComparison.Ordinal);
        Assert.Contains("ImportPlan.ResultMessage(", src, StringComparison.Ordinal);
        Assert.Contains("ImportPlan.FailureMessage(", src, StringComparison.Ordinal);
        Assert.Contains(".Cancel()", src, StringComparison.Ordinal);
        Assert.DoesNotContain("KeepCustomFormats = s.KeepAllFormats", src, StringComparison.Ordinal);
    }
}
