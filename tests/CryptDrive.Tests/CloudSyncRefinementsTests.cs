using System.Text;
using System.Windows.Threading;
using CryptDrive.Explorer;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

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
