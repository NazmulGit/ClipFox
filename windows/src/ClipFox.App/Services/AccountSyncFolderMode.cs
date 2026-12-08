using System.IO;
using System.Security.Cryptography;
using ClipFox.App.Infrastructure;
using ClipFox.Core;
using ClipFox.Core.AccountSync;
using ClipFox.Core.AccountSync.FolderRelay;

namespace ClipFox.App.Services;

/// DPAPI (current Windows user) protection for the account-sync key file. Same mechanism the vault's "windows" method uses.
internal sealed class DpapiProtector : ISecretProtector
{
    public static readonly DpapiProtector Instance = new();
    private static readonly byte[] Entropy = "ClipFox account sync keys v1"u8.ToArray();
    public string Label => "Windows DPAPI (current user)";
    public byte[] Protect(byte[] plaintext) => ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] blob) => ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
}

/// <summary>
/// PREVIEW (behind "AccountSyncPreview": true, default false): account sync over a folder the user picks (CF-I2). The engine
/// writes ONLY ciphertext files into "ClipFox Account Sync" inside that folder. Private state stays local in
/// %LOCALAPPDATA%\ClipFox\account-sync (DPAPI-protected keys, engine state, settings, device id) and is never put in the
/// shared folder.
///
/// Preview limit: the engine works on its own preview clip store (account-sync\preview-clips.db), NOT the real clip
/// history, and only syncs when you press "Sync now" (there is no background timer). Wiring it to the real history is a
/// later step (OPEN_ISSUES). No network code: the folder is a plain path; the cloud app or the share does the copying.
/// </summary>
internal sealed class AccountSyncFolderMode : IDisposable
{
    public const string AccountLabel = "folder";

    private static AccountSyncFolderMode? _current;
    public static AccountSyncFolderMode? Current => _current;

    public static string PrivateDir => Path.Combine(Paths.LocalDir, "account-sync");

    public string Folder { get; }
    public FolderRelayTransport Transport { get; }
    public AccountSyncEngine Engine { get; }
    public AccountSyncSettings Settings { get; }
    public ClipStore Store { get; }
    private readonly FileDeviceKeyStore _keys;
    private readonly FolderIdentityProvider _identity;
    private int _clipCounter;
    /// Shown once after Turn on / New recovery key, then cleared.
    public RecoveryKeySetup? PendingRecoveryKey { get; set; }
    /// The safety code this device showed when it asked to join (to compare on the approving device).
    public string? OwnJoinCode { get; set; }

    private string SettingsPath => Path.Combine(PrivateDir, AccountSyncSettings.FileName);

    private AccountSyncFolderMode(string folder, int sizeCapMb, int itemCap)
    {
        Folder = folder;
        var clock = new SystemSyncClock();
        Transport = new FolderRelayTransport(folder, clock, FolderSyncSetup.Options(sizeCapMb, itemCap, PrivateDir));
        var dev = FolderSyncSetup.LoadOrCreateDevice(PrivateDir, Environment.MachineName, Transport.Root);
        Settings = AccountSyncSettings.Load(SettingsPath);
        Store = new ClipStore(Path.Combine(PrivateDir, "preview-clips.db"));
        _keys = new FileDeviceKeyStore(PrivateDir, DpapiProtector.Instance, Transport.Root);
        _identity = new FolderIdentityProvider(Transport) { CreateAccountIfMissing = false };
        Engine = new AccountSyncEngine(Store, Settings, _keys, Transport, _identity, clock,
            new AccountSyncDeviceOptions { DeviceId = dev.DeviceId, Name = dev.Name, Platform = "windows" },
            new FileAccountSyncStateStore(Path.Combine(PrivateDir, FileAccountSyncStateStore.FileName)));
    }

    /// Opens (or re-opens for another folder / caps) the folder mode and resumes a saved session. Returns a code.
    public static async Task<string> OpenAsync(string folder, int sizeCapMb, int itemCap)
    {
        var code = FolderSyncSetup.ValidateFolder(folder, Paths.DataDir);
        if (code == FolderSyncSetup.FolderOk && FolderSyncSetup.ValidateFolder(folder, Paths.LocalDir) is var c2 && c2 != FolderSyncSetup.FolderOk) code = c2;
        if (code != FolderSyncSetup.FolderOk) return code;
        Close();
        _current = new AccountSyncFolderMode(folder.Trim().Trim('"'), sizeCapMb, itemCap);
        try { await _current.Engine.ResumeAsync(AccountLabel); }
        catch (Exception e) when (e is RelayException or AccountSyncException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Account sync (folder) resume failed: {e.GetType().Name}");
        }
        return code;
    }

    public static void Close()
    {
        _current?.Dispose();
        _current = null;
    }

    public bool FolderHasAccount => Transport.HasAccount();

    public async Task<RecoveryKeySetup> TurnOnAsFirstDeviceAsync(AccountSyncMode mode)
    {
        _identity.CreateAccountIfMissing = true;
        try
        {
            var setup = await Engine.TurnOnAsFirstDeviceAsync(AccountLabel, mode);
            PendingRecoveryKey = setup;
            return setup;
        }
        finally { _identity.CreateAccountIfMissing = false; SaveSettings(); }
    }

    public async Task<string> AskToJoinAsync(AccountSyncMode mode)
    {
        var ticket = await Engine.TurnOnAsNewDeviceAsync(AccountLabel, mode);
        OwnJoinCode = ticket.SafetyCode;
        SaveSettings();
        return ticket.SafetyCode;
    }

    public async Task JoinWithRecoveryKeyAsync(string recoveryKey, AccountSyncMode mode)
    {
        await Engine.JoinWithRecoveryKeyAsync(AccountLabel, recoveryKey, mode);
        SaveSettings();
    }

    /// Adds a synthetic preview clip (never the real clipboard) to the preview store.
    public long AddPreviewClip()
    {
        var n = Interlocked.Increment(ref _clipCounter);
        var text = $"ClipFox preview clip {n} ({DateTime.Now:t})";
        return Store.AddClip([new ClipFormat(ClipTypes.PlainText, System.Text.Encoding.UTF8.GetBytes(text))], text, "clipfox-preview").Id;
    }

    public int PreviewClipCount => Store.Clips(new ClipFilter { Limit = 0 }).Count;

    public void SaveSettings()
    {
        try { Settings.Save(SettingsPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn($"Account sync settings save failed: {e.GetType().Name}"); }
    }

    public void Dispose()
    {
        Store.Dispose();
        _keys.Dispose();
    }
}
