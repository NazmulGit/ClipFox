// Beautify.cs — style model, presets and pure layout/colour maths for "Beautify" (padding, background, rounded corners,
// shadow, outline, window frames). Port of the macOS BeautifyLayout.swift + BeautifyStyle/BeautifyPresets. The WPF
// renderer is ClipFox.App/Screenshot/BeautifyRenderer.cs.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFox.Core.Beautify;

public readonly record struct HexColor(double R, double G, double B, double A = 1)
{
    /// <summary><c>#RGB</c>, <c>#RRGGBB</c> or <c>#RRGGBBAA</c> (leading # optional). Null otherwise.</summary>
    public static HexColor? Parse(string? s)
    {
        var t = (s ?? "").Trim();
        if (t.StartsWith('#')) t = t[1..];
        if (t.Length is not (3 or 6 or 8) || !t.All(char.IsAsciiHexDigit)) return null;
        if (t.Length == 3) t = string.Concat(t.Select(c => $"{c}{c}"));
        var v = ulong.Parse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return t.Length == 6
            ? new HexColor(((v >> 16) & 0xFF) / 255.0, ((v >> 8) & 0xFF) / 255.0, (v & 0xFF) / 255.0)
            : new HexColor(((v >> 24) & 0xFF) / 255.0, ((v >> 16) & 0xFF) / 255.0, ((v >> 8) & 0xFF) / 255.0, (v & 0xFF) / 255.0);
    }

    public static HexColor ParseOr(string? s, HexColor fallback) => Parse(s) ?? fallback;

    static byte To8(double x) => double.IsFinite(x) ? (byte)Math.Round(Math.Clamp(x, 0, 1) * 255) : (byte)0;
    public byte R8 => To8(R);
    public byte G8 => To8(G);
    public byte B8 => To8(B);
    public byte A8 => To8(A);

    /// <summary><c>#RRGGBB</c>, or <c>#RRGGBBAA</c> when not opaque.</summary>
    public string Hex => A < 0.999 ? $"#{R8:X2}{G8:X2}{B8:X2}{A8:X2}" : $"#{R8:X2}{G8:X2}{B8:X2}";
}

public enum BeautifyBackground { Gradient, Solid, Transparent }

/// <summary>Window chrome drawn above the screenshot.</summary>
public enum BeautifyFrame { None, WindowLight, WindowDark, Windows11, Browser }

public enum BeautifyAspect { Auto, Wide16x9, Standard4x3, Square, Photo3x2 }

public static class BeautifyEnums
{
    public static string Title(BeautifyFrame f) => f switch
    {
        BeautifyFrame.WindowLight => "Window (light)",
        BeautifyFrame.WindowDark => "Window (dark)",
        BeautifyFrame.Windows11 => "Windows 11 window",
        BeautifyFrame.Browser => "Browser",
        _ => "None",
    };

    /// <summary>Height in points (DIPs) of the chrome drawn above the screenshot.</summary>
    public static double ChromeHeight(BeautifyFrame f) => f switch
    {
        BeautifyFrame.WindowLight or BeautifyFrame.WindowDark => 28,
        BeautifyFrame.Windows11 => 32,
        BeautifyFrame.Browser => 64,
        _ => 0,
    };

    public static string Title(BeautifyAspect a) => a switch
    {
        BeautifyAspect.Wide16x9 => "16:9",
        BeautifyAspect.Standard4x3 => "4:3",
        BeautifyAspect.Square => "1:1",
        BeautifyAspect.Photo3x2 => "3:2",
        _ => "Fit",
    };

    /// <summary>Canvas width / height; null = fit the content.</summary>
    public static double? Ratio(BeautifyAspect a) => a switch
    {
        BeautifyAspect.Wide16x9 => 16.0 / 9,
        BeautifyAspect.Standard4x3 => 4.0 / 3,
        BeautifyAspect.Square => 1,
        BeautifyAspect.Photo3x2 => 3.0 / 2,
        _ => null,
    };
}

/// <summary>A Beautify look. Same fields as the macOS BeautifyStyle (background flattened into kind + colours).</summary>
public sealed record BeautifyStyle
{
    public string Name { get; init; } = "Custom";
    public bool Enabled { get; init; }
    public BeautifyBackground Background { get; init; } = BeautifyBackground.Gradient;
    public string GradientStart { get; init; } = "#7F7FD5";
    public string GradientEnd { get; init; } = "#86A8E7";
    /// <summary>CSS degrees: 0 = up, 90 = right, 135 = down-right.</summary>
    public double GradientAngle { get; init; } = 135;
    public string SolidColor { get; init; } = "#FFFFFF";
    /// <summary>Points (DIPs) around the image.</summary>
    public double Padding { get; init; } = 48;
    public double CornerRadius { get; init; } = 12;
    public double ShadowRadius { get; init; } = 30;
    public double ShadowOpacity { get; init; } = 0.35;
    public double ShadowOffsetY { get; init; } = 12;
    public double OutlineWidth { get; init; }
    public string OutlineColor { get; init; } = "#FFFFFF";
    public BeautifyFrame Frame { get; init; } = BeautifyFrame.None;
    public BeautifyAspect Aspect { get; init; } = BeautifyAspect.Auto;

