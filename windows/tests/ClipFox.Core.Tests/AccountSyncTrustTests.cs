using System.Security.Cryptography;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.InMemory;

namespace ClipFox.Core.Tests;

/// Design §14.2 cases T-A1…T-A6 (consent, account, approval) and T-R1…T-R3 (revocation, re-encryption, roster tampering).
/// All on the in-process LoopbackHub / InMemoryRelay (no socket), synthetic data only.
public class AccountSyncTrustTests : AccountSyncTestBase
{
    // ---------------------------------------------------------------- T-A1

    /// T-A1: sync defaults Off; no key, token or relay call before "Turn on".
    [Fact]
    public async Task T_A1_DefaultOff_NoKeyNoTokenNoRelayCallBeforeTurnOn()
    {
        var hub = NewHub();
        var d = hub.AddDevice("alice-win");
        Assert.Equal(AccountSyncMode.Off, d.Settings.Mode);
        Assert.Equal(AccountSyncStatus.Off, d.Engine.Status);
        var id = d.AddText(Synth.Text(1));
        var r = await d.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.Off, r.Status);
        Assert.Equal(FilterCodes.ModeOff, await d.Engine.SendToMyDevicesAsync(id, confirmSensitive: true));
        await Assert.ThrowsAsync<AccountSyncException>(() => d.Engine.PendingJoinsAsync());
        await Assert.ThrowsAsync<AccountSyncException>(() => d.Engine.RevokeAsync(Guid.NewGuid().ToString("D")));
        await Assert.ThrowsAsync<AccountSyncException>(() => d.Engine.RotateKeysAsync());
        await Assert.ThrowsAsync<AccountSyncException>(() => d.Engine.DeleteEverywhereAsync(id));
        for (var i = 0; i < 3; i++) await d.Engine.SyncAsync();
        Assert.Equal(0, hub.Relay.CallCount);
        Assert.False(d.Keys.Has(d.DeviceId));
        Assert.Empty(d.Keys.SecretNames(d.DeviceId));
        Assert.Null(d.Engine.Fingerprint());
        Assert.Equal(new ClipSyncMeta(false, ClipSyncState.Local, null), d.Store.SyncMeta(id));
        Assert.Null(d.Settings.Consent);
        // the first relay call happens only after the explicit Turn on
        await d.Engine.TurnOnAsFirstDeviceAsync(Synth.Alice, AccountSyncMode.ManualOnly);
        Assert.True(hub.Relay.CallCount > 0);
        Assert.Equal(AccountSyncSettings.CurrentConsentVersion, d.Settings.Consent!.Version);
        // …but nothing is uploaded until the recovery key is confirmed
        Assert.Empty(hub.Relay.RawRoster(AliceAccount));
        Assert.Equal(AccountSyncStatus.AwaitingRecoveryConfirmation, d.Engine.Status);
    }

    // ---------------------------------------------------------------- T-A2

    /// T-A2: unverified@clipfox.test is refused and leaves no roster; the relay itself also refuses an unverified session.
    [Fact]
    public async Task T_A2_UnverifiedAccountRefused_NoRoster()
    {
        var hub = NewHub();
        var d = hub.AddDevice("unverified-win");
        var e = await Assert.ThrowsAsync<AccountSyncException>(() => d.Engine.TurnOnAsFirstDeviceAsync(Synth.Unverified, AccountSyncMode.Automatic));
        Assert.Equal(AccountSyncMessages.EmailNotVerified, e.Code);
        Assert.Equal(AccountSyncMode.Off, d.Settings.Mode);
        Assert.Equal(AccountSyncStatus.Off, d.Engine.Status);
        Assert.False(hub.Relay.HasAccountData(FakeIdentityProvider.AccountIdFor(Synth.Unverified)));
        Assert.False(d.Keys.Has(d.DeviceId));
        var s = await hub.Identity.SignInAsync(Synth.Unverified);
        Assert.False(s.EmailVerified);
        Assert.Equal("EMAIL_NOT_VERIFIED", (await Assert.ThrowsAsync<RelayException>(() => hub.Relay.GetRosterAsync(s, 0))).Code);
        // only reserved .test addresses are accepted by the fake provider
        await Assert.ThrowsAsync<AccountSyncException>(() => hub.Identity.SignInAsync("someone@example.com"));
    }

    // ---------------------------------------------------------------- T-A3

    /// T-A3: Mallory signs into Alice's account (simulated takeover) and posts a join request: no SRK wrap until a trusted
    /// Alice device approves; nobody approves, so the request expires at 15 minutes. A relay-planted (unsigned-by-roster) wrap
    /// is rejected. Bob's separate account sees nothing of Alice's.
    [Fact]
    public async Task T_A3_TakeoverJoinGetsNoKeyAndExpiresAt15Minutes()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        win.AddText(Synth.Text(10));
        await hub.RoundAsync();
        Assert.True(Has(mac, Synth.Text(10)));

        var mallory = hub.AddDevice("mallory-pc");
        var ticket = await mallory.Engine.TurnOnAsNewDeviceAsync(Synth.Alice, AccountSyncMode.Automatic);
        Assert.Equal(1, hub.Relay.PendingCount(AliceAccount));
        for (var i = 0; i < 3; i++) { await hub.RoundAsync(); await mallory.Engine.SyncAsync(); }
        Assert.Equal(AccountSyncStatus.AwaitingApproval, mallory.Engine.Status);
        Assert.Empty(hub.Relay.RawWraps(AliceAccount, mallory.DeviceId));
        Assert.Empty(mallory.Engine.KnownEpochs);
        Assert.False(Has(mallory, Synth.Text(10)));
        Assert.Single(await win.Engine.PendingJoinsAsync());

        hub.Clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(1, hub.Relay.PendingCount(AliceAccount));
        hub.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(0, hub.Relay.PendingCount(AliceAccount));
        Assert.Empty(await win.Engine.PendingJoinsAsync());
        Assert.Equal(AccountSyncMessages.JoinExpired,
            (await Assert.ThrowsAsync<AccountSyncException>(() => win.Engine.ApproveWithSafetyCodeAsync(mallory.DeviceId, ticket.SafetyCode))).Code);
        Assert.Equal(2, win.Engine.Roster!.ActiveCount);

        // a wrap planted by the relay / Mallory (signed with Mallory's own key, not a roster device) is rejected
        var macPub = mac.Engine.Roster!.Devices[mac.DeviceId].Dek;
        // (both claim the next epoch so the "already have this epoch" shortcut doesn't skip them)
        var planted = KeyWrap.Create(AliceAccount, mallory.DeviceId, mac.DeviceId, 2, RandomNumberGenerator.GetBytes(32), macPub,
            d => mallory.Keys.Sign(mallory.DeviceId, d), hub.Clock.UtcNow);
        hub.Relay.InjectWrap(AliceAccount, mac.DeviceId, planted);
        // claims to come from alice-win but is signed with Mallory's key
        var planted2 = KeyWrap.Create(AliceAccount, win.DeviceId, mac.DeviceId, 2, RandomNumberGenerator.GetBytes(32), macPub,
            d => mallory.Keys.Sign(mallory.DeviceId, d), hub.Clock.UtcNow);
        hub.Relay.InjectWrap(AliceAccount, mac.DeviceId, planted2);
        await mac.Engine.SyncAsync();
        Assert.True(mac.Engine.DropCounters.GetValueOrDefault("WRAP_SIGNER_NOT_TRUSTED") >= 1);
        Assert.True(mac.Engine.DropCounters.GetValueOrDefault("WRAP_SIGNATURE_BAD") >= 1);
        Assert.DoesNotContain(2u, mac.Engine.KnownEpochs);

        // Bob's account is isolated from Alice's
        var bob = hub.AddDevice("bob-win");
        await hub.CreateAccountAsync(bob, Synth.Bob);
        await bob.Engine.SyncAsync();
        Assert.False(Has(bob, Synth.Text(10)));
        Assert.Single(bob.Engine.Roster!.Devices);
    }

    // ---------------------------------------------------------------- T-A4

    /// T-A4: the safety code shown on both sides is equal; a wrong code is refused and changes nothing.
    [Fact]
    public async Task T_A4_SafetyCodeEqualOnBothSides_WrongCodeRefused()
    {
        var hub = NewHub();
        var (win, _, _) = await AliceAsync(hub);
        var android = hub.AddDevice("alice-android", "android");
        var ticket = await android.Engine.TurnOnAsNewDeviceAsync(Synth.Alice, AccountSyncMode.Automatic);
        var pending = Assert.Single(await win.Engine.PendingJoinsAsync());
        Assert.Equal(ticket.SafetyCode, pending.SafetyCode);
        Assert.Matches(@"^\d{4}( \d{4}){5}$", pending.SafetyCode);
        Assert.Equal("alice-android", pending.Name);

        var digits = ticket.SafetyCode.Replace(" ", "");
        var wrong = digits[..^1] + (digits[^1] == '9' ? '0' : (char)(digits[^1] + 1));
        var rosterBefore = hub.Relay.RawRoster(AliceAccount).Count;
        Assert.Equal(AccountSyncMessages.SafetyCodeMismatch,
            (await Assert.ThrowsAsync<AccountSyncException>(() => win.Engine.ApproveWithSafetyCodeAsync(android.DeviceId, wrong))).Code);
        Assert.Equal(rosterBefore, hub.Relay.RawRoster(AliceAccount).Count);
        Assert.Empty(hub.Relay.RawWraps(AliceAccount, android.DeviceId));
        await android.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.AwaitingApproval, android.Engine.Status);

        await win.Engine.ApproveWithSafetyCodeAsync(android.DeviceId, ticket.SafetyCode);
        await android.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.Active, android.Engine.Status);
        Assert.Contains(1u, android.Engine.KnownEpochs);
        Assert.Equal(2, android.Engine.Devices().Count(x => x.Active));
        Assert.Equal("alice-android", android.Engine.Devices().Single(x => x.ThisDevice).Name);
    }

    // ---------------------------------------------------------------- T-A5

    /// T-A5: QR path. Scanning the QR of one request while approving a swapped request is refused; the matching QR approves
    /// and the new device sees the approver's acknowledgement of its QR secret in the key wrap.
    [Fact]
    public async Task T_A5_QrHashMismatchRefused()
    {
        var hub = NewHub();
        var (win, _, _) = await AliceAsync(hub);
        var android = hub.AddDevice("alice-android", "android");
        var impostor = hub.AddDevice("alice-android", "android");    // same display name, different request
        var tAndroid = await android.Engine.TurnOnAsNewDeviceAsync(Synth.Alice, AccountSyncMode.Automatic);
        var tImpostor = await impostor.Engine.TurnOnAsNewDeviceAsync(Synth.Alice, AccountSyncMode.Automatic);
        Assert.Equal(2, (await win.Engine.PendingJoinsAsync()).Count);

        // the user scans the real phone's QR, but the request being approved is the impostor's (swapped join request)
        Assert.Equal(AccountSyncMessages.QrMismatch,
            (await Assert.ThrowsAsync<AccountSyncException>(() => win.Engine.ApproveWithQrAsync(impostor.DeviceId, tAndroid.QrPayload))).Code);
        var bad = (byte[])tAndroid.QrPayload.Clone();
        bad[3] ^= 0x40;
        Assert.Equal(AccountSyncMessages.QrMismatch,
            (await Assert.ThrowsAsync<AccountSyncException>(() => win.Engine.ApproveWithQrAsync(android.DeviceId, bad))).Code);
        Assert.Empty(hub.Relay.RawWraps(AliceAccount, impostor.DeviceId));
        Assert.Empty(hub.Relay.RawWraps(AliceAccount, android.DeviceId));

        await win.Engine.ApproveWithQrAsync(android.DeviceId, tAndroid.QrPayload);
        var wrap = Assert.Single(hub.Relay.RawWraps(AliceAccount, android.DeviceId)).Parse();
        Assert.Equal(QrPayload.Ack(tAndroid.QrPayload), wrap.QrAck);
        await android.Engine.SyncAsync();
        await impostor.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.Active, android.Engine.Status);
        Assert.Equal(AccountSyncStatus.AwaitingApproval, impostor.Engine.Status);
        await win.Engine.DenyAsync(impostor.DeviceId);
        Assert.Empty(await win.Engine.PendingJoinsAsync());
        Assert.NotNull(tImpostor);
    }

    // ---------------------------------------------------------------- T-A6

    /// T-A6: recovery-key path on a fresh device after every other device was destroyed: the device joins (co-signed add)
    /// and the old items within retention decrypt, including ones sealed after a key rotation (the rotation added a recovery
    /// wrap without knowing RK). A wrong key and a rotated-away key are refused.
    [Fact]
    public async Task T_A6_RecoveryKeyJoinAfterAllDevicesDestroyed_OldItemsDecrypt()
    {
        var hub = NewHub();
        var (win, others, rk) = await AliceAsync(hub, "alice-mac");
        var mac = others[0];
        win.AddText(Synth.Text(20));
        await hub.RoundAsync();
        await win.Engine.RotateKeysAsync();
        await hub.RoundAsync();
        mac.AddText(Synth.Text(21));            // sealed under epoch 2
        await hub.RoundAsync();
        Assert.Equal(2u, win.Engine.Roster!.Epoch);

        // every device is lost
        win.Keys.Destroy(win.DeviceId);
        mac.Keys.Destroy(mac.DeviceId);

        var wrongDevice = hub.AddDevice("alice-new", "windows");
        Assert.Equal(AccountSyncMessages.RecoveryKeyWrong, (await Assert.ThrowsAsync<AccountSyncException>(() =>
            wrongDevice.Engine.JoinWithRecoveryKeyAsync(Synth.Alice, RecoveryKey.Format(RecoveryKey.NewKey()), AccountSyncMode.Automatic))).Code);
        Assert.Equal(AccountSyncMessages.RecoveryKeyWrong, (await Assert.ThrowsAsync<AccountSyncException>(() =>
            wrongDevice.Engine.JoinWithRecoveryKeyAsync(Synth.Alice, "AAAA-BBBB", AccountSyncMode.Automatic))).Code);

        var fresh = hub.AddDevice("alice-new2", "windows");
        await fresh.Engine.JoinWithRecoveryKeyAsync(Synth.Alice, rk, AccountSyncMode.Automatic);
        Assert.Equal(AccountSyncStatus.Active, fresh.Engine.Status);
        Assert.True(fresh.Engine.Roster!.Devices[fresh.DeviceId].ViaRecoveryKey);
        Assert.Equal([1u, 2u], fresh.Engine.KnownEpochs);
        await fresh.Engine.SyncAsync();
        Assert.True(Has(fresh, Synth.Text(20)));
        Assert.True(Has(fresh, Synth.Text(21)));

        // the recovered device can now remove the lost ones and make a new recovery key; the old key stops working
        await fresh.Engine.RevokeAsync(win.DeviceId);
        await fresh.Engine.RevokeAsync(mac.DeviceId);
        Assert.Equal(1, fresh.Engine.Roster!.ActiveCount);
        var newRk = await fresh.Engine.RotateRecoveryKeyAsync();
        Assert.NotEqual(rk, newRk);
        var late = hub.AddDevice("alice-late", "windows");
        Assert.Equal("RECOVERY_KEY_WRONG", (await Assert.ThrowsAsync<AccountSyncException>(() =>
            late.Engine.JoinWithRecoveryKeyAsync(Synth.Alice, rk, AccountSyncMode.Automatic))).Code);
        var late2 = hub.AddDevice("alice-late2", "windows");
        await late2.Engine.JoinWithRecoveryKeyAsync(Synth.Alice, newRk, AccountSyncMode.Automatic);
        await late2.Engine.SyncAsync();
        // items made by the (now revoked) lost devices before their revocation stay valid history: the revoke entries kept them
        Assert.True(Has(late2, Synth.Text(20)));
        Assert.True(Has(late2, Synth.Text(21)));
        Assert.Equal(0, late2.Engine.DropCounters.GetValueOrDefault("SENDER_REVOKED"));
    }

    // ---------------------------------------------------------------- T-R1

    /// T-R1: revoking alice-android makes a new epoch; Android (keeping its old SRK and keys) cannot open new items; its own
    /// item made after the revocation is rejected by the others even when a relay delivers it.
    [Fact]
    public async Task T_R1_RevokedDeviceCannotOpenNewItems_ItsNewItemsRejected()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac", "alice-android");
        var (mac, android) = (others[0], others[1]);
        win.AddText(Synth.Text(30));
        await hub.RoundAsync();
        Assert.True(Has(android, Synth.Text(30)));
        var oldSrk = android.Keys.GetSecret(android.DeviceId, "srk-1")!;

        await win.Engine.RevokeAsync(android.DeviceId);
        Assert.Equal(2u, win.Engine.Roster!.Epoch);
        Assert.False(win.Engine.Roster.IsActive(android.DeviceId));
        Assert.Empty(hub.Relay.RawWraps(AliceAccount, android.DeviceId));      // mailbox dropped, no wrap of SRK_2 for it
        await hub.RoundAsync();
        Assert.Contains(2u, mac.Engine.KnownEpochs);
        Assert.DoesNotContain(2u, android.Engine.KnownEpochs);
        Assert.Null(android.Keys.GetSecret(android.DeviceId, "srk-2"));

        win.AddText(Synth.Text(31));
        await hub.RoundAsync();
        Assert.True(Has(mac, Synth.Text(31)));
        Assert.False(Has(android, Synth.Text(31)));
        // even with the relay's help (raw blobs) and its kept SRK_1, Android cannot open the new item
        var newItem = hub.Relay.RawItems(AliceAccount).Single(i => ItemEnvelope.ParseHeader(i.Envelope).Epoch == 2);
        Assert.Throws<AccountSyncCryptoException>(() => ItemEnvelope.Open(newItem.Envelope, new EpochKeys(1, oldSrk)));
        Assert.Throws<AccountSyncCryptoException>(() => ItemEnvelope.Open(newItem.Envelope, new EpochKeys(2, oldSrk)));
        // its session is gone
        await Assert.ThrowsAsync<RelayException>(() => hub.Relay.GetItemsAsync(new AccountSession(AliceAccount, "stale", true), null));

        // Android seals a new item (old epoch, valid signature) and a malicious relay delivers it: rejected
        var evil = new MaliciousDevice(android, hub.Relay, AliceAccount);
        evil.Send(new ItemBody { Kind = ItemBody.KindClip, Clip = Clip(Synth.Text(32)) }, hub.Clock.UtcNow, keys: new EpochKeys(1, oldSrk));
        await mac.Engine.SyncAsync();
        await win.Engine.SyncAsync();
        Assert.False(Has(mac, Synth.Text(32)));
        Assert.False(Has(win, Synth.Text(32)));
        Assert.True(mac.Engine.DropCounters.GetValueOrDefault("SENDER_REVOKED") >= 1);
        // and it cannot append to the roster any more
        Assert.Equal(AccountSyncStatus.Active, mac.Engine.Status);
    }

    internal static SyncClip Clip(string text)
    {
        var f = new List<SyncFormat> { new(ClipTypes.PlainText, System.Text.Encoding.UTF8.GetBytes(text)) };
        return new SyncClip
        {
            ContentHash = SyncHash.ContentHash(f.Select(x => (x.Type, x.Data))), Date = 1_764_000_000, LastPasteDate = 1_764_000_000,
            Description = text, QuickPasteText = "", Formats = f,
        };
    }

    // ---------------------------------------------------------------- T-R2

    /// T-R2: "Re-encrypt history": every retained item is re-sealed under the new epoch and the old blobs are gone from the
    /// relay; the revoked device (kept SRK_1) can neither fetch nor open them; a device added later reads the old history.
    [Fact]
    public async Task T_R2_ReencryptHistory_RevokedDeviceWithOldSrkCannotFetchOrOpen()
    {
        var hub = NewHub();
        var (win, others, _) = await AliceAsync(hub, "alice-mac", "alice-android");
        var (mac, android) = (others[0], others[1]);
        win.AddText(Synth.Text(40));
        android.AddText(Synth.Text(41));
        mac.AddText(Synth.Text(42));
        await hub.RoundAsync();
        Assert.True(Has(win, Synth.Text(41)));
        var oldSrk = android.Keys.GetSecret(android.DeviceId, "srk-1")!;
        var before = hub.Relay.RawItems(AliceAccount);
        Assert.Equal(3, before.Count);
        Assert.All(before, i => Assert.Equal(1u, ItemEnvelope.ParseHeader(i.Envelope).Epoch));

        await win.Engine.RevokeAsync(android.DeviceId, reencryptHistory: true);
        var after = hub.Relay.RawItems(AliceAccount);
        Assert.Equal(before.Select(i => i.ItemId).Order(), after.Select(i => i.ItemId).Order());
        Assert.All(after, i => Assert.Equal(2u, ItemEnvelope.ParseHeader(i.Envelope).Epoch));      // old wraps deleted (replaced)
        Assert.DoesNotContain(after, a => before.Any(b => b.Envelope.AsSpan().SequenceEqual(a.Envelope)));
        foreach (var i in after)
        {
            Assert.Throws<AccountSyncCryptoException>(() => ItemEnvelope.Open(i.Envelope, new EpochKeys(1, oldSrk)));
            Assert.Throws<AccountSyncCryptoException>(() => ItemEnvelope.Open(i.Envelope, new EpochKeys(2, oldSrk)));
        }
        // revoked: no fetch at all through the relay (session dropped)
        await android.Engine.SyncAsync();
        Assert.Contains(android.Engine.Log.Lines, l => l.StartsWith("SYNC_ROUND_FAILED_SESSION_REVOKED", StringComparison.Ordinal));

        // a device approved after the rotation (only SRK_2) reads the re-encrypted history, including Android's old item
        var pixel = hub.AddDevice("alice-pixel", "android");
        await hub.JoinAsync(pixel, win, Synth.Alice);
        Assert.Contains(2u, pixel.Engine.KnownEpochs);
        await pixel.Engine.SyncAsync();
        // every retained blob is epoch 2 now, so what pixel reads below was opened with SRK_2
        Assert.True(Has(pixel, Synth.Text(40)));
        Assert.True(Has(pixel, Synth.Text(41)));
        Assert.True(Has(pixel, Synth.Text(42)));
        // re-encryption did not duplicate anything on devices that already had the items
        await hub.RoundAsync();
        Assert.Equal(1, CountOf(mac, Synth.Text(41)));
    }

    // ---------------------------------------------------------------- T-R3

    /// T-R3: the relay withholds the revoke/rotate entries from one device, or forks the roster per device, or rolls it back:
    /// detected within one exchange round; the device stops sending; status "possible tampering".
    [Fact]
    public async Task T_R3_WithheldRevoke_IsDetectedWithinOneRound_SendingStops()
    {
        var hub = NewHub(chaos: true);
        var chaos = (ChaosRelay)hub.Relay;
        var (win, others, _) = await AliceAsync(hub, "alice-mac", "alice-android", "alice-iphone");
        var (mac, android, iphone) = (others[0], others[1], others[2]);
        var head = hub.Relay.RawRoster(AliceAccount).Count;
        chaos.WithholdRosterFrom[iphone.DeviceId] = head + 1;       // iPhone never sees what comes next

        await win.Engine.RevokeAsync(android.DeviceId);             // revoke + rotate (hidden from the iPhone)
        win.AddText(Synth.Text(50));
        await win.Engine.SyncAsync();
        var relayCount = hub.Relay.RawItems(AliceAccount).Count;

        await iphone.Engine.SyncAsync();                            // one exchange round
        Assert.Equal(AccountSyncStatus.PossibleTampering, iphone.Engine.Status);
        Assert.Equal(AccountSyncMessages.PossibleTampering, iphone.Engine.LastMessageCode);
        Assert.Contains(iphone.Engine.Log.Lines, l => l.StartsWith("ROSTER_TAMPER_", StringComparison.Ordinal));
        var id = iphone.AddText(Synth.Text(51));
        await iphone.Engine.SyncAsync();
        Assert.Equal(AccountSyncMessages.PossibleTampering, await iphone.Engine.SendToMyDevicesAsync(id));
        Assert.Equal(relayCount, hub.Relay.RawItems(AliceAccount).Count);
        await mac.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.Active, mac.Engine.Status);   // honest view: unaffected
    }

    [Fact]
    public async Task T_R3_RosterForkPerDevice_IsDetectedWithinOneRound()
    {
        var hub = NewHub(chaos: true);
        var chaos = (ChaosRelay)hub.Relay;
        var (win, others, _) = await AliceAsync(hub, "alice-mac", "alice-android");
        var (mac, android) = (others[0], others[1]);
        var real = hub.Relay.RawRoster(AliceAccount).ToList();
        var st = RosterVerifier.Verify(real, AliceAccount);

        // branch B, shown to Android only: a valid entry at the next seq, signed by alice-mac (a trusted device)
        var forked = SignedRosterEntry.Create(new RosterEntry
        {
            AccountId = AliceAccount, Seq = st.HeadSeq + 1, PrevHash = st.HeadHash, Type = RosterTypes.RecoveryRotate, Signer = mac.DeviceId,
            Epoch = st.Epoch, RkSignPub = P256.PublicKey(ECDsa.Create(ECCurve.NamedCurves.nistP256)),
            RkEncPub = P256.PublicKey(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256)), CreatedAtMs = 1,
        }, d => mac.Keys.Sign(mac.DeviceId, d));
        chaos.ForkRoster[android.DeviceId] = [.. real, forked];
        await android.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.Active, android.Engine.Status);   // branch B alone is a valid chain

        // branch A (everyone else): alice-win approves a new device at the same seq, then sends an item with its view
        var pixel = hub.AddDevice("alice-pixel", "android");
        await hub.JoinAsync(pixel, win, Synth.Alice);
        win.AddText(Synth.Text(55));
        await win.Engine.SyncAsync();

        await android.Engine.SyncAsync();                                // one exchange round
        Assert.Equal(AccountSyncStatus.PossibleTampering, android.Engine.Status);
        Assert.Contains(android.Engine.Log.Lines, l => l == "ROSTER_TAMPER_ROSTER_FORK");
        Assert.False(Has(android, Synth.Text(55)));
        var id = android.AddText(Synth.Text(56));
        Assert.Equal(AccountSyncMessages.PossibleTampering, await android.Engine.SendToMyDevicesAsync(id));

        // rollback: a relay serving a shorter chain than a device already saw is caught too
        chaos.RollbackRoster[mac.DeviceId] = real.Take(real.Count - 1).ToList();
        await mac.Engine.SyncAsync();
        Assert.Equal(AccountSyncStatus.PossibleTampering, mac.Engine.Status);
        Assert.Contains(mac.Engine.Log.Lines, l => l == "ROSTER_TAMPER_ROSTER_ROLLBACK");
    }
}
