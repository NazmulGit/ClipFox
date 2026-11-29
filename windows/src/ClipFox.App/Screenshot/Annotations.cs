// Annotations.cs — annotation model, one renderer for both the live canvas and the flattened output, pixel effects
// (pixelate / blur applied to the frozen pixels) and the small maths helpers (smoothing, arrow heads, hit tests).
// Port of the macOS AnnotationModel/AnnotationRenderer/AnnotationMath. Coordinates are canvas DIPs, y down.
using System.Collections.Immutable;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClipFox.App.Screenshot;

internal enum AnnotationTool { Select, Pen, Line, Arrow, Rectangle, Ellipse, Marker, Text, Step, Pixelate, Blur, Eyedropper }

internal enum AnnotationKind { Pen, Line, Arrow, Rectangle, Ellipse, Marker, Text, Step, Pixelate, Blur }

internal static class AnnotationTools
{
    public static readonly AnnotationTool[] Order =
    [
        AnnotationTool.Select, AnnotationTool.Pen, AnnotationTool.Line, AnnotationTool.Arrow, AnnotationTool.Rectangle, AnnotationTool.Ellipse,
        AnnotationTool.Marker, AnnotationTool.Text, AnnotationTool.Step, AnnotationTool.Pixelate, AnnotationTool.Blur, AnnotationTool.Eyedropper,
    ];

    public static char Shortcut(AnnotationTool t) => t switch
    {
        AnnotationTool.Select => 'V', AnnotationTool.Pen => 'P', AnnotationTool.Line => 'L', AnnotationTool.Arrow => 'A',
        AnnotationTool.Rectangle => 'R', AnnotationTool.Ellipse => 'O', AnnotationTool.Marker => 'M', AnnotationTool.Text => 'T',
        AnnotationTool.Step => 'N', AnnotationTool.Pixelate => 'X', AnnotationTool.Blur => 'B', _ => 'I',
    };

    public static string Title(AnnotationTool t) => t switch
    {
        AnnotationTool.Select => "Select / move",
        AnnotationTool.Pen => "Pen",
        AnnotationTool.Line => "Line (Shift: 45°)",
        AnnotationTool.Arrow => "Arrow (Shift: 45°)",
        AnnotationTool.Rectangle => "Rectangle (Shift: square, Alt: filled)",
        AnnotationTool.Ellipse => "Ellipse (Shift: circle, Alt: filled)",
        AnnotationTool.Marker => "Marker",
        AnnotationTool.Text => "Text",
        AnnotationTool.Step => "Numbered step",
        AnnotationTool.Pixelate => "Pixelate",
        AnnotationTool.Blur => "Blur",
        _ => "Colour picker (copies hex)",
    };

    public static AnnotationTool Parse(string? s) =>
        Enum.TryParse<AnnotationTool>(s, true, out var t) && Enum.IsDefined(t) ? t : AnnotationTool.Select;

    /// <summary>16×16 icon geometry (stroked unless <see cref="IconFilled"/>).</summary>
    public static string IconPath(AnnotationTool t) => t switch
    {
        AnnotationTool.Select => "M4,1 L4,14 L7,11 L9.5,15.5 L11.5,14.5 L9,10 L13,10 Z",
        AnnotationTool.Pen => "M2,13 C4,7 7,14 9,8 C10,5 12,4 14,3",
        AnnotationTool.Line => "M2,14 L14,2",
        AnnotationTool.Arrow => "M2,14 L13,3 M7,3 L13,3 L13,9",
        AnnotationTool.Rectangle => "M2,3.5 L14,3.5 L14,12.5 L2,12.5 Z",
        AnnotationTool.Ellipse => "M2,8 A6,5 0 1 1 14,8 A6,5 0 1 1 2,8 Z",
        AnnotationTool.Marker => "M2,9 L14,9",
        AnnotationTool.Text => "M3,3 L13,3 M8,3 L8,14 M6,14 L10,14",
        AnnotationTool.Step => "M2,8 A6,6 0 1 1 14,8 A6,6 0 1 1 2,8 Z M7,5.5 L8.5,4.5 L8.5,11.5",
        AnnotationTool.Pixelate => "M2,2 L6,2 L6,6 L2,6 Z M10,2 L14,2 L14,6 L10,6 Z M6,6 L10,6 L10,10 L6,10 Z M2,10 L6,10 L6,14 L2,14 Z M10,10 L14,10 L14,14 L10,14 Z",
        AnnotationTool.Blur => "M8,1.5 C8,1.5 3,7.5 3,10 A5,5 0 0 0 13,10 C13,7.5 8,1.5 8,1.5 Z",
        _ => "M11,1.5 L14.5,5 L12.5,7 L11.5,6 L5,12.5 L2.5,13.5 L3.5,11 L10,4.5 L9,3.5 Z",
    };

