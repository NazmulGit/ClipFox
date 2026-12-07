using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ClipFox.App.Infrastructure;
using ClipFox.App.Services;
using ClipFox.Core;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.FolderRelay;
using Microsoft.Win32;

namespace ClipFox.App.UI;

/// <summary>
/// Settings › Sync › "Account sync (preview)", shown only when app-settings.json has "AccountSyncPreview": true (default
/// false). Two carriers: the in-memory DEMO (<see cref="AccountSyncDemo"/>, nothing leaves this PC) and "My own folder"
/// (<see cref="AccountSyncFolderMode"/>, ciphertext files in a folder the user picks; no ClipFox server, no network code).
/// Texts, choices, validation and button rules come from <see cref="FolderSyncSetup"/> (unit-tested in Core).
/// </summary>
internal sealed partial class SettingsWindow
{
    private static string StatusText(AccountSyncStatus s) => FolderSyncSetup.StatusText(s);

    /// Runs an account-sync action, shows a code-only error, then rebuilds the Sync page.
    private async void Demo(string title, Func<Task> action)
    {
        try { await action(); }
        catch (AccountSyncException ex) { Dialogs.Info(this, title, $"Refused: {ex.Code}"); }
        catch (RelayException ex) { Dialogs.Info(this, title, $"Refused: {ex.Code}"); }
        catch (Exception ex) when (ex is RosterException or AccountSyncCryptoException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Account sync action failed: {ex.GetType().Name}");
            Dialogs.Info(this, title, "That didn't work. See the log for details.");
        }
        AccountSyncFolderMode.Current?.SaveSettings();
        Build("Sync");
    }

