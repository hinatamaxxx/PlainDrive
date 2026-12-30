using CryptDrive.Explorer;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using DokanNet;
using static Vanara.PInvoke.CldApi;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using Vanara.PInvoke;
using Xunit;
using DokanFileAccess = DokanNet.FileAccess;
using FileAccess = System.IO.FileAccess;

namespace CryptDrive.Tests;

// ---------------------------------------------------------------- ChaosResiliencePortTests.cs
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
    public void SyncState_consecutive_parent_ward_moves_are_not_dropped_during_unread_compression()
    {
        // 1) Pure RecordOpInto + ApplyOp verification: Move("a/b", "a") twice shifts "a/b/b/x.txt" -> "a/b/x.txt" -> "a/x.txt".
        var baseline = new SyncBaseline("v-move", "obj-1", "rev-1", "AA", 10, "f1");
        var log = new List<SyncState.PendingOp>();
        var parentWard = new SyncState.PendingOp(SyncState.PendingOpKind.Move, "a/b", TargetPath: "a");
        SyncState.RecordOpInto(log, in parentWard);
        SyncState.RecordOpInto(log, in parentWard);
        Assert.Equal(2, log.Count);

        var baselines = new Dictionary<string, SyncBaseline>(StringComparer.OrdinalIgnoreCase) { ["a/b/b/x.txt"] = baseline };
        var copies = new Dictionary<string, KeptCopy>(StringComparer.OrdinalIgnoreCase);
        foreach (var op in log)
            SyncState.ApplyOp(baselines, copies, in op);
        Assert.True(baselines.ContainsKey("a/x.txt"));
        Assert.False(baselines.ContainsKey("a/b/x.txt"));
        Assert.False(baselines.ContainsKey("a/b/b/x.txt"));

        // Child-ward overlap Move("a", "a/b") twice is also preserved, while disjoint Move("x", "y") twice deduplicates to 1.
        var childLog = new List<SyncState.PendingOp>();
        var childWard = new SyncState.PendingOp(SyncState.PendingOpKind.Move, "a", TargetPath: "a/b");
        SyncState.RecordOpInto(childLog, in childWard);
        SyncState.RecordOpInto(childLog, in childWard);
        Assert.Equal(2, childLog.Count);

        var disjointLog = new List<SyncState.PendingOp>();
        var disjoint = new SyncState.PendingOp(SyncState.PendingOpKind.Move, "x", TargetPath: "y");
        SyncState.RecordOpInto(disjointLog, in disjoint);
        SyncState.RecordOpInto(disjointLog, in disjoint);
        Assert.Single(disjointLog);

        // 2) End-to-end SyncState file-lock Unread -> double Move("a/b", "a") -> unlock -> Flush replay.
        Directory.CreateDirectory(_root);
        var syncFile = Path.Combine(_root, "move-parent-ward.sync");
        using (var init = new SyncState(syncFile, "v-move", flushDelay: TimeSpan.Zero))
            init.SetBaseline("a/b/b/x.txt", baseline, flushNow: true);

        using (var locker = new FileStream(syncFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var unread = new SyncState(syncFile, "v-move", flushDelay: TimeSpan.FromHours(1));
            Assert.Equal(RecordRead.Unread, unread.State);
            unread.Move("a/b", "a", flushNow: false);
            unread.Move("a/b", "a", flushNow: false);
            Assert.Equal(2, unread.PendingCount);

            locker.Dispose();
            unread.Flush();
            Assert.Equal(RecordRead.Read, unread.State);
            Assert.True(unread.TryGetKnownBaseline("a/x.txt", out var moved));
            Assert.Equal("obj-1", moved?.RemoteId);
            Assert.True(unread.TryGetKnownBaseline("a/b/x.txt", out var mid));
            Assert.Null(mid);
            Assert.True(unread.TryGetKnownBaseline("a/b/b/x.txt", out var orig));
            Assert.Null(orig);
        }
    }

    [Fact]
    public async Task LocalDeletedAsync_failure_records_failed_directory_and_activity()
    {
        var folder = Path.Combine(_root, "local-deleted-fail");
        var sub = Path.Combine(folder, "Docs");
        Directory.CreateDirectory(sub);
        var file = Path.Combine(sub, "note.txt");
        File.WriteAllText(file, "payload");

        var vault = new FailingDeleteVault("Docs/note.txt");
        var activity = new ActivityLog();
        using var provider = new CloudFilesProvider(folder, vault)
        {
            VaultId = "v-del-fail",
            BaselineFile = Path.Combine(_root, "del-fail.sync"),
            SyncStateFlushDelay = TimeSpan.Zero,
            Activity = activity
        };
        provider.SyncState.SetBaseline("Docs/note.txt", new SyncBaseline("v-del-fail", "obj-1", "rev-1", null, 7, null), flushNow: true);

        File.Delete(file);
        await provider.LocalDeletedAsync(file);

        Assert.Contains("Docs", provider.FailedDirectoriesForTesting);
        var failed = Assert.Single(activity.Snapshot(), r => r.Kind == CryptDrive.Upload.ActivityKind.Failed);
        Assert.Equal("v-del-fail", failed.VaultId);
        Assert.Equal("Docs/note.txt", failed.Path);
        Assert.Equal("Docs", failed.Folder);
        Assert.False(failed.IsDirectory);
        Assert.False(string.IsNullOrWhiteSpace(failed.ErrorMessage));
    }

    private sealed class FailingDeleteVault(string targetPath) : IVaultBackend
    {
        private readonly VaultEntry _entry = new(targetPath, false, 7, DateTimeOffset.UtcNow, "rev-1", "obj-1");
        public VaultIndex Index { get; } = new();
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VaultEntry>>([]);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => throw new IOException("simulated remote delete failure");
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> ReplaceAsync(string sourcePath, string targetPath, string? expectedVersion, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<VaultEntry?>(string.Equals(vaultPath, _entry.Path, StringComparison.OrdinalIgnoreCase) ? _entry : null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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

// ---------------------------------------------------------------- CloudCallbackPathTests.cs
public sealed class CloudCallbackPathTests
{
    [Theory]
    [InlineData(@"X:\Cryptomator", @"\Cryptomator", "")]
    [InlineData(@"X:\Cryptomator", @"\Cryptomator\docs\note.txt", "docs/note.txt")]
    [InlineData(@"C:\Users\test\Vault", @"\Users\test\Vault\note.txt", "note.txt")]
    public void ConvertsVolumeRelativeCallbackPaths(string syncRoot, string pathOnVolume, string expected)
    {
        Assert.Equal(expected, CloudCallbackPath.RelativePath(syncRoot, pathOnVolume));
    }

    [Fact]
    public void RejectsPathsOutsideTheSyncRoot()
    {
        Assert.Throws<IOException>(() => CloudCallbackPath.RelativePath(@"X:\Cryptomator", @"\Other\note.txt"));
    }

    [Theory]
    [InlineData(@"\Users\test\Vault\a\note.txt", true)]
    [InlineData(@"\$Recycle.Bin\S-1-5-21-1\$R60LPY2.txt", false)]
    [InlineData(@"\Users\test\Vault2\note.txt", false)]
    public void AMoveToTheRecycleBinLeavesTheSyncRoot(string target, bool inside) =>
        Assert.Equal(inside, CloudCallbackPath.IsInside(@"C:\Users\test\Vault", target));
}

// ---------------------------------------------------------------- CloudHydrationPolicyTests.cs
public sealed class CloudHydrationPolicyTests
{
    [Theory]
    [InlineData(@"C:\Windows\System32\SearchIndexer.exe", null)]
    [InlineData(@"\Device\HarddiskVolume3\Windows\System32\SearchProtocolHost.exe", "\"C:\\Windows\\system32\\SearchProtocolHost.exe\"")]
    [InlineData(@"C:\Windows\System32\searchfilterhost.exe", null)]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\MsMpEng.exe", null)]
    [InlineData(@"C:\Program Files\Windows Defender\MpCmdRun.exe", null)]
    [InlineData(@"C:\Windows\System32\prevhost.exe", null)]
    public void BlocksKnownBackgroundIndexersAndScannersOnImplicitHydration(string imagePath, string? commandLine)
    {
        Assert.True(CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicitHydration: false));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\dllhost.exe", @"/Processid:{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}")]
    [InlineData(@"\Device\HarddiskVolume3\Windows\System32\dllhost.exe", @"/Processid:{3eb3c877-1f16-487c-9050-104dbcd66683}")]
    [InlineData(@"C:\Windows\System32\DLLHOST.EXE", @"/Processid:{9AA2F32D-362A-42D9-9328-24A483E2CCC3}")]
    public void BlocksDllHostThumbnailAndPropertyHostsOnImplicitHydration(string imagePath, string commandLine)
    {
        Assert.True(CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicitHydration: false));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\dllhost.exe", null)]
    [InlineData(@"C:\Windows\System32\dllhost.exe", @"/Processid:{00000000-0000-0000-0000-000000000000}")]
    [InlineData(@"C:\Windows\System32\notepad.exe", null)]
    [InlineData(@"C:\Program Files\VideoLAN\VLC\vlc.exe", null)]
    [InlineData(@"C:\Windows\explorer.exe", null)]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", null)]
    [InlineData("UNKNOWN", null)]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void AllowsNormalApplicationsAndUnknownProcesses(string? imagePath, string? commandLine)
    {
        Assert.False(CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicitHydration: false));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\SearchIndexer.exe", null)]
    [InlineData(@"C:\Windows\System32\dllhost.exe", @"/Processid:{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\MsMpEng.exe", null)]
    public void NeverBlocksExplicitHydrationRequests(string imagePath, string? commandLine)
    {
        Assert.False(CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicitHydration: true));
    }
}

// ---------------------------------------------------------------- CloudSyncRefinementsTests.cs
/// <summary>
/// Unit tests for cloud-sync refinements and audit fixes:
/// - <see cref="TransientSyncFiles"/> exclusion in <see cref="CloudFilesProvider"/> and OS metadata skip in <see cref="VaultFilesInUse"/>
/// - <see cref="VaultFilesInUse"/> transient handle retry (150ms x 2)
/// - P1-1: <see cref="CloudFilesProvider.IsActivelyMovingData"/> excludes deferred <c>_retryUploads</c> from sleep/shutdown guards
/// - P2-1: <see cref="OpenedFiles.FindInUseForVault"/> exact vault-relative path and folder-prefix matching
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class CloudSyncRefinementsTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "cloud-ref-" + Guid.NewGuid().ToString("N")[..8]);

    public CloudSyncRefinementsTests()
    {
        Directory.CreateDirectory(_root);
        Loc.SetForTesting(Loc.Source);
    }

    public void Dispose()
    {
        VaultFilesInUse.TransientRetryDelayMs = 150;
        TransferPowerGuard.ExecutionStateSinkForTesting = null;
        AppSettings.PathForTesting.Value = null;
        Loc.SetForTesting(Loc.Source);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    // ---------------------------------------------------------------- Enhancement 1: TransientSyncFiles

    [Fact]
    public async Task Transient_and_OS_metadata_files_are_ignored_on_upload_and_preserved_on_sync_while_rename_to_final_uploads()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "sync")).FullName;
        var backendDir = Directory.CreateDirectory(Path.Combine(_root, "backend")).FullName;
        await using var vault = new CryptDrive.Vault.LocalFolderPassthroughBackend(backendDir);
        using var provider = new CloudFilesProvider(syncRoot, vault)
        {
            VaultId = "vlt-transient",
            BaselineFile = Path.Combine(_root, "transient.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };

        string[] ignoredNames =
        [
            "desktop.ini",
            "Thumbs.db",
            "ehthumbs.db",
            ".DS_Store",
            "~$doc.docx",
            ".~lock.file#",
            "a.tmp",
            "b.temp",
            "video.mp4.crdownload",
            "archive.zip.part",
            "item.partial"
        ];

        foreach (var name in ignoredNames)
        {
            Assert.True(TransientSyncFiles.IsIgnoredForCloudSync(name), $"Expected ignored: {name}");
            var fullPath = Path.Combine(syncRoot, name);
            File.WriteAllText(fullPath, "temp-payload");
            await provider.LocalCreatedAsync(new FileSystemEventArgs(WatcherChangeTypes.Created, syncRoot, name));
            await provider.UploadWhenReadyAsync(fullPath);
        }

        // None of the ignored files were uploaded to the vault.
        Assert.Empty(Directory.GetFileSystemEntries(backendDir));

        // Remote directory reconciliation must NOT delete local transient files from disk.
        Assert.True(await provider.FirstRefreshAsync());
        foreach (var name in ignoredNames)
            Assert.True(File.Exists(Path.Combine(syncRoot, name)), $"Transient local file must stay on disk: {name}");

        // Renaming a completed browser download (video.mp4.crdownload -> video.mp4) uploads cleanly!
        var crdownload = Path.Combine(syncRoot, "video.mp4.crdownload");
        var finalVideo = Path.Combine(syncRoot, "video.mp4");
        File.Move(crdownload, finalVideo);
        await provider.LocalRenamedAsync(new RenamedEventArgs(WatcherChangeTypes.Renamed, syncRoot, "video.mp4", "video.mp4.crdownload"));

        Assert.True(File.Exists(Path.Combine(backendDir, "video.mp4")));
        Assert.Equal("temp-payload", File.ReadAllText(Path.Combine(backendDir, "video.mp4")));
        Assert.False(File.Exists(Path.Combine(backendDir, "video.mp4.crdownload")));
    }

    [Fact]
    public void HasUnsentFiles_ignores_transient_and_OS_metadata_files_until_a_real_unsent_file_exists()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "unsent-transient")).FullName;
        var subDir = Directory.CreateDirectory(Path.Combine(syncRoot, "docs")).FullName;

        File.WriteAllText(Path.Combine(syncRoot, "desktop.ini"), "[.ShellClassInfo]");
        File.WriteAllText(Path.Combine(syncRoot, "Thumbs.db"), "thumbs");
        File.WriteAllText(Path.Combine(subDir, "~$doc.docx"), "owner");
        File.WriteAllText(Path.Combine(subDir, "scratch.tmp"), "tmp");

        Assert.False(CloudFilesProvider.HasUnsentFiles(syncRoot, []));

        // Once a real unsent file is added, HasUnsentFiles detects it immediately.
        File.WriteAllText(Path.Combine(subDir, "notes.txt"), "hello");
        Assert.True(CloudFilesProvider.HasUnsentFiles(syncRoot, []));
    }

    [Fact]
    public void VaultFilesInUse_skips_OS_shell_metadata_but_still_blocks_active_Office_or_download_files()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "meta-check")).FullName;
        var desktopIni = Path.Combine(dir, "desktop.ini");
        var thumbsDb = Path.Combine(dir, "Thumbs.db");
        var officeLock = Path.Combine(dir, "~$doc.docx");
        var crdownload = Path.Combine(dir, "video.mp4.crdownload");
        File.WriteAllText(desktopIni, "[.ShellClassInfo]");
        File.WriteAllText(thumbsDb, "thumbs");
        File.WriteAllText(officeLock, "owner");
        File.WriteAllText(crdownload, "downloading");

        VaultFilesInUse.TransientRetryDelayMs = 5;

        // Open handles on desktop.ini & Thumbs.db MUST be ignored by VaultFilesInUse.
        using (new FileStream(desktopIni, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        using (new FileStream(thumbsDb, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            Assert.Null(VaultFilesInUse.FindInFile(desktopIni));
            Assert.Null(VaultFilesInUse.FindInFile(thumbsDb));
            Assert.Null(VaultFilesInUse.FindInDirectory(dir, []));
        }

        // Open handle on ~$doc.docx MUST still block vault lock/operations.
        using (new FileStream(officeLock, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var found = VaultFilesInUse.FindInDirectory(dir, []);
            Assert.NotNull(found);
            Assert.Equal("~$doc.docx", found!.Value.FileName);
        }

        // Open handle on video.mp4.crdownload MUST still block vault lock/operations.
        using (new FileStream(crdownload, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var found = VaultFilesInUse.FindInDirectory(dir, []);
            Assert.NotNull(found);
            Assert.Equal("video.mp4.crdownload", found!.Value.FileName);
        }
    }

    // ---------------------------------------------------------------- Enhancement 2: Transient Handle Retry (150ms x 2)

    [Fact]
    public async Task VaultFilesInUse_retries_transient_locks_and_blocks_persistent_locks()
    {
        var file = Path.Combine(_root, "retry-target.bin");
        File.WriteAllText(file, "payload");
        VaultFilesInUse.TransientRetryDelayMs = 150;

        // 1) Brief lock released within ~80 ms (< 200 ms) settles during retry -> NOT reported in use.
        var handle = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var releaser = Task.Run(async () =>
        {
            await Task.Delay(80);
            handle.Dispose();
        });
        try
        {
            Assert.False(VaultFilesInUse.IsFileInUse(file));
        }
        finally
        {
            await releaser;
        }

        // 2) Continuously held lock still reports in use after retries.
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.True(VaultFilesInUse.IsFileInUse(file));
        }
    }

    // ---------------------------------------------------------------- P1-1: IsActivelyMovingData excludes _retryUploads

    [Fact]
    public async Task P1_1_Deferred_retryUploads_does_not_activate_sleep_or_shutdown_guards()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "p1-sync")).FullName;
        var doc = Path.Combine(syncRoot, "notes.docx");
        File.WriteAllText(doc, "draft");
        var backendDir = Directory.CreateDirectory(Path.Combine(_root, "p1-backend")).FullName;
        await using var vault = new CryptDrive.Vault.LocalFolderPassthroughBackend(backendDir);
        using var provider = new CloudFilesProvider(syncRoot, vault)
        {
            VaultId = "vlt-p1",
            BaselineFile = Path.Combine(_root, "p1.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };

        // Hold file open for writing (simulating Word keeping a document open) -> UploadWhenReadyAsync defers to _retryUploads.
        using (new FileStream(doc, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            await provider.UploadWhenReadyAsync(doc);

            Assert.True(provider.IsTransferring);
            Assert.False(provider.IsActivelyMovingData);

            AppSettings.PathForTesting.Value = Path.Combine(_root, "p1-settings.json");
            new AppSettings().Save();

            WindowPagesTests.OnSta(() =>
            {
                var powerCalls = new List<uint>();
                TransferPowerGuard.ExecutionStateSinkForTesting = powerCalls.Add;
                var win = new CryptDriveWindow(_ => provider, () => [provider]) { AllowClose = true };
                try
                {
                    Assert.False(win.HasRunningUnpausedTransfers);
                    Assert.False(win.HasUnfinishedTransfers);

                    using var powerGuard = new TransferPowerGuard(Dispatcher.CurrentDispatcher, powerCalls.Add);
                    powerGuard.Update(win.HasRunningUnpausedTransfers);
                    Assert.False(powerGuard.IsPreventingSleep);
                    Assert.Empty(powerCalls);

                    var shutdownReasons = new List<IntPtr>();
                    using var shutdownGuard = new TransferShutdownGuard(
                        () => win.HasUnfinishedTransfers,
                        () => false,
                        () => [new IntPtr(0x3003)],
                        () => { },
                        (h, _) => { shutdownReasons.Add(h); return true; },
                        _ => true);
                    shutdownGuard.Update();
                    Assert.False(shutdownGuard.IsBlocking);
                    Assert.Empty(shutdownReasons);
                }
                finally { win.Close(); }
            });
        }
    }

    // ---------------------------------------------------------------- P2-1: OpenedFiles path & folder-prefix matching

    [Fact]
    public async Task P2_1_OpenedFiles_blocks_matching_path_and_parent_folder_without_blocking_same_name_sibling()
    {
        var vaultId = "vlt-p2-" + Guid.NewGuid().ToString("N")[..8];
        var windowId = "win-p2-" + Guid.NewGuid().ToString("N")[..8];
        var fs = new SingleItemFs(vaultId, "B/report.pdf", Encoding.UTF8.GetBytes("pdf-content"));
        var item = new VaultFsItem("B/report.pdf", "report.pdf", false, 11, DateTime.UtcNow);
        var vault = new VaultProfile { Id = vaultId, Name = "TempVault", SyncFolder = "" };

        VaultFilesInUse.TransientRetryDelayMs = 5;
        string? extracted = null;
        try
        {
            extracted = await OpenedFiles.ExtractAsync(fs, item, windowId);
            using (new FileStream(extracted, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                // Exact path "B/report.pdf" is blocked.
                var exact = VaultFilesInUse.FindInVaultTarget(vault, "B/report.pdf");
                Assert.NotNull(exact);
                Assert.Equal("report.pdf", exact!.Value.FileName);

                // Parent folder "B" is blocked.
                var folder = VaultFilesInUse.FindInVaultTarget(vault, "B");
                Assert.NotNull(folder);
                Assert.Equal("report.pdf", folder!.Value.FileName);

                // Whole-vault check is blocked.
                Assert.NotNull(VaultFilesInUse.FindInVault(vault));

                // Same-named file in another folder "A/report.pdf" and prefix-similar folder "B2" are NOT blocked!
                Assert.Null(VaultFilesInUse.FindInVaultTarget(vault, "A/report.pdf"));
                Assert.Null(VaultFilesInUse.FindInVaultTarget(vault, "B2"));
            }

            // Once closed, nothing is blocked.
            Assert.Null(VaultFilesInUse.FindInVaultTarget(vault, "B/report.pdf"));
            Assert.Null(VaultFilesInUse.FindInVaultTarget(vault, "B"));
        }
        finally
        {
            OpenedFiles.CleanUp(windowId);
            if (extracted is not null && File.Exists(extracted))
            {
                try { File.SetAttributes(extracted, FileAttributes.Normal); File.Delete(extracted); }
                catch (IOException) { }
            }
        }
    }

    private sealed class SingleItemFs(string fsId, string path, byte[] data) : IVaultFileSystem
    {
        public string FsId => fsId;
        public string DisplayName => "SingleItem";
        public event Action<string>? Changed { add { } remove { } }
        public Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VaultFsItem>>([]);
        public Task<VaultFsItem?> FindAsync(string target, CancellationToken cancellationToken = default) => Task.FromResult<VaultFsItem?>(null);
        public Task CreateFolderAsync(string target, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string target, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Stream> OpenReadAsync(string target, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(string.Equals(target, path, StringComparison.OrdinalIgnoreCase) ? data : [], writable: false));
        public Task WriteAsync(string target, ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

// ---------------------------------------------------------------- KeptInSyncTests.cs
/// <summary>
/// Locking a vault unregisters its Explorer folder, and Windows turns the placeholders kept on this PC (files opened or
/// kept here, in the vault) into plain files. Live check, 2026-12-02: taking the locked vault off this PC was then
/// refused ("未送信のファイルがあります"), and the next unlock sent an 87 MB video again. What was in sync at the lock is
/// noted first, and those files, unchanged, are not "unsent".
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class KeptInSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "kept-in-sync", Guid.NewGuid().ToString("N"));
    private string Vault => Path.Combine(_root, "E2E検証保管庫_改");

    public KeptInSyncTests()
    {
        Directory.CreateDirectory(Vault);
        LockedExplorerFolder.MarkFolderForTesting = Path.Combine(_root, "marks");
    }

    public void Dispose()
    {
        LockedExplorerFolder.MarkFolderForTesting = null;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string File(string relative, string text)
    {
        var full = Path.Combine(Vault, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, text);
        return full;
    }

    /// <summary>The files as placeholders kept here (a reparse point with its data here), in sync but "made.txt".</summary>
    private void Lock(params string[] notInSync) =>
        LockedExplorerFolder.RecordKeptInSync(Vault, "test",
            isInSync: path => !notInSync.Contains(Path.GetFileName(path)),
            attributesOf: info => info is DirectoryInfo ? info.Attributes : info.Attributes | FileAttributes.ReparsePoint);

    [Fact]
    public void FilesThatWereInTheVaultAtTheLockAreNotUnsent()
    {
        File("魔女の宅急便 (1989).sample600+480f.mkv", "video");
        File("テスト動画/copy.mkv", "video");
        File("made.txt", "changed here, not sent");
        Lock("made.txt");

        var kept = LockedExplorerFolder.KeptInSync(Vault);
        Assert.Equal(2, kept.Count);
        Assert.Contains("テスト動画/copy.mkv", kept.Keys);
        Assert.DoesNotContain("made.txt", kept.Keys);

        // Unlocked again later, the placeholders are plain files now: only the one never sent counts.
        Assert.True(CloudFilesProvider.HasUnsentFiles(Vault, []));
        System.IO.File.Delete(Path.Combine(Vault, "made.txt"));
        Assert.False(CloudFilesProvider.HasUnsentFiles(Vault, []));
    }

    [Fact]
    public void AFileChangedOrMadeAfterTheLockIsStillUnsent()
    {
        var video = File("video.mkv", "video");
        Lock();
        Assert.False(CloudFilesProvider.HasUnsentFiles(Vault, []));
        Assert.True(LockedExplorerFolder.WasKeptInSync(LockedExplorerFolder.KeptInSync(Vault), Vault, new FileInfo(video)));

        System.IO.File.WriteAllText(video, "video, edited while locked");
        Assert.False(LockedExplorerFolder.WasKeptInSync(LockedExplorerFolder.KeptInSync(Vault), Vault, new FileInfo(video)));
        Assert.True(CloudFilesProvider.HasUnsentFiles(Vault, []));

        System.IO.File.WriteAllText(video, "video");
        System.IO.File.SetLastWriteTimeUtc(video, DateTime.UtcNow.AddHours(1));
        Assert.True(CloudFilesProvider.HasUnsentFiles(Vault, []));
        File("new.txt", "made while locked");
        Assert.True(CloudFilesProvider.HasUnsentFiles(Vault, []));
    }

    /// <summary>The note holds the names of the vault's files: it goes with the lock's mark (shown again, or the folder deleted).</summary>
    [Fact]
    public void TheNoteGoesWithTheMark()
    {
        File("video.mkv", "video");
        Lock();
        Assert.Single(LockedExplorerFolder.KeptInSync(Vault));
        LockedExplorerFolder.TakeHiddenMark(Vault);
        Assert.Empty(LockedExplorerFolder.KeptInSync(Vault));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "marks"), "*.in-sync.txt"));
    }

    /// <summary>
    /// Live check 2026-12-05: the folder shown again (unlocked) keeps the note, and a lock that comes before a kept file
    /// was made a placeholder again (a plain file still, as the first lock left it) notes it again with what the first
    /// lock noted (its SHA-256 too). A file changed since, or made since, is not noted for it; a placeholder in sync now is
    /// noted as before.
    /// </summary>
    [Fact]
    public void ALockBeforeTheKeptFilesWerePlaceholdersAgainKeepsThemNoted()
    {
        var video = File("video.mkv", "the vault's video");
        var edited = File("edited.txt", "as noted");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("the vault's video"u8));
        Lock();
        Assert.Equal(sha, LockedExplorerFolder.KeptInSync(Vault)["video.mkv"].Sha256);
        // Shown again: the mark goes, the note stays.
        LockedExplorerFolder.TakeHiddenMark(Vault, keepKeptNote: true);
        Assert.True(LockedExplorerFolder.HasKeptNote(Vault));

        // Locked again before they were placeholders again (plain files now, as Windows left them).
        System.IO.File.WriteAllText(edited, "changed since, a size of its own");
        var made = File("made.txt", "made while unlocked");
        var inSync = File("placeholder.txt", "a placeholder in sync now");
        LockedExplorerFolder.RecordKeptInSync(Vault, "test", isInSync: path => path == inSync,
            attributesOf: info => info is FileInfo { Name: "placeholder.txt" } ? info.Attributes | FileAttributes.ReparsePoint : info.Attributes);
        var kept = LockedExplorerFolder.KeptInSync(Vault);
        Assert.Equal(["placeholder.txt", "video.mkv"], kept.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(sha, kept["video.mkv"].Sha256);
        Assert.True(LockedExplorerFolder.WasKeptInSync(kept, Vault, new FileInfo(video)));
        Assert.False(LockedExplorerFolder.WasKeptInSync(kept, Vault, new FileInfo(made)));
        // (unchanged, it is not unsent; the edited file and the new one are)
        System.IO.File.Delete(edited);
        System.IO.File.Delete(made);
        Assert.False(CloudFilesProvider.HasUnsentFiles(Vault, []));
    }

    /// <summary>
    /// While the folder is shown, the note keeps only the files it names that are still plain files as noted: one made a
    /// placeholder again, one changed and one gone leave it, and it goes once none is left. After the provider has begun
    /// to stop (the lock's own note comes next), nothing is written.
    /// </summary>
    [Fact]
    public void TheNoteIsPrunedOnceItsFilesArePlaceholdersAgain()
    {
        var placeholder = File("a.txt", "made a placeholder again");
        var waiting = File("b.txt", "still being checked");
        var gone = File("c.txt", "deleted since");
        var changed = File("d.txt", "changed since");
        Lock();
        Assert.Equal(4, LockedExplorerFolder.KeptInSync(Vault).Count);
        System.IO.File.Delete(gone);
        System.IO.File.WriteAllText(changed, "changed since, and longer");
        Func<FileInfo, FileAttributes> attributes = info => info.FullName == placeholder ? info.Attributes | FileAttributes.ReparsePoint : info.Attributes;

        // (the provider stopping: nothing written)
        using (var stopped = new CancellationTokenSource())
        {
            stopped.Cancel();
            Assert.False(LockedExplorerFolder.PruneKeptInSync(Vault, stop: stopped.Token, attributesOf: attributes));
            Assert.Equal(4, LockedExplorerFolder.KeptInSync(Vault).Count);
        }
        Assert.True(LockedExplorerFolder.PruneKeptInSync(Vault, attributesOf: attributes));
        Assert.Equal(["b.txt"], LockedExplorerFolder.KeptInSync(Vault).Keys.ToArray());
        Assert.NotNull(LockedExplorerFolder.KeptInSync(Vault)["b.txt"].Sha256);

        System.IO.File.WriteAllText(waiting, "made a placeholder, and edited");
        Assert.False(LockedExplorerFolder.PruneKeptInSync(Vault, attributesOf: attributes));
        Assert.False(LockedExplorerFolder.HasKeptNote(Vault));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "marks"), "*.in-sync.txt"));
    }

    [Fact]
    public void NothingNotedMeansEveryPlainFileIsUnsent()
    {
        File("a.txt", "a");
        Assert.Empty(LockedExplorerFolder.KeptInSync(Vault));
        Assert.True(CloudFilesProvider.HasUnsentFiles(Vault, []));
    }

    /// <summary>
    /// Neon H-04 (final audit, first half): a file kept since the lock, edited with its size and time put back (an edit
    /// within the same tick), is not taken for the vault's by the list a removal works from: its bytes are compared with
    /// the SHA-256 the lock's note recorded, not its size and time alone.
    /// </summary>
    [Fact]
    public void AnEditThatKeptItsSizeAndTimeIsNotTakenForTheVaultsFile()
    {
        var doc = File("doc.txt", "ABCD");
        Lock();
        Assert.Single(CloudFilesProvider.InSyncFiles(Vault, []));
        var time = System.IO.File.GetLastWriteTimeUtc(doc);
        System.IO.File.WriteAllText(doc, "WXYZ");
        System.IO.File.SetLastWriteTimeUtc(doc, time);
        Assert.True(LockedExplorerFolder.WasKeptInSync(LockedExplorerFolder.KeptInSync(Vault), Vault, new FileInfo(doc)));
        Assert.Empty(CloudFilesProvider.InSyncFiles(Vault, []));
    }
}

