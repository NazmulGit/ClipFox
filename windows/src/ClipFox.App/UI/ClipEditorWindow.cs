using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ClipFox.App.Infrastructure;
using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.UI;

/// <summary>
/// Built-in clip editor (RichTextBox). New clip / edit clip / sticky-note mode (title, Pin to top, Lock this note,
/// Show on desktop, colour). Saves plain text + RTF (RTF only when the text has formatting or the clip had RTF).
/// </summary>
internal sealed class ClipEditorWindow : Window
{
    private readonly long? _id;
    private readonly bool _noteMode;
    private readonly RichTextBox _rtb;
    private readonly TextBox? _titleBox;
    private readonly CheckBox? _pin, _lock, _desktop;
    private readonly ComboBox? _color;
    private bool _hadRtf;
    private bool _dirty;
    private bool _closingForLock;

    public ClipEditorWindow(long? id, bool noteMode)
    {
        _id = id;
        _noteMode = noteMode;
        ThemeManager.Attach(this);
        Title = id is null ? (noteMode ? "New sticky note" : "New clip") : (noteMode ? "Edit sticky note" : "Edit clip");
        Width = 560; Height = noteMode ? 480 : 420;
        MinWidth = 360; MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var root = new DockPanel { Margin = new Thickness(12) };

        // toolbar
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        ToggleButton Tool(string glyph, string tip, ICommand cmd)
        {
            var b = new ToggleButton { Content = glyph, ToolTip = tip, Style = (Style)FindResource("IconToggle"), Command = cmd };
            tools.Children.Add(b);
            return b;
        }
        _rtb = new RichTextBox
        {
            AcceptsTab = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(6),
            BorderThickness = new Thickness(1), FontSize = 14,
        };
        _rtb.SetResourceReference(Control.BackgroundProperty, "Brush.Control");
        _rtb.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        _rtb.SetResourceReference(Control.BorderBrushProperty, "Brush.ControlBorder");
        _rtb.SetResourceReference(TextBoxBase.CaretBrushProperty, "Brush.Text");
        Tool("\uE8DD", "Bold (Ctrl+B)", EditingCommands.ToggleBold).CommandTarget = _rtb;
        Tool("\uE8DB", "Italic (Ctrl+I)", EditingCommands.ToggleItalic).CommandTarget = _rtb;
        Tool("\uE8DC", "Underline (Ctrl+U)", EditingCommands.ToggleUnderline).CommandTarget = _rtb;
        Tool("\uE8FD", "Bullets", EditingCommands.ToggleBullets).CommandTarget = _rtb;
        Tool("\uE8E8", "Larger", EditingCommands.IncreaseFontSize).CommandTarget = _rtb;
        Tool("\uE8E7", "Smaller", EditingCommands.DecreaseFontSize).CommandTarget = _rtb;
        DockPanel.SetDock(tools, Dock.Top);

        // footer
        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var save = new Button { Content = "Save", Style = (Style)FindResource("AccentButton"), MinWidth = 90, IsDefault = false };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        save.Click += async (_, _) => { if (await SaveAsync()) Close(); };
        cancel.Click += (_, _) => Close();
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btns.Children.Add(save); btns.Children.Add(cancel);
        DockPanel.SetDock(btns, Dock.Right);
        footer.Children.Add(btns);
        footer.Children.Add(new TextBlock { Text = "Ctrl+S saves", VerticalAlignment = VerticalAlignment.Center, Style = (Style)FindResource("Secondary") });
        DockPanel.SetDock(footer, Dock.Bottom);

        if (noteMode)
        {
            var opts = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            _pin = new CheckBox { Content = "Pin to top", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
            _lock = new CheckBox { Content = "Lock this note", Margin = new Thickness(0, 0, 16, 0) };
            _desktop = new CheckBox { Content = "Show on desktop", IsChecked = id is null, Margin = new Thickness(0, 0, 16, 0) };
            _color = new ComboBox { MinWidth = 110, ItemsSource = StickyNotes.ColorNames.Select(c => char.ToUpperInvariant(c[0]) + c[1..]).ToList() };
            opts.Children.Add(_pin); opts.Children.Add(_lock); opts.Children.Add(_desktop);
            var colorRow = new StackPanel { Orientation = Orientation.Horizontal };
            colorRow.Children.Add(new TextBlock { Text = "Colour", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            colorRow.Children.Add(_color);
            opts.Children.Add(colorRow);
            DockPanel.SetDock(opts, Dock.Bottom);
            root.Children.Add(footer);
            root.Children.Add(opts);

            var titleRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            titleRow.Children.Add(new TextBlock { Text = "Title", Width = 50, VerticalAlignment = VerticalAlignment.Center });
            _titleBox = new TextBox { ToolTip = "Optional; shown in the list" };
            titleRow.Children.Add(_titleBox);
            DockPanel.SetDock(titleRow, Dock.Top);
            root.Children.Add(titleRow);
        }
        else root.Children.Add(footer);
        root.Children.Add(tools);
        root.Children.Add(_rtb);
        Content = root;

        Load();
        _rtb.TextChanged += (_, _) => _dirty = true;
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; if (await SaveAsync()) Close(); }
            else if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
        Closing += (_, e) =>
        {
            if (_dirty && !_closingForLock && !Dialogs.Confirm(this, "Discard changes?", "Your edits haven't been saved.", "Discard", "Keep editing"))
                e.Cancel = true;
        };
        AppServices.Vault.Changed += OnVaultChanged;
        Closed += (_, _) => AppServices.Vault.Changed -= OnVaultChanged;
        Loaded += (_, _) => { (_titleBox is not null && _id is null ? (IInputElement)_titleBox : _rtb).Focus(); _dirty = false; };
    }

    private void OnVaultChanged()
    {
        if (_id is long id && AppServices.Store.Clip(id) is { IsLocked: true } && AppServices.Store.VaultKey is null)
        {
            // Never keep a locked note's text on screen after the vault locks.
            _closingForLock = true;
            _rtb.Document = new FlowDocument();
            Close();
            AppServices.ShowMessage("The editor closed because locked notes were locked");
        }
    }

    private void Load()
    {
        var store = AppServices.Store;
        if (_noteMode && _color is not null)
        {
            string color = _id is long nid ? StickyNotes.ColorOf(nid) : "yellow";
            _color.SelectedIndex = Math.Max(0, Array.IndexOf(StickyNotes.ColorNames, color));
        }
        if (_id is not long id) { _rtb.Document = new FlowDocument(new Paragraph()); return; }
        var clip = store.Clip(id);
        if (clip is null) return;
        if (_pin is not null) _pin.IsChecked = clip.IsSticky;
        if (_lock is not null) { _lock.IsChecked = clip.IsLocked; _lock.IsEnabled = !clip.IsLocked; }
        var rtf = store.Data(id, ClipTypes.Rtf);
        var textBytes = store.Data(id, ClipTypes.PlainText);
        var text = textBytes is null ? "" : Encoding.UTF8.GetString(textBytes);
        if (rtf is not null && RichText.LoadRtf(rtf) is { } doc) { _rtb.Document = doc; _hadRtf = true; }
        else _rtb.Document = new FlowDocument(new Paragraph(new Run(text)));
        if (_titleBox is not null)
        {
            var auto = ClipboardMonitor.Describe(text, null, null, AppServices.Settings.DescTextSize);
            _titleBox.Text = clip.Text == auto ? "" : clip.Text;
        }
    }

    private bool HasFormatting()
    {
        if (_hadRtf) return true;
        foreach (var block in _rtb.Document.Blocks)
        {
            if (block is List) return true;
            if (block is Paragraph p && Inlines(p.Inlines)) return true;
        }
        return false;

        bool Inlines(InlineCollection inlines)
        {
            foreach (var i in inlines)
            {
                if (i is Bold or Italic or Underline or Hyperlink) return true;
                if (i.FontWeight != FontWeights.Normal || i.FontStyle != FontStyles.Normal || i.TextDecorations?.Count > 0) return true;
                if (i.ReadLocalValue(TextElement.FontSizeProperty) != DependencyProperty.UnsetValue) return true;
                if (i is Span s && Inlines(s.Inlines)) return true;
            }
            return false;
        }
    }

    private async Task<bool> SaveAsync()
    {
        var store = AppServices.Store;
        var text = new TextRange(_rtb.Document.ContentStart, _rtb.Document.ContentEnd).Text.TrimEnd('\r', '\n');
        if (text.Length == 0 && _id is null) { AppServices.ShowMessage("Nothing to save"); return false; }
        var formats = new List<ClipFormat> { new(ClipTypes.PlainText, Encoding.UTF8.GetBytes(text)) };
        if (HasFormatting() && RichText.DocumentToRtf(_rtb.Document) is { } rtf) formats.Add(new ClipFormat(ClipTypes.Rtf, rtf));
        int max = AppServices.Settings.DescTextSize;
        var title = _titleBox?.Text.Trim() ?? "";
        var description = title.Length > 0 ? title : ClipboardMonitor.Describe(text, null, null, max);
        if (description.Length == 0) description = _noteMode ? "Note" : "Clip";
        try
        {
            long id;
            if (_id is long existing)
            {
                id = existing;
                // Keep images / files; replace text formats (stale HTML dropped).
                var keep = store.Formats(id).Where(f => f.Type is not (ClipTypes.PlainText or ClipTypes.Rtf or ClipTypes.Html or ClipTypes.Utf16PlainText));
                formats.AddRange(keep);
                store.ReplaceFormats(id, formats, description);
                if (_noteMode && _pin is not null && store.Clip(id) is { } c)
                {
                    if (_pin.IsChecked == true && !c.IsSticky) store.MakeTopSticky(id, false);
                    else if (_pin.IsChecked != true && c.IsSticky) store.RemoveSticky(id);
                }
            }
            else
            {
                var opts = new AddOptions { AllowDuplicates = true, MakeTopSticky = _noteMode && _pin?.IsChecked == true };
                var r = store.AddClip(formats, description, _noteMode ? ClipRow.NoteSourceApp : "", ClipConstants.TopLevelParent, opts);
                if (r.Kind == AddResultKind.Rejected) { AppServices.ShowMessage("The clip couldn't be saved"); return false; }
                id = r.Id;
            }
            _dirty = false;
            if (_noteMode)
            {
                if (_color?.SelectedIndex is int ci && ci >= 0) StickyNotes.SetColor(id, StickyNotes.ColorNames[ci]);
                if (_lock?.IsChecked == true && store.Clip(id) is { IsLocked: false })
                {
                    int n = await AppServices.Vault.LockClipsAsync(new[] { id }, this);
                    if (n == 0) Dialogs.Info(this, "Note saved", "The note was saved but not locked.");
                }
                if (_desktop?.IsChecked == true) StickyNotes.Show(id);
            }
            return true;
        }
        catch (ClipStoreException ex) when (ex.Kind == ClipStoreException.Reason.Locked)
        {
            Dialogs.Info(this, "Locked", "Unlock your locked notes to save this one.");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("Saving clip failed", ex);
            Dialogs.Info(this, "Save", "The clip couldn't be saved.");
            return false;
        }
    }
}
