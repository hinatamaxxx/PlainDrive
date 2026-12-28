using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CryptDrive.Windows;

/// <summary>What became of the last read of a sealed sync state record (three-valued verification principle).</summary>
internal enum RecordRead
{
    /// <summary>Read and understood (or absent on first start: empty).</summary>
    Read,
    /// <summary>
    /// Present on disk but could not be read or understood (transient lock or permanent corruption): nothing is assumed
    /// about disk entries, and the file on disk is NEVER overwritten until it is read again (R-6 / N-6).
    /// </summary>
    Unread
}

/// <summary>
/// Common ancestor of a synced file (contract D): the vault, remote object id, remote version, plain SHA-256 (when
/// known), length, and local 128-bit file identity.
/// </summary>
internal sealed record SyncBaseline(string VaultId, string RemoteId, string RemoteRevision, string? PlainSha256, long Length, string? LocalFileId)
{
    public bool IsBound => !string.IsNullOrEmpty(VaultId) && !string.IsNullOrEmpty(RemoteId) && !string.IsNullOrEmpty(RemoteRevision);

    /// <summary>The known plain SHA-256 for this exact local file id and byte length, or null if unknown or mismatched.</summary>
    public string? KnownSha256For(string fileId, long length) =>
        PlainSha256 is { } sha && Length == length && LocalFileId is { } id && string.Equals(id, fileId, StringComparison.OrdinalIgnoreCase) ? sha : null;
}

/// <summary>
/// A conflict copy sent to the vault for a file that has not yet given way to the vault's version (Fable M-2 / Sol P1-2):
/// bound to the exact uploaded object id and version so those bytes are never sent as a duplicate copy.
/// </summary>
internal sealed record KeptCopy(string Path, string Sha256, long Length, string? RemoteId = null, string? RemoteRevision = null);

/// <summary>
/// Unified DPAPI-sealed sync state for one vault's Explorer folder (<c>%LOCALAPPDATA%\PlainDrive\sync\&lt;hash&gt;.sync</c>),
/// replacing the former three-file <c>SealedRecords</c> + <c>SyncBaselines</c> + <c>KeptCopies</c> hierarchy.
/// <para>
/// Features: single <c>lock</c> with zero dictionary copying on write, explicit <c>ZeroMemory</c> on decrypted and
/// serialized plaintext JSON buffers, optional debounced dirty flushing (500 ms in production, synchronous when
/// <c>flushDelay</c> is null or zero) with <c>flushNow</c> for critical single writes and <see cref="Flush"/> on
/// teardown, and strict three-valued fail-closed behavior with bounded per-path overlays for transient locks and zero
/// memory growth on permanent corruption.
/// </para>
/// </summary>
internal sealed class SyncState : IDisposable
{
    private const int CurrentVersion = 1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes(AppBrand.Name + " sync state v1");

