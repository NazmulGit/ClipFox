// BeautifyRenderer.cs — renders a BeautifyStyle around a screenshot with plain WPF elements + RenderTargetBitmap at
// 96 DPI (1 DIP = 1 output pixel). Layout maths come from ClipFox.Core.Beautify.BeautifyLayout (unit-tested).
// Deterministic: no clock, no randomness. Any failure returns the input image unchanged.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ClipFox.Core.Beautify;

namespace ClipFox.App.Screenshot;

internal static class BeautifyRenderer
{
    public static Color ToColor(string? hex, Color fallback)
    {
        if (HexColor.Parse(hex) is not { } c) return fallback;
        return Color.FromArgb(c.A8, c.R8, c.G8, c.B8);
    }

    static Brush Frozen(Brush b) { if (b.CanFreeze) b.Freeze(); return b; }

    /// <summary>
    /// <paramref name="pixelScale"/> = source pixels per DIP (monitor DPI / 96) so padding/radius/shadow are in DIPs like
    /// the macOS points. Output is capped by BeautifyLayout (16,384 px side, 128 MP).
    /// </summary>
    public static BitmapSource Render(BitmapSource image, double pixelScale, BeautifyStyle style)
    {
        try
        {
            if (image.PixelWidth <= 0 || image.PixelHeight <= 0) return image;
            style = style.Sanitized();
            var L = BeautifyLayout.Compute(image.PixelWidth, image.PixelHeight, pixelScale, style);
            double W = L.PixelWidth, H = L.PixelHeight, s = L.RenderScale;

            var root = new Canvas { Width = W, Height = H, ClipToBounds = true, SnapsToDevicePixels = true };
            RenderOptions.SetBitmapScalingMode(root, L.WasCapped || Math.Abs(s - pixelScale) > 1e-6 ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);

            // Background
            Brush? bg = style.Background switch
            {
                BeautifyBackground.Solid => new SolidColorBrush(ToColor(style.SolidColor, Color.FromRgb(0xEE, 0xEE, 0xF2))),
                BeautifyBackground.Gradient => Gradient(style, W, H),
                _ => null,
            };
            if (bg is not null) Add(root, new Rectangle { Width = W, Height = H, Fill = Frozen(bg) }, 0, 0);

            // Content rectangle, snapped to whole pixels so the screenshot stays crisp.
            var cx = Math.Round(L.ContentX * s);
            var cy = Math.Round(L.ContentY * s);
            var cw = Math.Max(1, Math.Round(L.ContentWidth * s));
            var ch = Math.Max(1, Math.Round(L.ContentHeight * s));
            var chrome = Math.Round(L.ChromeHeight * s);
            var radius = Math.Max(0, Math.Min(style.CornerRadius * s, Math.Min(cw, ch) / 2));

            // Shadows: wide ambient + tight contact (two passes), cast straight down.
            var opacity = Math.Clamp(style.ShadowOpacity, 0, 1);
            var blur = Math.Max(0, style.ShadowRadius);
            if (opacity > 0 && blur > 0)
            {
                foreach (var (b, dy, a) in new[] { (blur, style.ShadowOffsetY, opacity * 0.75), (Math.Max(blur * 0.22, 2), style.ShadowOffsetY * 0.3, opacity * 0.5) })
                {
                    var shape = new Rectangle
                    {
                        Width = cw, Height = ch, RadiusX = radius, RadiusY = radius, Fill = Brushes.White,
                        Effect = new DropShadowEffect
                        {
                            Color = Colors.Black, Opacity = a, BlurRadius = Math.Min(b * s, 250), ShadowDepth = Math.Abs(dy * s),
                            Direction = dy >= 0 ? 270 : 90, RenderingBias = RenderingBias.Quality,
                        },
                    };
                    Add(root, shape, cx, cy);
                }
            }

            // Content (white under transparent pixels), clipped to the rounded shape; chrome inside the same clip.
            var content = new Canvas { Width = cw, Height = ch, Clip = new RectangleGeometry(new Rect(0, 0, cw, ch), radius, radius), ClipToBounds = false };
            Add(content, new Rectangle { Width = cw, Height = ch, Fill = Brushes.White }, 0, 0);
            var img = new Image { Source = image, Width = cw, Height = Math.Max(1, ch - chrome), Stretch = Stretch.Fill };
            Add(content, img, 0, chrome);
            if (chrome > 0)
            {
                var chromeImage = new Image { Source = ChromeDrawing(style.Frame, cw, chrome, s), Width = cw, Height = chrome, Stretch = Stretch.Fill };
                Add(content, chromeImage, 0, 0);
            }
            Add(root, content, cx, cy);

            // Outline inside the edge.
            if (style.OutlineWidth > 0)
            {
                var w = Math.Min(style.OutlineWidth * s, Math.Min(cw, ch) / 2);
                Add(root, new Rectangle
                {
                    Width = Math.Max(0, cw - w), Height = Math.Max(0, ch - w), RadiusX = Math.Max(0, radius - w / 2), RadiusY = Math.Max(0, radius - w / 2),
                    Stroke = Frozen(new SolidColorBrush(ToColor(style.OutlineColor, Colors.White))), StrokeThickness = w,
                }, cx + w / 2, cy + w / 2);
            }

            var size = new Size(W, H);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            var rtb = new RenderTargetBitmap((int)W, (int)H, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(root);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception e) when (e is OutOfMemoryException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return image;
        }
    }

    static void Add(Canvas c, UIElement e, double x, double y)
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        c.Children.Add(e);
    }

