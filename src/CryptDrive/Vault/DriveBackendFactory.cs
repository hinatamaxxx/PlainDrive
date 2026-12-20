using System.Collections.Concurrent;
using System.Security.Cryptography;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Upload;
using CryptDrive.Windows;

namespace CryptDrive.Vault;

/// <summary>
/// Unified factory opening <see cref="IVaultBackend"/> (for <see cref="DokanUsbDriveProvider"/> and
/// <see cref="CloudFilesProvider"/>) and <see cref="IVaultFileSystem"/> (for <see cref="VaultExplorerWindow"/> and
/// <see cref="TransferQueue"/>) without any encryption layer.
/// Tracks active <see cref="PassthroughDriveBackend"/> instances weakly so toggling
/// <see cref="AppSettings.ShowGoogleDocsShortcuts"/> invalidates all mounted listings immediately.
/// </summary>
public static class DriveBackendFactory
{
    private static readonly object ActiveGate = new();
    private static readonly List<WeakReference<PassthroughDriveBackend>> ActivePassthrough = [];
    private static readonly ConcurrentDictionary<string, Func<IVaultBackend>> GlobalTestFactories = new(StringComparer.Ordinal);
    private static readonly AsyncLocal<ConcurrentDictionary<string, Func<IVaultBackend>>?> LocalTestFactories = new();

