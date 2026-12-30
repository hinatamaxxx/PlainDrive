using System.Security.Cryptography;
using CryptDrive.Windows;
using Microsoft.Win32.SafeHandles;

namespace CryptDrive.Upload;

/// <summary>
/// The one way PlainDrive removes local files and folders because their content is confirmed in a drive:
/// cut-and-pasted upload sources, a drive's Explorer folder after rename/unlink/delete, and empty folders left behind.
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

    /// <summary>A verified receipt binding a local file to its confirmed drive content (contract E).</summary>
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

        /// <summary>Whether a cloud-only receipt requires <c>IN_SYNC</c> (<see langword="true"/> for <see cref="InSyncPlaceholder"/>) or <c>!Pinned</c> (<see langword="false"/> for <see cref="InSync"/>).</summary>
        internal bool RequireInSync { get; init; }

        private bool RequireUnpinned => !RequireInSync;

        private Verified(string path, FileIdentity parent, FileIdentity file, long length, byte[]? sha256, LocalFileStamp? stamp, bool cloudOnly) =>
            (Path, Parent, File, Length, Sha256, Stamp, CloudOnly) = (path, parent, file, length, sha256, stamp, cloudOnly);

        /// <summary>
        /// Receipt of a file cut and sent (contract E), built from the handle the bytes were read through
        /// (<paramref name="opened"/>) and the exact SHA-256/length sent. Callers must check that the drive confirmed
        /// landing before creating the receipt.
        /// </summary>
        public static Verified FromSend(Explorer.OpenedSource opened, byte[] sentSha256, long sentLength) =>
            new(System.IO.Path.GetFullPath(opened.Path), opened.Parent, opened.File, sentLength, sentSha256.ToArray(), opened.Stamp, cloudOnly: false);

        /// <summary>
        /// Receipt of a local file confirmed in sync (a cloud-only placeholder without local data, or a local file whose
        /// bytes match <paramref name="expectedSha256"/> when supplied).
        /// </summary>
        public static Verified? InSync(string path, byte[]? expectedSha256 = null, CancellationToken stop = default) =>
            Read(path, expectedSha256, requireInSync: false, known: null, cancel: stop);

        /// <summary>
        /// Receipt of a Cloud Files placeholder verified IN_SYNC on the very handle its identity and bytes are read through.
        /// </summary>
        public static Verified? InSyncPlaceholder(string path, byte[]? expectedSha256 = null, CancellationToken stop = default) =>
            Read(path, expectedSha256, requireInSync: true, known: null, cancel: stop);

        /// <summary>
        /// As <see cref="InSyncPlaceholder"/>, reusing a known baseline SHA-256 when <paramref name="known"/> matches
        /// the open handle's <see cref="FileIdentity"/> and length (zero disk read on hit; cancellable fallback otherwise).
        /// </summary>
        public static Verified? InSyncPlaceholderKnown(string path, Func<FileIdentity, long, byte[]?> known, CancellationToken cancel) =>
            Read(path, expectedSha256: null, requireInSync: true, known: known, cancel: cancel);

        private static Verified? Read(string path, byte[]? expectedSha256, bool requireInSync, Func<FileIdentity, long, byte[]?>? known, CancellationToken cancel)
        {
            if (cancel.IsCancellationRequested) return null;
            try
            {
                var full = System.IO.Path.GetFullPath(path);
                var folder = System.IO.Path.GetDirectoryName(full);
                if (folder is null || FileHandles.IdentityOf(folder, directory: true) is not { } parent) return null;
                using (var probe = FileHandles.Open(full, FileHandles.ReadAttributes, FileShare.Read))
                {
                    var (probeAttributes, probeTag) = FileHandles.AttributeTag(probe);
                    if ((probeAttributes & FileHandles.AttributeDirectory) != 0 || FileHandles.IsForeignReparse(probeTag)) return null;
                    if ((probeAttributes & (RecallOnDataAccess | Offline)) != 0)
                    {
                        if (!FileHandles.IsCloudTag(probeTag) || expectedSha256 is not null) return null;
                        if (!FileHandles.IsInSyncOrZeroLocalData(probe, probeAttributes, probeTag)) return null;
                        if (!requireInSync && (probeAttributes & Pinned) != 0) return null;
                        if (FileHandles.TryIdentity(probe) is not { } cloudIdentity) return null;
                        var cloudStamp = FileHandles.CaptureStamp(probe);
                        return new Verified(full, parent, cloudIdentity, cloudStamp.Length, null, cloudStamp, cloudOnly: true) { RequireInSync = requireInSync };
                    }
                }
                if (cancel.IsCancellationRequested) return null;
                using var handle = FileHandles.Open(full, FileHandles.GenericRead, FileShare.Read);
                var (attributes, tag) = FileHandles.AttributeTag(handle);
                if ((attributes & FileHandles.AttributeDirectory) != 0 || FileHandles.IsForeignReparse(tag)) return null;
                if ((attributes & (RecallOnDataAccess | Offline)) != 0) return null;
                if (requireInSync && !(FileHandles.IsCloudTag(tag) && FileHandles.IsInSyncState(attributes, tag))) return null;
                if (FileHandles.TryIdentity(handle) is not { } identity) return null;
                var stamp = FileHandles.CaptureStamp(handle);
                var length = stamp.Length;
                if (known?.Invoke(identity, length) is { } same && expectedSha256 is null)
                    return new Verified(full, parent, identity, length, same.ToArray(), stamp, cloudOnly: false) { KnownUsed = true };
                var hash = FileHandles.Sha256(handle, length, cancel);
                if (cancel.IsCancellationRequested) return null;
                if (expectedSha256 is not null && !CryptographicOperations.FixedTimeEquals(hash, expectedSha256)) return null;
                return new Verified(full, parent, identity, length, hash, stamp, cloudOnly: false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return null;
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
        internal bool Matches(SafeFileHandle handle, CancellationToken stop = default)
        {
            if (stop.IsCancellationRequested) return false;
            var (attributes, tag) = FileHandles.AttributeTag(handle);
            if ((attributes & FileHandles.AttributeDirectory) != 0 || FileHandles.IsForeignReparse(tag)) return false;
            if (FileHandles.TryIdentity(handle) != File) return false;
            var now = FileHandles.CaptureStamp(handle);
            if (now.Length != Length) return false;
            if (CloudOnly)
                return !stop.IsCancellationRequested
                    && FileHandles.IsCloudTag(tag)
                    && (attributes & (RecallOnDataAccess | Offline)) != 0
                    && FileHandles.IsInSyncOrZeroLocalData(handle, attributes, tag)
                    && (!RequireUnpinned || (attributes & Pinned) == 0);
            if ((attributes & (RecallOnDataAccess | Offline)) != 0 || Sha256 is null) return false;
            if (Stamp is { } before && now.MatchesUnchanged(before)) return !stop.IsCancellationRequested;
            return CryptographicOperations.FixedTimeEquals(FileHandles.Sha256(handle, now.Length, stop), Sha256) && !stop.IsCancellationRequested;
        }
    }

    /// <summary>What a removal did: the files and folders removed, what stayed (paths; never logged by name), and whether any transient I/O or cancellation failure warrants retry.</summary>
    public sealed record Outcome(int Files, int Folders, IReadOnlyList<string> Kept, bool RetryableFailure = false);

    public static Outcome Remove(IEnumerable<Verified> files, IEnumerable<string> folders, CancellationToken stop = default) =>
        stop.IsCancellationRequested ? new Outcome(0, 0, [], RetryableFailure: true) : Remove(files, FolderEvidence(folders, stop), stop);

    public static Outcome Remove(IEnumerable<Verified> files, IReadOnlyList<(string Path, FileIdentity? Identity)> folders, CancellationToken stop = default)
    {
        var (removed, kept) = (0, new List<string>());
        var anyRetryable = stop.IsCancellationRequested;
        foreach (var receipt in files)
        {
            if (stop.IsCancellationRequested)
            {
                anyRetryable = true;
                break;
            }
            CleanupResult result;
            bool fileRetryable;
            try { result = RemoveVerified(receipt, out fileRetryable, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                anyRetryable = true;
                break;
            }
            anyRetryable |= fileRetryable;
            if (stop.IsCancellationRequested && result == CleanupResult.Kept)
            {
                anyRetryable = true;
                break;
            }
            switch (result)
            {
                case CleanupResult.Removed: removed++; break;
                case CleanupResult.Gone: break;
                default: kept.Add(receipt.Path); break;
            }
        }
        var folderRetryable = false;
        var empty = !stop.IsCancellationRequested ? RemoveEmptyFolders(folders, out folderRetryable, stop) : 0;
        return new Outcome(removed, empty, kept, anyRetryable || folderRetryable || stop.IsCancellationRequested);
    }

    public enum CleanupResult { Removed, Gone, Kept }

    /// <summary>
    /// Removes one verified file on its open handle (contract E): opens only the immediate parent directory without
    /// following links, verifies parent identity, opens the file sharing reading alone, verifies file identity and
    /// content (O(1) USN fast path or 1-pass SHA-256 fallback), clears ReadOnly on the handle, and marks it for deletion.
    /// </summary>
    public static CleanupResult RemoveVerified(Verified receipt, CancellationToken stop = default) =>
        RemoveVerified(receipt, out _, stop);

    /// <summary>
    /// As <see cref="RemoveVerified(Verified, CancellationToken)"/>, additionally reporting via <paramref name="retryableFailure"/>
    /// whether a transient sharing/access/I/O error or cooperative cancellation prevented removal (as opposed to an intentional keep
    /// because the file was modified/replaced by the user).
    /// </summary>
    public static CleanupResult RemoveVerified(Verified receipt, out bool retryableFailure, CancellationToken stop = default)
    {
        retryableFailure = false;
        if (stop.IsCancellationRequested)
        {
            retryableFailure = true;
            return CleanupResult.Kept;
        }
        var full = receipt.Path;
        try
        {
            var folder = System.IO.Path.GetDirectoryName(full);
            if (folder is null) return CleanupResult.Kept;
            if (!System.IO.File.Exists(full) && !Directory.Exists(full)) return CleanupResult.Gone;
            using var parent = FileHandles.Open(folder, FileHandles.ReadAttributes, FileShare.Read | FileShare.Write, directory: true);
            if (FileHandles.IsForeignReparse(FileHandles.AttributeTag(parent).ReparseTag) || FileHandles.TryIdentity(parent) != receipt.Parent)
                return CleanupResult.Kept;
            var readAccess = receipt.CloudOnly ? FileHandles.ReadAttributes : FileHandles.GenericRead;
            SafeFileHandle file;
            try { file = FileHandles.Open(full, readAccess | FileHandles.Delete | FileHandles.WriteAttributes, FileShare.Read); }
            catch (FileNotFoundException) { return CleanupResult.Gone; }
            catch (DirectoryNotFoundException) { return CleanupResult.Gone; }
            catch (UnauthorizedAccessException)
            {
                try { file = FileHandles.Open(full, readAccess | FileHandles.Delete, FileShare.Read); }
                catch (FileNotFoundException) { return CleanupResult.Gone; }
                catch (DirectoryNotFoundException) { return CleanupResult.Gone; }
            }
            using (file)
            {
                if (!receipt.Matches(file, stop))
                {
                    if (stop.IsCancellationRequested) retryableFailure = true;
                    return CleanupResult.Kept;
                }
                if (stop.IsCancellationRequested)
                {
                    retryableFailure = true;
                    return CleanupResult.Kept;
                }
                FileHandles.ClearReadOnly(file);
                FileHandles.MarkForDeletion(file);
            }
            return CleanupResult.Removed;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            retryableFailure = true;
            return CleanupResult.Kept;
        }
        catch (FileNotFoundException)
        {
            return CleanupResult.Gone;
        }
        catch (DirectoryNotFoundException)
        {
            return CleanupResult.Gone;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!System.IO.File.Exists(full) && !Directory.Exists(full))
                return CleanupResult.Gone;
            retryableFailure = true;
            return CleanupResult.Kept;
        }
        catch (Exception error) when (error is System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            return CleanupResult.Kept;
        }
    }

    /// <summary>Removes empty folders deepest first through verified handles; non-empty folders and links stay.</summary>
    public static int RemoveEmptyFolders(IEnumerable<string> folders) => RemoveEmptyFolders(FolderEvidence(folders), out _);

    internal static int RemoveEmptyFolders(IReadOnlyList<string> folders, CancellationToken stop = default) =>
        RemoveEmptyFolders(folders, out _, stop);

    internal static int RemoveEmptyFolders(IReadOnlyList<string> folders, out bool retryableFailure, CancellationToken stop = default)
    {
        if (stop.IsCancellationRequested)
        {
            retryableFailure = true;
            return 0;
        }
        return RemoveEmptyFolders(FolderEvidence(folders, stop), out retryableFailure, stop);
    }

    /// <summary>The folders with their current identities (null when unreadable: never removed).</summary>
    public static IReadOnlyList<(string Path, FileIdentity? Identity)> FolderEvidence(IEnumerable<string> folders, CancellationToken stop = default)
    {
        var result = new List<(string Path, FileIdentity? Identity)>();
        foreach (var folder in folders.Select(System.IO.Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (stop.IsCancellationRequested) break;
            result.Add((folder, FileHandles.IdentityOf(folder, directory: true)));
        }
        return result;
    }

    public static IReadOnlyList<(string Path, FileIdentity? Identity)> FolderEvidence(string root) => FolderEvidence(FoldersOf(root));

    private const int ErrorDirNotEmpty = 145;

    private static int RemoveEmptyFolders(IReadOnlyList<(string Path, FileIdentity? Identity)> folders, out bool retryableFailure, CancellationToken stop = default)
    {
        retryableFailure = stop.IsCancellationRequested;
        var removed = 0;
        foreach (var (folder, identity) in folders.OrderByDescending(item => item.Path.Length))
        {
            if (stop.IsCancellationRequested)
            {
                retryableFailure = true;
                break;
            }
            if (identity is null)
            {
                if (IsTransientMissingIdentity(folder))
                    retryableFailure = true;
                continue;
            }
            try
            {
                var marked = false;
                using (var handle = FileHandles.Open(folder, FileHandles.GenericRead | FileHandles.Delete, FileShare.Read | FileShare.Write, directory: true))
                {
                    if (stop.IsCancellationRequested)
                    {
                        retryableFailure = true;
                        break;
                    }
                    if (FileHandles.IsForeignReparse(FileHandles.AttributeTag(handle).ReparseTag) || FileHandles.TryIdentity(handle) != identity) continue;
                    FileHandles.MarkForDeletion(handle);
                    marked = true;
                }
                if (marked)
                {
                    if (Directory.Exists(folder))
                        retryableFailure = true;
                    else
                        removed++;
                }
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (IsRetryableEmptyFolderError(folder, error))
                    retryableFailure = true;
            }
            catch (System.Security.SecurityException) { }
        }
        return removed;
    }

    private static bool IsTransientMissingIdentity(string folder)
    {
        if (!Directory.Exists(folder)) return false;
        try
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists || info.LinkTarget is not null) return false;
            if (PlaceholderCompatibility.ListHere(info).Length > 0) return false;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Directory.Exists(folder);
        }
        try
        {
            using var handle = FileHandles.Open(folder, FileHandles.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory: true);
            _ = FileHandles.Identity(handle);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException error) when (FileHandles.IsUnsupportedInfoError(error))
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Directory.Exists(folder);
        }
    }

    private static bool IsRetryableEmptyFolderError(string folder, Exception error)
    {
        if (error is IOException && (error.HResult & 0xFFFF) == ErrorDirNotEmpty)
            return false;
        if (!Directory.Exists(folder))
            return false;
        try
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists || info.LinkTarget is not null)
                return false;
            return PlaceholderCompatibility.ListHere(info).Length == 0;
        }
        catch (Exception checkError) when (checkError is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception checkError) when (checkError is IOException or UnauthorizedAccessException)
        {
            return Directory.Exists(folder);
        }
    }

    /// <summary>
    /// Non-recursive folder walk collecting <paramref name="root"/> and non-link subdirectories for
    /// <see cref="RemoveEmptyFolders"/>; handles unreadable/unpopulated cloud folders individually without aborting the walk.
    /// </summary>
    public static List<string> FoldersOf(string root, CancellationToken stop = default)
    {
        var folders = new List<string>();
        if (stop.IsCancellationRequested) return folders;
        var pending = new Stack<DirectoryInfo>();
        DirectoryInfo top;
        try
        {
            top = new DirectoryInfo(root);
            if (!top.Exists || top.LinkTarget is not null || FileHandles.IsForeignReparseDirectory(top.FullName)) return folders;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return folders; }
        pending.Push(top);
        while (pending.Count > 0)
        {
            if (stop.IsCancellationRequested) break;
            var directory = pending.Pop();
            folders.Add(directory.FullName);
            try
            {
                foreach (var inner in PlaceholderCompatibility.ListHere(directory).OfType<DirectoryInfo>())
                {
                    if (stop.IsCancellationRequested) break;
                    if (inner.LinkTarget is null && !FileHandles.IsForeignReparseDirectory(inner.FullName)) pending.Push(inner);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return folders;
    }
}
