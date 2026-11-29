using ClipFox.Core.Beautify;

namespace ClipFox.Core.Tests;

public class BeautifyTests
{
    [Fact]
    public void Presets_CountNamesAndRanges()
    {
        var all = BeautifyPresets.All;
        Assert.Equal(19, all.Count); // the 18 macOS looks + a Windows 11 window frame
        Assert.Equal(all.Count, all.Select(p => p.Name).Distinct().Count());
        foreach (var n in new[] { "Aurora", "Sunset", "Ocean", "Midnight", "Peach", "Mint", "Candy", "Slate", "Paper", "Mono", "Neon", "Forest",
                     "Lavender", "Clean White shadow", "Transparent shadow", "macOS window — Sunset", "Window frame — Dark", "Browser — Ocean" })
            Assert.Contains(all, p => p.Name == n);
        Assert.DoesNotContain(all, p => p.Name == "macOS window — Dark");
        Assert.Contains(all, p => p.Frame == BeautifyFrame.Windows11);
        foreach (var p in all)
        {
            Assert.True(p.Enabled);
            Assert.Equal(p, p.Sanitized());
            Assert.InRange(p.Padding, 0, BeautifyRanges.MaxPadding);
            Assert.InRange(p.ShadowOpacity, 0, 1);
            Assert.NotNull(HexColor.Parse(p.GradientStart));
            Assert.NotNull(HexColor.Parse(p.GradientEnd));
            Assert.NotNull(HexColor.Parse(p.SolidColor));
            Assert.NotNull(HexColor.Parse(p.OutlineColor));
        }
        Assert.Equal("Aurora", BeautifyPresets.Default.Name);
        Assert.Equal(BeautifyBackground.Transparent, BeautifyPresets.Named("Transparent shadow")!.Background);
        Assert.Equal(BeautifyFrame.WindowDark, BeautifyPresets.Named("Window frame — Dark")!.Frame);
        Assert.Equal(BeautifyFrame.Browser, BeautifyPresets.Named("Browser — Ocean")!.Frame);
    }