    static Brush Gradient(BeautifyStyle style, double w, double h)
    {
        var (x0, y0, x1, y1) = BeautifyLayout.GradientPoints(style.GradientAngle, w, h);
        return new LinearGradientBrush(ToColor(style.GradientStart, Colors.Gray), ToColor(style.GradientEnd, Colors.Gray), new Point(x0, y0), new Point(x1, y1))
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            SpreadMethod = GradientSpreadMethod.Pad,
            ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation,
        };
    }

    /// <summary>Window / browser chrome as a drawing of <paramref name="w"/> × <paramref name="h"/> output pixels (no text).</summary>
    static DrawingImage ChromeDrawing(BeautifyFrame frame, double w, double h, double s)
    {
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            // Pin the drawing's bounds to the full bar.
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            void Dots(double y, double startX)
            {
                var r = 6 * s;
                var colors = new[] { Color.FromRgb(0xFF, 0x5F, 0x57), Color.FromRgb(0xFE, 0xBC, 0x2E), Color.FromRgb(0x28, 0xC8, 0x40) };
                for (var i = 0; i < 3; i++) dc.DrawEllipse(Frozen(new SolidColorBrush(colors[i])), null, new Point(startX + i * 20 * s, y), r, r);
            }
            Pen P(Color c, double t) { var p = new Pen(Frozen(new SolidColorBrush(c)), Math.Max(1, t)); p.Freeze(); return p; }
            switch (frame)
            {
                case BeautifyFrame.WindowLight:
                    dc.DrawRectangle(Frozen(new LinearGradientBrush(Color.FromRgb(0xF6, 0xF6, 0xF6), Color.FromRgb(0xE4, 0xE4, 0xE4), 90)), null, new Rect(0, 0, w, h));
                    dc.DrawRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0xCF, 0xCF, 0xCF))), null, new Rect(0, h - Math.Max(1, s), w, Math.Max(1, s)));
                    Dots(h / 2, 14 * s);
                    break;
                case BeautifyFrame.WindowDark:
                    dc.DrawRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2F))), null, new Rect(0, 0, w, h));
                    dc.DrawRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A))), null, new Rect(0, h - Math.Max(1, s), w, Math.Max(1, s)));
                    Dots(h / 2, 14 * s);
                    break;
                case BeautifyFrame.Windows11:
                {
                    dc.DrawRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF3))), null, new Rect(0, 0, w, h));
                    // App icon placeholder
                    dc.DrawRoundedRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0x00, 0x67, 0xC0))), null, new Rect(12 * s, h / 2 - 7 * s, 14 * s, 14 * s), 3 * s, 3 * s);
                    // Caption buttons: minimise, maximise, close (46 px wide each)
                    var pen = P(Color.FromRgb(0x1F, 0x1F, 0x1F), 1 * s);
                    var bw = 46 * s;
                    var g5 = 5 * s;
                    var my = h / 2;
                    var minX = w - 3 * bw + bw / 2;
                    if (minX > 40 * s)
                    {
                        dc.DrawLine(pen, new Point(minX - g5, my), new Point(minX + g5, my));
                        var maxX = w - 2 * bw + bw / 2;
                        dc.DrawRectangle(null, pen, new Rect(maxX - g5, my - g5, 2 * g5, 2 * g5));
                        var clX = w - bw + bw / 2;
                        dc.DrawLine(pen, new Point(clX - g5, my - g5), new Point(clX + g5, my + g5));
                        dc.DrawLine(pen, new Point(clX - g5, my + g5), new Point(clX + g5, my - g5));
                    }
                    break;
                }
                case BeautifyFrame.Browser:
                {
                    var strip = Math.Round(h * 30 / 64);
                    dc.DrawRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0xDE, 0xE1, 0xE6))), null, new Rect(0, 0, w, strip));
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, strip, w, h - strip));
                    dc.DrawRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0xD0, 0xD3, 0xD8))), null, new Rect(0, h - Math.Max(1, s), w, Math.Max(1, s)));
                    Dots(strip / 2 + 1 * s, 14 * s);
                    var tabX = 76 * s;
                    var tabW = Math.Min(180 * s, Math.Max(0, w - tabX - 10 * s));
                    if (tabW > 10 * s)
                        dc.DrawRoundedRectangle(Brushes.White, null, new Rect(tabX, 6 * s, tabW, strip - 6 * s + 4 * s), 6 * s, 6 * s);
                    var navY = strip + (h - strip) / 2;
                    var gray = Frozen(new SolidColorBrush(Color.FromRgb(0xB0, 0xB4, 0xBA)));
                    for (var i = 0; i < 3; i++) dc.DrawEllipse(gray, null, new Point(16 * s + i * 18 * s, navY), 4.5 * s, 4.5 * s);
                    var pillX = 76 * s;
                    var pillW = w - pillX - 16 * s;
                    if (pillW > 10 * s)
                        dc.DrawRoundedRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0xF1, 0xF3, 0xF4))), null, new Rect(pillX, navY - 10 * s, pillW, 20 * s), 10 * s, 10 * s);
                    break;
                }
            }
        }
        g.Freeze();
        var di = new DrawingImage(g);
        di.Freeze();
        return di;
    }

    /// <summary>A synthetic sample screenshot for thumbnails/previews (no screen access).</summary>
    public static BitmapSource Sample(int w = 320, int h = 200)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF4, 0xF7))), null, new Rect(0, 0, w * 0.28, h));
            var line = Frozen(new SolidColorBrush(Color.FromRgb(0xC9, 0xCF, 0xD8)));
            for (var i = 0; i < 6; i++) dc.DrawRoundedRectangle(line, null, new Rect(w * 0.04, h * (0.1 + i * 0.13), w * 0.2, h * 0.05), 3, 3);
            dc.DrawRoundedRectangle(Frozen(new SolidColorBrush(Color.FromRgb(0x5B, 0x8D, 0xEF))), null, new Rect(w * 0.34, h * 0.1, w * 0.6, h * 0.32), 6, 6);
            for (var i = 0; i < 4; i++) dc.DrawRoundedRectangle(line, null, new Rect(w * 0.34, h * (0.5 + i * 0.11), w * (0.6 - i * 0.08), h * 0.05), 3, 3);
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>Downscales so the longest side is at most <paramref name="maxSide"/> pixels (for live previews).</summary>
    public static BitmapSource Downscale(BitmapSource src, int maxSide, out double factor)
    {
        factor = 1;
        var longest = Math.Max(src.PixelWidth, src.PixelHeight);
        if (longest <= maxSide || longest <= 0) return src;
        factor = maxSide / (double)longest;
        var t = new TransformedBitmap(src, new ScaleTransform(factor, factor));
        t.Freeze();
        return t;
    }
}