    /// <summary>Values clamped into their slider ranges; non-finite numbers replaced by defaults.</summary>
    public BeautifyStyle Sanitized()
    {
        static double C(double v, double lo, double hi, double d) => double.IsFinite(v) ? Math.Clamp(v, lo, hi) : d;
        return this with
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "Custom" : Name.Trim()[..Math.Min(Name.Trim().Length, 60)],
            Background = Enum.IsDefined(Background) ? Background : BeautifyBackground.Gradient,
            GradientAngle = C(GradientAngle, -360, 360, 135),
            Padding = C(Padding, 0, BeautifyRanges.MaxPadding, 48),
            CornerRadius = C(CornerRadius, 0, BeautifyRanges.MaxCornerRadius, 12),
            ShadowRadius = C(ShadowRadius, 0, BeautifyRanges.MaxShadowRadius, 30),
            ShadowOpacity = C(ShadowOpacity, 0, 1, 0.35),
            ShadowOffsetY = C(ShadowOffsetY, -BeautifyRanges.MaxShadowOffset, BeautifyRanges.MaxShadowOffset, 12),
            OutlineWidth = C(OutlineWidth, 0, BeautifyRanges.MaxOutline, 0),
            Frame = Enum.IsDefined(Frame) ? Frame : BeautifyFrame.None,
            Aspect = Enum.IsDefined(Aspect) ? Aspect : BeautifyAspect.Auto,
        };
    }

    public string ToJson() => JsonSerializer.Serialize(this, BeautifyJsonContext.Default.BeautifyStyle);

    /// <summary>Parses stored JSON; null for empty/invalid input. The result is <see cref="Sanitized"/>.</summary>
    public static BeautifyStyle? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024) return null;
        try { return JsonSerializer.Deserialize(json, BeautifyJsonContext.Default.BeautifyStyle)?.Sanitized(); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException) { return null; }
    }
}

public static class BeautifyRanges
{
    public const double MaxPadding = 300, MaxCornerRadius = 80, MaxShadowRadius = 120, MaxShadowOffset = 80, MaxOutline = 12;
}

