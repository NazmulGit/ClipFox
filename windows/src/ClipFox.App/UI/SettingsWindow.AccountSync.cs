using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ClipFox.App.Infrastructure;
using ClipFox.App.Services;
using ClipFox.Core.AccountSync;

namespace ClipFox.App.UI;

/// <summary>
/// Settings › Sync › "Account sync (preview)": a DEMO of the opt-in end-to-end encrypted account sync, shown only when
/// app-settings.json has "AccountSyncPreview": true (default false). It is wired to the in-memory LoopbackHub
/// (<see cref="AccountSyncDemo"/>) and never to a server: there is none (production blockers B1–B13).
/// </summary>
internal sealed partial class SettingsWindow
{
    private static readonly string[] ConsentLines =
    [
        "ClipFox Sync is off. Turning it on sends encrypted copies of clips you choose to ClipFox's sync server, so your other devices that you approve can read them. The server cannot read them.",
        "What is synced by default: text and links from now on (no back-fill). Images, rich text and older history are separate opt-ins.",
        "What is never synced: locked notes, clips from password managers, clips marked \"don't upload\" by the source app, clips that look like card numbers, keys or tokens. Copy buffers. Files.",
        "Retention: items are deleted from the server after 30 days (changeable) or when deleted on any device.",
        "Recovery: \"If you lose every approved device and your recovery key, your synced clips cannot be recovered. We cannot reset this for you.\"",
        "On phones: \"iPhone and Android do not let apps watch the clipboard. Use Paste or Share to add clips; tap a clip to copy it.\"",
    ];

    private static string StatusText(AccountSyncStatus s) => s switch
    {
        AccountSyncStatus.Off => "Off",
        AccountSyncStatus.AwaitingRecoveryConfirmation => "Waiting for you to confirm the recovery key",
        AccountSyncStatus.AwaitingApproval => "Waiting for approval from another device",
        AccountSyncStatus.Active => "On",
        AccountSyncStatus.PossibleTampering => "Stopped: possible tampering detected",
        AccountSyncStatus.RemovedFromSync => "This device was removed from sync",
        _ => s.ToString(),
    };

    /// Runs a demo action, shows a code-only error, then rebuilds the Sync page.
    private async void Demo(string title, Func<Task> action)
    {
        try { await action(); }
        catch (AccountSyncException ex) { Dialogs.Info(this, title, $"Refused: {ex.Code}"); }
        catch (Exception ex) when (ex is RelayException or RosterException or AccountSyncCryptoException or InvalidOperationException)
        {
            Log.Warn($"Account sync demo action failed: {ex.GetType().Name}");
            Dialogs.Info(this, title, "That didn't work in the demo. See the log for details.");
        }
        Build("Sync");
    }

    private void BuildAccountSyncPreview(StackPanel p)
    {
        var demo = AccountSyncDemo.Current;
        var engine = demo.Engine;
        var st = demo.Settings;

        Section(p, "Account sync (preview)");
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
            var consent = new StackPanel();
            for (var i = 0; i < ConsentLines.Length; i++)
                consent.Children.Add(new TextBlock { Text = $"{i + 1}. {ConsentLines[i]}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
            p.Children.Add(new Border { Style = (Style)FindResource("Card"), Child = consent });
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
        Note(p, "Matches are never synced automatically; \"Send to my devices\" asks first.\n" +
                "Always excluded (no setting changes this): locked notes and locked groups, copy buffers, clips the source app marked " +
                "\"don't upload\" (CanUploadToCloudClipboard = 0), clips received from another device, files and file links.");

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
}
