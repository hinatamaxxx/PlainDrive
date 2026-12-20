using CryptDrive.Vault;

namespace CryptDrive.Tests;

/// <summary>
/// Read sessions of the tests' own storages (<see cref="IStorageReadSession"/>, contract C).
/// </summary>
internal static class TestReadSessions
{
    /// <summary>
    /// A file of a folder of this PC read the way a cloud file is (Google Drive by its id): every range is a request of
    /// its own (<paramref name="read"/> sees each), the file is not held open between them, and its revision names its
    /// content as long as it lasts (its id, length and time). For the stores of the tests that stand for a cloud.
    /// </summary>
    public static Task<IStorageReadSession> FolderFile(string root, string path, string? expectedRevision,
        Func<long, Memory<byte>, CancellationToken, Func<Task<int>>, Task<int>>? read = null)
    {
        var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        var info = new FileInfo(full);
        if (!info.Exists) throw new FileNotFoundException(path);
        var identity = CryptDrive.Windows.FileHandles.IdentityOf(full, directory: false)?.ToString() ?? full;
        var revision = $"{identity}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        if (expectedRevision is not null && expectedRevision != revision) throw new StorageFileChangedException(path);
        return Task.FromResult<IStorageReadSession>(new FolderFileSession(full, path, identity, revision, info.Length, read));
    }

    private sealed class FolderFileSession(string full, string path, string objectId, string revision, long length,
        Func<long, Memory<byte>, CancellationToken, Func<Task<int>>, Task<int>>? read) : IStorageReadSession
    {
        public string ObjectId => objectId;
        public string Revision => revision;
        public bool Shareable => true;
        public long Length => length;

        public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken, Action<int>? received = null)
        {
            if (offset >= length || destination.Length == 0) return 0;
            destination = destination[..(int)Math.Min(destination.Length, length - offset)];
            async Task<int> Now()
            {
                using var handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
                if (RandomAccess.GetLength(handle) != length) throw new StorageFileChangedException(path);
                var total = 0;
                while (total < destination.Length)
                {
                    var got = await RandomAccess.ReadAsync(handle, destination[total..], offset + total, cancellationToken);
                    if (got == 0) throw new StorageFileChangedException(path);
                    total += got;
                }
                received?.Invoke(total);
                return total;
            }
            return read is null ? await Now() : await read(offset, destination, cancellationToken, Now);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A session that counts what is read through another one.</summary>
    public static IStorageReadSession Counted(IStorageReadSession inner, Action<int> counted) => new CountedSession(inner, counted);

    private sealed class CountedSession(IStorageReadSession inner, Action<int> counted) : IStorageReadSession
    {
        public string ObjectId => inner.ObjectId;
        public string Revision => inner.Revision;
        public bool Shareable => inner.Shareable;
        public long Length => inner.Length;

        public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken, Action<int>? received = null)
        {
            var read = await inner.ReadAtAsync(offset, destination, cancellationToken, received);
            counted(read);
            return read;
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>A session over bytes in memory (the content a store held when it was opened).</summary>
    public static IStorageReadSession Bytes(string objectId, string revision, byte[] content) => new BytesSession(objectId, revision, content);

    private sealed class BytesSession(string objectId, string revision, byte[] content) : IStorageReadSession
    {
        public string ObjectId => objectId;
        public string Revision => revision;
        public bool Shareable => true;
        public long Length => content.Length;

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken, Action<int>? received = null)
        {
            var count = (int)Math.Max(0, Math.Min(destination.Length, content.Length - offset));
            content.AsSpan((int)Math.Min(offset, content.Length), count).CopyTo(destination.Span);
            received?.Invoke(count);
            return ValueTask.FromResult(count);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