    private void Banner(StackPanel p, string text, Brush border) =>
        p.Children.Add(new Border
        {
            Style = (Style)FindResource("Card"), BorderBrush = border, BorderThickness = new Thickness(2),
            Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold },
        });

    private void BuildAccountSyncPreview(StackPanel p)
    {
        Section(p, "Account sync (preview)");
        var kind = FolderSyncSetup.ParseTransport(U.AccountSyncTransport);
        Choice(p, "Where synced clips go", "Ciphertext only: the folder or demo relay never sees clip text, names or keys.", FolderSyncSetup.TransportChoices, kind, k =>
        {
            U.AccountSyncTransport = FolderSyncSetup.TransportValue(k);
            if (k == AccountSyncTransportKind.Demo) AccountSyncFolderMode.Close();
            Dispatcher.BeginInvoke(() => Build("Sync"));
        }).MaxWidth = 340;
        if (kind == AccountSyncTransportKind.Folder) BuildAccountSyncFolder(p);
        else BuildAccountSyncDemo(p);
    }

    private void BuildAccountSyncDemo(StackPanel p)
    {
        var demo = AccountSyncDemo.Current;
        var engine = demo.Engine;
        var st = demo.Settings;

        p.Children.Add(new Border
        {
            Style = (Style)FindResource("Card"),
            BorderBrush = Brushes.DarkOrange, BorderThickness = new Thickness(2),
            Child = new TextBlock
            {
                Text = AccountSyncDemo.DemoLabel + ". This preview runs on a simulated relay and simulated devices inside ClipFox " +
                       "with made-up clips. It does not use your clip history or the clipboard, and it is reset when ClipFox exits.",
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold,
            },
        });

        // ---------------------------------------------------------------- consent / turn on
        if (engine.Status == AccountSyncStatus.Off)
        {
            Consent(p, FolderSyncSetup.ConsentLines(AccountSyncTransportKind.Demo, null));
            var mode = AccountSyncMode.ManualOnly;
            Choice(p, "Mode", "Manual only: nothing is sent unless you choose \"Send to my devices\". Automatic: new text and links are sent.",
                new[] { ("Manual only", AccountSyncMode.ManualOnly), ("Automatic", AccountSyncMode.Automatic) }, mode, m => mode = m);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var on = new Button { Content = "Turn on", Style = (Style)FindResource("AccentButton"), MinWidth = 110 };
            on.Click += (_, _) => Demo("Turn on", () => demo.TurnOnAsync(mode));
            var notNow = new Button { Content = "Not now", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
            notNow.Click += (_, _) => Build("General");
            buttons.Children.Add(on);
            buttons.Children.Add(notNow);
            Row(p, "Turn on account sync (demo)", "Nothing happens before you press Turn on.", buttons);
            return;
        }

        // ---------------------------------------------------------------- one-time recovery key
        if (demo.PendingRecoveryKey is { } setup)
        {
            var box = new TextBox { Text = setup.RecoveryKey, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
            Row(p, "Your recovery key (shown once)", "Write it down or print it. Anyone with it and your account can read your synced clips.", box);
            if (engine.Status == AccountSyncStatus.AwaitingRecoveryConfirmation)
            {
                var a = new TextBox { Width = 70 };
                var b = new TextBox { Width = 70, Margin = new Thickness(8, 0, 0, 0) };
                var saved = new CheckBox { Content = "I saved my recovery key", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                var confirm = new Button { Content = "Confirm", Style = (Style)FindResource("AccentButton"), Margin = new Thickness(8, 0, 0, 0) };
                confirm.Click += (_, _) =>
                {
                    if (saved.IsChecked != true) { Dialogs.Info(this, "Recovery key", "Tick \"I saved my recovery key\" first."); return; }
                    Demo("Recovery key", async () =>
                    {
                        await engine.ConfirmRecoveryKeySavedAsync(setup.ConfirmGroupA, a.Text, setup.ConfirmGroupB, b.Text);
                        demo.PendingRecoveryKey = null;
                    });
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(a); row.Children.Add(b); row.Children.Add(saved); row.Children.Add(confirm);
                Row(p, $"Type groups {setup.ConfirmGroupA + 1} and {setup.ConfirmGroupB + 1} of the key", "Proves the key was saved. Nothing is uploaded before this.", row);
            }
            else
            {
                var hide = new Button { Content = "I saved it" };
                hide.Click += (_, _) => { demo.PendingRecoveryKey = null; Build("Sync"); };
                Row(p, "Hide the recovery key", null, hide);
            }
        }

        // ---------------------------------------------------------------- status
        var statusText = $"{StatusText(engine.Status)}" + (engine.LastMessageCode is { } code ? $" · last message: {code}" : "") +
                         $" · sent {engine.SentCount}, received {engine.ReceivedCount}, dropped {engine.DroppedTotal}";
        Row(p, "Status", engine.Fingerprint() is { } fp ? $"This device's key fingerprint: {fp}" : null,
            new TextBlock { Text = statusText, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 });
        if (engine.Status is AccountSyncStatus.AwaitingRecoveryConfirmation) return;

        Choice(p, "Mode", null, new[] { ("Off", AccountSyncMode.Off), ("Manual only", AccountSyncMode.ManualOnly), ("Automatic", AccountSyncMode.Automatic) },
            st.Mode, m => { st.SetMode(m); });
        var demoButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var add = new Button { Content = "Add demo clip", MinWidth = 110 };
        add.Click += (_, _) => Demo("Demo clip", async () =>
        {
            var id = await demo.AddSyntheticClipAsync();
            if (st.Mode == AccountSyncMode.ManualOnly) await engine.SendToMyDevicesAsync(id);
            await demo.RoundAsync();
        });
        var round = new Button { Content = "Sync now", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        round.Click += (_, _) => Demo("Sync", demo.RoundAsync);
        demoButtons.Children.Add(add);
        demoButtons.Children.Add(round);
        var counts = string.Join(" · ", demo.OtherDeviceCounts().Select(c => $"{c.Name}: {c.Clips} clips"));
        Row(p, "Try it", counts.Length > 0 ? counts : "Add a demo device below, then add a demo clip.", demoButtons);

        // ---------------------------------------------------------------- devices
        Section(p, "Devices");
        foreach (var d in engine.Devices())
        {
            var desc = $"{d.Platform} · added {d.AddedAt.LocalDateTime:g}" + (d.ViaRecoveryKey ? " · via recovery key" : "") + (d.Active ? "" : " · removed");
            if (d.ThisDevice || !d.Active) { Row(p, d.Name + (d.ThisDevice ? " (this device)" : ""), desc, new TextBlock()); continue; }
            var reencrypt = new CheckBox { Content = "Re-encrypt history", VerticalAlignment = VerticalAlignment.Center };
            var remove = new Button { Content = "Remove", Style = (Style)FindResource("DangerButton"), Margin = new Thickness(8, 0, 0, 0) };
            var id = d.DeviceId;
            remove.Click += (_, _) =>
            {
                if (!Dialogs.Confirm(this, "Remove this device?", "It gets no new keys. Clips it already downloaded stay on it. " +
                        "\"Re-encrypt history\" also stops it from fetching the older clips that are still on the server.", "Remove", danger: true)) return;
                Demo("Remove device", () => engine.RevokeAsync(id, reencrypt.IsChecked == true));
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(reencrypt); row.Children.Add(remove);
            Row(p, d.Name, desc, row);
        }
        IReadOnlyList<PendingJoin> pending = [];
        try { pending = engine.PendingJoinsAsync().GetAwaiter().GetResult(); } catch (AccountSyncException) { } catch (RelayException) { }
        foreach (var j in pending)
        {
            var onDevice = demo.Waiting.TryGetValue(j.DeviceId, out var w) ? w.CodeOnDevice : "(not a demo device)";
            var approve = new Button { Content = "Codes match: approve", Style = (Style)FindResource("AccentButton") };
            var deny = new Button { Content = "Deny", Margin = new Thickness(8, 0, 0, 0) };
            var id = j.DeviceId;
            approve.Click += (_, _) => Demo("Approve device", async () =>
            {
                await engine.ApproveWithSafetyCodeAsync(id, onDevice);
                if (demo.Waiting.Remove(id, out var dev)) await dev.Device.Engine.SyncAsync();
                await demo.RoundAsync();
            });
            deny.Click += (_, _) => Demo("Deny device", async () => { await engine.DenyAsync(id); demo.Waiting.Remove(id); });
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(approve); row.Children.Add(deny);
            Row(p, $"\"{j.Name}\" ({j.Platform}) wants to join",
                $"Safety code here: {j.SafetyCode}\nSafety code on that device: {onDevice}\nApprove only if both codes are the same. Expires 15 minutes after the request.", row);
        }
        var simulate = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, platform) in new[] { ("Demo phone", "android"), ("Demo Mac", "macos"), ("Demo iPhone", "ios") })
        {
            var b = new Button { Content = label, Margin = new Thickness(simulate.Children.Count == 0 ? 0 : 8, 0, 0, 0) };
            b.Click += (_, _) => Demo("Add device", () => demo.SimulateJoinRequestAsync(platform));
            simulate.Children.Add(b);
        }
        Row(p, "Simulate a device asking to join", "A simulated device signs in to the same demo account. It gets no key until you approve it here.", simulate);

        // ---------------------------------------------------------------- what to sync
        Section(p, "What to sync (automatic mode)");
        Toggle(p, "Text", null, st.SyncText, v => st.SyncText = v);
        Toggle(p, "Links", null, st.SyncLinks, v => st.SyncLinks = v);
        Toggle(p, "Rich text (RTF, HTML)", null, st.SyncRichText, v => st.SyncRichText = v);
        Toggle(p, "Images", null, st.SyncImages, v => st.SyncImages = v);
        Text(p, "Never sync from these apps", "Separate with ;  Wildcards * and ? work.", st.NeverSyncApps, v => st.NeverSyncApps = v.Trim(), 300);
        Text(p, "Only sync from these apps", "Leave empty for every app.", st.OnlySyncApps, v => st.OnlySyncApps = v.Trim(), 300);

        Section(p, "Sensitive content");
        Toggle(p, "Card numbers", null, st.Sensitive.PaymentCards, v => st.Sensitive.PaymentCards = v);
        Toggle(p, "IBANs", null, st.Sensitive.Ibans, v => st.Sensitive.Ibans = v);
        Toggle(p, "Private keys", null, st.Sensitive.PrivateKeys, v => st.Sensitive.PrivateKeys = v);
        Toggle(p, "API keys and tokens", null, st.Sensitive.ApiTokens, v => st.Sensitive.ApiTokens = v);
        Toggle(p, "One-time codes", null, st.Sensitive.OneTimeCodes, v => st.Sensitive.OneTimeCodes = v);
        Toggle(p, "Random-looking strings", "Off by default (false positives).", st.Sensitive.HighEntropy, v => st.Sensitive.HighEntropy = v);
        HardExclusionsNote(p);

        // ---------------------------------------------------------------- retention / keys
        Section(p, "Retention and keys");
        Choice(p, "Keep synced items on the server for", null, AccountSyncLimits.RetentionChoices.Select(d => ($"{d} day{(d == 1 ? "" : "s")}", d)).ToList(),
            AccountSyncLimits.ClampRetention(st.RetentionDays), d => st.RetentionDays = d);
        Choice(p, "When turning on, also send recent history", null, AccountSyncLimits.BackfillChoices.Select(n => (n == 0 ? "None" : $"Last {n}", n)).ToList(),
            st.BackfillCount, n => st.BackfillCount = n);
        ActionButton(p, "Rotate keys", "Makes a new sync key for all approved devices.", "Rotate", () => Demo("Rotate keys", engine.RotateKeysAsync));
        ActionButton(p, "New recovery key", "The old recovery key stops working. The new one is shown once.", "Make new key", () => Demo("Recovery key", async () =>
        {
            var key = await engine.RotateRecoveryKeyAsync();
            demo.PendingRecoveryKey = new RecoveryKeySetup(key, 0, 0);
        }));

        // ---------------------------------------------------------------- danger zone
        Section(p, "Danger zone");
        ActionButton(p, "Leave sync on this device", "Removes this device and deletes its sync keys. Its clip history stays.", "Leave…", () =>
        {
            if (Dialogs.Confirm(this, "Leave sync?", "This device stops syncing and its sync keys are deleted.", "Leave", danger: true))
                Demo("Leave sync", engine.LeaveAsync);
        }, danger: true);
        ActionButton(p, "Reset the demo", "Forgets the simulated relay, devices and clips.", "Reset", () => { AccountSyncDemo.Reset(); Build("Sync"); });
    }

    private void Consent(StackPanel p, IReadOnlyList<string> lines)
    {
        var consent = new StackPanel();
        for (var i = 0; i < lines.Count; i++)
            consent.Children.Add(new TextBlock { Text = $"{i + 1}. {lines[i]}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        p.Children.Add(new Border { Style = (Style)FindResource("Card"), Child = consent });
    }

    private void HardExclusionsNote(StackPanel p) =>
        Note(p, "Matches are never synced automatically; \"Send to my devices\" asks first.\nAlways excluded (no setting changes this): " +
                string.Join(", ", FolderSyncSetup.HardExclusions) + ".");

    // ==================================================================================== "My own folder" carrier

    private void BuildAccountSyncFolder(StackPanel p)
    {
        var chosen = U.AccountSyncFolder.Trim().Trim('"');
        var fm = AccountSyncFolderMode.Current;
        if (fm is not null && !string.Equals(fm.Folder, chosen, StringComparison.OrdinalIgnoreCase)) { AccountSyncFolderMode.Close(); fm = null; }
        var engine = fm?.Engine;
        var status = engine?.Status ?? AccountSyncStatus.Off;
        if (FolderSyncSetup.Banner(status) is { } banner)
            Banner(p, banner, status == AccountSyncStatus.PossibleTampering ? Brushes.Firebrick : Brushes.DarkOrange);

        // ---------------------------------------------------------------- folder picker (changing it stops the session here)
        var suggestions = new List<(string Name, string Path)>();
        try { suggestions.AddRange(CloudFolders.Detect()); } catch (Exception ex) { Log.Warn($"Cloud folder detection failed: {ex.GetType().Name}"); }
        void SetFolder(string path)
        {
            U.AccountSyncFolder = path;
            AccountSyncFolderMode.Close();
            Changed();
            Dispatcher.BeginInvoke(() => Build("Sync"));
        }
        var options = FolderSyncSetup.Suggestions(suggestions);
        if (options.Count > 0)
            Choice(p, "Detected cloud folders", "Google Drive, OneDrive, Dropbox, iCloud Drive and Box folders found on this PC.",
                options.Select(o => (o.Label, o.Path)).Prepend(("Choose…", "")).ToList(),
                options.Any(o => string.Equals(o.Path, chosen, StringComparison.OrdinalIgnoreCase)) ? chosen : "",
                path => { if (path.Length > 0) SetFolder(path); }).MaxWidth = 340;
        var pathBox = new TextBox { Text = chosen, Width = 240 };
        pathBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) SetFolder(pathBox.Text.Trim()); };
        var browse = new Button { Content = "Browse…", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "Choose the folder for account sync" };
            if (dlg.ShowDialog(this) == true) SetFolder(dlg.FolderName);
        };
        var fp = new StackPanel { Orientation = Orientation.Horizontal };
        fp.Children.Add(pathBox); fp.Children.Add(browse);
        Row(p, "Folder", $"ClipFox writes only encrypted files into a \"{FolderNames.DirectoryName}\" folder inside it. For a LAN/NAS share type \\\\server\\share and press Enter.", fp);

        var sizeCap = FolderSyncSetup.ClampSizeCapMb(U.AccountSyncSizeCapMb);
        var itemCap = FolderSyncSetup.ClampItemCap(U.AccountSyncItemCap);
        Choice(p, "Size cap for this account in the folder", "When it is reached this device removes its own oldest items first.",
            FolderSyncSetup.SizeCapChoicesMb.Select(m => ($"{m} MB", m)).ToList(), sizeCap, m => { U.AccountSyncSizeCapMb = m; AccountSyncFolderMode.Close(); Dispatcher.BeginInvoke(() => Build("Sync")); });
        Choice(p, "Item cap", null, FolderSyncSetup.ItemCapChoices.Select(n => ($"{n} items", n)).ToList(), itemCap,
            n => { U.AccountSyncItemCap = n; AccountSyncFolderMode.Close(); Dispatcher.BeginInvoke(() => Build("Sync")); });

        if (fm is null)
        {
            var code = FolderSyncSetup.ValidateFolder(chosen, Paths.DataDir);
            if (code != FolderSyncSetup.FolderOk) { Note(p, $"{FolderSyncSetup.FolderMessage(code)} ({code})"); return; }
            ActionButton(p, "Use this folder", "Opens the folder for account sync on this PC. Nothing is written to it until you press Turn on or Ask to join.", "Use folder", () =>
                Demo("Account sync folder", async () =>
                {
                    var c = await AccountSyncFolderMode.OpenAsync(chosen, sizeCap, itemCap);
                    if (c != FolderSyncSetup.FolderOk) Dialogs.Info(this, "Account sync folder", $"{FolderSyncSetup.FolderMessage(c)} ({c})");
                }), accent: true);
            return;
        }
        var st = fm.Settings;

        // ---------------------------------------------------------------- consent / turn on / join
        if (status is AccountSyncStatus.Off or AccountSyncStatus.RemovedFromSync)
        {
            Consent(p, FolderSyncSetup.ConsentLines(AccountSyncTransportKind.Folder, chosen));
            var mode = AccountSyncMode.ManualOnly;
            Choice(p, "Mode", "Manual only: nothing is sent unless you choose \"Send to my devices\". Automatic: new text and links are sent.",
                new[] { ("Manual only", AccountSyncMode.ManualOnly), ("Automatic", AccountSyncMode.Automatic) }, mode, m => mode = m);
            if (!fm.FolderHasAccount)
            {
                ActionButton(p, "Turn on (first device)", "Creates the encrypted account files in the folder. Nothing happens before you press it.", "Turn on",
                    () => Demo("Turn on", () => fm.TurnOnAsFirstDeviceAsync(mode)), accent: true);
            }
            else
            {
                ActionButton(p, "Ask to join", "Another approved device must approve this one after comparing the safety code.", "Ask to join",
                    () => Demo("Ask to join", () => fm.AskToJoinAsync(mode)), accent: true);
                var key = new PasswordBox { Width = 220 };
                var join = new Button { Content = "Join", Margin = new Thickness(8, 0, 0, 0) };
                join.Click += (_, _) => { var k = key.Password; key.Clear(); Demo("Recovery key", () => fm.JoinWithRecoveryKeyAsync(k, mode)); };
                var jr = new StackPanel { Orientation = Orientation.Horizontal };
                jr.Children.Add(key); jr.Children.Add(join);
                Row(p, "Join with the recovery key", "When no approved device is available.", jr);
            }
            ActionButton(p, "Stop using this folder", "Closes the folder on this PC. Files already in it stay.", "Close", () => { AccountSyncFolderMode.Close(); Build("Sync"); });
            return;
        }

        // ---------------------------------------------------------------- one-time recovery key
        if (fm.PendingRecoveryKey is { } setup)
        {
            var box = new TextBox { Text = setup.RecoveryKey, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
            Row(p, "Your recovery key (shown once)", "Write it down or print it. Anyone with it and access to the folder can read your synced clips.", box);
            if (status == AccountSyncStatus.AwaitingRecoveryConfirmation)
            {
                var a = new TextBox { Width = 70 };
                var b = new TextBox { Width = 70, Margin = new Thickness(8, 0, 0, 0) };
                var saved = new CheckBox { Content = "I saved my recovery key", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                var confirm = new Button { Content = "Confirm", Style = (Style)FindResource("AccentButton"), Margin = new Thickness(8, 0, 0, 0) };
                confirm.Click += (_, _) =>
                {
                    if (saved.IsChecked != true) { Dialogs.Info(this, "Recovery key", "Tick \"I saved my recovery key\" first."); return; }
                    Demo("Recovery key", async () =>
                    {
                        await fm.Engine.ConfirmRecoveryKeySavedAsync(setup.ConfirmGroupA, a.Text, setup.ConfirmGroupB, b.Text);
                        fm.PendingRecoveryKey = null;
                    });
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(a); row.Children.Add(b); row.Children.Add(saved); row.Children.Add(confirm);
                Row(p, $"Type groups {setup.ConfirmGroupA + 1} and {setup.ConfirmGroupB + 1} of the key", "Proves the key was saved. Nothing is written to the folder before this.", row);
            }
            else
            {
                var hide = new Button { Content = "I saved it" };
                hide.Click += (_, _) => { fm.PendingRecoveryKey = null; Build("Sync"); };
                Row(p, "Hide the recovery key", null, hide);
            }
        }
        if (status == AccountSyncStatus.AwaitingApproval)
        {
            Row(p, "Safety code on this device", "On an approved device open this page, type this code next to this PC's request and press Approve.",
                new TextBox { Text = fm.OwnJoinCode ?? "", IsReadOnly = true, FontFamily = new FontFamily("Consolas"), Width = 240 });
            ActionButton(p, "Check again", "Looks in the folder for the approval.", "Check", () => Demo("Sync", () => fm.Engine.SyncAsync()));
        }

        // ---------------------------------------------------------------- status
        engine = fm.Engine;
        Row(p, "Status", engine.Fingerprint() is { } fp2 ? $"This device's key fingerprint: {fp2}" : null,
            new TextBlock
            {
                Text = FolderSyncSetup.StatusLine(status, engine.LastMessageCode, engine.SentCount, engine.ReceivedCount, engine.DroppedTotal, engine.TransportCounters),
                TextWrapping = TextWrapping.Wrap, MaxWidth = 340,
            });
        if (status is AccountSyncStatus.AwaitingRecoveryConfirmation or AccountSyncStatus.AwaitingApproval) return;

        Choice(p, "Mode", null, new[] { ("Off", AccountSyncMode.Off), ("Manual only", AccountSyncMode.ManualOnly), ("Automatic", AccountSyncMode.Automatic) },
            st.Mode, m => { st.SetMode(m); fm.SaveSettings(); });
        var tryButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var add = new Button { Content = "Add preview clip", MinWidth = 110 };
        add.Click += (_, _) => Demo("Preview clip", async () =>
        {
            var id = fm.AddPreviewClip();
            if (st.Mode == AccountSyncMode.ManualOnly) await engine.SendToMyDevicesAsync(id);
            await engine.SyncAsync();
        });
        var now = new Button { Content = "Sync now", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        now.Click += (_, _) => Demo("Sync", () => engine.SyncAsync());
        tryButtons.Children.Add(add); tryButtons.Children.Add(now);
        Row(p, "Try it", $"Preview clips live in a separate preview store ({fm.PreviewClipCount} clips), not your clip history. There is no background sync in this preview: press Sync now.", tryButtons);

        // ---------------------------------------------------------------- devices: approve (safety code) / deny / revoke
        Section(p, "Devices");
        foreach (var d in FolderSyncSetup.DeviceRows(engine.Devices(), status))
        {
            if (!d.CanRevoke) { Row(p, d.Title, d.Description, new TextBlock()); continue; }
            var reencrypt = new CheckBox { Content = "Re-encrypt history", VerticalAlignment = VerticalAlignment.Center };
            var revoke = new Button { Content = "Revoke", Style = (Style)FindResource("DangerButton"), Margin = new Thickness(8, 0, 0, 0) };
            var id = d.DeviceId;
            revoke.Click += (_, _) =>
            {
                if (!Dialogs.Confirm(this, "Revoke this device?", "It gets no new keys and its new files are ignored. Clips it already downloaded stay on it. " +
                        "\"Re-encrypt history\" re-encrypts this device's own items; items other devices wrote stay readable to it until they expire.", "Revoke", danger: true)) return;
                Demo("Revoke device", () => engine.RevokeAsync(id, reencrypt.IsChecked == true));
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(reencrypt); row.Children.Add(revoke);
            Row(p, d.Title, d.Description, row);
        }
        IReadOnlyList<PendingJoin> pending = [];
        try { pending = engine.PendingJoinsAsync().GetAwaiter().GetResult(); } catch (AccountSyncException) { } catch (RelayException) { }
        foreach (var j in FolderSyncSetup.PendingRows(pending, status, DateTimeOffset.UtcNow, engine.TransportInfo?.JoinExpiryByTransport == true))
        {
            var typed = new TextBox { Width = 200, FontFamily = new FontFamily("Consolas") };
            var approve = new Button { Content = "Approve", Style = (Style)FindResource("AccentButton"), Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
            typed.TextChanged += (_, _) => approve.IsEnabled = j.CanApprove && FolderSyncSetup.LooksLikeSafetyCode(typed.Text);
            var deny = new Button { Content = "Deny", Margin = new Thickness(8, 0, 0, 0), IsEnabled = j.CanDeny };
            var id = j.DeviceId;
            approve.Click += (_, _) => Demo("Approve device", () => engine.ApproveWithSafetyCodeAsync(id, typed.Text.Trim()));
            deny.Click += (_, _) => Demo("Deny device", () => engine.DenyAsync(id));
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(typed); row.Children.Add(approve); row.Children.Add(deny);
            Row(p, j.Title, j.Description, row);
        }

        // ---------------------------------------------------------------- what to sync, sensitive exclusions
        Section(p, "What to sync (automatic mode)");
        Toggle(p, "Text", null, st.SyncText, v => { st.SyncText = v; fm.SaveSettings(); });
        Toggle(p, "Links", null, st.SyncLinks, v => { st.SyncLinks = v; fm.SaveSettings(); });
        Toggle(p, "Rich text (RTF, HTML)", null, st.SyncRichText, v => { st.SyncRichText = v; fm.SaveSettings(); });
        Toggle(p, "Images", null, st.SyncImages, v => { st.SyncImages = v; fm.SaveSettings(); });
        Text(p, "Never sync from these apps", "Separate with ;  Wildcards * and ? work. Password managers are listed by default.", st.NeverSyncApps, v => { st.NeverSyncApps = v.Trim(); fm.SaveSettings(); }, 300);
        Text(p, "Only sync from these apps", "Leave empty for every app.", st.OnlySyncApps, v => { st.OnlySyncApps = v.Trim(); fm.SaveSettings(); }, 300);

        Section(p, "Sensitive content (never synced automatically)");
        Toggle(p, "Card numbers", null, st.Sensitive.PaymentCards, v => { st.Sensitive.PaymentCards = v; fm.SaveSettings(); });
        Toggle(p, "IBANs", null, st.Sensitive.Ibans, v => { st.Sensitive.Ibans = v; fm.SaveSettings(); });
        Toggle(p, "Private keys", null, st.Sensitive.PrivateKeys, v => { st.Sensitive.PrivateKeys = v; fm.SaveSettings(); });
        Toggle(p, "API keys and tokens", null, st.Sensitive.ApiTokens, v => { st.Sensitive.ApiTokens = v; fm.SaveSettings(); });
        Toggle(p, "One-time codes", null, st.Sensitive.OneTimeCodes, v => { st.Sensitive.OneTimeCodes = v; fm.SaveSettings(); });
        Toggle(p, "Random-looking strings", "Off by default (false positives).", st.Sensitive.HighEntropy, v => { st.Sensitive.HighEntropy = v; fm.SaveSettings(); });
        HardExclusionsNote(p);

        // ---------------------------------------------------------------- retention / keys / leave
        Section(p, "Retention and keys");
        Choice(p, "Keep this device's items in the folder for", null, AccountSyncLimits.RetentionChoices.Select(d => ($"{d} day{(d == 1 ? "" : "s")}", d)).ToList(),
            AccountSyncLimits.ClampRetention(st.RetentionDays), d => { st.RetentionDays = d; fm.SaveSettings(); });
        ActionButton(p, "Rotate keys", "Makes a new sync key for all approved devices.", "Rotate", () => Demo("Rotate keys", engine.RotateKeysAsync));
        ActionButton(p, "New recovery key", "The old recovery key stops working. The new one is shown once.", "Make new key", () => Demo("Recovery key", async () =>
        {
            var key = await engine.RotateRecoveryKeyAsync();
            fm.PendingRecoveryKey = new RecoveryKeySetup(key, 0, 0);
        }));
        Section(p, "Danger zone");
        ActionButton(p, "Leave sync on this device", "Removes this device and deletes its sync keys. Its clip history stays.", "Leave…", () =>
        {
            if (Dialogs.Confirm(this, "Leave sync?", "This device stops syncing and its sync keys are deleted.", "Leave", danger: true))
                Demo("Leave sync", engine.LeaveAsync);
        }, danger: true);
    }
}
