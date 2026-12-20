using System.Security.Cryptography;
using CryptDrive.Windows;
using Microsoft.Win32.SafeHandles;

namespace CryptDrive.Upload;

/// <summary>
/// The one way CryptDrive removes local files and folders because their content is confirmed in a vault:
/// cut-and-pasted upload sources, a vault's Explorer folder after rename/unlink/delete, and empty folders left behind.
/// <para>
/// Contract E: removals never delete a file by path alone. Each <see cref="Verified"/> receipt binds the exact
/// immediate parent <see cref="FileIdentity"/>, file <see cref="FileIdentity"/>, length, content SHA-256 (or
/// cloud-only placeholder state), and optional O(1) <see cref="LocalFileStamp"/>. <see cref="RemoveVerified"/> opens
/// only the immediate parent directory without following links (<c>FILE_FLAG_OPEN_REPARSE_POINT</c>), verifies its id,
/// opens the target file sharing reading alone, checks identity + USN stamp (or 1-pass SHA-256 fallback) on that very
/// handle, clears ReadOnly on the handle, and marks that handle for deletion (<see cref="FileHandles.MarkForDeletion"/>).
/// </para>
/// </summary>
internal static class LocalCleanup
{
    private const uint RecallOnDataAccess = 0x00400000, Offline = 0x1000, Pinned = 0x00080000;

    /// <summary>A verified receipt binding a local file to its confirmed vault content (contract E).</summary>
    public sealed record Verified
    {
        public string Path { get; }
        public FileIdentity Parent { get; }
        public FileIdentity File { get; }
        public long Length { get; }
        public byte[]? Sha256 { get; }
        public LocalFileStamp? Stamp { get; }
        public bool CloudOnly { get; }

        /// <summary>Whether <see cref="InSyncPlaceholderKnown"/> reused the known baseline SHA-256 without reading the file.</summary>
        public bool KnownUsed { get; private init; }

        /// <summary>Whether a cloud-only receipt requires <c>!Pinned</c> when removed (true for <see cref="InSync"/>, false for <see cref="InSyncPlaceholder"/>).</summary>
        private bool RequireUnpinned { get; init; }

        private Verified(string path, FileIdentity parent, FileIdentity file, long length, byte[]? sha256, LocalFileStamp? stamp, bool cloudOnly) =>
            (Path, Parent, File, Length, Sha256, Stamp, CloudOnly) = (path, parent, file, length, sha256, stamp, cloudOnly);

        /// <summary>
        /// Receipt of a file cut and sent (contract E), built from the handle the bytes were read through
        /// (<paramref name="opened"/>) and the exact SHA-256/length sent. Callers must check that the vault confirmed
        /// landing before creating the receipt.
        /// </summary>
        public static Verified FromSend(Explorer.OpenedSource opened, byte[] sentSha256, long sentLength) =>
            new(System.IO.Path.GetFullPath(opened.Path), opened.Parent, opened.File, sentLength, sentSha256.ToArray(), opened.Stamp, cloudOnly: false);

        /// <summary>
        /// Receipt of a local file confirmed in sync (a cloud-only placeholder without local data, or a local file whose
        /// bytes match <paramref name="expectedSha256"/> when supplied).
        /// </summary>
        public static Verified? InSync(string path, byte[]? expectedSha256 = null) =>
            Read(path, expectedSha256, requireInSync: false, known: null, cancel: default);

        /// <summary>
        /// Receipt of a Cloud Files placeholder verified IN_SYNC on the very handle its identity and bytes are read through.
        /// </summary>
        public static Verified? InSyncPlaceholder(string path, byte[]? expectedSha256 = null) =>
            Read(path, expectedSha256, requireInSync: true, known: null, cancel: default);

        /// <summary>
        /// As <see cref="InSyncPlaceholder"/>, reusing a known baseline SHA-256 when <paramref name="known"/> matches
        /// the open handle's <see cref="FileIdentity"/> and length (zero disk read on hit; cancellable fallback otherwise).
        /// </summary>
        public static Verified? InSyncPlaceholderKnown(string path, Func<FileIdentity, long, byte[]?> known, CancellationToken cancel) =>
            Read(path, expectedSha256: null, requireInSync: true, known: known, cancel: cancel);