    public static bool IconFilled(AnnotationTool t) => t is AnnotationTool.Select or AnnotationTool.Pixelate or AnnotationTool.Blur or AnnotationTool.Eyedropper;
}

/// <summary>One annotation (immutable; edits create new instances so undo snapshots are just list copies).</summary>
internal sealed record Annotation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required AnnotationKind Kind { get; init; }
    public Color Color { get; init; } = Colors.Red;
    public double Width { get; init; } = 3;
    public double FontSize { get; init; } = 18;
    public bool Filled { get; init; }
    /// <summary>Pen/Marker: polyline. Line/Arrow: tail, tip. Box kinds: two corners. Text/Step: anchor.</summary>
    public ImmutableArray<Point> Points { get; init; } = [];
    public string Text { get; init; } = "";

    public bool IsBox => Kind is AnnotationKind.Rectangle or AnnotationKind.Ellipse or AnnotationKind.Pixelate or AnnotationKind.Blur;
    public bool IsRegion => Kind is AnnotationKind.Pixelate or AnnotationKind.Blur;

    public Rect BoxRect => Points.Length >= 2 ? new Rect(Points[0], Points[1]) : Rect.Empty;

    public Annotation Offset(Vector v) => this with { Points = [.. Points.Select(p => p + v)] };
}

/// <summary>Supplies processed pixels for pixelate/blur regions (cached by the canvas).</summary>
internal interface IRegionEffects
{
    /// <summary>The processed bitmap for a region annotation and the canvas-DIP rect to draw it in, or null.</summary>
    (BitmapSource Image, Rect Rect)? RegionEffect(Annotation a);
}