// ---------------------------------------------------------------- LockedExplorerFolderTests.cs
/// <summary>
/// A locked vault leaves Windows Explorer: its entry leaves the navigation pane, and the cloud-only placeholders of its
/// folder (names whose data is not on this PC) go, while anything with data on this PC stays, byte for byte. All in
/// folders of the tests' own (never a vault folder of this PC).
/// </summary>
// (the marks' folder is shared with KeptInSyncTests: not side by side)
[Collection(LanguageCollection.Name)]
public sealed class LockedExplorerFolderTests : IDisposable
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes Pinned = (FileAttributes)0x00080000;
    private readonly string _root = Path.Combine(TestIsolation.Root, "locked-explorer", Guid.NewGuid().ToString("N"));

    public LockedExplorerFolderTests() => Directory.CreateDirectory(_root);

    /// <summary>
    /// Placeholders cannot be made without a registered sync root: here files and folders whose names end in ".cloud"
    /// stand for cloud-only ones (a reparse point recalled on access, or a folder never opened), everything else is as
    /// Windows says.
    /// </summary>
    private static FileAttributes Simulated(FileSystemInfo info)
    {
        var attributes = info.Attributes;
        if (!info.Name.Contains(".cloud", StringComparison.Ordinal)) return attributes;
        // (a folder never opened is marked RECALL_ON_DATA_ACCESS and OFFLINE, as Windows marks a Cloud Files folder: never
        // RECALL_ON_OPEN, which the product tested up to Wave 3, Fable R-1)
        return info is DirectoryInfo
            ? attributes | FileAttributes.ReparsePoint | RecallOnDataAccess | FileAttributes.Offline
            : attributes | FileAttributes.ReparsePoint | RecallOnDataAccess | (info.Name.Contains("pinned", StringComparison.Ordinal) ? Pinned : 0);
    }

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void OnlyCloudOnlyPlaceholdersAndFoldersLeftEmptyGoAndEveryFileWithDataStays()
    {
        var vault = Path.Combine(_root, "Vault");
        Directory.CreateDirectory(vault);
        Write(@"Vault\top.cloud.txt", "");
        Write(@"Vault\Docs\a.cloud.pdf", "");
        Write(@"Vault\Docs\pinned.cloud.docx", "");
        var kept = Write(@"Vault\Docs\kept.txt", "kept on this PC");
        var made = Write(@"Vault\made here.txt", "made while locked, not sent yet");
        var hidden = Write(@"Vault\Photos\2026\desktop.ini", "[.ShellClassInfo]");
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        var readOnly = Write(@"Vault\Code\.git\objects\ab", "git object");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        Write(@"Vault\Music\Album\track.cloud.flac", "");
        Directory.CreateDirectory(Path.Combine(vault, "Empty", "Inside"));
        Directory.CreateDirectory(Path.Combine(vault, "Never opened.cloud"));
        // A link (junction or symbolic link) is never followed nor removed; what it points at stays.
        var outside = Path.Combine(_root, "Outside");
        var outsideFile = Path.Combine(outside, "x.cloud.txt");
        Directory.CreateDirectory(outside);
        File.WriteAllText(outsideFile, "not the vault's");
        var link = Path.Combine(vault, "Link");
        var hasLink = false;
        try { Directory.CreateSymbolicLink(link, outside); hasLink = true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        var result = LockedExplorerFolder.RemoveCloudOnlyPlaceholders(vault, Simulated);

        Assert.False(File.Exists(Path.Combine(vault, "top.cloud.txt")));
        Assert.False(File.Exists(Path.Combine(vault, @"Docs\a.cloud.pdf")));
        Assert.False(File.Exists(Path.Combine(vault, @"Docs\pinned.cloud.docx")));
        Assert.False(Directory.Exists(Path.Combine(vault, "Music")));
        Assert.False(Directory.Exists(Path.Combine(vault, "Empty")));
        Assert.False(Directory.Exists(Path.Combine(vault, "Never opened.cloud")));
        Assert.Equal("kept on this PC", File.ReadAllText(kept));
        Assert.Equal("made while locked, not sent yet", File.ReadAllText(made));
        Assert.Equal("[.ShellClassInfo]", File.ReadAllText(hidden));
        Assert.Equal("git object", File.ReadAllText(readOnly));
        Assert.True((File.GetAttributes(readOnly) & FileAttributes.ReadOnly) != 0);
        if (hasLink) Assert.True(Directory.Exists(link));
        Assert.Equal("not the vault's", File.ReadAllText(outsideFile));
        Assert.True(Directory.Exists(vault));
        Assert.False(result.FolderRemoved);
        Assert.Equal(4, result.FilesRemoved);
        Assert.Equal(4 + (hasLink ? 1 : 0), result.Kept);
    }

    [Fact]
    public void AFolderWithNothingOfThisPcGoesAndIsMadeAgainWhenUnlocked()
    {
        var vault = Path.Combine(_root, "Only cloud");
        Write(@"Only cloud\a.cloud.txt", "");
        Write(@"Only cloud\Sub\b.cloud.txt", "");

        var result = LockedExplorerFolder.RemoveCloudOnlyPlaceholders(vault, Simulated);

        Assert.True(result.FolderRemoved);
        Assert.False(Directory.Exists(vault));
        // Unlocked again: the bridge makes the folder and goes on at once (it never waits for a folder removed while locked).
        Assert.True(LockedExplorerFolder.PrepareForUnlock(vault));
        Assert.True(Directory.Exists(vault));
        // A drive that is not there (a virtual disk not mounted yet) is waited for, and nothing is made.
        var missingDrive = Enumerable.Range('D', 23).Select(letter => $"{(char)letter}:\\").FirstOrDefault(drive => !Directory.Exists(drive));
        if (missingDrive is not null) Assert.False(LockedExplorerFolder.PrepareForUnlock(Path.Combine(missingDrive, "CryptDrive", "Vault")));
    }

    [Fact]
    public void PlainFilesAreNeverTakenForPlaceholders()
    {
        // Without a cloud reparse point nothing is cloud-only, offline or not.
        Assert.False(LockedExplorerFolder.IsCloudOnlyFile(FileAttributes.Archive));
        Assert.False(LockedExplorerFolder.IsCloudOnlyFile(FileAttributes.Offline));
        Assert.False(LockedExplorerFolder.IsCloudOnlyFile(RecallOnDataAccess));
        Assert.False(LockedExplorerFolder.IsCloudOnlyFile(FileAttributes.ReparsePoint));
        Assert.False(LockedExplorerFolder.IsCloudOnlyFile(FileAttributes.Directory | FileAttributes.ReparsePoint | RecallOnDataAccess));
        Assert.True(LockedExplorerFolder.IsCloudOnlyFile(FileAttributes.ReparsePoint | RecallOnDataAccess));
        Assert.True(LockedExplorerFolder.IsCloudOnlyFile(FileAttributes.ReparsePoint | FileAttributes.Offline));

        // Real files under the tests' folder, as Windows reports them: all stay.
        var vault = Path.Combine(_root, "Plain");
        var files = new[] { Write(@"Plain\a.txt", "a"), Write(@"Plain\Sub\b.bin", "b") };
        File.SetAttributes(files[1], FileAttributes.Offline);
        var result = LockedExplorerFolder.RemoveCloudOnlyPlaceholders(vault);
        Assert.All(files, file => Assert.True(File.Exists(file)));
        Assert.Equal(0, result.FilesRemoved);
        Assert.False(result.FolderRemoved);
        // A drive's root, or a folder that is not there: nothing done.
        Assert.False(LockedExplorerFolder.RemoveCloudOnlyPlaceholders(Path.GetPathRoot(_root)!).FolderRemoved);
        Assert.False(LockedExplorerFolder.RemoveCloudOnlyPlaceholders(Path.Combine(_root, "missing")).FolderRemoved);
    }

    /// <summary>
    /// Runs against Windows' real Cloud Files API (<c>cldapi.dll</c>) automatically on Windows 10/11 inside an isolated
    /// <c>%TEMP%</c> sync root (always unregisters via <see cref="ShellSyncRootRegistration.Unregister"/> in <c>finally</c>).
    /// </summary>
    [Fact]
    public async Task LockingAndUnlockingWithWindowsCloudFiles()
    {
        Assert.True(
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
            && File.Exists(Path.Combine(Environment.SystemDirectory, "cldapi.dll"))
            && !string.Equals(Environment.GetEnvironmentVariable("CRYPTDRIVE_CLOUD_FILES_TESTS"), "0", StringComparison.Ordinal),
            "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        var syncRoot = Path.Combine(Path.GetTempPath(), "CryptDriveLockTest-" + Guid.NewGuid().ToString("N")[..8], "Vault");
        LockedExplorerFolder.MarkFolderForTesting = Path.Combine(_root, "marks");
        var vault = new FakeVault();
        vault.Add("top.txt", "top");
        vault.AddDirectory("Docs");
        vault.Add("Docs/a.txt", "kept: the data of a");
        vault.Add("Docs/b.txt", "bbb");
        vault.AddDirectory("Empty");
        try
        {
            using (var provider = new CloudFilesProvider(syncRoot, vault) { DisplayName = "CryptDrive lock test" })
            {
                provider.Start();
                Assert.True(ShellSyncRootRegistration.IsRegistered(syncRoot));
                // (the root's names are made by the provider's first look at the vault, a moment after it starts: Windows does
                // not ask the provider for its own process's listing)
                for (var wait = 0; wait < 150 && Names(syncRoot).Length < 3; wait++) await Task.Delay(100);
                Assert.Equal(["Docs", "Empty", "top.txt"], Names(syncRoot));
                // (opened as Explorer would, from another process: Windows does not ask the provider for its own process)
                Assert.Equal(["a.txt", "b.txt"], NamesSeenByAnotherProcess(Path.Combine(syncRoot, "Docs")));
                // "Always keep on this device" on a: its data comes to this PC.
                var a = Path.Combine(syncRoot, "Docs", "a.txt");
                for (var attempt = 0; ; attempt++)
                {
                    try { provider.Pin("Docs/a.txt"); break; }
                    catch (System.ComponentModel.Win32Exception) when (attempt < 15) { await Task.Delay(100); }
                }
                for (var wait = 0; wait < 100 && (File.GetAttributes(a) & RecallOnDataAccess) != 0; wait++) await Task.Delay(100);
                Assert.Equal(0, (int)(File.GetAttributes(a) & RecallOnDataAccess));
                Assert.NotEqual(0, (int)(File.GetAttributes(Path.Combine(syncRoot, "top.txt")) & RecallOnDataAccess));
            }
            // Locked (the provider has disconnected): out of Explorer, and only what has data here stays.
            var result = LockedExplorerFolder.HideWhileLocked(syncRoot, "CryptDrive lock test");
            Assert.NotNull(result);
            Assert.False(ShellSyncRootRegistration.IsRegistered(syncRoot));
            Assert.Equal(["Docs"], Names(syncRoot));
            // Out of Explorer, the folder is a plain one: a file can be saved in it while locked (sent when unlocked).
            File.WriteAllText(Path.Combine(syncRoot, "made while locked.txt"), "new");
            Assert.Equal(["Docs", "made while locked.txt"], Names(syncRoot));
            Assert.Equal(["a.txt"], Names(Path.Combine(syncRoot, "Docs")));
            Assert.Equal("kept: the data of a", File.ReadAllText(Path.Combine(syncRoot, "Docs", "a.txt")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(syncRoot, "made while locked.txt")));

            // Unlocked again: registered, every name back, the kept file as it was (and still kept), the new file sent.
            Assert.True(LockedExplorerFolder.PrepareForUnlock(syncRoot));
            using (var provider = new CloudFilesProvider(syncRoot, vault) { DisplayName = "CryptDrive lock test" })
            {
                provider.Start();
                Assert.True(ShellSyncRootRegistration.IsRegistered(syncRoot));
                for (var wait = 0; wait < 150 && (Names(syncRoot).Length < 4 || Names(Path.Combine(syncRoot, "Docs")).Length < 2 || !vault.Has("made while locked.txt")); wait++) await Task.Delay(100);
                Assert.Equal(["Docs", "Empty", "made while locked.txt", "top.txt"], Names(syncRoot));
                Assert.Equal(["a.txt", "b.txt"], Names(Path.Combine(syncRoot, "Docs")));
                var a = Path.Combine(syncRoot, "Docs", "a.txt");
                Assert.Equal(0, (int)(File.GetAttributes(a) & RecallOnDataAccess));
                Assert.NotEqual(0, (int)(File.GetAttributes(a) & Pinned));
                Assert.Equal("kept: the data of a", File.ReadAllText(a));
                Assert.True(vault.Has("made while locked.txt"));
                Assert.Equal(0, vault.Deletes);
            }
            // Removed as when the app ends locked: nothing left of the test in Explorer.
            LockedExplorerFolder.HideWhileLocked(syncRoot, "CryptDrive lock test");
            Assert.False(ShellSyncRootRegistration.IsRegistered(syncRoot));
        }
        finally
        {
            LockedExplorerFolder.MarkFolderForTesting = null;
            try { if (ShellSyncRootRegistration.IsRegistered(syncRoot)) ShellSyncRootRegistration.Unregister(syncRoot); }
            catch (COMException) { }
            try { Directory.Delete(Path.GetDirectoryName(syncRoot)!, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task DehydratedCloudPlaceholder_LastWriteTimeTouch_RecoversInSyncAndCleansOnLock()
    {
        Assert.True(
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
            && File.Exists(Path.Combine(Environment.SystemDirectory, "cldapi.dll"))
            && !string.Equals(Environment.GetEnvironmentVariable("CRYPTDRIVE_CLOUD_FILES_TESTS"), "0", StringComparison.Ordinal),
            "Windows Cloud Files API (cldapi.dll) is required to run real CFAPI tests.");
        var syncRoot = Path.Combine(Path.GetTempPath(), "PlainDriveTouchTest-" + Guid.NewGuid().ToString("N")[..8], "Drive");
        LockedExplorerFolder.MarkFolderForTesting = Path.Combine(_root, "marks-touch");
        var vault = new FakeVault();
        vault.Add("cloud-doc.txt", "cloud-payload-content");
        try
        {
            var stub = Path.Combine(syncRoot, "cloud-doc.txt");
            using (var provider = new CloudFilesProvider(syncRoot, vault) { DisplayName = "PlainDrive touch test", VaultId = "v-med2" })
            {
                provider.Start();
                for (var wait = 0; wait < 150 && (!File.Exists(stub) || !CloudFilesProvider.IsInSyncPlaceholder(stub)); wait++)
                    await Task.Delay(100);
                Assert.True(File.Exists(stub));
                Assert.NotEqual(0, (int)(File.GetAttributes(stub) & RecallOnDataAccess));
                Assert.True(CloudFilesProvider.IsInSyncPlaceholder(stub));

                File.SetLastWriteTimeUtc(stub, DateTime.UtcNow.AddMinutes(-5));
                for (var w = 0; w < 20 && CloudFilesProvider.HasUnsentFiles(syncRoot, [], "v-med2"); w++)
                    await Task.Delay(100);
                Assert.False(
                    CloudFilesProvider.HasUnsentFiles(syncRoot, [], "v-med2"),
                    $"Immediate HasUnsentFiles=true after touch (attrs={File.GetAttributes(stub)}, inSync={CloudFilesProvider.IsInSyncPlaceholder(stub)})");
                for (var wait = 0; wait < 200 && !CloudFilesProvider.IsInSyncPlaceholder(stub); wait++)
                {
                    if (wait is 40 or 100 or 160)
                        await provider.UploadWhenReadyAsync(stub);
                    await Task.Delay(100);
                }
                Assert.True(CloudFilesProvider.IsInSyncPlaceholder(stub), "Dehydrated placeholder must recover IN_SYNC after LastWriteTime touch.");
                for (var w = 0; w < 20 && CloudFilesProvider.HasUnsentFiles(syncRoot, [], "v-med2"); w++)
                    await Task.Delay(100);
                Assert.False(
                    CloudFilesProvider.HasUnsentFiles(syncRoot, [], "v-med2"),
                    $"Post-recovery HasUnsentFiles=true (attrs={File.GetAttributes(stub)}, inSync={CloudFilesProvider.IsInSyncPlaceholder(stub)})");

                File.SetLastWriteTimeUtc(stub, DateTime.UtcNow.AddMinutes(-10));
            }

            for (var w = 0; w < 20 && CloudFilesProvider.HasUnsentFiles(syncRoot, [], "v-med2"); w++)
                await Task.Delay(100);
            Assert.False(
                CloudFilesProvider.HasUnsentFiles(syncRoot, [], "v-med2"),
                $"Post-dispose HasUnsentFiles=true (attrs={File.GetAttributes(stub)}, inSync={CloudFilesProvider.IsInSyncPlaceholder(stub)})");
            var result = LockedExplorerFolder.HideWhileLocked(syncRoot, "PlainDrive touch test", "v-med2");
            Assert.NotNull(result);
            Assert.False(File.Exists(stub), "0-byte dehydrated placeholder with touched LastWriteTime must be removed on lock/disconnect.");
            Assert.Equal(0, vault.Deletes);
        }
        finally
        {
            LockedExplorerFolder.MarkFolderForTesting = null;
            try { if (ShellSyncRootRegistration.IsRegistered(syncRoot)) ShellSyncRootRegistration.Unregister(syncRoot); }
            catch (COMException) { }
            try { Directory.Delete(Path.GetDirectoryName(syncRoot)!, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Opus F-2 Real-OS Windows 11 CFAPI regression: verifies on a real Cloud Files sync root that
    /// (a) non-recursive <c>Directory.Delete(dir, false)</c> throws <see cref="IOException"/> and preserves both local &amp; cloud items,
    /// (b) recursive <c>Directory.Delete(dir, true)</c> (<c>rd /s</c>) succeeds and deletes children and parent cleanly in FIFO order, and
    /// (c) moving a non-empty folder containing an online-only placeholder outside the sync root hydrates children with intact bytes and removes the folder from the cloud.
    /// </summary>
    [Fact]
    public async Task OpusF2_RealCloudFiles_NonEmptyDelete_RecursiveDelete_And_OutOfRootFolderMove()
    {
        Assert.True(
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
            && File.Exists(Path.Combine(Environment.SystemDirectory, "cldapi.dll"))
            && !string.Equals(Environment.GetEnvironmentVariable("CRYPTDRIVE_CLOUD_FILES_TESTS"), "0", StringComparison.Ordinal),
            "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        var syncRoot = Path.Combine(Path.GetTempPath(), "PlainDriveCfapiF2-" + Guid.NewGuid().ToString("N")[..8], "Drive");
        var outsideDir = Directory.CreateDirectory(Path.Combine(_root, "f2-outside")).FullName;
        var vault = new FakeVault();
        vault.AddDirectory("Docs");
        vault.Add("Docs/keep.txt", "keep-me-safely");
        vault.AddDirectory("Docs/Nested");
        vault.Add("Docs/Nested/deep.txt", "deep-file-bytes");
        var movePayload = RandomNumberGenerator.GetBytes(32 * 1024);
        vault.AddDirectory("MoveFolder");
        vault.AddBytes("MoveFolder/online.bin", movePayload);
        try
        {
            using var provider = new CloudFilesProvider(syncRoot, vault)
            {
                DisplayName = "PlainDrive CFAPI F2 test",
                VaultId = "v-f2-live",
                BaselineFile = Path.Combine(_root, "f2-live.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };
            provider.Start();
            var docsDir = Path.Combine(syncRoot, "Docs");
            var moveDir = Path.Combine(syncRoot, "MoveFolder");
            await WaitUntilAsync(() => Directory.Exists(docsDir) && Directory.Exists(moveDir));
            await provider.RefreshDirectoryAsync("Docs");
            await WaitUntilAsync(() => File.Exists(Path.Combine(docsDir, "keep.txt")) && Directory.Exists(Path.Combine(docsDir, "Nested")));
            await provider.RefreshDirectoryAsync("Docs/Nested");
            await WaitUntilAsync(() => File.Exists(Path.Combine(docsDir, "Nested", "deep.txt"))
                && provider.SyncState.GetBaseline("Docs/keep.txt") is not null
                && provider.SyncState.GetBaseline("Docs/Nested/deep.txt") is not null);
            await provider.RefreshDirectoryAsync("MoveFolder");
            var moveChild = Path.Combine(moveDir, "online.bin");
            await WaitUntilAsync(() => File.Exists(moveChild) && (File.GetAttributes(moveChild) & RecallOnDataAccess) != 0);

            // (a) Non-recursive delete rejects non-empty folder and preserves local & cloud items.
            Assert.Throws<IOException>(() => Directory.Delete(docsDir, recursive: false));
            Assert.True(Directory.Exists(docsDir));
            Assert.True(File.Exists(Path.Combine(docsDir, "keep.txt")));
            Assert.True(vault.HasEntry("Docs"));
            Assert.True(vault.Has("Docs/keep.txt"));
            Assert.True(vault.Has("Docs/Nested/deep.txt"));

            // (b) Recursive delete (rd /s) from an external OS process fires real CFAPI callbacks and deletes all children and parent folders cleanly in FIFO order.
            RunExternalCmd($"rd /s /q \"{docsDir}\"");
            await WaitUntilAsync(() => !vault.HasEntry("Docs") && !vault.Has("Docs/keep.txt") && !vault.HasEntry("Docs/Nested") && !vault.Has("Docs/Nested/deep.txt"));
            Assert.False(Directory.Exists(docsDir));
            Assert.False(vault.HasEntry("Docs"));

            // (c) Moving a non-empty folder containing an online-only placeholder out of sync root via an external OS process
            // hydrates the placeholder with intact bytes at the destination and deletes the folder from the cloud.
            var movedOutDir = Path.Combine(outsideDir, "MoveFolderMoved");
            RunExternalCmd($"move /Y \"{moveDir}\" \"{movedOutDir}\"");
            Assert.Equal(movePayload, File.ReadAllBytes(Path.Combine(movedOutDir, "online.bin")));
            await WaitUntilAsync(() => !vault.HasEntry("MoveFolder") && !vault.Has("MoveFolder/online.bin"));
            Assert.False(Directory.Exists(moveDir));
            Assert.False(vault.HasEntry("MoveFolder"));
        }
        finally
        {
            try { if (ShellSyncRootRegistration.IsRegistered(syncRoot)) ShellSyncRootRegistration.Unregister(syncRoot); }
            catch (COMException) { }
            try { Directory.Delete(Path.GetDirectoryName(syncRoot)!, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Opus F-1 regression: when a Google account transitions Active -> NeedsReauth while a virtual USB drive holds
    /// unsent RAM saves, <c>VaultAccounts.BridgeSession</c> (<c>SameAccount</c>) becomes false, yet
    /// <see cref="Program.ShouldKeepBridgeMounted"/> and <see cref="TrayApplication.ShouldRetainUsbOnNeedsReauth"/>
    /// keep the bridge loop alive until re-sign-in flushes the pending save.
    /// </summary>
    [Fact]
    public async Task OpusF1_NeedsReauth_With_Pending_Usb_Saves_Keeps_Bridge_Loop_Alive_Until_ResignIn_Flushes()
    {
        var vaultId = "v-f1-" + Guid.NewGuid().ToString("N")[..8];
        var vault = new VaultProfile
        {
            Id = vaultId,
            Name = "PlainDriveF1",
            EncryptedFolder = "googledrive:root",
            AccountEmail = "f1@example.com",
            AccountSub = "sub-f1",
            UsbDriveMount = true
        };
        var reg = new CryptDrive.Google.GoogleAccountRegistry(null, null);
        var session = reg.AddForTesting("f1@example.com", sub: "sub-f1", state: CryptDrive.Google.GoogleAccountState.Active);
        var otherSession = reg.AddForTesting("other@example.com", sub: "sub-other", state: CryptDrive.Google.GoogleAccountState.Active);

        var backend = new FakeVault { FailPut = true };
        backend.Add("draft.txt", "initial");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "PlainDriveF1", cts.Token, vaultId: vaultId);
        DokanUsbDriveProvider.OperationsForTesting.Value = new Dictionary<string, VaultDokanOperations> { [vaultId] = ops };
        try
        {
            // Write offline edit so PendingSaveCountFor(vaultId) == 1.
            var info = new F1DokanInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\draft.txt", DokanFileAccess.GenericWrite | DokanFileAccess.ReadAttributes, FileShare.Read, FileMode.Truncate, FileOptions.None, FileAttributes.Normal, info));
            var payload = "unsent-edit-during-reauth"u8.ToArray();
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\draft.txt", payload, out var written, 0, info));
            Assert.Equal(payload.Length, written);
            ops.Cleanup("\\draft.txt", info);
            ops.CloseFile("\\draft.txt", info);
            Assert.Equal(1, DokanUsbDriveProvider.PendingSaveCountFor(vaultId));

            // While Active & admitted: BridgeSession matches session and bridge stays mounted.
            var admission = session.CaptureAdmission();
            Assert.Same(session, VaultAccounts.BridgeSession(vault, reg.Sessions));
            Assert.True(session.TryAdmit(admission, () => true, out _));
            Assert.True(Program.ShouldKeepBridgeMounted(vault, session, admitted: true, hasUsbProvider: true, sessions: reg.Sessions));

            // Transition Active -> NeedsReauth: SameAccount (BridgeSession) becomes FALSE (null) and old admission ends,
            // yet retention keeps the bridge loop condition TRUE so the virtual USB drive is NOT torn down!
            Assert.True(session.Demote(CryptDrive.Google.NeedsReauthReason.GrantRevoked));
            Assert.Equal(CryptDrive.Google.GoogleAccountState.NeedsReauth, session.State);
            Assert.Null(VaultAccounts.BridgeSession(vault, reg.Sessions));
            Assert.False(session.TryAdmit(admission, () => true, out _));
            Assert.True(TrayApplication.ShouldRetainUsbOnNeedsReauth(vault, session, reg.Sessions));
            Assert.True(Program.ShouldKeepBridgeMounted(vault, session, admitted: false, hasUsbProvider: true, sessions: reg.Sessions));
            // Without USB provider, bridge does NOT retain on NeedsReauth; nor for a different session.
            Assert.False(Program.ShouldKeepBridgeMounted(vault, session, admitted: false, hasUsbProvider: false, sessions: reg.Sessions));
            Assert.False(TrayApplication.ShouldRetainUsbOnNeedsReauth(vault, otherSession, reg.Sessions));

            // Re-sign-in restores Active -> re-capture admission & flush pending saves -> PendingSaveCount drops to 0,
            // retention turns off, and normal admitted mount keeps the bridge alive seamlessly.
            session.Commit(
                new CryptDrive.Google.GoogleAccountRecord(session.Key, "sub-f1", "f1@example.com", "test-client", "refresh-2", false, 2, DateTime.UtcNow),
                "access-2",
                3600);
            Assert.Equal(CryptDrive.Google.GoogleAccountState.Active, session.State);
            Assert.Same(session, VaultAccounts.BridgeSession(vault, reg.Sessions));
            Assert.False(session.TryAdmit(admission, () => true, out _));
            admission = session.CaptureAdmission();
            Assert.True(session.TryAdmit(admission, () => true, out _));
            backend.FailPut = false;
            await DokanUsbDriveProvider.FlushPendingSavesForAsync(vaultId);
            Assert.Equal(0, DokanUsbDriveProvider.PendingSaveCountFor(vaultId));
            Assert.False(TrayApplication.ShouldRetainUsbOnNeedsReauth(vault, session, reg.Sessions));
            Assert.True(Program.ShouldKeepBridgeMounted(vault, session, admitted: true, hasUsbProvider: true, sessions: reg.Sessions));
            Assert.Equal(payload, backend.ReadBytes("draft.txt"));

            // Explicit user lock stops retention even when NeedsReauth has pending saves.
            backend.FailPut = true;
            var info2 = new F1DokanInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\draft.txt", DokanFileAccess.GenericWrite | DokanFileAccess.ReadAttributes, FileShare.Read, FileMode.Truncate, FileOptions.None, FileAttributes.Normal, info2));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\draft.txt", "second"u8.ToArray(), out _, 0, info2));
            ops.Cleanup("\\draft.txt", info2);
            ops.CloseFile("\\draft.txt", info2);
            Assert.Equal(1, DokanUsbDriveProvider.PendingSaveCountFor(vaultId));
            Assert.True(session.Demote(CryptDrive.Google.NeedsReauthReason.GrantRevoked));
            Assert.True(Program.ShouldKeepBridgeMounted(vault, session, admitted: false, hasUsbProvider: true, sessions: reg.Sessions));
            NativeUnlock.Lock(vault, persistDisconnected: false);
            Assert.False(TrayApplication.ShouldRetainUsbOnNeedsReauth(vault, session, reg.Sessions));
            Assert.False(Program.ShouldKeepBridgeMounted(vault, session, admitted: false, hasUsbProvider: true, sessions: reg.Sessions));
        }
        finally
        {
            DokanUsbDriveProvider.OperationsForTesting.Value = null;
            NativeUnlock.Forget(vault);
        }
    }

    private sealed class F1DokanInfo : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache { get; set; }
        public bool PagingIo { get; set; }
        public int ProcessId => Environment.ProcessId;
        public bool SynchronousIo { get; set; }
        public bool WriteToEndOfFile { get; set; }
        public System.Security.Principal.WindowsIdentity GetRequestor() => System.Security.Principal.WindowsIdentity.GetCurrent();
        public bool TryResetTimeout(int milliseconds) => true;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Condition was not satisfied in time.");
            await Task.Delay(50);
        }
    }

    private static void RunExternalCmd(string command)
    {
        string stdout = "", stderr = "";
        int exitCode = -1;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c {command}")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            stdout = process.StandardOutput.ReadToEnd();
            stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(30_000), $"External command timed out: {command}");
            exitCode = process.ExitCode;
            if (exitCode == 0) return;
            Thread.Sleep(100);
        }
        Assert.True(exitCode == 0, $"External command failed ({exitCode}): {command}\nstdout: {stdout}\nstderr: {stderr}");
    }

    private static string[] Names(string folder) => Directory.EnumerateFileSystemEntries(folder).Select(entry => Path.GetFileName(entry)!).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The names in a folder as another process lists them (cmd's dir, no window).</summary>
    private static string[] NamesSeenByAnotherProcess(string folder)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c dir /b /a \"{folder}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(30_000);
        return output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>A vault in memory: what the provider lists, reads and stores.</summary>
    private sealed class FakeVault : IVaultBackend
    {
        private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly DateTimeOffset _time = DateTimeOffset.UtcNow.AddDays(-1);
        public VaultIndex Index { get; } = new();
        public int Deletes;
        public bool FailPut;

        public void Add(string path, string text) => AddBytes(path, System.Text.Encoding.UTF8.GetBytes(text));

        public void AddBytes(string path, byte[] bytes)
        {
            _files[path] = bytes;
            Index.Entries[path] = new VaultEntry(path, false, bytes.Length, _time, Revision: "v1-" + path, ObjectId: "obj-" + path);
        }

        public void AddDirectory(string path) => Index.Entries[path] = new VaultEntry(path, true, 0, _time, ObjectId: "dir-" + path);

        public bool Has(string path) => _files.ContainsKey(path);

        public bool HasEntry(string path) => Index.Entries.ContainsKey(path);

        public byte[] ReadBytes(string path) => _files[path];

        private static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VaultEntry>>(Index.Entries.Values.Where(entry => Parent(entry.Path).Equals(directory.Trim('/'), StringComparison.OrdinalIgnoreCase)).ToList());

        public async Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) =>
            await destination.WriteAsync(_files[vaultPath], cancellationToken);

        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            var data = _files[vaultPath];
            var count = (int)Math.Max(0, Math.Min(destination.Length, data.Length - offset));
            data.AsMemory((int)offset, count).CopyTo(destination);
            return Task.FromResult(count);
        }

        public async Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            if (await CurrentFileAsync(vaultPath, cancellationToken) is not { IsDirectory: false } now
                || now.PlaintextSize != expectedSize
                || (expectedVersion is not null && !string.Equals(now.Revision, expectedVersion, StringComparison.Ordinal)))
                throw new StorageFileChangedException(vaultPath);
            var snapshot = _files[vaultPath];
            return new VaultReadHandle((offset, destination, _) =>
            {
                var count = (int)Math.Max(0, Math.Min(destination.Length, snapshot.Length - offset));
                snapshot.AsMemory((int)offset, count).CopyTo(destination);
                return Task.FromResult(count);
            });
        }

        public async Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default)
        {
            if (FailPut) throw new HttpRequestException("Simulated offline put failure");
            using var copy = new MemoryStream();
            await plaintext.CopyToAsync(copy, cancellationToken);
            _files[vaultPath] = copy.ToArray();
            Index.Entries[vaultPath] = new VaultEntry(vaultPath, false, copy.Length, DateTimeOffset.UtcNow, Revision: "v2-" + vaultPath, ObjectId: "obj-" + vaultPath);
        }

        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            AddDirectory(vaultPath);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Deletes);
            var prefix = vaultPath + "/";
            foreach (var key in Index.Entries.Keys.Where(k => k.Equals(vaultPath, StringComparison.OrdinalIgnoreCase) || k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _files.TryRemove(key, out _);
                Index.Entries.TryRemove(key, out _);
            }
            return Task.CompletedTask;
        }

        public Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            if (!Index.Entries.TryGetValue(vaultPath, out var existing) || !existing.IsDirectory)
                return Task.FromResult(false);
            var prefix = vaultPath + "/";
            if (Index.Entries.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                return Task.FromResult(false);
            Index.Entries.TryRemove(vaultPath, out _);
            Interlocked.Increment(ref Deletes);
            return Task.FromResult(true);
        }

        public async Task<bool> DeleteDirectoryFromSyncRootAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            await DeleteAsync(vaultPath, cancellationToken);
            return true;
        }

        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Index.Entries.TryGetValue(vaultPath, out var entry) && !entry.IsDirectory ? entry : null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Opus A1 regression: rapidly toggling Virtual USB ON -&gt; OFF while background sync-root cleanup is still delayed
    /// must wait for the in-flight cleanup before saving <c>UsbDriveMount = false</c> (preventing concurrent cleanup from
    /// deleting files inside a reconnected Cloud Files sync root and trashing cloud files), and must preserve
    /// <see cref="SyncState"/> and <see cref="LockedExplorerFolder"/> marks whenever the local sync folder still exists.
    /// </summary>
    [Fact]
    public async Task OpusA1_Rapid_Usb_On_Then_Off_During_Delayed_SyncRoot_Cleanup_Never_Deletes_Cloud_Files()
    {
        var syncFolder = Directory.CreateDirectory(Path.Combine(_root, "opus-a1-sync")).FullName;
        var keptFolder = Directory.CreateDirectory(Path.Combine(_root, "opus-a1-kept")).FullName;
        var syncedPayload = Encoding.UTF8.GetBytes("cloud-protected-document");
        var shaHex = Convert.ToHexString(SHA256.HashData(syncedPayload));
        var syncedFile = Path.Combine(syncFolder, "synced.txt");
        File.WriteAllBytes(syncedFile, syncedPayload);

        var keptSyncedFile = Path.Combine(keptFolder, "synced.txt");
        File.WriteAllBytes(keptSyncedFile, syncedPayload);

        var vault = new VaultProfile
        {
            Id = "opus-a1-vault",
            Name = "OpusA1Drive",
            EncryptedFolder = VaultStorage.GoogleDrivePrefix + "opus-a1-root",
            DrivePath = "/マイドライブ",
            ExplorerSync = true,
            SyncFolder = syncFolder,
            UsbDriveMount = false
        };
        var keptVault = new VaultProfile
        {
            Id = "opus-a1-kept-vault",
            Name = "OpusA1KeptDrive",
            EncryptedFolder = VaultStorage.GoogleDrivePrefix + "opus-a1-kept-root",
            DrivePath = "/マイドライブ",
            ExplorerSync = true,
            SyncFolder = keptFolder,
            UsbDriveMount = false
        };

        var prevMarkFolder = LockedExplorerFolder.MarkFolderForTesting;
        var prevSyncStateFolder = SyncState.Folder;
        var prevSettingsPath = AppSettings.PathForTesting.Value;
        var prevSignedIn = CryptDrive.Google.GoogleAccount.SignedInForTesting.Value;
        var prevLicensed = StoreLicense.LicensedForTesting.Value;
        var prevDokan = DokanUsbDriveProvider.DriverInstalledForTesting.Value;

        var markDir = Directory.CreateDirectory(Path.Combine(_root, "opus-a1-marks")).FullName;
        var syncStateDir = Directory.CreateDirectory(Path.Combine(_root, "opus-a1-syncstate")).FullName;
        LockedExplorerFolder.MarkFolderForTesting = markDir;
        SyncState.Folder = syncStateDir;
        AppSettings.PathForTesting.Value = Path.Combine(_root, "opus-a1-settings.json");
        new AppSettings { Vaults = [vault, keptVault] }.Save();
        CryptDrive.Google.GoogleAccount.SignedInForTesting.Value = "opus-a1@example.com";
        StoreLicense.LicensedForTesting.Value = true;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;

        static T FindByAutomationId<T>(System.Windows.DependencyObject root, string id) where T : System.Windows.DependencyObject
        {
            var stack = new Stack<System.Windows.DependencyObject>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur is T typed && System.Windows.Automation.AutomationProperties.GetAutomationId(cur) == id)
                    return typed;
                foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(cur).OfType<System.Windows.DependencyObject>())
                    stack.Push(child);
            }
            throw new InvalidOperationException($"AutomationId '{id}' not found.");
        }

        static void PumpUntil(Func<bool> condition, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (!condition() && sw.Elapsed < timeout)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
                Dispatcher.PushFrame(frame);
                Thread.Sleep(15);
            }
        }

        try
        {
            foreach (var (v, folder, filePath) in new[] { (vault, syncFolder, syncedFile), (keptVault, keptFolder, keptSyncedFile) })
            {
                LockedExplorerFolder.RecordKeptInSync(
                    folder, v.Name,
                    isInSync: p => Path.GetFileName(p) == "synced.txt",
                    attributesOf: info => Path.GetFileName(info.FullName) == "synced.txt"
                        ? info.Attributes | FileAttributes.ReparsePoint
                        : info.Attributes,
                    vaultId: v.Id);
                var fid = FileHandles.IdentityOf(filePath, directory: false)?.ToString();
                using var state = new SyncState(SyncState.FileFor(folder, v.Id), v.Id);
                state.SetBaseline("synced.txt", new SyncBaseline(v.Id, "remote-obj", "rev-1", shaHex, syncedPayload.Length, fid), flushNow: true);
            }

            var settledGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupCompletedBeforeOffSave = false;
            Task? cleanupTask = null;
            Task? keptCleanupTask = null;

            WindowPagesTests.OnSta(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                Loc.SetForTesting(Loc.Source);
                var window = new CryptDriveWindow(_ => null, () => []) { AllowClose = true, ShowActivated = false };
                var settleCall = 0;
                window.BridgesSettled = () =>
                {
                    settleCall++;
                    if (settleCall == 1)
                        return settledGate.Task;
                    // For keptVault: simulate a new local file arriving after snapshot so keptFolder stays on disk.
                    File.WriteAllText(Path.Combine(keptFolder, "unsent-local.txt"), "local-only-keep");
                    return Task.CompletedTask;
                };
                try
                {
                    // 1) Toggle Virtual USB ON -> starts delayed background sync-root cleanup.
                    var onWin = window.BuildVaultSettingsWindow(vault.Id)!;
                    var onToggle = FindByAutomationId<System.Windows.Controls.Primitives.ToggleButton>(onWin, "UsbDriveMountToggle");
                    var onApply = FindByAutomationId<System.Windows.Controls.Button>(onWin, "VaultSettingsApplyButton");
                    onToggle.IsChecked = true;
                    onToggle.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    onApply.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    PumpUntil(() => window.LastUsbModeCleanup is not null, TimeSpan.FromSeconds(5));
                    cleanupTask = window.LastUsbModeCleanup;
                    Assert.NotNull(cleanupTask);
                    Assert.False(cleanupTask!.IsCompleted);

                    // 2) Rapidly toggle Virtual USB OFF while cleanupTask is STILL in-flight!
                    var offWin = window.BuildVaultSettingsWindow(vault.Id)!;
                    var offToggle = FindByAutomationId<System.Windows.Controls.Primitives.ToggleButton>(offWin, "UsbDriveMountToggle");
                    var offApply = FindByAutomationId<System.Windows.Controls.Button>(offWin, "VaultSettingsApplyButton");
                    window.SettingsChanged += () =>
                    {
                        if (!AppSettings.Load().Vaults.Single(v => v.Id == vault.Id).UsbDriveMount)
                            cleanupCompletedBeforeOffSave = cleanupTask!.IsCompleted;
                    };
                    offToggle.IsChecked = false;
                    offToggle.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    offApply.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                    // Release delayed cleanup after 250ms; OFF save MUST wait until cleanupTask finishes.
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(250);
                        settledGate.TrySetResult();
                    });
                    PumpUntil(() => !AppSettings.Load().Vaults.Single(v => v.Id == vault.Id).UsbDriveMount, TimeSpan.FromSeconds(10));

                    // 3) Second vault: SyncFolder still exists after cleanup -> SyncState & KeptInSync mark must be preserved.
                    var keptWin = window.BuildVaultSettingsWindow(keptVault.Id)!;
                    var keptToggle = FindByAutomationId<System.Windows.Controls.Primitives.ToggleButton>(keptWin, "UsbDriveMountToggle");
                    var keptApply = FindByAutomationId<System.Windows.Controls.Button>(keptWin, "VaultSettingsApplyButton");
                    keptToggle.IsChecked = true;
                    keptToggle.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    keptApply.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    PumpUntil(() => window.LastUsbModeCleanup is not null && !ReferenceEquals(window.LastUsbModeCleanup, cleanupTask), TimeSpan.FromSeconds(5));
                    keptCleanupTask = window.LastUsbModeCleanup;
                }
                finally
                {
                    settledGate.TrySetResult();
                    window.Close();
                }
            });

            Assert.NotNull(cleanupTask);
            await cleanupTask!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(keptCleanupTask);
            await keptCleanupTask!.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(cleanupCompletedBeforeOffSave,
                "Opus A1 race: Virtual USB OFF saved UsbDriveMount=false BEFORE the in-flight sync-root cleanup finished!");
            Assert.True(Directory.Exists(keptFolder), "Kept folder with unsent file must remain on disk.");
            Assert.True(LockedExplorerFolder.HasKeptNote(keptFolder),
                "Opus A1: LockedExplorerFolder hidden/kept mark was wiped even though SyncFolder still exists.");
            var keptSyncFile = SyncState.FileFor(keptFolder, keptVault.Id);
            Assert.True(File.Exists(keptSyncFile),
                "Opus A1: SyncState baseline file was deleted even though SyncFolder still exists.");
            using (var verifyState = new SyncState(keptSyncFile, keptVault.Id))
                Assert.Equal("rev-1", verifyState.GetBaseline("synced.txt")?.RemoteRevision);

            // 4) TrayApplication.RunExclusiveSyncFolderCleanupCoreAsync blocks cleanup whenever an Explorer bridge owns SyncFolder.
            using var gate = new SemaphoreSlim(1, 1);
            using var bridgeStop = new CancellationTokenSource();
            var activeBridges = new Dictionary<string, TrayApplication.Bridge>(StringComparer.Ordinal)
            {
                [keptVault.Id] = new(keptVault, false, bridgeStop, Task.CompletedTask)
            };
            var activeProviders = new ConcurrentDictionary<string, CloudFilesProvider>(StringComparer.Ordinal);
            var cleanupRanWhileOwned = false;
            await TrayApplication.RunExclusiveSyncFolderCleanupCoreAsync(
                gate, () => false, CancellationToken.None, activeBridges, new object(), activeProviders,
                keptVault.Id, keptFolder, _ => cleanupRanWhileOwned = true, isRegistered: _ => false);
            Assert.False(cleanupRanWhileOwned,
                "Opus A1: RunExclusiveSyncFolderCleanupCoreAsync must refuse to run cleanup while an Explorer bridge owns SyncFolder.");
            Assert.True(File.Exists(Path.Combine(keptFolder, "unsent-local.txt")));
        }
        finally
        {
            LockedExplorerFolder.MarkFolderForTesting = prevMarkFolder;
            SyncState.Folder = prevSyncStateFolder;
            AppSettings.PathForTesting.Value = prevSettingsPath;
            CryptDrive.Google.GoogleAccount.SignedInForTesting.Value = prevSignedIn;
            StoreLicense.LicensedForTesting.Value = prevLicensed;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDokan;
        }
    }

    private sealed class RenameCapableVault : IVaultBackend
    {
        private readonly ConcurrentDictionary<string, (byte[] Bytes, VaultEntry Entry)> _files = new(StringComparer.OrdinalIgnoreCase);
        private int _rev;
        public int Moves;
        public int Replaces;
        public VaultIndex Index { get; } = new();

        public VaultEntry Add(string path, byte[] bytes, string? revision = null)
        {
            var entry = new VaultEntry(path, false, bytes.Length, DateTimeOffset.UtcNow, revision ?? $"r{Interlocked.Increment(ref _rev)}", $"o:{path}:{_rev}");
            _files[path] = (bytes, entry);
            Index.Entries[path] = entry;
            return entry;
        }

        public bool Has(string path) => _files.ContainsKey(path);
        public byte[] Bytes(string path) => _files[path].Bytes;

        private static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VaultEntry>>(_files.Values.Select(v => v.Entry)
                .Where(e => Parent(e.Path).Equals(directory.Trim('/'), StringComparison.OrdinalIgnoreCase)).ToList());

        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) =>
            destination.WriteAsync(Bytes(vaultPath), cancellationToken).AsTask();

        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            var data = Bytes(vaultPath);
            var n = (int)Math.Max(0, Math.Min(destination.Length, data.Length - offset));
            data.AsMemory((int)offset, n).CopyTo(destination);
            return Task.FromResult(n);
        }

        public async Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            if (await CurrentFileAsync(vaultPath, cancellationToken) is not { IsDirectory: false } now
                || now.PlaintextSize != expectedSize
                || (expectedVersion is not null && !string.Equals(now.Revision, expectedVersion, StringComparison.Ordinal)))
                throw new StorageFileChangedException(vaultPath);
            var snapshot = Bytes(vaultPath);
            return new VaultReadHandle((offset, destination, _) =>
            {
                var n = (int)Math.Max(0, Math.Min(destination.Length, snapshot.Length - offset));
                snapshot.AsMemory((int)offset, n).CopyTo(destination);
                return Task.FromResult(n);
            });
        }

        public async Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            await plaintext.CopyToAsync(ms, cancellationToken);
            Add(vaultPath, ms.ToArray());
        }

        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            _files.TryRemove(vaultPath, out _);
            Index.Entries.TryRemove(vaultPath, out _);
            return Task.CompletedTask;
        }

        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
        {
            if (!_files.TryRemove(oldPath, out var item)) return Task.FromResult(false);
            var moved = item.Entry with { Path = newPath };
            _files[newPath] = (item.Bytes, moved);
            Index.Entries.TryRemove(oldPath, out _);
            Index.Entries[newPath] = moved;
            Interlocked.Increment(ref Moves);
            return Task.FromResult(true);
        }

        public Task<bool> ReplaceAsync(string sourcePath, string targetPath, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            if (!_files.TryGetValue(targetPath, out var existing)) return Task.FromResult(false);
            if (!string.IsNullOrEmpty(expectedVersion) && !string.Equals(existing.Entry.Revision, expectedVersion, StringComparison.Ordinal))
                return Task.FromResult(false);
            if (!_files.TryRemove(sourcePath, out var src)) return Task.FromResult(false);
            var next = existing.Entry with { PlaintextSize = src.Bytes.Length, Revision = $"r{Interlocked.Increment(ref _rev)}" };
            _files[targetPath] = (src.Bytes, next);
            Index.Entries.TryRemove(sourcePath, out _);
            Index.Entries[targetPath] = next;
            Interlocked.Increment(ref Replaces);
            return Task.FromResult(true);
        }

        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(_files.TryGetValue(vaultPath, out var v) ? v.Entry : null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Real Windows Cloud Files behavioral test for <c>CloudFilesProvider.RenameAndAcknowledgeAsync</c>
    /// (in-root rename + Word atomic-save overwrite + stale-revision conflict rejection) and
    /// <see cref="CloudFilesProvider.DehydrateFile"/> ("空き領域を増やす").
    /// </summary>
    [Fact]
    public async Task RealCloudFiles_InRootRename_WordAtomicOverwrite_And_DehydrateFile()
    {
        Assert.True(
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
            && File.Exists(Path.Combine(Environment.SystemDirectory, "cldapi.dll"))
            && !string.Equals(Environment.GetEnvironmentVariable("CRYPTDRIVE_CLOUD_FILES_TESTS"), "0", StringComparison.Ordinal),
            "Windows Cloud Files API (cldapi.dll) is required for real CFAPI rename/dehydrate tests.");

        var syncRoot = Path.Combine(Path.GetTempPath(), "PlainDriveCfapiRename-" + Guid.NewGuid().ToString("N")[..8], "Drive");
        var vault = new RenameCapableVault();
        var alphaBytes = Encoding.UTF8.GetBytes("alpha-payload-for-rename-and-dehydrate");
        vault.Add("alpha.txt", alphaBytes, "r1");
        var docEntry = vault.Add("doc.txt", Encoding.UTF8.GetBytes("doc-v1"), "r2");
        vault.Add("doc.new", Encoding.UTF8.GetBytes("doc-v2-atomic"), "r3");
        vault.Add("doc2.new", Encoding.UTF8.GetBytes("doc-v3-stale"), "r4");

        try
        {
            using var provider = new CloudFilesProvider(syncRoot, vault)
            {
                DisplayName = "PlainDrive CFAPI Rename Test",
                VaultId = "v-cfapi-rename",
                BaselineFile = Path.Combine(_root, "cfapi-rename.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };
            provider.SyncState.SetBaseline("doc.txt", new SyncBaseline("v-cfapi-rename", docEntry.ObjectId!, docEntry.Revision!, null, docEntry.PlaintextSize, null), flushNow: true);
            provider.Start();

            for (var i = 0; i < 150 && Names(syncRoot).Length < 4; i++) await Task.Delay(50);
            Assert.Contains("alpha.txt", Names(syncRoot));
            Assert.Contains("doc.txt", Names(syncRoot));

            // 1) In-root rename from external OS process fires real Windows CFAPI NotifyRename -> RenameAndAcknowledgeAsync
            var alphaPath = Path.Combine(syncRoot, "alpha.txt");
            var betaPath = Path.Combine(syncRoot, "beta.txt");
            RunExternalCmd($"move /Y \"{alphaPath}\" \"{betaPath}\"");
            for (var i = 0; i < 60 && vault.Moves == 0; i++) await Task.Delay(50);
            Assert.Equal(1, vault.Moves);
            Assert.False(vault.Has("alpha.txt"));
            Assert.True(vault.Has("beta.txt"));
            Assert.True(File.Exists(betaPath));

            // 2) Word atomic-save overwrite (external rename over existing file with matching SyncState baseline -> ReplaceAsync)
            var docPath = Path.Combine(syncRoot, "doc.txt");
            RunExternalCmd($"move /Y \"{Path.Combine(syncRoot, "doc.new")}\" \"{docPath}\"");
            for (var i = 0; i < 60 && vault.Replaces == 0; i++) await Task.Delay(50);
            Assert.Equal(1, vault.Replaces);
            Assert.Equal("doc-v2-atomic", Encoding.UTF8.GetString(vault.Bytes("doc.txt")));

            // 3) Stale-baseline atomic overwrite rejected by ReplaceAsync -> STATUS_UNSUCCESSFUL -> remote version preserved
            provider.SyncState.SetBaseline("doc.txt", new SyncBaseline("v-cfapi-rename", docEntry.ObjectId!, "r-stale-old", null, 6, null), flushNow: true);
            vault.Add("doc.txt", Encoding.UTF8.GetBytes("remote-edited-v99"), "r99");
            using (var rejectProc = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c move /Y \"{Path.Combine(syncRoot, "doc2.new")}\" \"{docPath}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            })!)
            {
                Assert.True(rejectProc.WaitForExit(30_000));
                Assert.NotEqual(0, rejectProc.ExitCode);
            }
            Assert.Equal("remote-edited-v99", Encoding.UTF8.GetString(vault.Bytes("doc.txt")));

            // 4) CloudFilesProvider.DehydrateFile ("空き領域を増やす") on a hydrated (on-demand) placeholder
            RunExternalCmd($"type \"{betaPath}\" >nul");
            for (var i = 0; i < 100 && (File.GetAttributes(betaPath) & RecallOnDataAccess) != 0; i++) await Task.Delay(50);
            Assert.Equal(0, (int)(File.GetAttributes(betaPath) & RecallOnDataAccess));
            Assert.Equal(alphaBytes, File.ReadAllBytes(betaPath));

            CloudFilesProvider.DehydrateFile(betaPath, "beta.txt");
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(betaPath));
            Assert.NotEqual(0, (int)(File.GetAttributes(betaPath) & RecallOnDataAccess));
            Assert.Equal(0, (int)(File.GetAttributes(betaPath) & Pinned));
        }
        finally
        {
            try { if (ShellSyncRootRegistration.IsRegistered(syncRoot)) ShellSyncRootRegistration.Unregister(syncRoot); }
            catch (COMException) { }
            try { Directory.Delete(Path.GetDirectoryName(syncRoot)!, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void SyncRootManager_constants_match_windows_sdk_contract()
    {
        Assert.Equal(2, SyncRootManager.HydrationFull);
        Assert.Equal(4, SyncRootManager.HydrationAutoDehydrationAllowed);
        Assert.Equal(1, SyncRootManager.PopulationFull);
        Assert.Equal(0x100, SyncRootManager.InSyncFileLastWriteTime);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

// ---------------------------------------------------------------- RenameLeftoverTests.cs
/// <summary>
/// A renamed vault's former Explorer folder (live check, 2026-12-02): files that had been opened or kept on this PC
/// stayed there decrypted, in a folder no longer CryptDrive's. It now goes with the copies of the vault's files it held
/// at the rename; only what was put there (or changed) since stays.
/// </summary>
public sealed class RenameLeftoverTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "rename-leftover", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string Folder(params (string Path, string Text)[] files)
    {
        var folder = Path.Combine(_root, "E2E検証保管庫");
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return folder;
    }

    [Fact]
    public void TheVaultsDecryptedCopiesGoWithTheFolder()
    {
        var folder = Folder(("test.txt", "UPPER CASE REPLACEMENT"), ("魔女の宅急便 (1989).mkv", "video"), ("テスト動画/copy.mkv", "video"));
        File.SetAttributes(Path.Combine(folder, "test.txt"), FileAttributes.ReadOnly);
        var snapshot = VaultCatalog.SnapshotRenamedFolder(folder, [], isVaults: _ => true);
        Assert.Equal(3, snapshot.Files.Count);
        Assert.Contains(Path.Combine(folder, "テスト動画", "copy.mkv"), snapshot.Files.Select(file => file.Path));

        Assert.True(VaultCatalog.RemoveRenamedLeftover(folder, snapshot));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void WhatWasPutThereOrChangedSinceStays()
    {
        var folder = Folder(("a.txt", "in the vault"), ("sub/b.txt", "in the vault"), ("sub/c.txt", "in the vault"));
        var snapshot = VaultCatalog.SnapshotRenamedFolder(folder, [], isVaults: _ => true);
        File.WriteAllText(Path.Combine(folder, "new.txt"), "put there after the rename");
        File.WriteAllText(Path.Combine(folder, "sub", "c.txt"), "changed after the rename");
        File.SetLastWriteTimeUtc(Path.Combine(folder, "sub", "c.txt"), DateTime.UtcNow.AddMinutes(5));

        Assert.False(VaultCatalog.RemoveRenamedLeftover(folder, snapshot));
        Assert.False(File.Exists(Path.Combine(folder, "a.txt")));
        Assert.False(File.Exists(Path.Combine(folder, "sub", "b.txt")));
        Assert.Equal("put there after the rename", File.ReadAllText(Path.Combine(folder, "new.txt")));
        Assert.Equal("changed after the rename", File.ReadAllText(Path.Combine(folder, "sub", "c.txt")));
    }

    [Fact]
    public void OnlyWhatWasTheVaultsAtTheRenameGoes()
    {
        // (astra 02: a file saved while the rename's dialog was open, not sent yet, is no placeholder in sync: it stays,
        // and so does a folder kept on this PC only on purpose, with what is in it)
        var folder = Folder(("a.txt", "in the vault"), ("saved-meanwhile.txt", "not sent yet"), (".venv/pyvenv.cfg", "home"), ("sub/b.txt", "in the vault"));
        Directory.CreateDirectory(Path.Combine(folder, ".venv", "empty"));
        var snapshot = VaultCatalog.SnapshotRenamedFolder(folder, [".venv"], isVaults: file => file.Name is "a.txt" or "b.txt" or "pyvenv.cfg");
        Assert.Equal(2, snapshot.Files.Count);

        Assert.False(VaultCatalog.RemoveRenamedLeftover(folder, snapshot));
        Assert.False(File.Exists(Path.Combine(folder, "a.txt")));
        Assert.False(Directory.Exists(Path.Combine(folder, "sub")));
        Assert.Equal("not sent yet", File.ReadAllText(Path.Combine(folder, "saved-meanwhile.txt")));
        Assert.Equal("home", File.ReadAllText(Path.Combine(folder, ".venv", "pyvenv.cfg")));
        Assert.True(Directory.Exists(Path.Combine(folder, ".venv", "empty")));
    }

    [Fact]
    public void AFolderThatIsGoneAlreadyIsDone()
    {
        var snapshot = VaultCatalog.SnapshotRenamedFolder(Path.Combine(_root, "missing"), []);
        Assert.Empty(snapshot.Files);
        Assert.True(VaultCatalog.RemoveRenamedLeftover(Path.Combine(_root, "missing"), snapshot));
    }
}

// ---------------------------------------------------------------- SharedCorePortTests.cs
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

// ---------------------------------------------------------------- VaultCatalogTests.cs
public sealed class VaultCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CryptDriveCatalogTests", Guid.NewGuid().ToString("N"));

    public VaultCatalogTests() => Directory.CreateDirectory(_root);

    /// <summary>
    /// Each vault shown in Explorer is a cloud folder of its own (an entry of its own in the navigation pane, opening the
    /// vault's root, as a drive): two vaults get two sync root ids, both CryptDrive's and this user's, and a folder always
    /// gets the same one.
    /// </summary>
    [Fact]
    public void EachVaultFolderIsRegisteredWithASyncRootIdOfItsOwn()
    {
        var first = Path.Combine(_root, "CryptDrive", "Work");
        var second = Path.Combine(_root, "CryptDrive", "Photos");
        var ids = new[] { first, second }.Select(CryptDrive.Windows.ShellSyncRootRegistration.SyncRootId).ToList();
        Assert.NotEqual(ids[0], ids[1]);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        Assert.All(ids, id => Assert.Matches($"^PlainDrive!{System.Text.RegularExpressions.Regex.Escape(user)}![0-9A-F]{{16}}$", id));
        Assert.Equal(ids[0], CryptDrive.Windows.ShellSyncRootRegistration.SyncRootId(Path.Combine(_root, "CryptDrive", ".", "Work")));
    }

    [Fact]
    public void NewExplorerFoldersGoNextToTheExistingOneWithUniqueSafeNames()
    {
        var existing = new[] { new VaultProfile { Name = "仕事", SyncFolder = Path.Combine(_root, "仕事") } };
        Assert.Equal(Path.Combine(_root, "写真_動画"), VaultCatalog.DefaultSyncFolder("写真/動画", existing));
        Assert.Equal(Path.Combine(_root, "仕事 (2)"), VaultCatalog.DefaultSyncFolder("仕事", existing));

        // A folder already holding something is never reused.
        Directory.CreateDirectory(Path.Combine(_root, "家族"));
        File.WriteAllText(Path.Combine(_root, "家族", "memo.txt"), "x");
        Assert.Equal(Path.Combine(_root, "家族 (2)"), VaultCatalog.DefaultSyncFolder("家族", existing));
    }

    /// <summary>
    /// The folders left in Explorer's "CryptDrive" by vaults no longer shown go when they hold nothing; a folder with
    /// even one file in it, one a vault uses, or a link, is never touched.
    /// </summary>
    [Fact]
    public void EmptyFoldersNoVaultUsesAreTidiedAndNothingElse()
    {
        var parent = Path.Combine(_root, "CryptDrive");
        string Folder(params string[] parts)
        {
            var folder = Path.Combine([parent, .. parts]);
            Directory.CreateDirectory(folder);
            return folder;
        }
        var oldEmpty = Folder("Claude");
        var oldNested = Folder("Cryptomator", "d", "AB");
        Folder("Cryptomator", "empty");
        var withFile = Folder("Old vault", "inner");
        File.WriteAllText(Path.Combine(withFile, "note.txt"), "keep me");
        var withHidden = Folder("Hidden");
        var hidden = Path.Combine(withHidden, "desktop.ini");
        File.WriteAllText(hidden, "");
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        var inUse = Folder("仕事");
        var aroundUse = Folder("Group");
        var nestedUse = Folder("Group", "Vault");
        var vaults = new[]
        {
            new VaultProfile { Name = "仕事", SyncFolder = inUse },
            new VaultProfile { Name = "入れ子", SyncFolder = nestedUse }
        };
        var linked = Path.Combine(parent, "Link");
        var target = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(target, "data.txt"), "not ours");
        var hasLink = false;
        try { Directory.CreateSymbolicLink(linked, target); hasLink = true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        var removed = VaultCatalog.RemoveEmptyLeftoverFolders(parent, vaults);

        Assert.Equal([oldEmpty, Path.Combine(parent, "Cryptomator")], removed.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.False(Directory.Exists(oldEmpty));
        Assert.False(Directory.Exists(oldNested));
        // A file anywhere inside (also a hidden system file), a vault's folder (or one holding it): kept.
        Assert.True(File.Exists(Path.Combine(withFile, "note.txt")));
        Assert.True(File.Exists(hidden));
        Assert.True(Directory.Exists(inUse));
        Assert.True(Directory.Exists(aroundUse) && Directory.Exists(nestedUse));
        // A link is never followed nor removed, and what it points at stays.
        if (hasLink) Assert.True(Directory.Exists(linked));
        Assert.True(File.Exists(Path.Combine(target, "data.txt")));
        // Nothing there: nothing done.
        Assert.Empty(VaultCatalog.RemoveEmptyLeftoverFolders(Path.Combine(_root, "missing"), vaults));
    }

    /// <summary>
    /// Every vault in Google Drive is in Windows Explorer while unlocked (there is no switch for it): a settings file of an
    /// earlier version with it off, or without the vault's Explorer folder, is read with it on and a folder given, and the
    /// folder chosen is kept (saved at once, so the next read does not choose another). Other vaults are left as they are.
    /// </summary>
    [Fact]
    public void EveryVaultInGoogleDriveIsShownInExplorerEvenFromAnOldSettingsFile()
    {
        var path = Path.Combine(_root, "settings.json");
        var shown = new VaultProfile { Name = "Shown", EncryptedFolder = "googledrive:aaa", ExplorerSync = true, SyncFolder = Path.Combine(_root, "CryptDrive", "Shown") };
        var off = new VaultProfile { Name = "Off", EncryptedFolder = "googledrive:bbb", ExplorerSync = false, SyncFolder = Path.Combine(_root, "CryptDrive", "Off") };
        var noFolder = new VaultProfile { Name = "仕事", EncryptedFolder = "googledrive:ccc", ExplorerSync = false };
        var elsewhere = new VaultProfile { Name = "Local", EncryptedFolder = Path.Combine(_root, "local-vault") };
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new AppSettings { Vaults = [shown, off, noFolder, elsewhere] }));
        AppSettings.PathForTesting.Value = path;
        try
        {
            var read = AppSettings.Load().Vaults;
            Assert.Equal(shown, read[0]);
            Assert.True(read[1].ExplorerSync);
            Assert.Equal(off.SyncFolder, read[1].SyncFolder);
            Assert.True(read[2].ExplorerSync);
            Assert.Equal(Path.Combine(_root, "CryptDrive", "仕事"), read[2].SyncFolder);
            Assert.Equal(elsewhere, read[3]);
            // Kept: the file says so now, and saving settings without a folder gives the same one.
            Assert.Equal(read[2].SyncFolder, System.Text.Json.JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path))!.Vaults[2].SyncFolder);
            Directory.CreateDirectory(read[2].SyncFolder);
            File.WriteAllText(Path.Combine(read[2].SyncFolder, "placeholder.txt"), "x");
            Assert.Equal(read[2].SyncFolder, AppSettings.Load().Vaults[2].SyncFolder);
            // Saved by whatever code with it off, it is written on.
            (AppSettings.Load() with { Vaults = [off] }).Save();
            Assert.DoesNotContain("\"ExplorerSync\": false", File.ReadAllText(path));
            Assert.True(AppSettings.Load().Vaults.Single().ExplorerSync);
        }
        finally { AppSettings.PathForTesting.Value = null; }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}

// ---------------------------------------------------------------- VaultRemovalTests.cs
/// <summary>
/// Taking a vault off this PC ("一覧から削除") and deleting it: the vault's folder on this PC goes with the vault's files
/// in it (files kept or opened here too, each still as it was found in sync with the vault), never what a link inside it
/// points at, never a folder that is not the vault's own, and never a file not in Google Drive yet (LocalCleanup).
/// </summary>
public sealed class VaultRemovalTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "removal", Guid.NewGuid().ToString("N"));

    public VaultRemovalTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A junction (no privilege needed, unlike a symbolic link), made without a window; false when it could not be made.</summary>
    private static bool Junction(string link, string target)
    {
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        mklink.WaitForExit(10_000);
        return Directory.Exists(link);
    }

    [Fact]
    public void AVaultsFolderGoesWithTheVaultsFilesButNeverWhatALinkPointsAt()
    {
        var folder = Path.Combine(_root, "CryptDrive", "保管庫");
        Directory.CreateDirectory(Path.Combine(folder, "Docs", "Deep"));
        Directory.CreateDirectory(Path.Combine(folder, "Empty", "Inside"));
        // The vault's files kept or opened here (their data on this PC), a read-only one (git's objects), a hidden one.
        File.WriteAllText(Path.Combine(folder, "kept.txt"), "kept on this PC");
        File.WriteAllText(Path.Combine(folder, "Docs", "Deep", "opened.pdf"), "opened");
        var readOnly = Path.Combine(folder, "Docs", "object");
        File.WriteAllText(readOnly, "git object");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var hidden = Path.Combine(folder, "desktop.ini");
        File.WriteAllText(hidden, "[.ShellClassInfo]");
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        var verified = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(path => LocalCleanup.Verified.InSync(path)).OfType<LocalCleanup.Verified>().ToList();
        Assert.Equal(4, verified.Count);

        Assert.True(VaultCatalog.DeleteVaultFolder(folder, [], verified, []));
        Assert.False(Directory.Exists(folder));
        Assert.True(Directory.Exists(Path.Combine(_root, "CryptDrive")));
        // A folder already gone is fine too.
        Assert.True(VaultCatalog.DeleteVaultFolder(folder, [], [], []));
    }

    [Fact]
    public void WhatIsNotOnTheListStaysWithItsFolders()
    {
        var folder = Path.Combine(_root, "CryptDrive", "保管庫");
        Directory.CreateDirectory(Path.Combine(folder, "Docs"));
        Directory.CreateDirectory(Path.Combine(folder, ".venv", "Lib"));
        var sent = Path.Combine(folder, "Docs", "sent.txt");
        File.WriteAllText(sent, "in the vault");
        var changed = Path.Combine(folder, "Docs", "changed.txt");
        File.WriteAllText(changed, "in the vault");
        var verified = new[] { sent, changed }.Select(path => LocalCleanup.Verified.InSync(path)).OfType<LocalCleanup.Verified>().ToList();
        // Changed after it was found in the vault, made here a moment ago, kept on this PC only on purpose: never the vault's.
        File.WriteAllText(changed, "changed here since");
        File.SetLastWriteTimeUtc(changed, DateTime.UtcNow.AddMinutes(5));
        var madeSince = Path.Combine(folder, "made-since.txt");
        File.WriteAllText(madeSince, "made after the check");
        // Links inside it point at folders that are not the vault's: they stay, with what is in them.
        var outside = Path.Combine(_root, "Outside");
        Directory.CreateDirectory(outside);
        var outsideFile = Path.Combine(outside, "mine.txt");
        File.WriteAllText(outsideFile, "not the vault's");
        var hasJunction = Junction(Path.Combine(folder, "Docs", "Junction"), outside);
        // A list that names a file outside the folder is not followed out of it.
        var elsewhere = Path.Combine(_root, "elsewhere.txt");
        File.WriteAllText(elsewhere, "not in the folder");

        Assert.False(VaultCatalog.DeleteVaultFolder(folder, [], [.. verified, LocalCleanup.Verified.InSync(elsewhere)!], [".venv"]));

        Assert.False(File.Exists(sent));
        Assert.Equal("changed here since", File.ReadAllText(changed));
        Assert.Equal("made after the check", File.ReadAllText(madeSince));
        Assert.True(Directory.Exists(Path.Combine(folder, ".venv", "Lib")));
        Assert.Equal("not the vault's", File.ReadAllText(outsideFile));
        Assert.True(File.Exists(elsewhere));
        Assert.True(hasJunction, "the junction of the test could not be made");
        Assert.True(Directory.Exists(Path.Combine(folder, "Docs", "Junction")));
    }

    [Fact]
    public void AFolderThatIsNotTheVaultsOwnIsNeverDeleted()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var other = new VaultProfile { Id = "other", SyncFolder = Path.Combine(_root, "CryptDrive", "Other") };
        foreach (var refused in new[]
                 {
                     "", "relative\\folder", Path.GetPathRoot(_root)!, Path.Combine(Path.GetPathRoot(_root)!, "OnlyOneLevel"),
                     profile, VaultCatalog.DefaultSyncParent, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                     Path.Combine(_root, "CryptDrive"), other.SyncFolder, Path.Combine(other.SyncFolder, "Inside")
                 })
        {
            Assert.NotNull(VaultCatalog.VaultFolderDeletionProblem(refused, [other]));
            if (refused.Length > 0 && Path.IsPathFullyQualified(refused) && Directory.Exists(refused))
                Assert.False(VaultCatalog.DeleteVaultFolder(refused, [other], [], []));
        }
        Assert.True(Directory.Exists(profile));
        Assert.Null(VaultCatalog.VaultFolderDeletionProblem(Path.Combine(_root, "CryptDrive", "Mine"), [other]));
        Assert.Null(VaultCatalog.VaultFolderDeletionProblem(Path.Combine(VaultCatalog.DefaultSyncParent, "保管庫"), [other]));
    }

    [Fact]
    public void FilesNotSentYetAreFoundWithoutOpeningThem()
    {
        var folder = Path.Combine(_root, "Vault");
        Assert.False(CloudFilesProvider.HasUnsentFiles(folder, []));
        Directory.CreateDirectory(Path.Combine(folder, "Empty", "Inside"));
        Assert.False(CloudFilesProvider.HasUnsentFiles(folder, []));
        // A file of a folder kept on this PC only on purpose (.venv) is not waiting to be sent.
        Directory.CreateDirectory(Path.Combine(folder, ".venv"));
        File.WriteAllText(Path.Combine(folder, ".venv", "pyvenv.cfg"), "home");
        Assert.False(CloudFilesProvider.HasUnsentFiles(folder, [".venv"]));
        // A file made here that is no placeholder (never sent) is.
        File.WriteAllText(Path.Combine(folder, "Empty", "new.txt"), "made here");
        Assert.True(CloudFilesProvider.HasUnsentFiles(folder, [".venv"]));
        // A link is not followed: what it points at is not the vault's.
        File.Delete(Path.Combine(folder, "Empty", "new.txt"));
        var outside = Path.Combine(_root, "Outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "mine.txt"), "x");
        if (Junction(Path.Combine(folder, "Junction"), outside)) Assert.False(CloudFilesProvider.HasUnsentFiles(folder, [".venv"]));
    }

    [Fact]
    public void PartialDirty_cloud_placeholder_is_preserved_by_HideWhileLocked_IsUnsentReparseFile_and_CloudOnlyFiles()
    {
        const uint partialDirtyTag = 0x9000001Au; // IO_REPARSE_TAG_CLOUD: PARTIAL | PARTIALLY_ON_DISK, IN_SYNC = 0
        const uint inSyncCloudTag = 0x9000601Au;  // IO_REPARSE_TAG_CLOUD_6: IN_SYNC = 1, PARTIAL = 1
        const uint recallAttrs = 0x00403620u;     // Archive | SparseFile | ReparsePoint | Offline | RecallOnDataAccess
        const uint pinnedBit = 0x00080000u;

        // 1. CloudFilesProvider.IsUnsentReparseFile MUST inspect IN_SYNC even when RecallOnDataAccess|Offline are set.
        Assert.True(CloudFilesProvider.IsUnsentReparseFile(
            (FileAttributes)recallAttrs,
            linkTarget: null,
            () => FileHandles.IsInSyncState(recallAttrs, partialDirtyTag)));
        Assert.False(CloudFilesProvider.IsUnsentReparseFile(
            (FileAttributes)recallAttrs,
            linkTarget: null,
            () => FileHandles.IsInSyncState(recallAttrs, inSyncCloudTag)));

        var prevAttr = FileHandles.AttributeTagExForTesting.Value;
        var prevMark = LockedExplorerFolder.MarkFolderForTesting;
        try
        {
            LockedExplorerFolder.MarkFolderForTesting = Path.Combine(_root, "partial-marks");

            // 2. LockedExplorerFolder.HideWhileLocked MUST keep a partial-dirty placeholder (IN_SYNC = 0) and a pinned placeholder,
            //    while genuinely deleting a clean IN_SYNC cloud-only placeholder on the same code path.
            var dirtyDir = Directory.CreateDirectory(Path.Combine(_root, "hide-dirty")).FullName;
            var dirtyFile = Path.Combine(dirtyDir, "partial-dirty.bin");
            File.WriteAllBytes(dirtyFile, "unsent local edit"u8.ToArray());
            File.SetAttributes(dirtyFile, FileAttributes.Archive | FileAttributes.Offline);

            FileHandles.AttributeTagExForTesting.Value = _ => (true, 0, recallAttrs, partialDirtyTag);
            var dirtyResult = LockedExplorerFolder.HideWhileLocked(dirtyDir, "dirty-test");
            Assert.NotNull(dirtyResult);
            Assert.Equal(0, dirtyResult!.FilesRemoved);
            Assert.True(File.Exists(dirtyFile));

            FileHandles.AttributeTagExForTesting.Value = _ => (true, 0, recallAttrs | pinnedBit, inSyncCloudTag);
            var pinnedResult = LockedExplorerFolder.HideWhileLocked(dirtyDir, "pinned-test");
            Assert.NotNull(pinnedResult);
            Assert.Equal(0, pinnedResult!.FilesRemoved);
            Assert.True(File.Exists(dirtyFile));

            var cleanDir = Directory.CreateDirectory(Path.Combine(_root, "hide-clean")).FullName;
            var cleanFile = Path.Combine(cleanDir, "clean-stub.bin");
            File.WriteAllBytes(cleanFile, []);
            File.SetAttributes(cleanFile, FileAttributes.Archive | FileAttributes.Offline);

            FileHandles.AttributeTagExForTesting.Value = _ => (true, 0, recallAttrs, inSyncCloudTag);
            var cleanResult = LockedExplorerFolder.HideWhileLocked(cleanDir, "clean-test");
            Assert.NotNull(cleanResult);
            Assert.Equal(1, cleanResult!.FilesRemoved);
            Assert.False(File.Exists(cleanFile));

            // 3. VaultCatalog.CloudOnlyFiles & RemoveRenamedLeftover MUST require IN_SYNC and preserve partial-dirty placeholders.
            var renameDir = Directory.CreateDirectory(Path.Combine(_root, "rename-dirty")).FullName;
            var renameDirty = Path.Combine(renameDir, "partial-dirty.bin");
            File.WriteAllBytes(renameDirty, "unsent rename edit"u8.ToArray());
            File.SetAttributes(renameDirty, FileAttributes.Archive | FileAttributes.Offline);

            FileHandles.AttributeTagExForTesting.Value = _ => (true, 0, recallAttrs, partialDirtyTag);
            Assert.Empty(VaultCatalog.CloudOnlyFiles(renameDir, []));
            var emptySnap = new VaultCatalog.RenamedFolderSnapshot([], [], []);
            Assert.False(VaultCatalog.RemoveRenamedLeftover(renameDir, emptySnap));
            Assert.True(File.Exists(renameDirty));

            FileHandles.AttributeTagExForTesting.Value = _ => (true, 0, recallAttrs, inSyncCloudTag);
            var cleanReceipts = VaultCatalog.CloudOnlyFiles(renameDir, []);
            Assert.Single(cleanReceipts);
            Assert.True(VaultCatalog.RemoveRenamedLeftover(renameDir, emptySnap));
            Assert.False(File.Exists(renameDirty));
        }
        finally
        {
            FileHandles.AttributeTagExForTesting.Value = prevAttr;
            LockedExplorerFolder.MarkFolderForTesting = prevMark;
        }
    }
}
