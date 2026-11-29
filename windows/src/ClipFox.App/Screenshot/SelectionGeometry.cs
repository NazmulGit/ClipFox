// SelectionGeometry.cs — selection / handle / panel-placement maths for the overlay (port of the macOS
// ScreenshotGeometry). Selections are kept in monitor PIXELS (integers) so crops and the "W × H" badge are exact;
// panels are placed in DIPs.
using System.Windows;

namespace ClipFox.App.Screenshot;

internal enum ResizeHandle { TopLeft, Top, TopRight, Right, BottomRight, Bottom, BottomLeft, Left }

internal enum PanelSide { Below, Above, Right, Left, InsideBottom, InsideRight }

internal enum PanelAlign { Leading, Center, Trailing }

internal static class SelectionGeometry
{
    static bool MovesMinX(ResizeHandle h) => h is ResizeHandle.TopLeft or ResizeHandle.Left or ResizeHandle.BottomLeft;
    static bool MovesMaxX(ResizeHandle h) => h is ResizeHandle.TopRight or ResizeHandle.Right or ResizeHandle.BottomRight;
    static bool MovesMinY(ResizeHandle h) => h is ResizeHandle.TopLeft or ResizeHandle.Top or ResizeHandle.TopRight;
    static bool MovesMaxY(ResizeHandle h) => h is ResizeHandle.BottomLeft or ResizeHandle.Bottom or ResizeHandle.BottomRight;
    public static bool IsCorner(ResizeHandle h) => h is ResizeHandle.TopLeft or ResizeHandle.TopRight or ResizeHandle.BottomLeft or ResizeHandle.BottomRight;

