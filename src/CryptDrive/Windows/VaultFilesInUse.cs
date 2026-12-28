using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using CryptDrive.Explorer;
using CryptDrive.Upload;

namespace CryptDrive.Windows;

/// <summary>
/// A local file currently held open (for reading or writing) by another application, plus its friendly app name from
/// Windows Restart Manager when available.
/// </summary>
public readonly record struct FileInUseInfo(string FilePath, string FileName, string? AppName);

/// <summary>
/// Windows Explorer-parity detection of locally hydrated vault files currently open in another application (video
/// players, PDF viewers, editors, etc.). Uses <see cref="FileHandles.Open"/> with <c>GENERIC_READ</c> +
/// <c>FileShare.None</c> (skipping symlinks/junctions and unhydrated cloud placeholders so 0 bytes are hydrated) and
/// queries Windows Restart Manager (<c>rstrtmgr.dll</c>) ONLY for the single locked file to report its app name.
/// </summary>
public static class VaultFilesInUse
{
    private const int HResultSharingViolation = unchecked((int)0x80070020);
    private const int HResultLockViolation = unchecked((int)0x80070021);
    private const int ErrorMoreData = 234;
    private const int TransientRetries = 2;

    /// <summary>Delay (ms) between transient sharing/lock violation retries (default 150 ms; tests may override).</summary>
    internal static int TransientRetryDelayMs { get; set; } = 150;

