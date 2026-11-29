// ScreenshotSettingsPage.cs — Settings › Screenshots: shortcuts (recorders + PrtScn note), after-capture actions,
// saving (format, quality, folder, file-name template), capture options, Beautify defaults with preview, and Upload
// (provider, provider fields, secrets in Credential Manager, test, notices, privacy text, history).
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipFox.Core;
using ClipFox.Core.Beautify;
using ClipFox.Core.Upload;

namespace ClipFox.App.Screenshot;

public class ScreenshotSettingsPage : UserControl
{
    static AppSettings S => ScreenshotOutput.Settings;
    static void Save() => ScreenshotOutput.SaveSettings();

    readonly TextBlock _hotkeyProblems = new() { Foreground = Brushes.DarkRed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    readonly Dictionary<string, HotkeyRecorder> _recorders = [];
    readonly StackPanel _providerFields = new();
    readonly TextBlock _providerStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    readonly ListBox _history = new() { Height = 170, Margin = new Thickness(0, 4, 0, 4) };
    readonly TextBlock _templatePreview = new() { Foreground = Brushes.Gray, Margin = new Thickness(118, 0, 0, 4) };

    public ScreenshotSettingsPage()
    {
        var root = new StackPanel { Margin = new Thickness(16), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        BuildShortcuts(root);
        BuildActions(root);
        BuildSaving(root);
        BuildCapture(root);
        BuildBeautify(root);
        BuildUpload(root);
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Loaded += (_, _) => { ScreenshotService.HotkeysChanged += RefreshHotkeys; RefreshHotkeys(); RefreshHistory(); };
        Unloaded += (_, _) => { ScreenshotService.HotkeysChanged -= RefreshHotkeys; Save(); };
    }

    // ───────────── helpers ─────────────

    static TextBlock Header(string s) => new() { Text = s, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) };
    static TextBlock Note(string s) => new() { Text = s, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 6) };