    public static Rect Normalized(Point a, Point b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    /// <summary>Rounds to whole pixels and clips to the monitor.</summary>
    public static Rect Integral(Rect r, Rect bounds)
    {
        if (r.IsEmpty) return Rect.Empty;
        var x0 = Math.Clamp(Math.Round(r.Left), bounds.Left, bounds.Right);
        var y0 = Math.Clamp(Math.Round(r.Top), bounds.Top, bounds.Bottom);
        var x1 = Math.Clamp(Math.Round(r.Right), bounds.Left, bounds.Right);
        var y1 = Math.Clamp(Math.Round(r.Bottom), bounds.Top, bounds.Bottom);
        return new Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    /// <summary>Shifts <paramref name="r"/> (shrinking only if larger) so it lies inside <paramref name="bounds"/>.</summary>
    public static Rect KeepInside(Rect r, Rect bounds)
    {
        var w = Math.Min(r.Width, bounds.Width);
        var h = Math.Min(r.Height, bounds.Height);
        var x = Math.Clamp(r.X, bounds.Left, bounds.Right - w);
        var y = Math.Clamp(r.Y, bounds.Top, bounds.Bottom - h);
        return new Rect(x, y, w, h);
    }

    public static Rect Nudge(Rect r, double dx, double dy, Rect bounds) => KeepInside(new Rect(r.X + dx, r.Y + dy, r.Width, r.Height), bounds);

    public static Point HandleCenter(ResizeHandle h, Rect r) => h switch
    {
        ResizeHandle.TopLeft => new Point(r.Left, r.Top),
        ResizeHandle.Top => new Point(r.Left + r.Width / 2, r.Top),
        ResizeHandle.TopRight => new Point(r.Right, r.Top),
        ResizeHandle.Right => new Point(r.Right, r.Top + r.Height / 2),
        ResizeHandle.BottomRight => new Point(r.Right, r.Bottom),
        ResizeHandle.Bottom => new Point(r.Left + r.Width / 2, r.Bottom),
        ResizeHandle.BottomLeft => new Point(r.Left, r.Bottom),
        _ => new Point(r.Left, r.Top + r.Height / 2),
    };

    /// <summary>The handle within <paramref name="tolerance"/> of <paramref name="p"/>; corners win; edge handles are
    /// skipped on tiny selections so corners stay reachable.</summary>
    public static ResizeHandle? HitHandle(Point p, Rect r, double tolerance)
    {
        if (r.IsEmpty || (r.Width <= 0 && r.Height <= 0)) return null;
        ResizeHandle? best = null;
        var bestD = double.MaxValue;
        foreach (var h in new[] { ResizeHandle.TopLeft, ResizeHandle.TopRight, ResizeHandle.BottomRight, ResizeHandle.BottomLeft })
        {
            var c = HandleCenter(h, r);
            var d = Math.Max(Math.Abs(c.X - p.X), Math.Abs(c.Y - p.Y));
            if (d <= tolerance && d < bestD) { best = h; bestD = d; }
        }
        if (best is not null) return best;
        if (Math.Min(r.Width, r.Height) < tolerance * 3) return null;
        foreach (var h in new[] { ResizeHandle.Top, ResizeHandle.Right, ResizeHandle.Bottom, ResizeHandle.Left })
        {
            var c = HandleCenter(h, r);
            var d = Math.Max(Math.Abs(c.X - p.X), Math.Abs(c.Y - p.Y));
            if (d <= tolerance && d < bestD) { best = h; bestD = d; }
        }
        return best;
    }

    /// <summary>True when <paramref name="p"/> is on the border band of the selection (grab = move).</summary>
    public static bool IsOnBorder(Point p, Rect r, double band)
    {
        if (r.IsEmpty) return false;
        var outer = new Rect(r.X - band, r.Y - band, r.Width + 2 * band, r.Height + 2 * band);
        if (!outer.Contains(p)) return false;
        if (r.Width <= 2 * band || r.Height <= 2 * band) return true;
        var inner = new Rect(r.X + band, r.Y + band, r.Width - 2 * band, r.Height - 2 * band);
        return !inner.Contains(p);
    }

    /// <summary>Drags <paramref name="handle"/> to <paramref name="p"/>, keeping a minimum size, inside bounds, and
    /// optionally an aspect ratio (Shift).</summary>
    public static Rect Resize(Rect r, ResizeHandle handle, Point p, Rect bounds, double minSize = 2, double? aspect = null)
    {
        var px = Math.Clamp(p.X, bounds.Left, bounds.Right);
        var py = Math.Clamp(p.Y, bounds.Top, bounds.Bottom);
        double minX = r.Left, maxX = r.Right, minY = r.Top, maxY = r.Bottom;
        if (MovesMinX(handle)) minX = Math.Min(px, maxX - minSize);
        if (MovesMaxX(handle)) maxX = Math.Max(px, minX + minSize);
        if (MovesMinY(handle)) minY = Math.Min(py, maxY - minSize);
        if (MovesMaxY(handle)) maxY = Math.Max(py, minY + minSize);
        var o = new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
        if (aspect is double a && double.IsFinite(a) && a > 0)
        {
            if (IsCorner(handle))
            {
                double w = o.Width, h = o.Height;
                if (h <= 0 || w / h > a) h = w / a; else w = h * a;
                var ax = MovesMinX(handle) ? r.Right : r.Left;
                var ay = MovesMinY(handle) ? r.Bottom : r.Top;
                var maxW = MovesMinX(handle) ? ax - bounds.Left : bounds.Right - ax;
                var maxH = MovesMinY(handle) ? ay - bounds.Top : bounds.Bottom - ay;
                var s = Math.Min(1, Math.Min(maxW / Math.Max(w, 0.0001), maxH / Math.Max(h, 0.0001)));
                w = Math.Max(w * s, minSize);
                h = Math.Max(h * s, minSize);
                o = new Rect(MovesMinX(handle) ? ax - w : ax, MovesMinY(handle) ? ay - h : ay, w, h);
            }
            else if (handle is ResizeHandle.Left or ResizeHandle.Right)
            {
                var h = Math.Max(o.Width / a, minSize);
                o = new Rect(o.X, r.Top + r.Height / 2 - h / 2, o.Width, h);
            }
            else
            {
                var w = Math.Max(o.Height * a, minSize);
                o = new Rect(r.Left + r.Width / 2 - w / 2, o.Y, w, o.Height);
            }
            o = KeepInside(o, bounds);
        }
        return o;
    }

    /// <summary>Places a panel next to <paramref name="anchor"/> inside <paramref name="bounds"/> (same space). Tries
    /// <paramref name="sides"/> in order; else the last side clamped inside.</summary>
    public static (Rect Frame, PanelSide Side) PlacePanel(Size size, Rect anchor, Rect bounds, IReadOnlyList<PanelSide> sides,
                                                         PanelAlign align = PanelAlign.Trailing, double gap = 8)
    {
        Rect FrameFor(PanelSide side)
        {
            double x, y;
            switch (side)
            {
                case PanelSide.Below or PanelSide.Above or PanelSide.InsideBottom:
                    x = align switch { PanelAlign.Leading => anchor.Left, PanelAlign.Center => anchor.Left + anchor.Width / 2 - size.Width / 2, _ => anchor.Right - size.Width };
                    y = side == PanelSide.Below ? anchor.Bottom + gap : side == PanelSide.Above ? anchor.Top - gap - size.Height : anchor.Bottom - gap - size.Height;
                    break;
                default:
                    y = align switch { PanelAlign.Leading => anchor.Top, PanelAlign.Center => anchor.Top + anchor.Height / 2 - size.Height / 2, _ => anchor.Bottom - size.Height };
                    x = side == PanelSide.Right ? anchor.Right + gap : side == PanelSide.Left ? anchor.Left - gap - size.Width : anchor.Right - gap - size.Width;
                    break;
            }
            return new Rect(x, y, size.Width, size.Height);
        }
        bool Fits(Rect f, PanelSide side) => side is PanelSide.Below or PanelSide.Above or PanelSide.InsideBottom
            ? f.Top >= bounds.Top && f.Bottom <= bounds.Bottom && size.Width <= bounds.Width
            : f.Left >= bounds.Left && f.Right <= bounds.Right && size.Height <= bounds.Height;
        var list = sides.Count == 0 ? new[] { PanelSide.Below } : sides;
        foreach (var s in list)
        {
            var f = FrameFor(s);
            if (Fits(f, s)) return (KeepInside(f, bounds), s);
        }
        var last = list[^1];
        return (KeepInside(FrameFor(last), bounds), last);
    }

    /// <summary>Constrains <paramref name="b"/> to 45° steps from <paramref name="a"/> (Shift on lines/arrows).</summary>
    public static Point Constrain45(Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 0.0001) return b;
        var ang = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
        return new Point(a.X + len * Math.Cos(ang), a.Y + len * Math.Sin(ang));
    }

    /// <summary>Square / circle constraint (Shift on rectangles/ellipses).</summary>
    public static Point ConstrainSquare(Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var s = Math.Max(Math.Abs(dx), Math.Abs(dy));
        return new Point(a.X + Math.Sign(dx == 0 ? 1 : dx) * s, a.Y + Math.Sign(dy == 0 ? 1 : dy) * s);
    }
}
