using CryptDrive.Crypto;
using CryptDrive.Upload;
using CryptDrive.Vault;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The direct upload's preparation that runs without a window (the destination folder in the vault), and pausing a
/// transfer: <see cref="TransferJob.Pause"/>, <see cref="TransferJob.Resume"/> and <see cref="TransferJob.Cancel"/> on the
/// streams the queue reads through.
/// </summary>
public sealed class TransferQueueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CryptDriveTransferQueueTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void SizesReadLikeExplorers()
    {
        Assert.Equal("0 KB", FileSizes.Format(0));
        Assert.Equal("1 KB", FileSizes.Format(1));
        Assert.Equal("2 KB", FileSizes.Format(1025));
        Assert.Equal("10.0 GB", FileSizes.Format(10L * 1024 * 1024 * 1024));
    }

    /// <summary>What moves (the flyout's lines, the transfer window's items left) reads as Windows' copy dialog: three figures.</summary>
    [Fact]
    public void AmountsMovingReadInThreeFigures()
    {
        Assert.Equal("0 B", FileSizes.Short(0));
        Assert.Equal("500 B", FileSizes.Short(500));
        Assert.Equal("1.00 KB", FileSizes.Short(1024));
        Assert.Equal("12.5 KB", FileSizes.Short(12_800));
        Assert.Equal("734 MB", FileSizes.Short(734L << 20));
        Assert.Equal("1.18 GB", FileSizes.Short(1210L << 20));
        Assert.Equal("0.98 MB", FileSizes.Short(1000 * 1024));
        Assert.Equal("2.00 TB", FileSizes.Short(2L << 40));
        // The flyout's line under "CryptDrive" leaves the speed to the lines below (the tooltip has it).
        var busy = new TransferActivity(1, 58, "18.4 MB/秒", 0, 0, null);
        Assert.Equal("↑ アップロード 1 件 58% 18.4 MB/秒", busy.Summary);
        Assert.Equal("↑ アップロード 1 件 58%", busy.BriefSummary);
        Assert.Equal(busy.BriefSummary, ActivityFeed.Status(busy, signedIn: true, problems: 0));
    }

    // ---------------------------------------------------------------- pausing (the transfer window's ⏸ / ▶ / ✕)

    private static TransferJob RunningJob()
    {
        var job = new TransferJob("a.txt をアップロード", "文書", (_, _) => Task.CompletedTask, "vault") { Kind = TransferKind.Upload };
        job.State = TransferState.Running;
        return job;
    }

    [Fact]
    public async Task APausedJobWaitsUntilItIsResumed()
    {
        var job = RunningJob();
        Assert.False(job.IsPaused);
        Assert.True(job.WaitIfPausedAsync(job.Token).IsCompletedSuccessfully);

        var changed = new List<string?>();
        job.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.True(job.Pause());
        Assert.False(job.Pause());
        Assert.True(job.IsPaused);
        Assert.Contains(nameof(TransferJob.IsPaused), changed);
        Assert.Equal("一時停止中", job.StateText);

        var waiting = job.WaitIfPausedAsync(job.Token);
        await Task.Delay(150);
        Assert.False(waiting.IsCompleted);
        Assert.True(job.PausedTime >= TimeSpan.FromMilliseconds(100));

        Assert.True(job.Resume());
        Assert.False(job.Resume());
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(job.IsPaused);
        Assert.Equal("実行中", job.StateText);
        // (the time paused stays counted, and stops growing)
        var paused = job.PausedTime;
        await Task.Delay(50);
        Assert.Equal(paused, job.PausedTime);
    }

    [Fact]
    public async Task CancelEndsAPausedJobAtOnce()
    {
        var job = RunningJob();
        job.Pause();
        var waiting = job.WaitIfPausedAsync(job.Token);
        Assert.False(waiting.IsCompleted);
        job.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(job.IsPaused);
        // Called off: it cannot be paused again, and whatever waits throws.
        Assert.False(job.Pause());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.WaitIfPausedAsync(job.Token));
    }

    [Fact]
    public async Task ALockedVaultEndsAPausedTransferThroughItsToken()
    {
        // (a vault locked cancels its jobs' tokens: a paused stream stops at once, it is not left waiting)
        var job = RunningJob();
        using var locked = new CancellationTokenSource();
        job.Pause();
        var waiting = job.WaitIfPausedAsync(locked.Token);
        locked.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(job.IsPaused);
    }

    [Fact]
    public void AJobThatEndedIsNeverLeftPausedNorPausedAgain()
    {
        var waitingJob = new TransferJob("b", "", (_, _) => Task.CompletedTask);
        Assert.True(waitingJob.Pause());
        Assert.Equal("一時停止中", waitingJob.StateText);
        waitingJob.State = TransferState.Running;
        waitingJob.State = TransferState.Completed;
        Assert.False(waitingJob.IsPaused);
        Assert.False(waitingJob.Pause());
    }

    [Fact]
    public async Task TheUploadStreamStopsBetweenChunksWhilePausedAndGoesOnWhereItStopped()
    {
        var job = RunningJob();
        var data = Enumerable.Range(0, 64).Select(index => (byte)index).ToArray();
        await using var stream = new TransferQueue.PausingStream(new MemoryStream(data), job, job.Token);
        var buffer = new byte[16];
        Assert.Equal(16, await stream.ReadAsync(buffer));
        Assert.Equal(data[..16], buffer);

        job.Pause();
        var next = stream.ReadAsync(buffer).AsTask();
        await Task.Delay(150);
        Assert.False(next.IsCompleted);
        job.Resume();
        Assert.Equal(16, await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(data[16..32], buffer);

        // A synchronous read waits as well (on its own thread), and a cancel ends it.
        job.Pause();
        var blocked = Task.Run(() => stream.Read(buffer, 0, 16));
        await Task.Delay(150);
        Assert.False(blocked.IsCompleted);
        job.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ThePausableSourceIsTheFileItselfReadThroughThePausingStream()
    {
        var file = Path.Combine(_root, "a.txt");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(file, "hello");
        var job = RunningJob();
        var inner = new CryptDrive.Explorer.LocalTransferSource(file);
        var source = new TransferQueue.PausableSource(inner, job, job.Token);
        Assert.Equal(("a.txt", false, 5L, file), (source.Name, source.IsDirectory, source.Length, source.LocalPath));
        await using var stream = await source.OpenReadAsync(CancellationToken.None);
        Assert.IsType<TransferQueue.PausingStream>(stream);
        using var reader = new StreamReader(stream);
        Assert.Equal("hello", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task PausingStream_delegates_seek_and_position_while_preserving_pause_and_cancel()
    {
        var job = RunningJob();
        var data = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        await using var seekable = new TransferQueue.PausingStream(new MemoryStream(data), job, job.Token);
        Assert.True(seekable.CanSeek);
        Assert.Equal(10, seekable.Seek(10, SeekOrigin.Begin));
        Assert.Equal(10, seekable.Position);
        seekable.Position = 16;
        Assert.Equal(16, seekable.Position);

        // Pause still blocks reads after seeking.
        job.Pause();
        var buffer = new byte[8];
        var pending = seekable.ReadAsync(buffer).AsTask();
        await Task.Delay(120);
        Assert.False(pending.IsCompleted);
        job.Resume();
        Assert.Equal(8, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(data[16..24], buffer);

        // Non-seekable inner stream stays CanSeek == false.
        await using var nonSeekable = new TransferQueue.PausingStream(new NonSeekableMemoryStream(data), job, job.Token);
        Assert.False(nonSeekable.CanSeek);
    }

    private sealed class NonSeekableMemoryStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    /// <summary>
    /// A move or copy inside a vault (CryptDrive's explorer's paste) is a job of its own: one item after the other, the
    /// item being moved and the items done shown as it goes, paused between two items, never waiting behind an upload,
    /// and the items that failed told once it is over (the others still done).
    /// </summary>
    [Fact]
    public async Task AMoveRunsItemByItemPausesBetweenItemsAndTellsWhatFailed()
    {
        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var queue = new TransferQueue(dispatcher!);
            // (an upload that never ends holds the queue: the move does not wait behind it)
            var blocker = queue.Enqueue(new TransferJob("big をアップロード", "", (_, token) => Task.Delay(Timeout.Infinite, token), "vault"));
            var done = new List<string>();
            var second = new TaskCompletionSource();
            IReadOnlyList<string>? failed = null;
            var told = new TaskCompletionSource();
            var job = dispatcher!.Invoke(() => queue.VaultItems(TransferKind.Move, "vault", "to",
            [
                new VaultItemStep("a.txt", _ => { lock (done) done.Add("a.txt"); return Task.CompletedTask; }),
                new VaultItemStep("b.txt", async _ => { await second.Task; lock (done) done.Add("b.txt"); }),
                new VaultItemStep("c.txt", _ => throw new IOException("gone")),
            ], failures => { failed = failures; told.TrySetResult(); }));
            Assert.Equal(TransferKind.Move, job.Kind);
            Assert.False(job.Queued);
            Assert.Equal("3 個の項目 を移動", job.Title);
            for (var wait = 0; job.Progress?.CurrentFile != "b.txt" && wait < 200; wait++) await Task.Delay(20);
            Assert.Equal(("b.txt", 1, 3), (job.Progress!.CurrentFile, job.Progress.ItemsDone, job.Progress.ItemsTotal));
            // Paused while "b.txt" moves: it ends, and nothing more starts until resumed.
            Assert.True(dispatcher.Invoke(job.Pause));
            second.SetResult();
            await Task.Delay(200);
            Assert.Equal(["a.txt", "b.txt"], done);
            Assert.True(job.IsActive);
            dispatcher.Invoke(() => job.Resume());
            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            await told.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(["c.txt: gone"], failed);
            Assert.Equal((3, 3), (job.Progress!.ItemsDone, job.Progress.ItemsTotal));
            Assert.True(blocker.IsActive);
            blocker.Cancel();
            await blocker.Finished.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    [Fact]
    public async Task Upload_reports_immediate_local_progress_and_starts_first_file_without_precreating_sibling_folders()
    {
        var sourceRoot = Path.Combine(_root, "nested-tree");
        for (var i = 1; i <= 6; i++)
        {
            var sub = Path.Combine(sourceRoot, $"dir{i}", "leaf");
            Directory.CreateDirectory(sub);
            await File.WriteAllBytesAsync(Path.Combine(sub, $"file{i}.bin"), new byte[1024]);
        }
        Directory.CreateDirectory(Path.Combine(sourceRoot, "empty-sib", "deep-empty"));

        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var listGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fs = new TrackingNestedFolderFs(listStarted: listStarted, listGate: listGate.Task);
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() => queue.Upload(
                fs,
                [new CryptDrive.Explorer.LocalTransferSource(sourceRoot, requireReceipt: false)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: false));

            // Initial progress must already be reported from local pre-count even while the very first remote ListAsync is blocked.
            await listStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var wait = 0; job.Progress is null && wait < 100; wait++) await Task.Delay(10);
            Assert.NotNull(job.Progress);
            var figures = CryptDrive.Windows.TransferProgressFigures.Of(job);
            Assert.False(figures.Counting);
            Assert.Equal(6UL, figures.ItemsTotal);
            Assert.Equal(6UL * 1024UL, figures.SizeTotal);
            Assert.Equal("nested-tree", job.Progress!.CurrentFile);
            Assert.Equal(0, fs.FilesWritten);

            listGate.SetResult();
            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(6, fs.FilesWritten);
            // File #1 must begin uploading after creating ONLY its 3 ancestor folders (not sibling folders dir2..dir6 or empty-sib).
            Assert.NotNull(fs.FoldersCreatedBeforeFirstFile);
            Assert.Equal(3, fs.FoldersCreatedBeforeFirstFile!.Count);
            Assert.Equal("nested-tree", fs.FoldersCreatedBeforeFirstFile[0]);
            Assert.DoesNotContain(fs.FoldersCreatedBeforeFirstFile, f => f.Contains("empty-sib", StringComparison.Ordinal));
            // Empty subfolders are still created with valid parent DirectoryKeys before completion.
            Assert.Contains("nested-tree/empty-sib", fs.CreatedFolders);
            Assert.Contains("nested-tree/empty-sib/deep-empty", fs.CreatedFolders);
            Assert.Equal(0, fs.WarmTreeCalls);
            Assert.Empty(fs.ParentKeyMismatches);
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    [Fact]
    public async Task Upload_merging_into_existing_folder_calls_WarmTreeAsync_once_while_showing_live_progress()
    {
        var sourceRoot = Path.Combine(_root, "ExistingTree");
        Directory.CreateDirectory(Path.Combine(sourceRoot, "Sub1"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "Sub2"));
        await File.WriteAllBytesAsync(Path.Combine(sourceRoot, "Sub1", "a.bin"), new byte[2048]);
        await File.WriteAllBytesAsync(Path.Combine(sourceRoot, "Sub2", "b.bin"), new byte[3072]);

        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var warmStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var warmGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var existingListings = new Dictionary<string, IReadOnlyList<CryptDrive.Explorer.VaultFsItem>>(StringComparer.Ordinal)
            {
                [""] = [new CryptDrive.Explorer.VaultFsItem("ExistingTree", "ExistingTree", true, 0, DateTime.UtcNow)],
                ["ExistingTree"] =
                [
                    new CryptDrive.Explorer.VaultFsItem("ExistingTree/Sub1", "Sub1", true, 0, DateTime.UtcNow),
                    new CryptDrive.Explorer.VaultFsItem("ExistingTree/Sub2", "Sub2", true, 0, DateTime.UtcNow),
                ],
                ["ExistingTree/Sub1"] = [],
                ["ExistingTree/Sub2"] = [],
            };
            var fs = new TrackingNestedFolderFs(warmStarted: warmStarted, warmGate: warmGate.Task, existingListings: existingListings);
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() => queue.Upload(
                fs,
                [new CryptDrive.Explorer.LocalTransferSource(sourceRoot, requireReceipt: false)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: false));

            // While WarmTreeAsync is running (before conflict scan or any file write), job.Progress is already live.
            await warmStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var wait = 0; job.Progress is null && wait < 100; wait++) await Task.Delay(10);
            Assert.NotNull(job.Progress);
            var figures = CryptDrive.Windows.TransferProgressFigures.Of(job);
            Assert.False(figures.Counting);
            Assert.Equal(2UL, figures.ItemsTotal);
            Assert.Equal(5120UL, figures.SizeTotal);
            Assert.Equal(0, fs.FilesWritten);

            warmGate.SetResult();
            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(1, fs.WarmTreeCalls);
            Assert.Equal(2, fs.FilesWritten);
            Assert.Empty(fs.ParentKeyMismatches);
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    [Fact]
    public async Task ScanUploadConflictsAsync_in_nested_destination_stops_at_MaxDepth()
    {
        const string destination = "A/B";
        const int baseDepth = 2; // "A/B" -> top-level item has 2 slashes ("A/B/d0")
        var maxLocalLevels = DriveNameCodec.MaxDepth - baseDepth; // d0..d{maxLocalLevels-1} are < MaxDepth; d{maxLocalLevels} is == MaxDepth

        // Build remote listings and matching local fake sources down to depth MaxDepth + 1.
        var listings = new Dictionary<string, IReadOnlyList<CryptDrive.Explorer.VaultFsItem>>(StringComparer.Ordinal);
        var listedPaths = new List<string>();
        string PathAt(int level) => destination + "/" + string.Join('/', Enumerable.Range(0, level + 1).Select(i => $"d{i}"));

        listings[destination] = [new CryptDrive.Explorer.VaultFsItem(PathAt(0), "d0", true, 0, DateTime.UtcNow)];
        for (var level = 0; level <= maxLocalLevels; level++)
        {
            var cur = PathAt(level);
            var items = new List<CryptDrive.Explorer.VaultFsItem>
            {
                new(PathAt(level + 1), $"d{level + 1}", true, 0, DateTime.UtcNow)
            };
            if (level == maxLocalLevels - 1)
                items.Add(new(cur + "/ok.txt", "ok.txt", false, 1, DateTime.UtcNow));
            if (level == maxLocalLevels)
                items.Add(new(cur + "/too-deep.txt", "too-deep.txt", false, 1, DateTime.UtcNow));
            listings[cur] = items;
        }

        FakeTransferSource BuildSource(int level)
        {
            if (level > maxLocalLevels) return new FakeTransferSource($"d{level}", true, []);
            var children = new List<CryptDrive.Explorer.ITransferSource> { BuildSource(level + 1) };
            if (level == maxLocalLevels - 1) children.Add(new FakeTransferSource("ok.txt", false, []));
            if (level == maxLocalLevels) children.Add(new FakeTransferSource("too-deep.txt", false, []));
            return new FakeTransferSource($"d{level}", true, children);
        }

        var fs = new TrackingNestedFolderFs(existingListings: listings);
        var conflicts = await TransferQueue.ScanUploadConflictsAsync(
            fs,
            [BuildSource(0)],
            destination,
            localOnly: [],
            entriesAsync: async (folder, ct) =>
            {
                lock (listedPaths) listedPaths.Add(folder);
                var items = await fs.ListAsync(folder, ct);
                return items.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
            });

        Assert.Single(conflicts);
        Assert.EndsWith("/ok.txt", conflicts[0], StringComparison.Ordinal);
        Assert.DoesNotContain(conflicts, c => c.EndsWith("/too-deep.txt", StringComparison.Ordinal));
        Assert.DoesNotContain(listedPaths, p => p.Count(c => c == '/') >= DriveNameCodec.MaxDepth);
    }

    private sealed class FakeTransferSource(string name, bool isDirectory, IReadOnlyList<CryptDrive.Explorer.ITransferSource> children) : CryptDrive.Explorer.ITransferSource
    {
        public string Name => name;
        public bool IsDirectory => isDirectory;
        public long Length => 0;
        public DateTime? ModifiedUtc => null;
        public string? LocalPath => null;
        public CryptDrive.Explorer.OpenedSource? Opened => null;
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(Stream.Null);
        public Task<IReadOnlyList<CryptDrive.Explorer.ITransferSource>> ChildrenAsync(CancellationToken cancellationToken) => Task.FromResult(children);
    }

    [Fact]
    public async Task Cut_upload_creates_empty_subfolders_before_local_cleanup_removes_source()
    {
        var vaultFolder = Directory.CreateDirectory(Path.Combine(_root, "cut-empty-vault")).FullName;
        await using var fs = new CryptDrive.Vault.BackendVaultFileSystem("cut-empty", "Vault", new CryptDrive.Vault.LocalFolderPassthroughBackend(vaultFolder));

        var sourceRoot = Path.Combine(_root, "cut-tree");
        Directory.CreateDirectory(Path.Combine(sourceRoot, "sub-with-file"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "empty-a", "empty-b"));
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "sub-with-file", "hello.txt"), "hello");

        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() => queue.Upload(
                fs,
                [new CryptDrive.Explorer.LocalTransferSource(sourceRoot, requireReceipt: true)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: true,
                provenOutside: true));

            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(0, job.KeptSources);
            Assert.NotNull(await fs.FindAsync("cut-tree/sub-with-file/hello.txt"));
            Assert.NotNull(await fs.FindAsync("cut-tree/empty-a"));
            Assert.NotNull(await fs.FindAsync("cut-tree/empty-a/empty-b"));
            Assert.False(Directory.Exists(sourceRoot));
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    [Fact]
    public async Task Empty_folder_only_upload_advances_item_progress_to_completion()
    {
        var sourceRoot = Path.Combine(_root, "empty-tree");
        Directory.CreateDirectory(Path.Combine(sourceRoot, "a"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "b", "c"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "d"));

        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var fs = new TrackingNestedFolderFs();
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() => queue.Upload(
                fs,
                [new CryptDrive.Explorer.LocalTransferSource(sourceRoot, requireReceipt: false)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: false));

            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.NotNull(job.Progress);
            Assert.Equal(0L, job.Progress!.BytesTotal);
            Assert.Equal(5, job.Progress.ItemsTotal);
            Assert.Equal(5, job.Progress.ItemsDone);
            Assert.Equal(100.0, CryptDrive.Windows.TransferProgressFigures.Of(job).Percent);
            Assert.True(fs.MaxConcurrentFolderCreates >= 2, $"expected depth-level concurrency >= 2 for empty folders, observed {fs.MaxConcurrentFolderCreates}");
            Assert.Empty(fs.ParentKeyMismatches);
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    /// <summary>S2-7: Windows ends the session while "Replace or skip files" is open: the upload stops at once, though the window's thread is the one that waits for it (never the whole timeout).</summary>
    [Fact]
    public async Task The_session_ending_stops_an_upload_that_waits_for_the_conflict_dialog_at_once()
    {
        var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>();
        var thread = new Thread(() => { ready.SetResult(System.Windows.Threading.Dispatcher.CurrentDispatcher); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task;
        try
        {
            var file = Path.Combine(_root, "same.txt");
            Directory.CreateDirectory(_root);
            await File.WriteAllTextAsync(file, "incoming");
            var fs = new TrackingNestedFolderFs(existingListings: new Dictionary<string, IReadOnlyList<CryptDrive.Explorer.VaultFsItem>> { [""] = [new("same.txt", "same.txt", false, 1, DateTime.UtcNow)] });
            var queue = new TransferQueue(dispatcher);
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialog = dispatcher.Invoke(() => new System.Windows.Threading.DispatcherFrame());
            var job = dispatcher.Invoke(() => queue.Upload(fs, [new CryptDrive.Explorer.LocalTransferSource(file, requireReceipt: false)], "", ExistingFilePolicy.Skip, conflictingNames: null, deleteSources: false,
                resolveConflicts: (_, ct) => dispatcher.InvokeAsync(() =>
                {
                    opened.TrySetResult();
                    System.Windows.Threading.Dispatcher.PushFrame(dialog);
                    return (ExistingFilePolicy?)null;
                }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task));
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var stopped = await dispatcher.InvokeAsync(() =>
            {
                queue.StopAllForSessionEnding(TimeSpan.FromSeconds(3));
                return job.WorkStopped.IsCompleted;
            });
            Assert.True(stopped, "the upload still waited for the dialog when the session's time was up");
            dialog.Continue = false;
            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Canceled, job.State);
            Assert.Equal(0, fs.FilesWritten);
        }
        finally { dispatcher.InvokeShutdown(); }
    }

    private sealed class TrackingNestedFolderFs(
        TaskCompletionSource? folderStarted = null,
        Task? folderGate = null,
        TaskCompletionSource? listStarted = null,
        Task? listGate = null,
        TaskCompletionSource? warmStarted = null,
        Task? warmGate = null,
        IReadOnlyDictionary<string, IReadOnlyList<CryptDrive.Explorer.VaultFsItem>>? existingListings = null) : CryptDrive.Explorer.IVaultFileSystem
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CryptDrive.Explorer.DirectoryKey> _keys =
            new(StringComparer.Ordinal) { [""] = new("fs", CryptDrive.Explorer.DirectoryKey.Top) };
        private readonly object _logLock = new();
        public readonly System.Collections.Concurrent.ConcurrentBag<string> ParentKeyMismatches = [];
        public List<string> CreatedFolders { get; } = [];
        public List<string>? FoldersCreatedBeforeFirstFile { get; private set; }
        private int _active;
        public int MaxConcurrentFolderCreates;
        public int FilesWritten;
        public int WarmTreeCalls;

        public string FsId => "fs";
        public string DisplayName => "Vault";
        public event Action<string>? Changed { add { } remove { } }

        public async Task WarmTreeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref WarmTreeCalls);
            warmStarted?.TrySetResult();
            if (warmGate is not null) await warmGate.WaitAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<CryptDrive.Explorer.VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default)
        {
            listStarted?.TrySetResult();
            if (listGate is not null) await listGate.WaitAsync(cancellationToken);
            if (existingListings is not null && existingListings.TryGetValue(folder, out var items)) return items;
            return [];
        }

        public Task<CryptDrive.Explorer.VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<CryptDrive.Explorer.VaultFsItem?>(null);
        public Task CreateFolderAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<CryptDrive.Explorer.DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken cancellationToken = default) =>
            Task.FromResult<CryptDrive.Explorer.DirectoryKey?>(_keys.TryGetValue(folder, out var key) ? key : null);

        public async Task<CryptDrive.Explorer.DirectoryKey?> CreateFolderInAsync(string path, CryptDrive.Explorer.DirectoryKey? parent, CancellationToken cancellationToken)
        {
            folderStarted?.TrySetResult();
            if (folderGate is not null) await folderGate.WaitAsync(cancellationToken);
            var parentPath = VaultStorage.Parent(path);
            if (!_keys.TryGetValue(parentPath, out var expected) || parent != expected)
                ParentKeyMismatches.Add($"{path}: expected parent {expected}, got {parent}");
            var current = Interlocked.Increment(ref _active);
            int max;
            while (current > (max = Volatile.Read(ref MaxConcurrentFolderCreates)))
                Interlocked.CompareExchange(ref MaxConcurrentFolderCreates, current, max);
            try
            {
                await Task.Delay(30, cancellationToken);
                var created = new CryptDrive.Explorer.DirectoryKey(FsId, "id:" + path);
                _keys[path] = created;
                lock (_logLock) CreatedFolders.Add(path);
                return created;
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        public async Task<CryptDrive.Explorer.VaultFsItem?> WriteConfirmedAsync(string path, CryptDrive.Explorer.ITransferSource source, CryptDrive.Explorer.DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null)
        {
            lock (_logLock) FoldersCreatedBeforeFirstFile ??= [.. CreatedFolders];
            var parentPath = VaultStorage.Parent(path);
            if (!_keys.TryGetValue(parentPath, out var expected) || into != expected)
                ParentKeyMismatches.Add($"file {path}: expected parent {expected}, got {into}");
            await using var stream = await source.OpenReadAsync(cancellationToken);
            await stream.CopyToAsync(Stream.Null, cancellationToken);
            Interlocked.Increment(ref FilesWritten);
            return new CryptDrive.Explorer.VaultFsItem(path, VaultStorage.Name(path), false, source.Length, DateTime.UtcNow, "v1", "o1");
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<Stream>(Stream.Null);
        public Task WriteAsync(string path, CryptDrive.Explorer.ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingStorage(IVaultStorage inner) : IVaultStorage
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> FindCounts = new(StringComparer.Ordinal);
        public string Location => inner.Location;
        public bool IsRemote => inner.IsRemote;
        public StorageEntry? Find(string path) { FindCounts.AddOrUpdate(path, 1, (_, n) => n + 1); return inner.Find(path); }
        public Task<StorageEntry?> FindAsync(string path, CancellationToken cancellationToken = default) { FindCounts.AddOrUpdate(path, 1, (_, n) => n + 1); return inner.FindAsync(path, cancellationToken); }
        public IReadOnlyList<StorageEntry> List(string directory) => inner.List(directory);
        public Task<IReadOnlyList<StorageEntry>> ListAsync(string directory, CancellationToken cancellationToken = default) => inner.ListAsync(directory, cancellationToken);
        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
        public Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default) => inner.ReadAllBytesAsync(path, cancellationToken);
        public Task<byte[]> ReadSmallAsync(string path, CancellationToken cancellationToken = default) => inner.ReadSmallAsync(path, cancellationToken);
        public Task<IStorageReadSession> OpenReadSessionAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => inner.OpenReadSessionAsync(path, expectedVersion, cancellationToken);
        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);
        public Task WriteAllBytesAsync(string path, byte[] content, CancellationToken cancellationToken = default) => inner.WriteAllBytesAsync(path, content, cancellationToken);
        public Task WriteAsync(string path, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken) => inner.WriteAsync(path, length, modifiedUtc, write, cancellationToken);
        public Task<MutationResult> MutateAsync(StorageTarget expected, StorageMutation change, CancellationToken cancellationToken) => inner.MutateAsync(expected, change, cancellationToken);
        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => inner.CreateDirectoryAsync(path, cancellationToken);
        public void Forget(string path) => inner.Forget(path);
        public void Delete(string path) => inner.Delete(path);
        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteAsync(path, cancellationToken);
        public Task<bool> DeleteEmptyDirectoryAsync(string path, string? allowedFile = null, CancellationToken cancellationToken = default) => inner.DeleteEmptyDirectoryAsync(path, allowedFile, cancellationToken);
        public void Move(string oldPath, string newPath) => inner.Move(oldPath, newPath);
        public Task MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public void Dispose() => inner.Dispose();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
