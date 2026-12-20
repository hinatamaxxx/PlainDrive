using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CryptDrive.Vault;
using CryptDrive.Windows;
using DokanNet;
using Vanara.PInvoke;
using Xunit;
using static Vanara.PInvoke.CldApi;
using DokanFileAccess = DokanNet.FileAccess;

namespace CryptDrive.Tests;

/// <summary>The shared core's regression tests brought over from CryptDrive (C2-2, X-4).</summary>
public sealed class SharedCorePortTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(TestIsolation.Root, "shared-core-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---------------------------------------------------------------- C2-2: FetchPlaceholders partial batch + _failedDirectories clear race

    [Fact]
    public async Task C2_2_fetch_placeholders_records_failed_directory_on_per_entry_and_overall_batch_failures()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "c2-2-fetch")).FullName;
        var entries = Enumerable.Range(0, 70)
            .Select(i => new VaultEntry($"dir/file-{i:D3}.txt", false, 10, DateTime.UtcNow, ObjectId: $"obj-{i}", Revision: $"rev-{i}"))
            .ToList();

        // Case 1: CfExecute returns S_OK overall, but entry #5 inside the 64-entry batch has individual Result = E_FAIL.
        await using var backend1 = new ListingOnlyBackend(entries);
        var fakePlaceholders1 = new FakeMadePlaceholderSystem();
        using var provider1 = new CloudFilesProvider(syncRoot, backend1)
        {
            VaultId = "v-c2-2-1",
            BaselineFile = Path.Combine(_root, "c2-2-1.sync"),
            SyncStateFlushDelay = TimeSpan.Zero,
            Placeholders = fakePlaceholders1,
            ExecutePlaceholderTransferForTesting = (in CF_OPERATION_INFO _, ref CF_OPERATION_PARAMETERS opParams) =>
            {
                var tp = opParams.TransferPlaceholders;
                var stride = Marshal.SizeOf<CF_PLACEHOLDER_CREATE_INFO>();
                var basePtr = (IntPtr)tp.PlaceholderArray;
                var resultOffset = Marshal.OffsetOf<CF_PLACEHOLDER_CREATE_INFO>(nameof(CF_PLACEHOLDER_CREATE_INFO.Result));
                var usnOffset = Marshal.OffsetOf<CF_PLACEHOLDER_CREATE_INFO>(nameof(CF_PLACEHOLDER_CREATE_INFO.CreateUsn));
                for (var i = 0; i < (int)tp.PlaceholderCount; i++)
                {
                    var ptr = IntPtr.Add(basePtr, i * stride);
                    var failedEntry = tp.EntriesProcessed == 0 && i == 5;
                    Marshal.WriteInt32(ptr, (int)resultOffset, (int)(failedEntry ? HRESULT.E_FAIL : HRESULT.S_OK));
                    Marshal.WriteInt64(ptr, (int)usnOffset, failedEntry ? 0L : 100L + i);
                }
                return HRESULT.S_OK;
            }
        };

        await provider1.FetchPlaceholdersForTestingAsync(MakeCallbackInfo(syncRoot, "dir"));

        Assert.Contains("dir", provider1.FailedDirectoriesForTesting, StringComparer.OrdinalIgnoreCase);
        Assert.True(provider1.SyncState.TryGetKnownBaseline("dir/file-000.txt", out var b0) && b0 is not null);
        Assert.True(provider1.SyncState.TryGetKnownBaseline("dir/file-005.txt", out var b5) && b5 is null);
        Assert.True(provider1.SyncState.TryGetKnownBaseline("dir/file-069.txt", out var b69) && b69 is not null);

        // Case 2: Non-last batch fails overall (HRESULT.E_FAIL): only CreateUsn != 0 entries record baselines; last batch also fails overall.
        await using var backend2 = new ListingOnlyBackend(entries);
        var fakePlaceholders2 = new FakeMadePlaceholderSystem();
        var calls = 0;
        using var provider2 = new CloudFilesProvider(syncRoot, backend2)
        {
            VaultId = "v-c2-2-2",
            BaselineFile = Path.Combine(_root, "c2-2-2.sync"),
            SyncStateFlushDelay = TimeSpan.Zero,
            Placeholders = fakePlaceholders2,
            ExecutePlaceholderTransferForTesting = (in CF_OPERATION_INFO _, ref CF_OPERATION_PARAMETERS opParams) =>
            {
                calls++;
                var tp = opParams.TransferPlaceholders;
                if (tp.PlaceholderCount == 0) return HRESULT.S_OK; // catch fallback completion
                var stride = Marshal.SizeOf<CF_PLACEHOLDER_CREATE_INFO>();
                var basePtr = (IntPtr)tp.PlaceholderArray;
                var resultOffset = Marshal.OffsetOf<CF_PLACEHOLDER_CREATE_INFO>(nameof(CF_PLACEHOLDER_CREATE_INFO.Result));
                var usnOffset = Marshal.OffsetOf<CF_PLACEHOLDER_CREATE_INFO>(nameof(CF_PLACEHOLDER_CREATE_INFO.CreateUsn));
                for (var i = 0; i < (int)tp.PlaceholderCount; i++)
                {
                    var ptr = IntPtr.Add(basePtr, i * stride);
                    // On batch 1: entry 0 succeeded with CreateUsn != 0; entry 1 has S_OK but CreateUsn == 0 (must NOT get baseline).
                    Marshal.WriteInt32(ptr, (int)resultOffset, (int)(i <= 1 ? HRESULT.S_OK : HRESULT.E_FAIL));
                    Marshal.WriteInt64(ptr, (int)usnOffset, (tp.EntriesProcessed == 0 && i == 0) ? 777L : 0L);
                }
                return HRESULT.E_FAIL;
            }
        };

        await provider2.FetchPlaceholdersForTestingAsync(MakeCallbackInfo(syncRoot, "dir"));

        Assert.Equal(3, calls); // batch 1 + batch 2 (throws on isLast) + catch error completion
        Assert.Contains("dir", provider2.FailedDirectoriesForTesting, StringComparer.OrdinalIgnoreCase);
        Assert.True(provider2.SyncState.TryGetKnownBaseline("dir/file-000.txt", out var b20) && b20 is not null);
        Assert.True(provider2.SyncState.TryGetKnownBaseline("dir/file-001.txt", out var b21) && b21 is null);
        Assert.True(provider2.SyncState.TryGetKnownBaseline("dir/file-064.txt", out var b264) && b264 is null);

        // Case 3 (D8): Error 363 (0x8007016B) only on batch & per-entry results must NOT be enqueued for every-minute retry.
        await using var backend3 = new ListingOnlyBackend(entries.Take(5).ToList());
        var fakePlaceholders3 = new FakeMadePlaceholderSystem();
        var error363 = new HRESULT(unchecked((int)0x8007016B));
        using var provider3 = new CloudFilesProvider(syncRoot, backend3)
        {
            VaultId = "v-c2-2-3",
            BaselineFile = Path.Combine(_root, "c2-2-3.sync"),
            SyncStateFlushDelay = TimeSpan.Zero,
            Placeholders = fakePlaceholders3,
            ExecutePlaceholderTransferForTesting = (in CF_OPERATION_INFO _, ref CF_OPERATION_PARAMETERS opParams) =>
            {
                var tp = opParams.TransferPlaceholders;
                if (tp.PlaceholderCount == 0) return HRESULT.S_OK;
                var stride = Marshal.SizeOf<CF_PLACEHOLDER_CREATE_INFO>();
                var basePtr = (IntPtr)tp.PlaceholderArray;
                var resultOffset = Marshal.OffsetOf<CF_PLACEHOLDER_CREATE_INFO>(nameof(CF_PLACEHOLDER_CREATE_INFO.Result));
                var usnOffset = Marshal.OffsetOf<CF_PLACEHOLDER_CREATE_INFO>(nameof(CF_PLACEHOLDER_CREATE_INFO.CreateUsn));
                for (var i = 0; i < (int)tp.PlaceholderCount; i++)
                {
                    var ptr = IntPtr.Add(basePtr, i * stride);
                    Marshal.WriteInt32(ptr, (int)resultOffset, (int)error363);
                    Marshal.WriteInt64(ptr, (int)usnOffset, 0L);
                }
                return error363;
            }
        };

        await provider3.FetchPlaceholdersForTestingAsync(MakeCallbackInfo(syncRoot, "dir"));
        Assert.DoesNotContain("dir", provider3.FailedDirectoriesForTesting, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task C2_2_refresh_round_removes_only_snapshotted_failed_directories_preserving_concurrent_additions()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "c2-2-refresh")).FullName;
        Directory.CreateDirectory(Path.Combine(syncRoot, "stale-dir"));
        Directory.CreateDirectory(Path.Combine(syncRoot, "concurrent-dir"));

        var visited = new List<string>();
        await using var backend = new ListingOnlyBackend([], onList: dir => visited.Add(dir));

        CloudFilesProvider? provider = null;
        var feedCall = 0;
        provider = new CloudFilesProvider(syncRoot, backend)
        {
            VaultId = "v-c2-2-race",
            BaselineFile = Path.Combine(_root, "c2-2-race.sync"),
            SyncStateFlushDelay = TimeSpan.Zero,
            ChangedDirectories = _ =>
            {
                var n = Interlocked.Increment(ref feedCall);
                return Task.FromResult<IReadOnlyCollection<string>?>(n == 1 ? null : []);
            },
            AfterFailedDirectoriesSnapshotForTesting = () =>
            {
                if (feedCall == 2)
                    provider!.MarkFailedDirectoryForTesting("concurrent-dir");
            }
        };
        using (provider)
        {
            // Round 1: full look sets _lastFullLookUtc.
            Assert.True(await provider.FirstRefreshAsync());
            visited.Clear();

            // Seed "stale-dir" as failed before Round 2; "concurrent-dir" arrives AFTER snapshot and BEFORE drain.
            provider.MarkFailedDirectoryForTesting("stale-dir");
            Assert.True(await provider.RefreshRoundAsync());

            Assert.Contains("stale-dir", visited, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("stale-dir", provider.FailedDirectoriesForTesting, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("concurrent-dir", provider.FailedDirectoriesForTesting, StringComparer.OrdinalIgnoreCase);

            // Round 3: "concurrent-dir" MUST be reconciled because Round 2 did not wipe it with Clear().
            visited.Clear();
            Assert.True(await provider.RefreshRoundAsync());
            Assert.Contains("concurrent-dir", visited, StringComparer.OrdinalIgnoreCase);
            Assert.Empty(provider.FailedDirectoriesForTesting);
        }
    }

    // ---------------------------------------------------------------- X-4: Dokan >16 MiB Pipe ZeroingMemoryPool

    [Fact]
    public async Task X4_zeroing_memory_pool_wipes_buffers_before_returning_and_matches_shared_max_buffer_size()
    {
        Assert.Equal(MemoryPool<byte>.Shared.MaxBufferSize, ZeroingMemoryPool.Instance.MaxBufferSize);

        using var tracking = new TrackingMemoryPool();
        var zeroing = new ZeroingMemoryPool(tracking);
        Assert.Equal(tracking.MaxBufferSize, zeroing.MaxBufferSize);

        // Direct owner lifecycle: non-zero bytes are wiped before inner.Dispose(), double-dispose is safe, post-dispose throws.
        var owner = zeroing.Rent(4096);
        owner.Memory.Span.Fill(0xA5);
        owner.Dispose();
        owner.Dispose(); // idempotent
        Assert.Throws<ObjectDisposedException>(() => _ = owner.Memory);
        Assert.Equal(1, tracking.RentedCount);
        Assert.Equal(1, tracking.DisposedCount);
        Assert.Equal(0, tracking.NonZeroDisposedCount);

        // Pipe lifecycle: write and consume data across multiple segments, assert every returned segment is zeroed.
        var pipe = new Pipe(new PipeOptions(pool: zeroing, pauseWriterThreshold: 64 * 1024, resumeWriterThreshold: 32 * 1024, useSynchronizationContext: false));
        var payload = new byte[128 * 1024];
        Array.Fill(payload, (byte)0x5C);
        var writerTask = Task.Run(async () =>
        {
            await pipe.Writer.WriteAsync(payload);
            await pipe.Writer.CompleteAsync();
        });
        long totalRead = 0;
        while (true)
        {
            var result = await pipe.Reader.ReadAsync();
            totalRead += result.Buffer.Length;
            pipe.Reader.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted) break;
        }
        await pipe.Reader.CompleteAsync();
        await writerTask;

        Assert.Equal(payload.Length, totalRead);
        Assert.True(tracking.RentedCount > 1);
        Assert.Equal(tracking.RentedCount, tracking.DisposedCount);
        Assert.Equal(0, tracking.NonZeroDisposedCount);
    }

    [Fact]
    public async Task X4_dokan_streaming_write_over_16MiB_zeros_every_returned_pipe_buffer_and_preserves_integrity()
    {
        using var received = new MemoryStream();
        await using var backend = new BlockingStreamingUploadBackend((stream, ct) => stream.CopyToAsync(received, ct));

        using var tracking = new TrackingMemoryPool();
        DokanUsbDriveProvider.PipeBackingPoolForTesting.Value = tracking;
        try
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ZeroPool Vault", cts.Token);

            const int totalLarge = 17 * 1024 * 1024;
            const int chunkSize = 1024 * 1024;
            var info = new FakeDokanFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\secret-stream.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\secret-stream.bin", totalLarge, info));

            using var expectedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunk = new byte[chunkSize];
            for (var i = 0; i < totalLarge / chunkSize; i++)
            {
                Array.Fill(chunk, (byte)((i * 29 + 7) | 1)); // guaranteed non-zero secret plaintext
                expectedHash.AppendData(chunk);
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\secret-stream.bin", chunk, out var written, (long)i * chunkSize, info));
                Assert.Equal(chunkSize, written);
            }
            ops.Cleanup("\\secret-stream.bin", info);
            ops.CloseFile("\\secret-stream.bin", info);

            Assert.True(tracking.RentedCount > 0, "Pipe must rent from ZeroingMemoryPool (never fall back to ArrayPool.Shared).");
            Assert.Equal(tracking.RentedCount, tracking.DisposedCount);
            Assert.Equal(0, tracking.NonZeroDisposedCount);

            var expectedSha = Convert.ToHexString(expectedHash.GetHashAndReset());
            Assert.Equal(totalLarge, received.Length);
            Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(received.ToArray())));
        }
        finally
        {
            DokanUsbDriveProvider.PipeBackingPoolForTesting.Value = null;
        }
    }

    [Fact]
    public async Task X4_dokan_abort_during_active_pipe_read_preserves_reader_ownership_and_zeros_all_segments_on_exit()
    {
        var readerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readerObservedCancel = false;

        await using var backend = new BlockingStreamingUploadBackend(async (stream, ct) =>
        {
            var buf = new byte[64 * 1024];
            var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            Assert.True(n > 0);
            Assert.All(buf.AsSpan(0, n).ToArray(), static b => Assert.Equal((byte)0x5C, b));
            readerEntered.TrySetResult();

            // Hold reader active while WriteSession.Abort() runs on the writer thread.
            await releaseReader.Task.ConfigureAwait(false);
            try
            {
                while (await stream.ReadAsync(buf, ct).ConfigureAwait(false) > 0) { }
            }
            catch (OperationCanceledException)
            {
                readerObservedCancel = true;
                throw;
            }
            ct.ThrowIfCancellationRequested();
        });

        using var tracking = new TrackingMemoryPool();
        DokanUsbDriveProvider.PipeBackingPoolForTesting.Value = tracking;
        try
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "AbortRace Vault", cts.Token);

            const long declaredLarge = 17L * 1024 * 1024;
            var info = new FakeDokanFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\abort-race.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\abort-race.bin", declaredLarge, info));

            var payload = new byte[2 * 1024 * 1024];
            Array.Fill(payload, (byte)0x5C);
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\abort-race.bin", payload, out var written, 0, info));
            Assert.Equal(payload.Length, written);

            await readerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Trigger WriteSession.Poison() -> WriteSession.Abort() via backward seek while upload task is mid-read.
            var seekStatus = ops.WriteFile("\\abort-race.bin", payload.AsSpan(0, 4096).ToArray(), out _, 0, info);
            Assert.Equal(DokanResult.NotImplemented, seekStatus);

            // Single-reader ownership contract: Abort() MUST NOT complete PipeReader (and prematurely zero/return queued
            // segments) while the upload reader task is still active!
            Assert.True(tracking.RentedCount > 0);
            Assert.True(tracking.DisposedCount < tracking.RentedCount,
                $"Abort() must not dispose queued PipeReader segments while upload reader is active (rented={tracking.RentedCount}, disposed={tracking.DisposedCount}).");

            // Release the upload reader; its finally block must complete PipeReader exactly once and zero all segments.
            releaseReader.TrySetResult();
            ops.Cleanup("\\abort-race.bin", info);
            ops.CloseFile("\\abort-race.bin", info);

            Assert.True(readerObservedCancel);
            Assert.Equal(tracking.RentedCount, tracking.DisposedCount);
            Assert.Equal(0, tracking.NonZeroDisposedCount);
        }
        finally
        {
            releaseReader.TrySetResult();
            DokanUsbDriveProvider.PipeBackingPoolForTesting.Value = null;
        }
    }

    private static CF_CALLBACK_INFO MakeCallbackInfo(string syncRoot, string relativeDirectory)
    {
        var rootWithoutDrive = syncRoot.Length >= 2 && syncRoot[1] == ':' ? syncRoot[2..] : syncRoot;
        var norm = string.IsNullOrEmpty(relativeDirectory)
            ? rootWithoutDrive
            : rootWithoutDrive.TrimEnd('\\') + "\\" + relativeDirectory.Replace('/', '\\');
        return new CF_CALLBACK_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_CALLBACK_INFO>(),
            NormalizedPath = norm
        };
    }

    private sealed class ListingOnlyBackend(IReadOnlyList<VaultEntry> entries, Action<string>? onList = null) : IVaultBackend
    {
        public VaultIndex Index { get; } = new();
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string relativeDirectory, CancellationToken cancellationToken = default)
        {
            onList?.Invoke(relativeDirectory);
            return Task.FromResult(entries);
        }
        public Task<VaultEntry?> CurrentFileAsync(string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<VaultEntry?>(null);
        public Task ReadFileAsync(string relativePath, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ReadRangeAsync(string relativePath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PutFileAsync(string relativePath, Stream plaintext, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddDirectoryAsync(string relativePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> MoveAsync(string oldRelativePath, string newRelativePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeMadePlaceholderSystem : IPlaceholderSystem
    {
        public LocalEvidence Evidence(string path) => new(LocalKind.Unknown);
        public LocalEvidence? MadeEvidence(string path, VaultEntry entry) => new(LocalKind.NoData, FileId: "fid:" + entry.Path);
        public string? FileId(string path) => null;
        public void Create(string parent, VaultEntry entry) { }
        public bool TakeVault(string path, VaultEntry entry, LocalEvidence expected) => false;
    }

    private sealed class TrackingMemoryPool : MemoryPool<byte>
    {
        private int _rented;
        private int _disposed;
        private int _nonZeroDisposed;

        public int RentedCount => Volatile.Read(ref _rented);
        public int DisposedCount => Volatile.Read(ref _disposed);
        public int NonZeroDisposedCount => Volatile.Read(ref _nonZeroDisposed);

        public override int MaxBufferSize => Shared.MaxBufferSize;

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            var size = minBufferSize <= 0 ? 4096 : minBufferSize;
            Interlocked.Increment(ref _rented);
            return new TrackingOwner(this, new byte[size]);
        }

        protected override void Dispose(bool disposing) { }

        private sealed class TrackingOwner(TrackingMemoryPool pool, byte[] buffer) : IMemoryOwner<byte>
        {
            private int _disposed;
            public Memory<byte> Memory => buffer;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                var hasNonZero = false;
                for (var i = 0; i < buffer.Length; i++)
                {
                    if (buffer[i] != 0) { hasNonZero = true; break; }
                }
                if (hasNonZero) Interlocked.Increment(ref pool._nonZeroDisposed);
                Interlocked.Increment(ref pool._disposed);
            }
        }
    }

    private sealed class FakeDokanFileInfo : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache { get; set; }
        public bool PagingIo { get; set; }
        public int ProcessId { get; set; } = Environment.ProcessId;
        public bool SynchronousIo { get; set; } = true;
        public bool WriteToEndOfFile { get; set; }
        public System.Security.Principal.WindowsIdentity GetRequestor() => System.Security.Principal.WindowsIdentity.GetCurrent();
        public bool TryResetTimeout(int milliseconds) => true;
    }

    /// <summary>Custom IVaultStorage wrapper that delegates to LocalVaultStorage except DeleteEmptyDirectoryAsync returns false for .c9s containers (simulating custom storage fallback in DeleteDirectoryMarkerNodeAsync).</summary>
    private sealed class BlockingStreamingUploadBackend(Func<Stream, CancellationToken, Task> onPut) : IVaultBackend
    {
        public VaultIndex Index { get; } = new();
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string relativeDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VaultEntry>>([]);
        public Task<VaultEntry?> CurrentFileAsync(string relativePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<VaultEntry?>(null);
        public Task ReadFileAsync(string relativePath, Stream destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<int> ReadRangeAsync(string relativePath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task PutFileAsync(string relativePath, Stream plaintext, CancellationToken cancellationToken = default) =>
            onPut(plaintext, cancellationToken);
        public async Task<VaultEntry?> PutVersionEntryAsync(string relativePath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc = null, CancellationToken cancellationToken = default)
        {
            await onPut(plaintext, cancellationToken).ConfigureAwait(false);
            return new VaultEntry(relativePath, false, 0, modifiedUtc ?? DateTime.UtcNow, ObjectId: "obj", Revision: "rev");
        }
        public Task AddDirectoryAsync(string relativePath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> MoveAsync(string oldRelativePath, string newRelativePath, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
