using System.Collections.Concurrent;
using CryptDrive.Vault;

namespace CryptDrive.Explorer;

/// <summary>
/// Explorer-facing <see cref="IVaultFileSystem"/> backed directly by <see cref="PassthroughDriveBackend"/>
/// (raw Google Drive without encryption). Enforces Contract A (<see cref="DirectoryKey"/>) identity checks,
/// streams uploads/downloads with 0 local SSD staging, and notifies mounted Windows drive providers on changes.
/// </summary>
public sealed class PassthroughVaultFileSystem : IVaultFileSystem
{
    private readonly PassthroughDriveBackend _backend;
    private readonly Func<string, Task>? _folderChanged;
    private readonly bool _ownsBackend;
    private readonly ConcurrentDictionary<string, byte> _telling = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public PassthroughVaultFileSystem(
        string fsId,
        string displayName,
        PassthroughDriveBackend backend,
        Func<string, Task>? folderChanged = null,
        bool ownsBackend = true)
    {
        FsId = fsId ?? throw new ArgumentNullException(nameof(fsId));
        DisplayName = displayName ?? throw new ArgumentNullException(nameof(displayName));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _folderChanged = folderChanged;
        _ownsBackend = ownsBackend;
        _backend.RemoteDirectoryChanged += OnRemoteDirectoryChanged;
        _backend.SiblingDirectoryInvalidated += OnSiblingDirectoryInvalidated;
    }

    public string FsId { get; }
    public string DisplayName { get; }
    public PassthroughDriveBackend Backend => _backend;

    public event Action<string>? Changed;
    public event Action? SearchRefreshed;

    internal int Listeners => (Changed?.GetInvocationList().Length ?? 0) + (SearchRefreshed?.GetInvocationList().Length ?? 0);