    private sealed class Payload
    {
        public int Version { get; set; } = CurrentVersion;
        public Dictionary<string, SyncBaseline> Baselines { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, KeptCopy> Copies { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly object _gate = new();
    private readonly string _vaultId;
    private readonly TimeSpan _flushDelay;
    private readonly Timer? _flushTimer;

    private Dictionary<string, SyncBaseline> _baselines = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, KeptCopy> _copies = new(StringComparer.OrdinalIgnoreCase);

    internal enum PendingOpKind : byte
    {
        SetBaseline,
        RemoveBaseline,
        ForgetBaselines,
        SetCopy,
        RemoveCopy,
        Move,
        Overflowed
    }

    internal readonly record struct PendingOp(
        PendingOpKind Kind,
        string Path,
        string? TargetPath = null,
        SyncBaseline? Baseline = null,
        KeptCopy? Copy = null);

    // Bounded homomorphic op log collected ONLY during transient I/O or DPAPI failures (!_permanentlyCorrupt); never populated on permanent corruption.
    private const int CompactionThreshold = 16_384;
    internal const int MaxPendingOps = 131_072;
    private readonly List<PendingOp> _pendingOps = [];

    private bool _permanentlyCorrupt;
    private bool _dirty;
    private bool _disposed;
    private DateTime _lastTryUtc;

    /// <summary>Where sync state files are kept (%LOCALAPPDATA%\PlainDrive\sync; overridden in tests).</summary>
    internal static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName, "sync");

    /// <summary>How long after a transient read failure reads are retried on lookups (saves retry immediately).</summary>
    internal static TimeSpan RetryEvery { get; set; } = TimeSpan.FromSeconds(30);

    public string File { get; }

    /// <summary>Whether the on-disk record was read (or absent), or could not be read (<see cref="RecordRead.Unread"/>).</summary>
    public RecordRead State { get; private set; }

    /// <summary>Number of bounded pending operations waiting for transient lock recovery (always 0 on permanent corruption).</summary>
    internal int PendingCount
    {
        get { lock (_gate) return _pendingOps.Count; }
    }

    public SyncState(string path, string vaultId = "", TimeSpan? flushDelay = null)
    {
        File = path;
        _vaultId = vaultId;
        _flushDelay = flushDelay is { } delay && delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        if (_flushDelay > TimeSpan.Zero)
            _flushTimer = new Timer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        lock (_gate)
        {
            if (TryReadDisk(File, out var baselines, out var copies, out var permanent))
            {
                _baselines = baselines;
                _copies = copies;
                State = RecordRead.Read;
            }
            else
            {
                State = RecordRead.Unread;
                _permanentlyCorrupt = permanent;
            }
        }
    }

    private static string KeyHash(string root, string vaultId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(vaultId + "|" + Path.GetFullPath(root).ToUpperInvariant()))).ToLowerInvariant();

    /// <summary>Where the unified sync state for <paramref name="root"/> and <paramref name="vaultId"/> is kept.</summary>
    public static string FileFor(string root, string vaultId) => Path.Combine(Folder, KeyHash(root, vaultId) + ".sync");

    /// <summary>Removes a vault's sync state file (and any legacy .baseline / .copies files left on disk).</summary>
    public static void ForgetRecordsOf(string root, string vaultId) => _ = TryForgetRecordsOf(root, vaultId);

    /// <summary>
    /// Removes a vault's sync state file (and any legacy .baseline / .copies files left on disk).
    /// Returns true when every file is deleted or confirmed absent; false when an I/O or permission error left a file behind.
    /// </summary>
    internal static bool TryForgetRecordsOf(string root, string vaultId)
    {
        var allCleared = true;
        var stem = Path.Combine(Folder, KeyHash(root, vaultId));
        foreach (var file in new[] { stem + ".sync", stem + ".baseline", stem + ".copies" })
        {
            try
            {
                _ = System.IO.File.GetAttributes(file);
                System.IO.File.Delete(file);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not remove a vault's sync record: {AppLog.Describe(error)}");
                if (!IsConfirmedAbsent(file))
                    allCleared = false;
            }
        }
        return allCleared;

        static bool IsConfirmedAbsent(string path)
        {
            try { _ = System.IO.File.GetAttributes(path); return false; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Read-only baseline snapshot for <see cref="LockedExplorerFolder"/> while a vault's provider is stopped.</summary>
    public static Func<string, SyncBaseline?>? ReadOnce(string file, string vaultId) =>
        TryReadDisk(file, out var baselines, out _, out _) ? path => Bound(baselines.GetValueOrDefault(path), vaultId) : null;

    // ---------------------------------------------------------------- Baselines

    /// <summary>Best-effort session lookup of the bound baseline for <paramref name="relativePath"/>.</summary>
    public SyncBaseline? GetBaseline(string relativePath)
    {
        lock (_gate)
        {
            if (State == RecordRead.Unread && !_permanentlyCorrupt) CatchUpLocked(onlyWhenDue: true);
            return Bound(_baselines.GetValueOrDefault(relativePath), _vaultId);
        }
    }

    /// <summary>
    /// Three-valued fail-closed lookup: returns <c>false</c> when <see cref="State"/> is <see cref="RecordRead.Unread"/>
    /// (callers must NOT assume absence), and <c>true</c> when read (<paramref name="baseline"/> is null if absent).
    /// </summary>
    public bool TryGetKnownBaseline(string relativePath, out SyncBaseline? baseline)
    {
        lock (_gate)
        {
            if (State == RecordRead.Unread && !_permanentlyCorrupt) CatchUpLocked(onlyWhenDue: true);
            if (State == RecordRead.Unread)
            {
                baseline = null;
                return false;
            }
            baseline = Bound(_baselines.GetValueOrDefault(relativePath), _vaultId);
            return true;
        }
    }

    public void SetBaseline(string relativePath, SyncBaseline baseline, bool flushNow = false)
    {
        lock (_gate)
        {
            var op = new PendingOp(PendingOpKind.SetBaseline, relativePath, Baseline: baseline);
            ApplyOp(_baselines, _copies, op);
            if (State == RecordRead.Unread && !_permanentlyCorrupt)
                EnqueuePendingOpLocked(op);
            MarkDirtyLocked(flushNow);
        }
    }

    public void SetBaselines(IEnumerable<(string Path, SyncBaseline Baseline)> baselines, bool flushNow = false)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var (path, baseline) in baselines)
            {
                var op = new PendingOp(PendingOpKind.SetBaseline, path, Baseline: baseline);
                ApplyOp(_baselines, _copies, op);
                if (State == RecordRead.Unread && !_permanentlyCorrupt)
                    EnqueuePendingOpLocked(op);
                changed = true;
            }
            if (changed) MarkDirtyLocked(flushNow);
        }
    }

