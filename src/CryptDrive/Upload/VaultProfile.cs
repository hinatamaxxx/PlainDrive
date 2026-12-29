using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CryptDrive.Windows;

namespace CryptDrive.Upload;

/// <summary>A Cryptomator vault on Google Drive that CryptDrive shows, with the name the user gave it.</summary>
public sealed record VaultProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; init; } = "";
    /// <summary>The vault folder in Google Drive: "googledrive:&lt;folder id&gt;".</summary>
    public string EncryptedFolder { get; init; } = "";
    /// <summary>The same folder in Google Drive, e.g. /My Drive/Cryptomator.</summary>
    public string DrivePath { get; init; } = "";
    /// <summary>
    /// The Google account (its address) whose Google Drive holds the vault; "" for a vault added before CryptDrive kept
    /// it (filled in quietly once the vault is unlocked with the account signed in, see
    /// <see cref="VaultCatalog.WithAccountEmail"/>). Signed in with another account, the vault is shown under its own
    /// account and cannot be opened until that account is signed in again.
    /// </summary>
    public string AccountEmail { get; init; } = "";
    /// <summary>
    /// The Google account's subject (Google's id of it, which never changes, 案A): "" when not known (a vault recorded
    /// before CryptDrive kept it). Compared before the address when both sides have one (a recycled address is another
    /// account). The location stays "googledrive:&lt;folder id&gt;" (Fable M-10): the account is kept here, beside it.
    /// </summary>
    public string AccountSub { get; init; } = "";
    /// <summary>Show this vault in Windows Explorer with online/offline switching (a Windows "cloud files" folder).</summary>
    public bool ExplorerSync { get; init; }
    /// <summary>The Explorer folder for this vault, e.g. C:\Users\me\CryptDrive\Cryptomator.</summary>
    public string SyncFolder { get; init; } = "";
    /// <summary>Keep folders that can be made again (<see cref="VaultCatalog.RebuildableFolders"/>) on this PC only, out of the vault.</summary>
    public bool SkipRebuildableFolders { get; init; }
    /// <summary>Mount this vault as a zero-local-disk virtual USB drive via Dokan Library v2.</summary>
    public bool UsbDriveMount { get; init; }
    /// <summary>Preferred drive letter ("D".."Z") for <see cref="UsbDriveMount"/>, or "" to auto-pick from Z down to D.</summary>
    public string UsbDriveLetter { get; init; } = "";
    /// <summary>Allow sandboxed tools and background Windows services on this PC to access the mounted virtual USB drive letter (omits Dokan CurrentSession isolation when true).</summary>
    public bool UsbAllowOtherSessions { get; init; }
    /// <summary>When true, the user explicitly disconnected (temporarily hid) this drive; persists across restarts until 1-click reconnect.</summary>
    public bool Disconnected { get; init; }
    /// <summary>True when this profile mounts the account's My Drive root folder directly (protects My Drive root from rename/trash operations).</summary>
    public bool IsMyDriveRoot { get; init; }

    /// <summary>
    /// What a later version wrote of this drive that this one does not know: kept as read and written back.
    /// Left out of <see cref="Equals(VaultProfile?)"/> so saving settings does not restart unchanged bridges.
    /// </summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }

    // Profiles loaded again from the settings are equal when nothing structural changed,
    // so saving settings (including 1-click Disconnected toggles handled via NativeUnlock.Changed) does not tear down unchanged Bridge wrappers.
    public bool Equals(VaultProfile? other) =>
        other is not null && Id == other.Id && Name == other.Name && EncryptedFolder == other.EncryptedFolder && DrivePath == other.DrivePath &&
        ExplorerSync == other.ExplorerSync && SyncFolder == other.SyncFolder && SkipRebuildableFolders == other.SkipRebuildableFolders &&
        UsbDriveMount == other.UsbDriveMount && UsbDriveLetter == other.UsbDriveLetter && UsbAllowOtherSessions == other.UsbAllowOtherSessions &&
        IsMyDriveRoot == other.IsMyDriveRoot;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id);
        hash.Add(Name);
        hash.Add(EncryptedFolder);
        hash.Add(SyncFolder);
        hash.Add(ExplorerSync);
        hash.Add(UsbDriveMount);
        hash.Add(UsbDriveLetter);
        hash.Add(UsbAllowOtherSessions);
        hash.Add(IsMyDriveRoot);
        return hash.ToHashCode();
    }
}