    /// <summary>
    /// Whether <paramref name="fullPath"/> is currently held open with data/delete access by any process.
    /// Returns false for missing, inaccessible, or closed files (including ReadOnly files).
    /// Retries up to 2 times (<see cref="TransientRetryDelayMs"/> ms apart) ONLY on sharing/lock violations so brief
    /// thumbnailer or antivirus scans settle without false-blocking (0 ms overhead when the file is not locked).
    /// </summary>
    public static bool IsFileInUse(string fullPath, CancellationToken stop = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (stop.IsCancellationRequested) return false;
            try
            {
                using var handle = FileHandles.Open(fullPath, FileHandles.GenericRead, FileShare.None);
                return false;
            }
            catch (IOException error) when (error.HResult is HResultSharingViolation or HResultLockViolation)
            {
                if (attempt >= TransientRetries) return true;
                var delay = TransientRetryDelayMs;
                if (delay > 0)
                {
                    if (stop.CanBeCanceled)
                    {
                        if (stop.WaitHandle.WaitOne(delay)) return false;
                    }
                    else
                    {
                        Thread.Sleep(delay);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Checks a single local file (skipping OS shell metadata, symlinks, and unhydrated cloud placeholders). Returns its
    /// info and locking application name (from <c>rstrtmgr.dll</c>) if open; null otherwise.
    /// </summary>
    public static FileInUseInfo? FindInFile(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || TransientSyncFiles.IsOsShellMetadata(Path.GetFileName(fullPath)) || !File.Exists(fullPath)) return null;
        try
        {
            var info = new FileInfo(fullPath);
            var attributes = info.Attributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget is not null) return null;
            if ((attributes & (FileAttributes.Offline | FileHandles.RecallOnDataAccessAttribute)) != 0) return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        return IsFileInUse(fullPath)
            ? new FileInUseInfo(fullPath, Path.GetFileName(fullPath), FindLockingAppName(fullPath))
            : null;
    }

    /// <summary>
    /// Scans <paramref name="root"/> iteratively (without hydrating cloud folders/files or following links) and returns
    /// the first locally hydrated file currently open in another app, or null if none.
    /// </summary>
    public static FileInUseInfo? FindInDirectory(string root, IReadOnlyCollection<string> localOnly, CancellationToken stop = default)
    {
        if (stop.IsCancellationRequested || string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            if (stop.IsCancellationRequested) return null;
            var folder = pending.Pop();
            FileSystemInfo[] entries;
            try { entries = PlaceholderCompatibility.ListHere(folder); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            foreach (var entry in entries)
            {
                if (stop.IsCancellationRequested) return null;
                FileAttributes attributes;
                try { attributes = entry.Attributes; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                if (entry is DirectoryInfo inner)
                {
                    if ((attributes & FileAttributes.ReparsePoint) != 0 && (inner.LinkTarget is not null || IsForeignReparseDirectory(inner.FullName))) continue;
                    if (localOnly.Contains(inner.Name, StringComparer.OrdinalIgnoreCase) && (attributes & FileAttributes.ReparsePoint) == 0) continue;
                    pending.Push(inner);
                    continue;
                }
                if (entry is not FileInfo file) continue;
                if (TransientSyncFiles.IsOsShellMetadata(file.Name)) continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0 && file.LinkTarget is not null) continue;
                if ((attributes & (FileAttributes.Offline | FileHandles.RecallOnDataAccessAttribute)) != 0) continue;
                if (IsFileInUse(file.FullName, stop))
                    return stop.IsCancellationRequested ? null : new FileInUseInfo(file.FullName, file.Name, FindLockingAppName(file.FullName));
            }
        }
        return null;
    }

    private static bool IsForeignReparseDirectory(string fullPath)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory: true);
            return FileHandles.IsForeignReparse(FileHandles.AttributeTag(handle).ReparseTag);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Checks a local file or directory subtree for any open hydrated file.</summary>
    public static FileInUseInfo? FindInPath(string fullPath, IReadOnlyCollection<string> localOnly) =>
        string.IsNullOrEmpty(fullPath) ? null
        : File.Exists(fullPath) ? FindInFile(fullPath)
        : Directory.Exists(fullPath) ? FindInDirectory(fullPath, localOnly)
        : null;

    /// <summary>Checks the vault's virtual USB drive, <c>SyncFolder</c>, and any temp <see cref="OpenedFiles"/> extracted for that vault.</summary>
    public static FileInUseInfo? FindInVault(VaultProfile vault)
    {
        if (DokanUsbDriveProvider.FindFileInUse(vault.Id) is { } usbOpen)
            return usbOpen;
        if (vault.SyncFolder.Length > 0 && FindInDirectory(vault.SyncFolder, VaultCatalog.LocalOnlyFolders(vault)) is { } synced)
            return synced;
        return OpenedFiles.FindInUseForVault(vault.Id);
    }

    /// <summary>Checks a specific vault-relative file or folder path across the vault's virtual USB drive, local <c>SyncFolder</c>, and <see cref="OpenedFiles"/>.</summary>
    public static FileInUseInfo? FindInVaultTarget(VaultProfile vault, string vaultRelativePath)
    {
        var normalized = vaultRelativePath.Replace('\\', '/').Trim('/');
        if (DokanUsbDriveProvider.FindFileInUse(vault.Id, normalized.Length == 0 ? null : normalized) is { } usbOpen)
            return usbOpen;
        if (vault.SyncFolder.Length > 0)
        {
            var local = vaultRelativePath.Length == 0
                ? vault.SyncFolder
                : Path.Combine(vault.SyncFolder, vaultRelativePath.Replace('/', '\\'));
            if (FindInPath(local, VaultCatalog.LocalOnlyFolders(vault)) is { } synced)
                return synced;
        }
        return OpenedFiles.FindInUseForVault(vault.Id, normalized.Length == 0 ? null : normalized);
    }

    /// <summary>Returns the first open file across <paramref name="vaults"/>, paired with the vault holding it.</summary>
    public static (VaultProfile Vault, FileInUseInfo File)? FindInAnyVault(IEnumerable<VaultProfile> vaults)
    {
        foreach (var vault in vaults)
            if (FindInVault(vault) is { } open)
                return (vault, open);
        return null;
    }

    /// <summary>Windows Explorer-style refusal message for delete, rename, move, overwrite, sign-out, remove, or quit.</summary>
    public static string OperationBlockedMessage(FileInUseInfo open) =>
        open.AppName is { Length: > 0 } app
            ? Loc.F("「{0}」は「{1}」によって開かれているため、この操作を完了できません。\n\nファイルを閉じてから、もう一度実行してください。", open.FileName, app)
            : Loc.F("「{0}」は別のプログラムによって開かれているため、この操作を完了できません。\n\nファイルを閉じてから、もう一度実行してください。", open.FileName);

    /// <summary>
    /// Queries Windows Restart Manager (<c>rstrtmgr.dll</c>) for the friendly application name holding <paramref name="fullPath"/>,
    /// skipping the current process. Returns null if unavailable or no external process is reported.
    /// </summary>
    public static string? FindLockingAppName(string fullPath)
    {
        uint session = 0;
        var started = false;
        try
        {
            var key = new char[33];
            if (RmStartSession(out session, 0, key) != 0) return null;
            started = true;
            string[] resources = [fullPath];
            if (RmRegisterResources(session, (uint)resources.Length, resources, 0, null, 0, null) != 0) return null;
            uint count = 0;
            uint reason = 0;
            var res = RmGetList(session, out var needed, ref count, null, ref reason);
            if (res == ErrorMoreData && needed > 0)
            {
                var infos = new RM_PROCESS_INFO[needed];
                count = needed;
                res = RmGetList(session, out needed, ref count, infos, ref reason);
                if (res == 0)
                {
                    var self = Environment.ProcessId;
                    for (var i = 0; i < count; i++)
                    {
                        if (infos[i].Process.dwProcessId == self) continue;
                        var app = infos[i].strAppName?.Trim();
                        if (!string.IsNullOrEmpty(app)) return app;
                    }
                }
            }
            return null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or SEHException or ExternalException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (started)
            {
                try { RmEndSession(session); }
                catch { }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, [Out] char[] strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFileNames, uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);
}
