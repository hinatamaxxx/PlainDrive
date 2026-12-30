using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.ComponentModel;
using System.Threading.Channels;
using CryptDrive.Vault;
using Vanara.InteropServices;
using Vanara.PInvoke;
using static Vanara.PInvoke.CldApi;
using static Vanara.PInvoke.Kernel32;

namespace CryptDrive.Windows;

public sealed record DownloadActivity(int Waiting, int Active, long BytesReceived, string? Current)
{
    public bool IsBusy => Waiting > 0 || Active > 0;
}

public sealed class CloudFilesProvider : IDisposable
{
    private readonly string _root;
    private readonly IVaultBackend _vault;

    // ---------------------------------------------------------------- Consolidated state dictionaries

    // Per-file state (keyed by full local path, OrdinalIgnoreCase)
    /// <summary>Every yes/no fact about one path, in one word per path (<see cref="PathMark"/>).</summary>
    private readonly PathMarks _marks = new();
    private readonly ConcurrentDictionary<string, byte> _remoteDeletes = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Renames the provider makes itself (following remote case changes): Windows asks about them, vault is left untouched.</summary>
    private readonly ConcurrentDictionary<string, byte> _remoteRenames = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Lightweight O(1) tickets captured in NotifyRename (0 bytes hashed inside the 60s CFAPI callback).</summary>
    private readonly ConcurrentDictionary<string, RenameTicket> _renamedInSync = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Files a save renamed another over (R-3), keyed by full path with TickCount64 expiry (no un-cancellable Task.Delay).</summary>
    private readonly ConcurrentDictionary<string, long> _replacedByRenameTicks = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Deletes already acknowledged as no-op in NOTIFY_DELETE (undelete, transient, replaced-by-rename, remote-delete) so NOTIFY_DELETE_COMPLETION skips cloud delete.</summary>
    private readonly ConcurrentDictionary<string, byte> _suppressedDeleteCompletions = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Directory flags captured during NOTIFY_DELETE so NOTIFY_DELETE_COMPLETION knows file vs directory even after local removal.</summary>
    private readonly ConcurrentDictionary<string, bool> _pendingDeleteIsDir = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Out-of-root rename metadata captured during NOTIFY_RENAME and kept until NOTIFY_RENAME_COMPLETION finishes cloud deletion.</summary>
    private readonly ConcurrentDictionary<string, PendingOutOfRootRename> _pendingOutOfRootRenames = new(StringComparer.OrdinalIgnoreCase);
    private sealed record PendingOutOfRootRename(bool IsDirectory, string TargetPath)
    {
        private int _claimed;
        public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;
    }
    /// <summary>The hydration queue's members (its Count is polled by the window, and may be a whole pinned tree: not among <see cref="_marks"/>).</summary>
    private readonly ConcurrentDictionary<string, byte> _hydrating = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Cached remote plain SHA-256 values (from background comparison or Pending remote comparisons) to prevent repeated downloads.</summary>
    private readonly ConcurrentDictionary<string, VaultHash> _vaultHashes = new(StringComparer.OrdinalIgnoreCase);

    internal PathMarks MarksForTesting => _marks;

    /// <summary>
    /// What is known of one path. A new fact goes into <see cref="MovesWithFile"/> or <see cref="EndsWithFile"/> when it is
    /// about the file, and into neither when it belongs to the work that set it (which takes it off itself).
    /// </summary>
    [Flags]
    internal enum PathMark
    {
        None = 0,
        /// <summary>The three-way rule could not settle it now (照合待ち): looked at again on next folder refresh.</summary>
        Pending = 1,
        /// <summary>Its sending/marking failed or was deferred: tried again with the next scan.</summary>
        Retry = 2,
        /// <summary>Changed here, and its vault copy also changed elsewhere.</summary>
        ChangedElsewhere = 4,
        /// <summary>Changed again while being sent: looked at once more when the send finishes.</summary>
        ChangedWhileSending = 8,
        /// <summary>"Free up space" was seen on it already (its data is let go once).</summary>
        Unpinned = 16,
        /// <summary>Deleted locally while being sent: the version just sent is deleted from the vault once the send completes (R-2).</summary>
        DeletedWhileSending = 32,
        /// <summary>A folder renamed with vault agreement, to mark IN_SYNC once Windows completes the local rename.</summary>
        RenamedFolder = 64,
        /// <summary>Being sent now, by the one <see cref="UploadWhenReadyCoreAsync"/> that put this mark on.</summary>
        Sending = 128,
        /// <summary>Waiting for, or in, the background comparison (<see cref="KeptCheckWorkerAsync"/>).</summary>
        KeptCheck = 256,

        MovesWithFile = Pending | Retry | ChangedElsewhere | ChangedWhileSending | Unpinned,
        EndsWithFile = MovesWithFile | DeletedWhileSending | RenamedFolder
    }

    /// <summary>One <see cref="PathMark"/> word per path. Each change is one compare-and-swap, so marks set by other threads meanwhile are never lost.</summary>
    internal sealed class PathMarks
    {
        private readonly ConcurrentDictionary<string, PathMark> _words = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Changes the path's word in one step; returns what it was.</summary>
        public PathMark Update(string path, Func<PathMark, PathMark> change)
        {
            while (true)
            {
                var known = _words.TryGetValue(path, out var before);
                var after = change(before);
                if (after == before
                    || (!known ? _words.TryAdd(path, after)
                        : after == PathMark.None ? _words.TryRemove(new KeyValuePair<string, PathMark>(path, before))
                        : _words.TryUpdate(path, after, before)))
                    return before;
            }
        }

        public void Set(string path, PathMark marks) => Update(path, word => word | marks);

        /// <summary>Takes the marks off; those that were on.</summary>
        public PathMark Take(string path, PathMark marks) => Update(path, word => word & ~marks) & marks;

        public bool Has(string path, PathMark marks) => _words.TryGetValue(path, out var word) && (word & marks) != 0;

        public bool Any(PathMark marks) => _words.Any(pair => (pair.Value & marks) != 0);

        public List<string> With(PathMark marks) => _words.Where(pair => (pair.Value & marks) != 0).Select(pair => pair.Key).ToList();
    }

    // Per-directory / per-relative-path / operational tracking dictionaries
    private readonly ConcurrentDictionary<string, byte> _knownDirectories = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Folders whose last look failed: retried on next refresh round (final audit T0-4).</summary>
    private readonly ConcurrentDictionary<string, byte> _failedDirectories = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>One look at a folder at a time.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _reconciling = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Files currently being uploaded (relative path -> sequence number for CurrentUpload ordering).</summary>
    private readonly ConcurrentDictionary<string, long> _sendingNow = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Contiguous byte offset hydrated from offset 0 per relative path (prevents MP4 moov-seek false download activity).</summary>
    private readonly ConcurrentDictionary<string, long> _fetchContiguousEnd = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _blockedHydrationLog = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Active CryptDrive-initiated hydrations (online file open from VaultExplorerWindow) receiving chunk progress, pause, and cancel.</summary>
    private readonly ConcurrentDictionary<string, UserHydrationObserver> _activeUserHydrations = new(StringComparer.OrdinalIgnoreCase);
    private sealed record UserHydrationObserver(CryptDrive.Upload.TransferJob Job, Action<long, long> OnProgress, CancellationToken Token)
    {
        private int _abortedForPause;
        public void MarkAbortedForPause() => Interlocked.Exchange(ref _abortedForPause, 1);
        public bool TakeAbortedForPause() => Interlocked.Exchange(ref _abortedForPause, 0) != 0;
    }
    /// <summary>Active explorer uploads waited on during teardown.</summary>
    private readonly ConcurrentDictionary<Task, byte> _uploads = new();
    /// <summary>Fire-and-forget callbacks/tasks drained after CfDisconnectSyncRoot (post-audit P0-2a).</summary>
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    /// <summary>Strict FIFO queue serializing NOTIFY_DELETE_COMPLETION and out-of-root NOTIFY_RENAME_COMPLETION so child cloud deletes finish before parent DeleteEmptyDirectoryAsync.</summary>
    private readonly object _completionOrderGate = new();
    private Task _completionTail = Task.CompletedTask;

    // ---------------------------------------------------------------- Unified DPAPI SyncState (baselines + conflict copies)

    /// <summary>
    /// Unified DPAPI-sealed sync state for this folder (common ancestors + pending conflict copies),
    /// kept sealed across restarts (<see cref="SyncState"/>) with 500ms debounced persistence.
    /// </summary>
    internal SyncState SyncState => LazyInitializer.EnsureInitialized(ref _syncState, ref _syncStateGate,
        () => new SyncState(BaselineFile ?? SyncState.FileFor(_root, VaultId), VaultId, SyncStateFlushDelay));
    private SyncState? _syncState;
    private object? _syncStateGate;

    /// <summary>Debounce delay for routine <see cref="SyncState"/> saves (500 ms in production; tests may override).</summary>
    internal TimeSpan SyncStateFlushDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The common ancestor a vault's entry makes, bound to this vault and to the entry's object and version (contract D).</summary>
    private SyncBaseline BaselineOf(VaultEntry entry, string? plainSha256, long length, string? localFileId) =>
        new(VaultId, entry.ObjectId ?? "", entry.Revision ?? "", plainSha256, length, localFileId);

    /// <summary>What reads the files of the folder and gives them the vault's version (Windows' Cloud Files; a stand-in in the tests).</summary>
    internal IPlaceholderSystem Placeholders { get; init; } = WindowsPlaceholders.Instance;

    /// <summary>
    /// Whether the file is to be looked at again (sent, compared or settled): changed while sent, changed here and
    /// elsewhere, waiting, or tried again with the next minute's scan (for the tests).
    /// </summary>
    internal bool IsDirty(string localPath) =>
        _marks.Has(localPath, PathMark.ChangedWhileSending | PathMark.ChangedElsewhere | PathMark.Pending | PathMark.Retry);

    /// <summary>Where <see cref="SyncState"/> is kept (the tests' own file; else under %LOCALAPPDATA%).</summary>
    public string? BaselineFile { get; init; }

    /// <summary>Work owed once, in one word changed atomically (each bit on its own).</summary>
    [Flags]
    private enum Owed
    {
        /// <summary>The folders kept here were not walked yet (<see cref="StartupWalk"/>).</summary>
        StartupWalk = 1,
        /// <summary>Changes made while the bridge was not connected were not sent yet (the first whole scan sends them).</summary>
        OfflineChanges = 2,
        /// <summary>Changes the watcher lost, or a folder that could not be read: the next scan looks for them.</summary>
        Rescan = 4,
        /// <summary>Stale offline pins of a newly registered root.</summary>
        ClearPins = 8,
        /// <summary>Every shown folder is looked at (registered again after its vault was locked: the folders kept hold only part of their names).</summary>
        FullLook = 16,
        /// <summary>The lock's note of the files kept in sync is still there (pruned after each pinned scan).</summary>
        KeptNote = 32
    }
    private int _owed = (int)(Owed.StartupWalk | Owed.OfflineChanges);
    private bool Owes(Owed work) => (Volatile.Read(ref _owed) & (int)work) != 0;
    private bool TakeOwed(Owed work) => (Interlocked.And(ref _owed, ~(int)work) & (int)work) != 0;
    private void Owe(Owed work, bool owed = true)
    {
        if (owed) Interlocked.Or(ref _owed, (int)work);
        else Interlocked.And(ref _owed, ~(int)work);
    }

    private int _disposed;
    private readonly object _stopBridgeLock = new();
    private Task? _stopBridgeTask;
    private CF_CONNECTION_KEY _connectionKey;
    private bool _connected;
    private CF_CALLBACK_REGISTRATION[]? _callbacks;
    private FileSystemWatcher? _watcher;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _refreshTask;
    private readonly Channel<string> _hydrationQueue = Channel.CreateUnbounded<string>();
    private readonly SemaphoreSlim _pinScanSignal = new(0);
    private Task[] _backgroundTasks = [];
    private const int HydrationWorkers = 2;
    private const int PlaceholderBatchSize = 64;
    private const long ReplacedByRenameWindowMs = 60_000;
    private const FileAttributes PinnedAttribute = (FileAttributes)0x00080000;
    private const FileAttributes RecallOnDataAccessAttribute = (FileAttributes)0x00400000;
    private const uint FileWriteData = 0x0002;

    /// <summary>Name of the vault in Explorer's navigation pane.</summary>
    public string DisplayName { get; init; } = AppBrand.Name;

    /// <summary>The vault's id, for the records of <see cref="Activity"/>.</summary>
    public string VaultId { get; init; } = "";

    /// <summary>
    /// Where what the user did in the folder is written for the notification area's "最近のアクティビティ" (files sent,
    /// fetched, moved, renamed, deleted, uploads that failed); null: nothing is written.
    /// </summary>
    public CryptDrive.Upload.ActivityLog? Activity { get; init; }

    public CloudFilesProvider(string root, IVaultBackend vault)
        => (_root, _vault) = (Path.GetFullPath(root), vault);

    /// <summary>The folder this provider shows the vault in (a full path).</summary>
    public string Root => _root;

    /// <summary>Refresh only the upload destination after a direct API transfer.
    /// Creates metadata placeholders without waiting for the full background scan.</summary>
    public Task RefreshDirectoryAsync(string directory)
    {
        // (disconnected: nothing to look at any more, and nothing to fail for)
        if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        _shutdown.Token.ThrowIfCancellationRequested();
        directory = directory.Replace('\\', '/').Trim('/');
        if (directory.Split('/').Any(part => part is "." or "..") || directory.Contains(':'))
            throw new ArgumentException("Invalid refresh directory.", nameof(directory));
        (_vault as PassthroughDriveBackend)?.InvalidateDirectoryAndDescendants(directory);
        return Track(ReconcileDirectoryAsync(directory));
    }

    /// <summary>Keeps <paramref name="work"/> among <see cref="_inFlight"/> until it ends.</summary>
    private Task Track(Task work) => TrackIn(_inFlight, work);

    private Task EnqueueOrderedCompletionAsync(Func<Task> step)
    {
        Task previous;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_completionOrderGate)
        {
            previous = _completionTail;
            _completionTail = gate.Task;
        }
        return Track(RunAfterAsync(previous, gate, step));