public static class VaultCatalog
{
    /// <summary>The default folder in My Drive for new folders created by PlainDrive.</summary>
    public const string CloudFolderName = AppBrand.CloudFolderName;

    /// <summary>Folders tools make again on their own (Python environments, npm packages, Python's caches).</summary>
    public static readonly string[] RebuildableFolders = [".venv", "node_modules", "__pycache__"];

    /// <summary>Whether experimental features are enabled via <see cref="AppBrand.ExperimentalEnvVar"/> (ignored in Store builds).</summary>
    public static bool ExperimentalFeatures => ExperimentalFeaturesForTesting.Value ?? (!Windows.AppUpdater.IsStoreBuild && !Windows.MsixPackage.HasStoreIdentity && Environment.GetEnvironmentVariable(AppBrand.ExperimentalEnvVar) == "1");

    /// <summary>For the tests: the window as a release shows it (false) or as a build of one's own does (true); null: this build's.</summary>
    internal static readonly AsyncLocal<bool?> ExperimentalFeaturesForTesting = new();

    /// <summary>For the tests: override whether dev visual mode (dev icons and isolated Dev taskbar AUMID) is active; null uses runtime flags.</summary>
    internal static readonly AsyncLocal<bool?> IsDevModeForTesting = new();

    /// <summary>
    /// Whether this process is running in local developer/test mode (dev icons and isolated Dev taskbar identity).
    /// Always <see langword="false"/> in <c>STORE_BUILD</c> or packaged Microsoft Store runs.
    /// </summary>
    public static bool IsDevMode =>
#if STORE_BUILD
        false;
#else
        IsDevModeForTesting.Value ?? (
            !Windows.MsixPackage.HasStoreIdentity
            && !Windows.AppUpdater.IsStoreBuild
            && (Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar) == "1"
                || ExperimentalFeatures
                || !string.IsNullOrEmpty(AppSettings.SandboxFolder)));