internal static class AnnotationRenderer
{
    public static readonly Typeface TextFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    public static readonly Typeface StepFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    static Brush Freeze(Brush b) { b.Freeze(); return b; }
    static Pen MakePen(Color c, double w, PenLineCap cap = PenLineCap.Round)
    {
        var p = new Pen(Freeze(new SolidColorBrush(c)), Math.Max(0.5, w)) { StartLineCap = cap, EndLineCap = cap, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    public static FormattedText FormatText(string text, double size, Color color, double pixelsPerDip) =>
        new(text.Length == 0 ? " " : text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, TextFace,
            Math.Clamp(size, 6, 300), Freeze(new SolidColorBrush(color)), pixelsPerDip <= 0 ? 1 : pixelsPerDip);

    /// <summary>Step numbers derived from z-order (deleting a step renumbers the rest).</summary>
    public static Dictionary<Guid, int> StepNumbers(IEnumerable<Annotation> items)
    {
        var d = new Dictionary<Guid, int>();
        var n = 0;
        foreach (var a in items) if (a.Kind == AnnotationKind.Step) d[a.Id] = ++n;
        return d;
    }

    public static double StepRadius(double fontSize) => Math.Max(10, Math.Clamp(fontSize, 6, 300) * 0.75);

    public static void DrawAll(DrawingContext dc, IReadOnlyList<Annotation> items, IRegionEffects? effects, double pixelsPerDip, Guid? skipTextId = null)
    {
        var steps = StepNumbers(items);
        foreach (var a in items)
        {
            if (skipTextId is { } skip && a.Id == skip) continue;
            Draw(dc, a, effects, pixelsPerDip, steps.TryGetValue(a.Id, out var n) ? n : 0);
        }
    }

    public static void Draw(DrawingContext dc, Annotation a, IRegionEffects? effects, double pixelsPerDip, int stepNumber)
    {
        switch (a.Kind)
        {
            case AnnotationKind.Pen:
                DrawPolyline(dc, Smoothing.Smooth(a.Points), MakePen(a.Color, a.Width));
                break;
            case AnnotationKind.Marker:
            {
                var c = a.Color;
                DrawPolyline(dc, a.Points, MakePen(Color.FromArgb(102, c.R, c.G, c.B), Math.Max(a.Width * 4, 8), PenLineCap.Square));
                break;
            }
            case AnnotationKind.Line when a.Points.Length >= 2:
                dc.DrawLine(MakePen(a.Color, a.Width), a.Points[0], a.Points[1]);
                break;
            case AnnotationKind.Arrow when a.Points.Length >= 2:
                DrawArrow(dc, a.Points[0], a.Points[1], a.Color, a.Width);
                break;
            case AnnotationKind.Rectangle when a.Points.Length >= 2:
            {
                var r = a.BoxRect;
                if (a.Filled) dc.DrawRectangle(Freeze(new SolidColorBrush(a.Color)), null, r);
                else dc.DrawRectangle(null, MakePen(a.Color, a.Width, PenLineCap.Square), Inset(r, a.Width / 2));
                break;
            }
            case AnnotationKind.Ellipse when a.Points.Length >= 2:
            {
                var r = a.Filled ? a.BoxRect : Inset(a.BoxRect, a.Width / 2);
                var center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
                if (a.Filled) dc.DrawEllipse(Freeze(new SolidColorBrush(a.Color)), null, center, r.Width / 2, r.Height / 2);
                else dc.DrawEllipse(null, MakePen(a.Color, a.Width), center, r.Width / 2, r.Height / 2);
                break;
            }
            case AnnotationKind.Text when a.Points.Length >= 1:
                dc.DrawText(FormatText(a.Text, a.FontSize, a.Color, pixelsPerDip), a.Points[0]);
                break;
            case AnnotationKind.Step when a.Points.Length >= 1:
            {
                var r = StepRadius(a.FontSize);
                dc.DrawEllipse(Freeze(new SolidColorBrush(a.Color)), MakePen(Colors.White, Math.Max(1.5, r * 0.12)), a.Points[0], r, r);
                var light = (0.299 * a.Color.R + 0.587 * a.Color.G + 0.114 * a.Color.B) > 170;
                var ft = new FormattedText(stepNumber.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    StepFace, r * 1.1, light ? Brushes.Black : Brushes.White, pixelsPerDip <= 0 ? 1 : pixelsPerDip);
                dc.DrawText(ft, new Point(a.Points[0].X - ft.Width / 2, a.Points[0].Y - ft.Height / 2));
                break;
            }
            case AnnotationKind.Pixelate or AnnotationKind.Blur:
                if (effects?.RegionEffect(a) is { } fx) dc.DrawImage(fx.Image, fx.Rect);
                break;
        }
    }

    static Rect Inset(Rect r, double d) => r.Width > 2 * d && r.Height > 2 * d ? new Rect(r.X + d, r.Y + d, r.Width - 2 * d, r.Height - 2 * d) : r;

    static void DrawPolyline(DrawingContext dc, IReadOnlyList<Point> pts, Pen pen)
    {
        if (pts.Count == 0) return;
        if (pts.Count == 1)
        {
            dc.DrawEllipse(pen.Brush, null, pts[0], pen.Thickness / 2, pen.Thickness / 2);
            return;
        }
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(pts[0], false, false);
            ctx.PolyLineTo(pts.Skip(1).ToList(), true, true);
        }
        g.Freeze();
        dc.DrawGeometry(null, pen, g);
    }

    public static double ArrowHeadLength(double width) => Math.Max(10, width * 4);

    public static (Point Tip, Point Left, Point Right, Point Base) ArrowHead(Point tail, Point tip, double width)
    {
        var len = ArrowHeadLength(width);
        var dx = tip.X - tail.X;
        var dy = tip.Y - tail.Y;
        var d = Math.Sqrt(dx * dx + dy * dy);
        if (d < 0.001) return (tip, tip, tip, tip);
        len = Math.Min(len, d * 0.9 + 2);
        var ang = Math.Atan2(dy, dx);
        const double half = 26 * Math.PI / 180;
        var left = new Point(tip.X - len * Math.Cos(ang - half), tip.Y - len * Math.Sin(ang - half));
        var right = new Point(tip.X - len * Math.Cos(ang + half), tip.Y - len * Math.Sin(ang + half));
        var baseP = new Point(tip.X - len * Math.Cos(half) * Math.Cos(ang), tip.Y - len * Math.Cos(half) * Math.Sin(ang));
        return (tip, left, right, baseP);
    }

    static void DrawArrow(DrawingContext dc, Point tail, Point tip, Color c, double width)
    {
        var (t, l, r, b) = ArrowHead(tail, tip, width);
        dc.DrawLine(MakePen(c, width), tail, b);
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(t, true, true);
            ctx.PolyLineTo([l, r], true, true);
        }
        g.Freeze();
        dc.DrawGeometry(Freeze(new SolidColorBrush(c)), MakePen(c, Math.Max(1, width * 0.5)), g);
    }

    // ───────────── hit testing ─────────────