    static StackPanel Row(string label, UIElement control, double labelWidth = 118)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
        sp.Children.Add(new TextBlock { Text = label, Width = labelWidth, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(control);
        return sp;
    }

    static CheckBox Check(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 3, 0, 3) };
        c.Click += (_, _) => { set(c.IsChecked == true); Save(); };
        return c;
    }

    static ComboBox Combo<T>(IEnumerable<T> values, Func<T, string> title, T current, Action<T> set, double width = 220)
    {
        var cb = new ComboBox { Width = width };
        var list = values.ToList();
        foreach (var v in list) cb.Items.Add(title(v));
        cb.SelectedIndex = Math.Max(0, list.FindIndex(v => EqualityComparer<T>.Default.Equals(v, current)));
        cb.SelectionChanged += (_, _) => { if (cb.SelectedIndex >= 0) { set(list[cb.SelectedIndex]); Save(); } };
        return cb;
    }

    static Button Btn(string text, Action click, double left = 6)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(left, 0, 0, 0) };
        b.Click += (_, _) => click();
        return b;
    }

    // ───────────── shortcuts ─────────────

    void BuildShortcuts(StackPanel root)
    {
        root.Children.Add(Header("Shortcuts"));
        foreach (var (name, label) in new[] { (ScreenshotService.AreaHotkey, "Capture area"), (ScreenshotService.WindowHotkey, "Capture window"), (ScreenshotService.FullScreenHotkey, "Capture full screen") })
        {
            var rec = new HotkeyRecorder(ScreenshotService.ConfiguredHotkey(name));
            var n = name;
            rec.HotkeyChanged += k => ScreenshotService.SetHotkey(n, k);
            _recorders[name] = rec;
            var row = Row(label, rec);
            row.Children.Add(Btn("Capture now", () =>
            {
                switch (n)
                {
                    case ScreenshotService.WindowHotkey: ScreenshotService.CaptureWindow(); break;
                    case ScreenshotService.FullScreenHotkey: ScreenshotService.CaptureFullScreen(); break;
                    default: ScreenshotService.CaptureArea(); break;
                }
            }, 8));
            root.Children.Add(row);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(118, 4, 0, 0) };
        buttons.Children.Add(Btn("Restore defaults", ScreenshotService.RestoreDefaultHotkeys, 0));
        root.Children.Add(buttons);
        root.Children.Add(_hotkeyProblems);
        root.Children.Add(Note("PrintScreen is the default, like Lightshot. On Windows 11 the Print screen key opens the Snipping Tool unless you turn off " +
                               "Settings › Accessibility › Keyboard › “Use the Print screen key to open screen capture”. If PrintScreen can't be used, ClipFox falls back to Ctrl+Shift+4."));
        var open = new Button { Content = "Open Windows keyboard settings", Padding = new Thickness(10, 2, 10, 2), HorizontalAlignment = HorizontalAlignment.Left };
        open.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:easeofaccess-keyboard") { UseShellExecute = true }); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };
        root.Children.Add(open);
    }

    void RefreshHotkeys()
    {
        foreach (var (name, rec) in _recorders)
        {
            var configured = ScreenshotService.ConfiguredHotkey(name);
            var active = ScreenshotService.ActiveHotkeys.TryGetValue(name, out var a) ? a : (Hotkey?)null;
            rec.SetHotkey(configured, active is { } k && k != configured ? k : null);
        }
        _hotkeyProblems.Text = string.Join("\n", ScreenshotService.HotkeyProblems.Values);
        _hotkeyProblems.Visibility = _hotkeyProblems.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ───────────── actions ─────────────

    static void BuildActions(StackPanel root)
    {
        root.Children.Add(Header("After capture"));
        root.Children.Add(Row("Enter key", Combo(ScreenshotActions.All, a => a == ScreenshotActions.Editor ? "Nothing (keep editing)" : ScreenshotActions.Title(a),
            ScreenshotActions.Sanitize(S.ScreenshotDefaultAction, ScreenshotActions.Copy), v => S.ScreenshotDefaultAction = v)));
        root.Children.Add(Row("Full-screen key", Combo(ScreenshotActions.All, ScreenshotActions.Title,
            ScreenshotActions.Sanitize(S.ScreenshotFullScreenAction, ScreenshotActions.Copy), v => S.ScreenshotFullScreenAction = v)));
        root.Children.Add(Row("Window click", Combo(ScreenshotActions.All, ScreenshotActions.Title,
            ScreenshotActions.Sanitize(S.ScreenshotWindowAction, ScreenshotActions.Editor), v => S.ScreenshotWindowAction = v)));
        root.Children.Add(Check("Add every screenshot to the ClipFox history", S.ScreenshotAddToHistory, v => S.ScreenshotAddToHistory = v));
        root.Children.Add(Note("Hold Ctrl while releasing the mouse to copy instantly. Esc or right-click cancels."));
    }

    // ───────────── saving ─────────────

    void BuildSaving(StackPanel root)
    {
        root.Children.Add(Header("Saving"));
        var quality = new Slider { Minimum = 60, Maximum = 100, Width = 200, Value = ScreenshotFormats.ClampJpegQuality(S.ScreenshotJpegQuality) * 100, VerticalAlignment = VerticalAlignment.Center };
        var qLabel = new TextBlock { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Text = $"{(int)quality.Value}%" };
        quality.ValueChanged += (_, e) => { qLabel.Text = $"{(int)e.NewValue}%"; S.ScreenshotJpegQuality = Math.Round(e.NewValue) / 100; };
        quality.LostMouseCapture += (_, _) => Save();
        quality.LostKeyboardFocus += (_, _) => Save();
        var qRow = Row("JPEG quality", quality);
        qRow.Children.Add(qLabel);
        qRow.IsEnabled = ScreenshotFormats.Sanitize(S.ScreenshotFormat) == ScreenshotFormats.Jpg;
        root.Children.Add(Row("Format", Combo(ScreenshotFormats.All, f => f.ToUpperInvariant(), ScreenshotFormats.Sanitize(S.ScreenshotFormat),
            v => { S.ScreenshotFormat = v; qRow.IsEnabled = v == ScreenshotFormats.Jpg; RefreshTemplatePreview(); }, 100)));
        root.Children.Add(qRow);
        root.Children.Add(Check("Ask where to save (otherwise save straight into the folder)", S.ScreenshotAskWhereToSave, v => S.ScreenshotAskWhereToSave = v));

        var folder = new TextBox { Width = 360, Text = S.GetScreenshotSaveFolder(), VerticalContentAlignment = VerticalAlignment.Center };
        folder.LostKeyboardFocus += (_, _) => { S.ScreenshotSaveFolder = folder.Text.Trim(); Save(); folder.Text = S.GetScreenshotSaveFolder(); };
        var fRow = Row("Folder", folder);
        fRow.Children.Add(Btn("Browse…", () =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Screenshot folder", InitialDirectory = S.GetScreenshotSaveFolder() };
            if (dlg.ShowDialog() == true) { S.ScreenshotSaveFolder = dlg.FolderName; Save(); folder.Text = S.GetScreenshotSaveFolder(); }
        }));
        fRow.Children.Add(Btn("Open", () =>
        {
            try
            {
                var f = S.GetScreenshotSaveFolder();
                System.IO.Directory.CreateDirectory(f);
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { f }, UseShellExecute = false });
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { ScreenshotOutput.Hud(e.Message); }
        }));
        fRow.Children.Add(Btn("Default", () => { S.ScreenshotSaveFolder = ""; Save(); folder.Text = S.GetScreenshotSaveFolder(); }));
        root.Children.Add(fRow);

        var template = new TextBox { Width = 360, Text = S.ScreenshotNameTemplate, VerticalContentAlignment = VerticalAlignment.Center };
        template.TextChanged += (_, _) => { S.ScreenshotNameTemplate = template.Text.Length > 200 ? template.Text[..200] : template.Text; RefreshTemplatePreview(); };
        template.LostKeyboardFocus += (_, _) => Save();
        root.Children.Add(Row("File name", template));
        root.Children.Add(_templatePreview);
        root.Children.Add(Note("Tokens: yyyy yy MMMM MMM MM dd EEEE EEE HH hh mm ss SSS a. Text in 'single quotes' is literal. Existing files are never overwritten (“Name 2.png”, …)."));
        RefreshTemplatePreview();
    }

    void RefreshTemplatePreview() =>
        _templatePreview.Text = "Example: " + ScreenshotFileName.Format(S.ScreenshotNameTemplate, DateTime.Now) + "." + ScreenshotFormats.Sanitize(S.ScreenshotFormat);

    // ───────────── capture ─────────────

    static void BuildCapture(StackPanel root)
    {
        root.Children.Add(Header("Capture"));
        root.Children.Add(Row("Delay", Combo(ScreenshotFormats.DelayChoices, d => d == 0 ? "None" : $"{d} seconds",
            ScreenshotFormats.SanitizeDelay(S.ScreenshotDelaySeconds), v => S.ScreenshotDelaySeconds = v, 120)));
        var dim = new Slider { Minimum = 0, Maximum = 0.85, Width = 200, Value = ScreenshotFormats.ClampDimOpacity(S.ScreenshotDimOpacity), VerticalAlignment = VerticalAlignment.Center };
        var dimLabel = new TextBlock { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Text = $"{(int)(dim.Value * 100)}%" };
        dim.ValueChanged += (_, e) => { S.ScreenshotDimOpacity = Math.Round(e.NewValue, 2); dimLabel.Text = $"{(int)(e.NewValue * 100)}%"; };
        dim.LostMouseCapture += (_, _) => Save();
        var dRow = Row("Dim outside", dim);
        dRow.Children.Add(dimLabel);
        root.Children.Add(dRow);
        root.Children.Add(Check("Show the magnifier with the pixel colour", S.ScreenshotShowMagnifier, v => S.ScreenshotShowMagnifier = v));
        root.Children.Add(Check("Include the mouse pointer", S.ScreenshotIncludeCursor, v => S.ScreenshotIncludeCursor = v));
        root.Children.Add(Check("Remember the last annotation tool", S.ScreenshotRememberTool, v => S.ScreenshotRememberTool = v));
    }

    // ───────────── beautify ─────────────

    static void BuildBeautify(StackPanel root)
    {
        root.Children.Add(Header("Beautify"));
        root.Children.Add(Check("Apply Beautify to every screenshot", S.BeautifyAutoApply, v => S.BeautifyAutoApply = v));
        root.Children.Add(Note("Default style for Ctrl+B in the editor and for automatic Beautify. Transparent backgrounds are kept in PNG only."));
        var controls = new BeautifyControls(S.GetBeautifyDefaultStyle(), showEnableToggle: false);
        controls.Changed += st => { S.SetBeautifyDefaultStyle(st); Save(); };
        root.Children.Add(controls);
        root.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0),
            Children = { Btn("Reset", () => { S.SetBeautifyDefaultStyle(BeautifyPresets.Default); Save(); controls.SetStyle(BeautifyPresets.Default); }, 0) },
        });
    }

    // ───────────── upload ─────────────

    void BuildUpload(StackPanel root)
    {
        root.Children.Add(Header("Upload & share"));
        var kinds = new List<UploadProviderKind?> { null };
        kinds.AddRange(UploadProviders.All.Select(k => (UploadProviderKind?)k));
        root.Children.Add(Row("Provider", Combo(kinds, k => k is { } v ? UploadProviders.Title(v) : "Off (don't upload)", S.GetUploadProvider(),
            v => { S.SetUploadProvider(v); BuildProviderFields(); }, 300)));
        root.Children.Add(_providerFields);
        root.Children.Add(_providerStatus);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(118, 6, 0, 0) };
        actions.Children.Add(Btn("Test upload", TestUpload, 0));
        actions.Children.Add(Btn("Reset upload notices", () => { ScreenshotUploads.Service.Consent.ResetRemembered(); ScreenshotOutput.Hud("Upload notices will be shown again."); }));
        root.Children.Add(actions);
        root.Children.Add(Note(
            "Privacy: nothing is uploaded unless you press Upload, Share or Search similar. Before the first upload to a host ClipFox shows which host " +
            "receives the image; anyone with the link can view it. ClipFox is not affiliated with any provider. Catbox keeps files permanently and " +
            "ClipFox can't delete them; Litterbox deletes them after the time you choose; Imgur uploads made with your own Client-ID can be deleted below. " +
            "Secrets (Imgur Client-ID, custom header value) are stored in Windows Credential Manager, not in settings.json. " +
            "ClipFox never uploads to prnt.sc / Lightshot's servers (there is no public API)."));

        root.Children.Add(new TextBlock { Text = "Recent uploads", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
        root.Children.Add(_history);
        var hButtons = new StackPanel { Orientation = Orientation.Horizontal };
        hButtons.Children.Add(Btn("Copy link", () => { if (SelectedUpload() is { } u) TrySetText(u.Url); }, 0));
        hButtons.Children.Add(Btn("Open", () => { if (SelectedUpload() is { } u && u.Url.StartsWith("https://", StringComparison.Ordinal)) Open(u.Url); }));
        hButtons.Children.Add(Btn("Delete from Imgur", async () => await DeleteRemote()));
        hButtons.Children.Add(Btn("Forget", () => { if (SelectedUpload() is { } u) { ScreenshotUploads.Service.History.Remove(u.Id); RefreshHistory(); } }));
        hButtons.Children.Add(Btn("Clear history", () => { ScreenshotUploads.Service.History.Clear(); RefreshHistory(); }));
        root.Children.Add(hButtons);
        root.Children.Add(Note("The last 200 uploads are kept in %APPDATA%\\ClipFox\\uploads.json (readable only by you)."));
        BuildProviderFields();
    }

    static Button Btn(string text, Func<Task> click, double left = 6)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(left, 0, 0, 0) };
        b.Click += async (_, _) => { b.IsEnabled = false; try { await click(); } finally { b.IsEnabled = true; } };
        return b;
    }

    void BuildProviderFields()
    {
        _providerFields.Children.Clear();
        var kind = S.GetUploadProvider();
        switch (kind)
        {
            case UploadProviderKind.Catbox:
                _providerFields.Children.Add(Note("Free, no account. Files are public and kept permanently on files.catbox.moe."));
                break;
            case UploadProviderKind.Litterbox:
                _providerFields.Children.Add(Row("Keep for", Combo(LitterboxDuration.All, LitterboxDuration.Title, LitterboxDuration.Sanitize(S.UploadLitterboxTime),
                    v => S.UploadLitterboxTime = v, 140)));
                _providerFields.Children.Add(Note("Free, temporary, no account (litter.catbox.moe)."));
                break;
            case UploadProviderKind.ZeroX0:
            {
                var hours = new TextBox { Width = 80, Text = S.UploadZeroExpiresHours.ToString(CultureInfo.InvariantCulture) };
                hours.LostKeyboardFocus += (_, _) =>
                {
                    S.UploadZeroExpiresHours = int.TryParse(hours.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var h) ? Math.Clamp(h, 0, 24 * 365) : 0;
                    hours.Text = S.UploadZeroExpiresHours.ToString(CultureInfo.InvariantCulture);
                    Save();
                };
                _providerFields.Children.Add(Row("Expires (hours)", hours));
                _providerFields.Children.Add(Check("Hard-to-guess link", S.UploadZeroSecret, v => S.UploadZeroSecret = v));
                _providerFields.Children.Add(Note("0 = the server's default retention."));
                break;
            }
            case UploadProviderKind.Imgur:
                _providerFields.Children.Add(SecretRow("Client-ID", UploadSecretKeys.ImgurClientId));
                _providerFields.Children.Add(Note("Use your own Imgur application Client-ID (api.imgur.com/oauth2/addclient). ClipFox ships none."));
                break;
            case UploadProviderKind.Custom:
            {
                var endpoint = new TextBox { Width = 360, Text = S.UploadEndpoint };
                endpoint.LostKeyboardFocus += (_, _) => { S.UploadEndpoint = endpoint.Text.Trim(); Save(); RefreshStatus(); };
                _providerFields.Children.Add(Row("Endpoint (https)", endpoint));
                var field = new TextBox { Width = 160, Text = S.UploadFieldName };
                field.LostKeyboardFocus += (_, _) => { S.UploadFieldName = field.Text.Trim(); Save(); RefreshStatus(); };
                _providerFields.Children.Add(Row("File field name", field));
                var key = new TextBox { Width = 160, Text = S.UploadResponseKey };
                key.LostKeyboardFocus += (_, _) => { S.UploadResponseKey = key.Text.Trim(); Save(); RefreshStatus(); };
                _providerFields.Children.Add(Row("JSON key path", key));
                _providerFields.Children.Add(Note("Empty = the answer is the link as plain text. Otherwise a dotted path such as data.link (numbers index arrays)."));
                var header = new TextBox { Width = 160, Text = S.UploadHeaderName };
                header.LostKeyboardFocus += (_, _) => { S.UploadHeaderName = header.Text.Trim(); Save(); RefreshStatus(); };
                _providerFields.Children.Add(Row("Header name", header));
                _providerFields.Children.Add(SecretRow("Header value", UploadSecretKeys.CustomHeader));
                break;
            }
            default:
                _providerFields.Children.Add(Note("Uploading is off. Upload, Share and Search similar will open these settings."));
                break;
        }
        RefreshStatus();
    }

    UIElement SecretRow(string label, string key)
    {
        var box = new PasswordBox { Width = 220 };
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Foreground = Brushes.Gray };
        void Refresh() => state.Text = ScreenshotSecrets.Has(key) ? "Stored in Credential Manager" : "Not set";
        var row = Row(label, box);
        row.Children.Add(Btn("Save", () =>
        {
            var v = box.Password.Trim();
            if (v.Length == 0) return;
            if (!ScreenshotSecrets.Set(key, v)) ScreenshotOutput.Hud("Could not store the secret in Credential Manager.");
            box.Clear();
            Refresh();
            RefreshStatus();
        }));
        row.Children.Add(Btn("Remove", () => { ScreenshotSecrets.Delete(key); Refresh(); RefreshStatus(); }));
        row.Children.Add(state);
        Refresh();
        return row;
    }

    void RefreshStatus()
    {
        var plan = ScreenshotUploads.DisplayPlan(out var err);
        _providerStatus.Text = plan is not null ? $"Uploads go to {plan.Host}." : err?.Message ?? "";
        _providerStatus.Foreground = plan is not null ? Brushes.DarkGreen : Brushes.DarkRed;
    }

    async void TestUpload()
    {
        var service = ScreenshotUploads.Service;
        var plan = service.TryCurrentPlan(out var err);
        if (plan is null) { _providerStatus.Text = err?.Message ?? "Not configured."; _providerStatus.Foreground = Brushes.DarkRed; return; }
        ConsentToken? token = null;
        if (service.Consent.NeedsPrompt(plan.Host))
        {
            var dlg = new ConsentDialog(plan, S.UploadLitterboxTime) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true) { service.Consent.Decline(); return; }
            token = service.Consent.Confirm(plan.Host, dlg.DontAskAgain);
        }
        _providerStatus.Text = $"Uploading a 1×1 test image to {plan.Host}…";
        _providerStatus.Foreground = Brushes.Gray;
        try
        {
            var entry = await service.UploadAsync(ImageUploadService.TestPng, "clipfox-test.png", "image/png", token);
            _providerStatus.Text = "Test upload worked: " + entry.Url;
            _providerStatus.Foreground = Brushes.DarkGreen;
            RefreshHistory();
        }
        catch (UploadException e)
        {
            _providerStatus.Text = e.Message;
            _providerStatus.Foreground = Brushes.DarkRed;
        }
    }

    UploadedImage? SelectedUpload() => (_history.SelectedItem as ListBoxItem)?.Tag as UploadedImage;

    void RefreshHistory()
    {
        _history.Items.Clear();
        foreach (var u in ScreenshotUploads.Service.History.Items)
        {
            _history.Items.Add(new ListBoxItem
            {
                Tag = u,
                Content = $"{u.Date.LocalDateTime:g}   {u.Provider}   {u.Url}" + (u.DeleteToken is null ? "" : "   (deletable)"),
                ToolTip = u.Url,
            });
        }
        if (_history.Items.Count == 0) _history.Items.Add(new ListBoxItem { Content = "No uploads yet.", IsEnabled = false });
    }

    async Task DeleteRemote()
    {
        if (SelectedUpload() is not { } u) return;
        if (u.ProviderKind != UploadProviders.RawValue(UploadProviderKind.Imgur) || u.DeleteToken is null)
        {
            ScreenshotOutput.Hud("Only Imgur uploads can be deleted remotely. Use Forget to remove the entry from this list.");
            return;
        }
        var ok = await ScreenshotUploads.Service.DeleteAsync(u, ScreenshotSecrets.Get(UploadSecretKeys.ImgurClientId), ScreenshotUploads.UserAgent);
        ScreenshotOutput.Hud(ok ? "Deleted from Imgur." : "Imgur did not delete the image (check your Client-ID).");
        RefreshHistory();
    }

    static void TrySetText(string s)
    {
        try { Clipboard.SetText(s); ScreenshotOutput.Hud("Link copied"); }
        catch (System.Runtime.InteropServices.ExternalException) { ScreenshotOutput.Hud("The clipboard is busy."); }
    }

    static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}

