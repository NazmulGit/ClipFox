using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ClipFox.App.Infrastructure;
using ClipFox.App.UI;
using ClipFox.Core;
using Microsoft.Win32;

namespace ClipFox.App.Services;

/// <summary>
/// Locked notes (vault). Two methods, like the Mac app:
/// <list type="bullet">
/// <item><b>windows</b>: the 32-byte data key is DPAPI-protected for the current Windows user (vault.json); unlock is
/// gated by Windows Hello (fingerprint/face/PIN) or the Windows password. Locking needs no prompt.</item>
/// <item><b>password</b>: only a PBKDF2-wrapped key (VaultCrypto.WrappedKey) is stored; the password is required to
/// unlock and to lock while locked. Wrong attempts back off (3 free, then 1 s, 2 s, 4 s … 30 s).</item>
/// </list>
/// While unlocked the key sits in <see cref="ClipStore.VaultKey"/>; auto-lock after inactivity, on session lock and on
/// sleep, and on exit.
/// </summary>
internal sealed class VaultService : IDisposable
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("ClipFox vault v1");

    private sealed class VaultFile
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("method")] public string Method { get; set; } = "";
        [JsonPropertyName("dpapi")] public byte[]? Dpapi { get; set; }
        [JsonPropertyName("wrapped")] public VaultCrypto.WrappedKey? Wrapped { get; set; }
    }

    private readonly DispatcherTimer _autoLock;
    private DateTime _lastActivity = DateTime.UtcNow;
    private int _failures;
    private DateTime _retryAfter = DateTime.MinValue;
    private bool _busy;

    public event Action? Changed;

    public VaultService()
    {
        _autoLock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _autoLock.Tick += (_, _) => CheckAutoLock();
        _autoLock.Start();
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        RecoverSettings();
    }

    private static ClipStore Store => AppServices.Store;
    private static UiSettings Ui => AppServices.Ui;

    public string Method => Ui.VaultMethod;
    public bool IsSetUp => Ui.VaultMethod.Length > 0 && File.Exists(Paths.VaultPath);
    public bool IsUnlocked => Store.VaultKey is not null;
    public int LockedCount { get { try { return Store.LockedCount(); } catch { return 0; } } }

    public DateTime? AutoLockAt => IsUnlocked && Ui.VaultAutoLockMinutes > 0
        ? _lastActivity.AddMinutes(Ui.VaultAutoLockMinutes).ToLocalTime() : null;

    public string StatusText
    {
        get
        {
            if (!IsSetUp) return "Not set up";
            if (!IsUnlocked) return "Locked";
            return AutoLockAt is { } t ? $"Unlocked · locks at {t:t}" : "Unlocked";
        }
    }

    public string MethodTitle => Method switch
    {
        "windows" => "Windows account (Windows Hello or Windows password)",
        "password" => "ClipFox password",
        _ => "Not set up",
    };

    /// <summary>If settings were reset but vault.json exists, keep using it (a new key would orphan locked notes).</summary>
    private void RecoverSettings()
    {
        if (Ui.VaultMethod.Length > 0 && File.Exists(Paths.VaultPath)) return;
        var f = ReadFile();
        if (f is not null && f.Method is "windows" or "password")
        {
            Ui.VaultMethod = f.Method;
            AppServices.SaveUiSoon();
        }
        else if (Ui.VaultMethod.Length > 0 && !File.Exists(Paths.VaultPath))
        {
            Ui.VaultMethod = "";
            AppServices.SaveUiSoon();
        }
    }

    public void NoteActivity() => _lastActivity = DateTime.UtcNow;

    // ------------------------------------------------------------------ unlock / lock

    /// <summary>Unlocks the vault (prompting as the method requires). <paramref name="forcePrompt"/> re-authenticates even when unlocked.</summary>
    public async Task<bool> RequestUnlockAsync(string reason, Window? owner = null, bool forcePrompt = false)
    {
        if (IsUnlocked && !forcePrompt) { NoteActivity(); return true; }
        if (_busy) return false;
        if (!IsSetUp)
        {
            if (LockedCount > 0)
                Dialogs.Info(owner, "Vault key missing",
                    "ClipFox can't find the vault key, so locked notes can't be opened. If you moved your data from another PC, " +
                    "the key stays on the old PC (it is protected for that Windows account). Settings › Security › Reset vault " +
                    "permanently deletes the locked notes so you can start again.");
            else Dialogs.Info(owner, "Locked notes", "No notes are locked yet. Lock a clip with Ctrl+L to set up the vault.");
            return false;
        }
        _busy = true;
        try
        {
            var file = ReadFile();
            if (file is null) { Dialogs.Info(owner, "Vault", "The vault file is unreadable. Settings › Security › Reset vault starts over."); return false; }
            byte[]? key = Method == "windows" ? await UnlockWindowsAsync(file, reason, owner) : await UnlockPasswordAsync(file, reason, owner);
            if (key is null) return false;
            SetKey(key);
            return true;
        }
        finally { _busy = false; }
    }

    private static IntPtr HwndOf(Window? w)
    {
        w ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(x => x.IsActive && x.IsVisible);
        return w is null ? IntPtr.Zero : new WindowInteropHelper(w).Handle;
    }

    private async Task<byte[]?> UnlockWindowsAsync(VaultFile file, string reason, Window? owner)
    {
        using var _ = AppServices.SuppressPopupAutoHide();
        var r = await WindowsAuth.VerifyAsync($"ClipFox wants to {reason}", HwndOf(owner));
        switch (r)
        {
            case AuthResult.Verified:
                return UnprotectDpapi(file, owner);
            case AuthResult.Cancelled:
                return null;
            case AuthResult.Failed:
                AppServices.ShowMessage("Windows couldn't verify you. The notes stay locked.");
                return null;
            default:
                Dialogs.Info(owner, "Can't verify your Windows account",
                    "Windows Hello isn't set up and your Windows password couldn't be checked (accounts that sign in only with a PIN " +
                    "or a security key have no password to check). Set up Windows Hello in Windows Settings › Accounts › Sign-in options, " +
                    "or switch the vault to a ClipFox password.");
                return null;
        }
    }

    private static byte[]? UnprotectDpapi(VaultFile file, Window? owner)
    {
        try
        {
            if (file.Dpapi is null) throw new CryptographicException("missing");
            var key = ProtectedData.Unprotect(file.Dpapi, DpapiEntropy, DataProtectionScope.CurrentUser);
            if (key.Length != VaultCrypto.KeyByteCount) { CryptographicOperations.ZeroMemory(key); throw new CryptographicException("length"); }
            return key;
        }
        catch (CryptographicException)
        {
            Dialogs.Info(owner, "Vault key unreadable",
                "Windows refused to decrypt the vault key. It only opens for the Windows account (and PC) that created it. " +
                "Settings › Security › Reset vault permanently deletes the locked notes so you can start again.");
            return null;
        }
    }

    private async Task<byte[]?> UnlockPasswordAsync(VaultFile file, string reason, Window? owner)
    {
        if (file.Wrapped is null) { Dialogs.Info(owner, "Vault", "The vault file has no wrapped key. Reset the vault to start over."); return null; }
        using var _ = AppServices.SuppressPopupAutoHide();
        while (true)
        {
            var wait = _retryAfter - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                Dialogs.Info(owner, "Too many attempts", $"Try again in {Math.Ceiling(wait.TotalSeconds)} s.");
                return null;
            }
            var pw = Dialogs.Prompt(owner, "Unlock locked notes", $"Enter your ClipFox password to {reason}.", password: true, ok: "Unlock");
            if (pw is null) return null;
            var wrapped = file.Wrapped;
            byte[]? key = null;
            try
            {
                var unlocked = await Task.Run(() => VaultCrypto.UnlockWithPassword(wrapped, pw));
                key = unlocked.Key;
                if (unlocked.Upgraded is { } upgraded)
                {
                    // Wrapped by an earlier version: store it with the current labels right away.
                    try { file.Wrapped = upgraded; WriteFile(file); Log.Info("Vault key re-wrapped with the current labels"); }
                    catch (Exception ex) { file.Wrapped = wrapped; Log.Error("Re-wrapping the vault key failed", ex); }
                }
            }
            catch (VaultException e) when (e.Kind == VaultException.Reason.WrongPassword)
            {
                _failures++;
                if (_failures > 3) _retryAfter = DateTime.UtcNow.AddSeconds(Math.Min(30, Math.Pow(2, _failures - 4)));
                AppServices.ShowMessage("Wrong password");
                continue;
            }
            catch (Exception ex)
            {
                Log.Error("Vault unwrap failed", ex);
                Dialogs.Info(owner, "Vault", "The vault key couldn't be opened (the vault file may be damaged).");
                return null;
            }
            finally { pw = ""; }
            _failures = 0;
            _retryAfter = DateTime.MinValue;
            return key;
        }
    }

    private void SetKey(byte[] key)
    {
        Store.VaultKey = key;              // ClipStore keeps its own copy
        CryptographicOperations.ZeroMemory(key);
        NoteActivity();
        Log.Info("Vault unlocked");
        Changed?.Invoke();
    }

    public void LockNow(bool announce = true)
    {
        if (!IsUnlocked) return;
        Store.VaultKey = null;
        Log.Info("Vault locked");
        DragOut.PurgeAll();
        Changed?.Invoke();
        if (announce) AppServices.ShowMessage("Locked notes are locked");
    }

    private void CheckAutoLock()
    {
        if (!IsUnlocked || Ui.VaultAutoLockMinutes <= 0) return;
        if (DateTime.UtcNow - _lastActivity >= TimeSpan.FromMinutes(Ui.VaultAutoLockMinutes)) LockNow();
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (!Ui.VaultLockOnSessionLock) return;
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect
            or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.SessionLogoff)
            Application.Current?.Dispatcher.BeginInvoke(() => LockNow(announce: false));
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (Ui.VaultLockOnSessionLock && e.Mode == PowerModes.Suspend)
            Application.Current?.Dispatcher.BeginInvoke(() => LockNow(announce: false));
    }

    // ------------------------------------------------------------------ lock / remove lock / delete

    /// <summary>Locks clips. The first call runs setup. With the Windows method no prompt is needed.</summary>
    public async Task<int> LockClipsAsync(IReadOnlyCollection<long> ids, Window? owner = null)
    {
        if (ids.Count == 0) return 0;
        if (!IsSetUp && !await SetupAsync(owner)) return 0;
        try
        {
            int n;
            if (IsUnlocked) n = Store.Lock(ids);
            else if (Method == "windows")
            {
                var file = ReadFile();
                var key = file is null ? null : UnprotectDpapi(file, owner);
                if (key is null) return 0;
                try { n = Store.Lock(ids, key); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            else
            {
                if (!await RequestUnlockAsync("lock notes", owner)) return 0;
                n = Store.Lock(ids);
            }
            NoteActivity();
            Changed?.Invoke();
            if (n > 0) AppServices.ShowMessage(n == 1 ? "Note locked" : $"{n} notes locked");
            return n;
        }
        catch (Exception ex)
        {
            Log.Error("Lock failed", ex);
            Dialogs.Info(owner, "Lock", "The notes couldn't be locked.");
            return 0;
        }
    }

    public async Task<int> RemoveLockAsync(IReadOnlyCollection<long> ids, Window? owner = null)
    {
        if (ids.Count == 0) return 0;
        if (!await RequestUnlockAsync("remove the lock", owner)) return 0;
        try
        {
            int n = Store.RemoveLock(ids);
            NoteActivity();
            Changed?.Invoke();
            if (n > 0) AppServices.ShowMessage(n == 1 ? "Lock removed" : $"Lock removed from {n} notes");
            return n;
        }
        catch (ClipStoreException ex) when (ex.Kind == ClipStoreException.Reason.DecryptionFailed)
        {
            Dialogs.Info(owner, "Remove lock", "A locked note couldn't be decrypted, so nothing was changed.");
            return 0;
        }
    }

    /// <summary>The deliberate path for deleting locked notes: authenticate, confirm, delete.</summary>
    public async Task<int> DeleteLockedAsync(IReadOnlyCollection<long> ids, Window? owner = null)
    {
        if (ids.Count == 0) return 0;
        if (!await RequestUnlockAsync("delete locked notes", owner, forcePrompt: true)) return 0;
        using var _ = AppServices.SuppressPopupAutoHide();
        if (!Dialogs.Confirm(owner, ids.Count == 1 ? "Delete this locked note?" : $"Delete {ids.Count} locked notes?",
                "Locked notes are deleted permanently. This can't be undone.", "Delete", danger: true)) return 0;
        int n = Store.DeleteLocked(ids);
        NoteActivity();
        return n;
    }

    // ------------------------------------------------------------------ setup / change / reset

    public async Task<bool> SetupAsync(Window? owner)
    {
        using var _ = AppServices.SuppressPopupAutoHide();
        int choice = Dialogs.Choose(owner, "Set up locked notes",
            "Locked notes are encrypted on this PC, hidden until you unlock them, and protected from deletion. How do you want to unlock them?",
            new[]
            {
                "My Windows account — Windows Hello (fingerprint, face, PIN) or my Windows password",
                "A separate ClipFox password (needed to unlock; can't be recovered if forgotten)",
            }, ok: "Continue");
        if (choice < 0) return false;
        var key = VaultCrypto.NewKey();
        try
        {
            var file = await BuildFileAsync(choice == 0 ? "windows" : "password", key, owner);
            if (file is null) return false;
            WriteFile(file);
            Ui.VaultMethod = file.Method;
            AppServices.SaveUiSoon();
            SetKey((byte[])key.Clone());
            Log.Info($"Vault set up ({file.Method})");
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static async Task<VaultFile?> BuildFileAsync(string method, byte[] key, Window? owner)
    {
        if (method == "windows")
        {
            return new VaultFile
            {
                Method = "windows",
                Dpapi = ProtectedData.Protect(key, DpapiEntropy, DataProtectionScope.CurrentUser),
            };
        }
        var pw = Dialogs.NewPassword(owner, "Choose a ClipFox password",
            $"At least {VaultCrypto.MinPasswordLength} characters. There is no way to recover it: if you forget it, the only way back is Reset vault, which deletes the locked notes.");
        if (pw is null) return null;
        try
        {
            var wrapped = await Task.Run(() => VaultCrypto.WrapWithPassword(key, pw));
            return new VaultFile { Method = "password", Wrapped = wrapped };
        }
        catch (VaultException e)
        {
            Dialogs.Info(owner, "Password", e.Message);
            return null;
        }
        finally { pw = ""; }
    }

    /// <summary>Switches method or sets a new ClipFox password. Always re-authenticates with the current method.</summary>
    public async Task<bool> ChangeMethodAsync(Window? owner)
    {
        if (!IsSetUp) return await SetupAsync(owner);
        if (!await RequestUnlockAsync("change how locked notes unlock", owner, forcePrompt: true)) return false;
        using var _ = AppServices.SuppressPopupAutoHide();
        int choice = Dialogs.Choose(owner, "Change unlock method", "Choose how locked notes unlock from now on.",
            new[] { "My Windows account (Windows Hello or Windows password)", "A ClipFox password (choose a new one)" }, ok: "Continue",
            selected: Method == "password" ? 1 : 0);
        if (choice < 0) return false;
        var current = Store.VaultKey;
        if (current is null) return false;
        var key = (byte[])current.Clone();
        try
        {
            var file = await BuildFileAsync(choice == 0 ? "windows" : "password", key, owner);
            if (file is null) return false;
            WriteFile(file);
            Ui.VaultMethod = file.Method;
            AppServices.SaveUiSoon();
            Changed?.Invoke();
            AppServices.ShowMessage("Unlock method changed");
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Permanently deletes every locked note and the vault key after a typed "DELETE" confirmation.</summary>
    public bool Reset(Window? owner)
    {
        using var _ = AppServices.SuppressPopupAutoHide();
        int count = LockedCount;
        var typed = Dialogs.Prompt(owner, "Reset vault",
            $"This permanently deletes {count} locked note{(count == 1 ? "" : "s")} and the vault key. It can't be undone.\n\nType DELETE to confirm.",
            ok: "Reset vault", danger: true);
        if (typed is null || typed.Trim() != "DELETE") return false;
        try
        {
            Store.VaultKey = null;
            int n = Store.PurgeLockedClips();
            try { if (File.Exists(Paths.VaultPath)) File.Delete(Paths.VaultPath); } catch (Exception ex) { Log.Error("Deleting vault.json failed", ex); }
            Ui.VaultMethod = "";
            AppServices.SaveUiSoon();
            _failures = 0; _retryAfter = DateTime.MinValue;
            Changed?.Invoke();
            Log.Info($"Vault reset ({n} locked notes deleted)");
            AppServices.ShowMessage("Vault reset");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Vault reset failed", ex);
            return false;
        }
    }

    // ------------------------------------------------------------------ file

    private static VaultFile? ReadFile()
    {
        try
        {
            if (!File.Exists(Paths.VaultPath)) return null;
            var info = new FileInfo(Paths.VaultPath);
            if (info.Length > 64 * 1024) return null;
            return JsonSerializer.Deserialize<VaultFile>(File.ReadAllBytes(Paths.VaultPath));
        }
        catch (Exception ex) { Log.Error("vault.json unreadable", ex); return null; }
    }

    private static void WriteFile(VaultFile f) =>
        Paths.WriteAllTextAtomic(Paths.VaultPath, JsonSerializer.Serialize(f, new JsonSerializerOptions { WriteIndented = true }));

    public void Dispose()
    {
        _autoLock.Stop();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (IsUnlocked) Store.VaultKey = null;
    }
}