[JsonSerializable(typeof(BeautifyStyle))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
internal sealed partial class BeautifyJsonContext : JsonSerializerContext;

public static class BeautifyPresets
{
    static BeautifyStyle G(string name, string a, string b, double angle = 135, double opacity = 0.38) => new()
    {
        Name = name, Enabled = true, Background = BeautifyBackground.Gradient, GradientStart = a, GradientEnd = b, GradientAngle = angle,
        Padding = 56, CornerRadius = 12, ShadowRadius = 34, ShadowOpacity = opacity, ShadowOffsetY = 14,
    };

    static BeautifyStyle S(string name, string color) => new()
    {
        Name = name, Enabled = true, Background = BeautifyBackground.Solid, SolidColor = color,
        Padding = 56, CornerRadius = 12, ShadowRadius = 34, ShadowOpacity = 0.38, ShadowOffsetY = 14,
    };

    /// <summary>The 18 macOS looks (the dark macOS frame is called "Window frame — Dark" on Windows) plus a Windows 11
    /// window frame — 19 presets, unique names, all enabled.</summary>
    public static IReadOnlyList<BeautifyStyle> All { get; } =
    [
        G("Aurora", "#5EFCE8", "#736EFE"),
        G("Sunset", "#FF9A9E", "#F6416C", angle: 140),
        G("Ocean", "#2193B0", "#6DD5ED", angle: 150),
        G("Midnight", "#232526", "#414345", angle: 160, opacity: 0.55),
        G("Peach", "#FFECD2", "#FCB69F", opacity: 0.28),
        G("Mint", "#C1F5D8", "#6FD3B2", opacity: 0.30),
        G("Candy", "#FBC2EB", "#A6C1EE", opacity: 0.30),
        G("Slate", "#667589", "#2F3A48", angle: 160, opacity: 0.5),
        G("Neon", "#7F00FF", "#E100FF", angle: 120, opacity: 0.5),
        G("Forest", "#134E5E", "#71B280", angle: 150, opacity: 0.45),
        G("Lavender", "#E0C3FC", "#8EC5FC", opacity: 0.30),
        S("Paper", "#F5F1E8") with { Padding = 48, CornerRadius = 10, ShadowRadius = 24, ShadowOpacity = 0.22, ShadowOffsetY = 8 },
        S("Mono", "#2B2B2D") with { Padding = 48, CornerRadius = 10, ShadowRadius = 30, ShadowOpacity = 0.6, ShadowOffsetY = 10, OutlineWidth = 1, OutlineColor = "#FFFFFF33" },
        S("Clean White shadow", "#FFFFFF") with { Padding = 40, CornerRadius = 10, ShadowRadius = 36, ShadowOpacity = 0.22 },
        S("Transparent shadow", "#FFFFFF") with { Background = BeautifyBackground.Transparent, Padding = 40, CornerRadius = 10, ShadowRadius = 32, ShadowOpacity = 0.4, ShadowOffsetY = 12 },
        G("macOS window — Sunset", "#FFB88C", "#DE6262", angle: 140, opacity: 0.4) with { CornerRadius = 10, ShadowRadius = 40, ShadowOffsetY = 18, Frame = BeautifyFrame.WindowLight },
        G("Window frame — Dark", "#434343", "#000000", angle: 160, opacity: 0.55) with { CornerRadius = 10, ShadowRadius = 40, ShadowOffsetY = 18, Frame = BeautifyFrame.WindowDark },
        G("Windows 11 window — Bloom", "#A1C4FD", "#C2E9FB", angle: 135, opacity: 0.35) with { CornerRadius = 8, ShadowRadius = 40, ShadowOffsetY = 16, Frame = BeautifyFrame.Windows11 },
        G("Browser — Ocean", "#2193B0", "#6DD5ED", angle: 150, opacity: 0.35) with { CornerRadius = 10, ShadowRadius = 36, ShadowOffsetY = 16, Frame = BeautifyFrame.Browser },
    ];

    /// <summary>Used by Reset and when nothing has been saved.</summary>
    public static BeautifyStyle Default => All[0];

    public static BeautifyStyle? Named(string name) => All.FirstOrDefault(p => p.Name == name);
}

public static class BeautifyLayout
{
    public const int MaxSide = 16_384;
    /// <summary>Memory guard: 128 megapixels ≈ 512 MB of BGRA.</summary>
    public const long MaxPixels = 128_000_000;

    public readonly record struct Result(
        double CanvasWidth, double CanvasHeight,
        double ContentX, double ContentY, double ContentWidth, double ContentHeight,
        double ChromeHeight, int PixelWidth, int PixelHeight, double RenderScale, bool WasCapped);

    /// <summary>
    /// Layout in points (DIPs): image size = pixels ÷ <paramref name="pixelScale"/>; content = image + window chrome;
    /// canvas = content + 2 × padding, grown (never shrunk) to <paramref name="aspectRatio"/> with the content centred.
    /// Output pixels = canvas × pixelScale, capped at 16,384 px on the longest side and 128 MP in total.
    /// </summary>
    public static Result Compute(int imageWidth, int imageHeight, double pixelScale, double padding, double? aspectRatio, double chromeHeight = 0)
    {
        var scale = double.IsFinite(pixelScale) && pixelScale > 0 ? Math.Min(pixelScale, 16) : 1;
        var iw = Math.Max(imageWidth, 1) / scale;
        var ih = Math.Max(imageHeight, 1) / scale;
        var pad = double.IsFinite(padding) ? Math.Clamp(padding, 0, 2000) : 0;
        var chrome = double.IsFinite(chromeHeight) ? Math.Max(chromeHeight, 0) : 0;
        double cw = iw, ch = ih + chrome;
        double w = cw + 2 * pad, h = ch + 2 * pad;
        if (aspectRatio is double r && double.IsFinite(r) && r > 0)
        {
            if (w / h < r) w = h * r; else h = w / r;
        }
        var factor = 1.0;
        var longest = Math.Max(w, h) * scale;
        if (longest > MaxSide) factor = MaxSide / longest;
        var area = w * h * scale * scale * factor * factor;
        if (area > MaxPixels) factor *= Math.Sqrt(MaxPixels / area);
        var pw = Math.Max(1, Math.Min(MaxSide, (int)Math.Round(w * scale * factor)));
        var ph = Math.Max(1, Math.Min(MaxSide, (int)Math.Round(h * scale * factor)));
        // Rounding may push the product a hair over the cap: trim the longer side.
        while ((long)pw * ph > MaxPixels) { if (pw >= ph) pw--; else ph--; }
        return new Result(w, h, (w - cw) / 2, (h - ch) / 2, cw, ch, chrome, pw, ph, scale * factor, factor < 1);
    }

    public static Result Compute(int imageWidth, int imageHeight, double pixelScale, BeautifyStyle style) =>
        Compute(imageWidth, imageHeight, pixelScale, style.Padding, BeautifyEnums.Ratio(style.Aspect), BeautifyEnums.ChromeHeight(style.Frame));

    /// <summary>Start/end points (0…1 of the canvas, y down) of a CSS linear gradient so the corners reach the end colours.</summary>
    public static (double X0, double Y0, double X1, double Y1) GradientPoints(double angleDegrees, double width, double height)
    {
        var a = (double.IsFinite(angleDegrees) ? angleDegrees : 135) * Math.PI / 180;
        double dx = Math.Sin(a), dy = -Math.Cos(a); // y down: 0° points up
        var w = Math.Max(width, 1e-6);
        var h = Math.Max(height, 1e-6);
        var len = Math.Abs(w * dx) + Math.Abs(h * dy);
        double cx = w / 2, cy = h / 2;
        return ((cx - dx * len / 2) / w, (cy - dy * len / 2) / h, (cx + dx * len / 2) / w, (cy + dy * len / 2) / h);
    }
}
