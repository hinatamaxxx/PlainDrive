using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CryptDrive.Crypto;

/// <summary>
/// Windows' own Credential Manager ("Windows 資格情報"), isolated under <see cref="AppBrand.CredentialPrefix"/>.
/// </summary>
public static class WindowsCredentials
{
    public const string TargetPrefix = AppBrand.CredentialPrefix;
    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;
    /// <summary>The largest blob a credential holds (CRED_MAX_CREDENTIAL_BLOB_SIZE).</summary>
    private const int MaxBlob = 5 * 512;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    /// <summary>Stores (or replaces) a generic credential for this Windows user on this PC.</summary>
    public static void Write(string target, byte[] secret, string userName, string? comment = null)
    {
        if (secret.Length > MaxBlob) throw new ArgumentException("The secret is too large for the Credential Manager.", nameof(secret));
        var blob = Marshal.AllocHGlobal(Math.Max(1, secret.Length));
        try
        {
            Marshal.Copy(secret, 0, blob, secret.Length);
            var credential = new Credential
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = target,
                Comment = comment,
                CredentialBlobSize = secret.Length,
                CredentialBlob = blob,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                UserName = userName
            };
            if (!CredWrite(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            // The (protected) secret does not stay in the freed memory.
            Marshal.Copy(new byte[Math.Max(1, secret.Length)], 0, blob, Math.Max(1, secret.Length));
            Marshal.FreeHGlobal(blob);
        }
    }

    /// <summary>The stored secret, or null when there is no such credential.</summary>
    public static byte[]? Read(string target)
    {
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ERROR_NOT_FOUND) return null;
            throw new Win32Exception(error);
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var secret = new byte[credential.CredentialBlobSize];
            if (secret.Length > 0) Marshal.Copy(credential.CredentialBlob, secret, 0, secret.Length);
            return secret;
        }
        finally { CredFree(pointer); }
    }

    public static bool Exists(string target)
    {
        if (CredRead(target, CRED_TYPE_GENERIC, 0, out var pointer)) { CredFree(pointer); return true; }
        var error = Marshal.GetLastWin32Error();
        return error == ERROR_NOT_FOUND ? false : throw new Win32Exception(error);
    }

    /// <summary>Deletes the credential; false when there was none.</summary>
    public static bool Delete(string target)
    {
        if (CredDelete(target, CRED_TYPE_GENERIC, 0)) return true;
        var error = Marshal.GetLastWin32Error();
        return error == ERROR_NOT_FOUND ? false : throw new Win32Exception(error);
    }

    /// <summary>
    /// This user's generic credentials matching <paramref name="filter"/> ("CryptDrive*"), each with what it holds (to
    /// tell, by opening it, which vault's key it is).
    /// </summary>
    public static IReadOnlyList<(string Target, byte[] Secret)> Entries(string filter)
    {
        if (!CredEnumerate(filter, 0, out var count, out var list))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ERROR_NOT_FOUND) return [];
            throw new Win32Exception(error);
        }
        try
        {
            var entries = new List<(string, byte[])>(count);
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.ReadIntPtr(list, index * IntPtr.Size);
                if (Marshal.PtrToStructure<Credential>(item) is not { Type: CRED_TYPE_GENERIC, TargetName: { } name } credential) continue;
                var secret = new byte[credential.CredentialBlobSize];
                if (secret.Length > 0) Marshal.Copy(credential.CredentialBlob, secret, 0, secret.Length);
                entries.Add((name, secret));
            }
            return entries;
        }
        finally { CredFree(list); }
    }

    /// <summary>The targets of this user's credentials matching <paramref name="filter"/> ("CryptDrive*").</summary>
    public static IReadOnlyList<string> Targets(string filter)
    {
        if (!CredEnumerate(filter, 0, out var count, out var list))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ERROR_NOT_FOUND) return [];
            throw new Win32Exception(error);
        }
        try
        {
            var targets = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.ReadIntPtr(list, index * IntPtr.Size);
                if (Marshal.PtrToStructure<Credential>(item) is { Type: CRED_TYPE_GENERIC, TargetName: { } name }) targets.Add(name);
            }
            return targets;
        }
        finally { CredFree(list); }
    }

    /// <summary>The arguments of control.exe that open the Credential Manager on "Windows 資格情報" (not "Web 資格情報", its first page).</summary>
    internal const string WindowsCredentialsPage = "/name Microsoft.CredentialManager /page ?SelectedVault=CredmanVault";

    /// <summary>
    /// Opens Control Panel's Credential Manager straight on "Windows 資格情報", where CryptDrive's entries are listed to
    /// look at or delete by hand; when that cannot be started, the Credential Manager as it opens by itself.
    /// </summary>
    public static void OpenCredentialManager()
    {
        // (by its full path, each argument on its own: Windows.SystemPrograms)
        try { Process.Start(CryptDrive.Windows.SystemPrograms.ControlPanel(WindowsCredentialsPage.Split(' '))); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine($"The Credential Manager could not be opened on Windows Credentials: {error.Message}");
            Process.Start(CryptDrive.Windows.SystemPrograms.ControlPanel("/name", "Microsoft.CredentialManager"));
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredEnumerateW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredEnumerate(string? filter, int flags, out int count, out IntPtr credentials);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);
}