    [Theory]
    [InlineData("#FFF", 1, 1, 1, 1)]
    [InlineData("000000", 0, 0, 0, 1)]
    [InlineData("#FF000080", 1, 0, 0, 128 / 255.0)]
    public void Hex_Parse(string s, double r, double g, double b, double a)
    {
        var c = HexColor.Parse(s)!.Value;
        Assert.Equal(r, c.R, 3); Assert.Equal(g, c.G, 3); Assert.Equal(b, c.B, 3); Assert.Equal(a, c.A, 3);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#12")]
    [InlineData("#GGGGGG")]
    [InlineData("#1234567")]
    [InlineData("red")]
    public void Hex_Invalid(string s) => Assert.Null(HexColor.Parse(s));

    [Fact]
    public void Hex_RoundTrip()
    {
        Assert.Equal("#5EFCE8", HexColor.Parse("#5efce8")!.Value.Hex);
        Assert.Equal("#FFFFFF33", HexColor.Parse("#FFFFFF33")!.Value.Hex);
        Assert.Equal("#808080", HexColor.ParseOr("nope", new HexColor(0.5, 0.5, 0.5)).Hex);
    }

    [Fact]
    public void Layout_Basic()
    {
        var r = BeautifyLayout.Compute(200, 100, 2, padding: 10, aspectRatio: null);
        Assert.Equal(120, r.CanvasWidth, 6);
        Assert.Equal(70, r.CanvasHeight, 6);
        Assert.Equal(10, r.ContentX, 6);
        Assert.Equal(10, r.ContentY, 6);
        Assert.Equal(100, r.ContentWidth, 6);
        Assert.Equal(50, r.ContentHeight, 6);
        Assert.Equal(240, r.PixelWidth);
        Assert.Equal(140, r.PixelHeight);
        Assert.Equal(2, r.RenderScale, 6);
        Assert.False(r.WasCapped);
    }

    [Fact]
    public void Layout_ChromeAndAspect()
    {
        var r = BeautifyLayout.Compute(100, 100, 1, padding: 0, aspectRatio: 16.0 / 9, chromeHeight: 28);
        Assert.Equal(128, r.CanvasHeight, 6);
        Assert.Equal(128 * 16.0 / 9, r.CanvasWidth, 6);
        Assert.Equal((r.CanvasWidth - 100) / 2, r.ContentX, 6);
        Assert.Equal(0, r.ContentY, 6);
        Assert.Equal(128, r.ContentHeight, 6);
        Assert.Equal(28, r.ChromeHeight);
        // Tall content grows in height for a wide ratio? No: canvas grows, never shrinks.
        var sq = BeautifyLayout.Compute(300, 100, 1, 0, 1);
        Assert.Equal(300, sq.CanvasWidth, 6);
        Assert.Equal(300, sq.CanvasHeight, 6);
        Assert.Equal(100, sq.ContentY, 6);
    }

    [Fact]
    public void Layout_Caps()
    {
        var side = BeautifyLayout.Compute(16000, 1000, 1, padding: 500, aspectRatio: null);
        Assert.True(side.WasCapped);
        Assert.Equal(16_384, side.PixelWidth);
        Assert.True(side.RenderScale < 1);

        var area = BeautifyLayout.Compute(16000, 16000, 1, padding: 0, aspectRatio: null);
        Assert.True(area.WasCapped);
        Assert.True((long)area.PixelWidth * area.PixelHeight <= BeautifyLayout.MaxPixels);
        Assert.True(area.PixelWidth <= BeautifyLayout.MaxSide && area.PixelHeight <= BeautifyLayout.MaxSide);
    }

    [Theory]
    [InlineData(0, 0, double.NaN)]
    [InlineData(-5, 10, -1)]
    [InlineData(10, 10, double.PositiveInfinity)]
    public void Layout_Degenerate(int w, int h, double scale)
    {
        var r = BeautifyLayout.Compute(w, h, scale, double.NaN, double.NaN, double.NegativeInfinity);
        Assert.True(r.PixelWidth >= 1 && r.PixelHeight >= 1);
        Assert.True(double.IsFinite(r.CanvasWidth) && double.IsFinite(r.CanvasHeight));
        Assert.Equal(1, r.RenderScale, 6);
    }

    [Fact]
    public void Layout_FromStyle()
    {
        var s = BeautifyPresets.Named("Browser — Ocean")!;
        var r = BeautifyLayout.Compute(400, 300, 1.5, s);
        Assert.Equal(64, r.ChromeHeight);
        Assert.Equal(400 / 1.5 + 2 * s.Padding, r.CanvasWidth, 6);
        Assert.Equal(BeautifyEnums.ChromeHeight(BeautifyFrame.Windows11), BeautifyLayout.Compute(10, 10, 1, BeautifyPresets.All.First(p => p.Frame == BeautifyFrame.Windows11)).ChromeHeight);
    }

    [Fact]
    public void Gradient_CssAngles()
    {
        var down = BeautifyLayout.GradientPoints(180, 100, 50);
        Assert.Equal((0.5, 0.0, 0.5, 1.0), (Math.Round(down.X0, 6), Math.Round(down.Y0, 6), Math.Round(down.X1, 6), Math.Round(down.Y1, 6)));
        var right = BeautifyLayout.GradientPoints(90, 100, 50);
        Assert.Equal((0.0, 0.5, 1.0, 0.5), (Math.Round(right.X0, 6), Math.Round(right.Y0, 6), Math.Round(right.X1, 6), Math.Round(right.Y1, 6)));
        var diag = BeautifyLayout.GradientPoints(135, 100, 100); // top-left → bottom-right corners
        Assert.Equal((0.0, 0.0, 1.0, 1.0), (Math.Round(diag.X0, 6), Math.Round(diag.Y0, 6), Math.Round(diag.X1, 6), Math.Round(diag.Y1, 6)));
    }

    [Fact]
    public void Style_JsonRoundTrip_And_Sanitize()
    {
        var s = BeautifyPresets.Named("Mono")! with { Aspect = BeautifyAspect.Square };
        Assert.Equal(s, BeautifyStyle.FromJson(s.ToJson()));
        Assert.Contains("\"frame\":\"None\"", s.ToJson());
        Assert.Null(BeautifyStyle.FromJson("{nope"));
        Assert.Null(BeautifyStyle.FromJson(""));
        var wild = BeautifyStyle.FromJson("{\"padding\":99999,\"shadowOpacity\":7,\"cornerRadius\":-3,\"name\":\"\"}")!;
        Assert.Equal(BeautifyRanges.MaxPadding, wild.Padding);
        Assert.Equal(1, wild.ShadowOpacity);
        Assert.Equal(0, wild.CornerRadius);
        Assert.Equal("Custom", wild.Name);
        var nan = new BeautifyStyle { Padding = double.NaN, ShadowRadius = double.PositiveInfinity }.Sanitized();
        Assert.Equal(48, nan.Padding);
        Assert.Equal(30, nan.ShadowRadius);
    }
}
