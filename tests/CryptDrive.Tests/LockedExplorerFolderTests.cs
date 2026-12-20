using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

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
    /// With Windows' Cloud Files for real (it registers a sync root of the tests' own, so it runs only when
    /// CRYPTDRIVE_CLOUD_FILES_TESTS=1): unlocked, the vault's names are placeholders and a file kept on this PC has its
    /// data; locked, the entry leaves Explorer and only the kept file (and a file made while locked) stays; unlocked again,
    /// every name is back, and the kept file is as it was.
    /// </summary>
    [Fact]
    public async Task LockingAndUnlockingWithWindowsCloudFiles()
    {
        if (Environment.GetEnvironmentVariable("CRYPTDRIVE_CLOUD_FILES_TESTS") != "1") return;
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
                provider.Pin("Docs/a.txt");
                var a = Path.Combine(syncRoot, "Docs", "a.txt");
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

        public void Add(string path, string text)
        {
            _files[path] = System.Text.Encoding.UTF8.GetBytes(text);
            Index.Entries[path] = new VaultEntry(path, false, _files[path].Length, _time);
        }

        public void AddDirectory(string path) => Index.Entries[path] = new VaultEntry(path, true, 0, _time);

        public bool Has(string path) => _files.ContainsKey(path);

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

        public async Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default)
        {
            using var copy = new MemoryStream();
            await plaintext.CopyToAsync(copy, cancellationToken);
            _files[vaultPath] = copy.ToArray();
            Index.Entries[vaultPath] = new VaultEntry(vaultPath, false, copy.Length, DateTimeOffset.UtcNow);
        }

        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            AddDirectory(vaultPath);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Deletes);
            _files.TryRemove(vaultPath, out _);
            Index.Entries.TryRemove(vaultPath, out _);
            return Task.CompletedTask;
        }

        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Index.Entries.TryGetValue(vaultPath, out var entry) && !entry.IsDirectory ? entry : null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