        private static Verified? Read(string path, byte[]? expectedSha256, bool requireInSync, Func<FileIdentity, long, byte[]?>? known, CancellationToken cancel)
        {
            try
            {
                var full = System.IO.Path.GetFullPath(path);
                var folder = System.IO.Path.GetDirectoryName(full);
                if (folder is null || FileHandles.IdentityOf(folder, directory: true) is not { } parent) return null;
                using var handle = FileHandles.Open(full, FileHandles.GenericRead, FileShare.Read);
                var (attributes, tag) = FileHandles.AttributeTag(handle);
                if ((attributes & FileHandles.AttributeDirectory) != 0 || FileHandles.IsForeignReparse(tag)) return null;
                if (requireInSync && !(FileHandles.IsCloudTag(tag) && FileHandles.IsInSyncState(attributes, tag))) return null;
                if (FileHandles.TryIdentity(handle) is not { } identity) return null;
                var stamp = FileHandles.CaptureStamp(handle);
                var length = stamp.Length;
                if ((attributes & (RecallOnDataAccess | Offline)) != 0)
                {
                    if (!FileHandles.IsCloudTag(tag) || expectedSha256 is not null) return null;
                    if (!requireInSync && (attributes & Pinned) != 0) return null;
                    return new Verified(full, parent, identity, length, null, stamp, cloudOnly: true) { RequireUnpinned = !requireInSync };
                }
                if (known?.Invoke(identity, length) is { } same && expectedSha256 is null)
                    return new Verified(full, parent, identity, length, same.ToArray(), stamp, cloudOnly: false) { KnownUsed = true };
                var hash = FileHandles.Sha256(handle, length, cancel);
                if (expectedSha256 is not null && !CryptographicOperations.FixedTimeEquals(hash, expectedSha256)) return null;
                return new Verified(full, parent, identity, length, hash, stamp, cloudOnly: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        /// <summary>
        /// Verifies on <paramref name="handle"/> that the file is still this receipt's exact file:
        /// not a directory or foreign reparse point, identical <see cref="FileIdentity"/> and <see cref="Length"/>,
        /// and either still cloud-only or matching content (O(1) NTFS USN fast path when available, 1-pass SHA-256 fallback).
        /// </summary>
        internal bool Matches(SafeFileHandle handle)
        {
            var (attributes, tag) = FileHandles.AttributeTag(handle);
            if ((attributes & FileHandles.AttributeDirectory) != 0 || FileHandles.IsForeignReparse(tag)) return false;
            if (FileHandles.TryIdentity(handle) != File) return false;
            var now = FileHandles.CaptureStamp(handle);
            if (now.Length != Length) return false;
            if (CloudOnly)
                return FileHandles.IsCloudTag(tag) && (attributes & (RecallOnDataAccess | Offline)) != 0 && (!RequireUnpinned || (attributes & Pinned) == 0);
            if ((attributes & (RecallOnDataAccess | Offline)) != 0 || Sha256 is null) return false;
            if (Stamp is { } before && now.MatchesUnchanged(before)) return true;
            return CryptographicOperations.FixedTimeEquals(FileHandles.Sha256(handle, now.Length), Sha256);
        }
    }

    /// <summary>What a removal did: the files and folders removed, and what stayed (paths; never logged by name).</summary>
    public sealed record Outcome(int Files, int Folders, IReadOnlyList<string> Kept);

    public static Outcome Remove(IEnumerable<Verified> files, IEnumerable<string> folders) =>
        Remove(files, FolderEvidence(folders));

    public static Outcome Remove(IEnumerable<Verified> files, IReadOnlyList<(string Path, FileIdentity? Identity)> folders)
    {
        var (removed, kept) = (0, new List<string>());
        foreach (var receipt in files)
        {
            switch (RemoveVerified(receipt))
            {
                case CleanupResult.Removed: removed++; break;
                case CleanupResult.Gone: break;
                default: kept.Add(receipt.Path); break;
            }
        }
        return new Outcome(removed, RemoveEmptyFolders(folders), kept);
    }

    public enum CleanupResult { Removed, Gone, Kept }

    /// <summary>
    /// Removes one verified file on its open handle (contract E): opens only the immediate parent directory without
    /// following links, verifies parent identity, opens the file sharing reading alone, verifies file identity and
    /// content (O(1) USN fast path or 1-pass SHA-256 fallback), clears ReadOnly on the handle, and marks it for deletion.
    /// </summary>
    public static CleanupResult RemoveVerified(Verified receipt)
    {
        try
        {
            var full = receipt.Path;
            var folder = System.IO.Path.GetDirectoryName(full);
            if (folder is null) return CleanupResult.Kept;
            if (!System.IO.File.Exists(full) && !Directory.Exists(full)) return CleanupResult.Gone;
            using var parent = FileHandles.Open(folder, FileHandles.ReadAttributes, FileShare.Read | FileShare.Write, directory: true);
            if (FileHandles.IsForeignReparse(FileHandles.AttributeTag(parent).ReparseTag) || FileHandles.TryIdentity(parent) != receipt.Parent)
                return CleanupResult.Kept;
            SafeFileHandle file;
            try { file = FileHandles.Open(full, FileHandles.GenericRead | FileHandles.Delete | FileHandles.WriteAttributes, FileShare.Read); }
            catch (FileNotFoundException) { return CleanupResult.Gone; }
            catch (DirectoryNotFoundException) { return CleanupResult.Gone; }
            catch (UnauthorizedAccessException)
            {
                try { file = FileHandles.Open(full, FileHandles.GenericRead | FileHandles.Delete, FileShare.Read); }
                catch (FileNotFoundException) { return CleanupResult.Gone; }
                catch (DirectoryNotFoundException) { return CleanupResult.Gone; }
            }
            using (file)
            {
                if (!receipt.Matches(file)) return CleanupResult.Kept;
                FileHandles.ClearReadOnly(file);
                FileHandles.MarkForDeletion(file);
            }
            return CleanupResult.Removed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            return CleanupResult.Kept;
        }
    }

    /// <summary>Removes empty folders deepest first through verified handles; non-empty folders and links stay.</summary>
    public static int RemoveEmptyFolders(IEnumerable<string> folders) => RemoveEmptyFolders(FolderEvidence(folders));

    /// <summary>The folders with their current identities (null when unreadable: never removed).</summary>
    public static IReadOnlyList<(string Path, FileIdentity? Identity)> FolderEvidence(IEnumerable<string> folders) =>
        folders.Select(System.IO.Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(folder => (folder, FileHandles.IdentityOf(folder, directory: true))).ToList();

    public static IReadOnlyList<(string Path, FileIdentity? Identity)> FolderEvidence(string root) => FolderEvidence(FoldersOf(root));

    private static int RemoveEmptyFolders(IReadOnlyList<(string Path, FileIdentity? Identity)> folders)
    {
        var removed = 0;
        foreach (var (folder, identity) in folders.OrderByDescending(item => item.Path.Length))
        {
            if (identity is null) continue;
            try
            {
                using var handle = FileHandles.Open(folder, FileHandles.GenericRead | FileHandles.Delete, FileShare.Read | FileShare.Write, directory: true);
                if (FileHandles.IsForeignReparse(FileHandles.AttributeTag(handle).ReparseTag) || FileHandles.TryIdentity(handle) != identity) continue;
                FileHandles.MarkForDeletion(handle);
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return removed;
    }

    /// <summary>
    /// Non-recursive folder walk collecting <paramref name="root"/> and non-link subdirectories for
    /// <see cref="RemoveEmptyFolders"/>; handles unreadable/unpopulated cloud folders individually without aborting the walk.
    /// </summary>
    public static List<string> FoldersOf(string root)
    {
        var folders = new List<string>();
        var pending = new Stack<DirectoryInfo>();
        DirectoryInfo top;
        try
        {
            top = new DirectoryInfo(root);
            if (!top.Exists || top.LinkTarget is not null) return folders;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return folders; }
        pending.Push(top);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            folders.Add(directory.FullName);
            try
            {
                foreach (var inner in PlaceholderCompatibility.ListHere(directory).OfType<DirectoryInfo>())
                    if (inner.LinkTarget is null) pending.Push(inner);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return folders;
    }
}