/// <summary>Click, then press a shortcut. Esc cancels, Backspace/Delete turns the shortcut off. PrintScreen is read on key-up.</summary>
internal sealed class HotkeyRecorder : Button
{
    Hotkey _value;
    Hotkey? _effective;
    bool _recording;

    public event Action<Hotkey>? HotkeyChanged;

    public HotkeyRecorder(Hotkey value)
    {
        _value = value;
        MinWidth = 200;
        Padding = new Thickness(10, 2, 10, 2);
        HorizontalContentAlignment = HorizontalAlignment.Left;
        ToolTip = "Click, then press the new shortcut. Esc cancels, Backspace turns it off.";
        Click += (_, _) => StartRecording();
        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;
        LostKeyboardFocus += (_, _) => StopRecording();
        UpdateText();
    }

    public void SetHotkey(Hotkey configured, Hotkey? effective)
    {
        _value = configured;
        _effective = effective;
        if (!_recording) UpdateText();
    }

    void UpdateText()
    {
        var text = _value.VirtualKey == 0 ? "Off" : _value.ToString();
        if (_effective is { } e && e.VirtualKey != 0) text += $"   (using {e})";
        Content = text;
    }

    void StartRecording()
    {
        if (_recording) return;
        _recording = true;
        ScreenshotService.SuspendHotkeys();
        Content = "Press a shortcut…";
        Focus();
        Keyboard.Focus(this);
    }

