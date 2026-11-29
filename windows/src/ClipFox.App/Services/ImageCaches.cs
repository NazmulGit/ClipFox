using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipFox.App.Interop;
using ClipFox.Core;

namespace ClipFox.App.Services;

/// <summary>LRU cache of small, frozen clip thumbnails (decoded off the UI thread, capped size).</summary>
internal static class ThumbnailCache
{
    private const int Capacity = 400;
    private static readonly object Gate = new();
    private static readonly Dictionary<long, LinkedListNode<(long Id, BitmapSource? Image)>> Map = new();
    private static readonly LinkedList<(long Id, BitmapSource? Image)> Order = new();

    public static bool TryGet(long id, out BitmapSource? image)
    {
        lock (Gate)
        {
            if (Map.TryGetValue(id, out var node))
            {
                Order.Remove(node); Order.AddFirst(node);
                image = node.Value.Image;
                return true;
            }
        }
        image = null;
        return false;
    }

    /// <summary>Decodes the clip's image (PNG/JPEG/GIF) at <paramref name="px"/> pixels on a worker thread.</summary>
    public static Task<BitmapSource?> LoadAsync(long id, int px) => Task.Run(() =>
    {
        if (TryGet(id, out var cached)) return cached;
        BitmapSource? img = null;
        try
        {
            var store = AppServices.Store;
            foreach (var type in ClipTypes.ImageTypes)
            {
                var data = store.Data(id, type);
                if (data is null) continue;
                img = ImageConvert.Thumbnail(data, px);
                if (img is not null) break;
            }
        }
        catch { img = null; }
        Put(id, img);
        return img;
    });

    private static void Put(long id, BitmapSource? img)
    {
        lock (Gate)
        {
            if (Map.TryGetValue(id, out var old)) { Order.Remove(old); Map.Remove(id); }
            Map[id] = Order.AddFirst((id, img));
            while (Order.Count > Capacity)
            {
                var last = Order.Last!;
                Order.RemoveLast();
                Map.Remove(last.Value.Id);
            }
        }
    }

    public static void Invalidate(long id) { lock (Gate) { if (Map.Remove(id, out var n)) Order.Remove(n); } }
    public static void Clear() { lock (Gate) { Map.Clear(); Order.Clear(); } }
}

/// <summary>Source-app icons extracted from the process exe (cached by exe name; null when unavailable).</summary>
internal static class AppIconCache
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGet(string sourceApp, out ImageSource? icon) => Cache.TryGetValue(sourceApp, out icon);

    /// <summary>Must run on the UI thread (HICON → BitmapSource); cheap after the first call per app.</summary>
    public static ImageSource? Get(string sourceApp)
    {
        if (string.IsNullOrEmpty(sourceApp)) return null;
        if (Cache.TryGetValue(sourceApp, out var cached)) return cached;
        ImageSource? result = null;
        var path = SourceApps.PathFor(sourceApp);
        if (path is not null)
        {
            try
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (icon is not null)
                {
                    var bmp = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
                    bmp.Freeze();
                    result = bmp;
                }
            }
            catch { result = null; }
        }
        // Only cache misses for names we could resolve; an app that isn't running now may be found later.
        if (result is not null || path is not null) Cache[sourceApp] = result;
        return result;
    }
}
