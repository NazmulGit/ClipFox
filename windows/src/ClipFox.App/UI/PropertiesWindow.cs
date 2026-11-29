using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipFox.App.Infrastructure;
using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.UI;

/// <summary>Clip properties: description, quick-paste text, never auto delete, hotkey (+ global), group, formats.</summary>
internal sealed class PropertiesWindow : Window
{
    private readonly long _id;
    private readonly TextBox _desc = new() { Style = null };
    private readonly TextBox _quick = new();
    private readonly CheckBox _never = new() { Content = "Never auto delete" };
    private readonly HotkeyRecorder _hotkey = new();
    private readonly CheckBox _global = new() { Content = "Global (works in any app)" };
    private readonly ComboBox _group = new() { MinWidth = 220, DisplayMemberPath = "Name" };
    private readonly ListBox _formats = new() { MaxHeight = 150 };

    private sealed record GroupChoice(long Id, string Name);
    private sealed record FormatChoice(long FormatId, string Type, int Size)
    {
        public override string ToString() => $"{ClipTypes.DisplayName(Type)}  ·  {Type}  ·  {Size:N0} bytes";
    }

    public PropertiesWindow(long id)
    {
        _id = id;
        ThemeManager.Attach(this);
        Title = "Clip properties";
        Width = 520; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var clip = AppServices.Store.Clip(id);
        if (clip is null) { Loaded += (_, _) => Close(); return; }

        _desc.Style = (Style)FindResource("TextArea");
        _desc.Height = 70;
        _desc.Text = clip.Text;
        _quick.Text = clip.QuickPasteText;
        _never.IsChecked = clip.DontAutoDelete;
        _hotkey.Value = HotkeyService.DecodeClipShortcut(clip.Shortcut) ?? Hotkey.None;
        _hotkey.RequireModifier = false;
        _global.IsChecked = clip.GlobalShortcut;

        var groups = new List<GroupChoice> { new(ClipConstants.TopLevelParent, "(Top level)") };
        try { groups.AddRange(AppServices.Store.Groups().Where(g => g.Id != id).OrderBy(g => g.Text).Select(g => new GroupChoice(g.Id, g.Text))); } catch { }
        _group.ItemsSource = groups;
        _group.SelectedItem = groups.FirstOrDefault(g => g.Id == clip.ParentId) ?? groups[0];

        var stack = new StackPanel { Margin = new Thickness(16) };
        void Row(string label, UIElement el)
        {
            stack.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 4), FontWeight = FontWeights.SemiBold });
            stack.Children.Add(el);
        }
        Row(clip.IsGroup ? "Group name" : "Description", _desc);
        if (!clip.IsGroup) Row("Quick paste text (type it in the search box to find this clip)", _quick);
        var hk = new StackPanel { Orientation = Orientation.Horizontal };
        hk.Children.Add(_hotkey);
        _global.Margin = new Thickness(12, 0, 0, 0);
        _global.VerticalAlignment = VerticalAlignment.Center;
        hk.Children.Add(_global);
        Row(clip.IsGroup ? "Hotkey (opens the group)" : "Hotkey (pastes this clip)", hk);
        Row("Group", _group);
        stack.Children.Add(_never);
        _never.Margin = new Thickness(0, 10, 0, 0);

        if (!clip.IsGroup)
        {
            var formats = AppServices.Store.Formats(id).Select(f => new FormatChoice(f.Id, f.Type, f.Data.Length)).ToList();
            _formats.ItemsSource = formats;
            Row("Formats", _formats);
            var del = new Button { Content = "Delete format", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            del.Click += (_, _) => DeleteFormat();
            stack.Children.Add(del);
        }
        var info = $"Created {clip.Date.LocalDateTime:G}";
        if (clip.WasPasted) info += $"  ·  Last pasted {clip.LastPasteDate.LocalDateTime:G}";
        if (clip.SourceApp.Length > 0) info += $"  ·  From {SourceApps.DisplayName(clip.SourceApp)}";
        if (clip.IsLocked) info += "  ·  Locked note";
        stack.Children.Add(new TextBlock { Text = info, Margin = new Thickness(0, 12, 0, 0), Style = (Style)FindResource("Secondary") });

        var ok = new Button { Content = "Save", Style = (Style)FindResource("AccentButton"), MinWidth = 90, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        ok.Click += (_, _) => { if (Save()) Close(); };
        cancel.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        stack.Children.Add(buttons);
        Content = stack;

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !_hotkey.IsRecording) { e.Handled = true; Close(); } };
        AppServices.Vault.Changed += OnVaultChanged;
        Closed += (_, _) => AppServices.Vault.Changed -= OnVaultChanged;
    }

    private void OnVaultChanged()
    {
        if (AppServices.Store.Clip(_id) is { IsLocked: true } && AppServices.Store.VaultKey is null) Close();
    }

    private void DeleteFormat()
    {
        if (_formats.SelectedItem is not FormatChoice f) return;
        if (_formats.Items.Count <= 1) { Dialogs.Info(this, "Formats", "A clip needs at least one format. Delete the clip instead."); return; }
        if (!Dialogs.Confirm(this, "Delete format?", $"Remove {ClipTypes.DisplayName(f.Type)} from this clip?", "Delete", danger: true)) return;
        try
        {
            AppServices.Store.DeleteFormat(f.FormatId);
            _formats.ItemsSource = AppServices.Store.Formats(_id).Select(x => new FormatChoice(x.Id, x.Type, x.Data.Length)).ToList();
            ThumbnailCache.Invalidate(_id);
        }
        catch (Exception ex) { Log.Error("Delete format failed", ex); }
    }

    private bool Save()
    {
        var store = AppServices.Store;
        var clip = store.Clip(_id);
        if (clip is null) return true;
        clip.Text = _desc.Text.Trim().Length > 0 ? _desc.Text : clip.Text;
        clip.QuickPasteText = _quick.Text.Trim();
        clip.DontAutoDelete = _never.IsChecked == true;
        clip.Shortcut = HotkeyService.EncodeClipShortcut(_hotkey.Value.VirtualKey == 0 ? null : _hotkey.Value);
        clip.GlobalShortcut = _global.IsChecked == true && clip.Shortcut != 0;
        try
        {
            store.Update(clip);
            if (_group.SelectedItem is GroupChoice g && g.Id != clip.ParentId) store.Move(new[] { _id }, g.Id);
            App.Current?.RegisterClipHotkeys();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Saving properties failed", ex);
            Dialogs.Info(this, "Properties", "The changes couldn't be saved.");
            return false;
        }
    }
}
