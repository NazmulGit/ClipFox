using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.UI;

/// <summary>Per-row facts computed off the UI thread (format types are a DB call per clip).</summary>
internal sealed record ClipRowInfo(Clip Clip, bool HasImage, bool HasRich, bool HasFiles);

/// <summary>Quick Paste list row. Visibility properties are precomputed so the template needs no converters.</summary>
internal sealed class ClipRow : INotifyPropertyChanged
{
    public const string NoteSourceApp = StickyNoteMarker.SourceApp;
    public const string Glyph_Group = "\uE8B7", Glyph_Note = "\uE70B", Glyph_Lock = "\uE72E", Glyph_Pin = "\uE718",
        Glyph_File = "\uE8A5", Glyph_Rich = "\uE8D2", Glyph_Image = "\uEB9F", Glyph_History = "\uE81C";

    private ImageSource? _thumbnail;
    private ImageSource? _appIcon;
    private bool _thumbRequested;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Clip Clip { get; }
    public long Id => Clip.Id;
    public bool IsGroup => Clip.IsGroup;
    public bool IsLocked => Clip.IsLocked;
    public bool IsHiddenLocked { get; }
    public bool IsNote => Clip.SourceApp == NoteSourceApp;
    public bool HasImage { get; }
    public bool HasRich { get; }
    public bool HasFiles { get; }

    public string IndexLabel { get; }
    public Visibility IndexVisibility => IndexLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Text { get; }
    public FontWeight Weight => IsNote && !IsHiddenLocked || IsGroup ? FontWeights.SemiBold : FontWeights.Normal;
    public FontStyle TextStyle => IsHiddenLocked ? FontStyles.Italic : FontStyles.Normal;
    public string ToolTipText { get; }

    public string Glyph { get; }
    public Brush? GlyphBrush { get; }
    public Visibility GlyphVisibility => Glyph.Length > 0 && Thumbnail is null && Swatch is null ? Visibility.Visible : Visibility.Collapsed;

    public Brush? Swatch { get; }
    public Visibility SwatchVisibility => Swatch is not null ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Thumbnail
    {
        get
        {
            if (!_thumbRequested && HasImage && !IsHiddenLocked && AppServices.Settings.ShowThumbnails)
            {
                _thumbRequested = true;
                if (ThumbnailCache.TryGet(Id, out var cached)) _thumbnail = cached;
                else _ = LoadThumbnailAsync();
            }
            return _thumbnail;
        }
    }
    public Visibility ThumbVisibility => Thumbnail is not null ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? AppIcon
    {
        get => _appIcon;
        private set { _appIcon = value; Raise(nameof(AppIcon)); Raise(nameof(AppIconVisibility)); }
    }
    public Visibility AppIconVisibility => AppIcon is not null ? Visibility.Visible : Visibility.Collapsed;

    public string TimeText { get; }
    public Visibility TimeVisibility => TimeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RichVisibility { get; }
    public Visibility PinVisibility { get; }
    public Visibility LockBadgeVisibility { get; }
    public Visibility PastedVisibility { get; }
    public double TextMaxLines { get; }