    public void RemoveBaseline(string relativePath, bool flushNow = false)
    {
        lock (_gate)
        {
            var op = new PendingOp(PendingOpKind.RemoveBaseline, relativePath);
            if (!ApplyOp(_baselines, _copies, op) && State == RecordRead.Read) return;
            if (State == RecordRead.Unread && !_permanentlyCorrupt)
                EnqueuePendingOpLocked(op);
            MarkDirtyLocked(flushNow);
        }
    }

    public void ForgetBaselines(string relativePath, bool flushNow = false)
    {
        lock (_gate)
        {
            var op = new PendingOp(PendingOpKind.ForgetBaselines, relativePath);
            if (!ApplyOp(_baselines, _copies, op) && State == RecordRead.Read) return;
            if (State == RecordRead.Unread && !_permanentlyCorrupt)
                EnqueuePendingOpLocked(op);
            MarkDirtyLocked(flushNow);
        }
    }

    // ---------------------------------------------------------------- Conflict Copies

    public bool TryGetCopy(string relativePath, out KeptCopy copy)
    {
        lock (_gate)
        {
            if (State == RecordRead.Unread && !_permanentlyCorrupt) CatchUpLocked(onlyWhenDue: true);
            return _copies.TryGetValue(relativePath, out copy!);
        }
    }

    public bool ContainsCopy(string relativePath)
    {
        lock (_gate)
        {
            if (State == RecordRead.Unread && !_permanentlyCorrupt) CatchUpLocked(onlyWhenDue: true);
            return _copies.ContainsKey(relativePath);
        }
    }

    public void SetCopy(string relativePath, KeptCopy copy, bool flushNow = true)
    {
        lock (_gate)
        {
            var op = new PendingOp(PendingOpKind.SetCopy, relativePath, Copy: copy);
            ApplyOp(_baselines, _copies, op);
            if (State == RecordRead.Unread && !_permanentlyCorrupt)
                EnqueuePendingOpLocked(op);
            MarkDirtyLocked(flushNow);
        }
    }

    public bool RemoveCopy(string relativePath, bool flushNow = false)
    {
        lock (_gate)
        {
            var op = new PendingOp(PendingOpKind.RemoveCopy, relativePath);
            if (!ApplyOp(_baselines, _copies, op) && State == RecordRead.Read) return false;
            if (State == RecordRead.Unread && !_permanentlyCorrupt)
                EnqueuePendingOpLocked(op);
            MarkDirtyLocked(flushNow);
            return true;
        }
    }