#endif

    /// <summary>The folders a vault keeps on this PC only (none in a release: everything is sent).</summary>
    public static IReadOnlyCollection<string> LocalOnlyFolders(VaultProfile vault) => ExperimentalFeatures && vault.SkipRebuildableFolders ? RebuildableFolders : [];

    /// <summary>An account's address as compared and kept as a key: trimmed and in lower case ("" for none).</summary>
    public static string NormalizedEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    /// <summary>
    /// The vault whose Explorer folder is <paramref name="folder"/> or holds it, with the folder's path in the vault
    /// ('/' separated, "" for the vault's root); null when the folder is in no vault shown in Explorer.
    /// </summary>
    private static string? TryFullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    public static (VaultProfile Vault, string Destination)? ExplorerFolderOf(IEnumerable<VaultProfile> vaults, string folder, Func<string, bool>? hasActiveExplorerProvider = null)
    {
        if (TryFullPath(folder) is not { } full) return null;
        var list = vaults as IReadOnlyList<VaultProfile> ?? vaults.ToList();
        foreach (var vault in list)
        {
            if (Windows.DokanUsbDriveProvider.MountedLetterFor(vault.Id) is not { } usbLetter) continue;
            var usbRoot = $"{char.ToUpperInvariant(usbLetter)}:";
            if (full.Equals(usbRoot, StringComparison.OrdinalIgnoreCase)) return (vault, "");
            if (full.StartsWith(usbRoot + "\\", StringComparison.OrdinalIgnoreCase)) return (vault, full[(usbRoot.Length + 1)..].Replace('\\', '/'));
        }
        foreach (var vault in list.Where(vault => vault.ExplorerSync && vault.SyncFolder.Length > 0))
        {
            if (Windows.TrayApplication.EffectivelyUsesVirtualUsb(vault, hasActiveExplorerProvider?.Invoke(vault.Id) == true)) continue;
            if (TryFullPath(vault.SyncFolder) is not { } root) continue;
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase)) return (vault, "");
            if (full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return (vault, full[(root.Length + 1)..].Replace('\\', '/'));
        }
        return null;
    }

    /// <summary>The folder that holds the drives' Explorer folders by default (%USERPROFILE%\PlainDrive, or &lt;sandbox&gt;\Drives during -Clean testing).</summary>
    public static string DefaultSyncParent => AppSettings.SandboxFolder is { Length: > 0 } sandbox
        ? Path.Combine(sandbox, "Drives")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppBrand.DefaultSyncFolderName);

    /// <summary>
    /// Tidies <paramref name="parent"/> (the folder Explorer's "CryptDrive" entry opens): a folder directly in it that no
    /// vault of <paramref name="vaults"/> uses (as its Explorer folder, or inside or around one) and that holds no file at
    /// all, anywhere in it (empty folders only), is deleted, so a vault taken off the list, or no longer shown, does not
    /// stay in Explorer as an empty folder. A folder with even one file (also hidden or system ones, or a cloud file's
    /// placeholder), a link (junction or symbolic link) or anything that cannot be read is never touched. The folders
    /// deleted are returned.
    /// </summary>
    public static IReadOnlyList<string> RemoveEmptyLeftoverFolders(string parent, IEnumerable<VaultProfile> vaults)
    {
        var removed = new List<string>();
        if (!Directory.Exists(parent)) return removed;
        var used = vaults.Select(vault => vault.SyncFolder).Where(folder => folder.Length > 0).Select(TryFullPath).OfType<string>().ToList();
        IEnumerable<string> candidates;
        try { candidates = Directory.EnumerateDirectories(parent).ToList(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return removed; }
        foreach (var folder in candidates)
        {
            if (TryFullPath(folder) is not { } full) continue;
            // In use: the vault's own folder, one inside it, or one holding it.
            if (used.Any(vaultFolder => vaultFolder.Equals(full, StringComparison.OrdinalIgnoreCase)
                    || vaultFolder.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(vaultFolder + "\\", StringComparison.OrdinalIgnoreCase))) continue;
            if (!IsEmptyTree(full)) continue;
            // (folder by folder, deepest first, each only while empty: a file put there since the look above keeps its folders)
            LocalCleanup.RemoveEmptyFolders(LocalCleanup.FoldersOf(full));
            if (Directory.Exists(full)) continue;
            removed.Add(full);
            Console.WriteLine("Removed an empty folder no vault uses.");
        }
        return removed;
    }

    /// <summary>
    /// Whether a folder holds folders only, and no file anywhere: false for a file (of any kind), a link (a junction or
    /// symbolic link, or a cloud folder's reparse point) at any depth, or a folder that cannot be read.
    /// </summary>
    internal static bool IsEmptyTree(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var entry in info.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                if (entry is not DirectoryInfo inner) return false;
                if (!IsEmptyTree(inner.FullName)) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// <summary>Where a vault's Explorer folder goes: next to the existing one on the CryptDrive volume, or under the user profile.</summary>
    public static string DefaultSyncFolder(string name, IEnumerable<VaultProfile> existing)
    {
        var parent = existing.Select(profile => profile.SyncFolder).Where(folder => folder.Length > 0).Select(folder => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder))).FirstOrDefault(folder => folder is not null)
                     ?? DefaultSyncParent;
        return FreeSyncFolder(parent, name, existing);
    }

    /// <summary>
    /// The Explorer folder of a vault renamed to <paramref name="name"/>: beside its old one (<paramref name="oldFolder"/>),
    /// named after it; the old one itself when the name makes the same folder.
    /// </summary>
    public static string RenamedSyncFolder(string oldFolder, string name, IEnumerable<VaultProfile> others)
    {
        var fullOld = TryFullPath(oldFolder);
        var parent = (fullOld is not null ? Path.GetDirectoryName(fullOld) : null) ?? DefaultSyncParent;
        if (fullOld is not null && Path.Combine(parent, SafeFolderName(name)).Equals(fullOld, StringComparison.OrdinalIgnoreCase)) return oldFolder;
        return FreeSyncFolder(parent, name, others);
    }

    /// <summary>
    /// A folder name for a vault's name: characters Windows does not allow become '_', dots and spaces at either end go
    /// together (". ." would otherwise be read as the parent folder), and a reserved device name (CON, NUL…) gets a mark,
    /// so the folder is always one folder inside its parent.
    /// </summary>
    internal static string SafeFolderName(string name)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim('.', ' ');
        if (safe.Length == 0) safe = "Drive";
        if (CryptDrive.Vault.DriveNameCodec.IsReservedDeviceName(safe)) safe = "_" + safe;
        return safe;
    }

    private static bool Holds(string outer, string inner) =>
        inner.Equals(outer, StringComparison.OrdinalIgnoreCase) || inner.StartsWith(outer + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string FreeSyncFolder(string parent, string name, IEnumerable<VaultProfile> existing)
    {
        var safe = SafeFolderName(name);
        var roots = existing.Select(v => TryFullPath(v.SyncFolder)).OfType<string>().ToList();
        while (TryFullPath(parent) is { } full && roots.Any(root => Holds(root, full)))
            parent = Path.GetDirectoryName(full) ?? throw new IOException();
        var candidate = Path.Combine(parent, safe);
        for (var index = 2; roots.Any(root => Holds(NormalizeSyncPath(candidate), root)) || HasEntries(candidate); index++)
            candidate = Path.Combine(parent, $"{safe} ({index})");
        return candidate;

        static string NormalizeSyncPath(string path) =>
            (TryFullPath(path) ?? path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        static bool HasEntries(string folder)
        {
            folder = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (File.Exists(folder)) return true;
            if (!Directory.Exists(folder)) return false;
            try
            {
                if (new DirectoryInfo(folder).LinkTarget is not null) return true;
                return Directory.EnumerateFileSystemEntries(folder).Any();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        }
    }

    /// <summary>
    /// What is wrong with a vault's new name (it becomes the name of its folder in Google Drive and of its Explorer folder),
    /// or null when it can be used: not empty, none of / \ : * ? " &lt; &gt; | or a control character, not ending in a dot
    /// or a space, and not a name Windows keeps for itself (CON, NUL…).
    /// </summary>
    public static string? NameProblem(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Loc.T("名前を入力してください。");
        if (name.Any(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c)))
            return Loc.T("名前に次の文字は使えません：/ \\ : * ? \" < > |");
        // (nor one Explorer's navigation pane would read as a resource to load instead of a name: "@…", "ms-resource:…",
        // sec-opus N7; names taken from Google Drive, a vault brought in, are checked the same way)
        if (name is "." or ".." || name[^1] is '.' or ' ' || CryptDrive.Vault.DriveNameCodec.IsReservedDeviceName(name) || name.Any(CryptDrive.Vault.DriveNameCodec.IsBidiControl)
            || name.TrimStart().StartsWith('@') || name.TrimStart().StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            return Loc.F("「{0}」は名前に使えません。", name);
        return name.Length > 200 ? Loc.T("名前が長すぎます。") : null;
    }

    /// <summary>
    /// The cloud-only placeholders under <paramref name="folder"/> (files whose data is not on this PC, not pinned), each as
    /// it is now, for <see cref="LocalCleanup.Remove"/>. Links and <paramref name="localOnly"/> folders are not looked into.
    /// </summary>
    internal static IReadOnlyList<LocalCleanup.Verified> CloudOnlyFiles(string folder, IReadOnlyCollection<string> localOnly, CancellationToken stop = default)
    {
        var files = new List<LocalCleanup.Verified>();
        if (stop.IsCancellationRequested) return files;
        var pending = new Stack<DirectoryInfo>();
        try
        {
            var top = new DirectoryInfo(folder);
            if (!top.Exists || top.LinkTarget is not null) return files;
            pending.Push(top);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return files; }
        while (pending.Count > 0)
        {
            if (stop.IsCancellationRequested) break;
            var directory = pending.Pop();
            // (each folder on its own, Wave 3: one that cannot be listed now — a cloud folder whose provider is not running —
            // is passed over, and the others are still looked at; nothing of it is on the list, so nothing of it is removed)
            try
            {
                foreach (var entry in PlaceholderCompatibility.ListHere(directory))
                {
                    if (stop.IsCancellationRequested) break;
                    if (entry.LinkTarget is not null) continue;
                    if (entry is DirectoryInfo inner)
                    {
                        if (!localOnly.Contains(inner.Name, StringComparer.OrdinalIgnoreCase)) pending.Push(inner);
                        continue;
                    }
                    if ((entry.Attributes & (RecallOnDataAccess | FileAttributes.Offline)) == 0 || (entry.Attributes & Pinned) != 0) continue;
                    if (LocalCleanup.Verified.InSyncPlaceholder(entry.FullName, stop: stop) is { } verified) files.Add(verified);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return files;
    }

    /// <summary>
    /// The folders of <paramref name="root"/> a removal may take away once they are empty (<see cref="LocalCleanup.FoldersOf"/>),
    /// without those kept on this PC only on purpose (<paramref name="localOnly"/>, such as ".venv") and what is in them.
    /// </summary>
    internal static IReadOnlyList<string> FoldersToTidy(string root, IReadOnlyCollection<string> localOnly, CancellationToken stop = default)
    {
        if (stop.IsCancellationRequested) return [];
        var folders = LocalCleanup.FoldersOf(root, stop);
        if (stop.IsCancellationRequested || localOnly.Count == 0 || folders.Count == 0) return folders;
        var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        return folders.Where(folder =>
        {
            var relative = Path.GetRelativePath(top, folder);
            return relative == "." || !relative.Split(Path.DirectorySeparatorChar).Any(part => localOnly.Contains(part, StringComparer.OrdinalIgnoreCase));
        }).ToList();
    }

    /// <summary>
    /// Why <paramref name="folder"/> must never be deleted as a vault's folder on this PC, or null when it may: it has to
    /// be a folder of its own at least two levels deep, and not the user's profile, a folder of Windows' own, the
    /// folder that holds the vaults' folders, or one that holds (or is inside) another vault's folder.
    /// </summary>
    internal static string? VaultFolderDeletionProblem(string folder, IEnumerable<VaultProfile> others)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return "not a full path";
        if (TryFullPath(folder) is not { } full) return "not a full path";
        if (Path.GetPathRoot(full) is not { Length: > 0 } root || full.Length <= root.TrimEnd(Path.DirectorySeparatorChar).Length
            || Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar).Length < 2) return "too close to the drive's root";
        var keep = new[]
        {
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments
        }.Select(Environment.GetFolderPath).Append(DefaultSyncParent).Where(path => path.Length > 0).Select(TryFullPath).OfType<string>();
        if (keep.Any(path => Holds(full, path))) return "holds a folder of Windows or of the user";
        foreach (var other in others.Select(vault => vault.SyncFolder).Where(path => path.Length > 0).Select(TryFullPath).OfType<string>())
            if (Holds(full, other) || Holds(other, full)) return "another vault's folder is there";
        return null;
    }

    /// <summary>
    /// Removes what a vault's folder on this PC holds of the vault (the vault was taken off this PC, or deleted), by
    /// <see cref="LocalCleanup.Remove"/>: the files of <paramref name="verified"/> (the vault's own, each found in sync
    /// with it: <see cref="CloudFilesProvider.InSyncFiles"/>) that are still exactly what was verified, one by one, then
    /// the folders left empty, deepest first. What is not on the list stays, with its folders: a file made or changed
    /// here, one put there a moment ago, a link (never followed nor removed), a folder kept on this PC only on purpose
    /// (<paramref name="localOnly"/>). Only ever called once the folder's sync root is unregistered and its bridge has
    /// stopped (a deletion a connected provider saw would delete the file from the vault too), and refused for a folder
    /// <see cref="VaultFolderDeletionProblem"/> names. True when the folder is gone.
    /// </summary>
    internal static bool DeleteVaultFolder(string folder, IEnumerable<VaultProfile> others, IReadOnlyCollection<LocalCleanup.Verified> verified, IReadOnlyCollection<string> localOnly)
    {
        if (VaultFolderDeletionProblem(folder, others) is { } problem)
        {
            Console.Error.WriteLine($"A vault's folder was not deleted: {problem}.");
            return false;
        }
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        if (!Directory.Exists(full)) return true;
        // (the folder itself a link: nothing of it is the vault's here, and what it leads to is never touched)
        if (new DirectoryInfo(full).LinkTarget is not null)
        {
            Console.Error.WriteLine("A vault's folder was not deleted: it is a link.");
            return false;
        }
        var inside = verified.Where(file => file.Path.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToList();
        var outcome = LocalCleanup.Remove(inside, FoldersToTidy(full, localOnly));
        if (Directory.Exists(full))
        {
            Console.Error.WriteLine($"A vault's folder on this PC was kept: {outcome.Files} file(s) of the vault removed, {outcome.Kept.Count} file(s) changed since and what was not the vault's stay.");
            return false;
        }
        Console.WriteLine($"Deleted a vault's folder from this PC ({outcome.Files} file(s), {outcome.Folders} folder(s)).");
        return true;
    }

    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000, Pinned = (FileAttributes)0x00080000;

    /// <summary>
    /// What a vault's Explorer folder held of the vault when the vault was renamed: its files that were in sync with the
    /// vault then (<see cref="CloudFilesProvider.InSyncFiles"/>: placeholders in sync, and files kept here that were in
    /// sync at the last lock), each as it was; what was marked "常にこのデバイス上に保持する" (to mark again in the new
    /// folder); and the folders kept on this PC only on purpose (never tidied).
    /// </summary>
    internal sealed record RenamedFolderSnapshot(IReadOnlyList<LocalCleanup.Verified> Files, IReadOnlyList<string> Pinned, IReadOnlyCollection<string> LocalOnly);

    /// <summary>
    /// The files of <paramref name="folder"/> that are the vault's (in sync with it: a plain file made here, a file not
    /// sent yet, one changed since its last upload is not, nor anything in <paramref name="localOnly"/>), read from
    /// their attributes only (nothing is downloaded, and a cloud folder Windows has not opened yet is not opened); links
    /// are not followed. <paramref name="isVaults"/> is for the tests (placeholders cannot be made without a registered
    /// sync root).
    /// </summary>
    internal static RenamedFolderSnapshot SnapshotRenamedFolder(string folder, IReadOnlyCollection<string> localOnly, Func<FileInfo, bool>? isVaults = null, string vaultId = "", CancellationToken stop = default)
    {
        var pinned = new List<string>();
        if (stop.IsCancellationRequested) return new RenamedFolderSnapshot([], pinned, localOnly);
        void Walk(DirectoryInfo directory)
        {
            if (stop.IsCancellationRequested) return;
            FileSystemInfo[] entries;
            // (each folder on its own, Wave 3: one that cannot be listed now is passed over, the others are still looked at)
            try { entries = PlaceholderCompatibility.ListHere(directory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return; }
            foreach (var entry in entries)
            {
                if (stop.IsCancellationRequested) return;
                if (entry.LinkTarget is not null) continue;
                var relative = Path.GetRelativePath(folder, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if ((entry.Attributes & Pinned) != 0) pinned.Add(relative);
                if (entry is DirectoryInfo inner) Walk(inner);
            }
        }
        try { if (Directory.Exists(folder)) Walk(new DirectoryInfo(folder)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Console.Error.WriteLine($"Could not look into a former Explorer folder: {AppLog.Describe(error)}");
        }
        if (stop.IsCancellationRequested) return new RenamedFolderSnapshot([], pinned, localOnly);
        return new RenamedFolderSnapshot(CloudFilesProvider.InSyncFiles(folder, localOnly, isVaults, vaultId, stop), pinned, localOnly);
    }

    /// <summary>
    /// Removes the Explorer folder a vault used before it was renamed, once Windows no longer shows it (its sync root is
    /// unregistered), by <see cref="LocalCleanup.Remove"/>: the files that were the vault's at the rename
    /// (<paramref name="snapshot"/>, still exactly as they were) and the cloud-only placeholders (no data here) go, one by
    /// one — the decrypted copies of files opened or kept on this PC among them: they are in the vault, and the new folder
    /// shows them — then the folders left empty. Anything else (a file put there since, or changed, one that was not sent
    /// yet, a link, a folder kept on this PC only on purpose) stays with its folders. Before, a folder with a single file
    /// kept on this PC stayed whole, its decrypted files no longer CryptDrive's. True when the folder is gone.
    /// </summary>
    internal static bool RemoveRenamedLeftover(string folder, RenamedFolderSnapshot snapshot, CancellationToken stop = default) =>
        RemoveRenamedLeftover(folder, snapshot, out _, stop);

    internal static bool RemoveRenamedLeftover(string folder, RenamedFolderSnapshot snapshot, out bool retryableFailure, CancellationToken stop = default)
    {
        retryableFailure = false;
        if (!Directory.Exists(folder)) return true;
        if (stop.IsCancellationRequested)
        {
            retryableFailure = true;
            return false;
        }
        var verified = snapshot.Files.Concat(CloudOnlyFiles(folder, snapshot.LocalOnly, stop)).DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToList();
        if (stop.IsCancellationRequested)
        {
            retryableFailure = true;
            return false;
        }
        var folders = FoldersToTidy(folder, snapshot.LocalOnly, stop);
        if (stop.IsCancellationRequested)
        {
            retryableFailure = true;
            return false;
        }
        var outcome = LocalCleanup.Remove(verified, folders, stop);
        retryableFailure = outcome.RetryableFailure || stop.IsCancellationRequested;
        if (Directory.Exists(folder))
            Console.WriteLine($"Kept a former Explorer folder: {outcome.Files} file(s) of the vault removed; {outcome.Kept.Count} changed since, and what was not the vault's at the rename, stay.");
        else
            Console.WriteLine("Removed a former Explorer folder (its files are in the vault).");
        return !Directory.Exists(folder);
    }
}