    public ClipRow(ClipRowInfo info, int position, bool vaultUnlocked, Brush? noteBrush)
    {
        Clip = info.Clip;
        var ui = AppServices.Ui;
        var s = AppServices.Settings;
        IsHiddenLocked = Clip.IsLocked && !vaultUnlocked;
        HasImage = info.HasImage && !IsHiddenLocked;
        HasRich = info.HasRich && !IsHiddenLocked;
        HasFiles = info.HasFiles;
        IndexLabel = position is >= 0 and < 10 ? ((position + 1) % 10).ToString() : "";

        int lines = Math.Clamp(s.LinesPerRow, 1, 5);
        TextMaxLines = lines;
        if (IsHiddenLocked) Text = "Locked note · unlock to view";
        else
        {
            var raw = Clip.Text ?? "";
            var parts = raw.Replace("\r\n", "\n").Replace('\t', ' ').Split('\n')
                .Select(l => l.Length > 300 ? l[..300] : l).Where((l, i) => i < lines + 4).ToList();
            // Skip leading blank lines; show up to N non-empty-leading lines.
            while (parts.Count > 0 && parts[0].Trim().Length == 0) parts.RemoveAt(0);
            Text = string.Join("\n", parts.Take(lines)).TrimEnd();
            if (Text.Length == 0) Text = IsGroup ? "(unnamed group)" : "(empty)";
        }
        ToolTipText = IsHiddenLocked ? "Locked note" : (Clip.Text?.Length > 600 ? Clip.Text[..600] + "…" : Clip.Text ?? "");

        if (IsGroup) { Glyph = Glyph_Group; GlyphBrush = ThemeManager.Brush("Brush.Accent"); }
        else if (IsHiddenLocked) { Glyph = Glyph_Lock; GlyphBrush = ThemeManager.Brush("Brush.Lock"); }
        else if (IsNote) { Glyph = Glyph_Note; GlyphBrush = noteBrush ?? ThemeManager.Brush("Brush.Accent"); }
        else if (HasFiles && !HasImage) { Glyph = Glyph_File; GlyphBrush = ThemeManager.Brush("Brush.TextSecondary"); }
        else Glyph = "";

        if (!IsHiddenLocked && !IsGroup && ImageConvert.ParseHexColor(Clip.Text) is { } color)
        {
            var b = new SolidColorBrush(color); b.Freeze();
            Swatch = b;
        }

        TimeText = ui.ShowRelativeTimestamps && !IsGroup ? RelativeTime(Clip.Date) : "";
        RichVisibility = HasRich && ui.ShowFormatBadges ? Visibility.Visible : Visibility.Collapsed;
        PinVisibility = Clip.IsSticky ? Visibility.Visible : Visibility.Collapsed;
        LockBadgeVisibility = Clip.IsLocked && !IsHiddenLocked ? Visibility.Visible : Visibility.Collapsed;
        PastedVisibility = Clip.WasPasted && !IsGroup ? Visibility.Visible : Visibility.Collapsed;

        if (ui.ShowSourceAppIcon && !IsGroup && !IsNote && Glyph.Length == 0 && Clip.SourceApp.Length > 0)
        {
            if (AppIconCache.TryGet(Clip.SourceApp, out var icon)) _appIcon = icon;
            else _ = LoadIconAsync();
        }
    }

    private async Task LoadThumbnailAsync()
    {
        var img = await ThumbnailCache.LoadAsync(Id, 96);
        if (img is null) return;
        _thumbnail = img;
        Raise(nameof(Thumbnail)); Raise(nameof(ThumbVisibility)); Raise(nameof(GlyphVisibility));
    }

    private async Task LoadIconAsync()
    {
        await Task.Yield(); // let the row render first; icon extraction happens on the UI thread but is cached per app
        AppIcon = AppIconCache.Get(Clip.SourceApp);
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static string RelativeTime(DateTimeOffset date)
    {
        var now = DateTimeOffset.Now;
        var d = now - date;
        if (d.TotalSeconds < 0) return date.LocalDateTime.ToString("t");
        if (d.TotalSeconds < 60) return "now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes}m";
        if (d.TotalHours < 24 && date.LocalDateTime.Date == now.LocalDateTime.Date) return date.LocalDateTime.ToString("t");
        if (d.TotalDays < 2 && date.LocalDateTime.Date == now.LocalDateTime.Date.AddDays(-1)) return "Yesterday";
        if (d.TotalDays < 7) return date.LocalDateTime.ToString("ddd");
        return date.LocalDateTime.Year == now.Year ? date.LocalDateTime.ToString("d MMM") : date.LocalDateTime.ToString("d MMM yyyy");
    }
}

/// <summary>Groups sidebar node (nested).</summary>
internal sealed class GroupNode
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public string Glyph { get; init; } = ClipRow.Glyph_Group;
    public List<GroupNode> Children { get; } = new();
}