    // ---------------------------------------------------------------- Path Rename & Persistence

    /// <summary>Moves baselines and conflict-copy records of <paramref name="from"/> (and its descendants) to <paramref name="to"/>.</summary>
    public void Move(string from, string to, bool flushNow = false)
    {
        if (string.Equals(from, to, StringComparison.Ordinal)) return;
        lock (_gate)
        {
            var op = new PendingOp(PendingOpKind.Move, from, TargetPath: to);
            if (!ApplyOp(_baselines, _copies, op) && State == RecordRead.Read) return;
            if (State == RecordRead.Unread && !_permanentlyCorrupt)
                EnqueuePendingOpLocked(op);
            MarkDirtyLocked(flushNow);
        }
    }

    /// <summary>Persists any pending dirty changes synchronously (called on provider teardown and debounce timer).</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty && (State == RecordRead.Read || _permanentlyCorrupt || HasOverflowedPendingLocked())) return;
            SaveLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _flushTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (_dirty) SaveLocked();
        }
        _flushTimer?.Dispose();
    }

    private bool HasOverflowedPendingLocked() => _pendingOps.Count > 0 && _pendingOps[^1].Kind == PendingOpKind.Overflowed;

    private void MarkDirtyLocked(bool flushNow)
    {
        _dirty = true;
        if (flushNow || _flushDelay == TimeSpan.Zero || _disposed)
        {
            SaveLocked();
        }
        else if (!_permanentlyCorrupt && !HasOverflowedPendingLocked())
        {
            _flushTimer?.Change(_flushDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void SaveLocked()
    {
        if (State == RecordRead.Unread)
        {
            if (_permanentlyCorrupt || HasOverflowedPendingLocked()) return;
            if (!CatchUpLocked(onlyWhenDue: false))
            {
                if (_dirty && !_disposed && !_permanentlyCorrupt && !HasOverflowedPendingLocked())
                    _flushTimer?.Change(RetryEvery, Timeout.InfiniteTimeSpan);
                return;
            }
        }
        if (!_disposed)
            _flushTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        byte[]? plain = null;
        try
        {
            plain = JsonSerializer.SerializeToUtf8Bytes(new Payload { Version = CurrentVersion, Baselines = _baselines, Copies = _copies });
            DurableFile.Write(File, plain, Entropy);
            _dirty = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _dirty = true;
            if (!_disposed && !_permanentlyCorrupt && !HasOverflowedPendingLocked())
                _flushTimer?.Change(RetryEvery, Timeout.InfiniteTimeSpan);
            Console.Error.WriteLine($"The sync state could not be saved: {AppLog.Describe(error)}");
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    private bool CatchUpLocked(bool onlyWhenDue)
    {
        if (State == RecordRead.Read) return true;
        if (_permanentlyCorrupt || HasOverflowedPendingLocked()) return false;
        if (onlyWhenDue && DateTime.UtcNow - _lastTryUtc < RetryEvery) return false;
        _lastTryUtc = DateTime.UtcNow;
        if (!TryReadDisk(File, out var diskBaselines, out var diskCopies, out var permanent))
        {
            if (permanent)
            {
                _permanentlyCorrupt = true;
                if (!_disposed)
                    _flushTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                ClearPendingLocked();
            }
            return false;
        }
        foreach (var op in _pendingOps)
            ApplyOp(diskBaselines, diskCopies, op);
        ClearPendingLocked();
        _baselines = diskBaselines;
        _copies = diskCopies;
        State = RecordRead.Read;
        Console.WriteLine("The sync state could be read again; pending changes were merged.");
        if (onlyWhenDue && _dirty) SaveLocked();
        return true;
    }

    internal static bool ApplyOp(Dictionary<string, SyncBaseline> baselines, Dictionary<string, KeptCopy> copies, in PendingOp op) => op.Kind switch
    {
        PendingOpKind.SetBaseline => SetEntry(baselines, op.Path, op.Baseline!),
        PendingOpKind.RemoveBaseline => baselines.Remove(op.Path),
        PendingOpKind.ForgetBaselines => RemoveMatching(baselines, op.Path),
        PendingOpKind.SetCopy => SetEntry(copies, op.Path, op.Copy!),
        PendingOpKind.RemoveCopy => copies.Remove(op.Path),
        PendingOpKind.Move => MoveMatching(baselines, op.Path, op.TargetPath!)
            | MoveMatching(copies, op.Path, op.TargetPath!)
            | MoveCopyPaths(copies, op.Path, op.TargetPath!),
        _ => false
    };

    private static bool SetEntry<T>(Dictionary<string, T> map, string path, T value)
    {
        map[path] = value;
        return true;
    }

    private void EnqueuePendingOpLocked(in PendingOp op) => RecordOpInto(_pendingOps, in op);

    internal static void RecordOpInto(List<PendingOp> log, in PendingOp op)
    {
        if (log.Count > 0)
        {
            var last = log[^1];
            if (last.Kind == PendingOpKind.Overflowed)
                return;

            if (op.Kind == last.Kind)
            {
                if (op.Kind == PendingOpKind.Move
                    && string.Equals(last.Path, op.Path, StringComparison.Ordinal)
                    && string.Equals(last.TargetPath, op.TargetPath, StringComparison.Ordinal)
                    && (string.Equals(op.Path, op.TargetPath, StringComparison.OrdinalIgnoreCase)
                        || (!Covers(op.Path, op.TargetPath!) && !Covers(op.TargetPath!, op.Path))))
                    return;
                if (op.Kind is PendingOpKind.ForgetBaselines or PendingOpKind.RemoveBaseline or PendingOpKind.RemoveCopy
                    && string.Equals(last.Path, op.Path, StringComparison.OrdinalIgnoreCase))
                    return;
                if (op.Kind is PendingOpKind.SetBaseline or PendingOpKind.SetCopy
                    && string.Equals(last.Path, op.Path, StringComparison.Ordinal))
                {
                    log[^1] = op;
                    return;
                }
            }
        }

        if (log.Count is CompactionThreshold or (CompactionThreshold * 2) or (CompactionThreshold * 4) or >= MaxPendingOps)
            CompactPendingOps(log);

        if (log.Count < MaxPendingOps)
        {
            log.Add(op);
        }
        else
        {
            // Fail-closed sentinel: never silently drop pending mutations and later claim RecordRead.Read.
            log.Clear();
            log.Add(new PendingOp(PendingOpKind.Overflowed, ""));
        }
    }

    /// <summary>
    /// Semantically lossless compaction within each contiguous segment bounded by <see cref="PendingOpKind.Move"/> or
    /// <see cref="PendingOpKind.ForgetBaselines"/> barriers: keeps only the latest baseline op and latest copy op per path.
    /// </summary>
    private static void CompactPendingOps(List<PendingOp> log)
    {
        if (log.Count <= 1) return;
        var keep = new bool[log.Count];
        var seenBaseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCopy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var segEnd = log.Count;
        while (segEnd > 0)
        {
            var barrier = segEnd - 1;
            while (barrier >= 0 && log[barrier].Kind is not (PendingOpKind.Move or PendingOpKind.ForgetBaselines or PendingOpKind.Overflowed))
                barrier--;

            var segStart = barrier + 1;
            seenBaseline.Clear();
            seenCopy.Clear();
            for (var i = segEnd - 1; i >= segStart; i--)
            {
                var item = log[i];
                switch (item.Kind)
                {
                    case PendingOpKind.SetBaseline:
                    case PendingOpKind.RemoveBaseline:
                        if (seenBaseline.Add(item.Path)) keep[i] = true;
                        break;
                    case PendingOpKind.SetCopy:
                    case PendingOpKind.RemoveCopy:
                        if (seenCopy.Add(item.Path)) keep[i] = true;
                        break;
                    default:
                        keep[i] = true;
                        break;
                }
            }

            if (barrier >= 0)
            {
                keep[barrier] = true;
                segEnd = barrier;
            }
            else
            {
                break;
            }
        }

        var write = 0;
        for (var read = 0; read < log.Count; read++)
        {
            if (keep[read]) log[write++] = log[read];
        }
        if (write < log.Count)
            log.RemoveRange(write, log.Count - write);
    }

    private void ClearPendingLocked() => _pendingOps.Clear();

    private static bool TryReadDisk(string file, out Dictionary<string, SyncBaseline> baselines, out Dictionary<string, KeptCopy> copies, out bool permanent)
    {
        baselines = new Dictionary<string, SyncBaseline>(StringComparer.OrdinalIgnoreCase);
        copies = new Dictionary<string, KeptCopy>(StringComparer.OrdinalIgnoreCase);
        permanent = false;
        byte[]? content = null;
        try
        {
            content = DurableFile.Read(file, Entropy);
            if (content is null) return true;
            var payload = JsonSerializer.Deserialize<Payload>(content) ?? throw new JsonException("Empty sync state payload.");
            if (payload.Version <= 0 || payload.Version > CurrentVersion)
                throw new NotSupportedException($"Unsupported sync state version {payload.Version} (supported: 1..{CurrentVersion}).");
            if (payload.Baselines is not null)
                foreach (var (path, item) in payload.Baselines)
                    if (item is not null) baselines[path] = item;
            if (payload.Copies is not null)
                foreach (var (path, item) in payload.Copies)
                    if (item is not null) copies[path] = item;
            return true;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException || error is CryptographicException crypto && IsCorruptPayload(file, crypto))
        {
            permanent = true;
            Console.Error.WriteLine($"The sync state on disk is unreadable/damaged (kept untouched, never overwritten): {AppLog.Describe(error)}");
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Console.Error.WriteLine($"The sync state could not be read now (kept untouched until readable): {AppLog.Describe(error)}");
            return false;
        }
        finally
        {
            if (content is not null) CryptographicOperations.ZeroMemory(content);
        }
    }

    internal static bool IsCorruptPayload(string file, CryptographicException error)
    {
        // ERROR_INVALID_DATA (0x0D) and ERROR_INVALID_PARAMETER (0x57): Windows CryptUnprotectData returns
        // ERROR_INVALID_PARAMETER for short/BSOD-truncated DPAPI payloads as well as malformed headers.
        if (error.HResult is 0x0000000D or unchecked((int)0x8007000D) or 0x00000057 or unchecked((int)0x80070057)) return true;
        try { return new FileInfo(file) is { Exists: true, Length: 0 }; }
        catch (Exception io) when (io is IOException or UnauthorizedAccessException) { return false; }
    }

    private static SyncBaseline? Bound(SyncBaseline? baseline, string vaultId) =>
        baseline is { IsBound: true } && (vaultId.Length == 0 || baseline.VaultId == vaultId) ? baseline : null;

    private static bool Covers(string prefix, string key) =>
        string.Equals(key, prefix, StringComparison.OrdinalIgnoreCase) || key.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);

    private static bool RemoveMatching<T>(Dictionary<string, T> map, string prefix)
    {
        var keys = map.Keys.Where(key => Covers(prefix, key)).ToArray();
        foreach (var key in keys) map.Remove(key);
        return keys.Length > 0;
    }

    private static bool MoveCopyPaths(Dictionary<string, KeptCopy> copies, string from, string to)
    {
        List<(string Key, KeptCopy Value)>? updates = null;
        foreach (var (key, copy) in copies)
        {
            if (!Covers(from, copy.Path)) continue;
            (updates ??= []).Add((key, copy with { Path = to + copy.Path[from.Length..] }));
        }
        if (updates is null) return false;
        foreach (var (key, value) in updates) copies[key] = value;
        return true;
    }

    private static bool MoveMatching<T>(Dictionary<string, T> map, string from, string to)
    {
        var keys = map.Keys.Where(key => Covers(from, key)).ToArray();
        if (keys.Length == 0) return false;
        var moved = new List<(string Key, T Value)>(keys.Length);
        foreach (var key in keys)
            if (map.Remove(key, out var item)) moved.Add((to + key[from.Length..], item));
        foreach (var (key, value) in moved) map[key] = value;
        return true;
    }
}
