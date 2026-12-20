using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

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
