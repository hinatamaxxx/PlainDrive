using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using CryptDrive.Google;

namespace CryptDrive.Vault;

/// <summary>
/// Unencrypted passthrough <see cref="IVaultBackend"/> mounted directly on a Google Drive folder (or My Drive root).
/// Provides deterministic bijective Windows name mapping, duplicate disambiguation bound to immutable <c>fileId</c>s,
/// optional read-only <c>.url</c> shortcuts for Google Workspace docs, 1 MiB sliding read-ahead buffering,
/// 0-byte local SSD streaming uploads, and Google Drive <c>changes.list</c> delta detection.
/// </summary>
public sealed class PassthroughDriveBackend : IVaultBackend
{
    private const int ReadAheadBufferSize = 1024 * 1024; // 1 MiB
    private const int WarmTreeMaxFolders = 500;
    private const int CopyBufferSize = 1024 * 1024;

    private readonly DriveApi _api;
    private readonly string _configuredRootId;
    private readonly Func<bool> _showGoogleDocsShortcuts;
    private readonly string? _cursorAccount;
    private readonly string _pageTokenFile;

    private readonly SemaphoreSlim _rootLock = new(1, 1);
    private readonly SemaphoreSlim _changeLock = new(1, 1);
    private readonly SemaphoreSlim _writes = new(8, 8);
    private readonly SemaphoreSlim _changesGate = new(1, 1);
    private readonly object _pathWriteGatesLock = new();
    private readonly Dictionary<(string ParentFolderId, string LeafName), PathWriteGate> _pathWriteGates = new(PathWriteGateKeyComparer.Instance);

    private sealed class PathWriteGateKeyComparer : IEqualityComparer<(string ParentFolderId, string LeafName)>
    {
        public static readonly PathWriteGateKeyComparer Instance = new();

