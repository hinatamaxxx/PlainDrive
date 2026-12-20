using System.Windows;
using CryptDrive.Vault;

namespace CryptDrive.Upload;

/// <summary>
/// What is checked before files and folders of this PC are uploaded straight into a vault from CryptDrive's explorer
/// (dropped, pasted, or added with "ファイルを追加").
/// </summary>
internal static class UploadChecks
{
    /// <summary>Why the sources cannot be sent (the title and the text of a message), or null when they can.</summary>
    public static (string Title, string Message)? SourceProblem(IReadOnlyList<string> sources, IReadOnlyList<VaultProfile> profiles) =>
        SourceProblem(sources, profiles, out _);

    /// <summary>
    /// Why the sources cannot be sent, or null when they can; and whether each is proven outside every vault's Windows
    /// Explorer folder (<paramref name="provenOutside"/>: only then may a cut delete them once sent). A path is first
    /// compared as it is spelled; then by what it is (B6, Sol #4): the identity (volume and file id, read on a handle that
    /// follows no link) of the source and each folder above it against each vault's folder. A spelling Windows reads as
    /// the same folder ("\\?\C:\…", a subst drive, "\\localhost\C$\…", an 8.3 name) is inside when one of them is that
    /// folder (refused, as a plain path there is); outside when every identity was read and none is; and unknown when one
    /// could not be read: sent, but never deleted (three values, never one taken for another: AGENTS 4.0).
    /// </summary>
    public static (string Title, string Message)? SourceProblem(IReadOnlyList<string> sources, IReadOnlyList<VaultProfile> profiles, out bool provenOutside)
    {
        provenOutside = false;
        if (sources.Count == 0) return (Loc.T("送るものがありません"), Loc.T("送るファイルやフォルダーを選んでください。"));
        var vaultRoots = new List<(VaultProfile Profile, string RootPath, string? FinalPath)>();
        foreach (var profile in profiles)
        {
            if (profile.ExplorerSync && profile.SyncFolder.Length > 0)
            {
                vaultRoots.Add((profile, profile.SyncFolder,
                    Directory.Exists(profile.SyncFolder) ? CryptDrive.Windows.FileHandles.FinalPathOf(profile.SyncFolder, directory: true) : null));
            }
            if (CryptDrive.Windows.DokanUsbDriveProvider.MountedLetterFor(profile.Id) is { } usbLetter)
            {
                var usbRoot = $"{char.ToUpperInvariant(usbLetter)}:\\";
                vaultRoots.Add((profile, usbRoot,
                    Directory.Exists(usbRoot) ? CryptDrive.Windows.FileHandles.FinalPathOf(usbRoot, directory: true) : null));
            }
        }
        var finalSources = new string?[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var given = sources[i];
            if (!File.Exists(given) && !Directory.Exists(given)) return (Loc.T("見つかりません"), given);
            // (compared as a full path without a trailing backslash: "C:\" as a folder picker or a drop gives it, is "C:")
            var source = Path.GetFullPath(given).TrimEnd('\\');
            var isDirectory = Directory.Exists(given);
            if (IsDriveRoot(given))
                return (Loc.T("ドライブ全体は送れません"), Loc.T("ドライブ全体ではなく、中のファイルやフォルダーを選んでください。"));
            if (vaultRoots.FirstOrDefault(entry => Inside(source, entry.RootPath)) is { Profile: not null } inside)
                return InsideVault(source, inside.Profile);
            // A folder that holds a vault's Explorer folder (the user's profile, say) would send the vault into itself
            // again: every file of it downloaded and uploaded once more.
            if (isDirectory && vaultRoots.FirstOrDefault(entry => Inside(entry.RootPath, source)) is { Profile: not null } held)
                return HoldsVault(source, held.Profile, held.RootPath);
            // Resolve junctions, symbolic links, and subst drives to their canonical target path (P1-4).
            var finalSource = CryptDrive.Windows.FileHandles.FinalPathOf(given, isDirectory);
            finalSources[i] = finalSource;
            if (finalSource is not null)
            {
                if (IsDriveRoot(finalSource))
                    return (Loc.T("ドライブ全体は送れません"), Loc.T("ドライブ全体ではなく、中のファイルやフォルダーを選んでください。"));
                if (vaultRoots.FirstOrDefault(entry =>
                        Inside(finalSource, entry.RootPath)
                        || (entry.FinalPath is not null && Inside(finalSource, entry.FinalPath))) is { Profile: not null } insideTarget)
                    return InsideVault(source, insideTarget.Profile);
                if (isDirectory && vaultRoots.FirstOrDefault(entry =>
                        Inside(entry.RootPath, finalSource)
                        || (entry.FinalPath is not null && Inside(entry.FinalPath, finalSource))) is { Profile: not null } heldTarget)
                    return HoldsVault(source, heldTarget.Profile, heldTarget.RootPath);
            }
        }
        // By what they are: each vault's folder that is there, read once (following links so junctions cannot bypass).
        var proven = true;
        var folders = new List<(VaultProfile Vault, string RootPath, CryptDrive.Windows.FileIdentity Identity, HashSet<CryptDrive.Windows.FileIdentity> Above)>();
        foreach (var (profile, rootPath, finalProfilePath) in vaultRoots)
        {
            // (a folder that is not there holds nothing)
            if (!Directory.Exists(rootPath)) continue;
            if (Identity(rootPath, directory: true) is not { } identity) { proven = false; continue; }
            var above = AncestorIdentities(rootPath);
            if (finalProfilePath is not null && !string.Equals(finalProfilePath, Path.GetFullPath(rootPath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                above.UnionWith(AncestorIdentities(finalProfilePath));
            folders.Add((profile, rootPath, identity, above));
        }
        if (folders.Count == 0)
        {
            provenOutside = proven;
            return null;
        }
        var known = new Dictionary<string, CryptDrive.Windows.FileIdentity?>(StringComparer.OrdinalIgnoreCase);
        CryptDrive.Windows.FileIdentity? Of(string path)
        {
            if (!known.TryGetValue(path, out var identity)) known[path] = identity = Identity(path, directory: true);
            return identity;
        }
        for (var i = 0; i < sources.Count; i++)
        {
            var given = sources[i];
            var source = Path.GetFullPath(given).TrimEnd('\\');
            var isDirectory = Directory.Exists(given);
            // (a folder itself, then each folder above the source up to the drive; a file is no vault's folder)
            if (CheckIdentityAncestors(source, isDirectory, source) is { } problem) return problem;
            var finalSource = finalSources[i];
            if (finalSource is null)
            {
                if (IdentityForTesting.Value is null) proven = false;
            }
            else if (!string.Equals(finalSource, source, StringComparison.OrdinalIgnoreCase))
            {
                if (CheckIdentityAncestors(finalSource, isDirectory, source) is { } targetProblem) return targetProblem;
            }
        }
        provenOutside = proven;
        return null;

        (string Title, string Message)? CheckIdentityAncestors(string start, bool isDirectory, string displaySource)
        {
            for (var path = isDirectory ? start : Path.GetDirectoryName(start) ?? ""; path.Length > 0; path = Path.GetDirectoryName(path) ?? "")
            {
                if (Of(path) is not { } identity) { proven = false; continue; }
                if (folders.FirstOrDefault(folder => folder.Identity == identity) is { Vault: not null } found) return InsideVault(displaySource, found.Vault);
                // (a folder sent that is a folder above a vault's: it would hold the vault)
                if (path == start && folders.FirstOrDefault(folder => folder.Above.Contains(identity)) is { Vault: not null } holder)
                    return HoldsVault(displaySource, holder.Vault, holder.RootPath);
            }
            return null;
        }
    }

    private static (string Title, string Message) InsideVault(string source, VaultProfile vault) =>
        (Loc.T("すでにドライブの中にあります"), Loc.F("{0} はドライブ「{1}」の中にあります。ドライブ内で移動するときは、PlainDrive エクスプローラーで切り取って貼り付けるか、ドラッグしてください。", source, vault.Name));

    private static (string Title, string Message) HoldsVault(string source, VaultProfile vault, string rootPath) =>
        (Loc.T("ドライブのフォルダーを含むフォルダーは送れません"), Loc.F("{0} にはドライブ「{1}」のフォルダー（{2}）が含まれています。中身が重複してアップロードされるため送信できません。必要なファイルやフォルダーだけを選んでください。", source, vault.Name, rootPath));

    /// <summary>The identities of the folders above <paramref name="folder"/> (those that could be read).</summary>
    private static HashSet<CryptDrive.Windows.FileIdentity> AncestorIdentities(string folder)
    {
        var above = new HashSet<CryptDrive.Windows.FileIdentity>();
        for (var path = Path.GetDirectoryName(Path.GetFullPath(folder).TrimEnd('\\')); !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
            if (Identity(path, directory: true) is { } identity) above.Add(identity);
        return above;
    }

    /// <summary>For the tests: the identity of a path in place of the one read from this PC (null: read it).</summary>
    internal static readonly AsyncLocal<Func<string, bool, CryptDrive.Windows.FileIdentity?>?> IdentityForTesting = new();

    /// <summary>What a file or folder of this PC resolves to (<see cref="CryptDrive.Windows.FileHandles.TargetIdentityOf"/>); null when it cannot be read.</summary>
    private static CryptDrive.Windows.FileIdentity? Identity(string path, bool directory) =>
        IdentityForTesting.Value is { } replaced ? replaced(path, directory) : CryptDrive.Windows.FileHandles.TargetIdentityOf(path, directory);

    /// <summary>
    /// Why the sources cannot be moved (cut and pasted) into a vault, or null when they can: a folder Windows keeps for the
    /// user (デスクトップ, ドキュメント, ピクチャ, ミュージック, ビデオ, ダウンロード, the user's own folder) or a folder that holds one.
    /// Moved, the folder itself would be taken away once it is sent (a cut takes the folders it emptied), and Windows and
    /// the programs that keep their files there (OneDrive's backup of them, among others) would lose it. Copying them stays
    /// allowed, and so does moving the files inside them.
    /// </summary>
    public static (string Title, string Message)? MoveProblem(IReadOnlyList<string> sources)
    {
        var special = SpecialFolders()
            .SelectMany(folder => Directory.Exists(folder) && CryptDrive.Windows.FileHandles.FinalPathOf(folder, directory: true) is { } resolved && !resolved.Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                ? new[] { folder, resolved }
                : new[] { folder })
            .ToArray();
        foreach (var given in sources)
        {
            if (!Directory.Exists(given)) continue;
            string source;
            try { source = Path.GetFullPath(given).TrimEnd('\\'); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            var finalSource = CryptDrive.Windows.FileHandles.FinalPathOf(given, directory: true);
            // (the special folder itself, a folder above it, or a junction/subst targeting one: C:\Users\name, C:\Users)
            if (special.Any(folder => Inside(folder, source) || (finalSource is not null && Inside(folder, finalSource))))
                return (Loc.T("Windows の特別なフォルダーは移動できません"),
                    Loc.F("「{0}」は Windows の特別なフォルダー（デスクトップ、ドキュメント、ダウンロードなど）か、それを含むフォルダーなので移動できません。中のファイルを選ぶか、コピーしてください。", source));
        }
        return null;
    }

    /// <summary>For the tests: the special folders in place of this PC's (null: this PC's).</summary>
    internal static readonly AsyncLocal<IReadOnlyList<string>?> SpecialFoldersForTesting = new();

    /// <summary>
    /// The folders Windows keeps for the user, where they are now (moved elsewhere or into OneDrive, wherever that is):
    /// the desktop, documents, pictures, music, videos, downloads, and the user's own folder.
    /// </summary>
    internal static IReadOnlyList<string> SpecialFolders()
    {
        if (SpecialFoldersForTesting.Value is { } replaced) return replaced;
        var folders = new List<string>();
        foreach (var folder in new[] { Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
                     Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.UserProfile })
        {
            var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
            if (path.Length > 0) folders.Add(path);
        }
        if (KnownFolderPath(DownloadsFolderId) is { Length: > 0 } downloads) folders.Add(downloads);
        return folders;
    }

    /// <summary>FOLDERID_Downloads (no <see cref="Environment.SpecialFolder"/> names it).</summary>
    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);

    private static string? KnownFolderPath(Guid folderId)
    {
        if (SHGetKnownFolderPath(folderId, 0x00004000 /* KF_FLAG_DONT_VERIFY */, IntPtr.Zero, out var pointer) != 0) return null;
        try { return System.Runtime.InteropServices.Marshal.PtrToStringUni(pointer); }
        finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(pointer); }
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or inside it (both compared as full paths without a trailing backslash).</summary>
    public static bool Inside(string path, string folder)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\');
            var root = Path.GetFullPath(folder).TrimEnd('\\');
            return full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>Whether the path is a whole drive ("C:\", "C:", "\\server\share\"): never sent, nor mirrored, as one folder.</summary>
    public static bool IsDriveRoot(string path)
    {
        // ("C:" alone is the current folder of drive C to Windows' path functions: taken as the drive it names)
        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0])) return true;
        try
        {
            var full = Path.GetFullPath(path);
            return Path.GetPathRoot(full) is { Length: > 0 } root && root.TrimEnd('\\').Equals(full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>
    /// The destination as the vault knows it: '/' separated, no empty parts, each a usable name (otherwise an
    /// <see cref="ArgumentException"/> says which is not); "" is the vault's root.
    /// </summary>
    public static string NormalizeDestination(string destination)
    {
        var parts = destination.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts) VaultFileNames.Validate(part);
        return string.Join('/', parts);
    }

    public static string Combine(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;

    /// <summary>The name shown for the destination in the message about same-named items: the folder's, or the vault's for its root.</summary>
    public static string DestinationName(VaultProfile vault, string destination) =>
        destination.Length == 0 ? vault.Name : destination[(destination.LastIndexOf('/') + 1)..];

    /// <summary>
    /// A destination pinned in the vault's Explorer folder ("このデバイス上に常に保持する") downloads what arrives there: the user
    /// is told and asked whether to go on. True when the upload may go on.
    /// </summary>
    public static bool ConfirmPinnedDestination(Window? owner, VaultProfile vault, string destination) =>
        !IsKeptOnThisDevice(vault, destination) ||
        Dialogs.Confirm(owner, Loc.T("このフォルダーは「常に保持」です"), Loc.T("アップロード先はエクスプローラーで「このデバイス上に常に保持する」になっているため、アップロード後にこのPCにもダウンロードされます。続けますか？"), Loc.T("続ける"), cancelText: Dialogs.Stop);

    /// <summary>Whether the folder (or one above it) is pinned in the vault's Explorer folder: what arrives there is downloaded too.</summary>
    public static bool IsKeptOnThisDevice(VaultProfile vault, string destination)
    {
        if (!vault.ExplorerSync || vault.SyncFolder.Length == 0 || !Directory.Exists(vault.SyncFolder)) return false;
        var root = Path.GetFullPath(vault.SyncFolder).TrimEnd('\\');
        for (var path = Path.Combine(root, destination.Replace('/', '\\')); path.Length >= root.Length; path = Path.GetDirectoryName(path) ?? "")
        {
            try { if (Directory.Exists(path) && ((int)File.GetAttributes(path) & 0x80000) != 0) return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
        }
        return false;
    }
}