    public static Rect Bounds(Annotation a, double pixelsPerDip)
    {
        switch (a.Kind)
        {
            case AnnotationKind.Text when a.Points.Length >= 1:
            {
                var ft = FormatText(a.Text, a.FontSize, a.Color, pixelsPerDip);
                return new Rect(a.Points[0], new Size(Math.Max(ft.WidthIncludingTrailingWhitespace, 4), ft.Height));
            }
            case AnnotationKind.Step when a.Points.Length >= 1:
            {
                var r = StepRadius(a.FontSize);
                return new Rect(a.Points[0].X - r, a.Points[0].Y - r, 2 * r, 2 * r);
            }
            default:
                if (a.Points.Length == 0) return Rect.Empty;
                var minX = a.Points.Min(p => p.X);
                var minY = a.Points.Min(p => p.Y);
                var maxX = a.Points.Max(p => p.X);
                var maxY = a.Points.Max(p => p.Y);
                var pad = a.Kind == AnnotationKind.Marker ? Math.Max(a.Width * 2, 4) : a.Width / 2;
                return new Rect(minX - pad, minY - pad, maxX - minX + 2 * pad, maxY - minY + 2 * pad);
        }
    }

    public static bool HitTest(Annotation a, Point p, double tolerance, double pixelsPerDip)
    {
        var tol = tolerance + a.Width / 2;
        switch (a.Kind)
        {
            case AnnotationKind.Pen or AnnotationKind.Marker:
                return DistanceToPolyline(p, a.Points) <= (a.Kind == AnnotationKind.Marker ? Math.Max(a.Width * 2, 4) + tolerance : tol);
            case AnnotationKind.Line or AnnotationKind.Arrow:
                return a.Points.Length >= 2 && DistanceToSegment(p, a.Points[0], a.Points[1]) <= tol;
            case AnnotationKind.Rectangle:
            {
                var r = a.BoxRect;
                if (a.Filled) return r.Contains(p);
                var outer = new Rect(r.X - tol, r.Y - tol, r.Width + 2 * tol, r.Height + 2 * tol);
                if (!outer.Contains(p)) return false;
                return r.Width <= 2 * tol || r.Height <= 2 * tol || !new Rect(r.X + tol, r.Y + tol, r.Width - 2 * tol, r.Height - 2 * tol).Contains(p);
            }
            case AnnotationKind.Ellipse:
            {
                var r = a.BoxRect;
                if (r.Width < 1 || r.Height < 1) return false;
                double rx = r.Width / 2, ry = r.Height / 2, cx = r.X + rx, cy = r.Y + ry;
                var nx = (p.X - cx) / rx;
                var ny = (p.Y - cy) / ry;
                var k = Math.Sqrt(nx * nx + ny * ny);
                if (a.Filled) return k <= 1;
                return Math.Abs(k - 1) * Math.Min(rx, ry) <= tol;
            }
            case AnnotationKind.Pixelate or AnnotationKind.Blur:
                return a.BoxRect.Contains(p);
            default:
            {
                var b = Bounds(a, pixelsPerDip);
                b.Inflate(tolerance, tolerance);
                return b.Contains(p);
            }
        }
    }

    public static double DistanceToSegment(Point p, Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var l2 = dx * dx + dy * dy;
        if (l2 < 1e-9) return (p - a).Length;
        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / l2, 0, 1);
        return (p - new Point(a.X + t * dx, a.Y + t * dy)).Length;
    }

    public static double DistanceToPolyline(Point p, IReadOnlyList<Point> pts)
    {
        if (pts.Count == 0) return double.MaxValue;
        if (pts.Count == 1) return (p - pts[0]).Length;
        var best = double.MaxValue;
        for (var i = 1; i < pts.Count; i++) best = Math.Min(best, DistanceToSegment(p, pts[i - 1], pts[i]));
        return best;
    }
}

internal static class Smoothing
{
    /// <summary>Drops points closer than <paramref name="minDistance"/> to the previous kept point (keeps the last).</summary>
    public static List<Point> Decimate(IReadOnlyList<Point> pts, double minDistance)
    {
        var o = new List<Point>(pts.Count);
        foreach (var p in pts)
            if (o.Count == 0 || (p - o[^1]).Length >= minDistance) o.Add(p);
        if (pts.Count > 1 && o[^1] != pts[^1]) o.Add(pts[^1]);
        return o;
    }

