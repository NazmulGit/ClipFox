using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using ClipFox.App.Infrastructure;
using Windows.Security.Credentials.UI;

namespace ClipFox.App.Services;

/// <summary>Result of asking the user to prove they are the signed-in Windows user.</summary>
internal enum AuthResult { Verified, Cancelled, Failed, Unavailable }

/// <summary>
/// "Windows account" verification for the vault: Windows Hello (fingerprint / face / PIN) through
/// UserConsentVerifier, falling back to the Windows password checked with CredUIPromptForWindowsCredentials +
/// LogonUser (and the resulting token must belong to the current user). This is an app-level gate: the vault key
/// itself is protected by DPAPI for the current user.
/// </summary>
internal static class WindowsAuth
{
    public static async Task<bool> IsHelloAvailableAsync()
    {
        try { return await UserConsentVerifier.CheckAvailabilityAsync() == UserConsentVerifierAvailability.Available; }
        catch (Exception ex) { Log.Warn($"Windows Hello availability check failed: {ex.GetType().Name}"); return false; }
    }

    /// <summary>Hello first; if Hello isn't set up or errors, the Windows password prompt.</summary>
    public static async Task<AuthResult> VerifyAsync(string reason, IntPtr ownerHwnd)
    {
        var hello = await VerifyWithHelloAsync(reason, ownerHwnd);
        if (hello is AuthResult.Verified or AuthResult.Cancelled) return hello;
        return VerifyWindowsPassword(reason, ownerHwnd);
    }

    public static async Task<AuthResult> VerifyWithHelloAsync(string reason, IntPtr ownerHwnd)
    {
        try
        {
            if (!await IsHelloAvailableAsync()) return AuthResult.Unavailable;
            UserConsentVerificationResult r;
            try
            {
                // Desktop apps must parent the Hello dialog to a window or it can open behind other windows.
                r = ownerHwnd != IntPtr.Zero
                    ? await UserConsentVerifierInterop.RequestVerificationForWindowAsync(ownerHwnd, reason)
                    : await UserConsentVerifier.RequestVerificationAsync(reason);
            }
            catch (Exception ex) when (ownerHwnd != IntPtr.Zero)
            {
                Log.Warn($"Hello interop call failed ({ex.GetType().Name}); retrying without owner");
                r = await UserConsentVerifier.RequestVerificationAsync(reason);
            }
            return r switch
            {
                UserConsentVerificationResult.Verified => AuthResult.Verified,
                UserConsentVerificationResult.Canceled => AuthResult.Cancelled,
                UserConsentVerificationResult.RetriesExhausted => AuthResult.Failed,
                _ => AuthResult.Unavailable,
            };
        }
        catch (Exception ex)
        {
            Log.Warn($"Windows Hello verification failed: {ex.GetType().Name}");
            return AuthResult.Unavailable;
        }
    }