    public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, DirectoryKey? into, CancellationToken cancellationToken = default) =>
        ReplaceAsync(source, target, expectedVersion, into, expectedSourceObjectId: null, cancellationToken);

    internal async Task<bool> ReplaceAsync(string source, string target, string expectedVersion, DirectoryKey? into, string? expectedSourceObjectId, CancellationToken cancellationToken = default)
    {
        var normalizedSource = DriveNameCodec.NormalizePath(source);
        var normalizedTarget = DriveNameCodec.NormalizePath(target);
        var destParent = DriveNameCodec.ParentPath(normalizedTarget);
        var expectedDestParentId = await ResolveExpectedDestinationParentIdAsync(destParent, into, cancellationToken).ConfigureAwait(false);
        var ok = await _backend.ReplaceAsync(normalizedSource, normalizedTarget, expectedVersion, expectedSourceObjectId, expectedDestParentId, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            var srcParent = DriveNameCodec.ParentPath(normalizedSource);
            await TellAsync(srcParent).ConfigureAwait(false);
            if (!string.Equals(srcParent, destParent, StringComparison.OrdinalIgnoreCase))
                await TellAsync(destParent).ConfigureAwait(false);
        }
        return ok;
    }

    private void OnRemoteDirectoryChanged(string? folder)
    {
        Changed?.Invoke(folder ?? "*");
        SearchRefreshed?.Invoke();
    }

    private void OnSiblingDirectoryInvalidated(string folder) =>
        Changed?.Invoke(folder);

    private static VaultFsItem ToFsItem(VaultEntry entry) =>
        new(entry.Path, DriveNameCodec.LeafName(entry.Path), entry.IsDirectory, entry.PlaintextSize, entry.ModifiedUtc.UtcDateTime, entry.Revision, entry.ObjectId);

    public async Task<DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(folder);
        if (normalized.Length == 0) return new DirectoryKey(FsId, DirectoryKey.Top);
        var id = await _backend.ResolveDirectoryIdAsync(normalized, cancellationToken).ConfigureAwait(false);
        return id is null ? null : new DirectoryKey(FsId, id);
    }

    public async Task<(IReadOnlyList<VaultFsItem>? Items, DirectoryKey? Key)> ListVerifiedAsync(string folder, DirectoryKey? expected, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(folder);
        var before = await DirectoryKeyAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (before is null) return (null, null);
        if (expected is { } wanted && before != wanted) return (null, before);

        var items = (await _backend.ListChildrenAsync(normalized, cancellationToken).ConfigureAwait(false)).Select(ToFsItem).ToList();
        var after = await DirectoryKeyAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (after == before) return (items, after);
        return expected is null ? throw new DirectoryChangingException(normalized) : (null, after);
    }

    public async Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(folder);
        if (normalized.Length > 0 && await _backend.ResolveDirectoryIdAsync(normalized, cancellationToken).ConfigureAwait(false) is null)
            throw new DirectoryNotFoundException(Loc.F("フォルダー「{0}」が見つかりません。", normalized));
        return (await _backend.ListChildrenAsync(normalized, cancellationToken).ConfigureAwait(false)).Select(ToFsItem).ToList();
    }

    public async Task<VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default) =>
        await _backend.ResolveEntryAsync(path, cancellationToken).ConfigureAwait(false) is { } entry ? ToFsItem(entry) : null;

    public async Task CreateFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (normalized.Length == 0) return;
        await _backend.AddDirectoryAsync(normalized, cancellationToken).ConfigureAwait(false);
        await TellAsync(DriveNameCodec.ParentPath(normalized)).ConfigureAwait(false);
    }

    public async Task<DirectoryKey?> CreateFolderInAsync(string path, DirectoryKey? parent, CancellationToken cancellationToken)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (normalized.Length == 0) return new DirectoryKey(FsId, DirectoryKey.Top);
        var parentPath = DriveNameCodec.ParentPath(normalized);
        if (parent is { } expected && await DirectoryKeyAsync(parentPath, cancellationToken).ConfigureAwait(false) != expected)
            throw new DirectoryReplacedException(parentPath);

        await _backend.AddDirectoryAsync(normalized, cancellationToken).ConfigureAwait(false);
        await TellAsync(parentPath).ConfigureAwait(false);
        return await DirectoryKeyAsync(normalized, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (await _backend.ResolveEntryAsync(normalized, cancellationToken, refresh: true).ConfigureAwait(false) is null)
            throw new FileNotFoundException(Loc.T("ドライブにありません。"), normalized);
        await _backend.DeleteAsync(normalized, cancellationToken).ConfigureAwait(false);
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
        if (!await _backend.DeleteVersionAsync(normalized, expectedVersion, cancellationToken).ConfigureAwait(false))
            throw new StorageConflictException(normalized, "version mismatch");
        await TellAsync(DriveNameCodec.ParentPath(normalized)).ConfigureAwait(false);
    }

    public async Task<bool> DeleteEmptyDirectoryAsync(string path, DirectoryKey? expectedKey, CancellationToken cancellationToken = default)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        if (expectedKey is { } expected && (!string.Equals(expected.FsId, FsId, StringComparison.Ordinal) || expected.DirectoryId == DirectoryKey.Top))
            return false;
        var expectedObjectId = expectedKey is { DirectoryId.Length: > 0 } key && key.DirectoryId != DirectoryKey.Top
            ? key.DirectoryId
            : null;
        if (!await _backend.DeleteEmptyDirectoryAsync(normalized, expectedObjectId, cancellationToken).ConfigureAwait(false))
            return false;
        await TellAsync(DriveNameCodec.ParentPath(normalized)).ConfigureAwait(false);
        return true;
    }

    public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) =>
        MoveAsync(from, to, into: null, expectedSourceObjectId: null, cancellationToken);

    public Task MoveAsync(string from, string to, DirectoryKey? into, CancellationToken cancellationToken) =>
        MoveAsync(from, to, into, expectedSourceObjectId: null, cancellationToken);

    internal async Task MoveAsync(string from, string to, DirectoryKey? into, string? expectedSourceObjectId, CancellationToken cancellationToken)
    {
        var normalizedFrom = DriveNameCodec.NormalizePath(from);
        var normalizedTo = DriveNameCodec.NormalizePath(to);
        if (string.Equals(normalizedFrom, normalizedTo, StringComparison.Ordinal)) return;
        var destParent = DriveNameCodec.ParentPath(normalizedTo);
        var expectedDestParentId = await ResolveExpectedDestinationParentIdAsync(destParent, into, cancellationToken).ConfigureAwait(false);

        if (!await _backend.MoveAsync(normalizedFrom, normalizedTo, expectedSourceObjectId, expectedDestParentId, cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(expectedSourceObjectId)
                && await _backend.ResolveEntryAsync(normalizedFrom, cancellationToken, refresh: true).ConfigureAwait(false) is { } live
                && !string.Equals(live.ObjectId, expectedSourceObjectId, StringComparison.Ordinal))
            {
                throw new StorageConflictException(normalizedFrom, "source object mismatch");
            }
            throw new FileNotFoundException(Loc.T("ドライブにありません。"), normalizedFrom);
        }

        var srcParent = DriveNameCodec.ParentPath(normalizedFrom);
        await TellAsync(srcParent).ConfigureAwait(false);
        if (!string.Equals(srcParent, destParent, StringComparison.OrdinalIgnoreCase))
            await TellAsync(destParent).ConfigureAwait(false);
    }

    public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default) =>
        CopyAsync(from, to, into: null, expectedSourceObjectId: null, cancellationToken);

    public Task CopyAsync(string from, string to, DirectoryKey? into, CancellationToken cancellationToken) =>
        CopyAsync(from, to, into, expectedSourceObjectId: null, cancellationToken);

    internal async Task CopyAsync(string from, string to, DirectoryKey? into, string? expectedSourceObjectId, CancellationToken cancellationToken)
    {
        var normalizedFrom = DriveNameCodec.NormalizePath(from);
        var normalizedTo = DriveNameCodec.NormalizePath(to);
        var destParent = DriveNameCodec.ParentPath(normalizedTo);
        var expectedDestParentId = await ResolveExpectedDestinationParentIdAsync(destParent, into, cancellationToken).ConfigureAwait(false);

        if (!await _backend.CopyAsync(normalizedFrom, normalizedTo, expectedSourceObjectId, expectedDestParentId, cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(expectedSourceObjectId)
                && await _backend.ResolveEntryAsync(normalizedFrom, cancellationToken, refresh: true).ConfigureAwait(false) is { } live
                && !string.Equals(live.ObjectId, expectedSourceObjectId, StringComparison.Ordinal))
            {
                throw new StorageConflictException(normalizedFrom, "source object mismatch");
            }
            throw new FileNotFoundException(Loc.T("ドライブにありません。"), normalizedFrom);
        }

        await TellAsync(destParent).ConfigureAwait(false);
    }

    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
        OpenReadAsync(path, expectedVersion: null, cancellationToken);

    public async Task<Stream> OpenReadAsync(string path, string? expectedVersion, CancellationToken cancellationToken)
    {
        var normalized = DriveNameCodec.NormalizePath(path);
        var entry = await _backend.ResolveEntryAsync(normalized, cancellationToken, refresh: false).ConfigureAwait(false)
            ?? await _backend.ResolveEntryAsync(normalized, cancellationToken, refresh: true).ConfigureAwait(false);
        if (entry is not { IsDirectory: false })
            throw new FileNotFoundException(Loc.T("ドライブにファイルがありません。"), normalized);

        var handle = await _backend.OpenReadAsync(entry.Path, entry.PlaintextSize, expectedVersion, cancellationToken).ConfigureAwait(false);
        return new PassthroughReadStream(handle, entry.PlaintextSize);
    }

    public async Task WriteAsync(string path, ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null)
    {
        await WriteConfirmedCoreAsync(path, source, into: null, createOnly: false, cancellationToken, progress).ConfigureAwait(false);
    }

    public Task<VaultFsItem?> WriteConfirmedAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
        WriteConfirmedCoreAsync(path, source, into, createOnly: false, cancellationToken, progress);

    public Task<VaultFsItem?> WriteConfirmedCreateOnlyAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
        WriteConfirmedCoreAsync(path, source, into, createOnly: true, cancellationToken, progress);

    private async Task<VaultFsItem?> WriteConfirmedCoreAsync(string path, ITransferSource source, DirectoryKey? into, bool createOnly, CancellationToken cancellationToken, Action<long>? progress)
    {
        ArgumentNullException.ThrowIfNull(source);
        var normalized = DriveNameCodec.NormalizePath(path);
        var parent = DriveNameCodec.ParentPath(normalized);
        var expectedParentFolderId = await ResolveExpectedDestinationParentIdAsync(parent, into, cancellationToken).ConfigureAwait(false);

        await using var input = await source.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        await using var counting = new ProgressStream(input, progress);
        var committed = await _backend.PutEntryInternalAsync(
            normalized,
            counting,
            expected: null,
            createOnly,
            source.ModifiedUtc,
            cancellationToken,
            expectedParentFolderId).ConfigureAwait(false);
        await TellAsync(parent).ConfigureAwait(false);
        var committedParent = DriveNameCodec.ParentPath(committed.Path);
        if (!string.Equals(committedParent, parent, StringComparison.OrdinalIgnoreCase))
            await TellAsync(committedParent).ConfigureAwait(false);
        return ToFsItem(committed);
    }

    private async Task<string?> ResolveExpectedDestinationParentIdAsync(string parentPath, DirectoryKey? into, CancellationToken cancellationToken)
    {
        if (into is not { } expected) return null;
        if (await DirectoryKeyAsync(parentPath, cancellationToken).ConfigureAwait(false) != expected)
            throw new DirectoryReplacedException(parentPath);
        return expected.DirectoryId == DirectoryKey.Top
            ? await _backend.ResolveRootIdAsync(cancellationToken).ConfigureAwait(false)
            : expected.DirectoryId;
    }

    public async Task<IReadOnlyList<VaultFsItem>> SearchAsync(string rootFolder, string query, CancellationToken cancellationToken = default) =>
        (await _backend.SearchEntriesAsync(rootFolder, query, cancellationToken).ConfigureAwait(false)).Select(ToFsItem).ToList();

    public void InvalidateSearch(string folder)
    {
        var normalized = DriveNameCodec.NormalizePath(folder);
        if (normalized.Length == 0) _backend.InvalidateAllListings();
        else _backend.InvalidateDirectory(normalized);
    }

    public void InvalidateAllListings() => _backend.InvalidateAllListings();

    public Task WarmTreeAsync(CancellationToken cancellationToken = default) =>
        _backend.WarmTreeAsync(cancellationToken);

    private Task TellAsync(string folder)
    {
        Windows.DokanUsbDriveProvider.InvalidateVaultDirectory(FsId, folder);
        DriveBackendFactory.InvalidateSiblingDirectory(_backend, folder, notifyChanged: true);
        Changed?.Invoke(folder);
        if (_folderChanged is null || !_telling.TryAdd(folder, 0)) return Task.CompletedTask;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _telling.TryRemove(folder, out _);
            try { await _folderChanged(folder).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or OperationCanceledException or ArgumentException or InvalidOperationException)
            {
                Console.Error.WriteLine($"{Windows.AppLog.Redacted(DisplayName)}: Windows Explorer refresh failed for {Windows.AppLog.Redacted(folder)}: {Windows.AppLog.Describe(error)}");
            }
        });
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _backend.RemoteDirectoryChanged -= OnRemoteDirectoryChanged;
        _backend.SiblingDirectoryInvalidated -= OnSiblingDirectoryInvalidated;
        if (_ownsBackend)
            await _backend.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Seekable read-only stream wrapping a <see cref="VaultReadHandle"/>.</summary>
    public sealed class PassthroughReadStream(VaultReadHandle handle, long length) : Stream
    {
        private long _position;
        private int _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                return _position;
            }
            set
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (buffer.Length == 0 || _position >= length) return 0;
            var toRead = (int)Math.Min(buffer.Length, length - _position);
            var read = await handle.ReadAsync(_position, buffer[..toRead], cancellationToken).ConfigureAwait(false);
            _position += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            Task.Run(() => ReadAsync(buffer, offset, count)).GetAwaiter().GetResult();

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0)
                throw new IOException("Attempted to seek before the beginning of the stream.");
            _position = target;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                handle.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class ProgressStream(Stream inner, Action<long>? progress) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.CanSeek ? inner.Position : _read;
            set
            {
                if (!inner.CanSeek) throw new NotSupportedException();
                inner.Position = value;
                _read = value;
            }
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        private int Count(int read) { _read += read; progress?.Invoke(_read); return read; }
        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!inner.CanSeek) throw new NotSupportedException();
            var pos = inner.Seek(offset, origin);
            _read = pos;
            return pos;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
