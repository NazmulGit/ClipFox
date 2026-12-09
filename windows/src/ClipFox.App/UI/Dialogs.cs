using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipFox.App.Services;

namespace ClipFox.App.UI;

/// <summary>Themed modal dialogs (confirm, prompt, new password, choice, info). Built in code, no XAML.</summary>
internal static class Dialogs
{
    private sealed class DialogWindow : Window
    {
        public DialogWindow(Window? owner, string title)
        {
            ThemeManager.Attach(this);
            Title = title;
            SizeToContent = SizeToContent.Height;
            Width = 460;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = owner is null;
            WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            if (owner is { IsVisible: true }) Owner = owner; else Topmost = true;
        }
    }

    private static Window? DefaultOwner(Window? owner) =>
        owner ?? Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible && w is not HudWindow);

    private static (DialogWindow Win, StackPanel Body, StackPanel Buttons) Frame(Window? owner, string title, string message)
    {
        var win = new DialogWindow(DefaultOwner(owner), title);
        var root = new DockPanel { Margin = new Thickness(0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(20, 12, 20, 16) };
        var footer = new Border { Child = buttons };
        footer.SetResourceReference(Border.BackgroundProperty, "Brush.SurfaceAlt");
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var body = new StackPanel { Margin = new Thickness(20, 18, 20, 8) };
        body.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(message))
            body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        root.Children.Add(body);
        win.Content = root;
        return (win, body, buttons);
    }

    private static Button AddButton(StackPanel buttons, string text, bool primary, bool danger = false)
    {
        var b = new Button { Content = text, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        if (primary) b.Style = (Style)Application.Current.FindResource(danger ? "DangerButton" : "AccentButton");
        buttons.Children.Add(b);
        return b;
    }

    private static bool? Show(Window w)
    {
        using var _ = AppServices.SuppressPopupAutoHide();
        try { return w.ShowDialog(); }
        catch (InvalidOperationException) { return false; }
    }

    public static bool Confirm(Window? owner, string title, string message, string ok = "OK", string cancel = "Cancel", bool danger = false)
    {
        var (w, _, buttons) = Frame(owner, title, message);
        var okB = AddButton(buttons, ok, true, danger);
        var cancelB = AddButton(buttons, cancel, false);
        okB.IsDefault = !danger; cancelB.IsCancel = true;
        if (danger) cancelB.IsDefault = true;
        okB.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => (danger ? cancelB : okB).Focus();
        return Show(w) == true;
    }

    public static void Info(Window? owner, string title, string message)
    {
        var (w, _, buttons) = Frame(owner, title, message);
        var okB = AddButton(buttons, "OK", true);
        okB.IsDefault = true; okB.IsCancel = true;
        okB.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => okB.Focus();
        Show(w);
    }

    public static string? Prompt(Window? owner, string title, string message, string initial = "", bool password = false,
        string ok = "OK", bool danger = false, bool multiline = false)
    {
        var (w, body, buttons) = Frame(owner, title, message);
        Control input;
        Func<string> read;
        if (password)
        {
            var pb = new PasswordBox();
            input = pb; read = () => pb.Password;
        }
        else
        {
            var tb = new TextBox { Text = initial };
            if (multiline) { tb.Style = (Style)Application.Current.FindResource("TextArea"); tb.Height = 120; }
            input = tb; read = () => tb.Text;
        }
        body.Children.Add(input);
        var okB = AddButton(buttons, ok, true, danger);
        var cancelB = AddButton(buttons, "Cancel", false);
        okB.IsDefault = !multiline; cancelB.IsCancel = true;
        string? result = null;
        okB.Click += (_, _) => { result = read(); w.DialogResult = true; };
        w.Loaded += (_, _) =>
        {
            input.Focus();
            if (input is TextBox t) t.SelectAll();
        };
        bool ok2 = Show(w) == true;
        if (input is PasswordBox p) p.Clear();
        return ok2 ? result : null;
    }

    /// <summary>Two password boxes with a strength hint; returns null when cancelled.</summary>
    public static string? NewPassword(Window? owner, string title, string message, int minLength = 8)
    {
        var (w, body, buttons) = Frame(owner, title, message);
        var p1 = new PasswordBox { Margin = new Thickness(0, 0, 0, 6) };
        var p2 = new PasswordBox();
        var hint = new TextBlock { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        body.Children.Add(new TextBlock { Text = "Password", Margin = new Thickness(0, 0, 0, 4) });
        body.Children.Add(p1);
        body.Children.Add(new TextBlock { Text = "Confirm password", Margin = new Thickness(0, 4, 0, 4) });
        body.Children.Add(p2);
        body.Children.Add(hint);
        var okB = AddButton(buttons, "Save", true);
        var cancelB = AddButton(buttons, "Cancel", false);
        okB.IsDefault = true; cancelB.IsCancel = true;
        void Update()
        {
            var a = p1.Password;
            hint.Text = a.Length == 0 ? $"At least {minLength} characters."
                : a.Length < minLength ? $"Too short ({a.Length}/{minLength})."
                : $"Strength: {Strength(a)}" + (p2.Password.Length > 0 && p2.Password != a ? " · the passwords don't match" : "");
            okB.IsEnabled = a.Length >= minLength && a == p2.Password && a.Trim().Length > 0;
        }
        p1.PasswordChanged += (_, _) => Update();
        p2.PasswordChanged += (_, _) => Update();
        string? result = null;
        okB.Click += (_, _) => { result = p1.Password; w.DialogResult = true; };
        w.Loaded += (_, _) => { Update(); p1.Focus(); };
        bool ok = Show(w) == true;
        p1.Clear(); p2.Clear();
        return ok ? result : null;
    }

    public static string Strength(string pw)
    {
        int classes = 0;
        if (pw.Any(char.IsLower)) classes++;
        if (pw.Any(char.IsUpper)) classes++;
        if (pw.Any(char.IsDigit)) classes++;
        if (pw.Any(c => !char.IsLetterOrDigit(c))) classes++;
        int score = pw.Length + classes * 3;
        return score >= 24 ? "strong" : score >= 16 ? "fair" : "weak";
    }

    /// <summary>Radio-button choice; returns the selected index or -1.</summary>
    public static int Choose(Window? owner, string title, string message, IReadOnlyList<string> options, string ok = "OK", int selected = 0)
    {
        var (w, body, buttons) = Frame(owner, title, message);
        var radios = new List<RadioButton>();
        for (int i = 0; i < options.Count; i++)
        {
            var rb = new RadioButton
            {
                Content = new TextBlock { Text = options[i], TextWrapping = TextWrapping.Wrap },
                IsChecked = i == selected, GroupName = "choice", Margin = new Thickness(0, 4, 0, 4),
            };
            radios.Add(rb);
            body.Children.Add(rb);
        }
        var okB = AddButton(buttons, ok, true);
        var cancelB = AddButton(buttons, "Cancel", false);
        okB.IsDefault = true; cancelB.IsCancel = true;
        okB.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => radios.ElementAtOrDefault(selected)?.Focus();
        return Show(w) == true ? radios.FindIndex(r => r.IsChecked == true) : -1;
    }

    /// <summary>Generic content dialog; returns true on OK.</summary>
    public static bool Custom(Window? owner, string title, string message, UIElement content, string ok = "OK", Func<bool>? validate = null,
        string cancel = "Cancel")
    {
        var (w, body, buttons) = Frame(owner, title, message);
        body.Children.Add(content);
        var okB = AddButton(buttons, ok, true);
        var cancelB = AddButton(buttons, cancel, false);
        okB.IsDefault = true; cancelB.IsCancel = true;
        okB.Click += (_, _) => { if (validate is null || validate()) w.DialogResult = true; };
        w.Loaded += (_, _) =>
        {
            if (content is FrameworkElement fe) fe.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        };
        return Show(w) == true;
    }

    /// <summary>Non-modal progress window with one Cancel button (e.g. a history import running on a worker thread).
    /// The button (or the window's close box) calls <paramref name="onCancel"/> once and the window stays until the caller
    /// calls <see cref="ProgressDialog.Close"/> when the work has really stopped.</summary>
    public static ProgressDialog Progress(string title, string message, string cancel, Action onCancel)
    {
        var (w, body, buttons) = Frame(null, title, message);
        body.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 0, 0, 6) });
        var cancelB = AddButton(buttons, cancel, false);
        cancelB.IsCancel = true;
        var dialog = new ProgressDialog(w);
        void RequestCancel()
        {
            if (!cancelB.IsEnabled) return;
            cancelB.IsEnabled = false;
            onCancel();
        }
        cancelB.Click += (_, _) => RequestCancel();
        w.Closing += (_, e) =>
        {
            if (dialog.Closing) return;
            e.Cancel = true;   // the close box means Cancel; the caller closes the window when the work ends
            RequestCancel();
        };
        try { w.Show(); }
        catch (InvalidOperationException) { }
        return dialog;
    }

    internal sealed class ProgressDialog
    {
        private readonly Window _window;
        internal bool Closing { get; private set; }
        internal ProgressDialog(Window window) { _window = window; }

        public void Close()
        {
            if (Closing) return;
            Closing = true;
            try { _window.Close(); }
            catch (InvalidOperationException) { }
        }
    }
}