    void StopRecording()
    {
        if (!_recording) return;
        _recording = false;
        UpdateText();
        ScreenshotService.ResumeHotkeys();
    }

    static HotkeyModifiers CurrentModifiers()
    {
        var m = HotkeyModifiers.None;
        var k = Keyboard.Modifiers;
        if (k.HasFlag(ModifierKeys.Control)) m |= HotkeyModifiers.Ctrl;
        if (k.HasFlag(ModifierKeys.Alt)) m |= HotkeyModifiers.Alt;
        if (k.HasFlag(ModifierKeys.Shift)) m |= HotkeyModifiers.Shift;
        if (k.HasFlag(ModifierKeys.Windows)) m |= HotkeyModifiers.Win;
        return m;
    }

    static bool IsModifierKey(Key k) => k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (!_recording) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.Escape) { StopRecording(); return; }
        if (key is Key.Back or Key.Delete && CurrentModifiers() == HotkeyModifiers.None) { Commit(default); return; }
        if (IsModifierKey(key))
        {
            Content = new Hotkey(CurrentModifiers(), 0).Modifiers.ToString().Replace(", ", "+") + "+…";
            return;
        }
        if (key == Key.Snapshot) return; // handled on key-up
        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;
        var mods = CurrentModifiers();
        var fKey = vk is >= 0x70 and <= 0x87;
        var special = vk is 0x13 or 0x91 or 0x2D; // Pause, Scroll Lock, Insert
        if (mods == HotkeyModifiers.None && !fKey && !special) { Content = "Add Ctrl, Alt, Shift or Win…"; return; }
        Commit(new Hotkey(mods, vk));
    }

    void OnKeyUp(object sender, KeyEventArgs e)
    {
        if (!_recording) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Snapshot) { e.Handled = true; Commit(new Hotkey(CurrentModifiers(), 0x2C)); }
    }

    void Commit(Hotkey k)
    {
        _value = k;
        _recording = false;
        UpdateText();
        HotkeyChanged?.Invoke(k);      // SetHotkey re-registers…
        ScreenshotService.ResumeHotkeys(); // …and so does resuming (idempotent)
    }
}
