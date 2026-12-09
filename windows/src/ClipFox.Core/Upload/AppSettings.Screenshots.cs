// AppSettings.Screenshots.cs — screenshot, Beautify and upload settings (owned by the Screenshot agent).
// Plain properties with defaults so the Core agent's JSON (de)serialiser picks them up. Values are sanitised on read
// by the typed helpers below because settings.json is user-editable. Secrets (Imgur Client-ID, custom header value)
// are NOT here: they live in Windows Credential Manager via AppServices.Secrets (keys in UploadSecretKeys).
using ClipFox.Core.Beautify;
using ClipFox.Core.Upload;

namespace ClipFox.Core;

public sealed partial class AppSettings
{
    // ── Actions ──
    /// <summary>Enter in the editor: copy / save / upload / editor (= nothing).</summary>
    public string ScreenshotDefaultAction { get; set; } = ScreenshotActions.Copy;
    /// <summary>Full-screen hotkey (editor = open the overlay with the whole monitor selected).</summary>
    public string ScreenshotFullScreenAction { get; set; } = ScreenshotActions.Copy;
    /// <summary>Clicking a window in window mode (editor = keep the selection editable).</summary>
    public string ScreenshotWindowAction { get; set; } = ScreenshotActions.Editor;

    // ── Output ──
    public string ScreenshotFormat { get; set; } = ScreenshotFormats.Png;
    public double ScreenshotJpegQuality { get; set; } = 0.9;
    /// <summary>Empty = %USERPROFILE%\Pictures\ClipFox Screenshots.</summary>
    public string ScreenshotSaveFolder { get; set; } = "";
    public string ScreenshotNameTemplate { get; set; } = ScreenshotFileName.DefaultTemplate;
    /// <summary>Show a Save dialog (true) or save straight into the folder (false).</summary>
    public bool ScreenshotAskWhereToSave { get; set; } = true;
    public bool ScreenshotAddToHistory { get; set; } = true;

    // ── Capture / overlay ──
    public bool ScreenshotIncludeCursor { get; set; }
    /// <summary>0, 3, 5 or 10 seconds.</summary>
    public int ScreenshotDelaySeconds { get; set; }
    public double ScreenshotDimOpacity { get; set; } = 0.45;
    public bool ScreenshotShowMagnifier { get; set; } = true;

    // ── Annotation tool memory ──
    public bool ScreenshotRememberTool { get; set; } = true;
    public string ScreenshotLastTool { get; set; } = "select";
    public string ScreenshotLastColor { get; set; } = "#FF3B30";
    public double ScreenshotLastLineWidth { get; set; } = 3;
    public double ScreenshotLastFontSize { get; set; } = 18;

    // ── Beautify ──
    /// <summary>"Apply Beautify to every screenshot" (default off).</summary>
    public bool BeautifyAutoApply { get; set; }
    /// <summary>JSON of the default BeautifyStyle (empty = first preset). Stored as a string so any serialiser keeps it.</summary>
    public string BeautifyDefaultStyleJson { get; set; } = "";

    // ── Upload ──
    /// <summary>off (default, G7 N1) / catbox / litterbox / zeroX0 / imgur / custom. A saved choice is kept.</summary>
    public string UploadProvider { get; set; } = UploadProviders.Off;
    public string UploadEndpoint { get; set; } = "";
    public string UploadFieldName { get; set; } = "file";
    /// <summary>Empty = plain-text URL; otherwise a dotted JSON key path such as data.link.</summary>
    public string UploadResponseKey { get; set; } = "";
    public string UploadHeaderName { get; set; } = "Authorization";
    public int UploadZeroExpiresHours { get; set; }
    public bool UploadZeroSecret { get; set; } = true;
    public string UploadLitterboxTime { get; set; } = LitterboxDuration.Default;
    /// <summary>Hosts for which the user ticked "Don't ask again for this host".</summary>
    public List<string> UploadConsentHosts { get; set; } = [];

    // ── Typed, sanitised accessors (not serialised as separate keys: methods only) ──
    public BeautifyStyle GetBeautifyDefaultStyle() => BeautifyStyle.FromJson(BeautifyDefaultStyleJson) ?? BeautifyPresets.Default;
    public void SetBeautifyDefaultStyle(BeautifyStyle style) => BeautifyDefaultStyleJson = style.Sanitized().ToJson();

    public UploadProviderKind? GetUploadProvider() => UploadProviders.Parse(UploadProvider);
    public void SetUploadProvider(UploadProviderKind? kind) => UploadProvider = kind is { } k ? UploadProviders.RawValue(k) : UploadProviders.Off;

    public string GetScreenshotSaveFolder()
    {
        var v = Environment.ExpandEnvironmentVariables((ScreenshotSaveFolder ?? "").Trim());
        if (v.Length > 0 && Path.IsPathFullyQualified(v)) return v;
        var pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(pics))
            pics = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify), "Pictures");
        return Path.Combine(pics, "ClipFox Screenshots");
    }

    /// <summary>Builds the upload configuration (secrets read through <paramref name="secret"/>), or null when off.</summary>
    public UploadConfig? ToUploadConfig(Func<string, string?> secret, string? userAgent = null)
    {
        if (GetUploadProvider() is not { } kind) return null;
        return new UploadConfig(kind)
        {
            Endpoint = UploadEndpoint ?? "",
            FieldName = UploadFieldName ?? "file",
            ResponseKeyPath = UploadResponseKey ?? "",
            HeaderName = UploadHeaderName ?? "",
            HeaderValue = kind == UploadProviderKind.Custom ? secret(UploadSecretKeys.CustomHeader) ?? "" : "",
            ImgurClientId = kind == UploadProviderKind.Imgur ? secret(UploadSecretKeys.ImgurClientId) ?? "" : "",
            ZeroExpiresHours = Math.Clamp(UploadZeroExpiresHours, 0, 24 * 365),
            ZeroSecret = UploadZeroSecret,
            LitterboxTime = LitterboxDuration.Sanitize(UploadLitterboxTime),
            UserAgent = userAgent ?? UploadPlanner.DefaultUserAgent,
        };
    }
}

/// <summary>Credential Manager names for upload secrets.</summary>
public static class UploadSecretKeys
{
    public const string ImgurClientId = "upload.imgurClientID";
    public const string CustomHeader = "upload.customHeader";
}