        static async Task RunAfterAsync(Task prior, TaskCompletionSource completion, Func<Task> work)
        {
            try
            {
                await prior.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await work().ConfigureAwait(false);
            }
            finally
            {
                completion.TrySetResult();
            }
        }
    }

    private static Task TrackIn(ConcurrentDictionary<Task, byte> running, Task work)
    {
        if (work.IsCompleted) return work;
        running.TryAdd(work, 0);
        _ = work.ContinueWith(done => running.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return work;
    }

    /// <summary>Records a full path replaced by atomic rename-over with a 60s tick window (zero leaked timers).</summary>
    private void MarkReplacedByRename(string fullPath)
    {
        PruneExpiredReplacedByRename();
        _replacedByRenameTicks[fullPath] = Environment.TickCount64;
    }

    private bool TryTakeReplacedByRename(string fullPath) =>
        _replacedByRenameTicks.TryRemove(fullPath, out var ticks) && Environment.TickCount64 - ticks <= ReplacedByRenameWindowMs;

    private bool IsReplacedByRename(string fullPath)
    {
        if (!_replacedByRenameTicks.TryGetValue(fullPath, out var ticks)) return false;
        if (Environment.TickCount64 - ticks <= ReplacedByRenameWindowMs) return true;
        _replacedByRenameTicks.TryRemove(fullPath, out _);
        return false;
    }

    private void PruneExpiredReplacedByRename()
    {
        var now = Environment.TickCount64;
        foreach (var (path, ticks) in _replacedByRenameTicks)
            if (now - ticks > ReplacedByRenameWindowMs) _replacedByRenameTicks.TryRemove(path, out _);
    }

    /// <summary>Clears all cached per-file/per-subtree state for <paramref name="relativePath"/> after deletion.</summary>
    private void ClearFileState(string relativePath)
    {
        var fullPath = relativePath.Length == 0 ? _root : Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        foreach (var path in _marks.With(PathMark.EndsWithFile))
            if (IsAtOrBelow(path, fullPath, Path.DirectorySeparatorChar)) _marks.Take(path, PathMark.EndsWithFile);
        RemoveBelow(_vaultHashes, fullPath, Path.DirectorySeparatorChar);
        RemoveBelow(_renamedInSync, fullPath, Path.DirectorySeparatorChar);
        RemoveBelow(_replacedByRenameTicks, fullPath, Path.DirectorySeparatorChar);
        RemoveBelow(_pendingOutOfRootRenames, fullPath, Path.DirectorySeparatorChar);
        RemoveBelow(_fetchContiguousEnd, relativePath, '/');
        if (relativePath.Length > 0) RemoveBelow(_knownDirectories, relativePath, '/');
        if (_keptAtLock is { } kept) RemoveBelow(kept, relativePath, '/');
    }

    /// <summary>
    /// Moves all cached per-path state (including folder descendants) and unified <see cref="SyncState"/> entries
    /// from <paramref name="oldPath"/> to <paramref name="newPath"/>.
    /// </summary>
    internal void FollowRename(string oldPath, string newPath) => MoveFileState(oldPath, newPath);

    private void MoveFileState(string oldPath, string newPath)
    {
        if (string.Equals(oldPath, newPath, StringComparison.Ordinal)) return;
        // (a file replaced there had its space freed, not this one)
        if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase)) _marks.Take(newPath, PathMark.Unpinned);
        foreach (var path in _marks.With(PathMark.MovesWithFile))
            if (IsAtOrBelow(path, oldPath, Path.DirectorySeparatorChar))
                _marks.Set(newPath + path[oldPath.Length..], _marks.Take(path, PathMark.MovesWithFile));
        MoveBelow(_vaultHashes, oldPath, newPath, Path.DirectorySeparatorChar);
        if (!IsUnderRoot(oldPath)) return;
        var oldRel = RelativePath(oldPath);
        if (IsUnderRoot(newPath))
        {
            var newRel = RelativePath(newPath);
            MoveBelow(_pendingOutOfRootRenames, oldPath, newPath, Path.DirectorySeparatorChar);
            if (oldRel.Length > 0 && newRel.Length > 0)
                MoveBelow(_knownDirectories, oldRel, newRel, '/');
            SyncState.Move(oldRel, newRel);
            if (_keptAtLock is { } kept) MoveBelow(kept, oldRel, newRel, '/');
        }
        else
        {
            RemoveBelow(_pendingOutOfRootRenames, oldPath, Path.DirectorySeparatorChar);
            if (oldRel.Length > 0) RemoveBelow(_knownDirectories, oldRel, '/');
            SyncState.RemoveCopy(oldRel);
            _keptAtLock?.TryRemove(oldRel, out _);
        }
    }

    /// <summary>The file stands for the vault's version again: nothing of an earlier look at it is kept.</summary>
    private void ForgetEarlierLook(string fullPath, string relativePath)
    {
        _marks.Take(fullPath, PathMark.Pending);
        _vaultHashes.TryRemove(fullPath, out _);
        _keptAtLock?.TryRemove(relativePath, out _);
    }

    /// <summary>Whether <paramref name="key"/> is <paramref name="path"/> or lies below it (below nothing, when it is empty).</summary>
    private static bool IsAtOrBelow(string key, string path, char separator) =>
        key.StartsWith(path, StringComparison.OrdinalIgnoreCase)
        && (key.Length == path.Length || (path.Length > 0 && key[path.Length] == separator));

    private static void RemoveBelow<T>(ConcurrentDictionary<string, T> map, string path, char separator)
    {
        foreach (var key in map.Keys)
            if (IsAtOrBelow(key, path, separator)) map.TryRemove(key, out _);
    }

    private static void MoveBelow<T>(ConcurrentDictionary<string, T> map, string oldPath, string newPath, char separator)
    {
        foreach (var key in map.Keys)
            if (IsAtOrBelow(key, oldPath, separator) && map.TryRemove(key, out var value)) map[newPath + key[oldPath.Length..]] = value;
    }

    /// <summary>
    /// Disconnects and then drains (post-audit P0-2a): <paramref name="disconnect"/> (true: never connected, or Windows
    /// confirmed the disconnection) is tried again after <paramref name="retryDelay"/> until it succeeds or
    /// <paramref name="maxAttempts"/> is reached, and only then is every worker waited for (<paramref name="drain"/>).
    /// </summary>
    internal static async Task DisconnectAndDrainAsync(Func<bool> disconnect, Func<Task> retryDelay, Func<Task> drain, int maxAttempts = 60)
    {
        var disconnected = false;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (disconnect())
            {
                disconnected = true;
                break;
            }
            if (attempt + 1 < maxAttempts)
                await retryDelay().ConfigureAwait(false);
        }
        if (!disconnected)
            throw new BridgeTeardownException($"Sync root could not be disconnected after {maxAttempts} attempts.");
        await drain().ConfigureAwait(false);
    }

    public void Start() => Start(canConnect: null);

    /// <summary>
    /// Starts the provider. <paramref name="canConnect"/> (post-audit P0-2a) is asked right before Windows is told about
    /// the folder: false (its account's admission ended meanwhile) and nothing is connected
    /// (<see cref="Google.GoogleSessionChangedException"/>).
    /// </summary>
    public void Start(Func<bool>? canConnect)
    {
        Directory.CreateDirectory(_root);
        MarkNotContentIndexed(_root);
        if (Path.GetDirectoryName(_root) is { } parent && Path.GetFileName(parent).Equals(AppBrand.DefaultSyncFolderName, StringComparison.OrdinalIgnoreCase))
            MarkNotContentIndexed(parent);
        // Taken out of Explorer while its vault was locked (LockedExplorerFolder): registered again, what is kept here keeps
        // its pins, and the folders kept (holding data of this PC) get back the names removed while locked.
        // (the files kept here that were in the vault at the lock: read now. The note stays until each file it names is a
        // placeholder again, pruned after each pinned scan: a lock, or CryptDrive quitting, before a large one is checked
        // keeps it, and the lock's own note goes on with it, LockedExplorerFolder.RecordKeptInSync)
        _ = KeptAtLock;
        // (the mark is only looked at here, and taken once the folder is connected again below: taken first, a registration
        // or a connection that failed left no mark for the start tried 10 seconds later, which then took the kept folders'
        // pins for stale ones and cleared them, Fable L-2)
        var hiddenWhileLocked = LockedExplorerFolder.HasHiddenMark(_root);
        Owe(Owed.KeptNote, LockedExplorerFolder.HasKeptNote(_root));
        Owe(Owed.ClearPins, !hiddenWhileLocked && !ShellSyncRootRegistration.IsRegistered(_root));
        RegisterSyncRoot();

        _callbacks =
        [
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = FetchData },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS, Callback = FetchPlaceholders },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE, Callback = NotifyDelete },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE_COMPLETION, Callback = NotifyDeleteCompletion },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME, Callback = NotifyRename },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME_COMPLETION, Callback = NotifyRenameCompletion },
            CF_CALLBACK_REGISTRATION.CF_CALLBACK_REGISTRATION_END
        ];
        if (canConnect?.Invoke() == false) throw new Google.GoogleSessionChangedException();
        CfConnectSyncRoot(
            _root,
            _callbacks,
            IntPtr.Zero,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH | CF_CONNECT_FLAGS.CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION | CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO,
            out _connectionKey).ThrowIfFailed();
        _connected = true;
        Owe(Owed.FullLook, LockedExplorerFolder.TakeHiddenMark(_root, keepKeptNote: true) || hiddenWhileLocked);

        // 1-pass startup walk (ClearStalePins + ApplyNotContentIndexed + RememberKeptFolders) BEFORE enabling watcher,
        // preventing self-generated attribute-change event storms right after start.
        _knownDirectories[string.Empty] = 0;
        try { StartupWalk(); }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception error) { Console.Error.WriteLine($"Startup folder walk failed: {AppLog.Describe(error)}"); }

        _watcher = new FileSystemWatcher(_root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
            InternalBufferSize = 64 * 1024
        };
        _watcher.Created += (_, args) => _ = Track(LocalCreatedAsync(args));
        _watcher.Changed += LocalChanged;
        _watcher.Renamed += (_, args) => _ = Track(LocalRenamedAsync(args));
        // (a file of this PC's that is no placeholder yet, sent already, deleted here: Windows asks the provider nothing
        // about it, and the vault kept it, R-2)
        _watcher.Deleted += (_, args) => { if (!IsLocalOnly(args.FullPath)) _ = Track(LocalDeletedAsync(args.FullPath)); };
        // Pinning a large folder changes thousands of files at once and can overflow the watcher. What it lost is not
        // only pins: a file made or changed here whose event was lost was never queued for sending. The scan that
        // follows looks for those too.
        _watcher.Error += (_, _) =>
        {
            Owe(Owed.Rescan);
            _pinScanSignal.Release();
        };
        _watcher.EnableRaisingEvents = true;

        _backgroundTasks =
        [
            PinScanLoopAsync(),
            .. Enumerable.Range(0, HydrationWorkers).Select(_ => HydrationWorkerAsync())
        ];
        _refreshTask = RefreshLoopAsync();
    }

    /// <summary>
    /// Combined 1-pass startup walk: clears stale offline pins on a newly registered root, sets
    /// <c>FILE_ATTRIBUTE_NOT_CONTENT_INDEXED</c> to stop Windows Search from triggering unintended hydrations,
    /// and records already-populated directories in <see cref="_knownDirectories"/> before the first refresh.
    /// Executed before <see cref="FileSystemWatcher.EnableRaisingEvents"/> is enabled.
    /// </summary>
    private void StartupWalk()
    {
        var clearPins = TakeOwed(Owed.ClearPins);
        var cleared = 0;
        var rootInfo = new DirectoryInfo(_root);
        if (clearPins && ClearPinIfPinned(rootInfo.FullName, rootInfo.Attributes)) cleared++;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(rootInfo);
        while (pending.Count > 0)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            if (!IsLocalOnly(directory.FullName))
                _knownDirectories[RelativePath(directory.FullName)] = 0;
            MarkNotContentIndexed(directory.FullName);
            FileSystemInfo[] entries;
            try { entries = directory.EnumerateFileSystemInfos().ToArray(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null) continue;
                var attributes = entry.Attributes;
                if (clearPins && ClearPinIfPinned(entry.FullName, attributes)) cleared++;
                if ((attributes & FileAttributes.NotContentIndexed) == 0) MarkNotContentIndexed(entry.FullName);
                if (entry is DirectoryInfo child) pending.Push(child);
            }
        }
        TakeOwed(Owed.StartupWalk);
        if (cleared > 0) Console.WriteLine($"Cleared {cleared} leftover offline pin(s) on newly registered sync root {AppLog.Redacted(_root)}.");
    }

    /// <summary>
    /// Windows leaves hydrating "Always keep on this device" files to the provider. Pinned
    /// folders hand their pin to thousands of children, so besides watcher events the local
    /// tree is walked at startup and every minute to find pinned files that are not local yet.
    /// The walk also remembers which folders are populated, which is lost when the bridge restarts.
    /// </summary>
    private async Task PinScanLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            // (only the provider's own shutdown ends the loop: a request that got no answer in time is a failed scan, tried again)
            try
            {
                PruneExpiredReplacedByRename();
                await Task.Run(ScanPinnedFiles, _shutdown.Token);
                // (the lock's note keeps the files not made placeholders again yet; it goes once none is left)
                if (Owes(Owed.KeptNote)) Owe(Owed.KeptNote, LockedExplorerFolder.PruneKeptInSync(_root, VaultId, _shutdown.Token));
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
            catch (Exception error) { Console.Error.WriteLine($"Pinned file scan failed: {AppLog.Describe(error)}"); }
            // Files that could not be sent (no network, the cloud busy) are tried again; after one of Drive's limits,
            // only once it may have passed.
            if (DateTime.UtcNow >= _uploadsPausedUntil)
                foreach (var path in _marks.With(PathMark.Retry))
                    if (_marks.Take(path, PathMark.Retry) != 0) _ = UploadWhenReadyAsync(path);
            try { await _pinScanSignal.WaitAsync(TimeSpan.FromMinutes(1), _shutdown.Token); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
            while (_pinScanSignal.Wait(0)) { }
        }
    }

    private static bool ClearPinIfPinned(string fullPath, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0 || (attributes & PinnedAttribute) == 0) return false;
        try
        {
            using var handle = CreateFile(fullPath, Kernel32.FileAccess.FILE_WRITE_DATA | Kernel32.FileAccess.FILE_READ_ATTRIBUTES,
                FileShare.Read | FileShare.Write | FileShare.Delete, null, FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_BACKUP_SEMANTICS);
            if (handle.IsInvalid) return false;
            return CfSetPinState(handle, CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE).Succeeded;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void MarkNotContentIndexed(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.NotContentIndexed) == 0)
                File.SetAttributes(path, attributes | FileAttributes.NotContentIndexed);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void ScanPinnedFiles()
    {
        // The first walk after connecting also finds what was written to the sync root while the bridge was
        // not connected (for example while the vault was locked) and sends it to the vault.
        // (and the walk after the watcher lost events: what was made or changed here meanwhile was never queued)
        var sendOfflineChanges = Owes(Owed.OfflineChanges) | TakeOwed(Owed.Rescan);
        var sent = 0;
        var queued = 0;
        // (a branch that could not be listed now: what was made there while not connected is looked for again with the
        // next scan, instead of being taken as looked at, GPT W-13)
        var unread = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(_root));
        while (pending.Count > 0)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            FileSystemInfo[] entries;
            try { entries = directory.EnumerateFileSystemInfos().ToArray(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!FileHandles.IsCloudFileError(error)) unread++;
                continue;
            }
            _knownDirectories[RelativePath(directory.FullName)] = 0;
            foreach (var entry in entries)
            {
                if (IsLocalOnly(entry.FullName)) continue;
                if (entry is FileInfo && TransientSyncFiles.IsIgnoredForCloudSync(entry.Name)) continue;
                // A junction or a symbolic link to a folder is not the vault's: never sent, nor followed (it may loop back
                // into the folder, or lead to the rest of the PC). Cloud placeholders are reparse points too, without a target.
                if (entry is DirectoryInfo { LinkTarget: not null }) continue;
                var attributes = entry.Attributes;
                if (sendOfflineChanges && IsLocalChange(entry.FullName, attributes))
                {
                    try
                    {
                        if (entry is DirectoryInfo created) AddLocalDirectoryAsync(created.FullName).GetAwaiter().GetResult();
                        else _ = UploadWhenReadyAsync(entry.FullName);
                        sent++;
                    }
                    catch (Exception error) when (!Cancellation.IsRequested(error, _shutdown.Token)) { Console.Error.WriteLine($"Could not send {AppLog.Redacted(RelativePath(entry.FullName))}: {AppLog.Describe(error)}"); }
                }
                // Every folder is looked into (Wave 3, R-1): the provider's own listing of a folder Windows has not populated
                // asks the vault for nothing (checked live), and a folder made here is marked "not populated" as well, with
                // files of this PC in it whose changes while the vault was locked must be sent. (Up to Wave 3 this test
                // read RECALL_ON_OPEN, which a Cloud Files folder never has: every folder was looked into all along.)
                if (entry is DirectoryInfo child) pending.Push(child);
                else if (NeedsHydration(attributes) && QueueHydration(entry.FullName)) queued++;
                else if (NeedsDehydration(attributes)) ReleaseFreedFile(entry.FullName);
            }
        }
        if (queued > 0) Console.WriteLine($"Keeping {queued} pinned file(s) on this device; downloading in the background.");
        if (sendOfflineChanges)
        {
            TakeOwed(Owed.OfflineChanges);
            if (sent > 0) Console.WriteLine($"Sending {sent} item(s) changed while the vault was not connected.");
            if (unread > 0) Owe(Owed.Rescan);
        }
    }

    /// <summary>
    /// A file or folder created locally (not a placeholder yet), or a local file whose changes were not sent
    /// (including partially-hydrated dirty placeholders that still carry <c>RECALL_ON_DATA_ACCESS</c>).
    /// </summary>
    private static bool IsLocalChange(string fullPath, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0) return true;
        if ((attributes & FileAttributes.Directory) != 0) return false;
        if ((attributes & (RecallOnDataAccessAttribute | FileAttributes.Offline)) != 0)
            return !IsInSyncPlaceholder(fullPath) && HasModifiedPlaceholderData(fullPath);
        return !IsInSyncPlaceholder(fullPath);
    }

    private string RelativePath(string fullPath) =>
        fullPath.Length <= _root.Length ? string.Empty : Path.GetRelativePath(_root, fullPath).Replace(Path.DirectorySeparatorChar, '/');

    private static bool NeedsHydration(FileAttributes attributes) =>
        (attributes & FileAttributes.Directory) == 0 && (attributes & PinnedAttribute) != 0 &&
        (attributes & (RecallOnDataAccessAttribute | FileAttributes.Offline)) != 0;

    /// <summary>
    /// Marks a file or folder (recursively) "Always keep on this device" as Explorer does;
    /// the pin scan then downloads it in the background.
    /// </summary>
    public void Pin(string relativePath) => SetKeepOnDevice(relativePath, keep: true);

    /// <summary>
    /// Explorer's "Always keep on this device" (<paramref name="keep"/>) or "Free up space".
    /// The pin scan downloads or releases the files in the background.
    /// </summary>
    public void SetKeepOnDevice(string relativePath, bool keep)
    {
        var fullPath = relativePath.Length == 0 ? _root : Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var isDirectory = Directory.Exists(fullPath);
        if (!isDirectory && !File.Exists(fullPath)) throw new FileNotFoundException("Cloud file not found.", fullPath);
        using var handle = CreateFile(fullPath, Kernel32.FileAccess.FILE_WRITE_DATA | Kernel32.FileAccess.FILE_READ_ATTRIBUTES,
            FileShare.Read | FileShare.Write | FileShare.Delete, null, FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_BACKUP_SEMANTICS);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open an item to change where it is kept.");
        CfSetPinState(handle, keep ? CF_PIN_STATE.CF_PIN_STATE_PINNED : CF_PIN_STATE.CF_PIN_STATE_UNPINNED,
            isDirectory ? CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_RECURSE : CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE).ThrowIfFailed();
        _pinScanSignal.Release();
    }

    private readonly ConcurrentDictionary<long, string> _activeDownloads = new();
    private long _downloadedBytes;
    private long _downloadId;
    private long _sendingCount;

    /// <summary>The file's bytes begin to go up now: named in the notification area until its handling ends (the first send of it keeps its place).</summary>
    private void NameAsSending(string relativePath) => _sendingNow.TryAdd(relativePath, Interlocked.Increment(ref _sendingCount));

    /// <summary>
    /// The file of the folder being sent now (its path in the vault, '/' separated), or null: of several, the one whose
    /// handling began first (the name shown stays while it goes; when it is done, the next one's).
    /// </summary>
    public string? CurrentUpload => _sendingNow.IsEmpty ? null
        : _sendingNow.OrderBy(pair => pair.Value).Select(pair => pair.Key).FirstOrDefault();

    /// <summary>Downloads into the sync root: files waiting because they are kept on this device, transfers in progress, and bytes received so far.</summary>
    public DownloadActivity Downloads => new(_hydrating.Count, _activeDownloads.Count, Interlocked.Read(ref _downloadedBytes), _activeDownloads.OrderByDescending(pair => pair.Key).Select(pair => pair.Value).FirstOrDefault());

    private const FileAttributes UnpinnedAttribute = (FileAttributes)0x00100000;

    /// <summary>"Free up space" on a large folder can also overflow the watcher; release those files here.</summary>
    private static bool NeedsDehydration(FileAttributes attributes) =>
        (attributes & FileAttributes.Directory) == 0 && (attributes & UnpinnedAttribute) != 0 &&
        (attributes & (RecallOnDataAccessAttribute | FileAttributes.Offline)) == 0;

    private void ReleaseFreedFile(string fullPath)
    {
        if (!IsInSyncPlaceholder(fullPath)) return;
        try { DehydrateFile(fullPath, RelativePath(fullPath)); }
        catch (Exception error) { Console.Error.WriteLine($"Could not release local cache for {AppLog.Redacted(RelativePath(fullPath))}: {AppLog.Describe(error)}"); }
    }

    private bool QueueHydration(string fullPath) =>
        _hydrating.TryAdd(fullPath, 0) && _hydrationQueue.Writer.TryWrite(fullPath);

    private async Task HydrationWorkerAsync()
    {
        try
        {
            await foreach (var fullPath in _hydrationQueue.Reader.ReadAllAsync(_shutdown.Token))
            {
                try
                {
                    if (NeedsHydration(File.GetAttributes(fullPath)))
                    {
                        await Task.Run(() => HydrateFile(fullPath), _shutdown.Token);
                        // (its bytes, read now while they are fresh, become its ancestor's: the next lock reads nothing of it, Fable N-2)
                        await Task.Run(() => LearnHydratedBytes(fullPath), _shutdown.Token);
                    }
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
                catch (Exception error) { Console.Error.WriteLine($"Could not keep local copy of {AppLog.Redacted(RelativePath(fullPath))}: {AppLog.Describe(error)}"); }
                finally { _hydrating.TryRemove(fullPath, out _); }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    /// <summary>
    /// Fallback when a hydrated file's baseline still lacks <c>PlainSha256</c> (for example after non-contiguous/random-seek
    /// hydration). Normal sequential hydration learns the SHA-256 in flight inside <see cref="FetchDataAsync"/> (1x I/O),
    /// so this method returns immediately with zero disk I/O in the common case.
    /// </summary>
    private void LearnHydratedBytes(string fullPath)
    {
        var relative = RelativePath(fullPath);
        if (SyncState.GetBaseline(relative) is not { PlainSha256: null } ancestor) return;
        if (CryptDrive.Upload.LocalCleanup.Verified.InSyncPlaceholder(fullPath) is not { Sha256: { } bytes } receipt) return;
        LearnBytes(relative, receipt.File.ToString(), receipt.Length, Convert.ToHexString(bytes), ancestor);
    }

    private void LearnBytes(string relative, string fileId, long length, string sha, SyncBaseline? ancestor = null)
    {
        ancestor ??= SyncState.GetBaseline(relative);
        if (ancestor is not { PlainSha256: null } || ancestor.Length != length) return;
        if (ancestor.LocalFileId is { } id && !string.Equals(id, fileId, StringComparison.OrdinalIgnoreCase)) return;
        SyncState.SetBaseline(relative, ancestor with { PlainSha256 = sha, LocalFileId = fileId });
    }

    private void LearnBytesBatch(IReadOnlyList<(string Path, string FileId, long Length, string Sha256)> learned)
    {
        var updates = new List<(string Path, SyncBaseline Baseline)>(learned.Count);
        foreach (var (relative, fileId, length, sha) in learned)
        {
            var ancestor = SyncState.GetBaseline(relative);
            if (ancestor is not { PlainSha256: null } || ancestor.Length != length) continue;
            if (ancestor.LocalFileId is { } id && !string.Equals(id, fileId, StringComparison.OrdinalIgnoreCase)) continue;
            updates.Add((relative, ancestor with { PlainSha256 = sha, LocalFileId = fileId }));
        }
        if (updates.Count > 0) SyncState.SetBaselines(updates, flushNow: true);
    }

    private void RegisterSyncRoot()
    {
        ShellSyncRootRegistration.Register(_root, DisplayName);
    }

    /// <summary>
    /// Brings the placeholders up to date with changes made elsewhere. A vault in Google Drive asks Drive's change feed
    /// every minute and looks again only at the folders that changed (every folder only the very first time: a restart
    /// goes on from where the feed was read up to).
    /// </summary>
    private async Task RefreshLoopAsync()
    {
        if (!await EnsureKnownFoldersAsync()) return;
        while (!_shutdown.IsCancellationRequested)
        {
            if (!await RefreshRoundAsync()) return;
            try { await _refreshSoon.WaitAsync(TimeSpan.FromMinutes(1), _shutdown.Token); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
            if (_shutdown.IsCancellationRequested) return;
            try { await Task.Delay(TimeSpan.FromSeconds(2), _shutdown.Token); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
        }
    }

    /// <summary>How often every folder shown is looked at again, whatever the change feed says (a change it could not place is caught up then).</summary>
    internal static readonly TimeSpan FullLookInterval = TimeSpan.FromMinutes(45);

    /// <summary>How often a long refresh round polls the change feed to prioritize newly changed folders (B9 / R3-72; overridable in tests).</summary>
    internal TimeSpan ChangesInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>When every folder shown was last looked at (null: not yet).</summary>
    private DateTime? _lastFullLookUtc;

    internal IReadOnlyCollection<string> FailedDirectoriesForTesting => _failedDirectories.Keys.ToArray();
    internal bool RescanChangesPendingForTesting => Owes(Owed.Rescan);
    internal Action? AfterFailedDirectoriesSnapshotForTesting { get; init; }
    internal delegate HRESULT PlaceholderTransferExecutor(in CF_OPERATION_INFO opInfo, ref CF_OPERATION_PARAMETERS opParams);
    internal PlaceholderTransferExecutor? ExecutePlaceholderTransferForTesting { get; init; }
    internal Task FetchPlaceholdersForTestingAsync(CF_CALLBACK_INFO info) => FetchPlaceholdersAsync(info);
    internal void MarkFailedDirectoryForTesting(string directory) => _failedDirectories[directory] = 0;

    private HRESULT ExecutePlaceholderTransfer(in CF_OPERATION_INFO opInfo, ref CF_OPERATION_PARAMETERS opParams) =>
        ExecutePlaceholderTransferForTesting is { } fake ? fake(in opInfo, ref opParams) : CfExecute(opInfo, ref opParams);

    /// <summary>D8 (R3-73/91): Win32 error 363 (<c>ERROR_CLOUD_FILE_UNSUCCESSFUL</c>, <c>0x8007016B</c>) is deferred to the 45-minute full look instead of retrying every minute.</summary>
    internal static bool IsError363(Exception error) => error.HResult == unchecked((int)0x8007016B);

    internal static bool IsError363(HRESULT hr) => (int)hr == unchecked((int)0x8007016B);

    /// <summary>
    /// Ensures populated local directories are recorded in <see cref="_knownDirectories"/> before the first refresh
    /// (already populated by <see cref="StartupWalk"/> when <see cref="Start"/> ran; runs once here if tests invoke
    /// <see cref="FirstRefreshAsync"/> directly without calling <see cref="Start"/>).
    /// </summary>
    private async Task<bool> EnsureKnownFoldersAsync()
    {
        if (!Owes(Owed.StartupWalk)) return true;
        try { await Task.Run(StartupWalk, _shutdown.Token); }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return false; }
        catch (Exception error) { Console.Error.WriteLine($"Could not look at the folders kept here: {AppLog.Describe(error)}"); }
        return true;
    }

    /// <summary>
    /// One look at what changed in the vault: the folders the change feed names (every folder shown when it cannot tell,
    /// after a lock, and every <see cref="FullLookInterval"/>), each with the folders shown below it, and the folders
    /// whose last look failed. False when the provider is shutting down.
    /// </summary>
    internal async Task<bool> RefreshRoundAsync()
    {
        PruneExpiredReplacedByRename();
        IReadOnlyCollection<string>? changed;
        try { changed = await (ChangedDirectories ?? _vault.ChangedDirectoriesAsync)(_shutdown.Token); }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Could not ask for changes: {AppLog.Describe(error)}");
            changed = [];
        }
        var fullLook = TakeOwed(Owed.FullLook);
        var everything = changed is null || fullLook || _lastFullLookUtc is not { } last || DateTime.UtcNow - last >= FullLookInterval;
        if (everything) _lastFullLookUtc = DateTime.UtcNow;
        var failedBefore = _failedDirectories.Keys.ToList();
        AfterFailedDirectoriesSnapshotForTesting?.Invoke();
        foreach (var dir in failedBefore)
            _failedDirectories.TryRemove(dir, out _);
        var directories = FoldersToLookAt(everything ? null : changed, _knownDirectories.Keys.ToList(), failedBefore);
        var queue = new LinkedList<string>(directories);
        var prioritizedThisRound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var lastFeedPoll = System.Diagnostics.Stopwatch.StartNew();
        var before = Google.GoogleAccount.Requests;
        var lookedCount = 0;

        while (queue.First is { } node)
        {
            queue.RemoveFirst();
            var directory = node.Value;
            lookedCount++;
            try { await ReconcileDirectoryAsync(directory); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return false; }
            catch (Exception error)
            {
                if (!IsError363(error)) _failedDirectories[directory] = 0;
                Console.Error.WriteLine($"Directory refresh failed for {AppLog.Redacted(directory)}: {AppLog.Describe(error)}");
            }

            // B9 (R3-72/84/92/93): During a long refresh round, poll the change feed every ChangesInterval (1 min)
            // and prioritize each changed folder at most once per round (preventing infinite front-reinsertion loops).
            if (queue.Count > 0 && lastFeedPoll.Elapsed >= ChangesInterval)
            {
                lastFeedPoll.Restart();
                IReadOnlyCollection<string>? midChanged;
                try { midChanged = await (ChangedDirectories ?? _vault.ChangedDirectoriesAsync)(_shutdown.Token); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return false; }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"Could not ask for changes: {AppLog.Describe(error)}");
                    midChanged = [];
                }

                if (midChanged is null)
                {
                    _lastFullLookUtc = null;
                }
                else if (midChanged.Count > 0)
                {
                    var knownSet = new HashSet<string>(_knownDirectories.Keys, StringComparer.OrdinalIgnoreCase);
                    var queuedSet = new HashSet<string>(queue, StringComparer.OrdinalIgnoreCase);
                    var toPrioritize = new List<string>();
                    foreach (var changedDir in midChanged)
                    {
                        foreach (var knownDir in knownSet)
                        {
                            if (IsStrictDescendant(changedDir, knownDir) && !queuedSet.Contains(knownDir))
                                _failedDirectories[knownDir] = 0;
                        }
                        if (!knownSet.Contains(changedDir)) continue;
                        if (prioritizedThisRound.Add(changedDir))
                        {
                            RemoveQueuedDirectory(queue, changedDir);
                            toPrioritize.Add(changedDir);
                        }
                        else
                        {
                            _failedDirectories[changedDir] = 0;
                        }
                    }

                    if (toPrioritize.Count > 0)
                    {
                        toPrioritize.Sort(static (a, b) =>
                        {
                            var da = a.Length == 0 ? 0 : a.Count(c => c == '/') + 1;
                            var db = b.Length == 0 ? 0 : b.Count(c => c == '/') + 1;
                            var cmp = da.CompareTo(db);
                            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a, b);
                        });
                        for (var i = toPrioritize.Count - 1; i >= 0; i--)
                            queue.AddFirst(toPrioritize[i]);
                    }
                }
            }
        }
        if (lookedCount > 0 && Google.GoogleAccount.Requests > before)
        {
            var after = Google.GoogleAccount.Requests;
            Console.WriteLine($"{AppLog.Redacted(DisplayName)}: {(everything ? "looked at every shown folder" : "looked at changed folders")} ({lookedCount}) in {watch.Elapsed.TotalSeconds:0.0}s; " +
                              $"all of {AppBrand.Name} so far {after} requests to Google ({after - before} meanwhile)");
        }
        return true;

        static bool IsStrictDescendant(string parent, string candidate) =>
            parent.Length == 0
                ? candidate.Length > 0
                : candidate.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase);

        static void RemoveQueuedDirectory(LinkedList<string> pending, string target)
        {
            for (var cur = pending.First; cur is not null; )
            {
                var next = cur.Next;
                if (string.Equals(cur.Value, target, StringComparison.OrdinalIgnoreCase))
                    pending.Remove(cur);
                cur = next;
            }
        }
    }

    /// <summary>
    /// The folders one round looks at, shallowest first (final audit T0-4): every known folder when
    /// <paramref name="changed"/> is null; otherwise each changed folder that is known and every known folder below it.
    /// </summary>
    internal static List<string> FoldersToLookAt(IReadOnlyCollection<string>? changed, IReadOnlyCollection<string> known, IReadOnlyCollection<string> failedBefore)
    {
        var knownSet = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> chosen = changed is null
            ? knownSet
            : knownSet.Where(folder => changed.Any(change => Covers(change, folder)));
        return chosen.Concat(failedBefore.Where(knownSet.Contains))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(folder => folder.Length == 0 ? 0 : folder.Count(c => c == '/') + 1)
            .ThenBy(folder => folder, StringComparer.OrdinalIgnoreCase)
            .ToList();

        static bool Covers(string change, string folder) =>
            change.Length == 0 || string.Equals(folder, change, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(change + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>First refresh round, ensuring populated local folders are discovered first.</summary>
    internal async Task<bool> FirstRefreshAsync() => await EnsureKnownFoldersAsync() && await RefreshRoundAsync();

    private readonly SemaphoreSlim _refreshSoon = new(0, 1);

    /// <summary>Asks for changes now (window shows the drive), instead of at the next minute.</summary>
    public void RefreshSoon()
    {
        try { _refreshSoon.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Forces a full directory reconciliation on the next refresh round (e.g. after toggling Google Docs shortcuts).</summary>
    public void ForceFullRefreshSoon()
    {
        Owe(Owed.FullLook);
        RefreshSoon();
    }

    private async Task ReconcileDirectoryAsync(string directory)
    {
        var localDirectory = string.IsNullOrEmpty(directory) ? _root : Path.Combine(_root, directory.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(localDirectory)) return;
        // One look at a folder at a time.
        var gate = _reconciling.GetOrAdd(directory, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(_shutdown.Token);
        try { await ReconcileNowAsync(directory, localDirectory); }
        finally { gate.Release(); }
    }

    private async Task ReconcileNowAsync(string directory, string localDirectory)
    {
        // (the vault's listing of the folder, whole, or this look fails: nothing below is decided on a partial one, and in
        // particular nothing of this PC is taken away for being "not in the vault" on a listing that stopped half way)
        var sourceEntries = await _vault.ListChildrenAsync(directory, _shutdown.Token);
        // (this PC's side could not be listed now: the look failed, and the folder is looked at again with the next round
        // instead of being taken as looked at, GPT W-13)
        var localEntries = Directory.EnumerateFileSystemEntries(localDirectory).ToArray();
        // The vault lists nothing where this PC has items: not believed at once (everything here would be taken away,
        // files kept on this device among them). Asked again as the vault is now; only then is the folder empty.
        if (sourceEntries.Count == 0 && localEntries.Length > 0) sourceEntries = await _vault.ListChildrenNowAsync(directory, _shutdown.Token);
        // Two names of the vault that differ by case only are one name on this PC: the first stands for both here.
        var shown = sourceEntries.GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList();
        var sourcePaths = shown.Select(entry => entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // (the names on this PC as they are written: a name written in another case in the vault is written so here too)
        var written = localEntries.GroupBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var made = new List<VaultEntry>();
        try
        {
            foreach (var entry in shown)
            {
                try
                {
                    if (written.TryGetValue(Path.GetFileName(entry.Path), out var local) && !string.Equals(Path.GetFileName(local), Path.GetFileName(entry.Path), StringComparison.Ordinal)
                        && FollowCase(local, Path.GetFileName(entry.Path)))
                    {
                        _failedDirectories[directory] = 0;
                        continue;
                    }
                    await ApplyRemoteEntryAsync(entry.Path, entry, made);
                }
                // (one item that cannot be shown never stops the others, whatever it is: a name Windows does not allow, a time out of
                // range, its placeholder there already or not makeable now. The folder is looked at again with the next round)
                catch (Exception error) when (!Cancellation.IsRequested(error, _shutdown.Token))
                {
                    if (!IsError363(error)) _failedDirectories[directory] = 0;
                    Console.Error.WriteLine($"Could not show {AppLog.Redacted(entry.Path)} in the folder: {AppLog.Describe(error)}");
                }
            }
        }
        finally
        {
            if (made.Count > 0) RecordMadePlaceholders(made);
        }
        foreach (var localEntry in localEntries)
        {
            var relative = Path.GetRelativePath(_root, localEntry).Replace('\\', '/');
            try
            {
                if (!sourcePaths.Contains(relative) && !IsLocalOnly(localEntry) && !IsIgnoredLocalFile(localEntry)) await ApplyRemoteEntryAsync(relative, null);
                else HydrateIfPinned(localEntry);
            }
            catch (Exception error) when (!Cancellation.IsRequested(error, _shutdown.Token))
            {
                if (!IsError363(error)) _failedDirectories[directory] = 0;
                Console.Error.WriteLine($"Could not follow the vault for {AppLog.Redacted(relative)}: {AppLog.Describe(error)}");
            }
        }
    }

    private static string ParentOf(string relative)
    {
        var slash = relative.LastIndexOf('/');
        return slash < 0 ? "" : relative[..slash];
    }

    /// <summary>
    /// An item's name was written in another case in the vault ("foo.txt" is "Foo.txt" now: renamed in CryptDrive's
    /// explorer, on another PC, in Cryptomator). Windows takes both for the same name, so the item here kept its old
    /// spelling, and from then on was opened, sent and listed under a name the vault does not have. Its name here
    /// follows the vault's. Windows asks about this rename like any other: it is the provider's own, and the vault is
    /// left as it is (<see cref="_remoteRenames"/>).
    /// </summary>
    private bool FollowCase(string localPath, string name)
    {
        var target = Path.Combine(Path.GetDirectoryName(localPath)!, name);
        _remoteRenames[target] = 0;
        try
        {
            if (MoveFileEx(localPath, target, 0)) return true;
            Console.Error.WriteLine($"Could not follow a name's case for {AppLog.Redacted(RelativePath(target))}: Win32 error {Marshal.GetLastWin32Error()}");
            return false;
        }
        finally { _remoteRenames.TryRemove(target, out _); }
    }

    /// <summary>
    /// Placeholders created inside an "Always keep on this device" folder inherit
    /// its pin but Windows leaves hydrating them to the provider.
    /// </summary>
    private void HydrateIfPinned(string fullPath)
    {
        try
        {
            var attributes = File.GetAttributes(fullPath);
            if (NeedsHydration(attributes)) QueueHydration(fullPath);
            else if ((attributes & FileAttributes.Directory) != 0 && (attributes & PinnedAttribute) != 0) _pinScanSignal.Release();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal async Task ApplyRemoteEntryAsync(string relativePath, VaultEntry? entry, List<VaultEntry>? madeBatch = null)
    {
        var localPath = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (entry is null)
        {
            DeleteRemotePlaceholder(localPath);
            return;
        }
        if (entry.IsDirectory && Directory.Exists(localPath)) return;
        if (!entry.IsDirectory && File.Exists(localPath))
        {
            // A plain file kept on this PC since the lock, as the lock noted it (its size and time, with its bytes): the
            // upload's way decides it (bound to the vault's version, compared in the background, or kept both ways), never
            // read again here at each look at its folder (Fable N-1, N-4).
            if (IsKeptPlainFile(localPath))
            {
                _marks.Set(localPath, PathMark.Pending);
                return;
            }
            if (!SyncState.TryGetKnownBaseline(relativePath, out var ancestor))
            {
                var waiting = IsWaiting(localPath);
                _failedDirectories[ParentOf(relativePath)] = 0;
                if (!waiting) Console.Error.WriteLine($"Waiting to sync a file (sync state is unread; keeping local file untouched): {AppLog.Redacted(relativePath)}");
                return;
            }
            if (ancestor is not { IsBound: true } && entry.PlaintextSize > MaxCompareBytes && HoldsDataOutOfSync(localPath))
            {
                var waiting = IsWaiting(localPath);
                if (LengthOf(localPath) == entry.PlaintextSize && KnownVaultHash(localPath, entry) is null) QueueKeptCheck(localPath, relativePath, entry, null);
                if (!waiting) Console.Error.WriteLine($"Waiting to compare a file with the vault's version (too large to compare at once, no ancestor: nothing is sent meanwhile): {AppLog.Redacted(relativePath)}");
                return;
            }
            var local = Placeholders.Evidence(localPath);
            var remote = new RemoteEvidence(entry.Revision, null, entry.ObjectId);
            var action = SyncDecision.Decide(ancestor, local, remote);
            if (action == SyncAction.CompareContent)
            {
                var remoteSha = KnownVaultHash(localPath, entry) ?? await RemotePlainSha256Async(relativePath, entry);
                remote = remote with { Sha256 = remoteSha };
                action = remoteSha is null ? SyncAction.Pending : SyncDecision.Decide(ancestor, local, remote);
                if (action == SyncAction.Nothing && remoteSha is { } same)
                {
                    _vaultHashes.TryRemove(localPath, out _);
                    var baselineFileId = local.FileId;
                    try
                    {
                        var outcome = TryMarkInSync(localPath, relativePath, entry.PlaintextSize, Convert.FromHexString(same),
                            beforeStamp: local.Stamp, convertToPlaceholder: false, out var markedId);
                        if (outcome == MarkOutcome.Marked)
                        {
                            baselineFileId = markedId?.ToString() ?? baselineFileId;
                            _keptAtLock?.TryRemove(relativePath, out _);
                        }
                        else if (outcome == MarkOutcome.NotNow)
                        {
                            _marks.Set(localPath, PathMark.Retry);
                        }
                    }
                    catch (Exception error) when (error is IOException or Win32Exception or COMException or UnauthorizedAccessException or FormatException)
                    {
                        Console.Error.WriteLine($"Content matches the vault's version, but could not mark in sync now: {AppLog.Redacted(relativePath)}: {AppLog.Describe(error)}");
                    }
                    SyncState.SetBaseline(relativePath, BaselineOf(entry, same, entry.PlaintextSize, baselineFileId));
                }
                else if (action == SyncAction.Pending && remoteSha is { } cachedSha)
                {
                    // Cache remote hash for this exact version to avoid re-downloading up to 256 MB on every minute scan.
                    _vaultHashes[localPath] = new VaultHash(entry.ObjectId, entry.Revision, entry.PlaintextSize, cachedSha);
                }
            }
            var waitedBefore = _marks.Take(localPath, PathMark.Pending) != 0;
            switch (action)
            {
                case SyncAction.TakeVault:
                    if (Placeholders.TakeVault(localPath, entry, local))
                    {
                        _vaultHashes.TryRemove(localPath, out _);
                        SyncState.SetBaseline(relativePath, BaselineOf(entry, null, entry.PlaintextSize, Placeholders.FileId(localPath)));
                        HydrateIfPinned(localPath);
                    }
                    else
                    {
                        if (local.Kind == LocalKind.Content) _marks.Set(localPath, PathMark.Retry);
                        else
                        {
                            _marks.Set(localPath, PathMark.Pending);
                            _failedDirectories[ParentOf(relativePath)] = 0;
                        }
                        Console.Error.WriteLine($"Did not take the vault's version now (kept; looked at again): {AppLog.Redacted(relativePath)}");
                    }
                    break;
                case SyncAction.KeepBoth:
                    _marks.Set(localPath, PathMark.ChangedElsewhere | PathMark.Retry);
                    Console.Error.WriteLine($"Remote change conflicts with local edits: {AppLog.Redacted(relativePath)}");
                    break;
                case SyncAction.Pending:
                    _marks.Set(localPath, PathMark.Pending);
                    if (!waitedBefore) Console.Error.WriteLine($"Waiting to compare a file with the vault's version: {AppLog.Redacted(relativePath)}");
                    break;
            }
            return;
        }
        if (entry.IsDirectory && File.Exists(localPath))
        {
            DeleteRemotePlaceholder(localPath);
            if (File.Exists(localPath)) return;
        }
        else if (!entry.IsDirectory && Directory.Exists(localPath))
        {
            bool isEmpty;
            try { isEmpty = !Directory.EnumerateFileSystemEntries(localPath).Any(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            if (!isEmpty) return;
            DeleteRemotePlaceholder(localPath);
            if (Directory.Exists(localPath)) return;
        }
        var localParent = Path.GetDirectoryName(localPath)!;
        if (!Directory.Exists(localParent)) return;
        if (_pendingOutOfRootRenames.ContainsKey(localPath)) return;
        if (!IsShowableName(Path.GetFileName(entry.Path)))
        {
            Console.Error.WriteLine($"An item of the vault has a name Windows cannot show; it is left out here: {AppLog.Redacted(entry.Path)}");
            return;
        }
        Placeholders.Create(localParent, entry);
        if (!entry.IsDirectory)
        {
            if (madeBatch is not null) madeBatch.Add(entry);
            else RecordMadePlaceholders([entry]);
        }
    }

    /// <summary>Marks the file as waiting; whether it was already (logged once).</summary>
    private bool IsWaiting(string localPath) => (_marks.Update(localPath, word => word | PathMark.Pending) & PathMark.Pending) != 0;

    /// <summary>
    /// Whether a name can be shown in a Windows folder (MS/OSS 3.13, Wave 3): delegates to <see cref="DriveNameCodec.IsSafeName"/>
    /// and enforces the 255 UTF-16 code-unit component limit.
    /// </summary>
    internal static bool IsShowableName(string name) =>
        name.Length <= DriveNameCodec.MaxWindowsNameLength && DriveNameCodec.IsSafeName(name);

    internal void RecordMadePlaceholders(IEnumerable<VaultEntry> made)
    {
        var ancestors = new List<(string Path, SyncBaseline Baseline)>();
        foreach (var entry in made)
        {
            if (entry.IsDirectory || entry.ObjectId is null || entry.Revision is null) continue;
            var localPath = Path.Combine(_root, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            if (Placeholders.MadeEvidence(localPath, entry) is not { Kind: LocalKind.NoData, FileId: { } id }) continue;
            ancestors.Add((entry.Path, BaselineOf(entry, null, entry.PlaintextSize, id)));
        }
        if (ancestors.Count > 0) SyncState.SetBaselines(ancestors);
    }

    /// <summary>
    /// What the file of this PC is now (contract D): read in 1 handle open with O(1) <see cref="LocalFileStamp"/>
    /// and handle-level IN_SYNC verification.
    /// </summary>
    internal static LocalEvidence LocalEvidenceOf(string localPath)
    {
        try
        {
            using var handle = FileHandles.Open(localPath, FileHandles.GenericRead, FileShare.Read | FileShare.Delete);
            var (attributes, tag) = FileHandles.AttributeTag(handle);
            var stamp = FileHandles.CaptureStamp(handle);
            var id = stamp.FileId?.ToString();
            if (FileHandles.IsForeignReparse(tag)) return new LocalEvidence(LocalKind.Unknown, FileId: id);
            if ((attributes & ((uint)RecallOnDataAccessAttribute | (uint)FileAttributes.Offline)) != 0)
            {
                if (FileHandles.IsCloudTag(tag) && !FileHandles.IsInSyncOrZeroLocalData(handle, attributes, tag))
                    return new LocalEvidence(LocalKind.Unknown, FileId: id, Stamp: stamp);
                return new LocalEvidence(LocalKind.NoData, FileId: id, Stamp: stamp);
            }
            if (FileHandles.IsCloudTag(tag) && FileHandles.IsInSyncState(attributes, tag))
                return new LocalEvidence(LocalKind.InSync, FileId: id, Stamp: stamp);
            return new LocalEvidence(LocalKind.Content, Convert.ToHexString(FileHandles.Sha256(handle, stamp.Length)), id, stamp);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return new LocalEvidence(LocalKind.Unknown); }
    }

    /// <summary>The largest vault file whose plain bytes are read to compare them with this PC's (larger ones wait, or are both kept).</summary>
    internal const long DefaultMaxCompareBytes = 256L * 1024 * 1024;

    /// <summary>
    /// The largest vault file compared byte for byte (<see cref="DefaultMaxCompareBytes"/>; the tests set a smaller one to
    /// stand for a file too large to compare, such as a 712 MB video, without writing one).
    /// </summary>
    internal long MaxCompareBytes { get; init; } = DefaultMaxCompareBytes;

    /// <summary>
    /// The SHA-256 of the vault's file as decrypted (each chunk authenticated), of the very version <paramref name="entry"/>
    /// names (GPT W-05): it is opened once at that length (every range read is of the one version opened, contract C), read
    /// in chunks (nothing of it kept in memory), and the vault is asked once more afterwards: another object or version
    /// there by then, and the hash is of no use (null). Null too when it is too large to compare here
    /// (<see cref="MaxCompareBytes"/>, unless <paramref name="anySize"/>: the background check of a kept file, Fable N-1)
    /// or cannot be read now (判定不能: never taken for "other bytes").
    /// </summary>
    private async Task<string?> RemotePlainSha256Async(string relativePath, VaultEntry entry, bool anySize = false, CancellationToken cancel = default)
    {
        if (!anySize && entry.PlaintextSize > MaxCompareBytes) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancel);
        var token = linked.Token;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            using var reader = await _vault.OpenReadAsync(relativePath, entry.PlaintextSize, token);
            long offset = 0;
            while (offset < entry.PlaintextSize)
            {
                var count = await reader.ReadAsync(offset, buffer.AsMemory(0, (int)Math.Min(buffer.Length, entry.PlaintextSize - offset)), token);
                if (count <= 0) throw new EndOfStreamException("The vault's file ended before its length.");
                hash.AppendData(buffer, 0, count);
                offset += count;
            }
            var sha = Convert.ToHexString(hash.GetHashAndReset());
            // (still that object in that version: the hash is of what the entry names, never of a version that came meanwhile)
            if (entry.ObjectId is not null || entry.Revision is not null)
            {
                var now = await _vault.CurrentFileAsync(relativePath, token);
                if (now is null || now.IsDirectory || now.ObjectId != entry.ObjectId || now.Revision != entry.Revision || now.PlaintextSize != entry.PlaintextSize)
                {
                    Console.Error.WriteLine($"The vault's version changed while it was read to compare it (looked at again later): {AppLog.Redacted(relativePath)}");
                    return null;
                }
            }
            return sha;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
                                      || Cancellation.IsTimeout(error, _shutdown.Token) || error is OperationCanceledException && cancel.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Could not read the vault's version to compare it: {AppLog.Describe(error)}");
            return null;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer.AsSpan(0, Math.Min(buffer.Length, (int)Math.Min(int.MaxValue, Math.Max(entry.PlaintextSize, 1)))));
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Removes a remotely deleted placeholder with 0 bytes hashed (Path 7): verifies <c>HasOwnIdentity</c>,
    /// <c>IsInSyncState</c>, and <c>Baseline.LocalFileId == FileId</c> on a single <c>GENERIC_READ | DELETE</c> +
    /// <c>FileShare.Read</c> handle, then clears ReadOnly and calls <see cref="FileHandles.MarkForDeletion"/>.
    /// </summary>
    private void DeleteRemotePlaceholder(string localPath)
    {
        var isDirectory = Directory.Exists(localPath);
        if (!isDirectory && !File.Exists(localPath)) return;
        if (!isDirectory)
        {
            var rel = RelativePath(localPath);
            if (TryDeleteOwnInSyncFile(localPath, rel, logReason: true))
            {
                SyncState.ForgetBaselines(rel);
                ClearFileState(rel);
            }
            return;
        }
        var folders = CryptDrive.Upload.LocalCleanup.FoldersOf(localPath);
        List<string> files;
        try { files = folders.SelectMany(Directory.EnumerateFiles).ToList(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        if (folders.Any(folder => !IsInSyncPlaceholder(folder) || !HasOwnIdentity(folder)))
        {
            Console.Error.WriteLine($"Remote deletion conflicts with local edits or foreign placeholder: {AppLog.Redacted(RelativePath(localPath))}");
            return;
        }
        // O(1) pre-check on every file in the folder (0 bytes hashed): abort whole folder if any file is modified/foreign/unowned.
        foreach (var file in files)
        {
            if (!CanDeleteOwnInSyncFile(file, RelativePath(file)))
            {
                Console.Error.WriteLine($"Remote deletion left alone (modified or unowned file inside folder): {AppLog.Redacted(RelativePath(file))}");
                return;
            }
        }
        var paths = files.Concat(folders).ToArray();
        foreach (var path in paths) _remoteDeletes[path] = 0;
        try
        {
            foreach (var file in files) TryDeleteOwnInSyncFile(file, RelativePath(file), logReason: false, remoteDeleteAlreadyMarked: true);
            CryptDrive.Upload.LocalCleanup.RemoveEmptyFolders(folders);
            if (!Directory.Exists(localPath))
            {
                var rel = RelativePath(localPath);
                SyncState.ForgetBaselines(rel);
                ClearFileState(rel);
            }
        }
        finally
        {
            foreach (var path in paths) _remoteDeletes.TryRemove(path, out _);
        }
    }

    private bool CanDeleteOwnInSyncFile(string fullPath, string relative)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.GenericRead, FileShare.Read);
            return VerifyOwnInSyncFileOnHandle(handle, relative, logReason: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private bool TryDeleteOwnInSyncFile(string fullPath, string relative, bool logReason, bool remoteDeleteAlreadyMarked = false)
    {
        if (!remoteDeleteAlreadyMarked) _remoteDeletes[fullPath] = 0;
        try
        {
            Microsoft.Win32.SafeHandles.SafeFileHandle handle;
            try { handle = FileHandles.Open(fullPath, FileHandles.GenericRead | FileHandles.Delete | FileHandles.WriteAttributes, FileShare.Read); }
            catch (UnauthorizedAccessException) { handle = FileHandles.Open(fullPath, FileHandles.GenericRead | FileHandles.Delete, FileShare.Read); }
            using (handle)
            {
                if (!VerifyOwnInSyncFileOnHandle(handle, relative, logReason)) return false;
                FileHandles.ClearReadOnly(handle);
                FileHandles.MarkForDeletion(handle);
            }
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (logReason) Console.Error.WriteLine($"Remote deletion skipped (file held open or unreadable): {AppLog.Redacted(relative)}");
            return false;
        }
        finally
        {
            if (!remoteDeleteAlreadyMarked) _remoteDeletes.TryRemove(fullPath, out _);
        }
    }

    private bool VerifyOwnInSyncFileOnHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string relative, bool logReason)
    {
        var (attributes, tag) = FileHandles.AttributeTag(handle);
        if ((attributes & FileHandles.AttributeDirectory) != 0 || !FileHandles.IsCloudTag(tag) || !FileHandles.IsInSyncState(attributes, tag))
        {
            if (logReason) Console.Error.WriteLine($"Remote deletion conflicts with local edits: {AppLog.Redacted(relative)}");
            return false;
        }
        if (!HasOwnIdentity(handle))
        {
            if (logReason) Console.Error.WriteLine($"Remote deletion left alone: item is not this vault's placeholder: {AppLog.Redacted(relative)}");
            return false;
        }
        var isCloudOnly = (attributes & ((uint)RecallOnDataAccessAttribute | (uint)FileAttributes.Offline)) != 0;
        if (isCloudOnly) return true;
        var fileId = FileHandles.TryIdentity(handle);
        if (fileId is null || SyncState.GetBaseline(relative) is not { } ancestor ||
            (ancestor.LocalFileId is not null && !string.Equals(ancestor.LocalFileId, fileId.Value.ToString(), StringComparison.OrdinalIgnoreCase)))
        {
            if (logReason) Console.Error.WriteLine($"Remote deletion left alone: a file with data here has no matching ancestor of this vault: {AppLog.Redacted(relative)}");
            return false;
        }
        return true;
    }

    /// <summary>
    /// Whether a placeholder's identity (the blob its provider gave it) is one this provider makes (MS/OSS P0-2).
    /// </summary>
    internal bool HasOwnIdentity(string fullPath)
    {
        try
        {
            using var handle = CreateFile(fullPath, Kernel32.FileAccess.FILE_READ_ATTRIBUTES, FileShare.Read | FileShare.Write | FileShare.Delete, null, FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_BACKUP_SEMANTICS);
            return !handle.IsInvalid && HasOwnIdentity((HFILE)handle);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or ArgumentException) { return false; }
    }

    private bool HasOwnIdentity(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            return HasOwnIdentity(new HFILE(handle.DangerousGetHandle()));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or ArgumentException or ObjectDisposedException) { return false; }
        finally { if (added) handle.DangerousRelease(); }
    }

    private bool HasOwnIdentity(HFILE handle)
    {
        var buffer = new byte[4096 + 64];
        using var pinned = new PinnedObject(buffer);
        var read = CfGetPlaceholderInfo(handle, CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_BASIC, pinned, (uint)buffer.Length, out var returned);
        if (read.Failed) return false;
        // CF_PLACEHOLDER_BASIC_INFO: PinState, InSyncState (4 bytes each), FileId, SyncRootFileId (8 each), FileIdentityLength (4), FileIdentity.
        var length = BitConverter.ToUInt32(buffer, 24);
        if (length == 0) return true;
        if (28 + length > returned || length % 2 != 0) return false;
        var identity = System.Text.Encoding.Unicode.GetString(buffer, 28, (int)length).TrimEnd('\0');
        if (identity.Length == 0) return true;
        if (identity.Any(c => c < 32)) return false;
        for (var index = 0; index < identity.Length; index++)
        {
            if (char.IsHighSurrogate(identity[index]) && index + 1 < identity.Length && char.IsLowSurrogate(identity[index + 1])) { index++; continue; }
            if (char.IsSurrogate(identity[index])) return false;
        }
        if (identity.Contains(':')) return identity.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    /// <summary>
    /// The file takes the vault's version: its placeholder gets the entry's size and time, and what it held here is let
    /// go (the data comes from the vault when it is read). Only while it is still what <paramref name="expected"/> says
    /// (contract D), checked on the handle the update is made through, opened exclusively (no one else writes to it, or
    /// replaces it, until the update is made): the same file (its id), and for content the same bytes (read through that
    /// handle); for a placeholder in sync (or without data), the update is made with CF_UPDATE_FLAG_VERIFY_IN_SYNC, so
    /// Windows itself refuses it once the file was written to since. Otherwise its content is not changed, and false.
    /// <para>
    /// A file that is no placeholder yet (a plain file: kept here since a lock, or found changed here and elsewhere) is
    /// made one on that same handle, after the check, and updated at once; when the update itself is refused after that,
    /// the file keeps every byte it held but stays a placeholder that is not in sync (Fable L-3), which is looked at again
    /// as any file changed here. Nothing fails silently (live check 2026-12-05): each refusal says why in the log (the
    /// item's name redacted), and a file another program holds open now is "not now" (false), never an exception.
    /// </para>
    /// <para>
    /// Kept on this device ("常に保持する"): its pin is read from the file's attributes (FILE_ATTRIBUTE_PINNED), which a
    /// plain file kept since a lock still has, and taken off on the held handle for the update (Windows refuses to empty a
    /// pinned file, ERROR_CLOUD_FILE_PINNED: the first try failed every time, Fable H-2), then put back. Its data comes
    /// back from the vault in the background (the provider's hydration queue, <see cref="HydrateIfPinned"/>; the pinned
    /// scan each minute too), never inside this call, which held a look at the vault for as long as a download took
    /// (Fable M-5). Read-only (git's objects, a file marked so): the mark is taken off for the update and given back with
    /// it (CfOpenFileWithOplock's write access was refused, E_ACCESSDENIED, every time, Fable M-3).
    /// </para>
    /// </summary>
    internal static bool UpdatePlaceholderFromRemote(string localPath, VaultEntry entry, LocalEvidence expected)
    {
        if (expected.Kind == LocalKind.Unknown) return false;
        var label = AppLog.Redacted(entry.Path);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(localPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not read {label} to give it the vault's version (kept as it is): {AppLog.Describe(error)}");
            return false;
        }
        var isPlaceholder = TryGetPlaceholderInfo(localPath, out var current);
        // (the attribute too: a plain file kept since a lock has no placeholder info, but still its pin, Fable H-2)
        var wasPinned = (attributes & PinnedAttribute) != 0 || isPlaceholder && current.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED;
        var readOnly = (attributes & FileAttributes.ReadOnly) != 0;
        // (the file the read-only mark is taken off: given back only to that very file, never to another one put at the
        // path meanwhile, GPT W-10)
        var markedFile = readOnly ? FileHandles.IdentityOf(localPath, directory: false) : null;
        if (readOnly && markedFile is null)
        {
            Console.Error.WriteLine($"Could not read {label} to give it the vault's version (kept as it is).");
            return false;
        }
        if (readOnly)
        {
            try { File.SetAttributes(localPath, attributes & ~FileAttributes.ReadOnly); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not take the read-only mark off {label} to give it the vault's version (kept as it is): {AppLog.Describe(error)}");
                return false;
            }
        }
        // (the read-only mark goes back with the update itself; anything else that ends this call puts it back here)
        var markGivenBack = !readOnly;
        var pinLeftOff = false;
        try
        {
            // (Windows' in-sync state, where the update depends on it: still in sync once the mark was taken off, or the
            // update is not made — a write since the file was read, or the mark's own change, cannot be told apart)
            if (readOnly && expected.Kind is LocalKind.NoData or LocalKind.InSync && !IsInSyncPlaceholder(localPath))
            {
                Console.Error.WriteLine($"Not given the vault's version (no longer in sync once its read-only mark was taken off; kept): {label}");
                return false;
            }
            // (exclusive: no one else may open the file, nor write to it, until the update is made; a file another program
            // holds open is refused here, and looked at again later. Bounded micro-retry absorbs brief AV/minifilter
            // handles right after creation/conversion while genuinely held-open files still return false quickly.)
            static bool IsTransientOplockOrSharing(HRESULT hr) =>
                hr == HRESULT.HRESULT_FROM_WIN32(32)   // ERROR_SHARING_VIOLATION
                || hr == HRESULT.HRESULT_FROM_WIN32(33) // ERROR_LOCK_VIOLATION
                || hr == HRESULT.HRESULT_FROM_WIN32(300) // ERROR_OPLOCK_NOT_GRANTED
                || hr == HRESULT.HRESULT_FROM_WIN32(302) // ERROR_OPLOCK_BREAK_IN_PROGRESS
                || hr == HRESULT.HRESULT_FROM_WIN32(380) // ERROR_CLOUD_FILE_IN_USE
                || hr == HRESULT.HRESULT_FROM_WIN32(803); // ERROR_OPLOCK_HANDLE_CLOSED
            static bool IsInvalidHandleAfterMutation(bool mutatedThisHandle, HRESULT hr) =>
                mutatedThisHandle && hr == HRESULT.HRESULT_FROM_WIN32(6); // ERROR_INVALID_HANDLE (Windows Server 2025 closes oplock handle on CfConvertToPlaceholder / CfSetPinState)
            ReadOnlySpan<int> retryDelaysMs = [25, 50, 100];
            var pinCleared = false;
            for (var attempt = 0; ; )
            {
                var opened = CfOpenFileWithOplock(localPath, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE | CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS, out var handle);
                if (opened.Failed)
                {
                    handle?.Dispose();
                    if (attempt < retryDelaysMs.Length && IsTransientOplockOrSharing(opened))
                    {
                        Thread.Sleep(retryDelaysMs[attempt++]);
                        continue;
                    }
                    Console.Error.WriteLine($"Could not hold {label} to give it the vault's version (open elsewhere, or gone; kept as it is): {opened}");
                    return false;
                }
                var reopenAfterMutation = false;
                var retryTransientUpdate = false;
                var sizeVerified = false;
                FileIdentity? verifiedId = null;
                using (handle)
                using (var identity = new SafeCoTaskMemString(entry.Path))
                {
                    if (!HoldsEvidence(handle, expected, label, out verifiedId)) return false;
                    var mutatedThisHandle = false;
                    if (!isPlaceholder)
                    {
                        // (made a placeholder, not in sync, on the handle that was checked: the update below gives it the vault's version)
                        var converted = CfConvertToPlaceholder(handle, identity, identity.Size, CF_CONVERT_FLAGS.CF_CONVERT_FLAG_NONE, out _);
                        if (converted.Failed)
                        {
                            if (attempt < retryDelaysMs.Length && IsTransientOplockOrSharing(converted))
                            {
                                retryTransientUpdate = true;
                            }
                            else
                            {
                                Console.Error.WriteLine($"Could not make {label} a placeholder to give it the vault's version (kept as it is): {converted}");
                                return false;
                            }
                        }
                        else
                        {
                            isPlaceholder = true;
                            mutatedThisHandle = true;
                            if (expected.FileId is null && verifiedId is { } vid)
                                expected = expected with { FileId = vid.ToString() };
                        }
                    }
                    if (!retryTransientUpdate)
                    {
                        if (wasPinned && !pinCleared)
                        {
                            var unpinned = CfSetPinState(handle, CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE);
                            if (unpinned.Failed)
                            {
                                if (IsInvalidHandleAfterMutation(mutatedThisHandle, unpinned))
                                {
                                    reopenAfterMutation = true;
                                }
                                else
                                {
                                    Console.Error.WriteLine($"Could not unpin {label} to give it the vault's version (kept as it is): {unpinned}");
                                    return false;
                                }
                            }
                            else
                            {
                                // (the pin taken off goes back on every way out of here via outer finally PinAgain, MS/OSS P0-5)
                                pinCleared = true;
                                pinLeftOff = true;
                                mutatedThisHandle = true;
                                if (expected.FileId is null && verifiedId is { } vid)
                                    expected = expected with { FileId = vid.ToString() };
                            }
                        }
                        if (!reopenAfterMutation)
                        {
                            var metadata = MetadataOf(entry, PlaceholderAttributes(entry) | (readOnly ? FileFlagsAndAttributes.FILE_ATTRIBUTE_READONLY : 0));
                            var usn = 0L;
                            var flags = CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE;
                            if (expected.Kind is LocalKind.NoData or LocalKind.InSync) flags |= CF_UPDATE_FLAGS.CF_UPDATE_FLAG_VERIFY_IN_SYNC;
                            var updated = CfUpdatePlaceholder(handle, metadata, identity, identity.Size, null, 0, flags, ref usn);
                            if (updated.Failed)
                            {
                                if (IsInvalidHandleAfterMutation(mutatedThisHandle, updated))
                                {
                                    reopenAfterMutation = true;
                                }
                                else if (attempt < retryDelaysMs.Length && IsTransientOplockOrSharing(updated))
                                {
                                    retryTransientUpdate = true;
                                }
                                else
                                {
                                    // (no longer in sync: written to since. Windows refused the update; what the file holds stays, and so does its pin)
                                    Console.Error.WriteLine(expected.Kind is LocalKind.NoData or LocalKind.InSync
                                        ? $"Not given the vault's version (written to since it was in sync; kept): {label}"
                                        : $"Windows refused to give {label} the vault's version (its bytes kept as they are): {updated}");
                                    return false;
                                }
                            }
                            else
                            {
                                markGivenBack = true;
                                // (Windows said yes; check the new size on the protected handle first, and if CF_UPDATE_FLAG_DEHYDRATE
                                // already invalidated the oplock handle — as on Windows Server 2025 — verify on a fresh handle after closing.)
                                sizeVerified = SizeTook(handle, entry.PlaintextSize);
                                if (wasPinned)
                                {
                                    if (CfSetPinState(handle, CF_PIN_STATE.CF_PIN_STATE_PINNED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE) is { Failed: true } repinned)
                                        Console.Error.WriteLine($"{label} has the vault's version; its pin is put back on another handle ({repinned}).");
                                    else pinLeftOff = false;
                                }
                            }
                        }
                    }
                }
                if (reopenAfterMutation)
                {
                    continue;
                }
                if (retryTransientUpdate)
                {
                    Thread.Sleep(retryDelaysMs[attempt++]);
                    continue;
                }
                if (!sizeVerified && !SizeTookOnFreshHandle(localPath, entry.PlaintextSize, verifiedId, expected.FileId))
                {
                    markGivenBack = false;
                    Console.Error.WriteLine($"Windows took the update of {label} without its new size; looked at again: {label}");
                    return false;
                }
                return true;
            }
        }
        finally
        {
            // (still not pinned on the held handle, now closed: once more on a handle of its own, as Explorer's "常に保持する" does)
            if (pinLeftOff && !PinAgain(localPath)) Console.Error.WriteLine($"The pin of {label} could not be put back.");
            if (!markGivenBack)
            {
                try
                {
                    // (only to the very file it was taken off: another one at the path now is left as it is, GPT W-10)
                    if (FileHandles.IdentityOf(localPath, directory: false) == markedFile) File.SetAttributes(localPath, File.GetAttributes(localPath) | FileAttributes.ReadOnly);
                    else Console.Error.WriteLine($"Did not give {label} a read-only mark back: another file has its name now.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not give {label} its read-only mark back: {AppLog.Describe(error)}");
                }
            }
        }
    }

    /// <summary>Whether the file the protected handle is open on has <paramref name="size"/> bytes now (false when it cannot be read).</summary>
    private static bool SizeTook(SafeHCFFILE handle, long size)
    {
        if (!CfReferenceProtectedHandle(handle)) return false;
        try
        {
            using var file = new Microsoft.Win32.SafeHandles.SafeFileHandle(CfGetWin32HandleFromProtectedHandle(handle).DangerousGetHandle(), ownsHandle: false);
            return FileHandles.CaptureStamp(file, overlapped: true).Length == size;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        finally { CfReleaseProtectedHandle(handle); }
    }

    /// <summary>
    /// Fallback size check on a fresh handle right after closing a protected handle invalidated by
    /// <c>CF_UPDATE_FLAG_DEHYDRATE</c> (Windows Server 2025), bound to the exact <see cref="FileIdentity"/> verified before update.
    /// </summary>
    private static bool SizeTookOnFreshHandle(string fullPath, long size, FileIdentity? verifiedId, string? expectedFileId)
    {
        try
        {
            using var fresh = FileHandles.Open(fullPath, FileHandles.ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
            var stamp = FileHandles.CaptureStamp(fresh);
            if (verifiedId is { } id && stamp.FileId != id) return false;
            if (expectedFileId is { Length: > 0 } expId && stamp.FileId?.ToString() != expId) return false;
            return stamp.Length == size;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Puts a file's "常に保持する" pin back on a handle of its own (the one the update was made through refused it); false when it could not.</summary>
    private static bool PinAgain(string fullPath)
    {
        try
        {
            using var handle = CreateFile(fullPath, Kernel32.FileAccess.FILE_WRITE_DATA | Kernel32.FileAccess.FILE_READ_ATTRIBUTES,
                FileShare.Read | FileShare.Write | FileShare.Delete, null, FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_BACKUP_SEMANTICS);
            return !handle.IsInvalid && CfSetPinState(handle, CF_PIN_STATE.CF_PIN_STATE_PINNED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE).Succeeded;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Whether the file the protected handle is open on is still the one of <paramref name="expected"/>: its id, and for
    /// content its length and bytes, read through that very handle (contract D). The protected handle is opened for
    /// overlapped I/O and bound to Windows' own completion port (its oplock is watched there), so its bytes are read
    /// with <see cref="FileHandles.Sha256Overlapped"/>: .NET's <see cref="RandomAccess"/> refused it ("BindHandle for
    /// ThreadPool failed"), which made every check of content fail, silently, and a conflict copy was sent again and again
    /// (live check 2026-12-05). Each "no" says why in the log, with the item's name redacted (<paramref name="label"/>).
    /// </summary>
    private static bool HoldsEvidence(SafeHCFFILE handle, LocalEvidence expected, string label, out FileIdentity? verifiedId)
    {
        verifiedId = null;
        if (!CfReferenceProtectedHandle(handle))
        {
            Console.Error.WriteLine($"Could not check {label} before giving it the vault's version (its handle was broken by another program).");
            return false;
        }
        try
        {
            using var file = new Microsoft.Win32.SafeHandles.SafeFileHandle(CfGetWin32HandleFromProtectedHandle(handle).DangerousGetHandle(), ownsHandle: false);
            var nowStamp = FileHandles.CaptureStamp(file, overlapped: true);
            verifiedId = nowStamp.FileId;
            if (expected.FileId is { } id && nowStamp.FileId?.ToString() != id)
            {
                Console.Error.WriteLine($"Not given the vault's version (another file has its name now; kept): {label}");
                return false;
            }
            if (expected.Kind != LocalKind.Content) return true;
            var (attributes, _) = FileHandles.AttributeTag(file);
            if ((attributes & ((uint)RecallOnDataAccessAttribute | (uint)FileAttributes.Offline)) != 0)
            {
                Console.Error.WriteLine($"Not given the vault's version (its data left this PC since it was read): {label}");
                return false;
            }
            // O(1) NTFS USN fast path: 0 bytes read when the file has not changed since Stamp capture.
            if (expected.Stamp is { } before && nowStamp.MatchesUnchanged(before)) return true;
            if (string.Equals(Convert.ToHexString(FileHandles.Sha256Overlapped(file, nowStamp.Length)), expected.Sha256, StringComparison.OrdinalIgnoreCase)) return true;
            Console.Error.WriteLine($"Not given the vault's version (written to since it was read; kept): {label}");
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not check {label} before giving it the vault's version (kept as it is): {AppLog.Describe(error)}");
            return false;
        }
        finally { CfReleaseProtectedHandle(handle); }
    }

    /// <summary>Makes a placeholder of the vault's entry in the folder <paramref name="parent"/> (in sync, without data).</summary>
    internal static void CreatePlaceholderIn(string parent, VaultEntry entry, bool onDemandDirectory)
    {
        using var identity = new SafeCoTaskMemString(entry.Path);
        var create = PlaceholderOf(entry, identity, CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC |
                (entry.IsDirectory && !onDemandDirectory ? CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION : 0));
        CfCreatePlaceholders(parent, [create], CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, out _).ThrowIfFailed();
    }

    /// <summary>True when <paramref name="entry"/> represents a read-only virtual Google Docs/Sheets/Slides <c>.url</c> shortcut.</summary>
    internal static bool IsVirtualDocShortcut(VaultEntry entry) =>
        !entry.IsDirectory && entry.Revision?.StartsWith("doc:", StringComparison.Ordinal) == true;

    internal static FileFlagsAndAttributes PlaceholderAttributes(VaultEntry entry) =>
        PlaceholderAttributes(entry.IsDirectory) |
        (IsVirtualDocShortcut(entry) ? FileFlagsAndAttributes.FILE_ATTRIBUTE_READONLY : 0);

    private static FileFlagsAndAttributes PlaceholderAttributes(bool isDirectory) =>
        (isDirectory ? FileFlagsAndAttributes.FILE_ATTRIBUTE_DIRECTORY : FileFlagsAndAttributes.FILE_ATTRIBUTE_NORMAL) |
        FileFlagsAndAttributes.FILE_ATTRIBUTE_NOT_CONTENT_INDEXED;

    internal static bool HasNonCanonicalSegment(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return false;
        foreach (var segment in relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (!DriveNameCodec.IsCanonicalWindowsName(segment)) return true;
        return false;
    }

    private static CF_FS_METADATA MetadataOf(VaultEntry entry, FileFlagsAndAttributes attributes)
    {
        var time = ToFileTime(entry.ModifiedUtc);
        return new CF_FS_METADATA
        {
            FileSize = entry.PlaintextSize,
            BasicInfo = new FILE_BASIC_INFO { FileAttributes = attributes, CreationTime = time, LastWriteTime = time, LastAccessTime = time, ChangeTime = time }
        };
    }

    private static CF_PLACEHOLDER_CREATE_INFO PlaceholderOf(VaultEntry entry, SafeCoTaskMemString identity, CF_PLACEHOLDER_CREATE_FLAGS flags) => new()
    {
        RelativeFileName = Path.GetFileName(entry.Path),
        FileIdentity = identity,
        FileIdentityLength = identity.Size,
        FsMetadata = MetadataOf(entry, PlaceholderAttributes(entry)),
        Flags = flags
    };

    private static CF_OPERATION_INFO OperationOf(in CF_CALLBACK_INFO info, CF_OPERATION_TYPE type) => new()
    {
        StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
        Type = type,
        ConnectionKey = info.ConnectionKey,
        TransferKey = info.TransferKey,
        RequestKey = info.RequestKey
    };

    private void FetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var infoCopy = info;
        var parametersCopy = parameters;
        var process = info.ProcessInfo.IsNull ? (CF_PROCESS_INFO?)null : info.ProcessInfo.Value;
        var imagePath = process?.ImagePath;
        var commandLine = process?.CommandLine;
        var isExplicit = (parameters.FetchData.Flags & CF_CALLBACK_FETCH_DATA_FLAGS.CF_CALLBACK_FETCH_DATA_FLAG_EXPLICIT_HYDRATION) != 0;
        _ = Track(FetchDataAsync(infoCopy, parametersCopy, imagePath, commandLine, isExplicit));
    }

    private void FetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var infoCopy = info;
        _ = Track(FetchPlaceholdersAsync(infoCopy));
    }

    private async Task FetchPlaceholdersAsync(CF_CALLBACK_INFO info)
    {
        try
        {
            var directory = CloudCallbackPath.RelativePath(_root, info.NormalizedPath);
            // Two names of the vault that differ by case only are one name on this PC: the first stands for both here
            // (the second could not be made beside it, and one such pair is no reason to show nothing of the folder).
            // (a name Windows cannot take, made on another system, is left out: one such item stopped the whole listing, and
            // Explorer could not open the folder at all, MS/OSS 3.13)
            var entries = (await _vault.ListChildrenAsync(directory, _shutdown.Token))
                .GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.First())
                .Where(entry =>
                {
                    if (IsShowableName(Path.GetFileName(entry.Path))) return true;
                    Console.Error.WriteLine($"An item of the vault has a name Windows cannot show; it is left out here: {AppLog.Redacted(entry.Path)}");
                    return false;
                }).ToList();
            _knownDirectories[directory] = 0;
            var made = new List<VaultEntry>(entries.Count);
            try
            {
                if (entries.Count == 0)
                {
                    var opInfo = OperationOf(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS);
                    var opParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERPLACEHOLDERS
                    {
                        CompletionStatus = NTStatus.STATUS_SUCCESS,
                        EntriesProcessed = 0,
                        PlaceholderCount = 0,
                        PlaceholderTotalCount = 0,
                        Flags = CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION
                    });
                    ExecutePlaceholderTransfer(opInfo, ref opParams).ThrowIfFailed();
                }
                else
                {
                    // Transfer placeholders in 64-entry chunks (eliminates 1-by-1 kernel round-trips while keeping batches bounded).
                    uint processed = 0;
                    for (var start = 0; start < entries.Count; start += PlaceholderBatchSize)
                    {
                        var count = Math.Min(PlaceholderBatchSize, entries.Count - start);
                        var isLast = start + count >= entries.Count;
                        var identities = new List<SafeCoTaskMemString>(count);
                        var placeholders = new CF_PLACEHOLDER_CREATE_INFO[count];
                        try
                        {
                            for (var i = 0; i < count; i++)
                            {
                                var entry = entries[start + i];
                                var identity = new SafeCoTaskMemString(entry.Path);
                                identities.Add(identity);
                                placeholders[i] = PlaceholderOf(entry, identity, CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC);
                            }
                            using var array = SafeHGlobalHandle.CreateFromList(placeholders);
                            try
                            {
                                var opInfo = OperationOf(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS);
                                var opParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERPLACEHOLDERS
                                {
                                    CompletionStatus = NTStatus.STATUS_SUCCESS,
                                    EntriesProcessed = processed,
                                    PlaceholderArray = array,
                                    PlaceholderCount = (uint)count,
                                    PlaceholderTotalCount = (uint)entries.Count,
                                    Flags = isLast
                                        ? CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION
                                        : CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE
                                });
                                var transferred = ExecutePlaceholderTransfer(opInfo, ref opParams);
                                var results = array.ToArray<CF_PLACEHOLDER_CREATE_INFO>(count);
                                if ((transferred.Failed && !IsError363(transferred))
                                    || results.Any(static result => result.Result.Failed && !IsError363(result.Result)))
                                    _failedDirectories[directory] = 0;
                                if (transferred.Succeeded)
                                {
                                    for (var i = 0; i < count; i++)
                                        if (results[i].Result.Succeeded) made.Add(entries[start + i]);
                                }
                                else
                                {
                                    // Partial batch: still collect any entries Windows reported as succeeded before failing on the last chunk.
                                    for (var i = 0; i < count; i++)
                                        if (results[i].Result.Succeeded && results[i].CreateUsn != 0) made.Add(entries[start + i]);
                                    if (isLast) transferred.ThrowIfFailed();
                                    Console.Error.WriteLine($"A batch of items in {AppLog.Redacted(directory)} had errors ({transferred}).");
                                }
                                processed += (uint)count;
                            }
                            finally
                            {
                                // Release unmanaged CoTaskMem LPWStr RelativeFileName strings allocated by StructureToPtr (P1-8b).
                                var stride = Marshal.SizeOf<CF_PLACEHOLDER_CREATE_INFO>();
                                var basePtr = array.DangerousGetHandle();
                                if (basePtr != IntPtr.Zero)
                                    for (var i = 0; i < count; i++)
                                        Marshal.DestroyStructure<CF_PLACEHOLDER_CREATE_INFO>(IntPtr.Add(basePtr, i * stride));
                            }
                        }
                        finally
                        {
                            foreach (var identity in identities) identity.Dispose();
                        }
                    }
                }
            }
            finally
            {
                // Always record baselines for every placeholder that succeeded, even if a later chunk failed.
                if (made.Count > 0) RecordMadePlaceholders(made);
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Could not list a folder of the vault for Windows: {AppLog.Describe(error)}");
            var opInfo = OperationOf(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS);
            var opParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERPLACEHOLDERS { CompletionStatus = new NTStatus(0xC0000001) });
            ExecutePlaceholderTransfer(opInfo, ref opParams);
        }
    }

    private async Task FetchDataAsync(CF_CALLBACK_INFO info, CF_CALLBACK_PARAMETERS parameters, string? imagePath, string? commandLine, bool isExplicit)
    {
        try
        {
            if (CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicit))
            {
                var processName = Path.GetFileName(imagePath!) is { Length: > 0 } name ? name : imagePath!;
                if (_blockedHydrationLog.TryAdd(processName, 0))
                    Console.WriteLine($"Blocked background implicit hydration from {processName}.");
                var deniedInfo = OperationOf(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA);
                var deniedParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
                {
                    CompletionStatus = new NTStatus(CloudHydrationPolicy.StatusCloudFileAccessDenied),
                    Offset = parameters.FetchData.RequiredFileOffset,
                    Length = Math.Max(1, parameters.FetchData.RequiredLength)
                });
                CfExecute(deniedInfo, ref deniedParams);
                return;
            }
            var relative = CloudCallbackPath.RelativePath(_root, info.NormalizedPath);
            var hasUserObserver = _activeUserHydrations.TryGetValue(relative, out var observer);
            var downloadId = Interlocked.Increment(ref _downloadId);
            if (!hasUserObserver) _activeDownloads[downloadId] = relative;
            try
            {
            var startOffset = parameters.FetchData.RequiredFileOffset;
            var offset = startOffset;
            var length = parameters.FetchData.RequiredLength;
            if (offset < 0 || length < 0) throw new InvalidDataException("Invalid hydration range.");
            var opInfo = OperationOf(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA);
            void AbortTransfer(uint ntStatus)
            {
                var abortParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
                {
                    CompletionStatus = new NTStatus(ntStatus),
                    Offset = offset,
                    Length = Math.Max(1, length)
                });
                CfExecute(opInfo, ref abortParams);
            }
            // In-flight SHA-256 for contiguous offset-0..EOF transfers (eliminates post-hydration LearnHydratedBytes re-read).
            using var inFlightHash = startOffset == 0 && length >= info.FileSize
                ? System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256)
                : null;
            using var linkedCancel = observer is not null ? CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, observer.Token) : null;
            var readToken = linkedCancel?.Token ?? _shutdown.Token;
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
            try
            {
                var expectedVersion = SyncState.GetBaseline(relative)?.RemoteRevision;
                using var reader = await _vault.OpenReadAsync(relative, info.FileSize, expectedVersion, readToken);
                while (length > 0)
                {
                    if (_activeUserHydrations.TryGetValue(relative, out observer))
                    {
                        if (observer.Token.IsCancellationRequested)
                        {
                            AbortTransfer(StatusCloudFileRequestCanceled);
                            return;
                        }
                        if (observer.Job.IsPaused)
                        {
                            try { await observer.Job.WaitIfPausedAsync(observer.Token).WaitAsync(TimeSpan.FromSeconds(30), _shutdown.Token); }
                            catch (TimeoutException)
                            {
                                // Still paused near cldflt.sys's 60s callback limit: abort cleanly so HydrateWithProgressAsync waits in user mode and resumes from offset.
                                observer.MarkAbortedForPause();
                                AbortTransfer(StatusCloudFileRequestCanceled);
                                return;
                            }
                            catch (OperationCanceledException) when (observer.Token.IsCancellationRequested && !_shutdown.IsCancellationRequested)
                            {
                                AbortTransfer(StatusCloudFileRequestCanceled);
                                return;
                            }
                        }
                    }
                    var chunk = (int)Math.Min(length, 1 << 20);
                    var read = await reader.ReadAsync(offset, buffer.AsMemory(0, chunk), readToken);
                    if (read <= 0) throw new EndOfStreamException("The remote file changed while Windows was hydrating it.");
                    using (var pinned = new PinnedObject(buffer))
                    {
                        var opParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
                        {
                            CompletionStatus = NTStatus.STATUS_SUCCESS,
                            Buffer = pinned,
                            Offset = offset,
                            Length = read
                        });
                        ExecutePlaceholderTransfer(opInfo, ref opParams).ThrowIfFailed();
                    }
                    inFlightHash?.AppendData(buffer, 0, read);
                    Interlocked.Add(ref _downloadedBytes, read);
                    offset += read;
                    length -= read;
                    var total = Math.Max(info.FileSize, offset);
                    observer?.OnProgress(offset, total);
                    var reported = CfReportProviderProgress(info.ConnectionKey, info.TransferKey, total, offset);
                    if (reported.Failed) Console.Error.WriteLine($"{AppLog.Redacted(relative)}: the hydration's progress was not taken ({reported}).");
                }
            }
            catch (OperationCanceledException) when (observer is not null && observer.Token.IsCancellationRequested && !_shutdown.IsCancellationRequested)
            {
                AbortTransfer(StatusCloudFileRequestCanceled);
                return;
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer);
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
            // Track contiguous hydration from offset 0 so MP4 moov-atom tail seeks do not falsely fire "downloaded".
            var fullFromZero = startOffset == 0 && offset >= info.FileSize;
            var completedContiguously = fullFromZero;
            if (startOffset == 0)
            {
                if (fullFromZero) _fetchContiguousEnd.TryRemove(relative, out _);
                else _fetchContiguousEnd[relative] = offset;
            }
            else if (_fetchContiguousEnd.TryGetValue(relative, out var prevEnd) && startOffset <= prevEnd)
            {
                var nextEnd = Math.Max(prevEnd, offset);
                if (nextEnd >= info.FileSize)
                {
                    _fetchContiguousEnd.TryRemove(relative, out _);
                    completedContiguously = true;
                }
                else _fetchContiguousEnd[relative] = nextEnd;
            }
            if (fullFromZero && inFlightHash is not null)
            {
                var sha = Convert.ToHexString(inFlightHash.GetHashAndReset());
                if (Placeholders.FileId(CloudCallbackPath.FullPath(_root, info.NormalizedPath)) is { } fileId)
                    LearnBytes(relative, fileId, info.FileSize, sha);
            }
            else
            {
                _ = Track(Task.Run(() => LearnHydratedBytes(CloudCallbackPath.FullPath(_root, info.NormalizedPath))));
            }
            if (completedContiguously) Activity?.AddDownloaded(VaultId, relative);
            }
            finally
            {
                if (!hasUserObserver) _activeDownloads.TryRemove(downloadId, out _);
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Hydration failed: {AppLog.Describe(error)}");
            // (the vault's file is another one than the placeholder stands for: the folder is looked at again, so it follows)
            var otherVersion = error is StorageFileChangedException;
            if (otherVersion || error is System.Security.Cryptography.CryptographicException)
            {
                // (a moment later: Windows ends the refused fetch first)
                try { _ = Track(ReconcileSoonAsync(ParentOf(CloudCallbackPath.RelativePath(_root, info.NormalizedPath)), TimeSpan.FromSeconds(3))); }
                catch (Exception later) when (later is ArgumentException or IOException) { }
            }
            var opInfo = OperationOf(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA);
            var opParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
            {
                // A vault's file of another size (or version) than the placeholder stands for: STATUS_CLOUD_FILE_NOT_IN_SYNC,
                // nothing of it written (MS/OSS P0-1: a newer, larger version was cut off at the old size, written in, and
                // shown in sync); the placeholder follows with the folder's next look, just asked for.
                CompletionStatus = new NTStatus(otherVersion ? StatusCloudFileNotInSync : 0xC0000001),
                Offset = parameters.FetchData.RequiredFileOffset,
                Length = Math.Max(1, parameters.FetchData.RequiredLength)
            });
            CfExecute(opInfo, ref opParams);
        }
    }

    /// <summary>STATUS_CLOUD_FILE_NOT_IN_SYNC: the placeholder does not stand for the vault's file as it is now.</summary>
    internal const uint StatusCloudFileNotInSync = 0xC000CF08;

    /// <summary>STATUS_CLOUD_FILE_REQUEST_CANCELED: hydration aborted on user cancel or prolonged pause before cldflt.sys timeout.</summary>
    internal const uint StatusCloudFileRequestCanceled = 0xC000CF1B;

    /// <summary>CF_CALLBACK_DELETE_FLAG_IS_DIRECTORY: the item being deleted is a directory.</summary>
    internal const uint DeleteFlagIsDirectory = 0x1u;

    /// <summary>CF_CALLBACK_DELETE_FLAG_IS_UNDELETE: a deletion called off (a program set the file to be deleted, then took that back).</summary>
    internal const uint DeleteFlagIsUndelete = 0x2;

    /// <summary>CF_CALLBACK_RENAME_FLAG_IS_DIRECTORY: the item being renamed is a directory.</summary>
    internal const uint RenameFlagIsDirectory = 0x1u;

    private void NotifyDelete(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var infoCopy = info;
        var undelete = ((uint)parameters.Delete.Flags & DeleteFlagIsUndelete) != 0;
        var isDirectory = ((uint)parameters.Delete.Flags & DeleteFlagIsDirectory) != 0;
        _ = Track(DeleteAndAcknowledgeAsync(infoCopy, undelete, isDirectory));
    }

    private void NotifyDeleteCompletion(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        _ = parameters.DeleteCompletion.Flags;
        if (string.IsNullOrWhiteSpace(info.NormalizedPath) || !CloudCallbackPath.IsInside(_root, info.NormalizedPath)) return;
        var full = CloudCallbackPath.FullPath(_root, info.NormalizedPath);
        var isDirectory = _pendingDeleteIsDir.TryRemove(full, out var wasDir)
            ? wasDir
            : (_vault.Index.Entries.TryGetValue(RelativePath(full), out var entry) && entry.IsDirectory);
        _ = EnqueueOrderedCompletionAsync(() => CompleteDeleteAsync(full, isDirectory));
    }

    private async Task DeleteAndAcknowledgeAsync(CF_CALLBACK_INFO info, bool undelete = false, bool? isDirectoryFromCallback = null)
    {
        NTStatus status;
        try
        {
            status = await DeleteDecisionAsync(CloudCallbackPath.FullPath(_root, info.NormalizedPath), undelete, isDirectoryFromCallback);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Delete rejected: {AppLog.Describe(error)}");
            status = new NTStatus(0xC0000001);
        }
        var opInfo = OperationOf(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DELETE);
        var opParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.ACKDELETE { CompletionStatus = status });
        CfExecute(opInfo, ref opParams).ThrowIfFailed();
    }

    private async Task<bool> IsProtectedDocShortcutAsync(string relative)
    {
        if (!DriveNameCodec.IsInternetShortcutPath(relative)) return false;
        if (_vault.Index.Entries.TryGetValue(relative, out var indexed)
            && indexed.Revision is { Length: > 4 } rev
            && rev.StartsWith("doc:", StringComparison.Ordinal))
            return true;
        if (SyncState.TryGetKnownBaseline(relative, out var baseline)
            && baseline?.RemoteRevision is { Length: > 4 } baseRev
            && baseRev.StartsWith("doc:", StringComparison.Ordinal))
            return true;
        if (_vault is PassthroughDriveBackend passthrough)
            return await passthrough.IsGoogleDocShortcutAsync(relative, _shutdown.Token);
        return false;
    }

    /// <summary>
    /// Pre-validates Windows' NOTIFY_DELETE for the item at <paramref name="full"/> without deleting in the cloud yet;
    /// actual cloud deletion executes only in <see cref="CompleteDeleteAsync"/> after NTFS confirms removal.
    /// </summary>
    internal async Task<NTStatus> DeleteDecisionAsync(string full, bool undelete, bool? isDirectoryFromCallback = null)
    {
        try
        {
            var relative = RelativePath(full);
            var isDirectory = isDirectoryFromCallback ?? Directory.Exists(full);
            // A deletion called off (IS_UNDELETE, MS/OSS P0-4): nothing is deleted in the vault; Windows is told yes.
            if (undelete)
            {
                _suppressedDeleteCompletions[full] = 0;
                Console.WriteLine($"A deletion was called off; the vault keeps the item: {AppLog.Redacted(relative)}");
                return NTStatus.STATUS_SUCCESS;
            }
            // Transient save files (e.g. Word's ~WRL0001.tmp) or LocalOnly folders: acknowledge locally without deleting in the vault (P1-1).
            if ((!isDirectory && TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(full))) || IsLocalOnly(full))
            {
                _suppressedDeleteCompletions[full] = 0;
                return NTStatus.STATUS_SUCCESS;
            }
            // (the file a save replaced by renaming over it: the vault's one gave way already, R-3)
            if (TryTakeReplacedByRename(full))
            {
                _suppressedDeleteCompletions[full] = 0;
                return NTStatus.STATUS_SUCCESS;
            }
            if (_remoteDeletes.ContainsKey(full))
            {
                _suppressedDeleteCompletions[full] = 0;
                return NTStatus.STATUS_SUCCESS;
            }
            if (!isDirectory)
            {
                if (await IsProtectedDocShortcutAsync(relative))
                    return new NTStatus(0xC0000022); // STATUS_ACCESS_DENIED
                if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReadOnly) != 0)
                    return new NTStatus(0xC0000121); // STATUS_CANNOT_DELETE
                if (!SyncState.TryGetKnownBaseline(relative, out _))
                {
                    Console.Error.WriteLine($"Not deleted in the vault (sync state is unread; keeping vault item): {AppLog.Redacted(relative)}");
                    _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                    _pendingDeleteIsDir.TryRemove(full, out _);
                    return new NTStatus(0xC0000001); // STATUS_UNSUCCESSFUL
                }
            }
            else
            {
                if (relative.Length == 0
                    || (Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any()))
                {
                    _pendingDeleteIsDir.TryRemove(full, out _);
                    return new NTStatus(0xC0000101); // STATUS_DIRECTORY_NOT_EMPTY
                }
            }
            _suppressedDeleteCompletions.TryRemove(full, out _);
            _pendingDeleteIsDir[full] = isDirectory;
            return NTStatus.STATUS_SUCCESS;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Delete rejected: {AppLog.Describe(error)}");
            return new NTStatus(0xC0000001);
        }
    }

    /// <summary>
    /// Executes the deferred cloud delete after NTFS confirms removal in NOTIFY_DELETE_COMPLETION.
    /// Skips cloud deletion if the path was suppressed, is ignored/local-only, or still exists on disk (NTFS rejected delete).
    /// </summary>
    internal async Task<bool> CompleteDeleteAsync(string full, bool isDirectory)
    {
        var relative = RelativePath(full);
        try
        {
            _pendingDeleteIsDir.TryRemove(full, out _);
            if (_suppressedDeleteCompletions.TryRemove(full, out _)) return false;
            if ((!isDirectory && TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(full))) || IsLocalOnly(full)) return false;
            if (_remoteDeletes.ContainsKey(full)) return false;
            if (File.Exists(full) || Directory.Exists(full)) return false;
            if (!isDirectory && await IsProtectedDocShortcutAsync(relative)) return false;
            if (await DeleteFromVaultAsync(relative, isDirectory))
            {
                Activity?.AddDeleted(VaultId, relative, isDirectory);
                return true;
            }
            return false;
        }
        catch (Exception error) when (!Cancellation.IsRequested(error, _shutdown.Token))
        {
            Console.Error.WriteLine($"Delete completion failed: {AppLog.Describe(error)}");
            RecordDeleteFailure(relative, isDirectory, error);
            return false;
        }
    }

    private void RecordDeleteFailure(string relative, bool isDirectory, Exception error)
    {
        if (relative.Length > 0)
        {
            _failedDirectories[ParentOf(relative)] = 0;
            Activity?.Add(new CryptDrive.Upload.ActivityRecord(
                VaultId,
                CryptDrive.Upload.ActivityKind.Failed,
                CryptDrive.Upload.ActivityLog.NameOf(relative, onPc: false),
                relative,
                isDirectory,
                ParentOf(relative),
                Activity.Now,
                ErrorMessage: error.Message));
        }
    }

    internal async Task<bool> DeleteFromVaultAsync(string relative, bool isDirectory)
    {
        if (!isDirectory)
        {
            if (await IsProtectedDocShortcutAsync(relative)) return false;
            // Three-valued baseline check (M-11): if SyncState is Unread, never fall through to unconditional delete.
            if (!SyncState.TryGetKnownBaseline(relative, out var ancestor))
            {
                Console.Error.WriteLine($"Not deleted in the vault (sync state is unread; keeping vault item): {AppLog.Redacted(relative)}");
                _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                return false;
            }
            if (ancestor is { RemoteRevision.Length: > 0 })
            {
                if (!await _vault.DeleteVersionAsync(relative, ancestor.RemoteRevision, _shutdown.Token))
                {
                    Console.Error.WriteLine($"Not deleted in the vault (changed elsewhere since this PC had it; shown again): {AppLog.Redacted(relative)}");
                    _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                    return false;
                }
            }
            else if (ancestor is { RemoteId.Length: > 0 })
            {
                var remote = await _vault.CurrentFileAsync(relative, _shutdown.Token);
                if (remote is not null)
                {
                    if (remote.IsDirectory)
                    {
                        Console.Error.WriteLine($"Not deleted in the vault (remote item is now a directory; reconciling): {AppLog.Redacted(relative)}");
                        _failedDirectories[ParentOf(relative)] = 0;
                        _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                        return false;
                    }
                    if (remote.Revision is { Length: > 0 })
                    {
                        Console.Error.WriteLine($"Not deleted in the vault (no recorded revision baseline for existing remote file; reconciling): {AppLog.Redacted(relative)}");
                        _failedDirectories[ParentOf(relative)] = 0;
                        _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                        return false;
                    }
                    if (string.IsNullOrEmpty(remote.ObjectId)
                        || !string.Equals(remote.ObjectId, ancestor.RemoteId, StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine($"Not deleted in the vault (no verified object identity baseline for existing remote file; reconciling): {AppLog.Redacted(relative)}");
                        _failedDirectories[ParentOf(relative)] = 0;
                        _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                        return false;
                    }
                    await _vault.DeleteAsync(relative, _shutdown.Token);
                }
            }
            else
            {
                Console.Error.WriteLine($"Not deleted in the vault (no recorded sync baseline for remote item; reconciling): {AppLog.Redacted(relative)}");
                _failedDirectories[ParentOf(relative)] = 0;
                _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                return false;
            }
        }
        else
        {
            bool deleted;
            try
            {
                deleted = await _vault.DeleteEmptyDirectoryAsync(relative, _shutdown.Token);
            }
            catch (Exception error) when (error is IOException or HttpRequestException or StorageConflictException)
            {
                Console.Error.WriteLine($"Not deleted in the vault (directory delete failed or changed elsewhere; reconciling): {AppLog.Redacted(relative)}: {AppLog.Describe(error)}");
                RecordDeleteFailure(relative, isDirectory: true, error);
                _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                return false;
            }
            if (!deleted)
            {
                Console.Error.WriteLine($"Not deleted in the vault (directory is not empty or contains hidden items; shown again): {AppLog.Redacted(relative)}");
                _ = Track(ReconcileSoonAsync(ParentOf(relative)));
                return false;
            }
        }
        SyncState.ForgetBaselines(relative);
        ClearFileState(relative);
        return true;
    }

    private void NotifyRename(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var infoCopy = info;
        var target = parameters.Rename.TargetPath;
        var isDirectory = ((uint)parameters.Rename.Flags & RenameFlagIsDirectory) != 0;
        _ = Track(RenameAndAcknowledgeAsync(infoCopy, target, isDirectory));
    }

    private void NotifyRenameCompletion(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var hasExplicitSource = !string.IsNullOrWhiteSpace(parameters.RenameCompletion.SourcePath);
        var sourcePath = hasExplicitSource ? parameters.RenameCompletion.SourcePath : info.NormalizedPath;
        if (string.IsNullOrWhiteSpace(sourcePath) || !CloudCallbackPath.IsInside(_root, sourcePath)) return;
        var sourceFull = CloudCallbackPath.FullPath(_root, sourcePath);
        if (_pendingOutOfRootRenames.TryGetValue(sourceFull, out var pending))
        {
            if (pending.TryClaim())
                _ = EnqueueOrderedCompletionAsync(() => CompleteOutOfRootRenameAsync(sourcePath, pending.TargetPath, pending.IsDirectory));
            return;
        }
        var targetPath = hasExplicitSource ? (info.NormalizedPath ?? string.Empty) : string.Empty;
        if (!string.IsNullOrWhiteSpace(targetPath)
            && CloudCallbackPath.IsInside(_root, targetPath))
            return;
        var isDirectory = _vault.Index.Entries.TryGetValue(CloudCallbackPath.RelativePath(_root, sourcePath), out var entry) && entry.IsDirectory;
        _ = EnqueueOrderedCompletionAsync(() => CompleteOutOfRootRenameAsync(sourcePath, string.Empty, isDirectory));
    }

    /// <summary>
    /// Executes the deferred cloud delete for an item moved outside <see cref="_root"/> only AFTER Windows has hydrated
    /// and moved the placeholder out and removed the source path from the sync root (NOTIFY_RENAME_COMPLETION).
    /// </summary>
    internal async Task CompleteOutOfRootRenameAsync(string sourceNormalizedOrFullPath, string targetNormalizedOrFullPath, bool isDirectory)
    {
        string? sourceFull = null;
        var sourceRelative = "";
        try
        {
            if (string.IsNullOrWhiteSpace(sourceNormalizedOrFullPath) || !CloudCallbackPath.IsInside(_root, sourceNormalizedOrFullPath))
                return;
            if (!string.IsNullOrWhiteSpace(targetNormalizedOrFullPath) && CloudCallbackPath.IsInside(_root, targetNormalizedOrFullPath))
                return;
            sourceFull = CloudCallbackPath.FullPath(_root, sourceNormalizedOrFullPath);
            sourceRelative = RelativePath(sourceFull);
            var sourceIgnored = (!isDirectory && TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(sourceFull))) || IsLocalOnly(sourceFull);
            if (sourceIgnored || sourceRelative.Length == 0) return;
            if (File.Exists(sourceFull) || Directory.Exists(sourceFull)) return;
            if (isDirectory)
            {
                if (await TryDeleteMovedOutDirectoryAsync(sourceRelative, _shutdown.Token))
                {
                    SyncState.ForgetBaselines(sourceRelative);
                    ClearFileState(sourceRelative);
                    Activity?.AddDeleted(VaultId, sourceRelative, true);
                }
                else
                {
                    Console.Error.WriteLine($"Not deleted in the vault on folder move-out (unseen or changed remote children, protected items, or type change; reconciling): {AppLog.Redacted(sourceRelative)}");
                    _failedDirectories[ParentOf(sourceRelative)] = 0;
                    _failedDirectories[sourceRelative] = 0;
                    _ = Track(ReconcileSoonAsync(ParentOf(sourceRelative)));
                }
                return;
            }
            if (await IsProtectedDocShortcutAsync(sourceRelative)) return;
            if (await DeleteFromVaultAsync(sourceRelative, isDirectory: false))
                Activity?.AddDeleted(VaultId, sourceRelative, false);
        }
        catch (Exception error) when (!Cancellation.IsRequested(error, _shutdown.Token))
        {
            Console.Error.WriteLine($"Out-of-root rename completion failed: {AppLog.Describe(error)}");
            RecordDeleteFailure(sourceRelative, isDirectory, error);
        }
        finally
        {
            if (sourceFull is not null) _pendingOutOfRootRenames.TryRemove(sourceFull, out _);
        }
    }

    private async Task<bool> TryDeleteMovedOutDirectoryAsync(string directoryRelative, CancellationToken ct)
    {
        // Fail closed if SyncState cannot be read: never trash a moved folder when we cannot verify its synced children.
        if (!SyncState.TryGetKnownBaseline(directoryRelative, out _))
            return false;
        if (await _vault.CurrentFileAsync(directoryRelative, ct).ConfigureAwait(false) is { IsDirectory: false })
            return false;

        var directories = new List<string> { directoryRelative };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directoryRelative };
        var verifiedFiles = new List<(string Path, SyncBaseline Baseline)>();
        var pending = new Queue<string>();
        pending.Enqueue(directoryRelative);
        while (pending.Count > 0)
        {
            var dir = pending.Dequeue();
            var children = await _vault.ListChildrenNowAsync(dir, ct).ConfigureAwait(false);
            foreach (var child in children)
            {
                if (child.IsDirectory)
                {
                    if (visited.Add(child.Path))
                    {
                        directories.Add(child.Path);
                        pending.Enqueue(child.Path);
                    }
                    continue;
                }
                if (await IsProtectedDocShortcutAsync(child.Path).ConfigureAwait(false))
                    return false;
                if (!SyncState.TryGetKnownBaseline(child.Path, out var baseline) || baseline is null)
                    return false;
                if (baseline.RemoteRevision is { Length: > 0 } knownRev)
                {
                    if (child.Revision is { Length: > 0 } liveRev
                        && !string.Equals(knownRev, liveRev, StringComparison.Ordinal))
                        return false;
                }
                else if (baseline.RemoteId is { Length: > 0 } knownId)
                {
                    if (child.Revision is { Length: > 0 })
                        return false;
                    if (string.IsNullOrEmpty(child.ObjectId)
                        || !string.Equals(knownId, child.ObjectId, StringComparison.Ordinal))
                        return false;
                }
                else
                {
                    return false;
                }
                verifiedFiles.Add((child.Path, baseline));
            }
        }

        foreach (var (filePath, baseline) in verifiedFiles)
        {
            if (baseline.RemoteRevision is { Length: > 0 } expectedRev)
            {
                if (!await _vault.DeleteVersionAsync(filePath, expectedRev, ct).ConfigureAwait(false))
                    return false;
            }
            else
            {
                var remote = await _vault.CurrentFileAsync(filePath, ct).ConfigureAwait(false);
                if (remote is not null)
                {
                    if (remote.IsDirectory
                        || remote.Revision is { Length: > 0 }
                        || string.IsNullOrEmpty(remote.ObjectId)
                        || !string.Equals(remote.ObjectId, baseline.RemoteId, StringComparison.Ordinal))
                        return false;
                    await _vault.DeleteAsync(filePath, ct).ConfigureAwait(false);
                }
            }
            SyncState.ForgetBaselines(filePath);
            ClearFileState(filePath);
        }

        for (var i = directories.Count - 1; i >= 0; i--)
        {
            var dirPath = directories[i];
            if (!await _vault.DeleteDirectoryFromSyncRootAsync(dirPath, ct).ConfigureAwait(false))
                return false;
            SyncState.ForgetBaselines(dirPath);
            ClearFileState(dirPath);
        }

        return true;
    }

    private async Task RenameAndAcknowledgeAsync(CF_CALLBACK_INFO info, string targetPath, bool isDirectory)
    {
        NTStatus status = NTStatus.STATUS_SUCCESS;
        try
        {
            var source = CloudCallbackPath.RelativePath(_root, info.NormalizedPath);
            var sourceFull = CloudCallbackPath.FullPath(_root, info.NormalizedPath);
            var sourceIgnored = (!isDirectory && TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(sourceFull))) || IsLocalOnly(sourceFull);
            // Moved out of the vault folder (or cut-pasted outside / Recycle Bin): acknowledge first so Windows can
            // hydrate online-only placeholders before moving them out; NOTIFY_RENAME_COMPLETION deletes from the cloud.
            if (!CloudCallbackPath.IsInside(_root, targetPath))
            {
                if (!isDirectory && await IsProtectedDocShortcutAsync(source))
                    status = new NTStatus(0xC0000022); // STATUS_ACCESS_DENIED
                else if (!sourceIgnored)
                    _pendingOutOfRootRenames[sourceFull] = new PendingOutOfRootRename(isDirectory, targetPath ?? string.Empty);
            }
            else
            {
                var target = CloudCallbackPath.RelativePath(_root, targetPath);
                var targetFull = CloudCallbackPath.FullPath(_root, targetPath);
                var targetIgnored = (!isDirectory && TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(targetFull))) || IsLocalOnly(targetFull);
                if (sourceIgnored || targetIgnored)
                {
                    // Transient save rename (e.g. Word doc.docx -> ~WRL0001.tmp) or LocalOnly folder: acknowledge locally
                    // without moving in the vault or shifting SyncState baselines away from the real document path (P1-1).
                    _renamedInSync.TryRemove(targetFull, out _);
                }
                else
                {
                    var sourceBaseline = isDirectory ? null : SyncState.GetBaseline(source);
                    // Path 5: Zero hashing inside CFAPI's 60s NotifyRename callback — capture only an O(1) RenameTicket.
                    if (!isDirectory && CaptureRenameTicket(sourceFull, requireInSync: true, sourceBaseline) is { } ticket)
                        _renamedInSync[targetFull] = ticket;
                    else
                        _renamedInSync.TryRemove(targetFull, out _);
                    VaultEntry? reboundReplacedEntry = null;
                    if (!_remoteRenames.ContainsKey(targetFull))
                    {
                        if (!isDirectory && !string.Equals(sourceFull, targetFull, StringComparison.OrdinalIgnoreCase) && File.Exists(targetFull)
                            && SyncState.GetBaseline(target) is { RemoteRevision.Length: > 0 } replaced)
                        {
                            var targetBlockedStatus = ProbeReplaceTargetBlocked(targetFull);
                            if (targetBlockedStatus is { } blocked)
                            {
                                _renamedInSync.TryRemove(targetFull, out _);
                                status = blocked;
                            }
                            else if (await _vault.ReplaceAsync(source, target, replaced.RemoteRevision, sourceBaseline?.RemoteId, sourceBaseline?.RemoteRevision, _shutdown.Token))
                            {
                                SyncState.ForgetBaselines(target);
                                MarkReplacedByRename(targetFull);
                                RecordRename(source, target, isDirectory);
                                reboundReplacedEntry = await _vault.CurrentFileAsync(target, _shutdown.Token);
                            }
                            else
                            {
                                Console.Error.WriteLine($"Not renamed over a file changed elsewhere since this PC had it (both kept): {AppLog.Redacted(target)}");
                                _renamedInSync.TryRemove(targetFull, out _);
                                status = new NTStatus(0xC0000001);
                                _ = Track(ReconcileSoonAsync(ParentOf(target)));
                            }
                        }
                        else if (await _vault.MoveAsync(source, target, sourceBaseline?.RemoteId, sourceBaseline?.RemoteRevision, _shutdown.Token))
                        {
                            RecordRename(source, target, isDirectory);
                        }
                        else
                        {
                            var there = isDirectory
                                ? _vault.Index.Entries.ContainsKey(target)
                                : sourceBaseline?.RemoteId is { Length: > 0 } sourceId
                                  && await _vault.CurrentFileAsync(target, _shutdown.Token) is { ObjectId: { } targetId }
                                  && targetId == sourceId;
                            if (!there)
                            {
                                _renamedInSync.TryRemove(targetFull, out _);
                                status = new NTStatus(0xC0000001);
                                _ = Track(ReconcileSoonAsync(ParentOf(source)));
                            }
                        }
                    }
                    if (status == NTStatus.STATUS_SUCCESS)
                    {
                        MoveFileState(sourceFull, targetFull);
                        if (reboundReplacedEntry is { ObjectId.Length: > 0, Revision.Length: > 0 })
                        {
                            var existingMoved = SyncState.GetBaseline(target);
                            SyncState.SetBaseline(target, BaselineOf(
                                reboundReplacedEntry,
                                existingMoved?.PlainSha256,
                                reboundReplacedEntry.PlaintextSize,
                                existingMoved?.LocalFileId ?? Placeholders.FileId(targetFull)));
                        }
                        if (isDirectory) _marks.Set(targetFull, PathMark.RenamedFolder);
                    }
                }
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Rename rejected: {AppLog.Describe(error)}");
            status = new NTStatus(0xC0000001);
        }
        var opInfo = OperationOf(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_RENAME);
        var opParams = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.ACKRENAME { CompletionStatus = status });
        CfExecute(opInfo, ref opParams).ThrowIfFailed();
    }

    private static NTStatus? ProbeReplaceTargetBlocked(string targetFull)
    {
        try
        {
            using var attrHandle = FileHandles.Open(targetFull, FileHandles.ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
            var (attr, tag) = FileHandles.AttributeTag(attrHandle);
            if (FileHandles.IsForeignReparse(tag) || (attr & FileHandles.AttributeDirectory) != 0)
                return new NTStatus(0xC0000022); // STATUS_ACCESS_DENIED
            if ((attr & FileHandles.AttributeReadOnly) != 0)
                return new NTStatus(0xC0000022); // STATUS_ACCESS_DENIED
            using var deleteProbe = FileHandles.Open(targetFull, FileHandles.Delete, FileShare.ReadWrite | FileShare.Delete);
            return null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException) { return new NTStatus(0xC0000022); } // STATUS_ACCESS_DENIED
        catch (IOException error) when (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            return new NTStatus(0xC0000043); // STATUS_SHARING_VIOLATION
        }
        catch (IOException) { return null; }
    }

    /// <summary>Whether a full path is inside this folder (below its root).</summary>
    private bool IsUnderRoot(string fullPath) =>
        fullPath.Length > _root.Length + 1 && fullPath.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>A folder is looked at again in a moment (off the callback that found it out of date). Failures are only logged.</summary>
    private async Task ReconcileSoonAsync(string directory, TimeSpan? after = null)
    {
        try
        {
            await Task.Delay(after ?? TimeSpan.FromSeconds(1), _shutdown.Token);
            await ReconcileDirectoryAsync(directory);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception error)
        {
            _failedDirectories[directory] = 0;
            Console.Error.WriteLine($"Directory refresh failed for {AppLog.Redacted(directory)}: {AppLog.Describe(error)}");
        }
    }

    /// <summary>
    /// A rename in Explorer's folder, for "最近のアクティビティ": in the same folder it is "名前を変更しました" (with the
    /// old name); into another folder, "移動しました".
    /// </summary>
    private void RecordRename(string source, string target, bool isDirectory)
    {
        if (Activity is not { } activity) return;
        var (from, to) = (CryptDrive.Upload.ActivityLog.ParentOf(source), CryptDrive.Upload.ActivityLog.ParentOf(target));
        var name = CryptDrive.Upload.ActivityLog.NameOf(target, false);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            var old = CryptDrive.Upload.ActivityLog.NameOf(source, false);
            if (old != name) activity.Add(new CryptDrive.Upload.ActivityRecord(VaultId, CryptDrive.Upload.ActivityKind.Renamed, name, target, isDirectory, to, activity.Now, OldName: old));
        }
        else activity.AddItems(VaultId, CryptDrive.Upload.ActivityKind.Moved, to, [(target, isDirectory)]);
    }

    private void LocalChanged(object sender, FileSystemEventArgs args)
    {
        if (IsLocalOnly(args.FullPath)) return;
        if (Directory.Exists(args.FullPath))
        {
            HydrateIfPinned(args.FullPath);
            return;
        }
        if (TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(args.FullPath))) return;
        if (TryGetPlaceholderInfo(args.FullPath, out var placeholder))
        {
            var unpinned = placeholder.PinState == CF_PIN_STATE.CF_PIN_STATE_UNPINNED ? PathMark.Unpinned : PathMark.None;
            var freedBefore = (_marks.Update(args.FullPath, word => word & ~PathMark.Unpinned | unpinned) & PathMark.Unpinned) != 0;
            if (placeholder.PinState == CF_PIN_STATE.CF_PIN_STATE_PINNED && placeholder.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC)
                HydrateIfPinned(args.FullPath);
            if (!freedBefore && unpinned != 0 && placeholder.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC)
            {
                try { DehydrateFile(args.FullPath, RelativePath(args.FullPath)); }
                catch (Exception error) { Console.Error.WriteLine($"Could not release local cache for {AppLog.Redacted(RelativePath(args.FullPath))}: {AppLog.Describe(error)}"); }
            }
        }
        _ = UploadWhenReadyAsync(args.FullPath);
    }

    internal async Task LocalCreatedAsync(FileSystemEventArgs args)
    {
        if (IsLocalOnly(args.FullPath)) return;
        try
        {
            if (Directory.Exists(args.FullPath)) await AddLocalDirectoryAsync(args.FullPath);
            else if (TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(args.FullPath))) return;
            else if (IsInSyncPlaceholder(args.FullPath))
                HydrateIfPinned(args.FullPath);
            else
                await UploadWhenReadyAsync(args.FullPath);
        }
        catch (Exception error) { Console.Error.WriteLine($"Create sync failed: {AppLog.Describe(error)}"); }
    }

    internal async Task LocalDeletedAsync(string fullPath)
    {
        if (TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(fullPath))) return;
        try
        {
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath) && IsUnderRoot(fullPath)
                && _pendingOutOfRootRenames.TryGetValue(fullPath, out var movedOut))
            {
                if (movedOut.TryClaim())
                    await EnqueueOrderedCompletionAsync(() => CompleteOutOfRootRenameAsync(fullPath, movedOut.TargetPath, movedOut.IsDirectory));
                return;
            }
            if ((_marks.Update(fullPath, static word => (word & PathMark.Sending) != 0 ? word | PathMark.DeletedWhileSending : word) & PathMark.Sending) != 0) return;
            await Task.Delay(TimeSpan.FromSeconds(1), _shutdown.Token);
            if (File.Exists(fullPath) || Directory.Exists(fullPath) || !IsUnderRoot(fullPath)) return;
            var relative = RelativePath(fullPath);
            var replaced = IsReplacedByRename(fullPath);
            ClearFileState(relative);
            if (_remoteDeletes.ContainsKey(fullPath) || replaced) return;
            if (!SyncState.TryGetKnownBaseline(relative, out var ancestor) || ancestor is not { RemoteRevision.Length: > 0 }) return;
            if (await DeleteFromVaultAsync(relative, isDirectory: false))
            {
                SyncState.RemoveCopy(relative);
                Activity?.AddDeleted(VaultId, relative, false);
                Console.WriteLine($"Deleted here before it was a placeholder; its version in the vault goes too: {AppLog.Redacted(relative)}");
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception error)
        {
            Console.Error.WriteLine($"A file deleted here could not be deleted in the vault: {AppLog.Describe(error)}");
            if (IsUnderRoot(fullPath))
            {
                var rel = RelativePath(fullPath);
                _failedDirectories[ParentOf(rel)] = 0;
                Activity?.Add(new CryptDrive.Upload.ActivityRecord(VaultId, CryptDrive.Upload.ActivityKind.Failed,
                    CryptDrive.Upload.ActivityLog.NameOf(rel, false), rel, false, ParentOf(rel),
                    Activity.Now, ErrorMessage: AppLog.Describe(error)));
            }
        }
    }

    internal Task AddLocalDirectoryForTestingAsync(string fullPath) => AddLocalDirectoryAsync(fullPath);

    /// <summary>
    /// Creates a folder made (or moved) in the sync root in the vault, turns it into a placeholder, and walks any
    /// pre-existing children (P0-3: a same-volume folder move emits only one Created/Renamed event for the top folder;
    /// D10 / R3-78, 107: owes <see cref="Owed.Rescan"/> on failure so unsent children are picked up by the next scan).
    /// </summary>
    private async Task AddLocalDirectoryAsync(string fullPath)
    {
        if (IsLocalOnly(fullPath) || !Directory.Exists(fullPath)) return;
        if (IsForeignReparsePoint(fullPath) || IsInSyncPlaceholder(fullPath)) return;
        var relative = Path.GetRelativePath(_root, fullPath).Replace('\\', '/');
        if (HasNonCanonicalSegment(relative))
        {
            Console.Error.WriteLine($"Skipping sync of non-canonical folder name: {AppLog.Redacted(relative)}");
            return;
        }
        try
        {
            await _vault.AddDirectoryAsync(relative, _shutdown.Token);
        }
        catch (Exception error) when (!Cancellation.IsRequested(error, _shutdown.Token))
        {
            Owe(Owed.Rescan);
            throw;
        }
        _knownDirectories[relative] = 0;
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.WriteData | FileHandles.ReadAttributes,
                FileShare.Read | FileShare.Write | FileShare.Delete, directory: true);
            if (FileHandles.IsForeignReparse(FileHandles.AttributeTag(handle).ReparseTag)) return;
            var added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                CfConvertToPlaceholder(new HFILE(handle.DangerousGetHandle()), IntPtr.Zero, 0,
                    CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC | CF_CONVERT_FLAGS.CF_CONVERT_FLAG_ENABLE_ON_DEMAND_POPULATION, out _).ThrowIfFailed();
            }
            finally { if (added) handle.DangerousRelease(); }
        }
        catch (Exception error) when (error is IOException or Win32Exception or COMException or UnauthorizedAccessException)
        {
            Owe(Owed.Rescan);
            Console.Error.WriteLine($"Could not convert folder to placeholder for {AppLog.Redacted(relative)}: {AppLog.Describe(error)}");
        }
        await SyncLocalDirectoryChildrenAsync(fullPath);
    }

    private async Task SyncLocalDirectoryChildrenAsync(string fullPath)
    {
        FileSystemInfo[] entries;
        try { entries = new DirectoryInfo(fullPath).EnumerateFileSystemInfos().ToArray(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Owe(Owed.Rescan);
            return;
        }
        foreach (var entry in entries)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            if (entry.LinkTarget is not null) continue;
            if (IsLocalOnly(entry.FullName)) continue;
            if (entry is DirectoryInfo)
            {
                try { await AddLocalDirectoryAsync(entry.FullName); }
                catch (Exception error) when (!Cancellation.IsRequested(error, _shutdown.Token))
                {
                    Owe(Owed.Rescan);
                    Console.Error.WriteLine($"Could not sync moved subfolder {AppLog.Redacted(RelativePath(entry.FullName))}: {AppLog.Describe(error)}");
                }
            }
            else if (!TransientSyncFiles.IsIgnoredForCloudSync(entry.Name) && !IsInSyncPlaceholder(entry.FullName))
            {
                await UploadWhenReadyAsync(entry.FullName);
            }
        }
    }

    /// <summary>
    /// Opens a file of the folder to send it: the file itself, never what a link leads to. Rejects any intermediate
    /// foreign reparse directory (junction/symlink) between <see cref="_root"/> and <paramref name="fullPath"/> as well
    /// as a foreign reparse point on the file handle itself.
    /// </summary>
    private FileStream OpenToSend(string fullPath)
    {
        if (FileHandles.HasForeignReparseAncestor(_root, fullPath))
            throw new IOException("A link in the folder is not sent.");
        var handle = FileHandles.Open(fullPath, FileHandles.GenericRead, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            if (FileHandles.IsForeignReparse(FileHandles.AttributeTag(handle).ReparseTag)) throw new IOException("A link in the folder is not sent.");
            return new FileStream(handle, System.IO.FileAccess.Read, 128 * 1024, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static bool IsForeignReparsePoint(string fullPath)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory: Directory.Exists(fullPath));
            var (_, tag) = FileHandles.AttributeTag(handle);
            return FileHandles.IsForeignReparse(tag);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }


    public int ExplorerUploads => _uploads.Count;

    internal Task UploadWhenReadyAsync(string fullPath) => TrackIn(_uploads, UploadWhenReadyCoreAsync(fullPath));

    private async Task UploadWhenReadyCoreAsync(string fullPath)
    {
        if (TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(fullPath))) return;
        if (Directory.Exists(fullPath) || !File.Exists(fullPath) || IsForeignReparsePoint(fullPath) || IsInSyncPlaceholder(fullPath)) return;
        var relativePath = Path.GetRelativePath(_root, fullPath).Replace('\\', '/');
        if (HasNonCanonicalSegment(relativePath))
        {
            Console.Error.WriteLine($"Skipping upload of non-canonical filename: {AppLog.Redacted(relativePath)}");
            return;
        }
        // Being sent right now, and changed again: looked at once more when that send is over. (Dropped here, the
        // newest change was never sent: the send under way marked the file in sync, and it was emptied later.)
        if ((_marks.Update(fullPath, static word => word | ((word & PathMark.Sending) != 0 ? PathMark.ChangedWhileSending : PathMark.Sending)) & PathMark.Sending) != 0) return;
        try
        {
            await Task.Delay(750, _shutdown.Token);
            // (gone meanwhile: a program's temporary file, deleted as its save ended. Nothing to send, and no failure, R-5)
            if (!File.Exists(fullPath)) return;
            if (IsInSyncPlaceholder(fullPath)) return;
            // A placeholder whose data is not on this PC (cloud only) holds nothing of this PC's to send, by whatever way it
            // came here (a rename whose in-sync mark was not put back, a watcher event): never sent. Reading it would only
            // fail (the provider's own reads do not fetch, BLOCK_SELF_IMPLICIT_HYDRATION), be tried again every minute,
            // and keep the vault "busy" for good (IsTransferring). (IsLocalChange already leaves such files out of the scans.)
            if (HoldsNoDataHere(fullPath))
            {
                if (TryReconcileDehydratedPlaceholderInSync(fullPath))
                    return;
                if (!HasModifiedPlaceholderData(fullPath))
                    return;
                try
                {
                    HydrateFile(fullPath);
                }
                catch (Exception hydrateError) when (!Cancellation.IsRequested(hydrateError, _shutdown.Token))
                {
                    Console.Error.WriteLine($"Could not hydrate partially modified placeholder before upload ({AppLog.Redacted(relativePath)}): {AppLog.Describe(hydrateError)}");
                    _marks.Set(fullPath, PathMark.Retry);
                    return;
                }
            }
            // Another program holds the file open for writing now (a document being edited, a download or a recording
            // growing, Word's owner file "~$…"): nothing of it is sent while it is (R-4, R-2), and nothing of it is read
            // (N-5: it was read whole each minute). Tried again with the next minute's scan, and when the watcher sees its
            // last write. The half-written state of a file never reaches the vault, and a growing file is not sent again
            // and again (44 MiB grown 1 MiB at a time went up 41 times, 940 MiB in all); a file only held while it is
            // edited, and deleted as it is closed (the owner file), never reaches the vault at all.
            if (IsHeldForWriting(fullPath))
            {
                _marks.Set(fullPath, PathMark.Retry);
                return;
            }
            // (named in the notification area once its bytes begin to go up, NameAsSending: a file only checked here is not, Fable L-3)
            var local = new FileInfo(fullPath);
            _vault.Index.Entries.TryGetValue(relativePath, out var stored);
            // A file kept on this PC that was in the vault when the vault was locked (or CryptDrive quit), unchanged since:
            // locking made it a plain file; it becomes the vault's placeholder again, in sync, instead of being sent again.
            // (when the vault's copy is known to be another one now, it goes the usual way below)
            // (the lock's note with the file's bytes names it, whatever its size and time now: an edit since the lock is decided
            // there too, never taken for a file made here, GPT W-01. A line of 1.0 without the bytes: only while unchanged)
            if (!TryGetPlaceholderInfo(fullPath, out _))
            {
                var keptAtLock = KeptAtLock;
                if (keptAtLock is null)
                {
                    var existing = stored is { IsDirectory: false } ? stored : await _vault.CurrentFileAsync(relativePath, _shutdown.Token);
                    if (existing is { IsDirectory: false })
                    {
                        if (IsVirtualDocShortcut(existing)) return;
                        _marks.Set(fullPath, PathMark.Retry);
                        return;
                    }
                }
                else if (IsNotedWithBytes(keptAtLock, relativePath) || LockedExplorerFolder.WasKeptInSync(keptAtLock, _root, local))
                {
                    switch (await KeptSinceLockAsync(fullPath, relativePath, stored, keptAtLock))
                    {
                        case KeptOutcome.Settled:
                        case KeptOutcome.Waiting:
                            return;
                    }
                }
            }
            var current = await _vault.CurrentFileAsync(relativePath, _shutdown.Token);
            if (current is not null && IsVirtualDocShortcut(current))
            {
                Console.Error.WriteLine($"Skipping upload for read-only Google Docs shortcut: {AppLog.Redacted(relativePath)}");
                return;
            }
            if (await KeepBothIfChangedElsewhereAsync(fullPath, relativePath, current)) return;
            await PutAsync(fullPath, current);
        }
        // (the provider is shutting down: nothing to report. Any other cancellation is a request that got no answer in
        // time: a failed send like any other, kept to be tried again)
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (UnauthorizedAccessException error) when (fullPath.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Skipping upload for read-only shortcut {AppLog.Redacted(relativePath)}: {AppLog.Describe(error)}");
        }
        // Still being written by the program that made it (a large file being copied in): not a failure. It is tried
        // again by itself, when the program is done (its last write is seen) and with the next scan.
        catch (IOException error) when (IsSharingViolation(error))
        {
            if (File.Exists(fullPath)) _marks.Set(fullPath, PathMark.Retry);
        }
        // (gone while it was handled: a temporary file a save deleted. Nothing to send, and no failure in the history, R-5)
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException && !File.Exists(fullPath)) { }
        catch (Exception error)
        {
            if ((error as CryptDrive.Google.DriveLimitException ?? error.InnerException as CryptDrive.Google.DriveLimitException) is { } limit)
                _uploadsPausedUntil = DateTime.UtcNow + limit.WaitBeforeRetry;
            var shown = error is OperationCanceledException timeout ? Cancellation.AsFailure(timeout) : error;
            Console.Error.WriteLine($"Upload failed for {AppLog.Redacted(RelativePath(fullPath))}: {AppLog.Describe(error)}");
            // (gone meanwhile: nothing to try again, and no line for a file that is not there any more, R-5)
            if (!File.Exists(fullPath)) return;
            _marks.Set(fullPath, PathMark.Retry);
            if (Activity is { } activity)
            {
                // (one line per file: a later failure of the same file replaces it)
                var relative = Path.GetRelativePath(_root, fullPath).Replace('\\', '/');
                activity.RemoveFailures(VaultId, relative);
                activity.Add(new CryptDrive.Upload.ActivityRecord(VaultId, CryptDrive.Upload.ActivityKind.Failed,
                    Loc.F("{0} をアップロード", Path.GetFileName(fullPath)), relative, false, CryptDrive.Upload.ActivityLog.ParentOf(relative),
                    activity.Now, ErrorMessage: shown.Message));
            }
        }
        finally
        {
            var ended = _marks.Take(fullPath, PathMark.Sending | PathMark.ChangedWhileSending | PathMark.DeletedWhileSending);
            // (this file is no longer the one being sent: another one may be by now)
            _sendingNow.TryRemove(relativePath, out _);
            // Changed again while it was sent (or found changed once it was): looked at once more.
            if ((ended & PathMark.ChangedWhileSending) != 0 && !_shutdown.IsCancellationRequested) _ = UploadWhenReadyAsync(fullPath);
            // Deleted here while it was being sent: the version just sent leaves the vault too (R-2).
            if ((ended & PathMark.DeletedWhileSending) != 0 && !File.Exists(fullPath) && !_shutdown.IsCancellationRequested) _ = Track(LocalDeletedAsync(fullPath));
        }
    }

    /// <summary>
    /// Whether another program holds the file open for writing now: it cannot be opened for reading by a handle that
    /// lets no one else write to it (a sharing violation). Anything else (gone, refused) is the send's to find out.
    /// </summary>
    internal static bool IsHeldForWriting(string fullPath)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.GenericRead, FileShare.Read | FileShare.Delete);
            return false;
        }
        catch (IOException error) when (IsSharingViolation(error)) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>What became of a file kept on this PC since the lock (<see cref="KeptSinceLockAsync"/>).</summary>
    private enum KeptOutcome
    {
        /// <summary>The vault's placeholder in sync again (or nothing more to do now): nothing is sent.</summary>
        Settled,
        /// <summary>Not settled yet (being compared in the background, or not known now): nothing is sent, it is tried again.</summary>
        Waiting,
        /// <summary>Changed here since the lock, or not bound to the vault's version: the usual way (sent, or kept both ways).</summary>
        Changed
    }

    /// <summary>
    /// A file kept on this PC that was in the vault when the vault was locked (the lock's note names it, of its size and
    /// time): bound to the vault's version again (in sync, nothing sent) only on proof (contract D), and only to a file
    /// of the vault that is there now (GPT W-03: "not in the vault", or a folder of its name, never binds; up to Wave 2
    /// both marked the file in sync on the lock's note alone).
    /// <list type="bullet">
    /// <item>With an ancestor: the vault still holds the ancestor's object and version, and the file still holds the bytes
    /// the lock (or the ancestor) noted.</item>
    /// <item>Without one (Fable M-4, N-1; GPT W-01): first, does the file still hold the bytes the lock noted (read once,
    /// on a handle no one writes through, and remembered while it stays the same file of the same size and time)? An edit
    /// since is a change here, never held back. Then, the vault's version of the same length, read and compared: at once
    /// up to <see cref="MaxCompareBytes"/>; larger (a 712 MB video), in the background, one file at a time, streamed
    /// (nothing kept in memory), bound to the version listed, once (<see cref="KeptCheckWorkerAsync"/>). Up to Wave 2 such
    /// a file waited for good, read whole at every look at its folder, and an edit to it was taken back by the vault's
    /// old version (only a copy kept it). The same bytes: bound. Other bytes: kept both ways (one copy, as the rule says).</item>
    /// </list>
    /// </summary>
    private async Task<KeptOutcome> KeptSinceLockAsync(string fullPath, string relativePath, VaultEntry? stored, IReadOnlyDictionary<string, LockedExplorerFolder.KeptFile> keptAtLock)
    {
        var noted = keptAtLock.GetValueOrDefault(relativePath);
        var keptNote = noted.Sha256;
        stored ??= await _vault.CurrentFileAsync(relativePath, _shutdown.Token);
        if (stored is null || stored.IsDirectory) return KeptOutcome.Changed;
        if (!SyncState.TryGetKnownBaseline(relativePath, out var known)) return Retry();
        if (known is not null)
        {
            // Check remote match FIRST before hashing local file (saves a full pass on H-2 remote-changed files).
            if (stored.ObjectId != known.RemoteId || stored.Revision != known.RemoteRevision) return KeptOutcome.Changed;
            if ((keptNote ?? known.PlainSha256) is not { } expected) return KeptOutcome.Changed;
            var expectedLen = keptNote is not null ? noted.Length : known.Length;
            return TryBindKept(expected, expectedLen, recordAncestorOnChanged: false);
        }
        if (keptNote is null) return KeptOutcome.Changed;
        bool vaultSame;
        if (stored.PlaintextSize != noted.Length) vaultSame = false;
        else if (stored.PlaintextSize > MaxCompareBytes)
        {
            if (KnownVaultHash(fullPath, stored) is not { } checkedThere)
            {
                QueueKeptCheck(fullPath, relativePath, stored, keptNote);
                return KeptOutcome.Waiting;
            }
            vaultSame = string.Equals(checkedThere, keptNote, StringComparison.OrdinalIgnoreCase);
        }
        else if (await RemotePlainSha256Async(relativePath, stored) is { } there) vaultSame = string.Equals(there, keptNote, StringComparison.OrdinalIgnoreCase);
        else return Retry();
        if (!vaultSame) return KeptOutcome.Changed;
        return TryBindKept(keptNote, noted.Length, recordAncestorOnChanged: true);

        KeptOutcome Retry()
        {
            _marks.Set(fullPath, PathMark.Retry);
            return KeptOutcome.Waiting;
        }

        KeptOutcome TryBindKept(string expectedSha, long expectedLength, bool recordAncestorOnChanged)
        {
            byte[] expectedBytes;
            try { expectedBytes = Convert.FromHexString(expectedSha); }
            catch (FormatException) { return KeptOutcome.Changed; }
            try
            {
                // 1-handle, 1-pass verify + convert + mark IN_SYNC.
                var outcome = TryMarkInSync(fullPath, relativePath, expectedLength, expectedBytes, beforeStamp: null, convertToPlaceholder: true, out _,
                    beforeMark: id => SyncState.SetBaseline(relativePath, BaselineOf(stored, expectedSha, expectedLength, id?.ToString()), flushNow: true));
                if (outcome == MarkOutcome.NotNow) return Retry();
                if (outcome == MarkOutcome.Changed)
                {
                    if (recordAncestorOnChanged)
                    {
                        // Edited here since the lock while the vault stayed unchanged (GPT W-01): record ancestor and upload edit.
                        SyncState.SetBaseline(relativePath, BaselineOf(stored, expectedSha, expectedLength, null), flushNow: true);
                        ForgetEarlierLook(fullPath, relativePath);
                        Console.WriteLine($"Changed here since the lock, the vault unchanged: sent as an edit: {AppLog.Redacted(relativePath)}");
                    }
                    return KeptOutcome.Changed;
                }
                ForgetEarlierLook(fullPath, relativePath);
                Activity?.RemoveFailures(VaultId, relativePath);
                Console.WriteLine($"Kept in sync (unchanged since the vault was locked): {AppLog.Redacted(relativePath)}");
                return KeptOutcome.Settled;
            }
            catch (Exception error) when (error is IOException or Win32Exception or COMException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Kept file verified in sync with vault, but could not convert now (retried): {AppLog.Redacted(relativePath)}: {AppLog.Describe(error)}");
                return Retry();
            }
        }
    }

    /// <summary>Whether the lock's note names a file of this path with its bytes (its SHA-256).</summary>
    private static bool IsNotedWithBytes(IReadOnlyDictionary<string, LockedExplorerFolder.KeptFile> keptAtLock, string relativePath) =>
        keptAtLock.TryGetValue(relativePath, out var noted) && noted.Sha256 is { Length: > 0 };

    private sealed record VaultHash(string? ObjectId, string? Revision, long Length, string Sha256);

    private string? KnownVaultHash(string fullPath, VaultEntry entry) =>
        _vaultHashes.TryGetValue(fullPath, out var known) && known.ObjectId == entry.ObjectId && known.Revision == entry.Revision && known.Length == entry.PlaintextSize
            ? known.Sha256 : null;

    private readonly Channel<(string FullPath, string Relative, VaultEntry Entry, string? Sha)> _keptChecks = Channel.CreateUnbounded<(string, string, VaultEntry, string?)>();
    private int _keptChecking;
    private Task? _keptWorker;

    private void QueueKeptCheck(string fullPath, string relativePath, VaultEntry entry, string? sha)
    {
        _marks.Set(fullPath, PathMark.Pending);
        if (Volatile.Read(ref _disposed) != 0 || (_marks.Update(fullPath, static word => word | PathMark.KeptCheck) & PathMark.KeptCheck) != 0) return;
        lock (_keptChecks) _keptWorker ??= Task.Run(KeptCheckWorkerAsync);
        Console.Error.WriteLine(sha is not null
            ? $"A file kept since the lock is compared with the vault's version in the background (too large to compare at once, no ancestor): {AppLog.Redacted(relativePath)}"
            : $"A file of this PC's without an ancestor is compared with the vault's version in the background (too large to compare at once; nothing is sent meanwhile): {AppLog.Redacted(relativePath)}");
        if (!_keptChecks.Writer.TryWrite((fullPath, relativePath, entry, sha))) _marks.Take(fullPath, PathMark.KeptCheck);
    }

    internal async Task<bool> WaitForKeptChecksAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while ((_marks.Any(PathMark.KeptCheck) || Volatile.Read(ref _keptChecking) > 0) && DateTime.UtcNow < until) await Task.Delay(50);
        return !_marks.Any(PathMark.KeptCheck) && Volatile.Read(ref _keptChecking) == 0;
    }

    /// <summary>
    /// The background check of files too large to compare at once (Fable N-1; and, since the live check of 2026-12-05,
    /// files of this PC's without an ancestor): one at a time, cancelled with the provider. The vault's version is read
    /// streamed and hashed (bound to the version listed); its SHA-256 is kept for that version, and the file is handled
    /// again at once (bound when the bytes are the same; kept both ways when not). A version that could not be read now
    /// is tried again with the file's next look (the next minute's scan): never taken for other bytes.
    /// </summary>
    private async Task KeptCheckWorkerAsync()
    {
        try
        {
            await foreach (var (fullPath, relative, entry, sha) in _keptChecks.Reader.ReadAllAsync(_shutdown.Token))
            {
                Interlocked.Increment(ref _keptChecking);
                try
                {
                    var there = await RemotePlainSha256Async(relative, entry, anySize: true);
                    if (there is null) _marks.Set(fullPath, PathMark.Retry);
                    else
                    {
                        _vaultHashes[fullPath] = new VaultHash(entry.ObjectId, entry.Revision, entry.PlaintextSize, there);
                        Console.Error.WriteLine(sha is not null
                            ? $"A file kept since the lock was compared with the vault's version ({(string.Equals(there, sha, StringComparison.OrdinalIgnoreCase) ? "the same bytes: bound to it" : "other bytes: both kept")}): {AppLog.Redacted(relative)}"
                            : $"The vault's version of a file without an ancestor was read in the background (decided now on this PC's bytes): {AppLog.Redacted(relative)}");
                        _marks.Take(fullPath, PathMark.KeptCheck);
                        await UploadWhenReadyAsync(fullPath);
                    }
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
                catch (Exception error) { Console.Error.WriteLine($"The background check of a kept file failed (tried again later): {AppLog.Describe(error)}"); _marks.Set(fullPath, PathMark.Retry); }
                finally
                {
                    _marks.Take(fullPath, PathMark.KeptCheck);
                    Interlocked.Decrement(ref _keptChecking);
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    /// <summary>
    /// Whether a file of the folder is a plain file kept since the lock, as the lock noted it with its bytes (its size and
    /// time): the upload's way decides it (<see cref="KeptSinceLockAsync"/>), and nothing else reads it meanwhile.
    /// </summary>
    private bool IsKeptPlainFile(string fullPath)
    {
        try
        {
            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0) return false;
            var keptAtLock = KeptAtLock;
            return keptAtLock is null || LockedExplorerFolder.WasKeptInSyncWithBytes(keptAtLock, _root, new FileInfo(fullPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Whether a file holds data here that Windows does not say is the vault's (a plain file, or a placeholder not in sync
    /// with its data here): by its attributes and in-sync state alone, nothing of its data read. A file that cannot be
    /// looked at now: false (the usual way finds it unknown).
    /// </summary>
    private static bool HoldsDataOutOfSync(string fullPath)
    {
        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & (FileAttributes.Directory | RecallOnDataAccessAttribute | FileAttributes.Offline)) != 0) return false;
            return (attributes & FileAttributes.ReparsePoint) == 0 || !IsInSyncPlaceholder(fullPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether the file's data is not on this PC (RECALL_ON_DATA_ACCESS or OFFLINE: a placeholder in the cloud only).</summary>
    internal static bool HoldsNoDataHere(string fullPath)
    {
        try { return (File.GetAttributes(fullPath) & (RecallOnDataAccessAttribute | FileAttributes.Offline)) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION: another program has the file open in a way that does not let it be read now.</summary>
    internal static bool IsSharingViolation(IOException error) => error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    private static bool IsHeldElsewhere(IOException error) => error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) or unchecked((int)0x80070005);

    /// <summary>
    /// Path 1 (1-Pass 1-Hash): captures <see cref="LocalFileStamp"/> on the sending <see cref="FileStream"/> handle,
    /// streams through <see cref="CryptDrive.Upload.HashingReadStream"/> (1 pass), records the baseline immediately,
    /// and marks IN_SYNC via <see cref="TryMarkInSync"/> (0-byte O(1) USN fast path on NTFS).
    /// </summary>
    private async Task PutAsync(string fullPath, VaultEntry? expected)
    {
        var relative = Path.GetRelativePath(_root, fullPath).Replace('\\', '/');
        for (var attempt = 0; ; attempt++)
        {
            byte[] sentSha256;
            long sentLength;
            LocalFileStamp beforeStamp;
            VaultEntry? sent;
            try
            {
                if (!File.Exists(fullPath)) throw new FileNotFoundException(Loc.T("ドライブにファイルがありません。"), relative);
                await using var file = OpenToSend(fullPath);
                beforeStamp = FileHandles.CaptureStamp(file.SafeFileHandle);
                await using var input = new CryptDrive.Upload.HashingReadStream(file);
                NameAsSending(relative);
                sent = await _vault.PutVersionEntryAsync(relative, input, expected, modifiedUtc: null, _shutdown.Token);
                (sentSha256, sentLength) = (input.Sha256, input.Count);
            }
            catch (IOException error) when (attempt < 9 && IsSharingViolation(error))
            {
                await Task.Delay(500, _shutdown.Token);
                continue;
            }
            if (sent is not null)
                SyncState.SetBaseline(relative, BaselineOf(sent, Convert.ToHexString(sentSha256), sentLength, beforeStamp.FileId?.ToString()), flushNow: true);
            _marks.Take(fullPath, PathMark.ChangedElsewhere);
            try
            {
                var outcome = TryMarkInSync(fullPath, relative, sentLength, sentSha256, beforeStamp, convertToPlaceholder: false, out _);
                if (outcome == MarkOutcome.NotNow)
                {
                    _marks.Set(fullPath, PathMark.Retry);
                    RecordUploaded(relative);
                    return;
                }
                if (outcome == MarkOutcome.Changed)
                {
                    _marks.Set(fullPath, PathMark.ChangedWhileSending);
                    return;
                }
            }
            catch (Exception error) when (error is IOException or Win32Exception or COMException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Sent, but could not be marked in sync: {AppLog.Redacted(relative)}: {AppLog.Describe(error)}");
                if (File.Exists(fullPath)) _marks.Set(fullPath, PathMark.Retry);
                RecordUploaded(relative);
                return;
            }
            _keptAtLock?.TryRemove(relative, out _);
            RecordUploaded(relative);
            return;
        }
    }

    /// <summary>"アップロードしました" in the notification area for a file of the folder (and an earlier failure of it is gone).</summary>
    private void RecordUploaded(string relative)
    {
        if (Activity is not { } activity) return;
        activity.RemoveFailures(VaultId, relative);
        activity.AddItems(VaultId, CryptDrive.Upload.ActivityKind.Uploaded, CryptDrive.Upload.ActivityLog.ParentOf(relative), [(relative, false)]);
    }

    /// <summary>Until when unsent files wait after one of Drive's limits was reached (see <see cref="CryptDrive.Google.DriveLimitException"/>).</summary>
    private DateTime _uploadsPausedUntil;

    /// <summary>
    /// Whether anything of this folder is moving now or waits to be sent (without looking at the disk): an upload under
    /// way, a file whose sending failed and is tried again, or a download (hydration) waiting or in progress. Taking the
    /// vault off this PC (or deleting it) waits until this is false.
    /// </summary>
    public bool IsTransferring => !_uploads.IsEmpty || _marks.Any(PathMark.Sending | PathMark.Retry | PathMark.KeptCheck) || Downloads.IsBusy || Volatile.Read(ref _keptChecking) > 0;

    /// <summary>
    /// Whether this folder is actively moving bytes right now (live uploads or hydrations), excluding deferred retry queues
    /// and background kept-file checks that can remain non-empty while a document is open in an editor or the PC is offline.
    /// Used by OS sleep and shutdown guards.
    /// </summary>
    public bool IsActivelyMovingData => !_uploads.IsEmpty || _marks.Any(PathMark.Sending) || Downloads.IsBusy;

    /// <summary>
    /// Whether any locally materialized file under <paramref name="root"/> is currently held open for writing by another
    /// application (<see cref="IsHeldForWriting"/>). Read-only viewers (video players, PDF readers, Defender) open with
    /// read access and never trigger a false positive. Cloud-only files and symlinks/junctions are skipped without hydrating.
    /// </summary>
    public static bool HasFilesOpenForWriting(string root, IReadOnlyCollection<string> localOnly)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return false;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            FileSystemInfo[] entries;
            try { entries = PlaceholderCompatibility.ListHere(folder); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            foreach (var entry in entries)
            {
                FileAttributes attributes;
                try { attributes = entry.Attributes; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                if (entry is DirectoryInfo inner)
                {
                    if ((attributes & FileAttributes.ReparsePoint) != 0 && inner.LinkTarget is not null) continue;
                    if (localOnly.Contains(inner.Name, StringComparer.OrdinalIgnoreCase) && (attributes & FileAttributes.ReparsePoint) == 0) continue;
                    pending.Push(inner);
                    continue;
                }
                if (entry is not FileInfo file) continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0 && file.LinkTarget is not null) continue;
                if ((attributes & (FileAttributes.Offline | RecallOnDataAccessAttribute)) != 0) continue;
                if (IsHeldForWriting(file.FullName)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether the folder holds a file made or changed here that is not in the vault yet: a file that is no placeholder
    /// (made here, never sent) or a placeholder not in sync (changed here). Only names and attributes are read, never a
    /// file's data (nothing is downloaded); links (junctions, symbolic links) are not followed, a cloud folder not
    /// opened yet (nothing of it here) is not opened, and <paramref name="localOnly"/> folders (kept on this PC only
    /// on purpose) are left out. A folder that cannot be read counts as holding one (nothing is assumed safe) — but a
    /// cloud folder whose names are not on this PC (its provider not running: Wave 3, Fable N-3) holds nothing of this PC,
    /// and no longer made every locked vault "hold unsent files". A plain file kept since the lock counts as sent only
    /// when the lock noted its bytes (GPT W-07): its size and time alone also match an edit made within the same tick.
    /// </summary>
    public static bool HasUnsentFiles(string root, IReadOnlyCollection<string> localOnly, string vaultId = "")
    {
        if (!Directory.Exists(root)) return false;
        // (the files kept on this PC that were in the vault when it was locked: plain files now, but nothing to send)
        var kept = LockedExplorerFolder.KeptInSync(root, vaultId);
        return Walk(new DirectoryInfo(root));

        bool Walk(DirectoryInfo folder)
        {
            FileSystemInfo[] entries;
            // (a folder whose names are not all here, its provider not running: what is on this PC of it is listed still;
            // anything that cannot be listed at all: not known, so unsent)
            try { entries = PlaceholderCompatibility.ListHere(folder); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return true; }
            try
            {
                foreach (var entry in entries)
                {
                    if (entry is DirectoryInfo inner)
                    {
                        if ((inner.Attributes & FileAttributes.ReparsePoint) != 0 && inner.LinkTarget is not null) continue;
                        if (localOnly.Contains(inner.Name, StringComparer.OrdinalIgnoreCase) && (inner.Attributes & FileAttributes.ReparsePoint) == 0) continue;
                        // (looked into whatever its attributes say, R-1: a folder made here is marked as not opened too)
                        if (Walk(inner)) return true;
                        continue;
                    }
                    if (entry is FileInfo && TransientSyncFiles.IsIgnoredForCloudSync(entry.Name)) continue;
                    var attributes = entry.Attributes;
                    // After sync-root unregistration/disconnect, Windows can leave a 0-byte dehydrated cloud stub
                    // with Offline/RecallOnDataAccess (with or without ReparsePoint); it holds 0 local bytes.
                    if (entry is FileInfo zeroStub
                        && (attributes & (FileAttributes.Offline | RecallOnDataAccessAttribute)) != 0
                        && zeroStub.Length == 0
                        && zeroStub.LinkTarget is null)
                        continue;
                    if ((attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        if (entry is FileInfo plain && LockedExplorerFolder.WasKeptInSyncWithBytes(kept, root, plain)) continue;
                        if ((attributes & (RecallOnDataAccessAttribute | FileAttributes.Offline)) != 0
                            && IsInSyncOrZeroLocalDataPlaceholder(entry.FullName))
                            continue;
                        return true;
                    }
                    if (IsUnsentReparseFile(attributes, entry.LinkTarget, () => IsInSyncOrZeroLocalDataPlaceholder(entry.FullName))) return true;
                }
                return false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return true; }
        }
    }

    /// <summary>
    /// Whether a reparse-point file entry holds unsent local changes: symbolic links (<paramref name="linkTarget"/> is not null)
    /// are never unsent local files; Cloud Files placeholders (including partially hydrated placeholders that still carry
    /// <c>RECALL_ON_DATA_ACCESS</c> or <c>OFFLINE</c>) are unsent whenever Windows does not mark them IN_SYNC.
    /// </summary>
    internal static bool IsUnsentReparseFile(FileAttributes attributes, string? linkTarget, Func<bool> isInSyncPlaceholder)
    {
        if (linkTarget is not null) return false;
        _ = attributes;
        return !isInSyncPlaceholder();
    }

    /// <summary>
    /// The files of the folder that are the vault's, each as it is now: the placeholders in sync (their data is in the
    /// vault, whether it is also here or not) and the files kept on this PC that were in the vault at the last lock,
    /// unchanged since. This is the list a removal of the folder works from
    /// (<see cref="CryptDrive.Upload.LocalCleanup.Remove"/>): what is not on it (made or changed here, a link, in a
    /// folder left out on purpose, unreadable) is never removed. Only names and attributes are read; links are not
    /// followed, and a cloud folder Windows has not opened yet is not opened. <paramref name="isVaults"/> is for the
    /// tests (placeholders cannot be made without a registered sync root): whether a file is the vault's.
    /// <para>
    /// Wave 3: each folder is listed on its own (one that cannot be listed is passed over: nothing of it is on the list,
    /// so nothing of it is removed, Fable N-3); a placeholder's receipt is made on the very handle that shows it in sync
    /// (<see cref="CryptDrive.Upload.LocalCleanup.Verified.InSyncPlaceholder(string, byte[], string)"/>, GPT W-08: a save
    /// between a look by name and the read made a receipt of bytes never sent); a plain file kept since the lock only
    /// with the bytes the lock noted (a line without them is no receipt, GPT W-07).
    /// </para>
    /// </summary>
    internal static IReadOnlyList<CryptDrive.Upload.LocalCleanup.Verified> InSyncFiles(string root, IReadOnlyCollection<string> localOnly, Func<FileInfo, bool>? isVaults = null, string vaultId = "", CancellationToken stop = default)
    {
        var inSync = new List<CryptDrive.Upload.LocalCleanup.Verified>();
        if (stop.IsCancellationRequested || !Directory.Exists(root)) return inSync;
        var kept = LockedExplorerFolder.KeptInSync(root, vaultId);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            if (stop.IsCancellationRequested) break;
            var folder = pending.Pop();
            try
            {
                foreach (var entry in PlaceholderCompatibility.ListHere(folder))
                {
                    if (stop.IsCancellationRequested) break;
                    if (entry.LinkTarget is not null) continue;
                    if (entry is DirectoryInfo inner)
                    {
                        if (localOnly.Contains(inner.Name, StringComparer.OrdinalIgnoreCase) && (inner.Attributes & FileAttributes.ReparsePoint) == 0) continue;
                        pending.Push(inner);
                        continue;
                    }
                    if (entry is not FileInfo file) continue;
                    var plain = (file.Attributes & FileAttributes.ReparsePoint) == 0;
                    if (isVaults is not null)
                    {
                        // (the tests' stand-in: placeholders cannot be made without a registered sync root)
                        if (isVaults(file) && KeptSha256(kept, root, file) is var (known, expected) && (!known || expected is not null) &&
                            CryptDrive.Upload.LocalCleanup.Verified.InSync(file.FullName, expected, stop) is { } tested) inSync.Add(tested);
                        continue;
                    }
                    // (a file kept since the lock is the vault's only while it holds the bytes the lock's note recorded: its size
                    // and time alone also match an edit made within the same tick, Neon H-04; a line without them is no proof, W-07)
                    if (plain)
                    {
                        if (LockedExplorerFolder.WasKeptInSyncWithBytes(kept, root, file) && KeptSha256(kept, root, file) is (true, { } noted) &&
                            CryptDrive.Upload.LocalCleanup.Verified.InSync(file.FullName, noted, stop) is { } keptFile) inSync.Add(keptFile);
                    }
                    // (in sync on the very handle its bytes are read through, W-08)
                    else if (CryptDrive.Upload.LocalCleanup.Verified.InSyncPlaceholder(file.FullName, stop: stop) is { } verified) inSync.Add(verified);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return inSync;
    }

    /// <summary>
    /// The SHA-256 the lock's note recorded for a plain file kept since the lock (<see cref="LockedExplorerFolder.KeptFile.Sha256"/>):
    /// (false, null) when none is recorded (a placeholder, an earlier version's note); (true, the bytes) when one is;
    /// (true, null) when the one recorded cannot be read (the file is then not taken for the vault's).
    /// </summary>
    private static (bool Known, byte[]? Sha256) KeptSha256(IReadOnlyDictionary<string, LockedExplorerFolder.KeptFile> kept, string root, FileInfo file)
    {
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return (false, null);
        var relative = Path.GetRelativePath(Path.GetFullPath(root), file.FullName).Replace(Path.DirectorySeparatorChar, '/');
        if (!kept.TryGetValue(relative, out var note) || note.Sha256 is not { } sha) return (false, null);
        try { return (true, Convert.FromHexString(sha)); }
        catch (FormatException) { return (true, null); }
    }

    /// <summary>
    /// Folder names whose contents stay on this PC and are not sent to the vault (such as ".venv"): rebuildable, and
    /// often many thousands of files. A folder of that name that is already in the vault is synced as usual.
    /// </summary>
    public IReadOnlyCollection<string> LocalOnlyFolders { get; init; } = [];

    /// <summary>
    /// Where the vault's changes are read from: a subscription to the change feed shared with the vault's mirrors (the
    /// feed is consumed as it is read, so two readers would take changes from each other). Without it, the vault's own.
    /// </summary>
    public Func<CancellationToken, Task<IReadOnlyCollection<string>?>>? ChangedDirectories { get; init; }

    /// <summary>Whether a local file (never a directory) matches OS metadata or transient temporary patterns excluded from cloud sync.</summary>
    private static bool IsIgnoredLocalFile(string fullPath) =>
        !Directory.Exists(fullPath) && TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(fullPath));

    /// <summary>Whether a path made here lies in one of <see cref="LocalOnlyFolders"/> that is not in the vault.</summary>
    private bool IsLocalOnly(string fullPath)
    {
        if (LocalOnlyFolders.Count == 0 || fullPath.Length <= _root.Length) return false;
        var folder = _root;
        foreach (var part in Path.GetRelativePath(_root, fullPath).Split(Path.DirectorySeparatorChar))
        {
            folder = Path.Combine(folder, part);
            if (!LocalOnlyFolders.Contains(part, StringComparer.OrdinalIgnoreCase)) continue;
            // A placeholder: the folder came from (or was sent to) the vault.
            try { return (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    /// <summary>Result of <see cref="TryMarkInSync"/> / <see cref="VerifyAndRunOnHandle"/> (1-Pass 1-Hash, Contract C-1 &amp; D).</summary>
    internal enum MarkOutcome { Marked, Changed, NotNow }

    /// <summary>Lightweight O(1) ticket captured in <c>NotifyRename</c> (0 bytes hashed inside CFAPI's 60s callback).</summary>
    internal sealed record RenameTicket(FileIdentity FileId, LocalFileStamp Stamp, bool IsCloudOnly, string? KnownSha256);

    /// <summary>
    /// Opens ONE <c>FileShare.Read</c> handle to <paramref name="fullPath"/>, verifies it is unchanged since
    /// <paramref name="beforeStamp"/> (O(1) NTFS USN fast path: 0 bytes read) or matches <paramref name="expectedSha256"/>
    /// (1-pass SHA-256 fallback on the same handle), and invokes <paramref name="onVerified"/> while still holding the handle.
    /// Returns <see cref="MarkOutcome.NotNow"/> when another program holds the file open for writing (C-1 contract).
    /// </summary>
    internal static MarkOutcome VerifyAndRunOnHandle(
        string fullPath,
        long expectedLength,
        byte[] expectedSha256,
        LocalFileStamp? beforeStamp,
        bool requireWriteAccess,
        out FileIdentity? fileId,
        out bool contentDiffers,
        Action<Microsoft.Win32.SafeHandles.SafeFileHandle, uint, uint, LocalFileStamp, bool>? onVerified = null)
    {
        fileId = null;
        contentDiffers = false;
        var access = requireWriteAccess
            ? FileHandles.GenericRead | FileWriteData | FileHandles.WriteAttributes
            : FileHandles.GenericRead;
        Microsoft.Win32.SafeHandles.SafeFileHandle? handle = null;
        var clearedReadOnly = false;
        FileIdentity? readOnlyId = null;
        try
        {
            try { handle = FileHandles.Open(fullPath, access, FileShare.Read); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return MarkOutcome.Changed; }
            catch (IOException error) when (IsHeldElsewhere(error)) { return MarkOutcome.NotNow; }
            catch (UnauthorizedAccessException)
            {
                if (!requireWriteAccess) return MarkOutcome.NotNow;
                // Handle ReadOnly files cleanly on-handle without blind path toggling.
                Microsoft.Win32.SafeHandles.SafeFileHandle roHandle;
                try { roHandle = FileHandles.Open(fullPath, FileHandles.GenericRead | FileHandles.WriteAttributes, FileShare.Read); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return MarkOutcome.Changed; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return MarkOutcome.NotNow; }
                using (roHandle)
                {
                    var (roAttr, _) = FileHandles.AttributeTag(roHandle);
                    if ((roAttr & FileHandles.AttributeReadOnly) == 0) return MarkOutcome.NotNow;
                    readOnlyId = FileHandles.TryIdentity(roHandle);
                    clearedReadOnly = FileHandles.ClearReadOnly(roHandle);
                }
                if (!clearedReadOnly) return MarkOutcome.NotNow;
                try { handle = FileHandles.Open(fullPath, access, FileShare.Read); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return MarkOutcome.Changed; }
                catch (IOException error) when (IsHeldElsewhere(error)) { return MarkOutcome.NotNow; }
                catch (UnauthorizedAccessException) { return MarkOutcome.NotNow; }
            }

            if (clearedReadOnly && readOnlyId is not null && FileHandles.TryIdentity(handle) != readOnlyId)
            {
                clearedReadOnly = false; // Do not restore ReadOnly onto a different file.
                return MarkOutcome.Changed;
            }
            var (attributes, tag) = FileHandles.AttributeTag(handle);
            if ((attributes & FileHandles.AttributeDirectory) != 0 || FileHandles.IsForeignReparse(tag)) return MarkOutcome.Changed;
            if ((attributes & ((uint)RecallOnDataAccessAttribute | (uint)FileAttributes.Offline)) != 0) return MarkOutcome.Changed;

            var afterStamp = FileHandles.CaptureStamp(handle);
            fileId = afterStamp.FileId;
            if (afterStamp.Length != expectedLength)
            {
                contentDiffers = true;
                return MarkOutcome.Changed;
            }
            if (beforeStamp is { FileId: { } expectedId } && afterStamp.FileId != expectedId) return MarkOutcome.Changed;

            var unchanged = !clearedReadOnly && beforeStamp is { } before && afterStamp.MatchesUnchanged(before);
            if (!unchanged)
            {
                var actual = FileHandles.Sha256(handle, afterStamp.Length);
                if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actual, expectedSha256))
                {
                    contentDiffers = true;
                    return MarkOutcome.Changed;
                }
            }
            onVerified?.Invoke(handle, attributes, tag, afterStamp, clearedReadOnly);
            return MarkOutcome.Marked;
        }
        catch (IOException error) when (IsHeldElsewhere(error)) { return MarkOutcome.NotNow; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return MarkOutcome.Changed; }
        finally
        {
            if (clearedReadOnly)
            {
                if (handle is { IsInvalid: false, IsClosed: false })
                {
                    try { FileHandles.RestoreReadOnly(handle); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                else if (readOnlyId is not null)
                {
                    try
                    {
                        using var restore = FileHandles.Open(fullPath, FileHandles.ReadAttributes | FileHandles.WriteAttributes, FileShare.ReadWrite | FileShare.Delete);
                        if (FileHandles.TryIdentity(restore) == readOnlyId) FileHandles.RestoreReadOnly(restore);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
            handle?.Dispose();
        }
    }

    /// <summary>
    /// Core 1-Pass 1-Hash helper: opens ONE <c>FileShare.Read</c> handle, verifies unchanged content (0-byte NTFS USN fast
    /// path or 1-pass SHA-256 fallback), runs optional <paramref name="beforeMark"/>, and converts/marks IN_SYNC on that
    /// exact handle.
    /// </summary>
    internal static MarkOutcome TryMarkInSync(
        string fullPath,
        string relativePath,
        long expectedLength,
        byte[] expectedSha256,
        LocalFileStamp? beforeStamp,
        bool convertToPlaceholder,
        out FileIdentity? fileId,
        Action<FileIdentity?>? beforeMark = null) =>
        TryMarkInSync(fullPath, relativePath, expectedLength, expectedSha256, beforeStamp, convertToPlaceholder, out fileId, out _, beforeMark);

    internal static MarkOutcome TryMarkInSync(
        string fullPath,
        string relativePath,
        long expectedLength,
        byte[] expectedSha256,
        LocalFileStamp? beforeStamp,
        bool convertToPlaceholder,
        out FileIdentity? fileId,
        out bool contentDiffers,
        Action<FileIdentity?>? beforeMark = null)
    {
        return VerifyAndRunOnHandle(fullPath, expectedLength, expectedSha256, beforeStamp, requireWriteAccess: true, out fileId, out contentDiffers,
            (handle, _, tag, stamp, clearedReadOnly) =>
            {
                beforeMark?.Invoke(stamp.FileId);
                var added = false;
                try
                {
                    handle.DangerousAddRef(ref added);
                    var hfile = new HFILE(handle.DangerousGetHandle());
                    if (!FileHandles.IsCloudTag(tag))
                    {
                        using var identity = new SafeCoTaskMemString(relativePath);
                        var converted = CfConvertToPlaceholder(hfile, identity, identity.Size, CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC, out long _);
                        if (converted.Failed) throw new IOException($"Placeholder conversion failed: {converted}", converted.Code);
                        if (clearedReadOnly)
                        {
                            FileHandles.RestoreReadOnly(handle);
                            var usn = 0L;
                            CfSetInSyncState(hfile, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, ref usn);
                        }
                    }
                    else
                    {
                        if (clearedReadOnly) FileHandles.RestoreReadOnly(handle);
                        var usn = 0L;
                        var marked = CfSetInSyncState(hfile, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, ref usn);
                        if (marked.Failed) throw new IOException($"Could not mark placeholder in sync: {marked}", marked.Code);
                    }
                }
                finally
                {
                    if (added) handle.DangerousRelease();
                }
            });
    }

    /// <summary>Converts a plain file to an out-of-sync placeholder (used by live CFAPI tests to simulate pre-existing out-of-sync files).</summary>
    internal static void ConvertToPlaceholderOutOfSync(string fullPath, string identityPath)
    {
        using var handle = CreateFile(fullPath, Kernel32.FileAccess.GENERIC_READ | Kernel32.FileAccess.GENERIC_WRITE,
            FileShare.Read | FileShare.Write | FileShare.Delete, null, FileMode.Open, FileFlagsAndAttributes.FILE_ATTRIBUTE_NORMAL);
        if (handle.IsInvalid) throw FileHandles.Failure(Marshal.GetLastWin32Error());
        using var identity = new SafeCoTaskMemString(identityPath);
        var converted = CfConvertToPlaceholder(handle, identity, identity.Size, CF_CONVERT_FLAGS.CF_CONVERT_FLAG_NONE, out _);
        if (converted.Failed) throw new IOException($"Placeholder conversion failed: {converted}");
    }

    /// <summary>Captures an O(1) <see cref="RenameTicket"/> during <c>NotifyRename</c> with 0 bytes hashed.</summary>
    internal static RenameTicket? CaptureRenameTicket(string fullPath, bool requireInSync, SyncBaseline? baseline = null)
    {
        try
        {
            // Share Delete (renamer holds DELETE access), never share Write.
            using var handle = FileHandles.Open(fullPath, FileHandles.GenericRead, FileShare.Read | FileShare.Delete);
            var (attributes, tag) = FileHandles.AttributeTag(handle);
            if ((attributes & FileHandles.AttributeDirectory) != 0 || FileHandles.IsForeignReparse(tag)) return null;
            if (requireInSync && !(FileHandles.IsCloudTag(tag) && FileHandles.IsInSyncState(attributes, tag))) return null;
            var stamp = FileHandles.CaptureStamp(handle);
            if (stamp.FileId is not { } id) return null;
            var isCloudOnly = (attributes & ((uint)RecallOnDataAccessAttribute | (uint)FileAttributes.Offline)) != 0;
            var knownSha = baseline?.KnownSha256For(id.ToString(), stamp.Length)
                ?? (baseline is { PlainSha256: { } sha, LocalFileId: null } && baseline.Length == stamp.Length ? sha : null);
            return new RenameTicket(id, stamp, isCloudOnly, knownSha);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>
    /// Verifies a renamed file on ONE <c>FileShare.Read</c> handle against its <see cref="RenameTicket"/> (0 bytes for
    /// cloud-only placeholders or matching USN stamp; 1-pass local SHA-256 verification against the baseline hash for
    /// hydrated files whose rename advanced NTFS USN/ChangeTime) and restores IN_SYNC on that same handle without
    /// re-uploading unchanged content.
    /// </summary>
    internal static bool TryMarkRenamedInSync(string fullPath, RenameTicket ticket, bool applyCfApi = true)
    {
        try
        {
            var access = applyCfApi ? FileHandles.GenericRead | FileHandles.WriteAttributes : FileHandles.GenericRead;
            using var handle = FileHandles.Open(fullPath, access, FileShare.Read);
            var (attributes, tag) = FileHandles.AttributeTag(handle);
            if ((attributes & FileHandles.AttributeDirectory) != 0 || FileHandles.IsForeignReparse(tag)) return false;
            if (applyCfApi && !FileHandles.IsCloudTag(tag)) return false;
            var after = FileHandles.CaptureStamp(handle);
            if (after.FileId != ticket.FileId
                || after.Length != ticket.Stamp.Length
                || after.LastWriteTicks != ticket.Stamp.LastWriteTicks)
                return false;
            if (applyCfApi && (!FileHandles.TryGetPlaceholderDataSizes(handle, out _, out var modified) || modified != 0))
                return false;
            var isCloudOnly = (attributes & ((uint)RecallOnDataAccessAttribute | (uint)FileAttributes.Offline)) != 0;
            if (ticket.IsCloudOnly)
            {
                if (!isCloudOnly) return false;
            }
            else
            {
                if (isCloudOnly) return false;
                if (!after.MatchesUnchanged(ticket.Stamp))
                {
                    if (ticket.KnownSha256 is not { } expectedSha) return false;
                    byte[] expectedBytes;
                    try { expectedBytes = Convert.FromHexString(expectedSha); }
                    catch (FormatException) { return false; }
                    if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(FileHandles.Sha256(handle, after.Length), expectedBytes))
                        return false;
                }
            }
            if (applyCfApi)
            {
                var added = false;
                try
                {
                    handle.DangerousAddRef(ref added);
                    var usn = 0L;
                    CfSetInSyncState(new HFILE(handle.DangerousGetHandle()), CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, ref usn).ThrowIfFailed();
                }
                finally { if (added) handle.DangerousRelease(); }
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException or System.Security.SecurityException) { return false; }
    }

    private ConcurrentDictionary<string, LockedExplorerFolder.KeptFile>? KeptAtLock
    {
        get
        {
            if (_keptAtLock is { } read) return read;
            if (DateTime.UtcNow - _keptAtLockTriedUtc < TimeSpan.FromSeconds(30)) return null;
            _keptAtLockTriedUtc = DateTime.UtcNow;
            if (LockedExplorerFolder.TryReadKept(_root, VaultId, out var kept))
                return _keptAtLock = new ConcurrentDictionary<string, LockedExplorerFolder.KeptFile>(kept, StringComparer.OrdinalIgnoreCase);
            return null;
        }
    }
    private ConcurrentDictionary<string, LockedExplorerFolder.KeptFile>? _keptAtLock;
    private DateTime _keptAtLockTriedUtc = DateTime.MinValue;

    /// <summary>
    /// Path 4 (1-Pass 1-Hash): before uploading a local change, detects concurrent remote edits. When keeping both
    /// versions, captures <see cref="LocalFileStamp"/> on the conflict-copy stream so <see cref="HoldsEvidence"/>
    /// verifies unchanged content in O(1) without re-hashing the file.
    /// </summary>
    private async Task<bool> KeepBothIfChangedElsewhereAsync(string fullPath, string relativePath, VaultEntry? current)
    {
        if (current is null)
        {
            SyncState.RemoveCopy(relativePath);
            return false;
        }
        _marks.Take(fullPath, PathMark.ChangedElsewhere);
        if (await CopyAlreadyKeptAsync(fullPath, relativePath) is var (sentBefore, keptBefore))
        {
            if (!GiveWayToTheVault(fullPath, relativePath, current, sentBefore, keptBefore)) _marks.Set(fullPath, PathMark.Retry);
            return true;
        }
        if (!SyncState.TryGetKnownBaseline(relativePath, out var ancestor))
        {
            Console.Error.WriteLine($"Waiting to settle a local change (sync state is unread; keeping local file untouched): {AppLog.Redacted(relativePath)}");
            _marks.Set(fullPath, PathMark.Retry);
            return true;
        }
        bool changedElsewhere;
        if (ancestor is not null)
        {
            var same = current.ObjectId == ancestor.RemoteId && current.Revision == ancestor.RemoteRevision;
            if (SettleOnAncestor(fullPath, relativePath, current, ancestor, same)) return true;
            changedElsewhere = !same;
        }
        else
        {
            switch (await SettleWithoutAncestorAsync(fullPath, relativePath, current))
            {
                case Unbound.Same:
                case Unbound.Waiting:
                    return true;
            }
            changedElsewhere = true;
        }
        if (!changedElsewhere) return false;
        var folder = relativePath.Contains('/') ? relativePath[..relativePath.LastIndexOf('/')] : "";
        var directory = Path.GetDirectoryName(fullPath)!;
        var taken = (await _vault.ListChildrenAsync(folder, _shutdown.Token)).Select(entry => Path.GetFileName(entry.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = ConflictNames.Free(Path.GetFileName(fullPath), Loc.F(" (このPCで変更 {0:yyyy-MM-dd HHmm})", DateTime.Now),
            candidate => taken.Contains(candidate) || File.Exists(Path.Combine(directory, candidate)) || Directory.Exists(Path.Combine(directory, candidate)));
        var copy = folder.Length == 0 ? name : folder + "/" + name;
        byte[] copied;
        long copiedLength;
        LocalFileStamp beforeStamp;
        VaultEntry? landed;
        await using (var fs = OpenToSend(fullPath))
        {
            beforeStamp = FileHandles.CaptureStamp(fs.SafeFileHandle);
            await using var input = new CryptDrive.Upload.HashingReadStream(fs);
            NameAsSending(relativePath);
            landed = await _vault.PutVersionEntryAsync(copy, input, null, modifiedUtc: null, _shutdown.Token);
            (copied, copiedLength) = (input.Sha256, input.Count);
        }
        var copiedHex = Convert.ToHexString(copied);
        var kept = new KeptCopy(copy, copiedHex, copiedLength, landed?.ObjectId, landed?.Revision);
        SyncState.SetCopy(relativePath, kept, flushNow: true);
        Activity?.AddItems(VaultId, CryptDrive.Upload.ActivityKind.Uploaded, CryptDrive.Upload.ActivityLog.ParentOf(copy), [(copy, false)]);
        Console.Error.WriteLine($"Changed here and elsewhere, this PC's version kept as {AppLog.Redacted(copy)}: {AppLog.Redacted(relativePath)}");
        // Pass beforeStamp directly into GiveWayToTheVault -> HoldsEvidence (O(1) USN fast path; 0 extra hash passes!).
        var evidence = new LocalEvidence(LocalKind.Content, copiedHex, beforeStamp.FileId?.ToString(), beforeStamp);
        if (!GiveWayToTheVault(fullPath, relativePath, current, evidence, kept)) _marks.Set(fullPath, PathMark.Retry);
        return true;
    }

    private enum Unbound { Same, Waiting, Other }

    /// <summary>Path 3 (1-Pass 1-Hash): compares an unbound local file against remote SHA-256 and marks IN_SYNC on ONE handle.</summary>
    private async Task<Unbound> SettleWithoutAncestorAsync(string fullPath, string relativePath, VaultEntry current)
    {
        if (LengthOf(fullPath) is not { } length) return Retry();
        if (length != current.PlaintextSize) return Unbound.Other;
        string? there;
        if (current.PlaintextSize > MaxCompareBytes)
        {
            if (KnownVaultHash(fullPath, current) is not { } checkedThere)
            {
                QueueKeptCheck(fullPath, relativePath, current, null);
                return Unbound.Waiting;
            }
            there = checkedThere;
        }
        else there = KnownVaultHash(fullPath, current) ?? await RemotePlainSha256Async(relativePath, current);
        if (there is null) return Retry();
        try
        {
            var outcome = TryMarkInSync(fullPath, relativePath, length, Convert.FromHexString(there), beforeStamp: null, convertToPlaceholder: false,
                out _, out var contentDiffers,
                beforeMark: id =>
                {
                    _vaultHashes.TryRemove(fullPath, out _);
                    SyncState.SetBaseline(relativePath, BaselineOf(current, there, length, id?.ToString()), flushNow: true);
                });
            if (outcome == MarkOutcome.NotNow) return Retry();
            if (outcome == MarkOutcome.Changed)
            {
                if (contentDiffers)
                {
                    _vaultHashes.TryRemove(fullPath, out _);
                    return Unbound.Other;
                }
                return Retry();
            }
            ForgetEarlierLook(fullPath, relativePath);
            Activity?.RemoveFailures(VaultId, relativePath);
            Console.WriteLine($"The same bytes as the vault's version (no ancestor): marked in sync, its data kept here, nothing sent: {AppLog.Redacted(relativePath)}");
            return Unbound.Same;
        }
        catch (Exception error) when (error is IOException or Win32Exception or COMException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"The same bytes as the vault's version, but could not be marked in sync now (nothing sent; tried again): {AppLog.Redacted(relativePath)}: {AppLog.Describe(error)}");
            return Retry();
        }

        Unbound Retry()
        {
            _marks.Set(fullPath, PathMark.Retry);
            return Unbound.Waiting;
        }
    }

    /// <summary>Path 2 (1-Pass 1-Hash): settles a file against its common ancestor on ONE handle when vault is unchanged.</summary>
    private bool SettleOnAncestor(string fullPath, string relativePath, VaultEntry current, SyncBaseline ancestor, bool same)
    {
        var keptAtLock = KeptAtLock;
        var (shared, length) = ancestor.PlainSha256 is { } sha ? (sha, ancestor.Length)
            : keptAtLock is not null && keptAtLock.TryGetValue(relativePath, out var note) && note.Sha256 is { } noted && !TryGetPlaceholderInfo(fullPath, out _)
              && LockedExplorerFolder.WasKeptInSync(keptAtLock, _root, new FileInfo(fullPath)) ? (noted, note.Length)
            : ((string?)null, 0L);
        if (shared is null || LengthOf(fullPath) != length) return false;
        if (same)
        {
            try
            {
                var outcome = TryMarkInSync(fullPath, relativePath, length, Convert.FromHexString(shared), beforeStamp: null, convertToPlaceholder: false, out var localFileId);
                if (outcome == MarkOutcome.NotNow)
                {
                    if (!string.Equals(SharedReadSha256(fullPath), shared, StringComparison.OrdinalIgnoreCase)) return false;
                    _marks.Set(fullPath, PathMark.Retry);
                    return true;
                }
                if (outcome == MarkOutcome.Changed) return false;
                SyncState.SetBaseline(relativePath, ancestor with { LocalFileId = localFileId?.ToString() });
                ForgetEarlierLook(fullPath, relativePath);
                Activity?.RemoveFailures(VaultId, relativePath);
                Console.WriteLine($"In the vault already (these bytes were sent before; marked in sync, nothing sent again): {AppLog.Redacted(relativePath)}");
                return true;
            }
            catch (Exception error) when (error is IOException or Win32Exception or COMException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"In the vault already, but could not be marked in sync: {AppLog.Redacted(relativePath)}: {AppLog.Describe(error)}");
                _marks.Set(fullPath, PathMark.Retry);
                return true;
            }
        }
        var here = Placeholders.Evidence(fullPath);
        if (here.Kind == LocalKind.Unknown)
        {
            if (!string.Equals(SharedReadSha256(fullPath), shared, StringComparison.OrdinalIgnoreCase)) return false;
            _marks.Set(fullPath, PathMark.Retry);
            return true;
        }
        if (here.Kind != LocalKind.Content || !string.Equals(here.Sha256, shared, StringComparison.OrdinalIgnoreCase)) return false;
        if (Placeholders.TakeVault(fullPath, current, here))
        {
            TookTheVaults(fullPath, relativePath, current);
            Console.Error.WriteLine($"Unchanged here, changed in the vault: the vault's version taken, nothing sent: {AppLog.Redacted(relativePath)}");
            return true;
        }
        _marks.Set(fullPath, PathMark.ChangedElsewhere | PathMark.Retry);
        Console.Error.WriteLine($"Unchanged here, changed in the vault: the vault's version could not be taken yet (nothing sent; tried again): {AppLog.Redacted(relativePath)}");
        return true;
    }

    private static long? LengthOf(string fullPath)
    {
        try { return new FileInfo(fullPath).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? SharedReadSha256(string fullPath)
    {
        try
        {
            using var file = new FileStream(fullPath, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task<(LocalEvidence Now, KeptCopy Copy)?> CopyAlreadyKeptAsync(string fullPath, string relativePath)
    {
        if (!SyncState.TryGetCopy(relativePath, out var earlier)) return null;
        var now = LocalEvidenceOf(fullPath);
        if (now.Kind == LocalKind.Unknown) throw new IOException("The file is held by another program.", unchecked((int)0x80070020));
        if (now is not { Kind: LocalKind.Content, Sha256: { } bytes } || !string.Equals(bytes, earlier.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            SyncState.RemoveCopy(relativePath, flushNow: true);
            return null;
        }
        var copy = await _vault.CurrentFileAsync(earlier.Path, _shutdown.Token);
        if (copy is { IsDirectory: false } && await StillTheCopyAsync(earlier, copy) is { } holding)
        {
            if (holding != earlier) SyncState.SetCopy(relativePath, holding, flushNow: true);
            return (now, holding);
        }
        SyncState.RemoveCopy(relativePath, flushNow: true);
        return null;
    }

    private async Task<KeptCopy?> StillTheCopyAsync(KeptCopy earlier, VaultEntry copy)
    {
        if (copy.PlaintextSize != earlier.Length) return null;
        if (earlier.RemoteId is not null && earlier.RemoteRevision is not null && copy.ObjectId == earlier.RemoteId && copy.Revision == earlier.RemoteRevision) return earlier;
        var there = await RemotePlainSha256Async(earlier.Path, copy, anySize: true) ?? throw new IOException("The vault's copy could not be read to check it now.");
        return string.Equals(there, earlier.Sha256, StringComparison.OrdinalIgnoreCase) ? earlier with { RemoteId = copy.ObjectId, RemoteRevision = copy.Revision } : null;
    }

    private bool GiveWayToTheVault(string fullPath, string relativePath, VaultEntry current, LocalEvidence sent, KeptCopy copy)
    {
        if (!Placeholders.TakeVault(fullPath, current, sent))
        {
            _marks.Set(fullPath, PathMark.ChangedElsewhere);
            Console.Error.WriteLine($"This PC's version is in the vault as a copy; the file could not take the vault's version yet (tried again): {AppLog.Redacted(relativePath)}");
            return false;
        }
        TookTheVaults(fullPath, relativePath, current);
        var directory = Path.GetDirectoryName(fullPath)!;
        if (!File.Exists(Path.Combine(directory, Path.GetFileName(copy.Path))) && _vault.Index.Entries.TryGetValue(copy.Path, out var made))
        {
            try
            {
                Placeholders.Create(directory, made);
                RecordMadePlaceholders([made]);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException)
            {
                Console.Error.WriteLine($"The copy {AppLog.Redacted(copy.Path)} is shown with the next look at its folder: {AppLog.Describe(error)}");
            }
        }
        Console.Error.WriteLine($"Changed here and elsewhere, both kept: {AppLog.Redacted(relativePath)}");
        return true;
    }

    private void TookTheVaults(string fullPath, string relativePath, VaultEntry current)
    {
        SyncState.RemoveCopy(relativePath);
        _marks.Take(fullPath, PathMark.ChangedElsewhere);
        ForgetEarlierLook(fullPath, relativePath);
        _vault.Index.Entries[relativePath] = current;
        SyncState.SetBaseline(relativePath, BaselineOf(current, null, current.PlaintextSize, Placeholders.FileId(fullPath)), flushNow: true);
        Activity?.RemoveFailures(VaultId, relativePath);
        HydrateIfPinned(fullPath);
    }

    internal static bool IsInSyncPlaceholder(string fullPath)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.ReadAttributes, FileShare.Read | FileShare.Write | FileShare.Delete, directory: Directory.Exists(fullPath));
            var (attr, tag) = FileHandles.AttributeTag(handle);
            return FileHandles.IsCloudTag(tag) && FileHandles.IsInSyncState(attr, tag);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool IsInSyncOrZeroLocalDataPlaceholder(string fullPath)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.ReadAttributes, FileShare.Read | FileShare.Write | FileShare.Delete);
            var (attr, tag) = FileHandles.AttributeTag(handle);
            return FileHandles.IsInSyncOrZeroLocalData(handle, attr, tag);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryReconcileDehydratedPlaceholderInSync(string fullPath)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.GenericRead | FileHandles.WriteAttributes, FileShare.Read | FileShare.Delete);
            var (attr, tag) = FileHandles.AttributeTag(handle);
            const uint cloudOnlyMask = (uint)RecallOnDataAccessAttribute | (uint)FileAttributes.Offline;
            if (!FileHandles.IsCloudTag(tag) || (attr & cloudOnlyMask) == 0)
                return false;
            if (FileHandles.IsInSyncState(attr, tag))
                return true;
            var beforeStamp = FileHandles.CaptureStamp(handle);
            if (beforeStamp.Usn is not (> 0 and var usn))
                return false;
            if (!FileHandles.TryGetPlaceholderDataSizes(handle, out var onDisk, out var modified)
                || onDisk != 0 || modified != 0)
                return false;
            var added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                var hfile = new HFILE(handle.DangerousGetHandle());
                var hr = CfSetInSyncState(hfile, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, ref usn);
                if (hr.Succeeded)
                    return true;
                // Windows 11 cldflt.sys can flush a pending USN record during CfSetInSyncState and return
                // ERROR_CLOUD_FILE_NOT_IN_SYNC (0x80070179) against the pre-flush FSCTL_READ_FILE_USN_DATA value.
                // Because this handle excludes FileShare.Write, verify FileId/Length/ChangeTicks/LastWriteTicks and
                // 0/0 placeholder sizes are unchanged on the same handle, retry once with the flushed USN, and only
                // fall back to 0 USN if cldflt.sys still returns 0x80070179 on the unchanged exclusive handle.
                const uint ErrorCloudFileNotInSync = 0x80070179;
                if ((uint)hr == ErrorCloudFileNotInSync)
                {
                    var afterStamp = FileHandles.CaptureStamp(handle);
                    var unchanged = afterStamp.FileId is not null
                        && afterStamp.FileId == beforeStamp.FileId
                        && afterStamp.Length == beforeStamp.Length
                        && afterStamp.ChangeTicks == beforeStamp.ChangeTicks
                        && afterStamp.LastWriteTicks == beforeStamp.LastWriteTicks
                        && FileHandles.TryGetPlaceholderDataSizes(handle, out onDisk, out modified)
                        && onDisk == 0 && modified == 0;
                    if (!unchanged)
                        return false;
                    if (afterStamp.Usn is > 0 and var flushedUsn && flushedUsn != beforeStamp.Usn)
                    {
                        var retryHr = CfSetInSyncState(hfile, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, ref flushedUsn);
                        if (retryHr.Succeeded)
                            return true;
                        if ((uint)retryHr != ErrorCloudFileNotInSync)
                            return false;
                    }
                    var zeroUsn = 0L;
                    return CfSetInSyncState(hfile, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, ref zeroUsn).Succeeded;
                }
                return false;
            }
            finally
            {
                if (added) handle.DangerousRelease();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasModifiedPlaceholderData(string fullPath)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.ReadAttributes, FileShare.Read | FileShare.Write | FileShare.Delete);
            var (attr, tag) = FileHandles.AttributeTag(handle);
            if (!FileHandles.IsCloudTag(tag)) return false;
            return !FileHandles.TryGetPlaceholderDataSizes(handle, out _, out var modified) || modified > 0;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool TryGetPlaceholderInfo(string fullPath, out CF_PLACEHOLDER_STANDARD_INFO placeholder)
    {
        placeholder = default;
        if (!File.Exists(fullPath)) return false;
        using var handle = CreateFile(fullPath, Kernel32.FileAccess.FILE_READ_ATTRIBUTES, FileShare.Read | FileShare.Write | FileShare.Delete, null, FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_BACKUP_SEMANTICS);
        if (handle.IsInvalid) return false;
        try
        {
            placeholder = CfGetPlaceholderInfo<CF_PLACEHOLDER_STANDARD_INFO>(handle);
            return true;
        }
        catch { return false; }
    }

    public static void DehydrateFile(string fullPath, string? relativeIdentity = null)
    {
        fullPath = Path.GetFullPath(fullPath);
        CfOpenFileWithOplock(fullPath, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE | CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS, out var handle).ThrowIfFailed();
        using (handle)
        {
            var result = CfDehydratePlaceholder(handle, 0, -1, CF_DEHYDRATE_FLAGS.CF_DEHYDRATE_FLAG_NONE, IntPtr.Zero);
            // Saved on this PC by earlier versions without an identity: Windows refuses to free it until it has one.
            if (result == DehydrationDisallowed)
            {
                var file = new FileInfo(fullPath);
                var preserved = (FileFlagsAndAttributes)(file.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed));
                if (preserved == 0) preserved = FileFlagsAndAttributes.FILE_ATTRIBUTE_NORMAL;
                using var identity = new SafeCoTaskMemString(relativeIdentity ?? Path.GetFileName(fullPath));
                var metadata = new CF_FS_METADATA
                {
                    FileSize = file.Length,
                    BasicInfo = new FILE_BASIC_INFO
                    {
                        FileAttributes = preserved,
                        CreationTime = ToFileTime(file.CreationTimeUtc),
                        LastWriteTime = ToFileTime(file.LastWriteTimeUtc),
                        LastAccessTime = ToFileTime(file.LastAccessTimeUtc),
                        ChangeTime = ToFileTime(file.LastWriteTimeUtc)
                    }
                };
                var usn = 0L;
                result = CfUpdatePlaceholder(handle, metadata, identity, identity.Size, null, 0,
                    CF_UPDATE_FLAGS.CF_UPDATE_FLAG_VERIFY_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE, ref usn);
            }
            result.ThrowIfFailed();
            _ = CfSetPinState(handle, CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE);
        }
    }

    /// <summary>ERROR_CLOUD_FILE_DEHYDRATION_DISALLOWED as an HRESULT.</summary>
    private static readonly HRESULT DehydrationDisallowed = HRESULT.HRESULT_FROM_WIN32(434);

    /// <summary>
    /// Hydrates a cloud placeholder initiated by CryptDrive's explorer while streaming progress, pause, and cancel back
    /// through <paramref name="job"/>. Supports pauses of arbitrary duration by cleanly aborting the kernel callback before
    /// cldflt.sys's 60s timeout and resuming <see cref="HydrateFile"/> once unpaused (cldflt.sys keeps already-hydrated ranges).
    /// </summary>
    internal async Task HydrateWithProgressAsync(string fullPath, CryptDrive.Upload.TransferJob job, Action<long, long> onProgress, CancellationToken token)
    {
        fullPath = Path.GetFullPath(fullPath);
        var relative = RelativePath(fullPath);
        var observer = new UserHydrationObserver(job, onProgress, token);
        _activeUserHydrations[relative] = observer;
        try
        {
            while (true)
            {
                await job.WaitIfPausedAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                try
                {
                    await Task.Run(() => HydrateFile(fullPath), token).ConfigureAwait(false);
                    return;
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }
                catch (Exception) when (observer.TakeAbortedForPause() || (job.IsPaused && !token.IsCancellationRequested))
                {
                    // Re-enter loop to wait in user mode until resumed, then resume hydration from remaining ranges.
                }
            }
        }
        finally
        {
            _activeUserHydrations.TryRemove(new KeyValuePair<string, UserHydrationObserver>(relative, observer));
        }
    }

    private static void HydrateFile(string fullPath)
    {
        using var handle = CreateFile(fullPath, Kernel32.FileAccess.FILE_READ_DATA | Kernel32.FileAccess.FILE_READ_ATTRIBUTES,
            FileShare.Read | FileShare.Write | FileShare.Delete, null, FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_BACKUP_SEMANTICS);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open a file for hydration.");
        CfHydratePlaceholder(handle, 0, -1, CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE, IntPtr.Zero).ThrowIfFailed();
    }

    internal async Task LocalRenamedAsync(RenamedEventArgs args)
    {
        try
        {
            var ticket = _renamedInSync.TryRemove(args.FullPath, out var captured) ? captured : null;
            if (IsLocalOnly(args.FullPath)) return;
            if (IsIgnoredLocalFile(args.FullPath))
            {
                _marks.Take(args.FullPath, PathMark.Retry);
                return;
            }
            if (!IsLocalOnly(args.OldFullPath) && (Directory.Exists(args.FullPath) || !TransientSyncFiles.IsIgnoredForCloudSync(Path.GetFileName(args.OldFullPath))))
                MoveFileState(args.OldFullPath, args.FullPath);
            if (_marks.Take(args.FullPath, PathMark.RenamedFolder) != 0 && Directory.Exists(args.FullPath))
            {
                MarkFolderInSync(args.FullPath);
                return;
            }
            if (Directory.Exists(args.FullPath))
            {
                if (!IsInSyncPlaceholder(args.FullPath)) await AddLocalDirectoryAsync(args.FullPath);
                return;
            }
            if (!File.Exists(args.FullPath)) return;
            if (ticket is not null && TryMarkRenamedInSync(args.FullPath, ticket))
                return;
            if (!IsInSyncPlaceholder(args.FullPath)) await UploadWhenReadyAsync(args.FullPath);
        }
        catch (Exception error) { Console.Error.WriteLine($"Rename sync failed: {AppLog.Describe(error)}"); }
    }

    /// <summary>Marks a folder placeholder in sync (a folder renamed with the vault: it holds no content of its own to prove).</summary>
    private static void MarkFolderInSync(string fullPath)
    {
        using var handle = CreateFile(fullPath, Kernel32.FileAccess.FILE_WRITE_DATA | Kernel32.FileAccess.FILE_READ_ATTRIBUTES,
            FileShare.Read | FileShare.Write | FileShare.Delete, null, FileMode.Open, FileFlagsAndAttributes.FILE_FLAG_BACKUP_SEMANTICS);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open a folder to mark it in sync.");
        var tag = GetFileInformationByHandleEx<FILE_ATTRIBUTE_TAG_INFO>(handle, FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo);
        // (only a placeholder of the vault: a folder made here and not sent yet is no placeholder, and is left alone)
        if (!CfGetPlaceholderStateFromAttributeTag(tag.FileAttributes, tag.ReparseTag).HasFlag(CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PLACEHOLDER)) return;
        var usn = 0L;
        CfSetInSyncState(handle, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, ref usn).ThrowIfFailed();
    }

    /// <summary>How long <see cref="Dispose"/> reads kept files for its note before it disconnects anyway (Fable N-2; the tests set their own).</summary>
    internal TimeSpan KeptNoteDeadline { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>What the note taken as the provider disconnected did (for the tests).</summary>
    internal LockedExplorerFolder.KeptNote? LastKeptNote { get; private set; }

    /// <summary>Whether the folder is still connected to Windows (its callbacks reach the vault): false once <see cref="Dispose"/> has disconnected it.</summary>
    public bool IsConnected => _connected;

    internal bool Connected { get => _connected; set => _connected = value; }

    /// <summary>For the tests: overrides <c>CfDisconnectSyncRoot</c> inside <see cref="StopBridgeAsync"/> and returns an HRESULT code.</summary>
    internal Func<int>? DisconnectSyncRootForTesting { get; init; }

    /// <summary>Delay between disconnect retry attempts in <see cref="StopBridgeAsync"/> (tests set <see cref="TimeSpan.Zero"/>).</summary>
    internal TimeSpan DisconnectRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The strict teardown of a vault's bridge (post-audit P0-2a): the provider stops taking work, the kept files are
    /// noted while the folder is still connected (as <see cref="Dispose"/> does, with its deadline), the folder is
    /// disconnected from Windows (tried again every second until Windows confirms it: a failed disconnection is never
    /// taken for done), and then every worker and callback's work is waited for, without a time limit. Only after it
    /// returns may the vault behind it be closed and the bridge taken for settled. <see cref="Dispose"/> afterwards does
    /// nothing; one of the two only ever runs.
    /// </summary>
    internal Task StopBridgeAsync()
    {
        lock (_stopBridgeLock)
        {
            if (_stopBridgeTask is null || _stopBridgeTask.IsFaulted || _stopBridgeTask.IsCanceled)
                _stopBridgeTask = StopBridgeCoreAsync();
            return _stopBridgeTask;
        }
    }

    private async Task StopBridgeCoreAsync()
    {
        var firstStop = Interlocked.Exchange(ref _disposed, 1) == 0;
        if (!firstStop && !_connected) return;
        if (firstStop)
        {
            _shutdown.Cancel();
            _watcher?.Dispose();
            _hydrationQueue.Writer.TryComplete();
            _keptChecks.Writer.TryComplete();
            // (as Dispose: the loop and the uploads, called off by the shutdown, are given a moment before the note)
            try { await (_refreshTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException) { }
            try { await Task.WhenAll([.. _uploads.Keys]).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException) { }
        }
        var noted = false;
        await DisconnectAndDrainAsync(() =>
        {
            if (!_connected) return true;
            if (!noted)
            {
                noted = true;
                NoteKeptBeforeDisconnect();
            }
            var disconnected = DisconnectSyncRootForTesting is { } fakeDisconnect
                ? new HRESULT(fakeDisconnect())
                : CfDisconnectSyncRoot(_connectionKey);
            if (disconnected.Failed)
            {
                // Permanent handle/registration errors mean the root is already disconnected; stop spinning.
                var code = unchecked((uint)(int)disconnected);
                if (code is 0x80070006u or 0x80070490u or 0x80070186u)
                {
                    Console.Error.WriteLine($"{AppLog.Redacted(DisplayName)}: sync root is no longer connected ({disconnected}); stopping disconnect retries.");
                    _connected = false;
                    return true;
                }
                Console.Error.WriteLine($"{AppLog.Redacted(DisplayName)}: the folder could not be disconnected from Windows yet ({disconnected}); trying again.");
                return false;
            }
            _connected = false;
            return true;
        }, () => DisconnectRetryDelay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(DisconnectRetryDelay), DrainAsync).ConfigureAwait(false);
        if (_connected)
            throw new BridgeTeardownException($"{DisplayName}: sync root is still connected to Windows.");
        _syncState?.Dispose();
        GC.KeepAlive(_callbacks);
    }

    /// <summary>Waits for every worker and every callback's work of this provider (again, until none is left), then logs any that failed.</summary>
    private async Task DrainAsync()
    {
        var failed = new List<Exception>();
        while (true)
        {
            Task? keptWorker;
            lock (_keptChecks) keptWorker = _keptWorker;
            var pending = new List<Task>();
            if (_refreshTask is { } refresh) pending.Add(refresh);
            pending.AddRange(_backgroundTasks);
            if (keptWorker is not null) pending.Add(keptWorker);
            pending.AddRange(_uploads.Keys);
            pending.AddRange(_inFlight.Keys);
            pending.RemoveAll(task => task.IsCompleted);
            if (pending.Count == 0) break;
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (Exception) { failed.AddRange(pending.Where(task => task.IsFaulted).Select(task => (Exception)task.Exception!)); }
        }
        foreach (var error in failed) Console.Error.WriteLine($"{AppLog.Redacted(DisplayName)}: a worker ended with an error: {AppLog.Describe(error)}");
    }

    /// <summary>The note of the files kept on this PC, taken right before the folder is disconnected (H-1; see <see cref="Dispose"/>).</summary>
    private void NoteKeptBeforeDisconnect()
    {
        try
        {
            using var deadline = new CancellationTokenSource(KeptNoteDeadline);
            var note = LockedExplorerFolder.RecordKeptInSync(_root, DisplayName, vaultId: VaultId, baselines: SyncState.GetBaseline,
                learned: LearnBytesBatch, stop: deadline.Token);
            LastKeptNote = note;
        }
        catch (Exception error) { Console.Error.WriteLine($"{AppLog.Redacted(DisplayName)}: could not note the files kept on this PC before disconnecting: {AppLog.Describe(error)}"); }
    }

    /// <summary>
    /// Stops the provider and disconnects the folder from Windows. Whatever happens on the way (a task that does not
    /// end in time, an error while waiting), the folder is disconnected before this returns: what is done to the
    /// folder afterwards (its placeholders taken away, the folder deleted) must never reach the vault as a deletion.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _shutdown.Cancel();
            // (the loop ends at its next await; a request under way is called off by the shutdown. Not waited for without end.)
            try { _refreshTask?.Wait(TimeSpan.FromSeconds(15)); }
            catch (AggregateException) { }
            _watcher?.Dispose();
            _hydrationQueue.Writer.TryComplete();
            _keptChecks.Writer.TryComplete();
            // A hydration in progress ends when the sync root disconnects below (and a kept file's background check with the shutdown).
            Task? keptWorker;
            lock (_keptChecks) keptWorker = _keptWorker;
            try { Task.WaitAll([.. _backgroundTasks, .. keptWorker is null ? Array.Empty<Task>() : [keptWorker]], TimeSpan.FromSeconds(2)); }
            catch (AggregateException) { }
            // The uploads (called off by the shutdown) have stopped before the vault behind them is closed.
            try { Task.WaitAll([.. _uploads.Keys], TimeSpan.FromSeconds(10)); }
            catch (AggregateException) { }
        }
        finally
        {
            if (_connected)
            {
                NoteKeptBeforeDisconnect();
                var disconnected = CfDisconnectSyncRoot(_connectionKey);
                _connected = disconnected.Failed;
                if (disconnected.Failed) Console.Error.WriteLine($"{AppLog.Redacted(DisplayName)}: the folder could not be disconnected from Windows ({disconnected}).");
            }
            _syncState?.Dispose();
            GC.KeepAlive(_callbacks);
        }
    }

    /// <summary>The earliest time given to a placeholder: a time the vault cannot tell (0001-01-01) or one before 1601 is shown as this (never 0, which tells an update "leave it").</summary>
    private static readonly DateTimeOffset EarliestTime = new(1601, 1, 2, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A time as Windows keeps it. One before 1601 (no FILETIME holds it: ToFileTime threw, and one such item stopped its
    /// whole folder, MS/OSS 3.14) or not known (the default, 0001-01-01) is given <see cref="EarliestTime"/>.
    /// </summary>
    internal static FILETIME ToFileTime(DateTimeOffset value)
    {
        var ticks = (value < EarliestTime ? EarliestTime : value).ToFileTime();
        return new FILETIME { dwLowDateTime = unchecked((int)ticks), dwHighDateTime = unchecked((int)(ticks >> 32)) };
    }
}