    // ------------------------------------------------------------------ password fallback

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string pszMessageText;
        public string pszCaptionText;
        public IntPtr hbmBanner;
    }

    private const int CREDUIWIN_GENERIC = 0x1;
    private const int CREDUIWIN_ENUMERATE_CURRENT_USER = 0x200;
    private const int CRED_PACK_PROTECTED_CREDENTIALS = 0x1;
    private const int ERROR_CANCELLED = 1223;
    private const int LOGON32_LOGON_INTERACTIVE = 2, LOGON32_LOGON_NETWORK = 3, LOGON32_PROVIDER_DEFAULT = 0;

    [DllImport("credui.dll", CharSet = CharSet.Unicode, EntryPoint = "CredUIPromptForWindowsCredentialsW")]
    private static extern int CredUIPromptForWindowsCredentials(ref CREDUI_INFO uiInfo, int authError, ref uint authPackage,
        IntPtr inAuthBuffer, uint inAuthBufferSize, out IntPtr outAuthBuffer, out uint outAuthBufferSize, ref bool fSave, int flags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, EntryPoint = "CredUnPackAuthenticationBufferW", SetLastError = true)]
    private static extern bool CredUnPackAuthenticationBuffer(int flags, IntPtr authBuffer, uint authBufferSize,
        StringBuilder userName, ref int maxUserName, StringBuilder domainName, ref int maxDomainName,
        StringBuilder password, ref int maxPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "LogonUserW", SetLastError = true)]
    private static extern bool LogonUser(string user, string? domain, string password, int logonType, int provider, out IntPtr token);

    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr p);

    /// <summary>
    /// Shows the Windows credential prompt for the current user and validates the password with LogonUser.
    /// Accounts that sign in only with a PIN/Hello (no password) can't be verified this way; the caller then
    /// explains that the "ClipFox password" method is needed.
    /// </summary>
    public static AuthResult VerifyWindowsPassword(string reason, IntPtr ownerHwnd)
    {
        int authError = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var info = new CREDUI_INFO
            {
                cbSize = Marshal.SizeOf<CREDUI_INFO>(),
                hwndParent = ownerHwnd,
                pszCaptionText = "ClipFox",
                pszMessageText = $"Enter your Windows password to {reason}.",
            };
            uint package = 0;
            bool save = false;
            int rc;
            IntPtr outBuf; uint outSize;
            try
            {
                rc = CredUIPromptForWindowsCredentials(ref info, authError, ref package, IntPtr.Zero, 0, out outBuf, out outSize,
                    ref save, CREDUIWIN_ENUMERATE_CURRENT_USER);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return AuthResult.Unavailable;
            }
            if (rc == ERROR_CANCELLED) return AuthResult.Cancelled;
            if (rc != 0) { Log.Warn($"Credential prompt failed ({rc})"); return AuthResult.Unavailable; }

            var user = new StringBuilder(514); var domain = new StringBuilder(338); var pass = new StringBuilder(256);
            int u = user.Capacity, d = domain.Capacity, p = pass.Capacity;
            bool unpacked;
            try
            {
                unpacked = CredUnPackAuthenticationBuffer(CRED_PACK_PROTECTED_CREDENTIALS, outBuf, outSize, user, ref u, domain, ref d, pass, ref p);
            }
            finally
            {
                if (outBuf != IntPtr.Zero)
                {
                    Marshal.Copy(new byte[outSize], 0, outBuf, (int)outSize); // wipe before freeing
                    CoTaskMemFree(outBuf);
                }
            }
            if (!unpacked) return AuthResult.Unavailable; // e.g. PIN / smart-card credential: no password to check

            string userName = user.ToString(), domainName = domain.ToString(), password = pass.ToString();
            pass.Clear();
            pass.Append('\0', pass.Capacity); // best effort: .NET strings can't be reliably zeroed
            if (domainName.Length == 0)
            {
                int slash = userName.IndexOf('\\');
                if (slash > 0) { domainName = userName[..slash]; userName = userName[(slash + 1)..]; }
            }
            var result = CheckPassword(userName, domainName.Length > 0 ? domainName : null, password);
            password = "";
            if (result == AuthResult.Verified) return result;
            if (result == AuthResult.Unavailable) return result;
            authError = 1326; // ERROR_LOGON_FAILURE → the prompt shows "incorrect password"
        }
        return AuthResult.Failed;
    }

    private static AuthResult CheckPassword(string user, string? domain, string password)
    {
        var me = WindowsIdentity.GetCurrent().User;
        foreach (var type in new[] { LOGON32_LOGON_INTERACTIVE, LOGON32_LOGON_NETWORK })
        {
            if (!LogonUser(user, domain, password, type, LOGON32_PROVIDER_DEFAULT, out var token))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 1326) return AuthResult.Failed;      // wrong user name or password
                if (err == 1385) continue;                      // logon type not granted: try the next one
                Log.Warn($"LogonUser failed ({err})");
                continue;
            }
            try
            {
                using var id = new WindowsIdentity(token);
                // The password must belong to *this* Windows account, not just any account on the machine.
                return me is not null && id.User is not null && id.User.Equals(me) ? AuthResult.Verified : AuthResult.Failed;
            }
            finally { Interop.Native.CloseHandle(token); }
        }
        return AuthResult.Unavailable;
    }
}