        public bool Equals((string ParentFolderId, string LeafName) x, (string ParentFolderId, string LeafName) y) =>
            string.Equals(x.ParentFolderId, y.ParentFolderId, StringComparison.Ordinal)
            && string.Equals(x.LeafName, y.LeafName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string ParentFolderId, string LeafName) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.ParentFolderId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.LeafName));
    }

    private sealed class PathWriteGate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount;
    }

    private readonly struct PathWriteGateLease(PassthroughDriveBackend owner, (string ParentFolderId, string LeafName) key, PathWriteGate gate) : IDisposable
    {
        public void Dispose() => owner.ReleasePathWriteGate(key, gate, releaseSemaphore: true);
    }

    private string? _canonicalRootId;
    private string? _pageToken;
    private int _disposed;
    private readonly object _cacheGate = new();
    private long _cacheGeneration;
    private readonly ConcurrentDictionary<string, long> _dirGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _subtreeGenerations = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, DirectorySnapshot> _dirCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _idToPath = new(StringComparer.Ordinal);
    /// <summary>Session-pinned Windows display names per parent folderId (fileId -> (RawDriveName, WindowsName)), guarded by <see cref="_cacheGate"/>.</summary>
    private readonly Dictionary<string, Dictionary<string, (string RawDriveName, string WindowsName)>> _pinnedNamesByFolder = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string FolderId, string Path, bool ShowDocs, PathStamp Stamp), Lazy<Task<DirectorySnapshot>>> _inFlightListings = new();

    internal static string ReadOnlyDocShortcutDeleteMessage =>
        Loc.T("Google ドキュメント等のショートカット（.url）は読み取り専用のため、PlainDrive からは削除できません。削除する場合はブラウザーの Google ドライブから操作してください。");

    public PassthroughDriveBackend(
        DriveApi api,
        string rootFolderId,
        Func<bool>? showGoogleDocsShortcuts = null,
        string? cursorAccount = null,
        string? changesFolderOverride = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        if (string.IsNullOrWhiteSpace(rootFolderId))
            throw new ArgumentException("Root folder ID must not be empty.", nameof(rootFolderId));

        _configuredRootId = rootFolderId;
        _showGoogleDocsShortcuts = showGoogleDocsShortcuts ?? (() => false);
        _cursorAccount = cursorAccount;

        if (!string.Equals(rootFolderId, "root", StringComparison.OrdinalIgnoreCase))
        {
            _canonicalRootId = rootFolderId;
            _idToPath[rootFolderId] = "";
        }

        var changesFolder = changesFolderOverride
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName, "changes");
        var keyMaterial = cursorAccount is null ? rootFolderId : cursorAccount + "\n" + rootFolderId;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial))).ToLowerInvariant();
        _pageTokenFile = Path.Combine(changesFolder, hash + ".txt");
        DriveBackendFactory.TrackIfPassthrough(this);
    }

    public VaultIndex Index { get; } = new();

    private long _recentConfirmWindowMs = 2_000;

    internal DriveApi Api => _api;

    internal string ChangeCursorFile => _pageTokenFile;

    /// <summary>Window (ms) during which a recently confirmed single file skips redundant pre-flight <c>files.get</c>/<c>files.list</c> on <c>SetModifiedTimeAsync</c>/<c>MoveAsync</c> (overridable in tests).</summary>
    internal long RecentConfirmWindowMs
    {
        get => Volatile.Read(ref _recentConfirmWindowMs);
        set => Volatile.Write(ref _recentConfirmWindowMs, value);
    }

    /// <summary>Raised when Drive's change feed reports invalidated folders (null means full refresh).</summary>
    internal event Action<string?>? RemoteDirectoryChanged;

    /// <summary>Raised when a sibling instance performs a local mutation affecting a directory.</summary>
    internal event Action<string>? SiblingDirectoryInvalidated;

    private bool ShowDocs() => _showGoogleDocsShortcuts();

    internal readonly record struct PathStamp(long AllGen, long DirGen, long SubtreeGen);

    internal sealed record ResolvedPath(
        string CanonicalPath,
        string ParentFolderId,
        string ParentPath,
        ResolvedDriveChild Child,
        PathStamp Stamp);

    private sealed record DirectorySnapshot(
        string FolderId,
        string NormalizedPath,
        IReadOnlyList<ResolvedDriveChild> Children,
        Dictionary<string, ResolvedDriveChild> ByWindowsName,
        bool ShowGoogleDocsShortcuts,
        long ListedAtTick,
        bool WasStored = true);

    /// <summary>Stable optimistic-concurrency token for a Google Drive item.</summary>
    public static string? VersionToken(DriveItem item) =>
        item.IsFolder
            ? null
            : DriveNameCodec.IsGoogleWorkspaceDoc(item.MimeType)
                ? $"doc:{item.Id}:{item.Version ?? 0}"
                : item.Md5Checksum is { Length: > 0 } md5
                    ? $"md5:{item.Id}:{md5}:{item.Size}"
                    : $"v:{item.Id}:{item.Version ?? 0}:{item.Size}";

    private static DateTimeOffset ToUtcOffset(DateTime dt) =>
        dt.Kind == DateTimeKind.Local
            ? new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero)
            : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc), TimeSpan.Zero);

    private static bool SnapshotHasDuplicateRisk(DirectorySnapshot snapshot)
    {
        foreach (var child in snapshot.Children)
        {
            if (child.IsDisambiguated) return true;
        }
        return false;
    }

    private bool IsRecentlyConfirmedSingleFile(DirectorySnapshot parentSnap, ResolvedDriveChild child)
    {
        if (child.Item.IsFolder || child.IsGoogleDocShortcut || child.Item.Trashed || child.IsDisambiguated)
            return false;
        if (SnapshotHasDuplicateRisk(parentSnap))
            return false;
        if (string.IsNullOrEmpty(child.Item.Id)
            || child.Item.Version is null
            || string.IsNullOrEmpty(child.Item.Md5Checksum))
            return false;
        var windowMs = RecentConfirmWindowMs;
        if (windowMs <= 0) return false;
        var age = Environment.TickCount64 - child.ConfirmedAtTick;
        return age >= 0 && age < windowMs;
    }

    private bool IsRecentlyListedSnapshot(DirectorySnapshot snapshot)
    {
        var windowMs = RecentConfirmWindowMs;
        if (windowMs <= 0) return false;
        var age = Environment.TickCount64 - snapshot.ListedAtTick;
        return age >= 0 && age < windowMs;
    }

    private static int CompareResolvedChildren(ResolvedDriveChild a, ResolvedDriveChild b)
    {
        var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.WindowsName, b.WindowsName);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Item.Id, b.Item.Id);
    }

    private static VaultEntry ToVaultEntry(string normalizedPath, ResolvedDriveChild child)
    {
        var item = child.Item;
        var modified = ToUtcOffset(item.ModifiedUtc);
        if (item.IsFolder)
            return new VaultEntry(normalizedPath, true, 0, modified, Revision: null, ObjectId: item.Id);
        if (child.IsGoogleDocShortcut)
            return new VaultEntry(normalizedPath, false, child.ShortcutBytes!.Length, modified, Revision: VersionToken(item), ObjectId: item.Id);
        return new VaultEntry(normalizedPath, false, item.Size, modified, Revision: VersionToken(item), ObjectId: item.Id);
    }

    private PathStamp CapturePathStampCore(string normalizedPath)
    {
        var all = Volatile.Read(ref _cacheGeneration);
        var dir = _dirGenerations.GetValueOrDefault(normalizedPath);
        long subtree = 0;
        var cur = normalizedPath;
        while (cur.Length > 0)
        {
            subtree += _subtreeGenerations.GetValueOrDefault(cur);
            cur = DriveNameCodec.ParentPath(cur);
        }
        return new PathStamp(all, dir, subtree);
    }

    private const int MaxDirGenerationEntries = 4096;

    internal int DirGenerationCountForTesting
    {
        get
        {
            lock (_cacheGate)
                return _dirGenerations.Count;
        }
    }

    private void BumpDirectoryGenerationCore(string normalizedPath)
    {
        _dirGenerations.AddOrUpdate(normalizedPath, 1, static (_, g) => g + 1);
        if (_dirGenerations.Count > MaxDirGenerationEntries)
        {
            _cacheGeneration++;
            _dirGenerations.Clear();
        }
    }

    private void BumpSubtreeGenerationCore(string normalizedPath)
    {
        if (normalizedPath.Length == 0)
        {
            _cacheGeneration++;
            return;
        }
        _subtreeGenerations.AddOrUpdate(normalizedPath, 1, static (_, g) => g + 1);
        if (_subtreeGenerations.Count > MaxDirGenerationEntries)
        {
            _cacheGeneration++;
            _subtreeGenerations.Clear();
        }
    }

    private void InvalidateAllListingsCore()
    {
        _cacheGeneration++;
        _dirGenerations.Clear();
        _subtreeGenerations.Clear();
        _dirCache.Clear();
    }

    /// <summary>Drops all cached directory listings (e.g. after toggling <c>ShowGoogleDocsShortcuts</c>).</summary>
    public void InvalidateAllListings()
    {
        lock (_cacheGate)
            InvalidateAllListingsCore();
    }

    private void InvalidateDirectoryCore(string normalized)
    {
        BumpDirectoryGenerationCore(normalized);
        _dirCache.TryRemove(normalized, out _);
    }

    /// <summary>Drops the cached listing for a single directory.</summary>
    public void InvalidateDirectory(string directory)
    {
        var normalized = DriveNameCodec.NormalizePath(directory);
        lock (_cacheGate)
            InvalidateDirectoryCore(normalized);
    }

    /// <summary>
    /// Drops the cached directory listing for <paramref name="directory"/> and all strictly-inside descendant
    /// <c>_dirCache</c> snapshots while preserving <c>_idToPath</c> and <c>Index.Entries</c> (matching
    /// <see cref="InvalidateAllListings"/>) so <c>removed: true</c> change-feed deletions and <c>StoreSnapshot</c>
    /// vanished-child diffs continue to resolve.
    /// </summary>
    private void InvalidateDirectoryAndDescendantsCore(string normalized)
    {
        InvalidateDirectoryCore(normalized);
        BumpSubtreeGenerationCore(normalized);
        foreach (var key in _dirCache.Keys.Where(k => DriveNameCodec.IsInside(k, normalized)).ToArray())
            _dirCache.TryRemove(key, out _);
    }

    internal void InvalidateDirectoryAndDescendants(string directory)
    {
        var normalized = string.IsNullOrEmpty(directory) || directory is "." or "*"
            ? ""
            : DriveNameCodec.NormalizePath(directory);
        if (normalized.Length == 0)
        {
            InvalidateAllListings();
            return;
        }
        lock (_cacheGate)
            InvalidateDirectoryAndDescendantsCore(normalized);
    }

    private void DropSubtreeCachesCore(string normalizedPath)
    {
        BumpSubtreeGenerationCore(normalizedPath);
        if (_dirCache.TryRemove(normalizedPath, out var removedRootSnap) && !string.IsNullOrEmpty(removedRootSnap.FolderId))
            _pinnedNamesByFolder.Remove(removedRootSnap.FolderId);
        foreach (var key in _dirCache.Keys.Where(k => DriveNameCodec.IsInside(k, normalizedPath)).ToArray())
        {
            if (_dirCache.TryRemove(key, out var descSnap) && !string.IsNullOrEmpty(descSnap.FolderId))
                _pinnedNamesByFolder.Remove(descSnap.FolderId);
        }
        foreach (var key in Index.Entries.Keys.Where(k =>
            k.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase) || DriveNameCodec.IsInside(k, normalizedPath)).ToArray())
            Index.Entries.TryRemove(key, out _);
        foreach (var pair in _idToPath.ToArray())
        {
            if (pair.Value.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase) || DriveNameCodec.IsInside(pair.Value, normalizedPath))
            {
                if (_idToPath.TryRemove(pair))
                    _pinnedNamesByFolder.Remove(pair.Key);
            }
        }
    }

    private void DropSubtreeCaches(string normalizedPath)
    {
        lock (_cacheGate)
            DropSubtreeCachesCore(normalizedPath);
    }

    internal async Task<string> ResolveRootIdAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _canonicalRootId) is { Length: > 0 } cached) return cached;

        await _rootLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_canonicalRootId is { Length: > 0 } resolved) return resolved;
            var root = await _api.GetAsync(_configuredRootId, cancellationToken).ConfigureAwait(false)
                ?? throw new DirectoryNotFoundException(Loc.T("Google ドライブのルートフォルダーが見つかりません。"));
            _canonicalRootId = root.Id;
            lock (_cacheGate)
                _idToPath[root.Id] = "";
            return root.Id;
        }
        finally
        {
            _rootLock.Release();
        }
    }

    private async Task<DirectorySnapshot> GetDirectorySnapshotAsync(
        string folderId,
        string normalizedPath,
        bool forceRefresh,
        CancellationToken cancellationToken,
        PathStamp? expectedStamp = null)
    {
        var showDocs = ShowDocs();
        PathStamp startStamp;
        lock (_cacheGate)
        {
            var currentStamp = CapturePathStampCore(normalizedPath);
            startStamp = expectedStamp ?? currentStamp;
            if (!forceRefresh
                && currentStamp == startStamp
                && _dirCache.TryGetValue(normalizedPath, out var cached)
                && cached.FolderId == folderId
                && cached.ShowGoogleDocsShortcuts == showDocs)
            {
                return cached;
            }
        }

        var flightKey = (folderId, normalizedPath.ToUpperInvariant(), showDocs, startStamp);
        Lazy<Task<DirectorySnapshot>>? created = null;
        var lazy = _inFlightListings.GetOrAdd(flightKey, key =>
        {
            created = new Lazy<Task<DirectorySnapshot>>(() =>
            {
                var fetch = Task.Run(() => FetchDirectorySnapshotAsync(folderId, normalizedPath, showDocs, startStamp, CancellationToken.None));
                _ = fetch.ContinueWith(
                    _ => _inFlightListings.TryRemove(new KeyValuePair<(string, string, bool, PathStamp), Lazy<Task<DirectorySnapshot>>>(key, created!)),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return fetch;
            }, LazyThreadSafetyMode.ExecutionAndPublication);
            return created;
        });

        var task = lazy.Value;
        return cancellationToken.CanBeCanceled
            ? await task.WaitAsync(cancellationToken).ConfigureAwait(false)
            : await task.ConfigureAwait(false);
    }

    private async Task<DirectorySnapshot> FetchDirectorySnapshotAsync(string folderId, string normalizedPath, bool showDocs, PathStamp startStamp, CancellationToken cancellationToken)
    {
        try
        {
            var raw = await _api.ListAsync(folderId, cancellationToken).ConfigureAwait(false);
            return StoreSnapshot(folderId, normalizedPath, raw, showDocs, startStamp);
        }
        catch (DriveApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            lock (_cacheGate)
            {
                if (normalizedPath.Length == 0)
                {
                    InvalidateAllListingsCore();
                }
                else
                {
                    var replacedByOther = (_dirCache.TryGetValue(normalizedPath, out var curDir) && !string.Equals(curDir.FolderId, folderId, StringComparison.Ordinal))
                        || (Index.Entries.TryGetValue(normalizedPath, out var curEntry) && !string.IsNullOrEmpty(curEntry.ObjectId) && !string.Equals(curEntry.ObjectId, folderId, StringComparison.Ordinal));
                    if (!replacedByOther)
                    {
                        InvalidateDirectoryAndDescendantsCore(normalizedPath);
                        InvalidateDirectoryCore(DriveNameCodec.ParentPath(normalizedPath));
                    }
                }
            }
            throw new StorageItemGoneException(normalizedPath, ex);
        }
    }

    private DirectorySnapshot StoreSnapshot(
        string folderId,
        string normalizedPath,
        IReadOnlyList<DriveItem> rawItems,
        bool showDocs,
        PathStamp startStamp,
        HashSet<string>? deferredDirBumps = null) =>
        StoreSnapshot(folderId, normalizedPath, rawItems, showDocs, startStamp, out _, deferredDirBumps);

    private DirectorySnapshot StoreSnapshot(
        string folderId,
        string normalizedPath,
        IReadOnlyList<DriveItem> rawItems,
        bool showDocs,
        PathStamp startStamp,
        out bool stored,
        HashSet<string>? deferredDirBumps = null)
    {
        var nowTick = Environment.TickCount64;
        Dictionary<string, string>? pinnedForFolder = null;
        lock (_cacheGate)
        {
            if (_pinnedNamesByFolder.TryGetValue(folderId, out var folderPins) && folderPins.Count > 0)
            {
                foreach (var item in rawItems)
                {
                    if (item.Trashed || DriveNameCodec.IsGoogleShortcut(item.MimeType)) continue;
                    var isDocShortcut = !item.IsFolder && DriveNameCodec.IsGoogleWorkspaceDoc(item.MimeType);
                    if (isDocShortcut && !showDocs) continue;
                    if (folderPins.TryGetValue(item.Id, out var pin)
                        && string.Equals(pin.RawDriveName, item.Name, StringComparison.Ordinal)
                        && DriveNameCodec.IsInternetShortcutPath(pin.WindowsName) == isDocShortcut)
                    {
                        pinnedForFolder ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        pinnedForFolder[item.Id] = pin.WindowsName;
                    }
                }
            }
        }

        var resolvedRaw = DriveNameCodec.ResolveDirectoryItems(rawItems, showDocs, pinnedForFolder);
        var resolved = new List<ResolvedDriveChild>(resolvedRaw.Count);
        var byName = new Dictionary<string, ResolvedDriveChild>(resolvedRaw.Count, StringComparer.OrdinalIgnoreCase);
        var foundPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawChild in resolvedRaw)
        {
            var child = rawChild with { ConfirmedAtTick = nowTick };
            resolved.Add(child);
            byName[child.WindowsName] = child;
            foundPaths.Add(DriveNameCodec.CombinePath(normalizedPath, child.WindowsName));
        }

        var snapshot = new DirectorySnapshot(folderId, normalizedPath, resolved, byName, showDocs, nowTick);

        lock (_cacheGate)
        {
            if (CapturePathStampCore(normalizedPath) != startStamp)
            {
                stored = false;
                return snapshot with { WasStored = false };
            }

            if (!IsAncestorChainConsistentCore(normalizedPath, folderId, showDocs))
            {
                stored = false;
                return snapshot with { WasStored = false };
            }

            HashSet<string>? evictedDirs = null;
            HashSet<string>? evictedSubtrees = null;
            List<string>? evictedSubtreePaths = null;
            foreach (var child in resolved)
            {
                var childPath = DriveNameCodec.CombinePath(normalizedPath, child.WindowsName);
                if (_idToPath.TryGetValue(child.Item.Id, out var prevPath)
                    && !string.Equals(prevPath, childPath, StringComparison.OrdinalIgnoreCase))
                {
                    var prevParent = DriveNameCodec.ParentPath(prevPath);
                    if (!string.Equals(prevParent, normalizedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _dirCache.TryRemove(prevParent, out _);
                        evictedDirs ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        evictedDirs.Add(prevParent);
                    }

                    if (Index.Entries.TryGetValue(prevPath, out var stalePrev)
                        && string.Equals(stalePrev.ObjectId, child.Item.Id, StringComparison.Ordinal))
                    {
                        Index.Entries.TryRemove(new KeyValuePair<string, VaultEntry>(prevPath, stalePrev));
                    }

                    if (child.Item.IsFolder && prevPath.Length > 0)
                    {
                        var normalizedInsidePrev = string.Equals(prevPath, normalizedPath, StringComparison.OrdinalIgnoreCase)
                            || DriveNameCodec.IsInside(normalizedPath, prevPath);
                        if (!normalizedInsidePrev)
                        {
                            _dirCache.TryRemove(prevPath, out _);
                            evictedSubtrees ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            evictedSubtrees.Add(prevPath);
                        }
                        foreach (var key in _dirCache.Keys.Where(k =>
                            DriveNameCodec.IsInside(k, prevPath)
                            && !string.Equals(k, normalizedPath, StringComparison.OrdinalIgnoreCase)
                            && !DriveNameCodec.IsInside(normalizedPath, k)).ToArray())
                        {
                            _dirCache.TryRemove(key, out _);
                            if (normalizedInsidePrev)
                            {
                                evictedSubtrees ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                evictedSubtrees.Add(key);
                            }
                        }
                        foreach (var key in Index.Entries.Keys.Where(k =>
                            DriveNameCodec.IsInside(k, prevPath)
                            && !string.Equals(k, normalizedPath, StringComparison.OrdinalIgnoreCase)
                            && !DriveNameCodec.IsInside(normalizedPath, k)).ToArray())
                        {
                            Index.Entries.TryRemove(key, out _);
                        }
                        evictedSubtreePaths ??= [];
                        evictedSubtreePaths.Add(prevPath);
                    }
                }
            }

            _idToPath[folderId] = normalizedPath;
            foreach (var child in resolved)
            {
                var childPath = DriveNameCodec.CombinePath(normalizedPath, child.WindowsName);
                var hasOldDir = _dirCache.TryGetValue(childPath, out var oldSubSnap);
                var hasOldEntry = Index.Entries.TryGetValue(childPath, out var oldIndexEntry);
                if ((hasOldDir && !string.Equals(oldSubSnap!.FolderId, child.Item.Id, StringComparison.Ordinal))
                    || (hasOldEntry && !string.Equals(oldIndexEntry!.ObjectId, child.Item.Id, StringComparison.Ordinal)))
                {
                    EvictSubtreeForSnapshotCore(
                        childPath,
                        hasOldEntry && !string.Equals(oldIndexEntry!.ObjectId, child.Item.Id, StringComparison.Ordinal) ? oldIndexEntry.ObjectId : null,
                        hasOldDir && !string.Equals(oldSubSnap!.FolderId, child.Item.Id, StringComparison.Ordinal) ? oldSubSnap.FolderId : null,
                        ref evictedSubtrees,
                        ref evictedSubtreePaths);
                }
                _idToPath[child.Item.Id] = childPath;
                Index.Entries[childPath] = ToVaultEntry(childPath, child);
            }

            foreach (var existing in Index.Entries.Keys.Where(k =>
                DriveNameCodec.ParentPath(k).Equals(normalizedPath, StringComparison.OrdinalIgnoreCase) && !foundPaths.Contains(k)).ToArray())
            {
                if (Index.Entries.TryRemove(existing, out var removedEntry))
                {
                    var hasCachedDir = _dirCache.TryGetValue(existing, out var removedDirSnap);
                    if (removedEntry.IsDirectory
                        || hasCachedDir
                        || _dirCache.Keys.Any(k => DriveNameCodec.IsInside(k, existing))
                        || Index.Entries.Keys.Any(k => DriveNameCodec.IsInside(k, existing)))
                    {
                        EvictSubtreeForSnapshotCore(existing, removedEntry.ObjectId, removedDirSnap?.FolderId, ref evictedSubtrees, ref evictedSubtreePaths);
                    }
                    else if (!string.IsNullOrEmpty(removedEntry.ObjectId)
                        && _idToPath.TryGetValue(removedEntry.ObjectId, out var mapped)
                        && string.Equals(mapped, existing, StringComparison.OrdinalIgnoreCase))
                    {
                        _idToPath.TryRemove(new KeyValuePair<string, string>(removedEntry.ObjectId, mapped));
                    }
                }
            }

            foreach (var existingDir in _dirCache.Keys.Where(k =>
                k.Length > 0
                && DriveNameCodec.ParentPath(k).Equals(normalizedPath, StringComparison.OrdinalIgnoreCase)
                && !foundPaths.Contains(k)).ToArray())
            {
                EvictSubtreeForSnapshotCore(existingDir, null, null, ref evictedSubtrees, ref evictedSubtreePaths);
            }

            if (evictedSubtreePaths is not null)
            {
                foreach (var pair in _idToPath.ToArray())
                {
                    if (string.Equals(pair.Key, folderId, StringComparison.Ordinal)
                        || string.Equals(pair.Value, normalizedPath, StringComparison.OrdinalIgnoreCase)
                        || DriveNameCodec.IsInside(normalizedPath, pair.Value))
                    {
                        continue;
                    }
                    foreach (var prevFolder in evictedSubtreePaths)
                    {
                        if (DriveNameCodec.IsInside(pair.Value, prevFolder))
                        {
                            _idToPath.TryRemove(pair);
                            break;
                        }
                    }
                }
            }

            _dirCache[normalizedPath] = snapshot;
            if (resolved.Count == 0)
            {
                _pinnedNamesByFolder.Remove(folderId);
            }
            else
            {
                var updatedPins = new Dictionary<string, (string RawDriveName, string WindowsName)>(resolved.Count, StringComparer.Ordinal);
                foreach (var child in resolved)
                    updatedPins[child.Item.Id] = (child.Item.Name, child.WindowsName);
                _pinnedNamesByFolder[folderId] = updatedPins;
            }

            if (evictedSubtrees is not null)
            {
                foreach (var evicted in evictedSubtrees)
                    BumpSubtreeGenerationCore(evicted);
            }

            if (evictedDirs is not null)
            {
                if (deferredDirBumps is not null)
                {
                    foreach (var evicted in evictedDirs)
                        deferredDirBumps.Add(evicted);
                }
                else
                {
                    foreach (var evicted in evictedDirs)
                    {
                        BumpDirectoryGenerationCore(evicted);
                        _dirCache.TryRemove(evicted, out _);
                    }
                }
            }

            stored = true;
            return snapshot;
        }
    }

    private bool IsAncestorChainConsistentCore(string normalizedPath, string folderId, bool showDocs)
    {
        var checkPath = normalizedPath;
        var expectedChildId = (string?)folderId;
        while (checkPath.Length > 0)
        {
            var parentPath = DriveNameCodec.ParentPath(checkPath);
            var leafName = DriveNameCodec.LeafName(checkPath);
            if (_dirCache.TryGetValue(parentPath, out var cachedParent)
                && cachedParent.ShowGoogleDocsShortcuts == showDocs)
            {
                if (!cachedParent.ByWindowsName.TryGetValue(leafName, out var parentChild)
                    || !parentChild.Item.IsFolder
                    || (expectedChildId is not null && !string.Equals(parentChild.Item.Id, expectedChildId, StringComparison.Ordinal)))
                {
                    return false;
                }
                expectedChildId = cachedParent.FolderId;
            }
            else
            {
                expectedChildId = null;
            }
            checkPath = parentPath;
        }
        return true;
    }

    private bool IsParentConfirmedInCacheCore(string normalizedPath, string folderId, bool showDocs)
    {
        if (normalizedPath.Length == 0)
            return string.Equals(Volatile.Read(ref _canonicalRootId), folderId, StringComparison.Ordinal);

        var parentPath = DriveNameCodec.ParentPath(normalizedPath);
        var leafName = DriveNameCodec.LeafName(normalizedPath);
        return _dirCache.TryGetValue(parentPath, out var cachedParent)
            && cachedParent.ShowGoogleDocsShortcuts == showDocs
            && cachedParent.ByWindowsName.TryGetValue(leafName, out var parentChild)
            && parentChild.Item.IsFolder
            && string.Equals(parentChild.Item.Id, folderId, StringComparison.Ordinal)
            && IsAncestorChainConsistentCore(normalizedPath, folderId, showDocs);
    }

    private void EvictSubtreeForSnapshotCore(
        string subtreePath,
        string? oldObjectId,
        string? oldFolderId,
        ref HashSet<string>? evictedSubtrees,
        ref List<string>? evictedSubtreePaths)
    {
        if (_dirCache.TryRemove(subtreePath, out var removedSnap) && !string.IsNullOrEmpty(removedSnap.FolderId))
        {
            if (_idToPath.TryGetValue(removedSnap.FolderId, out var mapped)
                && string.Equals(mapped, subtreePath, StringComparison.OrdinalIgnoreCase))
            {
                _idToPath.TryRemove(new KeyValuePair<string, string>(removedSnap.FolderId, mapped));
            }
        }
        evictedSubtrees ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        evictedSubtrees.Add(subtreePath);

        foreach (var key in _dirCache.Keys.Where(k => DriveNameCodec.IsInside(k, subtreePath)).ToArray())
        {
            if (_dirCache.TryRemove(key, out var descSnap) && !string.IsNullOrEmpty(descSnap.FolderId))
            {
                if (_idToPath.TryGetValue(descSnap.FolderId, out var mapped)
                    && string.Equals(mapped, key, StringComparison.OrdinalIgnoreCase))
                {
                    _idToPath.TryRemove(new KeyValuePair<string, string>(descSnap.FolderId, mapped));
                }
            }
        }

        foreach (var key in Index.Entries.Keys.Where(k => DriveNameCodec.IsInside(k, subtreePath)).ToArray())
        {
            Index.Entries.TryRemove(key, out _);
        }

        if (!string.IsNullOrEmpty(oldObjectId)
            && _idToPath.TryGetValue(oldObjectId, out var oldObjMapped)
            && string.Equals(oldObjMapped, subtreePath, StringComparison.OrdinalIgnoreCase))
        {
            _idToPath.TryRemove(new KeyValuePair<string, string>(oldObjectId, oldObjMapped));
        }

        if (!string.IsNullOrEmpty(oldFolderId)
            && !string.Equals(oldFolderId, oldObjectId, StringComparison.Ordinal)
            && _idToPath.TryGetValue(oldFolderId, out var oldFldMapped)
            && string.Equals(oldFldMapped, subtreePath, StringComparison.OrdinalIgnoreCase))
        {
            _idToPath.TryRemove(new KeyValuePair<string, string>(oldFolderId, oldFldMapped));
        }

        evictedSubtreePaths ??= [];
        evictedSubtreePaths.Add(subtreePath);
    }

    private static string BaseWindowsNameFor(ResolvedDriveChild child)
    {
        var rawBase = string.IsNullOrEmpty(child.Item.Name)
            ? "Untitled_" + child.Item.Id[..Math.Min(8, child.Item.Id.Length)]
            : DriveNameCodec.ToWindowsName(child.Item.Name);
        if (!rawBase.IsNormalized(NormalizationForm.FormC))
            rawBase = rawBase.Normalize(NormalizationForm.FormC);
        return child.IsGoogleDocShortcut ? rawBase + ".url" : rawBase;
    }

    /// <summary>
    /// Verifies that <paramref name="live"/> still corresponds to <paramref name="expectedWindowsLeaf"/>
    /// (either its clean base Windows name, its session-pinned disambiguated name with unchanged raw Drive name,
    /// or its deterministic <c>(~&lt;idPrefix&gt;)</c> disambiguated form), preventing silent overwrite or deletion
    /// after an in-folder rename by a collaborator (e.g. <c>draft.txt</c> -&gt; <c>FINAL_SPEC.txt</c>).
    /// </summary>
    private bool MatchesWindowsLeafOrDisambiguation(DriveItem live, string expectedWindowsLeaf)
    {
        if (string.IsNullOrEmpty(expectedWindowsLeaf)) return false;
        var leafNfc = expectedWindowsLeaf.IsNormalized(NormalizationForm.FormC)
            ? expectedWindowsLeaf
            : expectedWindowsLeaf.Normalize(NormalizationForm.FormC);

        var isDoc = !live.IsFolder && DriveNameCodec.IsGoogleWorkspaceDoc(live.MimeType);
        var rawBase = string.IsNullOrEmpty(live.Name)
            ? "Untitled_" + live.Id[..Math.Min(8, live.Id.Length)]
            : DriveNameCodec.ToWindowsName(live.Name);
        if (!rawBase.IsNormalized(NormalizationForm.FormC))
            rawBase = rawBase.Normalize(NormalizationForm.FormC);
        var liveBase = isDoc ? rawBase + ".url" : rawBase;

        if (string.Equals(liveBase, leafNfc, StringComparison.OrdinalIgnoreCase))
            return true;

        if (live.ParentId is { Length: > 0 } parentId)
        {
            lock (_cacheGate)
            {
                if (_pinnedNamesByFolder.TryGetValue(parentId, out var pins)
                    && pins.TryGetValue(live.Id, out var pin)
                    && string.Equals(pin.RawDriveName, live.Name, StringComparison.Ordinal)
                    && string.Equals(pin.WindowsName, leafNfc, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // Check deterministic disambiguation syntax: "{stem} (~{idPrefix}[ -counter]){ext}" (or "(~{idPrefix}){ext}").
        var marker = leafNfc.LastIndexOf("(~", StringComparison.Ordinal);
        if (marker < 0) return false;
        var closeParen = leafNfc.IndexOf(')', marker + 2);
        if (closeParen <= marker + 2) return false;
        var tagSpan = leafNfc.AsSpan(marker + 2, closeParen - (marker + 2));
        var idSpan = live.Id.AsSpan();
        var tagMatchesId = false;
        if (tagSpan.Length <= idSpan.Length && idSpan.StartsWith(tagSpan, StringComparison.Ordinal))
        {
            tagMatchesId = tagSpan.Length >= Math.Min(8, idSpan.Length);
        }
        else if (tagSpan.LastIndexOf('-') is var dash and > 0)
        {
            var idPart = tagSpan[..dash];
            var numPart = tagSpan[(dash + 1)..];
            tagMatchesId = idPart.Length > 0 && idSpan.StartsWith(idPart, StringComparison.Ordinal) && int.TryParse(numPart, out _);
        }
        if (!tagMatchesId) return false;

        var stemPart = marker > 0 && leafNfc[marker - 1] == ' ' ? leafNfc[..(marker - 1)] : leafNfc[..marker];
        var tailPart = leafNfc[(closeParen + 1)..];
        if (stemPart.Length > 0 && !liveBase.StartsWith(stemPart, StringComparison.OrdinalIgnoreCase))
            return false;
        if (tailPart.Length > 0 && !liveBase.EndsWith(tailPart, StringComparison.OrdinalIgnoreCase))
            return false;
        return stemPart.Length > 0 || liveBase.Length > DriveNameCodec.MaxWindowsNameLength;
    }

    internal async Task<ResolvedPath?> ResolvePathAsync(string path, CancellationToken cancellationToken, bool refreshLeaf = false, bool refreshAll = false)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (normalized.Length == 0) return null;

        var segments = normalized.Split('/');
        if (segments.Length > DriveNameCodec.MaxDepth)
            throw new PathTooLongException();

        var currentFolderId = await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
        var currentPath = "";
        PathStamp? currentStamp = null;

        for (var i = 0; i < segments.Length; i++)
        {
            var isLeaf = i == segments.Length - 1;
            var snapshot = await GetDirectorySnapshotAsync(
                currentFolderId,
                currentPath,
                forceRefresh: refreshAll || (refreshLeaf && isLeaf),
                cancellationToken,
                expectedStamp: currentStamp).ConfigureAwait(false);
            if (!snapshot.ByWindowsName.TryGetValue(segments[i], out var child))
            {
                if (!refreshAll && refreshLeaf && !isLeaf)
                {
                    snapshot = await GetDirectorySnapshotAsync(
                        currentFolderId,
                        currentPath,
                        forceRefresh: true,
                        cancellationToken,
                        expectedStamp: currentStamp).ConfigureAwait(false);
                    snapshot.ByWindowsName.TryGetValue(segments[i], out child);
                }
                if (child is null) return null;
            }

            var childPath = DriveNameCodec.CombinePath(currentPath, child.WindowsName);
            PathStamp childStamp;
            lock (_cacheGate)
            {
                var parentValid = snapshot.WasStored
                    && (currentStamp is null || CapturePathStampCore(currentPath) == currentStamp.Value)
                    && (!child.Item.IsFolder || IsAncestorChainConsistentCore(childPath, child.Item.Id, snapshot.ShowGoogleDocsShortcuts));
                childStamp = parentValid ? CapturePathStampCore(childPath) : new PathStamp(-1L, -1L, -1L);
            }

            if (isLeaf)
                return new ResolvedPath(childPath, currentFolderId, currentPath, child, childStamp);

            if (!child.Item.IsFolder) return null;
            currentFolderId = child.Item.Id;
            currentPath = childPath;
            currentStamp = childStamp;
        }

        return null;
    }

    internal async Task<string?> ResolveDirectoryIdAsync(string directory, CancellationToken cancellationToken, bool refresh = false)
    {
        var normalized = DriveNameCodec.NormalizePath(directory);
        if (normalized.Length == 0)
            return await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);

        var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: refresh).ConfigureAwait(false);
        return resolved is { Child.Item.IsFolder: true } ? resolved.Child.Item.Id : null;
    }

    internal async Task<VaultEntry?> ResolveEntryAsync(string path, CancellationToken cancellationToken, bool refresh = false)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (normalized.Length == 0) return null;
        var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: refresh).ConfigureAwait(false);
        return resolved is null ? null : ToVaultEntry(resolved.CanonicalPath, resolved.Child);
    }

    internal VaultEntry? TryGetEntryById(string? objectId)
    {
        if (string.IsNullOrEmpty(objectId)) return null;
        lock (_cacheGate)
        {
            if (_idToPath.TryGetValue(objectId, out var mappedPath)
                && Index.Entries.TryGetValue(mappedPath, out var entry)
                && string.Equals(entry.ObjectId, objectId, StringComparison.Ordinal))
            {
                return entry;
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- Listings

    public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) =>
        ListChildrenCoreAsync(directory, forceRefresh: false, cancellationToken);

    public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) =>
        ListChildrenCoreAsync(directory, forceRefresh: true, cancellationToken);

    private async Task<IReadOnlyList<VaultEntry>> ListChildrenCoreAsync(string directory, bool forceRefresh, CancellationToken cancellationToken)
    {
        var normalized = DriveNameCodec.NormalizePath(directory);
        string folderId;
        string canonicalDir;
        PathStamp? expectedStamp = null;

        if (normalized.Length == 0)
        {
            folderId = await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
            canonicalDir = "";
        }
        else
        {
            var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: forceRefresh).ConfigureAwait(false);
            if (resolved is not { Child.Item.IsFolder: true })
            {
                DropSubtreeCaches(normalized);
                return [];
            }
            folderId = resolved.Child.Item.Id;
            canonicalDir = resolved.CanonicalPath;
            expectedStamp = resolved.Stamp;
        }

        var snapshot = await GetDirectorySnapshotAsync(folderId, canonicalDir, forceRefresh, cancellationToken, expectedStamp).ConfigureAwait(false);
        var entries = new List<VaultEntry>(snapshot.Children.Count);
        foreach (var child in snapshot.Children)
        {
            var childPath = DriveNameCodec.CombinePath(canonicalDir, child.WindowsName);
            entries.Add(ToVaultEntry(childPath, child));
        }
        return entries;
    }

    // ---------------------------------------------------------------- Reads

    public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) =>
        OpenReadAsync(vaultPath, expectedSize, expectedVersion: null, cancellationToken);

    public async Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        var resolvedFromRefresh = false;
        var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: false).ConfigureAwait(false);
        if (resolved is null)
        {
            resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            resolvedFromRefresh = true;
        }

        if (resolved is null || resolved.Child.Item.IsFolder)
            throw new StorageFileChangedException(normalized);

        if (resolved.Child.IsGoogleDocShortcut)
        {
            var bytes = resolved.Child.ShortcutBytes!;
            var token = VersionToken(resolved.Child.Item);
            if (bytes.Length != expectedSize
                || (!string.IsNullOrEmpty(expectedVersion) && !string.Equals(token, expectedVersion, StringComparison.Ordinal)))
            {
                throw new StorageFileChangedException(resolved.CanonicalPath);
            }
            return new VaultReadHandle((offset, destination, _) =>
            {
                if (offset < 0 || offset >= bytes.Length || destination.Length == 0)
                    return Task.FromResult(0);
                var count = (int)Math.Min(destination.Length, bytes.Length - offset);
                bytes.AsSpan((int)offset, count).CopyTo(destination.Span);
                return Task.FromResult(count);
            });
        }

        var live = await _api.GetAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
        if (live is null || live.IsFolder
            || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal)
            || !string.Equals(live.Name, resolved.Child.Item.Name, StringComparison.Ordinal))
        {
            lock (_cacheGate)
            {
                InvalidateDirectoryCore(resolved.ParentPath);
                Index.Entries.TryRemove(resolved.CanonicalPath, out _);
            }
            if (resolvedFromRefresh)
                throw new StorageFileChangedException(resolved.CanonicalPath);

            resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is null || resolved.Child.Item.IsFolder || resolved.Child.IsGoogleDocShortcut)
                throw new StorageFileChangedException(normalized);

            live = await _api.GetAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (live is null || live.IsFolder
                || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal)
                || !string.Equals(live.Name, resolved.Child.Item.Name, StringComparison.Ordinal))
                throw new StorageFileChangedException(resolved.CanonicalPath);
        }

        if (live.Size != expectedSize)
            throw new StorageFileChangedException(resolved.CanonicalPath);
        if (!string.IsNullOrEmpty(expectedVersion) && !string.Equals(VersionToken(live), expectedVersion, StringComparison.Ordinal))
            throw new StorageFileChangedException(resolved.CanonicalPath);

        var session = new PassthroughReadSession(_api, live, resolved.CanonicalPath);
        return new VaultReadHandle(session.ReadAsync, session);
    }

    public async Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        var resolvedFromRefresh = false;
        var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: false).ConfigureAwait(false);
        if (resolved is null)
        {
            resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            resolvedFromRefresh = true;
        }
        if (resolved is null || resolved.Child.Item.IsFolder)
            throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);

        if (resolved.Child.IsGoogleDocShortcut)
        {
            var bytes = resolved.Child.ShortcutBytes!;
            if (offset < 0 || offset >= bytes.Length || destination.Length == 0) return 0;
            var count = (int)Math.Min(destination.Length, bytes.Length - offset);
            bytes.AsSpan((int)offset, count).CopyTo(destination.Span);
            return count;
        }

        var live = await _api.GetAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
        if (live is null || live.IsFolder
            || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal)
            || !string.Equals(live.Name, resolved.Child.Item.Name, StringComparison.Ordinal))
        {
            lock (_cacheGate)
            {
                InvalidateDirectoryCore(resolved.ParentPath);
                Index.Entries.TryRemove(resolved.CanonicalPath, out _);
            }
            if (resolvedFromRefresh)
                throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);

            resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is null || resolved.Child.Item.IsFolder)
                throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
            if (resolved.Child.IsGoogleDocShortcut)
            {
                var bytes = resolved.Child.ShortcutBytes!;
                if (offset < 0 || offset >= bytes.Length || destination.Length == 0) return 0;
                var count = (int)Math.Min(destination.Length, bytes.Length - offset);
                bytes.AsSpan((int)offset, count).CopyTo(destination.Span);
                return count;
            }
            live = await _api.GetAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (live is null || live.IsFolder
                || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal)
                || !string.Equals(live.Name, resolved.Child.Item.Name, StringComparison.Ordinal))
                throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
        }

        if (offset < 0 || offset >= live.Size || destination.Length == 0) return 0;
        using var session = new PassthroughReadSession(_api, live, resolved.CanonicalPath);
        return await session.ReadAsync(offset, destination, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        var resolvedFromRefresh = false;
        var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: false).ConfigureAwait(false);
        if (resolved is null)
        {
            resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            resolvedFromRefresh = true;
        }
        if (resolved is null || resolved.Child.Item.IsFolder)
            throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);

        if (resolved.Child.IsGoogleDocShortcut)
        {
            await destination.WriteAsync(resolved.Child.ShortcutBytes!, cancellationToken).ConfigureAwait(false);
            return;
        }

        var live = await _api.GetAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
        if (live is null || live.IsFolder
            || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal)
            || !string.Equals(live.Name, resolved.Child.Item.Name, StringComparison.Ordinal))
        {
            lock (_cacheGate)
            {
                InvalidateDirectoryCore(resolved.ParentPath);
                Index.Entries.TryRemove(resolved.CanonicalPath, out _);
            }
            if (resolvedFromRefresh)
                throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);

            resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is null || resolved.Child.Item.IsFolder)
                throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
            if (resolved.Child.IsGoogleDocShortcut)
            {
                await destination.WriteAsync(resolved.Child.ShortcutBytes!, cancellationToken).ConfigureAwait(false);
                return;
            }
            live = await _api.GetAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (live is null || live.IsFolder
                || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal)
                || !string.Equals(live.Name, resolved.Child.Item.Name, StringComparison.Ordinal))
                throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
        }
        if (live.Size == 0) return;

        using var session = new PassthroughReadSession(_api, live, resolved.CanonicalPath);
        var buffer = new byte[(int)Math.Min(CopyBufferSize, live.Size)];
        long offset = 0;
        while (offset < live.Size)
        {
            var toRead = (int)Math.Min(buffer.Length, live.Size - offset);
            var read = await session.ReadAsync(offset, buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new StorageFileChangedException(resolved.CanonicalPath);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            offset += read;
        }
    }

    private sealed class PassthroughReadSession(DriveApi api, DriveItem openedItem, string vaultPath) : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly string _fileId = openedItem.Id;
        private readonly long _fileSize = openedItem.Size;
        private readonly string? _openedMd5 = openedItem.Md5Checksum;
        private readonly long? _openedVersion = openedItem.Version;
        private readonly DateTime _openedModifiedUtc = openedItem.ModifiedUtc;
        private string? _revisionId = openedItem.HeadRevisionId;
        private byte[]? _buffer;
        private long _bufStart = -1;
        private int _bufLen;
        private int _disposed;

        public async Task<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (destination.Length == 0 || offset >= _fileSize) return 0;

            var toRead = (int)Math.Min(destination.Length, _fileSize - offset);
            var slice = destination[..toRead];

            // Requests >= 1 MiB go directly to Drive with zero extra copy.
            if (toRead >= ReadAheadBufferSize)
                return await ReadFromDriveAsync(offset, slice, cancellationToken).ConfigureAwait(false);

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_buffer is not null && _bufStart >= 0 && offset >= _bufStart && offset + toRead <= _bufStart + _bufLen)
                {
                    _buffer.AsSpan((int)(offset - _bufStart), toRead).CopyTo(slice.Span);
                    return toRead;
                }

                var buffer = _buffer ??= new byte[ReadAheadBufferSize];
                var fetchLen = (int)Math.Min(ReadAheadBufferSize, _fileSize - offset);
                _bufStart = -1;
                _bufLen = 0;
                var fetched = await ReadFromDriveAsync(offset, buffer.AsMemory(0, fetchLen), cancellationToken).ConfigureAwait(false);
                if (fetched < toRead)
                    throw new StorageFileChangedException(vaultPath);

                _bufStart = offset;
                _bufLen = fetched;
                buffer.AsSpan(0, toRead).CopyTo(slice.Span);
                return toRead;
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task VerifyLiveUnchangedAsync(CancellationToken cancellationToken, Exception? cause = null)
        {
            var live = await api.GetAsync(_fileId, cancellationToken).ConfigureAwait(false);
            var changed = live is null || live.Trashed || live.IsFolder || live.Size != _fileSize;
            if (!changed)
            {
                if (_openedMd5 is { Length: > 0 })
                    changed = !string.Equals(live!.Md5Checksum, _openedMd5, StringComparison.OrdinalIgnoreCase);
                else if (_openedVersion is not null)
                    changed = live!.Version != _openedVersion;
                else
                    changed = live!.ModifiedUtc != _openedModifiedUtc;
            }

            if (changed)
            {
                throw cause is null
                    ? new StorageFileChangedException(vaultPath)
                    : new StorageFileChangedException(vaultPath, cause);
            }
        }

        private async Task<int> ReadFromDriveAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            var rev = Volatile.Read(ref _revisionId);
            try
            {
                var read = await api.ReadAsync(_fileId, offset, destination, cancellationToken, expectedSize: _fileSize, revisionId: rev).ConfigureAwait(false);
                if (read < destination.Length)
                    throw new StorageFileChangedException(vaultPath);
                if (rev is null)
                    await VerifyLiveUnchangedAsync(cancellationToken).ConfigureAwait(false);
                return read;
            }
            catch (DriveItemChangedException error)
            {
                throw new StorageFileChangedException(vaultPath, error);
            }
            catch (DriveApiException error) when (rev is not null && error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                // Shared viewers may not have permission to read /revisions/{rev}. Verify the live item is unchanged before falling back.
                await VerifyLiveUnchangedAsync(cancellationToken, error).ConfigureAwait(false);

                Volatile.Write(ref _revisionId, null);
                try
                {
                    var read = await api.ReadAsync(_fileId, offset, destination, cancellationToken, expectedSize: _fileSize, revisionId: null).ConfigureAwait(false);
                    if (read < destination.Length)
                        throw new StorageFileChangedException(vaultPath);
                    await VerifyLiveUnchangedAsync(cancellationToken).ConfigureAwait(false);
                    return read;
                }
                catch (DriveItemChangedException retryError)
                {
                    throw new StorageFileChangedException(vaultPath, retryError);
                }
                catch (DriveApiException retryError) when (retryError.StatusCode == HttpStatusCode.NotFound)
                {
                    throw new StorageFileChangedException(vaultPath, retryError);
                }
            }
            catch (DriveApiException error) when (error.StatusCode == HttpStatusCode.NotFound)
            {
                throw new StorageFileChangedException(vaultPath, error);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _buffer = null;
            _bufStart = -1;
            _bufLen = 0;
        }
    }

    // ---------------------------------------------------------------- Writes

    public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) =>
        PutEntryCoreAsync(vaultPath, plaintext, expected: null, createOnly: false, modifiedUtc: null, cancellationToken);

    public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) =>
        PutEntryCoreAsync(vaultPath, plaintext, expected, createOnly: expected is null, modifiedUtc: null, cancellationToken);

    public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) =>
        PutEntryCoreAsync(vaultPath, plaintext, expected, createOnly: expected is null, modifiedUtc, cancellationToken);

    public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken, string? expectedParentFolderId) =>
        PutEntryCoreAsync(vaultPath, plaintext, expected, createOnly: expected is null, modifiedUtc, cancellationToken, expectedParentFolderId);

    public async Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) =>
        await PutEntryCoreAsync(vaultPath, plaintext, expected, createOnly: expected is null, modifiedUtc, cancellationToken).ConfigureAwait(false);

    public async Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken, string? expectedParentFolderId) =>
        await PutEntryCoreAsync(vaultPath, plaintext, expected, createOnly: expected is null, modifiedUtc, cancellationToken, expectedParentFolderId).ConfigureAwait(false);

    private static void EnsureCanonicalWindowsName(string leafName)
    {
        if (!DriveNameCodec.IsCanonicalWindowsName(leafName))
            throw new ArgumentException($"Non-canonical Windows filename: '{leafName}'", nameof(leafName));
    }

    internal Task<VaultEntry> PutEntryInternalAsync(
        string vaultPath,
        Stream plaintext,
        VaultEntry? expected,
        bool createOnly,
        DateTime? modifiedUtc,
        CancellationToken cancellationToken,
        string? expectedParentFolderId = null) =>
        PutEntryCoreAsync(vaultPath, plaintext, expected, createOnly, modifiedUtc, cancellationToken, expectedParentFolderId);

    private async Task<PathWriteGateLease> AcquirePathWriteGateAsync(string parentFolderId, string leafName, CancellationToken cancellationToken)
    {
        var key = (parentFolderId, leafName);
        PathWriteGate gate;
        lock (_pathWriteGatesLock)
        {
            if (!_pathWriteGates.TryGetValue(key, out gate!))
            {
                gate = new PathWriteGate();
                _pathWriteGates[key] = gate;
            }
            gate.RefCount++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleasePathWriteGate(key, gate, releaseSemaphore: false);
            throw;
        }

        return new PathWriteGateLease(this, key, gate);
    }

    private void ReleasePathWriteGate((string ParentFolderId, string LeafName) key, PathWriteGate gate, bool releaseSemaphore)
    {
        if (releaseSemaphore)
            gate.Semaphore.Release();

        var shouldDispose = false;
        lock (_pathWriteGatesLock)
        {
            if (--gate.RefCount == 0)
            {
                if (_pathWriteGates.TryGetValue(key, out var current) && ReferenceEquals(current, gate))
                    _pathWriteGates.Remove(key);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
            gate.Semaphore.Dispose();
    }

    private async Task<(string FolderId, string CanonicalPath)> ResolveOrEnsureParentAsync(
        string parentPath,
        string? expectedParentFolderId,
        CancellationToken cancellationToken)
    {
        if (expectedParentFolderId is null)
            return await EnsureDirectoryCoreAsync(parentPath, cancellationToken).ConfigureAwait(false);

        if (parentPath.Length == 0)
        {
            var rootId = await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(rootId, expectedParentFolderId, StringComparison.Ordinal))
                throw new DirectoryReplacedException(parentPath);
            return (rootId, "");
        }

        var resolved = await ResolvePathAsync(parentPath, cancellationToken, refreshAll: true).ConfigureAwait(false);
        if (resolved is not { Child.Item.IsFolder: true }
            || !string.Equals(resolved.Child.Item.Id, expectedParentFolderId, StringComparison.Ordinal))
        {
            throw new DirectoryReplacedException(parentPath);
        }

        return (resolved.Child.Item.Id, resolved.CanonicalPath);
    }

    private async Task<string?> ResolveCurrentParentPathAfterUploadAsync(
        string parentFolderId,
        CancellationToken cancellationToken)
    {
        var rootId = await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
        if (string.Equals(parentFolderId, rootId, StringComparison.Ordinal))
            return "";

        var chain = new List<DriveItem>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var currentId = parentFolderId;
        while (!string.Equals(currentId, rootId, StringComparison.Ordinal))
        {
            if (chain.Count >= DriveNameCodec.MaxDepth || !visited.Add(currentId))
                return null;

            var live = await _api.GetIncludingTrashAsync(currentId, cancellationToken).ConfigureAwait(false);
            if (live is null || live.Trashed || !live.IsFolder || string.IsNullOrEmpty(live.ParentId))
                return null;

            chain.Add(live);
            currentId = live.ParentId;
        }

        chain.Reverse();

        var walkFolderId = rootId;
        var walkPath = "";
        foreach (var segmentItem in chain)
        {
            var liveSnap = await GetDirectorySnapshotAsync(walkFolderId, walkPath, forceRefresh: true, cancellationToken).ConfigureAwait(false);
            ResolvedDriveChild? matched = null;
            foreach (var child in liveSnap.Children)
            {
                if (string.Equals(child.Item.Id, segmentItem.Id, StringComparison.Ordinal))
                {
                    matched = child;
                    break;
                }
            }
            if (matched is null)
                return null;

            walkPath = DriveNameCodec.CombinePath(walkPath, matched.WindowsName);
            walkFolderId = segmentItem.Id;
        }

        return walkPath;
    }

    private void DropDivergingBranchCaches(string oldParentPath, string newParentPath, string oldParentFolderId)
    {
        if (oldParentPath.Length == 0) return;

        var oldSegs = oldParentPath.Split('/');
        var newSegs = newParentPath.Length == 0 ? [] : newParentPath.Split('/');
        var diverge = 0;
        while (diverge < oldSegs.Length && diverge < newSegs.Length
            && string.Equals(oldSegs[diverge], newSegs[diverge], StringComparison.OrdinalIgnoreCase))
        {
            diverge++;
        }

        lock (_cacheGate)
        {
            if (diverge < oldSegs.Length)
            {
                var stalePrefix = string.Join('/', oldSegs, 0, diverge + 1);
                BumpSubtreeGenerationCore(stalePrefix);
                _dirCache.TryRemove(stalePrefix, out _);
                foreach (var key in _dirCache.Keys.Where(k => DriveNameCodec.IsInside(k, stalePrefix)).ToArray())
                {
                    _dirCache.TryRemove(key, out _);
                }
                foreach (var key in Index.Entries.Keys.Where(k => DriveNameCodec.IsInside(k, stalePrefix)).ToArray())
                    Index.Entries.TryRemove(key, out _);
                foreach (var pair in _idToPath.ToArray())
                {
                    if (DriveNameCodec.IsInside(pair.Value, stalePrefix))
                        _idToPath.TryRemove(pair);
                }
                return;
            }

            // oldParentPath is a strict prefix of newParentPath (e.g., folder "A" moved into another folder "A/A"):
            // if the refreshed snapshot at oldParentPath now refers to a different folder ID, drop cached grandchildren under it.
            if (_dirCache.TryGetValue(oldParentPath, out var currentAtOld)
                && !string.Equals(currentAtOld.FolderId, oldParentFolderId, StringComparison.Ordinal))
            {
                static bool IsPrefixOrEqual(string candidate, string target) =>
                    string.Equals(candidate, target, StringComparison.OrdinalIgnoreCase)
                    || DriveNameCodec.IsInside(target, candidate);

                BumpSubtreeGenerationCore(oldParentPath);
                foreach (var key in _dirCache.Keys.Where(k => DriveNameCodec.IsInside(k, oldParentPath) && !IsPrefixOrEqual(k, newParentPath)).ToArray())
                {
                    _dirCache.TryRemove(key, out _);
                }
                foreach (var key in Index.Entries.Keys.Where(k =>
                    DriveNameCodec.IsInside(k, oldParentPath)
                    && !DriveNameCodec.ParentPath(k).Equals(oldParentPath, StringComparison.OrdinalIgnoreCase)
                    && !IsPrefixOrEqual(k, newParentPath)).ToArray())
                    Index.Entries.TryRemove(key, out _);
                foreach (var pair in _idToPath.ToArray())
                {
                    if (DriveNameCodec.IsInside(pair.Value, oldParentPath)
                        && !DriveNameCodec.ParentPath(pair.Value).Equals(oldParentPath, StringComparison.OrdinalIgnoreCase)
                        && !IsPrefixOrEqual(pair.Value, newParentPath))
                        _idToPath.TryRemove(pair);
                }
            }
        }
    }

    private void PurgePostCommitStaleState(
        string canonicalParentPath,
        string preUploadPath,
        string parentFolderId,
        string actualParentId,
        string uploadedId)
    {
        var rootId = Volatile.Read(ref _canonicalRootId);
        lock (_cacheGate)
        {
            InvalidateAllListingsCore();
            if (canonicalParentPath.Length > 0)
                DropSubtreeCachesCore(canonicalParentPath.Split('/')[0]);

            foreach (var pair in Index.Entries.ToArray())
            {
                var objId = pair.Value.ObjectId;
                if (string.Equals(objId, uploadedId, StringComparison.Ordinal)
                    || (!string.Equals(actualParentId, rootId, StringComparison.Ordinal) && string.Equals(objId, actualParentId, StringComparison.Ordinal))
                    || (!string.Equals(parentFolderId, rootId, StringComparison.Ordinal) && string.Equals(objId, parentFolderId, StringComparison.Ordinal)))
                {
                    Index.Entries.TryRemove(pair);
                }
            }
            if (Index.Entries.TryGetValue(preUploadPath, out var preEntry)
                && string.Equals(preEntry.ObjectId, uploadedId, StringComparison.Ordinal))
            {
                Index.Entries.TryRemove(new KeyValuePair<string, VaultEntry>(preUploadPath, preEntry));
            }

            _idToPath.TryRemove(uploadedId, out _);
            if (!string.Equals(actualParentId, rootId, StringComparison.Ordinal))
                _idToPath.TryRemove(actualParentId, out _);
            if (!string.Equals(parentFolderId, rootId, StringComparison.Ordinal))
                _idToPath.TryRemove(parentFolderId, out _);
        }
    }

    private async Task<VaultEntry> PutEntryCoreAsync(
        string vaultPath,
        Stream plaintext,
        VaultEntry? expected,
        bool createOnly,
        DateTime? modifiedUtc,
        CancellationToken cancellationToken,
        string? expectedParentFolderId = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0)
            throw new IOException(Loc.T("ルートフォルダーには直接書き込めません。"));

        var parentPath = DriveNameCodec.ParentPath(normalized);
        var leafName = DriveNameCodec.LeafName(normalized);
        string candidateParentId;

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (candidateParentId, _) = await ResolveOrEnsureParentAsync(parentPath, expectedParentFolderId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _changeLock.Release();
        }

        using (var pathGate = await AcquirePathWriteGateAsync(candidateParentId, leafName, cancellationToken).ConfigureAwait(false))
        {
            string parentFolderId;
            string canonicalParentPath;
            ResolvedDriveChild? existingChild = null;

            await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                (parentFolderId, canonicalParentPath) = await ResolveOrEnsureParentAsync(parentPath, candidateParentId, cancellationToken).ConfigureAwait(false);
                var snapshot = await GetDirectorySnapshotAsync(parentFolderId, canonicalParentPath, forceRefresh: false, cancellationToken).ConfigureAwait(false);
                snapshot.ByWindowsName.TryGetValue(leafName, out existingChild);
                if (existingChild is not null)
                {
                    if (existingChild.Item.IsFolder)
                    {
                        if (createOnly)
                            throw new StorageConflictException(normalized, "already exists");
                        throw new IOException(Loc.F("「{0}」はフォルダーのため上書きできません。", leafName));
                    }
                    if (existingChild.IsGoogleDocShortcut)
                        throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは読み取り専用です。"));
                }
            }
            finally
            {
                _changeLock.Release();
            }

            DriveItem uploaded;
            string canonicalLeaf = existingChild?.WindowsName ?? leafName;
            await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string? existingFileId = null;
                string driveName = "";
                string? expectedRevision = null;
                DriveItem? priorItem = null;
                IReadOnlySet<string>? preExistingIds = null;

                if (createOnly)
                {
                    var liveSnapshot = await GetDirectorySnapshotAsync(parentFolderId, canonicalParentPath, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                    if (liveSnapshot.ByWindowsName.TryGetValue(leafName, out var occupant))
                    {
                        if (occupant.IsGoogleDocShortcut)
                            throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは読み取り専用です。"));
                        throw new StorageConflictException(normalized, "already exists");
                    }
                    EnsureCanonicalWindowsName(leafName);
                    driveName = DriveNameCodec.ToDriveName(leafName);
                    preExistingIds = liveSnapshot.Children.Select(c => c.Item.Id).ToHashSet(StringComparer.Ordinal);
                }
                else if (expected is not null)
                {
                    var targetId = expected.ObjectId ?? existingChild?.Item.Id;
                    if (string.IsNullOrEmpty(targetId))
                        throw new StorageConflictException(normalized, "target not found");

                    var live = await _api.GetIncludingTrashAsync(targetId, cancellationToken).ConfigureAwait(false);
                    if (live is null || live.Trashed || live.IsFolder
                        || !string.Equals(live.ParentId, parentFolderId, StringComparison.Ordinal)
                        || !MatchesWindowsLeafOrDisambiguation(live, leafName))
                    {
                        lock (_cacheGate)
                        {
                            InvalidateDirectoryCore(canonicalParentPath);
                            Index.Entries.TryRemove(normalized, out _);
                        }
                        throw new StorageConflictException(normalized, "target gone");
                    }
                    if (DriveNameCodec.IsGoogleWorkspaceDoc(live.MimeType))
                        throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは読み取り専用です。"));

                    if (!string.IsNullOrEmpty(expected.Revision)
                        && !string.Equals(VersionToken(live), expected.Revision, StringComparison.Ordinal))
                    {
                        throw new StorageConflictException(normalized, "version mismatch");
                    }

                    existingFileId = live.Id;
                    driveName = live.Name;
                    expectedRevision = expected.Revision;
                    priorItem = live;
                }
                else
                {
                    if (existingChild is not null)
                    {
                        var liveExisting = await _api.GetIncludingTrashAsync(existingChild.Item.Id, cancellationToken).ConfigureAwait(false);
                        if (liveExisting is not null && !liveExisting.Trashed && !liveExisting.IsFolder
                            && string.Equals(liveExisting.ParentId, parentFolderId, StringComparison.Ordinal)
                            && string.Equals(liveExisting.Name, existingChild.Item.Name, StringComparison.Ordinal))
                        {
                            existingFileId = liveExisting.Id;
                            driveName = liveExisting.Name;
                            priorItem = liveExisting;
                        }
                        else
                        {
                            lock (_cacheGate)
                            {
                                InvalidateDirectoryCore(canonicalParentPath);
                                Index.Entries.TryRemove(normalized, out _);
                            }
                            existingChild = null;
                        }
                    }
                    if (existingChild is null)
                    {
                        var liveSnapshot = await GetDirectorySnapshotAsync(parentFolderId, canonicalParentPath, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                        if (liveSnapshot.ByWindowsName.TryGetValue(leafName, out var liveChild))
                        {
                            if (liveChild.Item.IsFolder)
                                throw new IOException(Loc.F("「{0}」はフォルダーのため上書きできません。", leafName));
                            if (liveChild.IsGoogleDocShortcut)
                                throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは読み取り専用です。"));
                            existingFileId = liveChild.Item.Id;
                            driveName = liveChild.Item.Name;
                            canonicalLeaf = liveChild.WindowsName;
                            priorItem = liveChild.Item;
                        }
                        else
                        {
                            EnsureCanonicalWindowsName(leafName);
                            driveName = DriveNameCodec.ToDriveName(leafName);
                            preExistingIds = liveSnapshot.Children.Select(c => c.Item.Id).ToHashSet(StringComparer.Ordinal);
                        }
                    }
                }

                HashSet<string>? preUploadRevisionIds = null;
                Action<DriveItem?>? verifyBeforeRetry = null;
                Func<Task>? beforeFinalChunk = null;
                if (existingFileId is not null)
                {
                    var capturedId = existingFileId;
                    var shouldSnapshotRevisions = priorItem?.Md5Checksum is { Length: > 0 };
                    if (!string.IsNullOrEmpty(expectedRevision))
                    {
                        var capturedRev = expectedRevision;
                        var capturedParentId = parentFolderId;
                        var capturedDriveName = driveName;
                        verifyBeforeRetry = current =>
                        {
                            if (current is null || current.Trashed || current.IsFolder
                                || !string.Equals(current.ParentId, capturedParentId, StringComparison.Ordinal)
                                || !string.Equals(current.Name, capturedDriveName, StringComparison.Ordinal)
                                || !string.Equals(VersionToken(current), capturedRev, StringComparison.Ordinal))
                            {
                                throw new StorageConflictException(normalized, "changed during upload");
                            }
                        };
                    }
                    if (shouldSnapshotRevisions || verifyBeforeRetry is not null)
                    {
                        beforeFinalChunk = async () =>
                        {
                            if (shouldSnapshotRevisions && preUploadRevisionIds is null)
                            {
                                try
                                {
                                    var preRevs = await _api.ListRevisionsAsync(capturedId, cancellationToken).ConfigureAwait(false);
                                    preUploadRevisionIds = preRevs.Select(r => r.Id).Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.Ordinal);
                                }
                                catch (Exception ex) when (ex is IOException or HttpRequestException)
                                {
                                    preUploadRevisionIds = null;
                                }
                            }
                            if (verifyBeforeRetry is not null)
                            {
                                var current = await _api.GetIncludingTrashAsync(capturedId, cancellationToken).ConfigureAwait(false);
                                verifyBeforeRetry(current);
                            }
                        };
                    }
                }

                var effectiveModified = modifiedUtc ?? TryGetSourceModifiedUtc(plaintext);
                long sentLength = -1;
                string? sentMd5 = null;

                try
                {
                    if (plaintext.CanSeek)
                    {
                        var startPosition = plaintext.Position;
                        var length = plaintext.Length - startPosition;
                        uploaded = await _api.UploadAsync(
                            parentFolderId,
                            driveName,
                            length,
                            effectiveModified,
                            async dst =>
                            {
                                if (plaintext.Position != startPosition) plaintext.Position = startPosition;
                                using var hashing = new Md5CountingWriteStream(dst);
                                await plaintext.CopyToAsync(hashing, cancellationToken).ConfigureAwait(false);
                                sentLength = hashing.BytesWritten;
                                sentMd5 = hashing.ComputeHexHash();
                            },
                            cancellationToken,
                            existingFileId,
                            verifyBeforeRetry,
                            beforeFinalChunk,
                            priorItem,
                            preExistingIds).ConfigureAwait(false);
                    }
                    else
                    {
                        // Non-seekable stream: buffer up to SmallUpload + 1 bytes in RAM (0-byte local SSD).
                        using var prefix = new MemoryStream();
                        var temp = new byte[64 * 1024];
                        var limit = DriveApi.SmallUpload + 1;
                        while (prefix.Length < limit)
                        {
                            var toRead = (int)Math.Min(temp.Length, limit - prefix.Length);
                            var read = await plaintext.ReadAsync(temp.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                            if (read == 0) break;
                            prefix.Write(temp, 0, read);
                        }

                        if (prefix.Length <= DriveApi.SmallUpload)
                        {
                            var knownLength = prefix.Length;
                            uploaded = await _api.UploadAsync(
                                parentFolderId,
                                driveName,
                                knownLength,
                                effectiveModified,
                                async dst =>
                                {
                                    prefix.Position = 0;
                                    using var hashing = new Md5CountingWriteStream(dst);
                                    await prefix.CopyToAsync(hashing, cancellationToken).ConfigureAwait(false);
                                    sentLength = hashing.BytesWritten;
                                    sentMd5 = hashing.ComputeHexHash();
                                },
                                cancellationToken,
                                existingFileId,
                                verifyBeforeRetry,
                                beforeFinalChunk,
                                priorItem,
                                preExistingIds).ConfigureAwait(false);
                        }
                        else
                        {
                            uploaded = await _api.UploadAsync(
                                parentFolderId,
                                driveName,
                                length: -1,
                                effectiveModified,
                                async dst =>
                                {
                                    prefix.Position = 0;
                                    using var hashing = new Md5CountingWriteStream(dst);
                                    await prefix.CopyToAsync(hashing, cancellationToken).ConfigureAwait(false);
                                    await plaintext.CopyToAsync(hashing, cancellationToken).ConfigureAwait(false);
                                    sentLength = hashing.BytesWritten;
                                    sentMd5 = hashing.ComputeHexHash();
                                },
                                cancellationToken,
                                existingFileId,
                                verifyBeforeRetry,
                                beforeFinalChunk,
                                priorItem,
                                preExistingIds).ConfigureAwait(false);
                        }
                    }
                }
                catch (DriveApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    lock (_cacheGate)
                    {
                        if (existingFileId is null)
                        {
                            if (canonicalParentPath.Length == 0)
                                InvalidateAllListingsCore();
                            else
                            {
                                InvalidateDirectoryAndDescendantsCore(canonicalParentPath);
                                InvalidateDirectoryCore(DriveNameCodec.ParentPath(canonicalParentPath));
                            }
                        }
                        else
                        {
                            InvalidateDirectoryCore(canonicalParentPath);
                        }
                    }
                    throw new StorageItemGoneException(normalized, ex);
                }

                if (sentLength >= 0)
                {
                    var sizeMatches = uploaded.Size == sentLength;
                    var md5Matches = sentMd5 is not null
                        && uploaded.Md5Checksum is { Length: > 0 } remoteMd5
                        && string.Equals(remoteMd5, sentMd5, StringComparison.OrdinalIgnoreCase);
                    var parentMatches = string.Equals(uploaded.ParentId ?? parentFolderId, parentFolderId, StringComparison.Ordinal);
                    if (!sizeMatches || !md5Matches || !parentMatches)
                        throw new IOException(Loc.T("Google ドライブへのアップロード後の整合性確認に失敗しました（サイズ・チェックサムまたは保存先が一致しません）。"));
                }

                // Post-upload concurrent overwrite rescue: if another device committed a revision in the race window
                // between pre-commit snapshot and our PATCH landing, compute exact revision-ID set subtraction
                // R_post \ (R_pre U {r_own}) and rescue any newly introduced rival revision as a conflict copy.
                if (existingFileId is not null
                    && !uploaded.Trashed
                    && preUploadRevisionIds is not null
                    && sentMd5 is not null
                    && (priorItem?.Version is null || uploaded.Version is null || uploaded.Version > priorItem.Version + 1))
                {
                    await TryRescueOverwrittenPredecessorRevisionAsync(
                        uploaded,
                        preUploadRevisionIds,
                        sentMd5,
                        uploaded.ParentId ?? parentFolderId,
                        canonicalLeaf,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _writes.Release();
            }

            lock (_cacheGate)
            {
                InvalidateDirectoryCore(canonicalParentPath);
                if (uploaded.Trashed
                    && _idToPath.TryGetValue(parentFolderId, out var currentParentPath)
                    && !string.Equals(currentParentPath, canonicalParentPath, StringComparison.OrdinalIgnoreCase))
                {
                    InvalidateDirectoryCore(currentParentPath);
                }
            }
            if (uploaded.Trashed)
                throw new StorageItemGoneException(normalized);

            var preUploadPath = DriveNameCodec.CombinePath(canonicalParentPath, canonicalLeaf);
            var fallbackCommitted = new VaultEntry(preUploadPath, false, uploaded.Size, ToUtcOffset(uploaded.ModifiedUtc), VersionToken(uploaded), uploaded.Id);

            await _changeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var actualParentId = uploaded.ParentId ?? parentFolderId;
                try
                {
                    var effectiveParentPath = await ResolveCurrentParentPathAfterUploadAsync(actualParentId, cancellationToken).ConfigureAwait(false);
                    if (effectiveParentPath is not null)
                    {
                        if (!string.Equals(effectiveParentPath, canonicalParentPath, StringComparison.OrdinalIgnoreCase))
                            DropDivergingBranchCaches(canonicalParentPath, effectiveParentPath, parentFolderId);

                        var parentSnap = await GetDirectorySnapshotAsync(actualParentId, effectiveParentPath, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                        ResolvedDriveChild? matchedFile = null;
                        foreach (var c in parentSnap.Children)
                        {
                            if (string.Equals(c.Item.Id, uploaded.Id, StringComparison.Ordinal))
                            {
                                matchedFile = c;
                                break;
                            }
                        }

                        if (matchedFile is not null)
                        {
                            var finalPath = DriveNameCodec.CombinePath(effectiveParentPath, matchedFile.WindowsName);
                            var committed = fallbackCommitted with { Path = finalPath };
                            lock (_cacheGate)
                            {
                                if (string.Equals(VersionToken(matchedFile.Item), VersionToken(uploaded), StringComparison.Ordinal)
                                    && _dirCache.TryGetValue(effectiveParentPath, out var currentParentSnap)
                                    && string.Equals(currentParentSnap.FolderId, actualParentId, StringComparison.Ordinal)
                                    && currentParentSnap.ShowGoogleDocsShortcuts == parentSnap.ShowGoogleDocsShortcuts
                                    && currentParentSnap.ByWindowsName.TryGetValue(matchedFile.WindowsName, out var cachedMatched)
                                    && string.Equals(cachedMatched.Item.Id, uploaded.Id, StringComparison.Ordinal)
                                    && string.Equals(VersionToken(cachedMatched.Item), VersionToken(uploaded), StringComparison.Ordinal))
                                {
                                    BumpDirectoryGenerationCore(effectiveParentPath);
                                    var stamped = cachedMatched with
                                    {
                                        ConfirmedAtTick = Environment.TickCount64,
                                        ConfirmedByMutation = true
                                    };
                                    var newChildren = new List<ResolvedDriveChild>(currentParentSnap.Children.Count);
                                    foreach (var c in currentParentSnap.Children)
                                        newChildren.Add(string.Equals(c.Item.Id, uploaded.Id, StringComparison.Ordinal) ? stamped : c);
                                    var newByName = new Dictionary<string, ResolvedDriveChild>(currentParentSnap.ByWindowsName, StringComparer.OrdinalIgnoreCase);
                                    newByName[stamped.WindowsName] = stamped;
                                    _dirCache[effectiveParentPath] = currentParentSnap with
                                    {
                                        Children = newChildren,
                                        ByWindowsName = newByName
                                    };
                                }
                                if (!string.Equals(preUploadPath, finalPath, StringComparison.OrdinalIgnoreCase)
                                    && Index.Entries.TryGetValue(preUploadPath, out var stalePre)
                                    && string.Equals(stalePre.ObjectId, uploaded.Id, StringComparison.Ordinal))
                                {
                                    Index.Entries.TryRemove(new KeyValuePair<string, VaultEntry>(preUploadPath, stalePre));
                                }
                                _idToPath[uploaded.Id] = finalPath;
                                Index.Entries[finalPath] = committed;
                            }
                            return committed;
                        }
                    }

                    // Ancestor or file moved outside the mounted drive root or was trashed right after commit:
                    // wipe all cached directory listings (including root "") and purge any stale index/id mappings.
                    PurgePostCommitStaleState(canonicalParentPath, preUploadPath, parentFolderId, actualParentId, uploaded.Id);
                    return fallbackCommitted;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    // Upload ALREADY committed on Google Drive: never fail the write due to post-commit lookup errors.
                    lock (_cacheGate)
                    {
                        InvalidateAllListingsCore();
                        _idToPath[uploaded.Id] = preUploadPath;
                        Index.Entries[preUploadPath] = fallbackCommitted;
                    }
                    return fallbackCommitted;
                }
            }
            finally
            {
                _changeLock.Release();
            }
        }
    }

    private async Task TryRescueOverwrittenPredecessorRevisionAsync(
        DriveItem uploaded,
        IReadOnlySet<string> preUploadRevisionIds,
        string uploadedMd5,
        string parentFolderId,
        string canonicalLeaf,
        CancellationToken cancellationToken)
    {
        try
        {
            var revisions = await _api.ListRevisionsAsync(uploaded.Id, cancellationToken).ConfigureAwait(false);
            if (revisions.Count < 2) return;

            string? ownRevisionId = null;
            if (!string.IsNullOrEmpty(uploaded.HeadRevisionId)
                && revisions.Any(r => string.Equals(r.Id, uploaded.HeadRevisionId, StringComparison.Ordinal)))
            {
                ownRevisionId = uploaded.HeadRevisionId;
            }
            else
            {
                for (var i = revisions.Count - 1; i >= 0; i--)
                {
                    var rev = revisions[i];
                    if (!preUploadRevisionIds.Contains(rev.Id)
                        && string.Equals(rev.Md5Checksum, uploadedMd5, StringComparison.OrdinalIgnoreCase))
                    {
                        ownRevisionId = rev.Id;
                        break;
                    }
                }
            }

            var rivals = new List<DriveRevision>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var seenMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rev in revisions)
            {
                if (preUploadRevisionIds.Contains(rev.Id)) continue;
                if (ownRevisionId is not null && string.Equals(rev.Id, ownRevisionId, StringComparison.Ordinal)) continue;
                if (string.IsNullOrEmpty(rev.Md5Checksum)) continue;
                if (string.Equals(rev.Md5Checksum, uploadedMd5, StringComparison.OrdinalIgnoreCase)) continue;
                if (!seenIds.Add(rev.Id) || !seenMd5s.Add(rev.Md5Checksum)) continue;
                rivals.Add(rev);
            }

            if (rivals.Count == 0)
                return;

            var siblings = await _api.ListAsync(parentFolderId, cancellationToken).ConfigureAwait(false);
            var taken = siblings.Where(s => !s.Trashed).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var mark = Loc.F(" (競合コピー {0:yyyy-MM-dd HHmmss})", DateTime.UtcNow);

            foreach (var rival in rivals)
            {
                var conflictWinName = DriveNameCodec.AppendSuffixBeforeExtension(canonicalLeaf, mark, isFolder: false);
                var conflictDriveName = DriveNameCodec.ToDriveName(conflictWinName);
                for (var n = 2; taken.Contains(conflictDriveName); n++)
                {
                    conflictWinName = DriveNameCodec.AppendSuffixBeforeExtension(canonicalLeaf, $"{mark} ({n})", isFolder: false);
                    conflictDriveName = DriveNameCodec.ToDriveName(conflictWinName);
                }
                taken.Add(conflictDriveName);

                if (rival.Size >= 0 && rival.Size <= DriveApi.SmallUpload)
                {
                    using var ms = new MemoryStream(rival.Size > 0 ? (int)rival.Size : 0);
                    await _api.DownloadRevisionAsync(uploaded.Id, rival.Id, ms, cancellationToken).ConfigureAwait(false);
                    var length = ms.Length;
                    await _api.UploadAsync(
                        parentFolderId,
                        conflictDriveName,
                        length,
                        rival.ModifiedUtc == DateTime.MinValue ? null : rival.ModifiedUtc,
                        async dst =>
                        {
                            ms.Position = 0;
                            await ms.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _api.UploadAsync(
                        parentFolderId,
                        conflictDriveName,
                        rival.Size > 0 ? rival.Size : -1,
                        rival.ModifiedUtc == DateTime.MinValue ? null : rival.ModifiedUtc,
                        dst => _api.DownloadRevisionAsync(uploaded.Id, rival.Id, dst, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (!Cancellation.IsRequested(ex, cancellationToken))
        {
            // Best-effort rescue: ignore 403/404/unsupported revisions.list responses without failing the committed upload.
            Console.Error.WriteLine($"Predecessor revision rescue skipped: {Windows.AppLog.Describe(ex)}");
        }
    }

    private sealed class Md5CountingWriteStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private long _bytesWritten;

        public long BytesWritten => _bytesWritten;

        public string ComputeHexHash() => Convert.ToHexString(_md5.GetHashAndReset()).ToLowerInvariant();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _bytesWritten;
        public override long Position { get => _bytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            if (count > 0)
            {
                _md5.AppendData(buffer, offset, count);
                _bytesWritten += count;
            }
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            if (buffer.Length > 0)
            {
                _md5.AppendData(buffer);
                _bytesWritten += buffer.Length;
            }
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            if (count > 0)
            {
                _md5.AppendData(buffer, offset, count);
                _bytesWritten += count;
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (buffer.Length > 0)
            {
                _md5.AppendData(buffer.Span);
                _bytesWritten += buffer.Length;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _md5.Dispose();
            base.Dispose(disposing);
        }
    }

    private static DateTime? TryGetSourceModifiedUtc(Stream plaintext)
    {
        if (plaintext is not FileStream { Name: { Length: > 0 } name }) return null;
        try { return File.Exists(name) ? File.GetLastWriteTimeUtc(name) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---------------------------------------------------------------- Metadata Operations

    public async Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: false).ConfigureAwait(false)
                ?? await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is null || resolved.Child.Item.IsFolder)
                throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
            if (resolved.Child.IsGoogleDocShortcut)
                throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは読み取り専用です。"));

            var showDocs = ShowDocs();
            DirectorySnapshot? cachedParentSnap = null;
            lock (_cacheGate)
            {
                if (_dirCache.TryGetValue(resolved.ParentPath, out var snap)
                    && string.Equals(snap.FolderId, resolved.ParentFolderId, StringComparison.Ordinal)
                    && snap.ShowGoogleDocsShortcuts == showDocs)
                {
                    cachedParentSnap = snap;
                }
            }

            var canSkipPreflight = cachedParentSnap is not null
                && resolved.Child.ConfirmedByMutation
                && IsRecentlyConfirmedSingleFile(cachedParentSnap, resolved.Child)
                && (string.IsNullOrEmpty(expectedVersion)
                    || string.Equals(VersionToken(resolved.Child.Item), expectedVersion, StringComparison.Ordinal));

            DriveItem updated;
            if (canSkipPreflight)
            {
                var confirmedItem = resolved.Child.Item;
                try
                {
                    updated = await _api.SetModifiedTimeAsync(confirmedItem.Id, modifiedUtc, cancellationToken).ConfigureAwait(false);
                }
                catch (DriveApiException error) when (error.StatusCode == HttpStatusCode.NotFound)
                {
                    lock (_cacheGate)
                    {
                        InvalidateDirectoryCore(resolved.ParentPath);
                        Index.Entries.TryRemove(resolved.CanonicalPath, out _);
                    }
                    throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
                }

                if (updated.Trashed || updated.IsFolder)
                {
                    lock (_cacheGate)
                    {
                        InvalidateDirectoryCore(resolved.ParentPath);
                        Index.Entries.TryRemove(resolved.CanonicalPath, out _);
                    }
                    throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
                }
                if (!string.Equals(updated.Id, confirmedItem.Id, StringComparison.Ordinal)
                    || updated.Size != confirmedItem.Size
                    || !string.Equals(updated.Md5Checksum, confirmedItem.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    lock (_cacheGate)
                        InvalidateDirectoryCore(resolved.ParentPath);
                    throw new StorageConflictException(resolved.CanonicalPath, "version mismatch");
                }
            }
            else
            {
                var live = await _api.GetIncludingTrashAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
                if (live is null || live.Trashed || live.IsFolder)
                    throw new FileNotFoundException(Loc.T("ファイルが見つかりません。"), normalized);
                if (!string.IsNullOrEmpty(expectedVersion) && !string.Equals(VersionToken(live), expectedVersion, StringComparison.Ordinal))
                    throw new StorageConflictException(resolved.CanonicalPath, "version mismatch");

                updated = await _api.SetModifiedTimeAsync(live.Id, modifiedUtc, cancellationToken).ConfigureAwait(false);
            }

            var sameParent = string.Equals(updated.ParentId ?? resolved.ParentFolderId, resolved.ParentFolderId, StringComparison.Ordinal);
            var sameRawName = string.Equals(updated.Name, resolved.Child.Item.Name, StringComparison.Ordinal);
            if (!sameParent || !sameRawName)
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    if (updated.ParentId is { Length: > 0 } actualPid
                        && _idToPath.TryGetValue(actualPid, out var actualParentPath))
                    {
                        InvalidateDirectoryCore(actualParentPath);
                    }
                    Index.Entries.TryRemove(resolved.CanonicalPath, out _);
                    _idToPath.TryRemove(new KeyValuePair<string, string>(updated.Id, resolved.CanonicalPath));
                }
                return null;
            }

            var updatedChild = resolved.Child with
            {
                Item = updated,
                ConfirmedAtTick = Environment.TickCount64,
                ConfirmedByMutation = true
            };
            var entry = ToVaultEntry(resolved.CanonicalPath, updatedChild);
            lock (_cacheGate)
            {
                if (!resolved.Child.IsDisambiguated
                    && string.Equals(BaseWindowsNameFor(updatedChild), resolved.Child.WindowsName, StringComparison.Ordinal)
                    && _dirCache.TryGetValue(resolved.ParentPath, out var currentSnap)
                    && string.Equals(currentSnap.FolderId, resolved.ParentFolderId, StringComparison.Ordinal)
                    && currentSnap.ShowGoogleDocsShortcuts == showDocs
                    && !SnapshotHasDuplicateRisk(currentSnap)
                    && currentSnap.ByWindowsName.TryGetValue(resolved.Child.WindowsName, out var existingInSnap)
                    && string.Equals(existingInSnap.Item.Id, updated.Id, StringComparison.Ordinal))
                {
                    BumpDirectoryGenerationCore(resolved.ParentPath);
                    var newChildren = new List<ResolvedDriveChild>(currentSnap.Children.Count);
                    foreach (var c in currentSnap.Children)
                        newChildren.Add(string.Equals(c.Item.Id, updated.Id, StringComparison.Ordinal) ? updatedChild : c);
                    var newByName = new Dictionary<string, ResolvedDriveChild>(currentSnap.ByWindowsName, StringComparer.OrdinalIgnoreCase);
                    newByName.Remove(resolved.Child.WindowsName);
                    newByName[updatedChild.WindowsName] = updatedChild;
                    _dirCache[resolved.ParentPath] = currentSnap with
                    {
                        Children = newChildren,
                        ByWindowsName = newByName
                    };
                }
                else
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                }
                Index.Entries[resolved.CanonicalPath] = entry;
            }
            return entry;
        }
        finally
        {
            _changeLock.Release();
        }
    }

    public async Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return;

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureDirectoryCoreAsync(normalized, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _changeLock.Release();
        }
    }

    private async Task<(string FolderId, string CanonicalPath)> EnsureDirectoryCoreAsync(string normalizedPath, CancellationToken cancellationToken)
    {
        var rootId = await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
        if (normalizedPath.Length == 0) return (rootId, "");

        var segments = normalizedPath.Split('/');
        if (segments.Length > DriveNameCodec.MaxDepth)
            throw new PathTooLongException();

        var currentFolderId = rootId;
        var currentPath = "";

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            var snapshot = await GetDirectorySnapshotAsync(currentFolderId, currentPath, forceRefresh: false, cancellationToken).ConfigureAwait(false);
            if (!snapshot.ByWindowsName.TryGetValue(segment, out var child))
            {
                // Ask Google live before creating to prevent duplicate folders.
                snapshot = await GetDirectorySnapshotAsync(currentFolderId, currentPath, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                snapshot.ByWindowsName.TryGetValue(segment, out child);
            }

            if (child is not null)
            {
                if (!child.Item.IsFolder)
                    throw new IOException(Loc.F("「{0}」はファイルのためフォルダーを作成できません。", segment));
                currentFolderId = child.Item.Id;
                currentPath = DriveNameCodec.CombinePath(currentPath, child.WindowsName);
                continue;
            }

            EnsureCanonicalWindowsName(segment);
            var preExistingFolderIds = snapshot.Children.Select(c => c.Item.Id).ToHashSet(StringComparer.Ordinal);
            DriveItem created;
            try
            {
                created = await _api.CreateFolderAsync(currentFolderId, DriveNameCodec.ToDriveName(segment), cancellationToken, preExistingFolderIds).ConfigureAwait(false);
            }
            catch (DriveApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                lock (_cacheGate)
                {
                    if (currentPath.Length == 0)
                        InvalidateAllListingsCore();
                    else
                    {
                        InvalidateDirectoryAndDescendantsCore(currentPath);
                        InvalidateDirectoryCore(DriveNameCodec.ParentPath(currentPath));
                    }
                }
                throw new StorageItemGoneException(DriveNameCodec.CombinePath(currentPath, segment), ex);
            }
            var parentDir = currentPath;
            currentPath = DriveNameCodec.CombinePath(currentPath, DriveNameCodec.ToWindowsName(created.Name));
            currentFolderId = created.Id;
            var createdEntry = new VaultEntry(currentPath, true, 0, ToUtcOffset(created.ModifiedUtc), Revision: null, ObjectId: created.Id);
            lock (_cacheGate)
            {
                InvalidateDirectoryCore(parentDir);
                _idToPath[created.Id] = currentPath;
                Index.Entries[currentPath] = createdEntry;
            }
        }

        return (currentFolderId, currentPath);
    }

    internal async Task<bool> IsGoogleDocShortcutAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0 || !DriveNameCodec.IsInternetShortcutPath(normalized)) return false;
        if (Index.Entries.TryGetValue(normalized, out var indexed)
            && !indexed.IsDirectory
            && indexed.Revision is { Length: > 4 } rev
            && rev.StartsWith("doc:", StringComparison.Ordinal))
        {
            return true;
        }
        var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: false).ConfigureAwait(false);
        return resolved?.Child.IsGoogleDocShortcut == true;
    }

    public async Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return;

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is not null)
            {
                if (resolved.Child.IsGoogleDocShortcut)
                    throw new UnauthorizedAccessException(ReadOnlyDocShortcutDeleteMessage);
                await _api.TrashAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    DropSubtreeCachesCore(resolved.CanonicalPath);
                }
            }
            else
            {
                DropSubtreeCaches(normalized);
            }
        }
        finally
        {
            _changeLock.Release();
        }
    }

    public async Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0 || string.IsNullOrEmpty(expectedVersion)) return false;

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is null)
            {
                if (TryExtractObjectIdFromVersionToken(expectedVersion) is { Length: > 0 } targetId)
                {
                    var parentDir = DriveNameCodec.ParentPath(normalized);
                    var leafName = DriveNameCodec.LeafName(normalized);
                    var parentFolderId = await ResolveDirectoryIdAsync(parentDir, cancellationToken, refresh: true).ConfigureAwait(false);
                    var liveById = await _api.GetIncludingTrashAsync(targetId, cancellationToken).ConfigureAwait(false);
                    if (liveById is null || liveById.Trashed)
                    {
                        lock (_cacheGate)
                            Index.Entries.TryRemove(normalized, out _);
                        return true;
                    }
                    if (liveById.IsFolder)
                        return false;
                    if (DriveNameCodec.IsGoogleWorkspaceDoc(liveById.MimeType))
                        throw new UnauthorizedAccessException(ReadOnlyDocShortcutDeleteMessage);
                    if (parentFolderId is null
                        || !string.Equals(liveById.ParentId, parentFolderId, StringComparison.Ordinal)
                        || !MatchesWindowsLeafOrDisambiguation(liveById, leafName)
                        || !string.Equals(VersionToken(liveById), expectedVersion, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    var capturedRawName = liveById.Name;
                    var alreadyTrashed = false;
                    try
                    {
                        await _api.TrashAsync(liveById.Id, cancellationToken, async ct =>
                        {
                            var current = await _api.GetIncludingTrashAsync(liveById.Id, ct).ConfigureAwait(false);
                            if (current is null || current.Trashed)
                            {
                                alreadyTrashed = true;
                                return false;
                            }
                            return !current.IsFolder
                                && string.Equals(current.ParentId, parentFolderId, StringComparison.Ordinal)
                                && string.Equals(current.Name, capturedRawName, StringComparison.Ordinal)
                                && string.Equals(VersionToken(current), expectedVersion, StringComparison.Ordinal);
                        }).ConfigureAwait(false);
                    }
                    catch (StorageConflictException)
                    {
                        lock (_cacheGate)
                            InvalidateDirectoryCore(parentDir);
                        if (!alreadyTrashed) return false;
                    }

                    lock (_cacheGate)
                    {
                        InvalidateDirectoryCore(parentDir);
                        Index.Entries.TryRemove(normalized, out _);
                        if (_idToPath.TryGetValue(liveById.Id, out var promotedPath))
                            DropSubtreeCachesCore(promotedPath);
                    }
                    return true;
                }
                lock (_cacheGate)
                    Index.Entries.TryRemove(normalized, out _);
                return true;
            }

            if (resolved.Child.IsGoogleDocShortcut)
                throw new UnauthorizedAccessException(ReadOnlyDocShortcutDeleteMessage);

            var live = await _api.GetIncludingTrashAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (live is null || live.Trashed)
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    DropSubtreeCachesCore(resolved.CanonicalPath);
                }
                return true;
            }

            if (!live.IsFolder && DriveNameCodec.IsGoogleWorkspaceDoc(live.MimeType))
                throw new UnauthorizedAccessException(ReadOnlyDocShortcutDeleteMessage);

            if (live.IsFolder
                || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal)
                || !string.Equals(live.Name, resolved.Child.Item.Name, StringComparison.Ordinal))
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(resolved.ParentPath);
                return false;
            }

            if (!string.Equals(VersionToken(live), expectedVersion, StringComparison.Ordinal))
                return false;

            var expectedParentId = resolved.ParentFolderId;
            var expectedRawName = resolved.Child.Item.Name;
            var trashedBeforeRetry = false;
            try
            {
                await _api.TrashAsync(live.Id, cancellationToken, async ct =>
                {
                    var current = await _api.GetIncludingTrashAsync(live.Id, ct).ConfigureAwait(false);
                    if (current is null || current.Trashed)
                    {
                        trashedBeforeRetry = true;
                        return false;
                    }
                    return !current.IsFolder
                        && string.Equals(current.ParentId, expectedParentId, StringComparison.Ordinal)
                        && string.Equals(current.Name, expectedRawName, StringComparison.Ordinal)
                        && string.Equals(VersionToken(current), expectedVersion, StringComparison.Ordinal);
                }).ConfigureAwait(false);
            }
            catch (StorageConflictException)
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(resolved.ParentPath);
                if (!trashedBeforeRetry) return false;
            }

            lock (_cacheGate)
            {
                InvalidateDirectoryCore(resolved.ParentPath);
                DropSubtreeCachesCore(resolved.CanonicalPath);
            }
            return true;
        }
        finally
        {
            _changeLock.Release();
        }
    }

    private static string? TryExtractObjectIdFromVersionToken(string? versionToken)
    {
        if (string.IsNullOrEmpty(versionToken)) return null;
        var firstColon = versionToken.IndexOf(':');
        if (firstColon <= 0) return null;
        var prefix = versionToken.AsSpan(0, firstColon);
        if (!prefix.Equals("md5", StringComparison.Ordinal)
            && !prefix.Equals("v", StringComparison.Ordinal)
            && !prefix.Equals("doc", StringComparison.Ordinal))
        {
            return null;
        }
        var secondColon = versionToken.IndexOf(':', firstColon + 1);
        if (secondColon <= firstColon + 1) return null;
        return versionToken[(firstColon + 1)..secondColon];
    }

    public async Task<bool> DeleteDirectoryFromSyncRootAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return false;

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is null)
            {
                DropSubtreeCaches(normalized);
                return true;
            }

            if (!resolved.Child.Item.IsFolder)
                return false;

            // Refuse to trash the folder if ANY non-trashed live child (ordinary file, subfolder, Google Doc, or
            // shortcut) remains inside so out-of-root folder moves never delete unseen concurrent remote files.
            var liveChildren = await _api.ListAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (liveChildren.Any(child => !child.Trashed))
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(resolved.CanonicalPath);
                return false;
            }

            var liveDir = await _api.GetIncludingTrashAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (liveDir is null || liveDir.Trashed)
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    DropSubtreeCachesCore(resolved.CanonicalPath);
                }
                return true;
            }
            if (!liveDir.IsFolder || !string.Equals(liveDir.ParentId, resolved.ParentFolderId, StringComparison.Ordinal))
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(resolved.ParentPath);
                return false;
            }

            var expectedParentId = resolved.ParentFolderId;
            var expectedRawName = resolved.Child.Item.Name;
            var alreadyTrashed = false;
            try
            {
                await _api.TrashAsync(liveDir.Id, cancellationToken, async ct =>
                {
                    var cur = await _api.GetIncludingTrashAsync(liveDir.Id, ct).ConfigureAwait(false);
                    if (cur is null || cur.Trashed)
                    {
                        alreadyTrashed = true;
                        return false;
                    }
                    if (!cur.IsFolder
                        || !string.Equals(cur.ParentId, expectedParentId, StringComparison.Ordinal)
                        || !string.Equals(cur.Name, expectedRawName, StringComparison.Ordinal))
                    {
                        return false;
                    }
                    var retryChildren = await _api.ListAsync(liveDir.Id, ct).ConfigureAwait(false);
                    return !retryChildren.Any(c => !c.Trashed);
                }).ConfigureAwait(false);
            }
            catch (StorageConflictException)
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    InvalidateDirectoryCore(resolved.CanonicalPath);
                }
                if (!alreadyTrashed) return false;
            }

            // Post-trash race window rescue: if another device added a child while TrashAsync was in flight,
            // untrash the folder immediately so the newly arrived file is never hidden in Drive's trash.
            var postTrashChildren = await _api.ListAsync(liveDir.Id, cancellationToken).ConfigureAwait(false);
            if (postTrashChildren.Any(c => !c.Trashed))
            {
                await _api.UntrashAsync(liveDir.Id, CancellationToken.None).ConfigureAwait(false);
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    InvalidateDirectoryCore(resolved.CanonicalPath);
                }
                return false;
            }

            lock (_cacheGate)
            {
                InvalidateDirectoryCore(resolved.ParentPath);
                DropSubtreeCachesCore(resolved.CanonicalPath);
            }
            return true;
        }
        finally
        {
            _changeLock.Release();
        }
    }

    public Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) =>
        DeleteEmptyDirectoryAsync(vaultPath, expectedObjectId: null, cancellationToken);

    public async Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, string? expectedObjectId, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return false;

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is not { Child.Item.IsFolder: true }) return false;
            if (!string.IsNullOrEmpty(expectedObjectId)
                && !string.Equals(resolved.Child.Item.Id, expectedObjectId, StringComparison.Ordinal))
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(resolved.ParentPath);
                return false;
            }

            // Check ALL live non-trashed children on Google Drive regardless of ShowGoogleDocsShortcuts,
            // so a folder containing hidden Google Docs or shortcuts is NEVER treated as empty and trashed.
            var liveChildren = await _api.ListAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (liveChildren.Any(child => !child.Trashed))
                return false;

            var folderId = resolved.Child.Item.Id;
            var expectedParentId = resolved.ParentFolderId;
            var expectedRawName = resolved.Child.Item.Name;
            var alreadyTrashed = false;
            try
            {
                await _api.TrashAsync(folderId, cancellationToken, async ct =>
                {
                    var cur = await _api.GetIncludingTrashAsync(folderId, ct).ConfigureAwait(false);
                    if (cur is null || cur.Trashed)
                    {
                        alreadyTrashed = true;
                        return false;
                    }
                    if (!cur.IsFolder
                        || !string.Equals(cur.ParentId, expectedParentId, StringComparison.Ordinal)
                        || !string.Equals(cur.Name, expectedRawName, StringComparison.Ordinal))
                    {
                        return false;
                    }
                    var retryChildren = await _api.ListAsync(folderId, ct).ConfigureAwait(false);
                    return !retryChildren.Any(c => !c.Trashed);
                }).ConfigureAwait(false);
            }
            catch (StorageConflictException)
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    InvalidateDirectoryCore(resolved.CanonicalPath);
                }
                if (!alreadyTrashed) return false;
            }

            var postTrashChildren = await _api.ListAsync(folderId, cancellationToken).ConfigureAwait(false);
            if (postTrashChildren.Any(c => !c.Trashed))
            {
                await _api.UntrashAsync(folderId, CancellationToken.None).ConfigureAwait(false);
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    InvalidateDirectoryCore(resolved.CanonicalPath);
                }
                return false;
            }

            lock (_cacheGate)
            {
                InvalidateDirectoryCore(resolved.ParentPath);
                DropSubtreeCachesCore(resolved.CanonicalPath);
            }
            return true;
        }
        finally
        {
            _changeLock.Release();
        }
    }

    public async Task<string?> DirectoryObjectIdAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return null;
        var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: false).ConfigureAwait(false)
            ?? await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
        return resolved is { Child.Item.IsFolder: true } ? resolved.Child.Item.Id : null;
    }

    public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) =>
        MoveAsync(oldPath, newPath, expectedSourceObjectId: null, expectedDestinationParentId: null, cancellationToken, expectedSourceVersion: null);

    Task<bool> IVaultBackend.MoveAsync(string oldPath, string newPath, string? expectedSourceObjectId, string? expectedSourceVersion, CancellationToken cancellationToken) =>
        MoveAsync(oldPath, newPath, expectedSourceObjectId, expectedDestinationParentId: null, cancellationToken, expectedSourceVersion);

    internal Task<bool> MoveAsync(string oldPath, string newPath, string? expectedSourceObjectId, CancellationToken cancellationToken = default) =>
        MoveAsync(oldPath, newPath, expectedSourceObjectId, expectedDestinationParentId: null, cancellationToken, expectedSourceVersion: null);

    internal async Task<bool> MoveAsync(
        string oldPath,
        string newPath,
        string? expectedSourceObjectId,
        string? expectedDestinationParentId,
        CancellationToken cancellationToken = default,
        string? expectedSourceVersion = null)
    {
        var normalizedOld = DriveNameCodec.NormalizePath(oldPath);
        var normalizedNew = DriveNameCodec.NormalizePath(newPath);
        if (normalizedOld.Length == 0 || normalizedNew.Length == 0) return false;

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var showDocs = ShowDocs();
            var src = await ResolvePathAsync(normalizedOld, cancellationToken, refreshLeaf: false).ConfigureAwait(false);
            var srcRecentlyConfirmed = false;
            if (src is not null)
            {
                lock (_cacheGate)
                {
                    if (_dirCache.TryGetValue(src.ParentPath, out var srcParentSnap)
                        && string.Equals(srcParentSnap.FolderId, src.ParentFolderId, StringComparison.Ordinal)
                        && srcParentSnap.ShowGoogleDocsShortcuts == showDocs)
                    {
                        srcRecentlyConfirmed = src.Child.ConfirmedByMutation
                            && IsRecentlyConfirmedSingleFile(srcParentSnap, src.Child);
                    }
                }
            }
            if (src is null || !srcRecentlyConfirmed
                || (!string.IsNullOrEmpty(expectedSourceObjectId)
                    && !string.Equals(src.Child.Item.Id, expectedSourceObjectId, StringComparison.Ordinal))
                || (!string.IsNullOrEmpty(expectedSourceVersion)
                    && (src.Child.Item.IsFolder || !string.Equals(VersionToken(src.Child.Item), expectedSourceVersion, StringComparison.Ordinal))))
            {
                src = await ResolvePathAsync(normalizedOld, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            }
            if (src is null) return false;
            if (!string.IsNullOrEmpty(expectedSourceObjectId)
                && !string.Equals(src.Child.Item.Id, expectedSourceObjectId, StringComparison.Ordinal))
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(src.ParentPath);
                return false;
            }
            if (!string.IsNullOrEmpty(expectedSourceVersion))
            {
                if (src.Child.Item.IsFolder)
                {
                    lock (_cacheGate)
                    {
                        InvalidateDirectoryCore(src.ParentPath);
                        DropSubtreeCachesCore(src.CanonicalPath);
                    }
                    return false;
                }
                var liveSrc = await _api.GetIncludingTrashAsync(src.Child.Item.Id, cancellationToken).ConfigureAwait(false);
                if (liveSrc is null || liveSrc.Trashed || liveSrc.IsFolder
                    || !string.Equals(liveSrc.ParentId, src.ParentFolderId, StringComparison.Ordinal)
                    || !string.Equals(VersionToken(liveSrc), expectedSourceVersion, StringComparison.Ordinal))
                {
                    lock (_cacheGate)
                    {
                        InvalidateDirectoryCore(src.ParentPath);
                        Index.Entries.TryRemove(src.CanonicalPath, out _);
                        _idToPath.TryRemove(new KeyValuePair<string, string>(src.Child.Item.Id, src.CanonicalPath));
                    }
                    return false;
                }
            }

            if (string.Equals(src.CanonicalPath, normalizedNew, StringComparison.Ordinal))
                return true;
            if (src.Child.Item.IsFolder && DriveNameCodec.IsInside(normalizedNew, src.CanonicalPath))
                throw new IOException(Loc.F("「{0}」をそのフォルダー自身の中へ移動できません。", src.Child.WindowsName));

            var destParentPath = DriveNameCodec.ParentPath(normalizedNew);
            var destLeaf = DriveNameCodec.LeafName(normalizedNew);
            var (destParentId, canonicalDestParent) = await ResolveOrEnsureParentAsync(destParentPath, expectedDestinationParentId, cancellationToken).ConfigureAwait(false);

            DirectorySnapshot? destSnapshot = null;
            var destFromCache = false;
            lock (_cacheGate)
            {
                if (_dirCache.TryGetValue(canonicalDestParent, out var cachedDest)
                    && string.Equals(cachedDest.FolderId, destParentId, StringComparison.Ordinal)
                    && cachedDest.ShowGoogleDocsShortcuts == showDocs
                    && !SnapshotHasDuplicateRisk(cachedDest)
                    && IsRecentlyListedSnapshot(cachedDest))
                {
                    destSnapshot = cachedDest;
                    destFromCache = true;
                }
            }
            destSnapshot ??= await GetDirectorySnapshotAsync(destParentId, canonicalDestParent, forceRefresh: true, cancellationToken).ConfigureAwait(false);

            if (destSnapshot.ByWindowsName.TryGetValue(destLeaf, out var existingDest)
                && !string.Equals(existingDest.Item.Id, src.Child.Item.Id, StringComparison.Ordinal))
            {
                if (destFromCache)
                {
                    destSnapshot = await GetDirectorySnapshotAsync(destParentId, canonicalDestParent, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                    if (destSnapshot.ByWindowsName.TryGetValue(destLeaf, out existingDest)
                        && !string.Equals(existingDest.Item.Id, src.Child.Item.Id, StringComparison.Ordinal))
                    {
                        throw new IOException(Loc.F("移動先に「{0}」が既に存在します。", destLeaf));
                    }
                }
                else
                {
                    throw new IOException(Loc.F("移動先に「{0}」が既に存在します。", destLeaf));
                }
            }

            var baseWindowsName = BaseWindowsNameFor(src.Child);
            var baseNameFits = baseWindowsName.Length <= DriveNameCodec.MaxWindowsNameLength && DriveNameCodec.IsSafeName(baseWindowsName);
            var canPromoteBaseName = baseNameFits && !destSnapshot.ByWindowsName.ContainsKey(baseWindowsName);
            var preserveDisambiguatedName = src.Child.IsDisambiguated
                && string.Equals(destLeaf, src.Child.WindowsName, StringComparison.Ordinal)
                && (canPromoteBaseName || !baseNameFits);

            string newDriveName;
            if (preserveDisambiguatedName)
            {
                newDriveName = src.Child.Item.Name;
            }
            else if (src.Child.IsGoogleDocShortcut)
            {
                if (!destLeaf.EndsWith(".url", StringComparison.OrdinalIgnoreCase) || destLeaf.Length <= 4)
                    throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは拡張子 (.url) を保持した名前変更または移動のみ可能です。"));
                var rawStem = destLeaf[..^4];
                EnsureCanonicalWindowsName(rawStem);
                newDriveName = DriveNameCodec.ToDriveName(rawStem);
            }
            else
            {
                EnsureCanonicalWindowsName(destLeaf);
                newDriveName = DriveNameCodec.ToDriveName(destLeaf);
            }

            DriveItem updated;
            try
            {
                updated = await _api.UpdateAsync(
                    src.Child.Item.Id,
                    string.Equals(newDriveName, src.Child.Item.Name, StringComparison.Ordinal) ? null : newDriveName,
                    src.ParentFolderId,
                    destParentId,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (DriveApiException error) when (error.StatusCode == HttpStatusCode.NotFound)
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(src.ParentPath);
                    InvalidateDirectoryCore(canonicalDestParent);
                    DropSubtreeCachesCore(src.CanonicalPath);
                }
                return false;
            }

            if (updated.Trashed || (!src.Child.Item.IsFolder && updated.IsFolder))
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(src.ParentPath);
                    InvalidateDirectoryCore(canonicalDestParent);
                    DropSubtreeCachesCore(src.CanonicalPath);
                }
                return false;
            }

            var parentMismatch = updated.ParentId is { Length: > 0 } actualParentId
                && !string.Equals(actualParentId, destParentId, StringComparison.Ordinal);
            var nameMismatch = !string.Equals(updated.Name, newDriveName, StringComparison.Ordinal);
            if (parentMismatch || nameMismatch)
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(src.ParentPath);
                    InvalidateDirectoryCore(canonicalDestParent);
                    if (updated.ParentId is { Length: > 0 } actualPid
                        && _idToPath.TryGetValue(actualPid, out var actualParentPath))
                    {
                        InvalidateDirectoryCore(actualParentPath);
                    }
                    if (src.Child.Item.IsFolder)
                    {
                        DropSubtreeCachesCore(src.CanonicalPath);
                    }
                    else
                    {
                        Index.Entries.TryRemove(src.CanonicalPath, out _);
                        _idToPath.TryRemove(new KeyValuePair<string, string>(updated.Id, src.CanonicalPath));
                    }
                }
                return false;
            }

            var finalLeaf = preserveDisambiguatedName && canPromoteBaseName ? baseWindowsName : destLeaf;
            var finalDisambiguated = preserveDisambiguatedName && !canPromoteBaseName;

            var finalCanonicalPath = DriveNameCodec.CombinePath(canonicalDestParent, finalLeaf);
            var updatedChild = src.Child with
            {
                Item = updated,
                WindowsName = finalLeaf,
                IsDisambiguated = finalDisambiguated,
                ShortcutBytes = src.Child.IsGoogleDocShortcut ? DriveNameCodec.BuildInternetShortcutBytes(updated.Id, updated.WebViewLink) : null,
                ConfirmedAtTick = Environment.TickCount64,
                ConfirmedByMutation = true
            };
            var movedEntry = ToVaultEntry(finalCanonicalPath, updatedChild);
            lock (_cacheGate)
            {
                var canUpdateInPlace = !src.Child.Item.IsFolder
                    && !preserveDisambiguatedName
                    && string.Equals(updated.ParentId ?? destParentId, destParentId, StringComparison.Ordinal)
                    && string.Equals(BaseWindowsNameFor(updatedChild), finalLeaf, StringComparison.Ordinal);

                if (canUpdateInPlace)
                {
                    Index.Entries.TryRemove(src.CanonicalPath, out _);
                    Index.Entries.TryRemove(finalCanonicalPath, out _);
                    var sameParent = string.Equals(src.ParentPath, canonicalDestParent, StringComparison.OrdinalIgnoreCase);
                    if (sameParent)
                    {
                        if (_dirCache.TryGetValue(canonicalDestParent, out var snap)
                            && string.Equals(snap.FolderId, destParentId, StringComparison.Ordinal)
                            && snap.ShowGoogleDocsShortcuts == showDocs
                            && !SnapshotHasDuplicateRisk(snap)
                            && (!snap.ByWindowsName.TryGetValue(finalLeaf, out var existingTarget)
                                || string.Equals(existingTarget.Item.Id, updated.Id, StringComparison.Ordinal)))
                        {
                            BumpDirectoryGenerationCore(canonicalDestParent);
                            var newChildren = new List<ResolvedDriveChild>(snap.Children.Count + 1);
                            foreach (var c in snap.Children)
                            {
                                if (!string.Equals(c.Item.Id, updated.Id, StringComparison.Ordinal))
                                    newChildren.Add(c);
                            }
                            newChildren.Add(updatedChild);
                            newChildren.Sort(CompareResolvedChildren);
                            var newByName = new Dictionary<string, ResolvedDriveChild>(snap.ByWindowsName, StringComparer.OrdinalIgnoreCase);
                            if (newByName.TryGetValue(src.Child.WindowsName, out var oldEntry)
                                && string.Equals(oldEntry.Item.Id, updated.Id, StringComparison.Ordinal))
                            {
                                newByName.Remove(src.Child.WindowsName);
                            }
                            newByName.Remove(finalLeaf);
                            newByName[finalLeaf] = updatedChild;
                            _dirCache[canonicalDestParent] = snap with
                            {
                                Children = newChildren,
                                ByWindowsName = newByName
                            };
                        }
                        else
                        {
                            InvalidateDirectoryCore(canonicalDestParent);
                        }
                    }
                    else
                    {
                        if (_dirCache.TryGetValue(src.ParentPath, out var srcSnap)
                            && string.Equals(srcSnap.FolderId, src.ParentFolderId, StringComparison.Ordinal)
                            && srcSnap.ShowGoogleDocsShortcuts == showDocs
                            && !SnapshotHasDuplicateRisk(srcSnap))
                        {
                            BumpDirectoryGenerationCore(src.ParentPath);
                            var newSrcChildren = new List<ResolvedDriveChild>(srcSnap.Children.Count);
                            foreach (var c in srcSnap.Children)
                            {
                                if (!string.Equals(c.Item.Id, src.Child.Item.Id, StringComparison.Ordinal))
                                    newSrcChildren.Add(c);
                            }
                            var newSrcByName = new Dictionary<string, ResolvedDriveChild>(srcSnap.ByWindowsName, StringComparer.OrdinalIgnoreCase);
                            if (newSrcByName.TryGetValue(src.Child.WindowsName, out var oldSrcEntry)
                                && string.Equals(oldSrcEntry.Item.Id, src.Child.Item.Id, StringComparison.Ordinal))
                            {
                                newSrcByName.Remove(src.Child.WindowsName);
                            }
                            _dirCache[src.ParentPath] = srcSnap with
                            {
                                Children = newSrcChildren,
                                ByWindowsName = newSrcByName
                            };
                        }
                        else
                        {
                            InvalidateDirectoryCore(src.ParentPath);
                        }

                        if (_dirCache.TryGetValue(canonicalDestParent, out var dstSnap)
                            && string.Equals(dstSnap.FolderId, destParentId, StringComparison.Ordinal)
                            && dstSnap.ShowGoogleDocsShortcuts == showDocs
                            && !SnapshotHasDuplicateRisk(dstSnap)
                            && (!dstSnap.ByWindowsName.TryGetValue(finalLeaf, out var existingDst)
                                || string.Equals(existingDst.Item.Id, updated.Id, StringComparison.Ordinal)))
                        {
                            BumpDirectoryGenerationCore(canonicalDestParent);
                            var newDstChildren = new List<ResolvedDriveChild>(dstSnap.Children.Count + 1);
                            foreach (var c in dstSnap.Children)
                            {
                                if (!string.Equals(c.Item.Id, updated.Id, StringComparison.Ordinal))
                                    newDstChildren.Add(c);
                            }
                            newDstChildren.Add(updatedChild);
                            newDstChildren.Sort(CompareResolvedChildren);
                            var newDstByName = new Dictionary<string, ResolvedDriveChild>(dstSnap.ByWindowsName, StringComparer.OrdinalIgnoreCase);
                            newDstByName.Remove(finalLeaf);
                            newDstByName[finalLeaf] = updatedChild;
                            _dirCache[canonicalDestParent] = dstSnap with
                            {
                                Children = newDstChildren,
                                ByWindowsName = newDstByName
                            };
                        }
                        else
                        {
                            InvalidateDirectoryCore(canonicalDestParent);
                        }
                    }
                }
                else
                {
                    InvalidateDirectoryCore(src.ParentPath);
                    InvalidateDirectoryCore(canonicalDestParent);
                    DropSubtreeCachesCore(src.CanonicalPath);
                }

                _idToPath[updated.Id] = finalCanonicalPath;
                Index.Entries[finalCanonicalPath] = movedEntry;
            }
            return true;
        }
        finally
        {
            _changeLock.Release();
        }
    }

    public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) =>
        ReplaceAsync(source, target, expectedVersion, expectedSourceObjectId: null, expectedDestinationParentId: null, cancellationToken, expectedSourceVersion: null);

    Task<bool> IVaultBackend.ReplaceAsync(string source, string target, string expectedVersion, string? expectedSourceObjectId, string? expectedSourceVersion, CancellationToken cancellationToken) =>
        ReplaceAsync(source, target, expectedVersion, expectedSourceObjectId, expectedDestinationParentId: null, cancellationToken, expectedSourceVersion);

    internal Task<bool> ReplaceAsync(string source, string target, string expectedVersion, string? expectedSourceObjectId, CancellationToken cancellationToken = default) =>
        ReplaceAsync(source, target, expectedVersion, expectedSourceObjectId, expectedDestinationParentId: null, cancellationToken, expectedSourceVersion: null);

    internal async Task<bool> ReplaceAsync(
        string source,
        string target,
        string expectedVersion,
        string? expectedSourceObjectId,
        string? expectedDestinationParentId,
        CancellationToken cancellationToken = default,
        string? expectedSourceVersion = null)
    {
        var normalizedSource = DriveNameCodec.NormalizePath(source);
        var normalizedTarget = DriveNameCodec.NormalizePath(target);
        if (normalizedSource.Length == 0 || normalizedTarget.Length == 0) return false;

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (expectedDestinationParentId is not null)
                _ = await ResolveOrEnsureParentAsync(DriveNameCodec.ParentPath(normalizedTarget), expectedDestinationParentId, cancellationToken).ConfigureAwait(false);
            var src = await ResolvePathAsync(normalizedSource, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            var dst = await ResolvePathAsync(normalizedTarget, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (src is null || dst is null || src.Child.Item.IsFolder || dst.Child.Item.IsFolder || dst.Child.IsGoogleDocShortcut)
                return false;
            if (expectedDestinationParentId is not null
                && !string.Equals(dst.ParentFolderId, expectedDestinationParentId, StringComparison.Ordinal))
            {
                throw new DirectoryReplacedException(dst.ParentPath);
            }
            if (!string.IsNullOrEmpty(expectedSourceObjectId)
                && !string.Equals(src.Child.Item.Id, expectedSourceObjectId, StringComparison.Ordinal))
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(src.ParentPath);
                return false;
            }
            if (src.Child.IsGoogleDocShortcut)
                throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは置き換えに使用できません。"));
            if (string.Equals(src.Child.Item.Id, dst.Child.Item.Id, StringComparison.Ordinal))
                return true;

            var liveSrc = await _api.GetIncludingTrashAsync(src.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (liveSrc is null || liveSrc.Trashed || liveSrc.IsFolder
                || liveSrc.IsFolder != src.Child.Item.IsFolder
                || !string.Equals(liveSrc.ParentId, src.ParentFolderId, StringComparison.Ordinal)
                || !string.Equals(liveSrc.Name, src.Child.Item.Name, StringComparison.Ordinal)
                || DriveNameCodec.IsGoogleWorkspaceDoc(liveSrc.MimeType))
                return false;
            if (!string.IsNullOrEmpty(expectedSourceVersion)
                && !string.Equals(VersionToken(liveSrc), expectedSourceVersion, StringComparison.Ordinal))
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(src.ParentPath);
                return false;
            }

            var liveDst = await _api.GetIncludingTrashAsync(dst.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (liveDst is null || liveDst.Trashed || liveDst.IsFolder
                || !string.Equals(liveDst.ParentId, dst.ParentFolderId, StringComparison.Ordinal)
                || !string.Equals(liveDst.Name, dst.Child.Item.Name, StringComparison.Ordinal))
                return false;
            if (!string.IsNullOrEmpty(expectedVersion)
                && !string.Equals(VersionToken(liveDst), expectedVersion, StringComparison.Ordinal))
            {
                return false;
            }
            var expectedDstVersion = !string.IsNullOrEmpty(expectedVersion) ? expectedVersion : VersionToken(liveDst);

            var dstParentSnapshot = await GetDirectorySnapshotAsync(dst.ParentFolderId, dst.ParentPath, forceRefresh: true, cancellationToken).ConfigureAwait(false);
            var dstBaseWindowsName = BaseWindowsNameFor(dst.Child);
            var hasDuplicateSibling = dst.Child.IsDisambiguated
                || dstParentSnapshot.Children.Any(c =>
                    !string.Equals(c.Item.Id, liveDst.Id, StringComparison.Ordinal)
                    && (string.Equals(c.Item.Name, liveDst.Name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(BaseWindowsNameFor(c), dstBaseWindowsName, StringComparison.OrdinalIgnoreCase)));

            DriveItem updated;
            var sourceTrashed = true;
            if (!hasDuplicateSibling)
            {
                var preUpdateDst = await _api.GetIncludingTrashAsync(liveDst.Id, cancellationToken).ConfigureAwait(false);
                if (preUpdateDst is null || preUpdateDst.Trashed || preUpdateDst.IsFolder
                    || !string.Equals(preUpdateDst.ParentId, dst.ParentFolderId, StringComparison.Ordinal)
                    || !string.Equals(preUpdateDst.Name, dst.Child.Item.Name, StringComparison.Ordinal)
                    || !string.Equals(VersionToken(preUpdateDst), expectedDstVersion, StringComparison.Ordinal))
                {
                    lock (_cacheGate)
                        InvalidateDirectoryCore(dst.ParentPath);
                    return false;
                }

                updated = await _api.UpdateAsync(
                    liveSrc.Id,
                    string.Equals(liveDst.Name, liveSrc.Name, StringComparison.Ordinal) ? null : liveDst.Name,
                    src.ParentFolderId,
                    dst.ParentFolderId,
                    cancellationToken).ConfigureAwait(false);

                async Task RollbackMovedSourceAsync()
                {
                    try
                    {
                        var rollbackName = string.Equals(updated.Name, src.Child.Item.Name, StringComparison.Ordinal)
                            ? null
                            : src.Child.Item.Name;
                        var rollbackFromParent = updated.ParentId ?? dst.ParentFolderId;
                        if (rollbackName is not null || !string.Equals(rollbackFromParent, src.ParentFolderId, StringComparison.Ordinal))
                        {
                            await _api.UpdateAsync(
                                liveSrc.Id,
                                rollbackName,
                                rollbackFromParent,
                                src.ParentFolderId,
                                CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception) { }
                    lock (_cacheGate)
                    {
                        InvalidateDirectoryCore(src.ParentPath);
                        InvalidateDirectoryCore(dst.ParentPath);
                        DropSubtreeCachesCore(src.CanonicalPath);
                        DropSubtreeCachesCore(dst.CanonicalPath);
                    }
                }

                if (updated.Trashed || updated.IsFolder)
                {
                    lock (_cacheGate)
                    {
                        InvalidateDirectoryCore(src.ParentPath);
                        InvalidateDirectoryCore(dst.ParentPath);
                        DropSubtreeCachesCore(src.CanonicalPath);
                        DropSubtreeCachesCore(dst.CanonicalPath);
                    }
                    return false;
                }

                var postUpdateDst = await _api.GetIncludingTrashAsync(liveDst.Id, cancellationToken).ConfigureAwait(false);
                if (postUpdateDst is not null && !postUpdateDst.Trashed)
                {
                    var dstStillMatches = !postUpdateDst.IsFolder
                        && string.Equals(postUpdateDst.ParentId, dst.ParentFolderId, StringComparison.Ordinal)
                        && string.Equals(postUpdateDst.Name, dst.Child.Item.Name, StringComparison.Ordinal)
                        && string.Equals(VersionToken(postUpdateDst), expectedDstVersion, StringComparison.Ordinal);
                    if (!dstStillMatches)
                    {
                        await RollbackMovedSourceAsync().ConfigureAwait(false);
                        return false;
                    }

                    var dstAlreadyTrashed = false;
                    try
                    {
                        await _api.TrashAsync(liveDst.Id, cancellationToken, async ct =>
                        {
                            var currentDst = await _api.GetIncludingTrashAsync(liveDst.Id, ct).ConfigureAwait(false);
                            if (currentDst is null || currentDst.Trashed)
                            {
                                dstAlreadyTrashed = true;
                                return false;
                            }
                            return !currentDst.IsFolder
                                && string.Equals(currentDst.ParentId, dst.ParentFolderId, StringComparison.Ordinal)
                                && string.Equals(currentDst.Name, dst.Child.Item.Name, StringComparison.Ordinal)
                                && string.Equals(VersionToken(currentDst), expectedDstVersion, StringComparison.Ordinal);
                        }).ConfigureAwait(false);
                    }
                    catch (StorageConflictException)
                    {
                        if (!dstAlreadyTrashed)
                        {
                            await RollbackMovedSourceAsync().ConfigureAwait(false);
                            return false;
                        }
                    }
                }
            }
            else
            {
                // Preserve liveDst.Id and CreatedUtc by uploading src's content as a new revision onto liveDst.Id
                // so duplicate-named siblings cannot steal liveDst's clean Windows name or shift disambiguation suffixes.
                var liveSrcVersion = VersionToken(liveSrc);

                var capturedId = liveDst.Id;
                var capturedParentId = dst.ParentFolderId;
                var capturedRev = expectedDstVersion;
                Action<DriveItem?> verifyBeforeRetry = current =>
                {
                    if (current is null || current.Trashed || current.IsFolder
                        || !string.Equals(current.ParentId, capturedParentId, StringComparison.Ordinal)
                        || !string.Equals(VersionToken(current), capturedRev, StringComparison.Ordinal))
                    {
                        throw new StorageConflictException(dst.CanonicalPath, "changed during upload");
                    }
                };
                Func<Task> beforeFinalChunk = async () =>
                {
                    var current = await _api.GetIncludingTrashAsync(capturedId, cancellationToken).ConfigureAwait(false);
                    verifyBeforeRetry(current);
                };

                long sentLength = -1;
                string? sentMd5 = null;
                try
                {
                    updated = await _api.UploadAsync(
                        dst.ParentFolderId,
                        liveDst.Name,
                        liveSrc.Size,
                        liveSrc.ModifiedUtc,
                        async uploadDst =>
                        {
                            using var hashing = new Md5CountingWriteStream(uploadDst);
                            if (liveSrc.Size > 0)
                            {
                                using var session = new PassthroughReadSession(_api, liveSrc, src.CanonicalPath);
                                var buffer = new byte[(int)Math.Min(CopyBufferSize, liveSrc.Size)];
                                long offset = 0;
                                while (offset < liveSrc.Size)
                                {
                                    var toRead = (int)Math.Min(buffer.Length, liveSrc.Size - offset);
                                    var read = await session.ReadAsync(offset, buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                                    if (read == 0) throw new StorageFileChangedException(src.CanonicalPath);
                                    await hashing.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                                    offset += read;
                                }
                            }
                            sentLength = hashing.BytesWritten;
                            sentMd5 = hashing.ComputeHexHash();
                        },
                        cancellationToken,
                        existingFileId: liveDst.Id,
                        verifyBeforeRetry,
                        beforeFinalChunk,
                        priorItem: liveDst).ConfigureAwait(false);
                }
                catch (StorageConflictException)
                {
                    return false;
                }

                if (sentLength >= 0)
                {
                    var sizeMatches = updated.Size == sentLength;
                    var md5Matches = sentMd5 is not null
                        && updated.Md5Checksum is { Length: > 0 } remoteMd5
                        && string.Equals(remoteMd5, sentMd5, StringComparison.OrdinalIgnoreCase);
                    var parentMatches = string.Equals(updated.ParentId ?? dst.ParentFolderId, dst.ParentFolderId, StringComparison.Ordinal);
                    if (!sizeMatches || !md5Matches || !parentMatches)
                        throw new IOException(Loc.T("Google ドライブへのアップロード後の整合性確認に失敗しました（サイズ・チェックサムまたは保存先が一致しません）。"));
                }

                if (updated.Trashed) return false;

                // Verify the source file was NOT modified concurrently before trashing it so concurrent edits are never lost.
                var currentSrc = await _api.GetIncludingTrashAsync(liveSrc.Id, cancellationToken).ConfigureAwait(false);
                var sourceUnchanged = currentSrc is not null
                    && !currentSrc.Trashed
                    && !currentSrc.IsFolder
                    && currentSrc.Size == liveSrc.Size
                    && currentSrc.Version == liveSrc.Version
                    && string.Equals(currentSrc.Md5Checksum, liveSrc.Md5Checksum, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(VersionToken(currentSrc), liveSrcVersion, StringComparison.Ordinal)
                    && string.Equals(currentSrc.ParentId, liveSrc.ParentId, StringComparison.Ordinal);
                if (sourceUnchanged)
                {
                    var srcAlreadyTrashed = false;
                    try
                    {
                        await _api.TrashAsync(liveSrc.Id, cancellationToken, async ct =>
                        {
                            var retrySrc = await _api.GetIncludingTrashAsync(liveSrc.Id, ct).ConfigureAwait(false);
                            if (retrySrc is null || retrySrc.Trashed)
                            {
                                srcAlreadyTrashed = true;
                                return false;
                            }
                            return !retrySrc.IsFolder
                                && retrySrc.Size == liveSrc.Size
                                && retrySrc.Version == liveSrc.Version
                                && string.Equals(retrySrc.Md5Checksum, liveSrc.Md5Checksum, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(VersionToken(retrySrc), liveSrcVersion, StringComparison.Ordinal)
                                && string.Equals(retrySrc.ParentId, liveSrc.ParentId, StringComparison.Ordinal)
                                && string.Equals(retrySrc.Name, liveSrc.Name, StringComparison.Ordinal);
                        }).ConfigureAwait(false);
                    }
                    catch (StorageConflictException)
                    {
                        sourceTrashed = srcAlreadyTrashed;
                    }
                }
                else
                {
                    sourceTrashed = false;
                }
            }

            var replacedEntry = new VaultEntry(dst.CanonicalPath, false, updated.Size, ToUtcOffset(updated.ModifiedUtc), VersionToken(updated), updated.Id);
            lock (_cacheGate)
            {
                InvalidateDirectoryCore(src.ParentPath);
                InvalidateDirectoryCore(dst.ParentPath);
                if (sourceTrashed) DropSubtreeCachesCore(src.CanonicalPath);
                DropSubtreeCachesCore(dst.CanonicalPath);

                _idToPath[updated.Id] = dst.CanonicalPath;
                Index.Entries[dst.CanonicalPath] = replacedEntry;
            }
            return true;
        }
        finally
        {
            _changeLock.Release();
        }
    }

    public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) =>
        CopyAsync(sourcePath, destinationPath, expectedSourceObjectId: null, expectedDestinationParentId: null, cancellationToken);

    internal Task<bool> CopyAsync(string sourcePath, string destinationPath, string? expectedSourceObjectId, CancellationToken cancellationToken = default) =>
        CopyAsync(sourcePath, destinationPath, expectedSourceObjectId, expectedDestinationParentId: null, cancellationToken);

    internal async Task<bool> CopyAsync(
        string sourcePath,
        string destinationPath,
        string? expectedSourceObjectId,
        string? expectedDestinationParentId,
        CancellationToken cancellationToken = default)
    {
        var normalizedSource = DriveNameCodec.NormalizePath(sourcePath);
        var normalizedDest = DriveNameCodec.NormalizePath(destinationPath);
        if (normalizedSource.Length == 0 || normalizedDest.Length == 0) return false;

        if (string.Equals(normalizedSource, normalizedDest, StringComparison.OrdinalIgnoreCase)
            || DriveNameCodec.IsInside(normalizedDest, normalizedSource))
        {
            throw new IOException(Loc.F("「{0}」をそのフォルダー自身の中へコピーできません。", DriveNameCodec.LeafName(normalizedSource)));
        }

        await _changeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var src = await ResolvePathAsync(normalizedSource, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (src is null) return false;
            if (!string.IsNullOrEmpty(expectedSourceObjectId)
                && !string.Equals(src.Child.Item.Id, expectedSourceObjectId, StringComparison.Ordinal))
            {
                lock (_cacheGate)
                    InvalidateDirectoryCore(src.ParentPath);
                return false;
            }

            var destParentPath = DriveNameCodec.ParentPath(normalizedDest);
            var destLeaf = DriveNameCodec.LeafName(normalizedDest);
            var (destParentId, canonicalDestParent) = await ResolveOrEnsureParentAsync(destParentPath, expectedDestinationParentId, cancellationToken).ConfigureAwait(false);

            var destSnapshot = await GetDirectorySnapshotAsync(destParentId, canonicalDestParent, forceRefresh: true, cancellationToken).ConfigureAwait(false);
            if (destSnapshot.ByWindowsName.ContainsKey(destLeaf))
                throw new IOException(Loc.F("コピー先に「{0}」が既に存在します。", destLeaf));

            var baseWindowsName = BaseWindowsNameFor(src.Child);
            var baseNameFits = baseWindowsName.Length <= DriveNameCodec.MaxWindowsNameLength && DriveNameCodec.IsSafeName(baseWindowsName);
            var canPromoteBaseName = baseNameFits && !destSnapshot.ByWindowsName.ContainsKey(baseWindowsName);
            var preserveDisambiguatedName = src.Child.IsDisambiguated
                && string.Equals(destLeaf, src.Child.WindowsName, StringComparison.Ordinal)
                && (canPromoteBaseName || !baseNameFits);

            var preExistingDestIds = destSnapshot.Children.Select(c => c.Item.Id).ToHashSet(StringComparer.Ordinal);
            if (!src.Child.Item.IsFolder)
            {
                string destDriveName;
                if (preserveDisambiguatedName)
                {
                    destDriveName = src.Child.Item.Name;
                }
                else if (src.Child.IsGoogleDocShortcut)
                {
                    if (!destLeaf.EndsWith(".url", StringComparison.OrdinalIgnoreCase) || destLeaf.Length <= 4)
                        throw new UnauthorizedAccessException(Loc.T("Google ドキュメント等のショートカットは拡張子 (.url) を保持したコピーのみ可能です。"));
                    var rawStem = destLeaf[..^4];
                    EnsureCanonicalWindowsName(rawStem);
                    destDriveName = DriveNameCodec.ToDriveName(rawStem);
                }
                else
                {
                    EnsureCanonicalWindowsName(destLeaf);
                    destDriveName = DriveNameCodec.ToDriveName(destLeaf);
                }
                await _api.CopyFileAsync(src.Child.Item.Id, destParentId, destDriveName, src.Child.Item.ModifiedUtc, cancellationToken, src.Child.Item, preExistingDestIds).ConfigureAwait(false);
                InvalidateDirectory(canonicalDestParent);
                return true;
            }

            // Folder copy: breadth-first server-side folder creation + batched ListParentsAsync discovery + files.copy (0 bytes downloaded/uploaded).
            // Copies ALL non-trashed non-shortcut Drive children (including Google Docs/Sheets/Slides) regardless of ShowGoogleDocsShortcuts.
            string rootFolderDriveName;
            if (preserveDisambiguatedName)
            {
                rootFolderDriveName = src.Child.Item.Name;
            }
            else
            {
                EnsureCanonicalWindowsName(destLeaf);
                rootFolderDriveName = DriveNameCodec.ToDriveName(destLeaf);
            }
            var (rootCopy, rootCreatedDirectly) = await _api.CreateFolderTrackedAsync(destParentId, rootFolderDriveName, cancellationToken, preExistingDestIds).ConfigureAwait(false);
            try
            {
                var frontier = new List<(string SrcFolderId, string DstFolderId, int Depth)>
                {
                    (src.Child.Item.Id, rootCopy.Id, 0)
                };

                while (frontier.Count > 0)
                {
                    foreach (var node in frontier)
                    {
                        if (node.Depth >= DriveNameCodec.MaxDepth)
                            throw new PathTooLongException();
                    }

                    var childrenByParent = await _api.ListParentsAsync(frontier.Select(n => n.SrcFolderId).ToArray(), cancellationToken).ConfigureAwait(false);
                    var nextFrontier = new List<(string SrcFolderId, string DstFolderId, int Depth)>();
                    foreach (var current in frontier)
                    {
                        if (!childrenByParent.TryGetValue(current.SrcFolderId, out var rawChildren))
                            continue;
                        var createdChildIds = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var child in rawChildren)
                        {
                            if (child.Trashed || DriveNameCodec.IsGoogleShortcut(child.MimeType)) continue;
                            if (child.IsFolder)
                            {
                                var subCopy = await _api.CreateFolderAsync(current.DstFolderId, child.Name, cancellationToken, createdChildIds).ConfigureAwait(false);
                                createdChildIds.Add(subCopy.Id);
                                nextFrontier.Add((child.Id, subCopy.Id, current.Depth + 1));
                            }
                            else
                            {
                                var copiedFile = await _api.CopyFileAsync(child.Id, current.DstFolderId, child.Name, child.ModifiedUtc, cancellationToken, child, createdChildIds).ConfigureAwait(false);
                                createdChildIds.Add(copiedFile.Id);
                            }
                        }
                    }
                    frontier = nextFrontier;
                }
            }
            catch
            {
                if (rootCreatedDirectly && !preExistingDestIds.Contains(rootCopy.Id))
                {
                    try { await _api.TrashAsync(rootCopy.Id, CancellationToken.None).ConfigureAwait(false); } catch { }
                }
                InvalidateDirectory(canonicalDestParent);
                throw;
            }

            InvalidateDirectory(canonicalDestParent);
            return true;
        }
        finally
        {
            _changeLock.Release();
        }
    }

    public async Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (normalized.Length == 0) return null;

        var resolvedFromRefresh = false;
        var resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: false).ConfigureAwait(false);
        if (resolved is null)
        {
            resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            resolvedFromRefresh = true;
        }
        if (resolved is null || resolved.Child.Item.IsFolder) return null;

        var live = await _api.GetAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
        if (live is null || live.Trashed || live.IsFolder
            || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal))
        {
            lock (_cacheGate)
            {
                InvalidateDirectoryCore(resolved.ParentPath);
                Index.Entries.TryRemove(resolved.CanonicalPath, out _);
            }
            if (resolvedFromRefresh)
                return null;

            resolved = await ResolvePathAsync(normalized, cancellationToken, refreshLeaf: true).ConfigureAwait(false);
            if (resolved is null || resolved.Child.Item.IsFolder) return null;

            live = await _api.GetAsync(resolved.Child.Item.Id, cancellationToken).ConfigureAwait(false);
            if (live is null || live.Trashed || live.IsFolder
                || !string.Equals(live.ParentId, resolved.ParentFolderId, StringComparison.Ordinal))
            {
                lock (_cacheGate)
                {
                    InvalidateDirectoryCore(resolved.ParentPath);
                    Index.Entries.TryRemove(resolved.CanonicalPath, out _);
                }
                return null;
            }
        }

        if (resolved.Child.IsGoogleDocShortcut)
        {
            var shortcutBytes = DriveNameCodec.BuildInternetShortcutBytes(live.Id, live.WebViewLink);
            var entry = new VaultEntry(resolved.CanonicalPath, false, shortcutBytes.Length, ToUtcOffset(live.ModifiedUtc), VersionToken(live), live.Id);
            lock (_cacheGate)
            {
                if (!string.Equals(VersionToken(live), VersionToken(resolved.Child.Item), StringComparison.Ordinal))
                    InvalidateDirectoryCore(resolved.ParentPath);
                Index.Entries[resolved.CanonicalPath] = entry;
            }
            return entry;
        }

        var updated = new VaultEntry(resolved.CanonicalPath, false, live.Size, ToUtcOffset(live.ModifiedUtc), VersionToken(live), live.Id);
        lock (_cacheGate)
        {
            if (!string.Equals(VersionToken(live), VersionToken(resolved.Child.Item), StringComparison.Ordinal)
                || live.Size != resolved.Child.Item.Size)
            {
                InvalidateDirectoryCore(resolved.ParentPath);
            }
            Index.Entries[resolved.CanonicalPath] = updated;
        }
        return updated;
    }

    // ---------------------------------------------------------------- Tree Warming & Search Support

    internal async Task WarmTreeAsync(CancellationToken cancellationToken = default)
    {
        var rootId = await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
        var showDocs = ShowDocs();
        PathStamp rootStamp;
        lock (_cacheGate)
            rootStamp = CapturePathStampCore("");
        var pending = new Queue<(string FolderId, string Path, int Depth, PathStamp EnqueuedStamp)>();
        pending.Enqueue((rootId, "", 0, rootStamp));
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var fetchedCount = 0;

        while (pending.Count > 0 && fetchedCount < WarmTreeMaxFolders)
        {
            var batch = new List<(string FolderId, string Path, int Depth, PathStamp EnqueuedStamp)>(DriveApi.ParentsPerQuery);
            lock (_cacheGate)
            {
                while (batch.Count < DriveApi.ParentsPerQuery && pending.Count > 0 && fetchedCount + batch.Count < WarmTreeMaxFolders)
                {
                    var current = pending.Dequeue();
                    if (CapturePathStampCore(current.Path) != current.EnqueuedStamp)
                        continue;
                    batch.Add(current);
                }
            }
            if (batch.Count == 0) continue;

            var results = await _api.ListParentsAsync(batch.Select(item => item.FolderId).ToList(), cancellationToken).ConfigureAwait(false);
            fetchedCount += batch.Count;

            var deferredDirBumps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var batchPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var batchChildFolders = new List<(string FolderId, string Path, int Depth)>();
            for (var i = 0; i < batch.Count; i++)
            {
                var (folderId, folderPath, depth, enqueuedStamp) = batch[i];
                var raw = results.TryGetValue(folderId, out var list) ? (IReadOnlyList<DriveItem>)list : [];
                var snapshot = StoreSnapshot(folderId, folderPath, raw, showDocs, enqueuedStamp, out var stored, deferredDirBumps);
                if (!stored)
                    continue;
                batchPaths.Add(folderPath);
                if (depth + 1 >= DriveNameCodec.MaxDepth) continue;
                foreach (var child in snapshot.Children)
                {
                    if (child.Item.IsFolder)
                        batchChildFolders.Add((child.Item.Id, DriveNameCodec.CombinePath(folderPath, child.WindowsName), depth + 1));
                }
            }
            if (deferredDirBumps.Count > 0 || batchChildFolders.Count > 0)
            {
                lock (_cacheGate)
                {
                    foreach (var evicted in deferredDirBumps)
                    {
                        BumpDirectoryGenerationCore(evicted);
                        if (!batchPaths.Contains(evicted))
                            _dirCache.TryRemove(evicted, out _);
                    }

                    foreach (var (childId, childPath, childDepth) in batchChildFolders)
                    {
                        if (IsParentConfirmedInCacheCore(childPath, childId, showDocs) && visited.Add(childId))
                            pending.Enqueue((childId, childPath, childDepth, CapturePathStampCore(childPath)));
                    }
                }
            }
        }
    }

    internal async Task<IReadOnlyList<VaultEntry>> SearchEntriesAsync(string rootFolder, string query, CancellationToken cancellationToken = default)
    {
        const int MaxSearchFolderRetries = 4;

        var tokens = VaultSearch.Tokens(query);
        if (tokens.Length == 0) return [];

        var normalizedRoot = DriveNameCodec.NormalizePath(rootFolder);
        string startFolderId;
        PathStamp startEnqueuedStamp;
        if (normalizedRoot.Length == 0)
        {
            startFolderId = await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
            lock (_cacheGate)
                startEnqueuedStamp = CapturePathStampCore("");
        }
        else
        {
            var resolvedRoot = await ResolvePathAsync(normalizedRoot, cancellationToken).ConfigureAwait(false);
            if (resolvedRoot is not { Child.Item.IsFolder: true })
                return [];
            startFolderId = resolvedRoot.Child.Item.Id;
            startEnqueuedStamp = resolvedRoot.Stamp;
        }

        var showDocs = ShowDocs();
        var rootSegmentCount = normalizedRoot.Length == 0 ? 0 : normalizedRoot.Count(c => c == '/') + 1;
        var found = new List<VaultEntry>();
        var pending = new Queue<(string FolderId, string Path, int Depth, PathStamp EnqueuedStamp)>();
        pending.Enqueue((startFolderId, normalizedRoot, 0, startEnqueuedStamp));
        var visited = new HashSet<string>(StringComparer.Ordinal) { startFolderId };
        var retryCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        while (pending.Count > 0)
        {
            var toFetch = new List<(string FolderId, string Path, int Depth, PathStamp EnqueuedStamp)>();
            var rejected = new List<(string FolderId, string Path, int Depth)>();
            while (pending.Count > 0 && toFetch.Count < DriveApi.ParentsPerQuery)
            {
                var current = pending.Dequeue();
                DirectorySnapshot? cached = null;
                var staleAtDequeue = false;
                List<(string FolderId, string Path, int Depth, PathStamp EnqueuedStamp)>? cachedChildFolders = null;
                lock (_cacheGate)
                {
                    if (CapturePathStampCore(current.Path) != current.EnqueuedStamp)
                    {
                        staleAtDequeue = true;
                    }
                    else if (_dirCache.TryGetValue(current.Path, out var hit)
                        && hit.FolderId == current.FolderId
                        && hit.ShowGoogleDocsShortcuts == showDocs
                        && IsAncestorChainConsistentCore(current.Path, current.FolderId, showDocs))
                    {
                        cached = hit;
                        if (current.Depth + 1 < DriveNameCodec.MaxDepth)
                        {
                            foreach (var child in hit.Children)
                            {
                                if (child.Item.IsFolder)
                                {
                                    var childPath = DriveNameCodec.CombinePath(hit.NormalizedPath, child.WindowsName);
                                    cachedChildFolders ??= [];
                                    cachedChildFolders.Add((child.Item.Id, childPath, current.Depth + 1, CapturePathStampCore(childPath)));
                                }
                            }
                        }
                    }
                }
                if (staleAtDequeue)
                {
                    rejected.Add((current.FolderId, current.Path, current.Depth));
                }
                else if (cached is not null)
                {
                    CollectEntryMatches(cached, tokens, found);
                    if (cachedChildFolders is not null)
                    {
                        foreach (var childFolder in cachedChildFolders)
                        {
                            if (visited.Add(childFolder.FolderId))
                                pending.Enqueue(childFolder);
                        }
                    }
                }
                else
                {
                    toFetch.Add(current);
                }
            }

            if (toFetch.Count > 0)
            {
                var results = await _api.ListParentsAsync(toFetch.Select(item => item.FolderId).ToList(), cancellationToken).ConfigureAwait(false);
                var deferredDirBumps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var batchPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var batchChildFolders = new List<(string FolderId, string Path, int Depth)>();
                for (var i = 0; i < toFetch.Count; i++)
                {
                    var (folderId, folderPath, depth, enqueuedStamp) = toFetch[i];
                    var raw = results.TryGetValue(folderId, out var list) ? (IReadOnlyList<DriveItem>)list : [];
                    var snapshot = StoreSnapshot(folderId, folderPath, raw, showDocs, enqueuedStamp, out var stored, deferredDirBumps);
                    if (stored)
                    {
                        batchPaths.Add(folderPath);
                        CollectEntryMatches(snapshot, tokens, found);
                        if (depth + 1 < DriveNameCodec.MaxDepth)
                        {
                            foreach (var child in snapshot.Children)
                            {
                                if (child.Item.IsFolder)
                                    batchChildFolders.Add((child.Item.Id, DriveNameCodec.CombinePath(folderPath, child.WindowsName), depth + 1));
                            }
                        }
                    }
                    else
                    {
                        rejected.Add((folderId, folderPath, depth));
                    }
                }
                if (deferredDirBumps.Count > 0 || batchChildFolders.Count > 0)
                {
                    lock (_cacheGate)
                    {
                        foreach (var evicted in deferredDirBumps)
                        {
                            BumpDirectoryGenerationCore(evicted);
                            if (!batchPaths.Contains(evicted))
                                _dirCache.TryRemove(evicted, out _);
                        }

                        foreach (var (childId, childPath, childDepth) in batchChildFolders)
                        {
                            if (visited.Contains(childId))
                                continue;
                            if (IsParentConfirmedInCacheCore(childPath, childId, showDocs))
                            {
                                visited.Add(childId);
                                pending.Enqueue((childId, childPath, childDepth, CapturePathStampCore(childPath)));
                            }
                            else
                            {
                                rejected.Add((childId, childPath, childDepth));
                            }
                        }
                    }
                }
            }

            foreach (var (rejId, rejPath, rejDepth) in rejected)
            {
                if (string.Equals(rejPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    while (true)
                    {
                        var liveRootId = normalizedRoot.Length == 0
                            ? await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false)
                            : await ResolveDirectoryIdAsync(normalizedRoot, cancellationToken, refresh: true).ConfigureAwait(false);
                        if (liveRootId is null)
                            break;

                        bool confirmed;
                        PathStamp liveRootStamp;
                        lock (_cacheGate)
                        {
                            confirmed = IsParentConfirmedInCacheCore(normalizedRoot, liveRootId, showDocs);
                            liveRootStamp = CapturePathStampCore(normalizedRoot);
                        }
                        if (!confirmed)
                        {
                            if (retryCounts.GetValueOrDefault(rejId) >= MaxSearchFolderRetries)
                                throw new IOException(Loc.T("検索中にドライブの内容が連続して更新されたため、検索を完了できませんでした。"));
                            retryCounts[rejId] = retryCounts.GetValueOrDefault(rejId) + 1;
                            continue;
                        }

                        if (string.Equals(liveRootId, rejId, StringComparison.Ordinal))
                        {
                            if (retryCounts.GetValueOrDefault(rejId) >= MaxSearchFolderRetries)
                                throw new IOException(Loc.T("検索中にドライブの内容が連続して更新されたため、検索を完了できませんでした。"));
                            retryCounts[rejId] = retryCounts.GetValueOrDefault(rejId) + 1;
                            visited.Add(liveRootId);
                            pending.Enqueue((liveRootId, normalizedRoot, 0, liveRootStamp));
                            break;
                        }

                        var nextRootRetries = Math.Max(retryCounts.GetValueOrDefault(liveRootId), retryCounts.GetValueOrDefault(rejId));
                        if (nextRootRetries >= MaxSearchFolderRetries)
                            throw new IOException(Loc.T("検索中にドライブの内容が連続して更新されたため、検索を完了できませんでした。"));
                        retryCounts[liveRootId] = nextRootRetries + 1;
                        visited.Add(liveRootId);
                        pending.Enqueue((liveRootId, normalizedRoot, 0, liveRootStamp));
                        break;
                    }
                    continue;
                }

                while (true)
                {
                    var liveIdAtPath = await ResolveDirectoryIdAsync(rejPath, cancellationToken, refresh: true).ConfigureAwait(false);
                    if (liveIdAtPath is not null)
                    {
                        bool confirmed;
                        PathStamp liveStamp;
                        lock (_cacheGate)
                        {
                            confirmed = IsParentConfirmedInCacheCore(rejPath, liveIdAtPath, showDocs);
                            liveStamp = CapturePathStampCore(rejPath);
                        }
                        if (!confirmed)
                        {
                            if (retryCounts.GetValueOrDefault(rejId) >= MaxSearchFolderRetries)
                                throw new IOException(Loc.T("検索中にドライブの内容が連続して更新されたため、検索を完了できませんでした。"));
                            retryCounts[rejId] = retryCounts.GetValueOrDefault(rejId) + 1;
                            continue;
                        }

                        if (string.Equals(liveIdAtPath, rejId, StringComparison.Ordinal))
                        {
                            if (retryCounts.GetValueOrDefault(rejId) >= MaxSearchFolderRetries)
                                throw new IOException(Loc.T("検索中にドライブの内容が連続して更新されたため、検索を完了できませんでした。"));
                            retryCounts[rejId] = retryCounts.GetValueOrDefault(rejId) + 1;
                            visited.Add(rejId);
                            pending.Enqueue((rejId, rejPath, rejDepth, liveStamp));
                            break;
                        }

                        if (visited.Add(liveIdAtPath))
                            pending.Enqueue((liveIdAtPath, rejPath, rejDepth, liveStamp));
                    }

                    string? relocatedPath = null;
                    PathStamp relocatedStamp = default;
                    lock (_cacheGate)
                    {
                        if (_idToPath.TryGetValue(rejId, out var mapped)
                            && !string.Equals(mapped, rejPath, StringComparison.OrdinalIgnoreCase)
                            && (normalizedRoot.Length == 0
                                || mapped.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                                || DriveNameCodec.IsInside(mapped, normalizedRoot))
                            && IsParentConfirmedInCacheCore(mapped, rejId, showDocs))
                        {
                            relocatedPath = mapped;
                            relocatedStamp = CapturePathStampCore(mapped);
                        }
                    }

                    if (relocatedPath is not null)
                    {
                        var relocatedAbsDepth = relocatedPath.Length == 0 ? 0 : relocatedPath.Count(c => c == '/') + 1;
                        var relocatedDepth = Math.Max(0, relocatedAbsDepth - rootSegmentCount);
                        if (relocatedAbsDepth < DriveNameCodec.MaxDepth)
                        {
                            if (retryCounts.GetValueOrDefault(rejId) >= MaxSearchFolderRetries)
                                throw new IOException(Loc.T("検索中にドライブの内容が連続して更新されたため、検索を完了できませんでした。"));
                            retryCounts[rejId] = retryCounts.GetValueOrDefault(rejId) + 1;
                            visited.Add(rejId);
                            pending.Enqueue((rejId, relocatedPath, relocatedDepth, relocatedStamp));
                        }
                    }
                    else
                    {
                        visited.Remove(rejId);
                    }
                    break;
                }
            }
        }

        return found;
    }

    private static void CollectEntryMatches(
        DirectorySnapshot snapshot,
        string[] tokens,
        List<VaultEntry> found)
    {
        foreach (var child in snapshot.Children)
        {
            var childPath = DriveNameCodec.CombinePath(snapshot.NormalizedPath, child.WindowsName);
            if (VaultSearch.Matches(child.WindowsName, tokens))
                found.Add(ToVaultEntry(childPath, child));
        }
    }

    // ---------------------------------------------------------------- Change Feed

    private HashSet<string> ApplyDriveChangesCore(IReadOnlyList<DriveChange> changes)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_cacheGate)
        {
            foreach (var change in changes)
            {
                if (_idToPath.TryGetValue(change.FileId, out var knownPath))
                {
                    if (knownPath.Length == 0)
                    {
                        folders.Add("");
                        InvalidateDirectoryCore("");
                    }
                    else
                    {
                        var parent = DriveNameCodec.ParentPath(knownPath);
                        folders.Add(parent);
                        InvalidateDirectoryCore(parent);
                        if (_dirCache.ContainsKey(knownPath)
                            || change.Item?.IsFolder == true
                            || (Index.Entries.TryGetValue(knownPath, out var knownEntry) && knownEntry.IsDirectory))
                            DropSubtreeCachesCore(knownPath);
                    }
                }

                if (change.Item?.ParentId is { Length: > 0 } parentId
                    && _idToPath.TryGetValue(parentId, out var parentPath))
                {
                    folders.Add(parentPath);
                    InvalidateDirectoryCore(parentPath);
                }
            }
        }
        return folders;
    }

    internal void ApplySiblingChangeBatch(IReadOnlyList<DriveChange>? changes, string nextPageToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Volatile.Write(ref _pageToken, nextPageToken);
        if (changes is null)
        {
            InvalidateAllListings();
            RemoteDirectoryChanged?.Invoke(null);
            return;
        }
        var folders = ApplyDriveChangesCore(changes);
        foreach (var folder in folders)
            RemoteDirectoryChanged?.Invoke(folder);
    }

    internal void ApplySiblingLocalInvalidation(string? directory, bool notifyChanged)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var normalized = string.IsNullOrEmpty(directory) || directory is "." or "*"
            ? ""
            : DriveNameCodec.NormalizePath(directory);
        InvalidateDirectoryAndDescendants(normalized);
        if (notifyChanged)
            SiblingDirectoryInvalidated?.Invoke(normalized);
    }

    public async Task<bool> IsReadOnlyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var rootId = await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
            return !await _api.CanEditFolderAsync(rootId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (!Cancellation.IsRequested(error, cancellationToken))
        {
            return false;
        }
    }

    public async Task<IReadOnlyCollection<string>?> ChangedDirectoriesAsync(CancellationToken cancellationToken = default)
    {
        await _changesGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ResolveRootIdAsync(cancellationToken).ConfigureAwait(false);
            var currentToken = Volatile.Read(ref _pageToken);
            if (currentToken is null)
            {
                var diskToken = await ReadPageTokenAsync(cancellationToken).ConfigureAwait(false);
                currentToken = Interlocked.CompareExchange(ref _pageToken, diskToken, null) ?? diskToken;
            }
            if (string.IsNullOrEmpty(currentToken))
                return await StartOverChangesAsync(cancellationToken).ConfigureAwait(false);

            IReadOnlyList<DriveChange> changes;
            string next;
            try
            {
                (changes, next) = await _api.ChangesAsync(currentToken, cancellationToken).ConfigureAwait(false);
            }
            catch (DriveApiException error) when (error.StatusCode is HttpStatusCode.Gone or HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
            {
                Console.Error.WriteLine($"Drive change feed restarting ({(int)error.StatusCode}): {Windows.AppLog.Describe(error)}");
                return await StartOverChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            var folders = ApplyDriveChangesCore(changes);

            Volatile.Write(ref _pageToken, next);
            SavePageToken(next);

            foreach (var folder in folders)
                RemoteDirectoryChanged?.Invoke(folder);
            DriveBackendFactory.NotifySiblingChangeBatch(this, changes, next);

            return folders;
        }
        finally
        {
            _changesGate.Release();
        }
    }

    private async Task<IReadOnlyCollection<string>?> StartOverChangesAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _pageToken, null);
        var next = await _api.StartPageTokenAsync(cancellationToken).ConfigureAwait(false);
        InvalidateAllListings();
        Volatile.Write(ref _pageToken, next);
        SavePageToken(next);
        RemoteDirectoryChanged?.Invoke(null);
        DriveBackendFactory.NotifySiblingChangeBatch(this, changes: null, next);
        return null;
    }

    private async Task<string?> ReadPageTokenAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_pageTokenFile)) return null;
        try
        {
            var text = (await File.ReadAllTextAsync(_pageTokenFile, cancellationToken).ConfigureAwait(false)).Trim();
            if (_cursorAccount is null) return text.Length == 0 ? null : text;
            var lines = text.Split('\n', 2);
            return lines.Length == 2 && lines[0].Trim() == _cursorAccount ? lines[1].Trim() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not read Drive change cursor: {Windows.AppLog.Describe(error)}");
            return null;
        }
    }

    private void SavePageToken(string token)
    {
        try
        {
            var payload = _cursorAccount is null ? token : _cursorAccount + "\n" + token;
            GoogleAuth.WriteAtomically(_pageTokenFile, Encoding.UTF8.GetBytes(payload));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not save Drive change cursor: {Windows.AppLog.Describe(error)}");
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }
}
