using System.Runtime.InteropServices;
using System.Text;
using ClipFox.App.Infrastructure;

namespace ClipFox.App.Services;

/// <summary>Small secret store for the app and the Screenshot agent (sync passphrase, upload keys…).</summary>
public interface ISecretStore
{
    /// <summary>The secret, or null when missing or unreadable.</summary>
    string? Get(string name);
    /// <summary>Creates or replaces the secret. Returns false on failure (nothing is logged about the value).</summary>
    bool Set(string name, string value);
    /// <summary>Deletes the secret; true when it was deleted or didn't exist.</summary>
    bool Delete(string name);
}

/// <summary>
/// Windows Credential Manager (generic credentials, persisted per user on this machine). Target names are
/// "ClipFox/&lt;name&gt;" (the sync passphrase is "ClipFox/sync"). Values are UTF-8, at most 2560 bytes.
/// </summary>
public sealed class CredentialManagerSecretStore : ISecretStore
{
    private const uint CRED_TYPE_GENERIC = 1;
    private const uint CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;
    public const int MaxBlobBytes = 5 * 512;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    public static string TargetFor(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Secret name required", nameof(name));
        return name.StartsWith("ClipFox/", StringComparison.Ordinal) ? name : "ClipFox/" + name;
    }

    /// <summary>Last Win32 error from a failed call (for the self-test report; never includes values).</summary>
    public int LastError { get; private set; }

    public string? Get(string name)
    {
        var target = TargetFor(name);
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var p))
        {
            LastError = Marshal.GetLastWin32Error();
            if (LastError != ERROR_NOT_FOUND) Log.Warn($"CredRead failed ({LastError})");
            return null;
        }
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(p);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return "";
            if (cred.CredentialBlobSize > MaxBlobBytes) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { Array.Clear(bytes); }
        }
        finally { CredFree(p); }
    }

    public bool Set(string name, string value)
    {
        var target = TargetFor(name);
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaxBlobBytes) { Array.Clear(bytes); return false; }
        IntPtr pTarget = IntPtr.Zero, pUser = IntPtr.Zero, pBlob = IntPtr.Zero;
        try
        {
            pTarget = Marshal.StringToCoTaskMemUni(target);
            pUser = Marshal.StringToCoTaskMemUni(Environment.UserName);
            pBlob = Marshal.AllocCoTaskMem(Math.Max(1, bytes.Length));
            Marshal.Copy(bytes, 0, pBlob, bytes.Length);
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = pTarget,
                UserName = pUser,
                CredentialBlob = pBlob,
                CredentialBlobSize = (uint)bytes.Length,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
            };
            if (CredWrite(ref cred, 0)) return true;
            LastError = Marshal.GetLastWin32Error();
            Log.Warn($"CredWrite failed ({LastError})");
            return false;
        }
        finally
        {
            Array.Clear(bytes);
            if (pBlob != IntPtr.Zero)
            {
                Marshal.Copy(new byte[Math.Max(1, bytes.Length)], 0, pBlob, Math.Max(1, bytes.Length));
                Marshal.FreeCoTaskMem(pBlob);
            }
            if (pTarget != IntPtr.Zero) Marshal.FreeCoTaskMem(pTarget);
            if (pUser != IntPtr.Zero) Marshal.FreeCoTaskMem(pUser);
        }
    }

    public bool Delete(string name)
    {
        if (CredDelete(TargetFor(name), CRED_TYPE_GENERIC, 0)) return true;
        LastError = Marshal.GetLastWin32Error();
        return LastError == ERROR_NOT_FOUND;
    }
}
