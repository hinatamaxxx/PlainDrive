using System.Security.Cryptography;
using System.Text;
using CryptDrive.Explorer;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Regression tests for the ported v1.1.3 chaos-resilience fixes in PlainDrive:
/// - <see cref="OpenedFiles.ExtractAsync"/> filename safety, canonical folder containment, and pre-1601 timestamp resilience
/// - <see cref="SyncState.IsCorruptPayload"/> handling of <c>ERROR_INVALID_PARAMETER</c> (<c>0x57</c>/<c>0x80070057</c>) on truncated DPAPI payloads
/// - <see cref="TransferQueue.SaturatingAdd"/> 64-bit byte total saturation and monotonic post-file progress in <see cref="TransferQueue.SaveToPc"/>
/// - <see cref="LocalVaultStorage"/> and <see cref="LocalFolderPassthroughBackend"/> pre-1601 <c>SetLastWriteTimeUtc</c> guards
/// </summary>
public sealed class ChaosResiliencePortTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PlainDriveChaosResilienceTests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"..\escape.txt")]
    [InlineData("../escape.txt")]
    [InlineData("sub/escape.txt")]
    [InlineData(@"sub\escape.txt")]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    [InlineData("bad:stream.txt")]
    [InlineData("spoof\u202Etxt.exe")]
    [InlineData("trailing.")]
    public async Task OpenedFiles_ExtractAsync_rejects_unsafe_names_before_creating_files(string unsafeName)
    {
        var vaultId = "vlt-unsafe-" + Guid.NewGuid().ToString("N")[..8];
        var windowId = "win-unsafe-" + Guid.NewGuid().ToString("N")[..8];
        var ownerRoot = Path.Combine(OpenedFiles.Folder, windowId);
        var fs = new DictFs(vaultId, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [unsafeName] = Encoding.UTF8.GetBytes("payload")
        });
        var item = new VaultFsItem(unsafeName, unsafeName, false, 7, DateTime.UtcNow);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => OpenedFiles.ExtractAsync(fs, item, windowId));
            Assert.False(Directory.Exists(ownerRoot));
        }
        finally
        {
            OpenedFiles.CleanUp(windowId);
        }
    }

    [Fact]
    public async Task OpenedFiles_ExtractAsync_survives_pre_1601_and_max_timestamps_and_applies_valid_timestamp()
    {
        var vaultId = "vlt-ts-" + Guid.NewGuid().ToString("N")[..8];
        var windowId = "win-ts-" + Guid.NewGuid().ToString("N")[..8];
        var payload = Encoding.UTF8.GetBytes("chaos-timestamp-body");
        var fs = new DictFs(vaultId, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ancient.txt"] = payload,
            ["min.txt"] = payload,
            ["max.txt"] = payload,
            ["normal.txt"] = payload
        });
        try
        {
            var ancient = await OpenedFiles.ExtractAsync(fs, new VaultFsItem("ancient.txt", "ancient.txt", false, payload.Length, new DateTime(1500, 1, 1, 0, 0, 0, DateTimeKind.Utc)), windowId);
            Assert.True(File.Exists(ancient));
            Assert.Equal(payload, await File.ReadAllBytesAsync(ancient));
            Assert.True((File.GetAttributes(ancient) & FileAttributes.ReadOnly) != 0);

            var minTime = await OpenedFiles.ExtractAsync(fs, new VaultFsItem("min.txt", "min.txt", false, payload.Length, DateTime.MinValue), windowId);
            Assert.True(File.Exists(minTime));
            Assert.Equal(payload, await File.ReadAllBytesAsync(minTime));

            var maxTime = await OpenedFiles.ExtractAsync(fs, new VaultFsItem("max.txt", "max.txt", false, payload.Length, DateTime.MaxValue), windowId);
            Assert.True(File.Exists(maxTime));
            Assert.Equal(payload, await File.ReadAllBytesAsync(maxTime));

            var targetUtc = new DateTime(2024, 6, 15, 12, 30, 45, DateTimeKind.Utc);
            var normal = await OpenedFiles.ExtractAsync(fs, new VaultFsItem("normal.txt", "normal.txt", false, payload.Length, targetUtc), windowId);
            Assert.True(File.Exists(normal));
            Assert.Equal(targetUtc, File.GetLastWriteTimeUtc(normal));
        }
        finally
        {
            OpenedFiles.CleanUp(windowId);
        }
    }

    [Fact]
    public void SyncState_IsCorruptPayload_treats_ERROR_INVALID_PARAMETER_as_permanent_and_preserves_transient_dpapi_errors()
    {
        Directory.CreateDirectory(_root);
        var nonEmpty = Path.Combine(_root, "non-empty.sync");
        File.WriteAllBytes(nonEmpty, [0x01, 0x02, 0x03, 0x04]);
        var empty = Path.Combine(_root, "empty.sync");
        File.WriteAllBytes(empty, []);

        Assert.True(SyncState.IsCorruptPayload(nonEmpty, new CryptographicException(0x0000000D)));
        Assert.True(SyncState.IsCorruptPayload(nonEmpty, new CryptographicException(unchecked((int)0x8007000D))));
        Assert.True(SyncState.IsCorruptPayload(nonEmpty, new CryptographicException(0x00000057)));
        Assert.True(SyncState.IsCorruptPayload(nonEmpty, new CryptographicException(unchecked((int)0x80070057))));

        // Transient DPAPI keyset / key state errors on a non-empty file must NOT be misclassified as permanently corrupt.
        Assert.False(SyncState.IsCorruptPayload(nonEmpty, new CryptographicException(unchecked((int)0x8009000B))));
        Assert.False(SyncState.IsCorruptPayload(nonEmpty, new CryptographicException(unchecked((int)0x80090016))));
        // Zero-length file is always permanently corrupt.
        Assert.True(SyncState.IsCorruptPayload(empty, new CryptographicException(unchecked((int)0x8009000B))));
    }

    [Fact]
    public void SyncState_with_bsod_truncated_dpapi_payload_stays_unread_and_never_overwrites_file()
    {
        var syncRoot = Path.Combine(_root, "sync-root");
        Directory.CreateDirectory(syncRoot);
        var vaultId = "vlt-trunc-" + Guid.NewGuid().ToString("N")[..8];
        var stateFile = SyncState.FileFor(syncRoot, vaultId);
        Directory.CreateDirectory(Path.GetDirectoryName(stateFile)!);
        var truncated = new byte[] { 0x01, 0x00, 0x00, 0x00 };
        File.WriteAllBytes(stateFile, truncated);
        try
        {
            using var state = new SyncState(stateFile, vaultId, flushDelay: TimeSpan.Zero);
            Assert.Equal(RecordRead.Unread, state.State);

            state.SetBaseline("doc.txt", new SyncBaseline(vaultId, "id-1", "rev-1", null, 12, null));
            state.Flush();

            Assert.Equal(RecordRead.Unread, state.State);
            Assert.Equal(truncated, File.ReadAllBytes(stateFile));
        }
        finally
        {
            if (File.Exists(stateFile)) File.Delete(stateFile);
        }
    }

    [Fact]
    public void TransferQueue_SaturatingAdd_clamps_negatives_and_saturates_at_long_MaxValue()
    {
        Assert.Equal(30L, TransferQueue.SaturatingAdd(10L, 20L));
        Assert.Equal(long.MaxValue, TransferQueue.SaturatingAdd(long.MaxValue, 1L));
        Assert.Equal(long.MaxValue, TransferQueue.SaturatingAdd(long.MaxValue - 5L, 10L));
        Assert.Equal(long.MaxValue, TransferQueue.SaturatingAdd((long.MaxValue / 2) + 10L, (long.MaxValue / 2) + 10L));
        Assert.Equal(15L, TransferQueue.SaturatingAdd(-10L, 15L));
        Assert.Equal(15L, TransferQueue.SaturatingAdd(15L, -10L));
        Assert.Equal(0L, TransferQueue.SaturatingAdd(-5L, -5L));
    }

    [Fact]
    public async Task SaveToPc_handles_64bit_byte_total_saturation_without_overflow_and_reports_monotonic_progress()
    {
        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        var previousProbe = FreeSpaceChecks.LocalFreeBytesForTesting;
        try
        {
            var queue = new TransferQueue(dispatcher!);

            // 1. Two files whose declared sizes exceed long.MaxValue must saturate instead of throwing OverflowException.
            var hugeDest = Path.Combine(_root, "save-huge");
            Directory.CreateDirectory(hugeDest);
            FreeSpaceChecks.LocalFreeBytesForTesting = _ => 1024L;
            var hugeFs = new DictFs("vlt-huge", new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));
            var halfPlus = (long.MaxValue / 2) + 4096L;
            var hugeJob = dispatcher!.Invoke(() => queue.SaveToPc(hugeFs,
            [
                new VaultFsItem("a.bin", "a.bin", false, halfPlus, DateTime.UtcNow),
                new VaultFsItem("b.bin", "b.bin", false, halfPlus, DateTime.UtcNow)
            ], hugeDest));
            await hugeJob.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Failed, hugeJob.State);
            Assert.DoesNotContain("Overflow", hugeJob.Detail, StringComparison.OrdinalIgnoreCase);

            // 2. Monotonic progress when File 1 has stale item.Size = 0 (smaller than actual bytes read) + pre-1601 timestamp.
            FreeSpaceChecks.LocalFreeBytesForTesting = _ => 1L << 40;
            var monoDest = Path.Combine(_root, "save-mono");
            Directory.CreateDirectory(monoDest);
            var firstBytes = new byte[64 * 1024];
            Random.Shared.NextBytes(firstBytes);
            var secondBytes = new byte[32 * 1024];
            Random.Shared.NextBytes(secondBytes);
            var monoFs = new DictFs("vlt-mono", new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["first.bin"] = firstBytes,
                ["second.bin"] = secondBytes
            });

            var observed = new List<TransferProgress>();
            var monoJob = dispatcher.Invoke(() =>
            {
                var job = queue.SaveToPc(monoFs,
                [
                    new VaultFsItem("first.bin", "first.bin", false, 0, new DateTime(1500, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                    new VaultFsItem("second.bin", "second.bin", false, secondBytes.Length, new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc))
                ], monoDest);
                job.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(TransferJob.Progress) && job.Progress is { } p)
                        lock (observed) observed.Add(p);
                };
                return job;
            });
            await monoJob.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, monoJob.State);
            Assert.Equal(firstBytes, await File.ReadAllBytesAsync(Path.Combine(monoDest, "first.bin")));
            Assert.Equal(secondBytes, await File.ReadAllBytesAsync(Path.Combine(monoDest, "second.bin")));

            List<TransferProgress> snapshots;
            lock (observed) snapshots = [.. observed];
            Assert.NotEmpty(snapshots);
            long previousDone = 0;
            foreach (var snap in snapshots)
            {
                Assert.True(snap.BytesDone >= previousDone, $"BytesDone regressed from {previousDone} to {snap.BytesDone}.");
                Assert.True(snap.BytesDone <= snap.BytesTotal, $"BytesDone ({snap.BytesDone}) exceeded BytesTotal ({snap.BytesTotal}).");
                previousDone = snap.BytesDone;
            }
            Assert.Equal(firstBytes.Length + secondBytes.Length, snapshots[^1].BytesDone);
            Assert.Equal(2, snapshots[^1].ItemsDone);
        }
        finally
        {
            FreeSpaceChecks.LocalFreeBytesForTesting = previousProbe;
            dispatcher!.InvokeShutdown();
        }
    }

    [Fact]
    public async Task LocalVaultStorage_and_LocalFolderPassthroughBackend_guard_pre_1601_SetLastWriteTimeUtc()
    {
        var pre1601 = new DateTime(1500, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var validUtc = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var payload = Encoding.UTF8.GetBytes("local-timestamp-guard");

        // 1. LocalVaultStorage
        var localStorageRoot = Path.Combine(_root, "local-storage");
        Directory.CreateDirectory(localStorageRoot);
        using (var storage = new LocalVaultStorage(localStorageRoot))
        {
            await storage.WriteAsync("a.bin", payload.Length, pre1601, s => s.WriteAsync(payload).AsTask(), CancellationToken.None);
            var entry = storage.Find("a.bin");
            Assert.NotNull(entry);
            Assert.Equal(payload, storage.ReadAllBytes("a.bin"));

            var touchPre = await storage.MutateAsync(StorageTarget.Of("a.bin", entry!), new StorageMutation.SetModifiedTime(pre1601), CancellationToken.None);
            Assert.Equal(MutationOutcome.Applied, touchPre.Outcome);

            var touchValid = await storage.MutateAsync(StorageTarget.Of("a.bin", touchPre.Entry!), new StorageMutation.SetModifiedTime(validUtc), CancellationToken.None);
            Assert.Equal(MutationOutcome.Applied, touchValid.Outcome);
            Assert.Equal(validUtc, File.GetLastWriteTimeUtc(Path.Combine(localStorageRoot, "a.bin")));
        }

        // 2. LocalFolderPassthroughBackend
        var passthroughRoot = Path.Combine(_root, "local-passthrough");
        Directory.CreateDirectory(passthroughRoot);
        await using (var backend = new LocalFolderPassthroughBackend(passthroughRoot))
        {
            using (var ms = new MemoryStream(payload))
                await backend.PutVersionAsync("b.bin", ms, expected: null, modifiedUtc: pre1601, CancellationToken.None);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(passthroughRoot, "b.bin")));

            var touchedPre = await backend.SetModifiedTimeAsync("b.bin", pre1601);
            Assert.NotNull(touchedPre);

            var touchedMax = await backend.SetModifiedTimeAsync("b.bin", DateTime.MaxValue);
            Assert.NotNull(touchedMax);

            var touchedValid = await backend.SetModifiedTimeAsync("b.bin", validUtc);
            Assert.NotNull(touchedValid);
            Assert.Equal(validUtc, File.GetLastWriteTimeUtc(Path.Combine(passthroughRoot, "b.bin")));
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private sealed class DictFs(string fsId, Dictionary<string, byte[]> files) : IVaultFileSystem
    {
        public string FsId => fsId;
        public string DisplayName => "DictFs";
        public event Action<string>? Changed { add { } remove { } }
        public Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VaultFsItem>>([]);
        public Task<VaultFsItem?> FindAsync(string target, CancellationToken cancellationToken = default) => Task.FromResult<VaultFsItem?>(null);
        public Task CreateFolderAsync(string target, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string target, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Stream> OpenReadAsync(string target, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(files.TryGetValue(target, out var data) ? data : [], writable: false));
        public Task WriteAsync(string target, ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