    /// <summary>Registers a custom backend factory for <paramref name="location"/> (unit tests).</summary>
    public static void RegisterForTesting(string location, Func<IVaultBackend> factory, bool asyncLocalOnly = false)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(factory);
        var key = VaultStorage.RootKey(location);
        if (asyncLocalOnly)
        {
            var map = LocalTestFactories.Value ??= new ConcurrentDictionary<string, Func<IVaultBackend>>(StringComparer.Ordinal);
            map[key] = factory;
        }
        else
        {
            GlobalTestFactories[key] = factory;
        }
    }

    /// <summary>Clears registered test backend factories.</summary>
    public static void ClearForTesting()
    {
        LocalTestFactories.Value?.Clear();
        GlobalTestFactories.Clear();
    }

    internal static bool HasRegisteredForTesting(string location)
    {
        var key = VaultStorage.RootKey(location);
        return (LocalTestFactories.Value?.ContainsKey(key) == true) || GlobalTestFactories.ContainsKey(key);
    }

    private static bool TryOpenTestBackend(string location, out IVaultBackend backend)
    {
        var key = VaultStorage.RootKey(location);
        if (LocalTestFactories.Value is { } local && local.TryGetValue(key, out var localFactory))
        {
            backend = localFactory();
            TrackIfPassthrough(backend);
            return true;
        }
        if (GlobalTestFactories.TryGetValue(key, out var globalFactory))
        {
            backend = globalFactory();
            TrackIfPassthrough(backend);
            return true;
        }
        backend = null!;
        return false;
    }

    internal static void TrackIfPassthrough(IVaultBackend backend)
    {
        if (backend is not PassthroughDriveBackend passthrough) return;
        lock (ActiveGate)
        {
            for (var i = ActivePassthrough.Count - 1; i >= 0; i--)
            {
                if (!ActivePassthrough[i].TryGetTarget(out var existing))
                    ActivePassthrough.RemoveAt(i);
                else if (ReferenceEquals(existing, passthrough))
                    return;
            }
            ActivePassthrough.Add(new WeakReference<PassthroughDriveBackend>(passthrough));
        }
    }

    /// <summary>Opens the <see cref="IVaultBackend"/> for <paramref name="vault"/>.</summary>
    public static IVaultBackend OpenBackend(VaultProfile vault, GoogleAccountSession? session = null)
    {
        ArgumentNullException.ThrowIfNull(vault);
        if (DemoVault.IsAllowed(vault) || string.Equals(vault.Id, DemoVault.VaultId, StringComparison.Ordinal))
            return new InMemoryDemoDriveBackend(() => AppSettings.CachedShowGoogleDocsShortcuts, vault.Id, vault.Name);

        if (TryOpenTestBackend(vault.EncryptedFolder, out var testBackend))
            return testBackend;

        var parsed = VaultLocation.Parse(vault.EncryptedFolder);
        if (parsed.IsLocal)
            return new LocalFolderPassthroughBackend(vault.EncryptedFolder);

        if (VaultStorage.IsGoogleDrive(vault.EncryptedFolder))
        {
            var resolved = session ?? VaultAccounts.ActiveSession(vault)
                ?? throw new GoogleSignInRequiredException(null, vault.AccountEmail);
            if (!resolved.IsActive)
                throw new GoogleSignInRequiredException(resolved.Key, resolved.Email);
            var folderId = VaultStorage.GoogleDriveFolderId(vault.EncryptedFolder);
            var backend = new PassthroughDriveBackend(
                resolved.Api,
                folderId,
                () => AppSettings.CachedShowGoogleDocsShortcuts,
                resolved.Identity.CursorId);
            TrackIfPassthrough(backend);
            return backend;
        }

        throw new NotSupportedException($"Cloud provider '{parsed.Scheme}' is not available in this build.");
    }

    /// <summary>Opens the <see cref="IVaultFileSystem"/> for <paramref name="vault"/>.</summary>
    public static IVaultFileSystem OpenFileSystem(
        VaultProfile vault,
        GoogleAccountSession? session = null,
        Func<string, Task>? folderChanged = null)
    {
        ArgumentNullException.ThrowIfNull(vault);
        if (DemoVault.IsAllowed(vault) || string.Equals(vault.Id, DemoVault.VaultId, StringComparison.Ordinal))
            return new InMemoryDemoDriveBackend(() => AppSettings.CachedShowGoogleDocsShortcuts, vault.Id, vault.Name);

        var backend = OpenBackend(vault, session);
        if (backend is IVaultFileSystem existingFs)
            return existingFs;
        if (backend is PassthroughDriveBackend passthrough)
            return new PassthroughVaultFileSystem(vault.Id, vault.Name, passthrough, folderChanged, ownsBackend: true);
        return new BackendVaultFileSystem(vault.Id, vault.Name, backend, folderChanged, ownsBackend: true);
    }

    /// <summary>Invalidates cached directory listings on all live <see cref="PassthroughDriveBackend"/> instances and Dokan caches.</summary>
    public static void InvalidateAllActiveListings()
    {
        List<PassthroughDriveBackend> live = [];
        lock (ActiveGate)
        {
            for (var i = ActivePassthrough.Count - 1; i >= 0; i--)
            {
                if (ActivePassthrough[i].TryGetTarget(out var target))
                    live.Add(target);
                else
                    ActivePassthrough.RemoveAt(i);
            }
        }
        foreach (var backend in live)
            backend.InvalidateAllListings();

        DokanUsbDriveProvider.InvalidateAllMountedCaches();
    }

    /// <summary>Propagates a Google Drive <c>changes.list</c> batch (or full reset when <paramref name="changes"/> is null) to sibling <see cref="PassthroughDriveBackend"/> instances sharing the same change cursor file.</summary>
    internal static void NotifySiblingChangeBatch(
        PassthroughDriveBackend source,
        IReadOnlyList<DriveChange>? changes,
        string nextPageToken)
    {
        List<PassthroughDriveBackend>? siblings = null;
        var cursorFile = source.ChangeCursorFile;
        lock (ActiveGate)
        {
            for (var i = ActivePassthrough.Count - 1; i >= 0; i--)
            {
                if (!ActivePassthrough[i].TryGetTarget(out var target))
                {
                    ActivePassthrough.RemoveAt(i);
                    continue;
                }
                if (!ReferenceEquals(target, source)
                    && string.Equals(target.ChangeCursorFile, cursorFile, StringComparison.OrdinalIgnoreCase))
                {
                    siblings ??= [];
                    siblings.Add(target);
                }
            }
        }
        if (siblings is null) return;
        foreach (var sibling in siblings)
        {
            try { sibling.ApplySiblingChangeBatch(changes, nextPageToken); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Invalidates <paramref name="directory"/> (and cached descendants) on sibling <see cref="PassthroughDriveBackend"/> instances sharing the same change cursor file.</summary>
    internal static void InvalidateSiblingDirectory(
        PassthroughDriveBackend source,
        string? directory,
        bool notifyChanged = false)
    {
        List<PassthroughDriveBackend>? siblings = null;
        var cursorFile = source.ChangeCursorFile;
        lock (ActiveGate)
        {
            for (var i = ActivePassthrough.Count - 1; i >= 0; i--)
            {
                if (!ActivePassthrough[i].TryGetTarget(out var target))
                {
                    ActivePassthrough.RemoveAt(i);
                    continue;
                }
                if (!ReferenceEquals(target, source)
                    && string.Equals(target.ChangeCursorFile, cursorFile, StringComparison.OrdinalIgnoreCase))
                {
                    siblings ??= [];
                    siblings.Add(target);
                }
            }
        }
        if (siblings is null) return;
        foreach (var sibling in siblings)
        {
            try { sibling.ApplySiblingLocalInvalidation(directory, notifyChanged); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>For tests: registers an externally constructed <see cref="PassthroughDriveBackend"/> for <see cref="InvalidateAllActiveListings"/> tracking.</summary>
    internal static void TrackForTesting(PassthroughDriveBackend backend) => TrackIfPassthrough(backend);
}

/// <summary>
/// Fast, unencrypted local-folder <see cref="IVaultBackend"/> used by offline unit tests so dual-mount,
/// Explorer, and transfer queue tests run locally in milliseconds without network or encryption.
/// </summary>
public sealed class LocalFolderPassthroughBackend : IVaultBackend
{
    private readonly string _root;
    private readonly object _gate = new();

    public LocalFolderPassthroughBackend(string rootFolder)
    {
        if (string.IsNullOrWhiteSpace(rootFolder))
            throw new ArgumentException("Root folder must not be empty.", nameof(rootFolder));
        _root = Path.GetFullPath(rootFolder);
        Directory.CreateDirectory(_root);
    }

    public string RootFolder => _root;
    public VaultIndex Index { get; } = new();

    private string FullPath(string normalizedPath) =>
        normalizedPath.Length == 0 ? _root : Path.Combine(_root, normalizedPath.Replace('/', Path.DirectorySeparatorChar));

    private static string? TryObjectId(string fullPath, bool isDirectory)
    {
        try { return FileHandles.IdentityOf(fullPath, directory: isDirectory)?.ToString(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string ComputeFileRevision(string fullPath, long length, DateTime modifiedUtc)
    {
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            return $"sha256:{hash}:{length}:{modifiedUtc.Ticks}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"v:{length}:{modifiedUtc.Ticks}";
        }
    }

    private VaultEntry BuildEntry(string normalizedPath, FileSystemInfo info)
    {
        var modified = new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc), TimeSpan.Zero);
        if (info is DirectoryInfo)
        {
            var id = TryObjectId(info.FullName, isDirectory: true) ?? normalizedPath;
            return new VaultEntry(normalizedPath, true, 0, modified, Revision: null, ObjectId: id);
        }
        var file = (FileInfo)info;
        var length = file.Length;
        var rev = ComputeFileRevision(file.FullName, length, file.LastWriteTimeUtc);
        var fid = TryObjectId(file.FullName, isDirectory: false) ?? normalizedPath;
        return new VaultEntry(normalizedPath, false, length, modified, Revision: rev, ObjectId: fid);
    }

    internal string? ResolveDirectoryId(string directory)
    {
        var normalized = DriveNameCodec.NormalizePath(directory);
        var full = FullPath(normalized);
        if (!Directory.Exists(full)) return null;
        return normalized.Length == 0 ? DirectoryKey.Top : TryObjectId(full, isDirectory: true) ?? normalized;
    }

    public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(directory);
        var full = FullPath(normalized);
        if (!Directory.Exists(full))
            return Task.FromResult<IReadOnlyList<VaultEntry>>([]);

        var list = new List<VaultEntry>();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in new DirectoryInfo(full).EnumerateFileSystemInfos())
        {
            if (info.Name.StartsWith(".plaindrive-tmp-", StringComparison.OrdinalIgnoreCase)) continue;
            var childPath = DriveNameCodec.CombinePath(normalized, info.Name);
            var entry = BuildEntry(childPath, info);
            list.Add(entry);
            found.Add(childPath);
            Index.Entries[childPath] = entry;
        }

        foreach (var key in Index.Entries.Keys.Where(k =>
            DriveNameCodec.ParentPath(k).Equals(normalized, StringComparison.OrdinalIgnoreCase) && !found.Contains(k)).ToArray())
        {
            Index.Entries.TryRemove(key, out _);
        }

        return Task.FromResult<IReadOnlyList<VaultEntry>>(list);
    }

    public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) =>
        ListChildrenAsync(directory, cancellationToken);

    public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) =>
        OpenReadAsync(vaultPath, expectedSize, expectedVersion: null, cancellationToken);

    public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        var full = FullPath(normalized);
        if (!File.Exists(full))
            throw new StorageFileChangedException(normalized);

        var handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.Asynchronous);
        try
        {
            var len = RandomAccess.GetLength(handle);
            if (len != expectedSize)
                throw new StorageFileChangedException(normalized);
            if (!string.IsNullOrEmpty(expectedVersion))
            {
                var current = BuildEntry(normalized, new FileInfo(full));
                if (!string.Equals(current.Revision, expectedVersion, StringComparison.Ordinal))
                    throw new StorageFileChangedException(normalized);
            }
            return Task.FromResult(new VaultReadHandle(async (offset, dest, ct) =>
            {
                if (offset < 0 || offset >= len || dest.Length == 0) return 0;
                var slice = dest[..(int)Math.Min(dest.Length, len - offset)];
                var total = 0;
                while (total < slice.Length)
                {
                    var read = await RandomAccess.ReadAsync(handle, slice[total..], offset + total, ct).ConfigureAwait(false);
                    if (read == 0) throw new StorageFileChangedException(normalized);
                    total += read;
                }
                return total;
            }, handle));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public async Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        var full = FullPath(normalized);
        if (!File.Exists(full))
            throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
        await using var source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        var full = FullPath(normalized);
        if (!File.Exists(full))
            throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
        using var handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        var len = RandomAccess.GetLength(handle);
        if (offset < 0 || offset >= len || destination.Length == 0) return 0;
        var toRead = (int)Math.Min(destination.Length, len - offset);
        return await RandomAccess.ReadAsync(handle, destination[..toRead], offset, cancellationToken).ConfigureAwait(false);
    }

    public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) =>
        PutCoreAsync(vaultPath, plaintext, expected: null, createOnly: false, modifiedUtc: null, cancellationToken);

    public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) =>
        PutCoreAsync(vaultPath, plaintext, expected, createOnly: expected is null, modifiedUtc: null, cancellationToken);

    public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) =>
        PutCoreAsync(vaultPath, plaintext, expected, createOnly: expected is null, modifiedUtc, cancellationToken);

    public async Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) =>
        await PutCoreAsync(vaultPath, plaintext, expected, createOnly: expected is null, modifiedUtc, cancellationToken).ConfigureAwait(false);

    internal async Task<VaultEntry> PutCoreAsync(string vaultPath, Stream plaintext, VaultEntry? expected, bool createOnly, DateTime? modifiedUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0)
            throw new IOException(Loc.T("ルートフォルダーには直接書き込めません。"));
        var full = FullPath(normalized);
        var parentDir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(parentDir);

        var temp = Path.Combine(parentDir, $".plaindrive-tmp-{Guid.NewGuid():N}");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                await plaintext.CopyToAsync(output, cancellationToken).ConfigureAwait(false);

            if (modifiedUtc is { } stamp)
                VaultStorage.TrySetLastWriteTimeUtc(temp, stamp);

            lock (_gate)
            {
                if (Directory.Exists(full))
                    throw new IOException(Loc.F("「{0}」はフォルダーのため上書きできません。", DriveNameCodec.LeafName(normalized)));

                if (createOnly && File.Exists(full))
                    throw new StorageConflictException(normalized, "already exists");

                if (expected is not null)
                {
                    if (!File.Exists(full))
                        throw new StorageConflictException(normalized, "target gone");
                    var live = BuildEntry(normalized, new FileInfo(full));
                    if (!string.IsNullOrEmpty(expected.Revision) && !string.Equals(live.Revision, expected.Revision, StringComparison.Ordinal))
                        throw new StorageConflictException(normalized, "version mismatch");
                }

                File.Move(temp, full, overwrite: !createOnly);
                var committed = BuildEntry(normalized, new FileInfo(full));
                Index.Entries[normalized] = committed;
                return committed;
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        var full = FullPath(normalized);
        lock (_gate)
        {
            if (!File.Exists(full))
                throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
            if (!string.IsNullOrEmpty(expectedVersion))
            {
                var live = BuildEntry(normalized, new FileInfo(full));
                if (!string.Equals(live.Revision, expectedVersion, StringComparison.Ordinal))
                    throw new StorageConflictException(normalized, "version mismatch");
            }
            VaultStorage.TrySetLastWriteTimeUtc(full, modifiedUtc);
            var updated = BuildEntry(normalized, new FileInfo(full));
            Index.Entries[normalized] = updated;
            return Task.FromResult<VaultEntry?>(updated);
        }
    }

    public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return Task.CompletedTask;
        var full = FullPath(normalized);
        Directory.CreateDirectory(full);
        Index.Entries[normalized] = BuildEntry(normalized, new DirectoryInfo(full));
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return Task.CompletedTask;
        var full = FullPath(normalized);
        lock (_gate)
        {
            if (File.Exists(full))
            {
                File.Delete(full);
            }
            else if (Directory.Exists(full))
            {
                DeleteTreeNonRecursive(full);
            }
            DropSubtreeIndex(normalized);
        }
        return Task.CompletedTask;
    }

    private static void DeleteTreeNonRecursive(string root)
    {
        var folders = LocalCleanup.FoldersOf(root);
        foreach (var folder in folders)
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
            {
                if (file.LinkTarget is null && file.IsReadOnly) file.IsReadOnly = false;
                file.Delete();
            }
        }
        LocalCleanup.RemoveEmptyFolders(folders);
    }

    public Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return Task.FromResult(false);
        var full = FullPath(normalized);
        lock (_gate)
        {
            if (!Directory.Exists(full)) return Task.FromResult(false);
            if (Directory.EnumerateFileSystemEntries(full).Any()) return Task.FromResult(false);
            Directory.Delete(full, recursive: false);
            Index.Entries.TryRemove(normalized, out _);
            return Task.FromResult(true);
        }
    }

    public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        var full = FullPath(normalized);
        lock (_gate)
        {
            if (!File.Exists(full))
            {
                Index.Entries.TryRemove(normalized, out _);
                return Task.FromResult(true);
            }
            var live = BuildEntry(normalized, new FileInfo(full));
            if (!string.IsNullOrEmpty(expectedVersion) && !string.Equals(live.Revision, expectedVersion, StringComparison.Ordinal))
                return Task.FromResult(false);
            File.Delete(full);
            Index.Entries.TryRemove(normalized, out _);
            return Task.FromResult(true);
        }
    }

    public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var from = DriveNameCodec.NormalizePath(oldPath);
        var to = DriveNameCodec.NormalizePath(newPath);
        if (from.Length == 0 || to.Length == 0) return Task.FromResult(false);
        if (string.Equals(from, to, StringComparison.Ordinal)) return Task.FromResult(true);
        var srcFull = FullPath(from);
        var dstFull = FullPath(to);
        lock (_gate)
        {
            var isFile = File.Exists(srcFull);
            var isDir = !isFile && Directory.Exists(srcFull);
            if (!isFile && !isDir) return Task.FromResult(false);

            var caseOnly = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && (File.Exists(dstFull) || Directory.Exists(dstFull)))
                throw new IOException(Loc.F("「{0}」はすでにあります。", DriveNameCodec.LeafName(to)));

            Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
            if (caseOnly)
            {
                var temp = dstFull + $".plaindrive-case-{Guid.NewGuid():N}";
                if (isDir) { Directory.Move(srcFull, temp); Directory.Move(temp, dstFull); }
                else { File.Move(srcFull, temp); File.Move(temp, dstFull); }
            }
            else if (isDir)
            {
                Directory.Move(srcFull, dstFull);
            }
            else
            {
                File.Move(srcFull, dstFull, overwrite: false);
            }

            DropSubtreeIndex(from);
            Index.Entries[to] = isDir ? BuildEntry(to, new DirectoryInfo(dstFull)) : BuildEntry(to, new FileInfo(dstFull));
            return Task.FromResult(true);
        }
    }

    public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var from = DriveNameCodec.NormalizePath(source);
        var to = DriveNameCodec.NormalizePath(target);
        var srcFull = FullPath(from);
        var dstFull = FullPath(to);
        lock (_gate)
        {
            if (!File.Exists(srcFull) || !File.Exists(dstFull))
                return Task.FromResult(false);
            var live = BuildEntry(to, new FileInfo(dstFull));
            if (!string.IsNullOrEmpty(expectedVersion) && !string.Equals(live.Revision, expectedVersion, StringComparison.Ordinal))
                return Task.FromResult(false);
            File.Move(srcFull, dstFull, overwrite: true);
            Index.Entries.TryRemove(from, out _);
            Index.Entries[to] = BuildEntry(to, new FileInfo(dstFull));
            return Task.FromResult(true);
        }
    }

    public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var from = DriveNameCodec.NormalizePath(sourcePath);
        var to = DriveNameCodec.NormalizePath(destinationPath);
        if (from.Length == 0 || to.Length == 0) return Task.FromResult(false);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase) || DriveNameCodec.IsInside(to, from))
            throw new IOException(Loc.F("「{0}」をそのフォルダー自身の中へコピーできません。", DriveNameCodec.LeafName(from)));

        var srcFull = FullPath(from);
        var dstFull = FullPath(to);
        lock (_gate)
        {
            if (File.Exists(dstFull) || Directory.Exists(dstFull))
                throw new IOException(Loc.F("「{0}」はすでにあります。", DriveNameCodec.LeafName(to)));

            if (File.Exists(srcFull))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
                File.Copy(srcFull, dstFull, overwrite: false);
                VaultStorage.TrySetLastWriteTimeUtc(dstFull, File.GetLastWriteTimeUtc(srcFull));
                Index.Entries[to] = BuildEntry(to, new FileInfo(dstFull));
                return Task.FromResult(true);
            }
            if (Directory.Exists(srcFull))
            {
                CopyDirectoryRecursive(srcFull, dstFull);
                Index.Entries[to] = BuildEntry(to, new DirectoryInfo(dstFull));
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (var entry in new DirectoryInfo(srcDir).EnumerateFileSystemInfos())
        {
            var dest = Path.Combine(dstDir, entry.Name);
            if (entry is DirectoryInfo) CopyDirectoryRecursive(entry.FullName, dest);
            else if (entry is FileInfo file)
            {
                File.Copy(file.FullName, dest, overwrite: false);
                VaultStorage.TrySetLastWriteTimeUtc(dest, file.LastWriteTimeUtc);
            }
        }
    }

    public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return Task.FromResult<VaultEntry?>(null);
        var full = FullPath(normalized);
        if (!File.Exists(full))
        {
            Index.Entries.TryRemove(normalized, out _);
            return Task.FromResult<VaultEntry?>(null);
        }
        var entry = BuildEntry(normalized, new FileInfo(full));
        Index.Entries[normalized] = entry;
        return Task.FromResult<VaultEntry?>(entry);
    }

    public Task<VaultEntry?> CurrentEntryAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return Task.FromResult<VaultEntry?>(null);
        var full = FullPath(normalized);
        if (File.Exists(full))
        {
            var entry = BuildEntry(normalized, new FileInfo(full));
            Index.Entries[normalized] = entry;
            return Task.FromResult<VaultEntry?>(entry);
        }
        if (Directory.Exists(full))
        {
            var entry = BuildEntry(normalized, new DirectoryInfo(full));
            Index.Entries[normalized] = entry;
            return Task.FromResult<VaultEntry?>(entry);
        }
        Index.Entries.TryRemove(normalized, out _);
        return Task.FromResult<VaultEntry?>(null);
    }

    private void DropSubtreeIndex(string normalized)
    {
        Index.Entries.TryRemove(normalized, out _);
        foreach (var key in Index.Entries.Keys.Where(k => DriveNameCodec.IsInside(k, normalized)).ToArray())
            Index.Entries.TryRemove(key, out _);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Generic <see cref="IVaultFileSystem"/> adapter wrapping any <see cref="IVaultBackend"/>
/// (such as <see cref="LocalFolderPassthroughBackend"/> or test doubles).
/// </summary>
public sealed class BackendVaultFileSystem(
    string fsId,
    string displayName,
    IVaultBackend backend,
    Func<string, Task>? folderChanged = null,
    bool ownsBackend = true) : IVaultFileSystem
{
    private readonly ConcurrentDictionary<string, byte> _telling = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public string FsId { get; } = fsId ?? throw new ArgumentNullException(nameof(fsId));
    public string DisplayName { get; } = displayName ?? throw new ArgumentNullException(nameof(displayName));
    public IVaultBackend Backend { get; } = backend ?? throw new ArgumentNullException(nameof(backend));

    public event Action<string>? Changed;
    public event Action? SearchRefreshed;

    internal void RaiseEventsForTesting(string folder)
    {
        Changed?.Invoke(folder);
        SearchRefreshed?.Invoke();
    }

    internal int Listeners => (Changed?.GetInvocationList().Length ?? 0) + (SearchRefreshed?.GetInvocationList().Length ?? 0);

    private static VaultFsItem ToFsItem(VaultEntry entry) =>
        new(entry.Path, DriveNameCodec.LeafName(entry.Path), entry.IsDirectory, entry.PlaintextSize, entry.ModifiedUtc.UtcDateTime, entry.Revision, entry.ObjectId);

    public async Task<DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(folder);
        if (normalized.Length == 0) return new DirectoryKey(FsId, DirectoryKey.Top);
        if (Backend is LocalFolderPassthroughBackend local)
        {
            var id = local.ResolveDirectoryId(normalized);
            return id is null ? null : new DirectoryKey(FsId, id);
        }
        var parent = DriveNameCodec.ParentPath(normalized);
        var children = await Backend.ListChildrenAsync(parent, cancellationToken).ConfigureAwait(false);
        var match = children.FirstOrDefault(e => e.IsDirectory && e.Path.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        return match is null ? null : new DirectoryKey(FsId, match.ObjectId ?? match.Path);
    }

    public async Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(folder);
        if (normalized.Length > 0 && await DirectoryKeyAsync(normalized, cancellationToken).ConfigureAwait(false) is null)
            throw new DirectoryNotFoundException(Loc.F("フォルダー「{0}」が見つかりません。", normalized));
        return (await Backend.ListChildrenAsync(normalized, cancellationToken).ConfigureAwait(false)).Select(ToFsItem).ToList();
    }

    public async Task<VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (normalized.Length == 0) return null;
        if (Backend is LocalFolderPassthroughBackend local)
            return await local.CurrentEntryAsync(normalized, cancellationToken).ConfigureAwait(false) is { } e ? ToFsItem(e) : null;
        if (await Backend.CurrentFileAsync(normalized, cancellationToken).ConfigureAwait(false) is { } file)
            return ToFsItem(file);
        var parent = DriveNameCodec.ParentPath(normalized);
        var children = await Backend.ListChildrenAsync(parent, cancellationToken).ConfigureAwait(false);
        return children.FirstOrDefault(c => c.Path.Equals(normalized, StringComparison.OrdinalIgnoreCase)) is { } match ? ToFsItem(match) : null;
    }

    public async Task CreateFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (normalized.Length == 0) return;
        await Backend.AddDirectoryAsync(normalized, cancellationToken).ConfigureAwait(false);
        await TellAsync(DriveNameCodec.ParentPath(normalized)).ConfigureAwait(false);
    }

    public async Task<DirectoryKey?> CreateFolderInAsync(string path, DirectoryKey? parent, CancellationToken cancellationToken)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (normalized.Length == 0) return new DirectoryKey(FsId, DirectoryKey.Top);
        var parentPath = DriveNameCodec.ParentPath(normalized);
        if (parent is { } expected && await DirectoryKeyAsync(parentPath, cancellationToken).ConfigureAwait(false) != expected)
            throw new DirectoryReplacedException(parentPath);
        await Backend.AddDirectoryAsync(normalized, cancellationToken).ConfigureAwait(false);
        await TellAsync(parentPath).ConfigureAwait(false);
        return await DirectoryKeyAsync(normalized, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (await FindAsync(normalized, cancellationToken).ConfigureAwait(false) is null)
            throw new FileNotFoundException(Loc.T("ドライブにありません。"), normalized);
        await Backend.DeleteAsync(normalized, cancellationToken).ConfigureAwait(false);
        await TellAsync(DriveNameCodec.ParentPath(normalized)).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(expectedVersion))
        {
            await DeleteAsync(path, cancellationToken).ConfigureAwait(false);
            return;
        }
        var normalized = DriveNameCodec.NormalizePath(path);
        if (!await Backend.DeleteVersionAsync(normalized, expectedVersion, cancellationToken).ConfigureAwait(false))
            throw new StorageConflictException(normalized, "version mismatch");
        await TellAsync(DriveNameCodec.ParentPath(normalized)).ConfigureAwait(false);
    }

    public async Task<bool> DeleteEmptyDirectoryAsync(string path, DirectoryKey? expectedKey, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (expectedKey is { } expected && await DirectoryKeyAsync(normalized, cancellationToken).ConfigureAwait(false) != expected)
            return false;
        if (!await Backend.DeleteEmptyDirectoryAsync(normalized, cancellationToken).ConfigureAwait(false))
            return false;
        await TellAsync(DriveNameCodec.ParentPath(normalized)).ConfigureAwait(false);
        return true;
    }

    public async Task MoveAsync(string from, string to, CancellationToken cancellationToken = default)
    {
        var src = DriveNameCodec.NormalizePath(from);
        var dst = DriveNameCodec.NormalizePath(to);
        if (string.Equals(src, dst, StringComparison.Ordinal)) return;
        if (!await Backend.MoveAsync(src, dst, cancellationToken).ConfigureAwait(false))
            throw new FileNotFoundException(Loc.T("ドライブにありません。"), src);
        await TellAsync(DriveNameCodec.ParentPath(src)).ConfigureAwait(false);
        if (!string.Equals(DriveNameCodec.ParentPath(src), DriveNameCodec.ParentPath(dst), StringComparison.OrdinalIgnoreCase))
            await TellAsync(DriveNameCodec.ParentPath(dst)).ConfigureAwait(false);
    }

    public async Task CopyAsync(string from, string to, CancellationToken cancellationToken = default)
    {
        var src = DriveNameCodec.NormalizePath(from);
        var dst = DriveNameCodec.NormalizePath(to);
        if (!await Backend.CopyAsync(src, dst, cancellationToken).ConfigureAwait(false))
            throw new FileNotFoundException(Loc.T("ドライブにありません。"), src);
        await TellAsync(DriveNameCodec.ParentPath(dst)).ConfigureAwait(false);
    }

    public async Task<bool> ReplaceAsync(string source, string target, string expectedVersion, DirectoryKey? into, CancellationToken cancellationToken = default)
    {
        var src = DriveNameCodec.NormalizePath(source);
        var dst = DriveNameCodec.NormalizePath(target);
        var destParent = DriveNameCodec.ParentPath(dst);
        if (into is { } expected && await DirectoryKeyAsync(destParent, cancellationToken).ConfigureAwait(false) != expected)
            throw new DirectoryReplacedException(destParent);
        var ok = await Backend.ReplaceAsync(src, dst, expectedVersion, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            var srcParent = DriveNameCodec.ParentPath(src);
            await TellAsync(srcParent).ConfigureAwait(false);
            if (!string.Equals(srcParent, destParent, StringComparison.OrdinalIgnoreCase))
                await TellAsync(destParent).ConfigureAwait(false);
        }
        return ok;
    }

    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
        OpenReadAsync(path, expectedVersion: null, cancellationToken);

    public async Task<Stream> OpenReadAsync(string path, string? expectedVersion, CancellationToken cancellationToken)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        var entry = await Backend.CurrentFileAsync(normalized, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException(Loc.T("ドライブにファイルがありません。"), normalized);
        var handle = await Backend.OpenReadAsync(entry.Path, entry.PlaintextSize, expectedVersion, cancellationToken).ConfigureAwait(false);
        return new PassthroughVaultFileSystem.PassthroughReadStream(handle, entry.PlaintextSize);
    }

    public Task WriteAsync(string path, ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
        WriteConfirmedCoreAsync(path, source, into: null, createOnly: false, cancellationToken, progress);

    public Task<VaultFsItem?> WriteConfirmedAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
        WriteConfirmedCoreAsync(path, source, into, createOnly: false, cancellationToken, progress);

    public Task<VaultFsItem?> WriteConfirmedCreateOnlyAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
        WriteConfirmedCoreAsync(path, source, into, createOnly: true, cancellationToken, progress);

    private async Task<VaultFsItem?> WriteConfirmedCoreAsync(string path, ITransferSource source, DirectoryKey? into, bool createOnly, CancellationToken cancellationToken, Action<long>? progress)
    {
        ArgumentNullException.ThrowIfNull(source);
        var normalized = DriveNameCodec.NormalizePath(path);
        var parent = DriveNameCodec.ParentPath(normalized);
        if (into is { } expected && await DirectoryKeyAsync(parent, cancellationToken).ConfigureAwait(false) != expected)
            throw new DirectoryReplacedException(parent);

        await using var input = await source.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        await using var counting = new ProgressAdapterStream(input, progress);
        VaultEntry? committed;
        if (Backend is LocalFolderPassthroughBackend local)
            committed = await local.PutCoreAsync(normalized, counting, expected: null, createOnly, source.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        else if (createOnly)
            committed = await Backend.PutVersionEntryAsync(normalized, counting, expected: null, source.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        else
        {
            await Backend.PutFileAsync(normalized, counting, cancellationToken).ConfigureAwait(false);
            committed = await Backend.CurrentFileAsync(normalized, cancellationToken).ConfigureAwait(false);
        }
        await TellAsync(parent).ConfigureAwait(false);
        return committed is null ? null : ToFsItem(committed);
    }

    private Task TellAsync(string folder)
    {
        DokanUsbDriveProvider.InvalidateVaultDirectory(FsId, folder);
        Changed?.Invoke(folder);
        if (folderChanged is null || !_telling.TryAdd(folder, 0)) return Task.CompletedTask;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _telling.TryRemove(folder, out _);
            try { await folderChanged(folder).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or OperationCanceledException or ArgumentException or InvalidOperationException)
            {
                Console.Error.WriteLine($"{AppLog.Redacted(DisplayName)}: Windows Explorer refresh failed for {AppLog.Redacted(folder)}: {AppLog.Describe(error)}");
            }
        });
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (ownsBackend)
            await Backend.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class ProgressAdapterStream(Stream inner, Action<long>? progress) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.CanSeek ? inner.Position : _read;
            set { if (!inner.CanSeek) throw new NotSupportedException(); inner.Position = value; _read = value; }
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        private int Count(int read) { _read += read; progress?.Invoke(_read); return read; }
        public override long Seek(long offset, SeekOrigin origin) { if (!inner.CanSeek) throw new NotSupportedException(); var p = inner.Seek(offset, origin); _read = p; return p; }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