    /// <summary>Catmull-Rom spline through the points (8 segments per span).</summary>
    public static List<Point> Smooth(IReadOnlyList<Point> pts, int segments = 8)
    {
        if (pts.Count < 3) return pts.ToList();
        var o = new List<Point>(pts.Count * segments) { pts[0] };
        for (var i = 0; i < pts.Count - 1; i++)
        {
            var p0 = pts[Math.Max(i - 1, 0)];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = pts[Math.Min(i + 2, pts.Count - 1)];
            for (var s = 1; s <= segments; s++)
            {
                var t = s / (double)segments;
                double t2 = t * t, t3 = t2 * t;
                double C(double a, double b, double c, double d) => 0.5 * (2 * b + (-a + c) * t + (2 * a - 5 * b + 4 * c - d) * t2 + (-a + 3 * b - 3 * c + d) * t3);
                o.Add(new Point(C(p0.X, p1.X, p2.X, p3.X), C(p0.Y, p1.Y, p2.Y, p3.Y)));
            }
        }
        return o;
    }
}

/// <summary>Pixelate / blur on BGRA byte buffers (deterministic, no GPU effects so the flattened PNG matches the view).</summary>
internal static class PixelEffects
{
    /// <summary>Mosaic with square blocks of <paramref name="block"/> pixels, aligned to the region origin.</summary>
    public static byte[] Pixelate(byte[] src, int w, int h, int block)
    {
        block = Math.Clamp(block, 2, 256);
        var dst = new byte[src.Length];
        var stride = w * 4;
        for (var by = 0; by < h; by += block)
        for (var bx = 0; bx < w; bx += block)
        {
            int bw = Math.Min(block, w - bx), bh = Math.Min(block, h - by);
            long b = 0, g = 0, r = 0, n = bw * bh;
            for (var y = by; y < by + bh; y++)
            for (var x = bx; x < bx + bw; x++)
            {
                var i = y * stride + x * 4;
                b += src[i]; g += src[i + 1]; r += src[i + 2];
            }
            byte B = (byte)(b / n), G = (byte)(g / n), R = (byte)(r / n);
            for (var y = by; y < by + bh; y++)
            for (var x = bx; x < bx + bw; x++)
            {
                var i = y * stride + x * 4;
                dst[i] = B; dst[i + 1] = G; dst[i + 2] = R; dst[i + 3] = 255;
            }
        }
        return dst;
    }

    /// <summary>Three-pass box blur (≈ gaussian) with edge clamping; <paramref name="radius"/> in pixels.</summary>
    public static byte[] Blur(byte[] src, int w, int h, int radius)
    {
        radius = Math.Clamp(radius, 1, 100);
        var a = (byte[])src.Clone();
        var tmp = new byte[src.Length];
        for (var pass = 0; pass < 3; pass++)
        {
            BoxH(a, tmp, w, h, radius);
            BoxV(tmp, a, w, h, radius);
        }
        for (var i = 3; i < a.Length; i += 4) a[i] = 255;
        return a;
    }

    static void BoxH(byte[] s, byte[] d, int w, int h, int r)
    {
        var stride = w * 4;
        var div = 2 * r + 1;
        for (var y = 0; y < h; y++)
        {
            var row = y * stride;
            for (var c = 0; c < 3; c++)
            {
                var sum = 0;
                for (var k = -r; k <= r; k++) sum += s[row + Math.Clamp(k, 0, w - 1) * 4 + c];
                for (var x = 0; x < w; x++)
                {
                    d[row + x * 4 + c] = (byte)(sum / div);
                    sum += s[row + Math.Min(x + r + 1, w - 1) * 4 + c] - s[row + Math.Max(x - r, 0) * 4 + c];
                }
            }
        }
    }

    static void BoxV(byte[] s, byte[] d, int w, int h, int r)
    {
        var stride = w * 4;
        var div = 2 * r + 1;
        for (var x = 0; x < w; x++)
        {
            for (var c = 0; c < 3; c++)
            {
                var col = x * 4 + c;
                var sum = 0;
                for (var k = -r; k <= r; k++) sum += s[Math.Clamp(k, 0, h - 1) * stride + col];
                for (var y = 0; y < h; y++)
                {
                    d[y * stride + col] = (byte)(sum / div);
                    sum += s[Math.Min(y + r + 1, h - 1) * stride + col] - s[Math.Max(y - r, 0) * stride + col];
                }
            }
        }
    }

    /// <summary>Strength in DIPs for a line width: clamp(3 × width, 4…36).</summary>
    public static double Strength(double lineWidth) => Math.Clamp(lineWidth * 3, 4, 36);
}
