using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Vanara.PInvoke;
using Xunit;
using static Vanara.PInvoke.CldApi;

namespace CryptDrive.Tests;

/// <summary>
/// The live check of 2026-12-05 (the owner's PC, a 712 MB video kept in a vault's Explorer folder): a lock (an edition
/// switched) before the video, kept here since the lock before, was made a placeholder again lost the lock's note of it
/// (<c>.in-sync.txt</c> was deleted as the folder was shown again); without the note and without an ancestor, too large to
/// compare, it was sent as a conflict copy ("(このPCで変更 …)"); and the file could never give way to the vault's version:
/// the check of its bytes read the protected handle of CfOpenFileWithOplock through .NET's RandomAccess, which refused it
/// ("BindHandle for ThreadPool failed", caught without a word), so a copy of the same 712 MB was sent again and again. The
/// notification area meanwhile said "ファイルをアップロードしています" with no name.
/// <para>
/// The tests marked so run against Windows' Cloud Files for real (they register sync roots of their own, in the temporary
/// folder): only when CRYPTDRIVE_CLOUD_FILES_TESTS=1, as <see cref="LockedExplorerFolderTests.LockingAndUnlockingWithWindowsCloudFiles"/>.
/// The others use stand-ins and always run.
/// </para>
/// </summary>
// (the marks' folder is shared with KeptInSyncTests and LockedExplorerFolderTests: not side by side)
[Collection(LanguageCollection.Name)]
public sealed class ConflictCopyLoopTests : IDisposable
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes Pinned = (FileAttributes)0x00080000;
    private readonly string _root = Path.Combine(TestIsolation.Root, "conflict-loop", Guid.NewGuid().ToString("N"));

    public ConflictCopyLoopTests()
    {
        Directory.CreateDirectory(_root);
        LockedExplorerFolder.MarkFolderForTesting = Path.Combine(_root, "marks");
    }

    public void Dispose()
    {
        LockedExplorerFolder.MarkFolderForTesting = null;
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool WithCloudFiles =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
        && File.Exists(Path.Combine(Environment.SystemDirectory, "cldapi.dll"))
        && !string.Equals(Environment.GetEnvironmentVariable("CRYPTDRIVE_CLOUD_FILES_TESTS"), "0", StringComparison.Ordinal);

    private static (StringWriter Capture, IDisposable Restore) CaptureStderr()
    {
        var original = Console.Error;
        var writer = new StringWriter();
        Console.SetError(writer);
        return (writer, new ActionDisposable(() => Console.SetError(original)));
    }

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    // ================================================================= a link is never sent (S3-6)

    /// <summary>S3-6: what a link in the folder leads to is never read nor sent, whether it was a link from the start or put at the path once it was looked at (a handle's own tag decides).</summary>
    [Theory]
    [InlineData(false, 0)] [InlineData(false, 1)] [InlineData(true, 0)] [InlineData(true, 1)]
    public async Task A_link_in_the_folder_is_never_read_nor_sent(bool changedInTheVault, int looksBeforeTheSwap)
    {
        const uint symlink = 0xA000000Cu, archive = 0x20u, reparse = 0x400u;
        var folder = Directory.CreateDirectory(Path.Combine(_root, "link")).FullName;
        var vault = new MemoryVault();
        if (changedInTheVault) vault.Add("secret.txt", "the vault's own"u8.ToArray());
        var activity = new ActivityLog();
        using var provider = new CloudFilesProvider(folder, vault)
        {
            VaultId = "vault-link", BaselineFile = Path.Combine(_root, "link.baseline"), Placeholders = new ScriptedPlaceholders(() => true), Activity = activity
        };
        var path = Path.Combine(folder, "secret.txt");
        File.WriteAllText(path, "what the link leads to, outside the folder");
        var looks = 0;
        var before = FileHandles.AttributeTagExForTesting.Value;
        FileHandles.AttributeTagExForTesting.Value = _ => Interlocked.Increment(ref looks) > looksBeforeTheSwap ? (true, 0, archive | reparse, symlink) : (true, 0, archive, 0u);
        try { await provider.UploadWhenReadyAsync(path); }
        finally { FileHandles.AttributeTagExForTesting.Value = before; }
        Assert.Empty(vault.Puts);
        if (looksBeforeTheSwap > 0) return; // (put there while it was sent: refused, and left alone from the next look on)
        Assert.Empty(activity.Snapshot());
        Assert.False(provider.IsTransferring);
        if (changedInTheVault) Assert.Equal("the vault's own", vault.Text("secret.txt"));
    }

    // ================================================================= the copy is sent once (stand-ins: always run)

    /// <summary>
    /// Changed here and in the vault, this PC's version is sent once as a copy. The file cannot give way at first (refused,
    /// then an error): the tries that follow (each minute's) send nothing again, only give way, which settles the ancestor
    /// and the history ("アップロードしました" for the copy, no failure left for the file).
    /// </summary>
    [Fact]
    public async Task A_copy_of_the_same_bytes_is_never_sent_again_while_the_file_cannot_give_way()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "keep-both")).FullName;
        var vault = new MemoryVault();
        vault.Add("plan.txt", "the other PC's plan"u8.ToArray());
        var answers = new Queue<Func<bool>>([() => false, () => throw new IOException("held by another program"), () => true]);
        var placeholders = new ScriptedPlaceholders(() => answers.Dequeue()());
        var activity = new ActivityLog();
        using var provider = new CloudFilesProvider(folder, vault)
        {
            VaultId = "vault-loop", BaselineFile = Path.Combine(_root, "keep-both.baseline"), Placeholders = placeholders, Activity = activity
        };
        var path = Path.Combine(folder, "plan.txt");
        File.WriteAllText(path, "this PC's plan");

        await provider.UploadWhenReadyAsync(path);
        var copy = Assert.Single(vault.Puts);
        Assert.StartsWith("plan (", copy, StringComparison.Ordinal);
        Assert.EndsWith(").txt", copy, StringComparison.Ordinal);
        Assert.Equal("this PC's plan", vault.Text(copy));
        Assert.Equal(1, placeholders.Calls);
        Assert.True(provider.SyncState.ContainsCopy("plan.txt"));
        // (tried again with the next minute's scan: the vault's folder counts as busy meanwhile)
        Assert.True(provider.IsTransferring);
        Assert.Contains(activity.Snapshot(), record => record.Kind == ActivityKind.Uploaded && record.Path == copy);

        // The next tries: the same bytes are never sent again; the file only gives way (an error, then done).
        await provider.UploadWhenReadyAsync(path);
        Assert.Contains(activity.Snapshot(), record => record.Kind == ActivityKind.Failed && record.Path == "plan.txt");
        await provider.UploadWhenReadyAsync(path);
        Assert.Equal([copy], vault.Puts.ToArray());
        Assert.Equal(3, placeholders.Calls);
        Assert.False(provider.SyncState.ContainsCopy("plan.txt"));
        var ancestor = provider.SyncState.GetBaseline("plan.txt");
        Assert.NotNull(ancestor);
        Assert.Equal((vault.Entry("plan.txt").ObjectId, vault.Entry("plan.txt").Revision), (ancestor.RemoteId, ancestor.RemoteRevision));
        Assert.DoesNotContain(activity.Snapshot(), record => record.Kind == ActivityKind.Failed && record.Path == "plan.txt");
        // (the copy is shown beside it at once)
        Assert.Contains(copy, placeholders.Created);
    }

    /// <summary>An edit after the copy was sent is in no copy yet: it is decided afresh and kept as a copy of its own (with its own bytes).</summary>
    [Fact]
    public async Task An_edit_after_the_copy_was_sent_is_kept_as_a_copy_of_its_own()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "edited")).FullName;
        var vault = new MemoryVault();
        vault.Add("plan.txt", "the other PC's plan"u8.ToArray());
        var answers = new Queue<bool>([false, true]);
        var placeholders = new ScriptedPlaceholders(() => answers.Dequeue());
        using var provider = new CloudFilesProvider(folder, vault) { VaultId = "vault-edit", BaselineFile = Path.Combine(_root, "edited.baseline"), Placeholders = placeholders };
        var path = Path.Combine(folder, "plan.txt");
        File.WriteAllText(path, "this PC's plan");
        await provider.UploadWhenReadyAsync(path);
        var first = Assert.Single(vault.Puts);

        File.WriteAllText(path, "this PC's plan, edited again");
        await provider.UploadWhenReadyAsync(path);
        Assert.Equal(2, vault.Puts.Count);
        var second = vault.Puts.ToArray()[1];
        Assert.NotEqual(first, second);
        Assert.Equal("this PC's plan", vault.Text(first));
        Assert.Equal("this PC's plan, edited again", vault.Text(second));
        Assert.False(provider.SyncState.ContainsCopy("plan.txt"));
    }

    /// <summary>
    /// The notification area names the file from the moment it is handled to its end, a conflict copy's upload included
    /// (before, only a plain send set the name); with several, the one that began first, then the one still going.
    /// </summary>
    [Fact]
    public async Task The_file_being_sent_is_named_while_its_conflict_copy_goes_up()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "named")).FullName;
        var vault = new MemoryVault();
        vault.Add("video.mp4", "the vault's video"u8.ToArray());
        var gate = new TaskCompletionSource();
        var copyStarted = new TaskCompletionSource();
        vault.BeforePut = vaultPath =>
        {
            if (!vaultPath.StartsWith("video (", StringComparison.Ordinal)) return Task.CompletedTask;
            copyStarted.TrySetResult();
            return gate.Task;
        };
        using var provider = new CloudFilesProvider(folder, vault)
        {
            VaultId = "vault-named", BaselineFile = Path.Combine(_root, "named.baseline"), Placeholders = new ScriptedPlaceholders(() => true)
        };
        Assert.Null(provider.CurrentUpload);
        var video = Path.Combine(folder, "video.mp4");
        File.WriteAllText(video, "this PC's video");
        var sending = provider.UploadWhenReadyAsync(video);
        await copyStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("video.mp4", provider.CurrentUpload);

        // Another file sent meanwhile, and done: the one still going is named.
        var note = Path.Combine(folder, "note.txt");
        File.WriteAllText(note, "a new note");
        await provider.UploadWhenReadyAsync(note);
        Assert.Contains("note.txt", vault.Puts);
        Assert.Equal("video.mp4", provider.CurrentUpload);

        gate.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(provider.CurrentUpload);
    }

    // ================================================================= the compound recheck of 2026-12-05 (stand-ins: always run)

    /// <summary>
    /// C-1 and Wave 3 (Fable R-4, R-2, N-5): a program saves a file and keeps it open for writing, letting others read (a
    /// database, a mail store, a download or a recording that grows). Up to C-1 it was sent again every 750 ms; up to
    /// Wave 2 once, with what it held then, then read whole each minute. Now nothing of it is sent, nor read, while another
    /// program holds it open for writing (its half-written state never reaches the vault); it is looked at again each
    /// minute, and once closed it is sent once, and never again for the same bytes.
    /// </summary>
    [Fact]
    public async Task C1_a_file_held_open_for_writing_is_sent_once_however_often_it_is_looked_at()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "held")).FullName;
        var vault = new MemoryVault();
        using var provider = new CloudFilesProvider(folder, vault)
        {
            VaultId = "vault-held", BaselineFile = Path.Combine(_root, "held.baseline"), Placeholders = new ScriptedPlaceholders(() => true)
        };
        var path = Path.Combine(folder, "book.db");
        var bytes = RandomNumberGenerator.GetBytes(100_000);
        using (var held = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
        {
            held.Write(bytes);
            held.Flush(flushToDisk: true);
            for (var round = 0; round < 4; round++) await provider.UploadWhenReadyAsync(path);
            // (held open for writing: nothing sent, nothing recorded; tried again with each minute's scan meanwhile)
            Assert.Empty(vault.Puts);
            Assert.Null(provider.SyncState.GetBaseline("book.db"));
            Assert.True(provider.IsTransferring);
        }
        // Closed: sent once; then it holds the bytes the vault has, and nothing is sent again (its mark is only tried
        // here: no sync root).
        for (var round = 0; round < 3; round++) await provider.UploadWhenReadyAsync(path);
        Assert.Equal(["book.db"], vault.Puts.ToArray());
        Assert.Equal(bytes, vault.Bytes("book.db"));
        var ancestor = provider.SyncState.GetBaseline("book.db");
        Assert.NotNull(ancestor);
        Assert.Equal((vault.Entry("book.db").Revision, Sha256Of(bytes), (long)bytes.Length), (ancestor.RemoteRevision, ancestor.PlainSha256, ancestor.Length));
        // Changed after all: sent, as any change.
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(100_000));
        await provider.UploadWhenReadyAsync(path);
        Assert.Equal(["book.db", "book.db"], vault.Puts.ToArray());
    }

    /// <summary>
    /// C-1 with a conflict: changed here and elsewhere, and the file stays open for writing in its program. Every try made
    /// a new copy up to C-1 ("(このPCで変更 …)", "… (2)", "… (3)" …, 16 in 12 seconds); Wave 2 sent one copy of what it held
    /// then. Now (Wave 3, R-4) no copy is sent while it is open for writing: once closed, one copy of what it holds goes,
    /// recorded before the file is looked at again, and the file gives way.
    /// </summary>
    [Fact]
    public async Task C1_a_conflict_copy_of_a_file_held_open_for_writing_is_sent_once()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "held-conflict")).FullName;
        var vault = new MemoryVault();
        var theirs = vault.Add("plan.bin", RandomNumberGenerator.GetBytes(50_000));
        var placeholders = new ScriptedPlaceholders(() => true);
        // (no ancestor, too large to compare: both are kept, as the 712 MB video)
        using var provider = new CloudFilesProvider(folder, vault)
        {
            VaultId = "vault-held-conflict", BaselineFile = Path.Combine(_root, "held-conflict.baseline"), Placeholders = placeholders, MaxCompareBytes = 1024
        };
        var path = Path.Combine(folder, "plan.bin");
        var mine = RandomNumberGenerator.GetBytes(100_000);
        using (var held = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
        {
            held.Write(mine);
            held.Flush(flushToDisk: true);
            for (var round = 0; round < 4; round++) await provider.UploadWhenReadyAsync(path);
            // (held open for writing: no copy, and the file is not even tried meanwhile)
            Assert.Empty(vault.Puts);
            Assert.False(provider.SyncState.ContainsCopy("plan.bin"));
            Assert.Equal(0, placeholders.Calls);
        }
        await provider.UploadWhenReadyAsync(path);
        var copy = Assert.Single(vault.Puts);
        Assert.StartsWith("plan (", copy, StringComparison.Ordinal);
        Assert.Equal(mine, vault.Bytes(copy));
        Assert.Equal(1, placeholders.Calls);
        Assert.Equal(theirs, placeholders.LastEntry);
        Assert.False(provider.SyncState.ContainsCopy("plan.bin"));
        Assert.Equal((theirs.ObjectId, theirs.Revision), (provider.SyncState.GetBaseline("plan.bin")!.RemoteId, provider.SyncState.GetBaseline("plan.bin")!.RemoteRevision));
    }

    /// <summary>
    /// M-2: the record of a copy sent is kept across a restart (a lock, a quit) and follows a rename: the file that could
    /// not give way before sends nothing again, under its old name or its new one, and only gives way.
    /// </summary>
    [Fact]
    public async Task M2_a_copy_sent_before_a_restart_or_a_rename_is_never_sent_again()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "restart")).FullName;
        var vault = new MemoryVault { Moves = true };
        vault.Add("plan.txt", "the other PC's plan"u8.ToArray());
        var baseline = Path.Combine(_root, "restart.baseline");
        var path = Path.Combine(folder, "plan.txt");
        File.WriteAllText(path, "this PC's plan");
        using (var first = new CloudFilesProvider(folder, vault) { VaultId = "vault-restart", BaselineFile = baseline, Placeholders = new ScriptedPlaceholders(() => false) })
        {
            await first.UploadWhenReadyAsync(path);
            Assert.True(first.SyncState.ContainsCopy("plan.txt"));
        }
        var copy = Assert.Single(vault.Puts);
        Assert.True(File.Exists(baseline));

        // Started again (the record read back), and the file renamed meanwhile (with the vault's file, as Windows asks).
        var placeholders = new ScriptedPlaceholders(() => true);
        using (var second = new CloudFilesProvider(folder, vault) { VaultId = "vault-restart", BaselineFile = baseline, Placeholders = placeholders })
        {
            Assert.True(second.SyncState.ContainsCopy("plan.txt"));
            var renamed = Path.Combine(folder, "plan, final.txt");
            File.Move(path, renamed);
            Assert.True(await vault.MoveAsync("plan.txt", "plan, final.txt"));
            second.FollowRename(path, renamed);
            Assert.False(second.SyncState.ContainsCopy("plan.txt"));
            Assert.True(second.SyncState.ContainsCopy("plan, final.txt"));
            await second.UploadWhenReadyAsync(renamed);
            Assert.Equal([copy], vault.Puts.ToArray());
            Assert.Equal(1, placeholders.Calls);
            Assert.False(second.SyncState.ContainsCopy("plan, final.txt"));
        }
        using var reloaded = new SyncState(baseline, "vault-restart");
        Assert.False(reloaded.ContainsCopy("plan, final.txt"));
    }

    /// <summary>
    /// M-1: whether the copy is still in the vault could not be asked now (a timeout, a 5xx): that is not "the copy is gone".
    /// The record stays and nothing is sent; once the vault answers, the file gives way.
    /// </summary>
    [Fact]
    public async Task M1_a_copy_that_cannot_be_asked_for_now_is_not_sent_again()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "unasked")).FullName;
        var vault = new MemoryVault();
        vault.Add("plan.txt", "the other PC's plan"u8.ToArray());
        var answers = new Queue<bool>([false, true]);
        var placeholders = new ScriptedPlaceholders(() => answers.Dequeue());
        using var provider = new CloudFilesProvider(folder, vault) { VaultId = "vault-unasked", BaselineFile = Path.Combine(_root, "unasked.baseline"), Placeholders = placeholders };
        var path = Path.Combine(folder, "plan.txt");
        File.WriteAllText(path, "this PC's plan");
        await provider.UploadWhenReadyAsync(path);
        var copy = Assert.Single(vault.Puts);

        vault.FailCurrent = asked => asked == copy;
        for (var round = 0; round < 2; round++) await provider.UploadWhenReadyAsync(path);
        Assert.Equal([copy], vault.Puts.ToArray());
        Assert.True(provider.SyncState.ContainsCopy("plan.txt"));
        Assert.Equal(1, placeholders.Calls);

        vault.FailCurrent = null;
        await provider.UploadWhenReadyAsync(path);
        Assert.Equal([copy], vault.Puts.ToArray());
        Assert.Equal(2, placeholders.Calls);
        Assert.False(provider.SyncState.ContainsCopy("plan.txt"));
    }

    /// <summary>
    /// Sol P1-2: a copy whose version changed since it was sent (edited on another PC to other bytes of the same length) is
    /// no proof that this PC's bytes are in the vault: the file does not give way on it; its bytes go up as a copy of their
    /// own, and then it gives way.
    /// </summary>
    [Fact]
    public async Task P1_2_a_copy_changed_elsewhere_is_no_proof_and_the_bytes_are_kept_again()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "copy-changed")).FullName;
        var vault = new MemoryVault();
        vault.Add("plan.txt", "the other PC's plan"u8.ToArray());
        var answers = new Queue<bool>([false, true]);
        var placeholders = new ScriptedPlaceholders(() => answers.Dequeue());
        using var provider = new CloudFilesProvider(folder, vault) { VaultId = "vault-copy-changed", BaselineFile = Path.Combine(_root, "copy-changed.baseline"), Placeholders = placeholders };
        var path = Path.Combine(folder, "plan.txt");
        File.WriteAllText(path, "this PC's plan");
        await provider.UploadWhenReadyAsync(path);
        var first = Assert.Single(vault.Puts);
        vault.Add(first, "THIS pc's PLAN"u8.ToArray());

        await provider.UploadWhenReadyAsync(path);
        Assert.Equal(2, vault.Puts.Count);
        var second = vault.Puts.ToArray()[1];
        Assert.NotEqual(first, second);
        Assert.Equal("this PC's plan", vault.Text(second));
        Assert.Equal(2, placeholders.Calls);
        Assert.False(provider.SyncState.ContainsCopy("plan.txt"));
    }

    /// <summary>
    /// H-2 on the upload's side: a file that still holds the bytes it last shared with the vault (its ancestor's, or for a
    /// file kept since a lock whose ancestor was made from the vault's entry, the bytes the lock's note recorded) and whose
    /// vault version changed elsewhere is not changed here: it takes the vault's version, and nothing is sent (it was sent
    /// as a conflict copy of its old bytes).
    /// </summary>
    [Fact]
    public async Task H2_unchanged_here_and_changed_in_the_vault_takes_the_vaults_version_without_a_copy()
    {
        foreach (var throughTheNote in new[] { false, true })
        {
            var name = throughTheNote ? "noted" : "ancestor";
            var folder = Directory.CreateDirectory(Path.Combine(_root, "h2-" + name)).FullName;
            var vault = new MemoryVault();
            var shared = "the plan both PCs shared"u8.ToArray();
            var path = Path.Combine(folder, "plan.txt");
            File.WriteAllBytes(path, shared);
            var before = vault.Add("plan.txt", shared);
            if (throughTheNote)
                LockedExplorerFolder.RecordKeptInSync(folder, "test", isInSync: _ => true,
                    attributesOf: info => info is FileInfo ? info.Attributes | FileAttributes.ReparsePoint : info.Attributes, vaultId: "vault-h2-" + name);
            var newer = vault.Add("plan.txt", "another PC's newer plan"u8.ToArray());
            var placeholders = new ScriptedPlaceholders(() => true);
            using var provider = new CloudFilesProvider(folder, vault) { VaultId = "vault-h2-" + name, BaselineFile = Path.Combine(_root, "h2-" + name + ".baseline"), Placeholders = placeholders };
            // (made from the vault's entry, its bytes not read then: only the lock's note knows them)
            provider.SyncState.SetBaseline("plan.txt", new SyncBaseline("vault-h2-" + name, before.ObjectId!, before.Revision!, throughTheNote ? null : Sha256Of(shared), shared.Length, null));

            await provider.UploadWhenReadyAsync(path);
            Assert.Empty(vault.Puts);
            Assert.Equal(1, placeholders.Calls);
            Assert.Equal(newer, placeholders.LastEntry);
            Assert.Equal(Sha256Of(shared), placeholders.LastExpected?.Sha256);
            var ancestor = provider.SyncState.GetBaseline("plan.txt");
            Assert.Equal((newer.ObjectId, newer.Revision), (ancestor!.RemoteId, ancestor.RemoteRevision));
            Assert.False(provider.IsDirty(path));
        }
    }

    /// <summary>
    /// H-2's other half, and M-4: a file changed here (its bytes are not its ancestor's) is still kept both ways when the
    /// vault changed too; and a file kept since a lock without an ancestor is bound to the vault's version only on its
    /// bytes. Other bytes of the same length there: both kept (it was bound to them unchecked, its old bytes marked in sync,
    /// and the next edit here replaced the other PC's change). Too large to compare at once: compared in the background,
    /// once (Wave 3, Fable N-1; it waited for good up to Wave 2), and then decided the same way.
    /// </summary>
    [Fact]
    public async Task M4_a_kept_file_without_an_ancestor_is_bound_to_the_vaults_version_only_on_its_bytes()
    {
        // Other bytes of the same length in the vault: both kept.
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "m4-other")).FullName;
            var path = Path.Combine(folder, "plan.txt");
            File.WriteAllText(path, "the plan at the lock");
            LockedExplorerFolder.RecordKeptInSync(folder, "test", isInSync: _ => true,
                attributesOf: info => info is FileInfo ? info.Attributes | FileAttributes.ReparsePoint : info.Attributes, vaultId: "vault-m4-other");
            var vault = new MemoryVault();
            vault.Add("plan.txt", "THE PLAN of ANOTHER!"u8.ToArray());
            Assert.Equal(new FileInfo(path).Length, vault.Entry("plan.txt").PlaintextSize);
            var placeholders = new ScriptedPlaceholders(() => true);
            using var provider = new CloudFilesProvider(folder, vault) { VaultId = "vault-m4-other", BaselineFile = Path.Combine(_root, "m4-other.baseline"), Placeholders = placeholders };
            await provider.UploadWhenReadyAsync(path);
            var copy = Assert.Single(vault.Puts);
            Assert.Equal("the plan at the lock", vault.Text(copy));
            Assert.Equal(1, placeholders.Calls);
        }
        // Too large to compare at once (Wave 3, Fable N-1): compared in the background, once; other bytes there, so both
        // kept (one copy of this PC's). Up to Wave 2 it waited for good, read whole at each look.
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "m4-large")).FullName;
            var path = Path.Combine(folder, "video.bin");
            var bytes = RandomNumberGenerator.GetBytes(4096);
            File.WriteAllBytes(path, bytes);
            LockedExplorerFolder.RecordKeptInSync(folder, "test", isInSync: _ => true,
                attributesOf: info => info is FileInfo ? info.Attributes | FileAttributes.ReparsePoint : info.Attributes, vaultId: "vault-m4-large");
            var vault = new MemoryVault();
            vault.Add("video.bin", RandomNumberGenerator.GetBytes(4096));
            var placeholders = new ScriptedPlaceholders(() => true);
            using var provider = new CloudFilesProvider(folder, vault)
            {
                VaultId = "vault-m4-large", BaselineFile = Path.Combine(_root, "m4-large.baseline"), Placeholders = placeholders, MaxCompareBytes = 1024
            };
            for (var round = 0; round < 2; round++) await provider.UploadWhenReadyAsync(path);
            Assert.True(await provider.WaitForKeptChecksAsync(TimeSpan.FromSeconds(30)));
            var copy = Assert.Single(vault.Puts);
            Assert.StartsWith("video (", copy, StringComparison.Ordinal);
            Assert.Equal(bytes, vault.Bytes(copy));
            Assert.Equal(1, placeholders.Calls);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
    }

    /// <summary>
    /// The live preflight of 2026-12-05 (stand-ins: always run), the Three-Valued Verification Principle for a file of this
    /// PC's without an ancestor or a lock's note whose name the vault holds (the owner's 712 MB video). Too large to compare
    /// at once, the vault's version is no longer taken for "other bytes": it is compared in the background, once, the file
    /// not read at any look meanwhile and nothing sent. The same bytes: bound (its ancestor recorded with their SHA-256),
    /// no copy, nothing read again. Other bytes of the same length: one copy, once the vault's version is read. Another
    /// length: one copy at once, the vault's version not read. A vault's version that cannot be read now (here, of a small
    /// file): nothing sent and nothing decided (it went up as a copy), and once it can be read the same bytes are bound.
    /// </summary>
    [Fact]
    public async Task A_file_without_an_ancestor_is_copied_only_on_other_bytes_never_on_a_comparison_not_made()
    {
        // The same bytes, too large to compare at once: compared in the background, then bound; no copy.
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "unbound-same")).FullName;
            var path = Path.Combine(folder, "video.bin");
            var bytes = RandomNumberGenerator.GetBytes(8192);
            File.WriteAllBytes(path, bytes);
            var vault = new MemoryVault();
            var entry = vault.Add("video.bin", bytes);
            var gate = new TaskCompletionSource();
            vault.BeforeRead = gate.Task;
            var placeholders = new ScriptedPlaceholders(() => true);
            using var provider = new CloudFilesProvider(folder, vault)
            {
                VaultId = "vault-unbound-same", BaselineFile = Path.Combine(_root, "unbound-same.baseline"), Placeholders = placeholders, MaxCompareBytes = 1024
            };
            await provider.UploadWhenReadyAsync(path);
            // (looked at again and again meanwhile: the file is not read, nothing is sent, the vault's version read once)
            for (var look = 0; look < 5; look++) await provider.ApplyRemoteEntryAsync("video.bin", entry);
            for (var look = 0; look < 3; look++) await provider.UploadWhenReadyAsync(path);
            Assert.Equal(0, placeholders.Evidences);
            Assert.Empty(vault.Puts);
            Assert.Equal(1, vault.ReadsStarted);
            Assert.True(provider.IsDirty(path));
            Assert.True(provider.IsTransferring);
            gate.SetResult();
            Assert.True(await provider.WaitForKeptChecksAsync(TimeSpan.FromSeconds(30)));
            // (made the vault's placeholder in sync only under a sync root, not here: the ancestor says it is the vault's)
            for (var look = 0; look < 3; look++) await provider.UploadWhenReadyAsync(path);
            Assert.Empty(vault.Puts);
            Assert.Equal(0, placeholders.Calls);
            Assert.Equal(1, vault.ReadsStarted);
            var ancestor = provider.SyncState.GetBaseline("video.bin");
            Assert.Equal((entry.ObjectId, entry.Revision, Sha256Of(bytes)), (ancestor?.RemoteId, ancestor?.RemoteRevision, ancestor?.PlainSha256));
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        // Other bytes of the same length, too large to compare at once: one copy, once the vault's version is read.
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "unbound-other")).FullName;
            var path = Path.Combine(folder, "video.bin");
            var mine = RandomNumberGenerator.GetBytes(8192);
            File.WriteAllBytes(path, mine);
            var vault = new MemoryVault();
            var entry = vault.Add("video.bin", RandomNumberGenerator.GetBytes(8192));
            var gate = new TaskCompletionSource();
            vault.BeforeRead = gate.Task;
            var placeholders = new ScriptedPlaceholders(() => true);
            using var provider = new CloudFilesProvider(folder, vault)
            {
                VaultId = "vault-unbound-other", BaselineFile = Path.Combine(_root, "unbound-other.baseline"), Placeholders = placeholders, MaxCompareBytes = 1024
            };
            for (var look = 0; look < 3; look++) await provider.UploadWhenReadyAsync(path);
            Assert.Empty(vault.Puts);
            Assert.Equal(0, placeholders.Calls);
            gate.SetResult();
            Assert.True(await provider.WaitForKeptChecksAsync(TimeSpan.FromSeconds(30)));
            var copy = Assert.Single(vault.Puts);
            Assert.StartsWith("video (", copy, StringComparison.Ordinal);
            Assert.Equal(mine, vault.Bytes(copy));
            Assert.Equal(1, placeholders.Calls);
            Assert.Equal(entry, placeholders.LastEntry);
            Assert.Equal(1, vault.ReadsStarted);
        }
        // Another length: other bytes, known at once; one copy, the vault's version not read.
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "unbound-length")).FullName;
            var path = Path.Combine(folder, "video.bin");
            var mine = RandomNumberGenerator.GetBytes(8192);
            File.WriteAllBytes(path, mine);
            var vault = new MemoryVault();
            vault.Add("video.bin", RandomNumberGenerator.GetBytes(9000));
            var placeholders = new ScriptedPlaceholders(() => true);
            using var provider = new CloudFilesProvider(folder, vault)
            {
                VaultId = "vault-unbound-length", BaselineFile = Path.Combine(_root, "unbound-length.baseline"), Placeholders = placeholders, MaxCompareBytes = 1024
            };
            await provider.UploadWhenReadyAsync(path);
            Assert.Equal(mine, vault.Bytes(Assert.Single(vault.Puts)));
            Assert.Equal(0, vault.ReadsStarted);
            Assert.Equal(1, placeholders.Calls);
        }
        // The vault's version cannot be read now (a small file): nothing is sent, nothing decided; read later, the same bytes are bound.
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "unbound-unread")).FullName;
            var path = Path.Combine(folder, "plan.txt");
            var bytes = "the same plan on both sides"u8.ToArray();
            File.WriteAllBytes(path, bytes);
            var vault = new MemoryVault { BeforeRead = Task.FromException(new IOException("The vault did not answer in time (a test's stand-in).")) };
            var entry = vault.Add("plan.txt", bytes);
            var placeholders = new ScriptedPlaceholders(() => true);
            using var provider = new CloudFilesProvider(folder, vault)
            {
                VaultId = "vault-unbound-unread", BaselineFile = Path.Combine(_root, "unbound-unread.baseline"), Placeholders = placeholders
            };
            for (var look = 0; look < 3; look++) await provider.UploadWhenReadyAsync(path);
            Assert.Empty(vault.Puts);
            Assert.Equal(0, placeholders.Calls);
            Assert.Null(provider.SyncState.GetBaseline("plan.txt"));
            Assert.True(provider.IsTransferring);
            vault.BeforeRead = null;
            await provider.UploadWhenReadyAsync(path);
            Assert.Empty(vault.Puts);
            Assert.Equal(0, placeholders.Calls);
            Assert.Equal((entry.ObjectId, entry.Revision, Sha256Of(bytes)), (provider.SyncState.GetBaseline("plan.txt")?.RemoteId, provider.SyncState.GetBaseline("plan.txt")?.RemoteRevision, provider.SyncState.GetBaseline("plan.txt")?.PlainSha256));
        }
    }

    /// <summary>
    /// Sol P1-3: the receipt a deletion in the vault removes a file of this PC for is of a placeholder Windows marks in sync,
    /// read on the very handle its bytes are hashed through (a plain file, or one a program writes, makes none); the
    /// rename's receipt alike, when the provider asks for that.
    /// </summary>
    [Fact]
    public void P1_3_a_receipt_for_a_deletion_needs_the_in_sync_state_on_its_own_handle()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "p13")).FullName;
        var path = Path.Combine(folder, "report.txt");
        File.WriteAllText(path, "not sent yet");
        Assert.NotNull(LocalCleanup.Verified.InSync(path));
        Assert.Null(LocalCleanup.Verified.InSyncPlaceholder(path));
        Assert.NotNull(CloudFilesProvider.CaptureRenameTicket(path, requireInSync: false));
        Assert.Null(CloudFilesProvider.CaptureRenameTicket(path, requireInSync: true));
        // (held open for writing by its program: "not now", told apart from "changed")
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            Assert.Equal(CloudFilesProvider.MarkOutcome.NotNow, CloudFilesProvider.VerifyAndRunOnHandle(path, 12, SHA256.HashData("not sent yet"u8), null, false, out _, out _));
        Assert.Equal(CloudFilesProvider.MarkOutcome.Changed, CloudFilesProvider.VerifyAndRunOnHandle(path, 12, SHA256.HashData("other bytes!"u8), null, false, out _, out _));
        Assert.Equal(CloudFilesProvider.MarkOutcome.Marked, CloudFilesProvider.VerifyAndRunOnHandle(path, 12, SHA256.HashData("not sent yet"u8), null, false, out _, out _));
    }

    /// <summary>
    /// Fable L-1: a note of the files kept in sync that cannot be read now (here: protected for another vault) is not taken
    /// for an empty one: its prune leaves it as it is (it deleted it, and with it the only proof that the files were the vault's).
    /// </summary>
    [Fact]
    public void L1_a_note_that_cannot_be_read_is_not_pruned_away()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "l1")).FullName;
        File.WriteAllText(Path.Combine(folder, "kept.txt"), "kept since the lock");
        LockedExplorerFolder.RecordKeptInSync(folder, "test", isInSync: _ => true,
            attributesOf: info => info is FileInfo ? info.Attributes | FileAttributes.ReparsePoint : info.Attributes, vaultId: "vault-l1");
        Assert.False(LockedExplorerFolder.TryReadKept(folder, "another vault", out _));
        Assert.True(LockedExplorerFolder.PruneKeptInSync(folder, "another vault"));
        Assert.True(LockedExplorerFolder.HasKeptNote(folder));
        Assert.True(LockedExplorerFolder.KeptInSync(folder, "vault-l1").ContainsKey("kept.txt"));
    }

    // ================================================================= Windows' Cloud Files for real

    /// <summary>
    /// Windows' Cloud Files (a sync root of the test's own): a file with content of its own takes the vault's version
    /// (in sync, its data let go, the entry's size, the same file id), whether it was made a placeholder out of sync first
    /// (as a conflict copy's file was) or is still a plain file (kept since a lock); a 24 MB one is read in many chunks. A
    /// file written to since it was read, another file under its name, or one open in another program is kept as it is,
    /// with no exception; the one that was open gives way once it is closed.
    /// </summary>
    [Fact]
    public void Cloud_files_a_file_with_content_of_its_own_takes_the_vaults_version()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        var (stderr, restoreErr) = CaptureStderr();
        using var _ = restoreErr;
        using var syncRoot = new ConnectedSyncRoot("CryptDrive take-vault test");
        foreach (var (name, convertFirst, size) in new[] { ("converted.bin", true, 24 << 20), ("plain.bin", false, (3 << 20) + 17) })
        {
            var (file, sha) = syncRoot.Write(name, size);
            if (convertFirst)
            {
                CloudFilesProvider.ConvertToPlaceholderOutOfSync(file, name);
                Assert.NotEqual(0, (int)(File.GetAttributes(file) & FileAttributes.ReparsePoint));
                Assert.False(CloudFilesProvider.IsInSyncPlaceholder(file));
            }
            var id = IdOf(file);
            Assert.True(CloudFilesProvider.UpdatePlaceholderFromRemote(file, Entry(name), new LocalEvidence(LocalKind.Content, sha, id)), $"{name}; stderr={stderr}");
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(file), $"{name}; stderr={stderr}");
            Assert.NotEqual(0, (int)(File.GetAttributes(file) & RecallOnDataAccess));
            Assert.Equal(1234, new FileInfo(file).Length);
            Assert.Equal(id, IdOf(file));
        }

        // Written to since it was read: kept, byte for byte.
        var (edited, _) = syncRoot.Write("edited.bin", 1 << 20);
        var before = File.ReadAllBytes(edited);
        Assert.False(CloudFilesProvider.UpdatePlaceholderFromRemote(edited, Entry("edited.bin"), new LocalEvidence(LocalKind.Content, Sha256Of("other bytes"u8.ToArray()), IdOf(edited))));
        Assert.Equal(before, File.ReadAllBytes(edited));
        Assert.False(CloudFilesProvider.IsInSyncPlaceholder(edited));
        // Another file under its name now: kept.
        var (other, otherSha) = syncRoot.Write("other.bin", 1 << 20);
        Assert.False(CloudFilesProvider.UpdatePlaceholderFromRemote(other, Entry("other.bin"), new LocalEvidence(LocalKind.Content, otherSha, "0000000000000000:00000000000000000000000000000001")));
        Assert.False(CloudFilesProvider.IsInSyncPlaceholder(other));
        // Open in another program: not now (no exception); once closed, it gives way.
        var (open, openSha) = syncRoot.Write("open.bin", 1 << 20);
        var openId = IdOf(open);
        using (new FileStream(open, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            Assert.False(CloudFilesProvider.UpdatePlaceholderFromRemote(open, Entry("open.bin"), new LocalEvidence(LocalKind.Content, openSha, openId)));
        Assert.True(CloudFilesProvider.UpdatePlaceholderFromRemote(open, Entry("open.bin"), new LocalEvidence(LocalKind.Content, openSha, openId)), $"open.bin; stderr={stderr}");
        Assert.True(CloudFilesProvider.IsInSyncPlaceholder(open), $"open.bin in-sync; stderr={stderr}");

        static VaultEntry Entry(string name) => new(name, false, 1234, DateTimeOffset.UtcNow.AddDays(-1), "r2", "o2");
    }

    /// <summary>
    /// The live check, through the provider and Windows' Cloud Files: a kept file whose lock's note was lost, too large to
    /// compare at once (2 MB standing for the 712 MB video), with no ancestor, holding the very bytes of the vault's version:
    /// compared in the background, once, then marked in sync with its data kept here and its ancestor recorded with its
    /// SHA-256 — no copy at all, however often it is looked at. Up to the live preflight of 2026-12-05 the comparison's
    /// limit was taken for "other bytes": a 712 MB copy went up at once, and the file's own data was let go as it gave way.
    /// </summary>
    [Fact]
    public async Task Cloud_files_a_large_kept_file_without_its_note_holding_the_vaults_bytes_is_bound_and_never_copied()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        var syncRoot = SyncRootPath();
        var bytes = RandomNumberGenerator.GetBytes((2 << 20) + 5);
        var vault = new MemoryVault();
        var entry = vault.Add("video.bin", bytes);
        Directory.CreateDirectory(syncRoot);
        var path = Path.Combine(syncRoot, "video.bin");
        File.WriteAllBytes(path, bytes);
        try
        {
            using var provider = Provider(syncRoot, vault, "vault-loop");
            provider.Start();
            await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path), () => provider.UploadWhenReadyAsync(path));
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), "the file was never bound to the vault's version");
            Assert.Empty(vault.Puts);
            Assert.Equal(1, vault.ReadsStarted);
            // (its data is kept here: not let go, not fetched again)
            Assert.Equal(0, (int)(File.GetAttributes(path) & (RecallOnDataAccess | FileAttributes.Offline)));
            Assert.Equal(bytes, File.ReadAllBytes(path));
            var ancestor = provider.SyncState.GetBaseline("video.bin");
            Assert.NotNull(ancestor);
            Assert.Equal((entry.ObjectId, entry.Revision, Sha256Of(bytes)), (ancestor.RemoteId, ancestor.RemoteRevision, ancestor.PlainSha256));
            Assert.False(provider.SyncState.ContainsCopy("video.bin"));

            // Looked at again and again (each minute's scan, the watcher): nothing is sent, nothing read again.
            for (var round = 0; round < 3; round++) await provider.UploadWhenReadyAsync(path);
            await Task.Delay(1500);
            Assert.Empty(vault.Puts);
            await provider.ApplyRemoteEntryAsync("video.bin", entry);
            Assert.False(provider.IsDirty(path));
            Assert.Equal(1, vault.ReadsStarted);
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path));
        }
        finally { CleanUp(syncRoot); }
    }

    /// <summary>
    /// The other answer, through the provider and Windows' Cloud Files: a file without an ancestor or a note, too large to
    /// compare at once, of the vault's length but holding other bytes: once the background check has read the vault's
    /// version, this PC's version goes up as a copy, once; the file then gives way to the vault's version (in sync, its
    /// data let go, the ancestor recorded), and no copy is sent again, however often it is looked at.
    /// </summary>
    [Fact]
    public async Task Cloud_files_a_large_file_without_an_ancestor_holding_other_bytes_is_copied_once_after_its_background_check()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        var syncRoot = SyncRootPath();
        var mine = RandomNumberGenerator.GetBytes((2 << 20) + 5);
        var vault = new MemoryVault();
        var entry = vault.Add("video.bin", RandomNumberGenerator.GetBytes(mine.Length));
        Directory.CreateDirectory(syncRoot);
        var path = Path.Combine(syncRoot, "video.bin");
        File.WriteAllBytes(path, mine);
        try
        {
            using var provider = Provider(syncRoot, vault, "vault-loop-other");
            provider.Start();
            await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path), () => provider.UploadWhenReadyAsync(path));
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), "the file never gave way to the vault's version");
            var copy = Assert.Single(vault.Puts);
            Assert.StartsWith("video (", copy, StringComparison.Ordinal);
            Assert.EndsWith(").bin", copy, StringComparison.Ordinal);
            Assert.Equal(mine, vault.Bytes(copy));
            Assert.NotEqual(0, (int)(File.GetAttributes(path) & RecallOnDataAccess));
            var ancestor = provider.SyncState.GetBaseline("video.bin");
            Assert.NotNull(ancestor);
            Assert.Equal((entry.ObjectId, entry.Revision), (ancestor.RemoteId, ancestor.RemoteRevision));
            Assert.False(provider.SyncState.ContainsCopy("video.bin"));

            // Looked at again and again: nothing more is sent.
            for (var round = 0; round < 3; round++) await provider.UploadWhenReadyAsync(path);
            await Task.Delay(1500);
            Assert.Equal([copy], vault.Puts.ToArray());
            await provider.ApplyRemoteEntryAsync("video.bin", entry);
            Assert.False(provider.IsDirty(path));
        }
        finally { CleanUp(syncRoot); }
    }

    /// <summary>
    /// The owner's 712 MB video as it was before the live check of 2026-12-05 resumed (attributes 0x2420, NOT_IN_SYNC, its
    /// data here, no ancestor, no lock's note <c>.in-sync.txt</c>), through the provider and Windows' Cloud Files, the process
    /// seeing placeholders as CryptDrive does: while the vault's version is compared in the background, the file is not read
    /// at any look at its folder and nothing is sent; then it is marked in sync with nothing sent at all, its data kept here
    /// (the same bytes, the same file id, never let go or fetched again), its ancestor recorded with its SHA-256.
    /// </summary>
    [Fact]
    public async Task Cloud_files_an_out_of_sync_placeholder_with_its_data_and_no_ancestor_is_bound_without_a_send()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        const string vaultId = "vault-not-in-sync";
        var syncRoot = SyncRootPath();
        var bytes = RandomNumberGenerator.GetBytes((2 << 20) + 5);
        var vault = new MemoryVault();
        var entry = vault.Add("video.bin", bytes);
        var gate = new TaskCompletionSource();
        vault.BeforeRead = gate.Task;
        Directory.CreateDirectory(syncRoot);
        var path = Path.Combine(syncRoot, "video.bin");
        File.WriteAllBytes(path, bytes);
        var mode = PlaceholderCompatibility.Set(PlaceholderCompatibility.Expose);
        try
        {
            MakeOutOfSyncPlaceholder(syncRoot, path);
            var before = File.GetAttributes(path);
            Assert.NotEqual(0, (int)(before & FileAttributes.ReparsePoint));
            Assert.Equal(0, (int)(before & (RecallOnDataAccess | FileAttributes.Offline)));
            Assert.False(CloudFilesProvider.IsInSyncPlaceholder(path));
            Assert.False(LockedExplorerFolder.HasKeptNote(syncRoot));
            var id = IdOf(path);

            var counting = new CountingPlaceholders();
            using var provider = new CloudFilesProvider(syncRoot, vault)
            {
                DisplayName = "CryptDrive loop test", VaultId = vaultId, BaselineFile = Path.Combine(_root, vaultId + ".baseline"), MaxCompareBytes = 1024, Placeholders = counting
            };
            Assert.Null(provider.SyncState.GetBaseline("video.bin"));
            provider.Start();
            await WaitUntilAsync(() => vault.ReadsStarted > 0);
            Assert.Equal(1, vault.ReadsStarted);
            // (looked at again and again while the vault's version is read: the file is not read, nothing is sent)
            for (var look = 0; look < 5; look++) await provider.ApplyRemoteEntryAsync("video.bin", entry);
            for (var look = 0; look < 3; look++) await provider.UploadWhenReadyAsync(path);
            Assert.Equal(0, counting.Evidences);
            Assert.Empty(vault.Puts);
            Assert.Equal(1, vault.ReadsStarted);
            Assert.True(provider.IsDirty(path));
            Assert.True(provider.IsTransferring);
            Assert.False(CloudFilesProvider.IsInSyncPlaceholder(path));

            gate.SetResult();
            await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path));
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), "the placeholder was never marked in sync after its background check");
            await Task.Delay(1500);
            Assert.Empty(vault.Puts);
            Assert.Equal(1, vault.ReadsStarted);
            Assert.Equal(0, (int)(File.GetAttributes(path) & (RecallOnDataAccess | FileAttributes.Offline)));
            Assert.Equal(id, IdOf(path));
            Assert.Equal(bytes, File.ReadAllBytes(path));
            var ancestor = provider.SyncState.GetBaseline("video.bin");
            Assert.Equal((entry.ObjectId, entry.Revision, Sha256Of(bytes), (long)bytes.Length), (ancestor?.RemoteId, ancestor?.RemoteRevision, ancestor?.PlainSha256, ancestor?.Length));
            Assert.False(provider.SyncState.ContainsCopy("video.bin"));

            // Each minute's scan and look from now on: nothing to do.
            for (var round = 0; round < 3; round++) await provider.UploadWhenReadyAsync(path);
            await provider.ApplyRemoteEntryAsync("video.bin", entry);
            await Task.Delay(1500);
            Assert.Empty(vault.Puts);
            Assert.False(provider.IsDirty(path));
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path));
        }
        finally
        {
            if (mode >= 0) PlaceholderCompatibility.Set(mode);
            CleanUp(syncRoot);
        }
    }

    /// <summary>
    /// The live check's start, through the provider and Windows' Cloud Files: a file kept since a lock (noted with its
    /// SHA-256), and the vault unlocked and locked again before the file was checked (an edition switched): the note
    /// stays as the folder is shown again, and the second lock notes the file again (a plain file now) with what the first
    /// noted. Unlocked once more, the file is the vault's placeholder again, in sync, with nothing sent (no copy, no second
    /// upload) and its ancestor recorded on the vault's entry (asked for when the first look had not listed it yet), so
    /// the next look at its folder has nothing to compare. The note goes once the file is a placeholder. Without an
    /// ancestor, the vault's entry is bound only once its bytes are read and compared with the note's (Fable M-4: here up to
    /// 4 MiB; a file too large to compare at once is compared in the background, see
    /// <see cref="M4_a_kept_file_without_an_ancestor_is_bound_to_the_vaults_version_only_on_its_bytes"/>).
    /// </summary>
    [Fact]
    public async Task Cloud_files_a_lock_before_a_kept_file_was_checked_keeps_it_the_vaults()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        const string vaultId = "vault-note";
        var syncRoot = SyncRootPath();
        var bytes = RandomNumberGenerator.GetBytes((2 << 20) + 9);
        // (the first look at the vault lists it late: the file is checked before)
        var vault = new MemoryVault { IndexOnList = true, ListDelay = TimeSpan.FromSeconds(6) };
        var entry = vault.Add("video.bin", bytes);
        Directory.CreateDirectory(syncRoot);
        var path = Path.Combine(syncRoot, "video.bin");
        File.WriteAllBytes(path, bytes);
        try
        {
            // The first lock noted it (a placeholder in sync, its data here).
            LockedExplorerFolder.RecordKeptInSync(syncRoot, "test", isInSync: _ => true,
                attributesOf: info => info is FileInfo ? info.Attributes | FileAttributes.ReparsePoint : info.Attributes, vaultId: vaultId);
            Assert.Equal(Sha256Of(bytes), LockedExplorerFolder.KeptInSync(syncRoot, vaultId)["video.bin"].Sha256);

            // Unlocked, and locked again at once (before the 750 ms wait of the file's check is over).
            using (var provider = Provider(syncRoot, vault, vaultId)) provider.Start();
            Assert.True(LockedExplorerFolder.KeptInSync(syncRoot, vaultId).ContainsKey("video.bin"), "the note went as the folder was shown again");
            Assert.NotNull(LockedExplorerFolder.HideWhileLocked(syncRoot, "test", vaultId));
            Assert.Equal(0, (int)(File.GetAttributes(path) & FileAttributes.ReparsePoint));
            Assert.Equal(Sha256Of(bytes), LockedExplorerFolder.KeptInSync(syncRoot, vaultId)["video.bin"].Sha256);

            // Unlocked once more: in sync again, nothing sent.
            Assert.True(LockedExplorerFolder.PrepareForUnlock(syncRoot));
            using (var provider = Provider(syncRoot, vault, vaultId, maxCompareBytes: 4 << 20))
            {
                provider.Start();
                await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path));
                Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), "the kept file was not made the vault's placeholder again");
                Assert.Empty(vault.Puts);
                Assert.True(vault.CurrentAsked > 0);
                var ancestor = provider.SyncState.GetBaseline("video.bin");
                Assert.NotNull(ancestor);
                Assert.Equal((entry.ObjectId, entry.Revision, Sha256Of(bytes)), (ancestor.RemoteId, ancestor.RemoteRevision, ancestor.PlainSha256));
                await provider.ApplyRemoteEntryAsync("video.bin", entry);
                Assert.False(provider.IsDirty(path));
                Assert.Equal(bytes, File.ReadAllBytes(path));
                // (the note goes once the files it names are placeholders again)
                Assert.False(LockedExplorerFolder.PruneKeptInSync(syncRoot, vaultId));
                Assert.False(LockedExplorerFolder.HasKeptNote(syncRoot));
                Assert.Empty(vault.Puts);
            }
        }
        finally { CleanUp(syncRoot); }
    }

    /// <summary>
    /// Windows' Cloud Files, handle level (Fable H-2, M-3, M-5): a plain file still pinned ("常に保持する", as a kept file is
    /// after a lock) takes the vault's version at the first try (it failed with ERROR_CLOUD_FILE_PINNED every first time),
    /// stays pinned, and its data is not fetched within the update (that waited 60 seconds and more); read-only files (plain
    /// or placeholders) take it too, and keep their read-only mark (CfOpenFileWithOplock's write access was refused).
    /// </summary>
    [Fact]
    public void Cloud_files_a_pinned_or_read_only_file_takes_the_vaults_version_at_the_first_try()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        var (stderr, restoreErr) = CaptureStderr();
        using var _ = restoreErr;
        using var syncRoot = new ConnectedSyncRoot("CryptDrive pinned test");
        var (pinned, pinnedSha) = syncRoot.Write("pinned.bin", (2 << 20) + 3);
        File.SetAttributes(pinned, File.GetAttributes(pinned) | Pinned);
        Assert.NotEqual(0, (int)(File.GetAttributes(pinned) & Pinned));
        Assert.Equal(0, (int)(File.GetAttributes(pinned) & FileAttributes.ReparsePoint));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(CloudFilesProvider.UpdatePlaceholderFromRemote(pinned, Entry("pinned.bin"), new LocalEvidence(LocalKind.Content, pinnedSha, IdOf(pinned))), $"pinned.bin; stderr={stderr}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"the update waited {watch.Elapsed} (its data fetched within it); stderr={stderr}");
        Assert.True(CloudFilesProvider.IsInSyncPlaceholder(pinned), $"pinned.bin in-sync; stderr={stderr}");
        Assert.NotEqual(0, (int)(File.GetAttributes(pinned) & Pinned));
        Assert.NotEqual(0, (int)(File.GetAttributes(pinned) & RecallOnDataAccess));

        foreach (var convertFirst in new[] { false, true })
        {
            var name = convertFirst ? "read-only placeholder.bin" : "read-only.bin";
            var (readOnly, sha) = syncRoot.Write(name, 1 << 20);
            if (convertFirst) CloudFilesProvider.ConvertToPlaceholderOutOfSync(readOnly, name);
            File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);
            Assert.True(CloudFilesProvider.UpdatePlaceholderFromRemote(readOnly, Entry(name), new LocalEvidence(LocalKind.Content, sha, IdOf(readOnly))), $"{name}; stderr={stderr}");
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(readOnly), $"{name}; stderr={stderr}");
            Assert.NotEqual(0, (int)(File.GetAttributes(readOnly) & RecallOnDataAccess));
            Assert.NotEqual(0, (int)(File.GetAttributes(readOnly) & FileAttributes.ReadOnly));
        }
        // A read-only placeholder in sync without its data takes a newer version too (Windows checks it is still in sync).
        var cloudOnly = Path.Combine(syncRoot.Root, "read-only.bin");
        Assert.True(CloudFilesProvider.UpdatePlaceholderFromRemote(cloudOnly, Entry("read-only.bin") with { PlaintextSize = 4321, Revision = "r3" }, new LocalEvidence(LocalKind.NoData, null, IdOf(cloudOnly))), $"cloud-only read-only.bin; stderr={stderr}");
        Assert.True(CloudFilesProvider.IsInSyncPlaceholder(cloudOnly), $"cloud-only in-sync; stderr={stderr}");
        Assert.Equal(4321, new FileInfo(cloudOnly).Length);
        Assert.NotEqual(0, (int)(File.GetAttributes(cloudOnly) & FileAttributes.ReadOnly));

        static VaultEntry Entry(string name) => new(name, false, 1234, DateTimeOffset.UtcNow.AddDays(-1), "r2", "o2");
    }

    /// <summary>
    /// H-1 (live at 02:07 on 2026-12-05), through the provider and Windows' Cloud Files, the process seeing placeholders as
    /// Windows does by default (disguised once no sync root of the process is connected): one vault, a file sent, in sync
    /// and kept on this device; locked. The provider notes it (with its SHA-256) before it disconnects, the lock's own note
    /// keeps it, and the next unlock sends nothing (it was sent again, whole, at every unlock and every quit). The same
    /// with placeholders exposed to the process, as CryptDrive runs (<see cref="PlaceholderCompatibility.ExposeForProcess"/>).
    /// </summary>
    [Theory]
    [InlineData(PlaceholderCompatibility.Disguise)]
    [InlineData(PlaceholderCompatibility.Expose)]
    public async Task Cloud_files_the_kept_files_are_noted_before_the_folder_is_disconnected(sbyte seen)
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        var (stderr, restoreErr) = CaptureStderr();
        using var _ = restoreErr;
        var vaultId = "vault-h1-" + seen;
        var syncRoot = SyncRootPath();
        var bytes = RandomNumberGenerator.GetBytes((2 << 20) + 5);
        var vault = new MemoryVault();
        Directory.CreateDirectory(syncRoot);
        var path = Path.Combine(syncRoot, "video.bin");
        File.WriteAllBytes(path, bytes);
        var mode = PlaceholderCompatibility.Set(seen);
        try
        {
            using (var provider = Provider(syncRoot, vault, vaultId))
            {
                provider.Start();
                await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path));
                Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), $"the file was never sent and marked in sync; stderr={stderr}");
                provider.Pin("video.bin");
            }
            Assert.Equal(Sha256Of(bytes), LockedExplorerFolder.KeptInSync(syncRoot, vaultId)["video.bin"].Sha256);
            Assert.NotNull(LockedExplorerFolder.HideWhileLocked(syncRoot, "test", vaultId));
            Assert.Equal(Sha256Of(bytes), LockedExplorerFolder.KeptInSync(syncRoot, vaultId)["video.bin"].Sha256);
            var sent = vault.Puts.Count;

            Assert.True(LockedExplorerFolder.PrepareForUnlock(syncRoot));
            using (var provider = Provider(syncRoot, vault, vaultId))
            {
                provider.Start();
                await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path) && !provider.IsTransferring);
                await Task.Delay(1500);
                Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), $"the kept file was not made the vault's placeholder again; stderr={stderr}");
                Assert.Equal(sent, vault.Puts.Count);
            }
        }
        finally
        {
            if (mode >= 0) PlaceholderCompatibility.Set(mode);
            CleanUp(syncRoot);
        }
    }

    /// <summary>
    /// H-1's other half: a process that asks to see placeholders as they are (CryptDrive does at start,
    /// <see cref="PlaceholderCompatibility.ExposeForProcess"/>) sees a kept file as the placeholder in sync it is once its
    /// provider has disconnected, the folder still registered: the lock's note can tell it from a file made here.
    /// </summary>
    [Fact]
    public async Task Cloud_files_placeholders_are_seen_as_they_are_once_the_folder_is_disconnected()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        const string vaultId = "vault-expose";
        var syncRoot = SyncRootPath();
        var vault = new MemoryVault();
        Directory.CreateDirectory(syncRoot);
        var path = Path.Combine(syncRoot, "kept.bin");
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(300_000));
        var mode = PlaceholderCompatibility.Set(PlaceholderCompatibility.Expose);
        try
        {
            Assert.Equal(PlaceholderCompatibility.Expose, PlaceholderCompatibility.Current);
            using (var provider = Provider(syncRoot, vault, vaultId))
            {
                provider.Start();
                await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path));
            }
            Assert.True(ShellSyncRootRegistration.IsRegistered(syncRoot));
            Assert.NotEqual(0, (int)(File.GetAttributes(path) & FileAttributes.ReparsePoint));
            Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path));
        }
        finally
        {
            if (mode >= 0) PlaceholderCompatibility.Set(mode);
            CleanUp(syncRoot);
        }
    }

    /// <summary>
    /// H-2 through the provider and Windows' Cloud Files: a file kept on this device (pinned) through a lock, changed on
    /// another PC while locked. Unlocked, it takes the vault's version, nothing is sent (an old-version copy
    /// "(このPCで変更 …)" went up), and the new version's data comes back in the background (Fable M-5).
    /// </summary>
    [Theory]
    [InlineData(PlaceholderCompatibility.Disguise)]
    [InlineData(PlaceholderCompatibility.Expose)]
    public async Task Cloud_files_a_pinned_kept_file_changed_elsewhere_while_locked_is_never_sent_as_a_copy(sbyte seen)
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        var (stderr, restoreErr) = CaptureStderr();
        using var _ = restoreErr;
        var vaultId = "vault-h2-" + seen;
        var syncRoot = SyncRootPath();
        var v1 = RandomNumberGenerator.GetBytes((2 << 20) + 5);
        var v2 = RandomNumberGenerator.GetBytes((3 << 20) + 7);
        var vault = new MemoryVault();
        Directory.CreateDirectory(syncRoot);
        var path = Path.Combine(syncRoot, "video.bin");
        File.WriteAllBytes(path, v1);
        var mode = PlaceholderCompatibility.Set(seen);
        try
        {
            using (var provider = Provider(syncRoot, vault, vaultId))
            {
                provider.Start();
                await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path));
                Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), $"the file was never sent and marked in sync; stderr={stderr}");
                provider.Pin("video.bin");
                await Task.Delay(1000);
            }
            Assert.NotNull(LockedExplorerFolder.HideWhileLocked(syncRoot, "test", vaultId));
            Assert.NotEqual(0, (int)(File.GetAttributes(path) & Pinned));
            var newer = vault.Add("video.bin", v2);
            var sent = vault.Puts.Count;

            Assert.True(LockedExplorerFolder.PrepareForUnlock(syncRoot));
            using (var provider = Provider(syncRoot, vault, vaultId))
            {
                provider.Start();
                await WaitUntilAsync(
                    () => provider.SyncState.GetBaseline("video.bin")?.RemoteRevision == newer.Revision
                        && CloudFilesProvider.IsInSyncPlaceholder(path)
                        && (File.GetAttributes(path) & RecallOnDataAccess) == 0,
                    () => provider.RefreshDirectoryAsync(""),
                    timeout: TimeSpan.FromSeconds(60));
                await Task.Delay(1500);
                Assert.True(sent == vault.Puts.Count, $"expected {sent} puts, got {vault.Puts.Count}; stderr={stderr}");
                Assert.True(newer.Revision == provider.SyncState.GetBaseline("video.bin")?.RemoteRevision, $"baseline rev={provider.SyncState.GetBaseline("video.bin")?.RemoteRevision}; stderr={stderr}");
                Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), $"not in sync; stderr={stderr}");
                Assert.Equal(v2.Length, new FileInfo(path).Length);
                Assert.NotEqual(0, (int)(File.GetAttributes(path) & Pinned));
                Assert.Equal(0, (int)(File.GetAttributes(path) & RecallOnDataAccess));
            }
        }
        finally
        {
            if (mode >= 0) PlaceholderCompatibility.Set(mode);
            CleanUp(syncRoot);
        }
    }

    /// <summary>
    /// C-1 through the provider and Windows' Cloud Files (the live reproduction: 15 sends, or 15 conflict copies, in 12
    /// seconds): a file saved and kept open for writing by its program is not sent at all while it stays open (Wave 3,
    /// R-4: its half-written state never reaches the vault), and once closed goes up once (with a conflict: one copy) and
    /// is marked in sync (or gives way) without being sent again.
    /// </summary>
    [Fact]
    public async Task Cloud_files_a_file_held_open_for_writing_is_sent_once()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        foreach (var conflict in new[] { false, true })
        {
            var vaultId = conflict ? "vault-held-conflict" : "vault-held";
            var syncRoot = SyncRootPath();
            var vault = new MemoryVault();
            if (conflict) vault.Add("book.bin", RandomNumberGenerator.GetBytes(50_000));
            Directory.CreateDirectory(syncRoot);
            var path = Path.Combine(syncRoot, "book.bin");
            try
            {
                using var provider = Provider(syncRoot, vault, vaultId);
                // (saved by its program, and kept open: before the vault's version of its name is shown here, as in the live reproduction)
                using (var held = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
                {
                    held.Write(RandomNumberGenerator.GetBytes(100_000));
                    held.Flush(flushToDisk: true);
                    provider.Start();
                    await Task.Delay(10_000);
                    Assert.Empty(vault.Puts);
                    Assert.True(provider.IsTransferring);
                }
                // (closed: the next minute's scan, done here at once)
                await WaitUntilAsync(() => CloudFilesProvider.IsInSyncPlaceholder(path), () => provider.UploadWhenReadyAsync(path));
                await Task.Delay(1500);
                Assert.True(CloudFilesProvider.IsInSyncPlaceholder(path), conflict ? "the file never gave way" : "the file was never marked in sync");
                Assert.Single(vault.Puts);
                if (conflict) Assert.StartsWith("book (", Assert.Single(vault.Puts), StringComparison.Ordinal);
                Assert.False(provider.SyncState.ContainsCopy("book.bin"));
            }
            finally { CleanUp(syncRoot); }
        }
    }

    /// <summary>
    /// Sol P1-3, Windows' Cloud Files: a placeholder in sync with its data here makes a receipt for a deletion in the vault;
    /// once written to (no longer in sync), or while a program holds it open for writing, it makes none, though its bytes
    /// can still be read (the receipt read them after a look at its state by name, and the save in between was removed).
    /// </summary>
    [Fact]
    public void Cloud_files_only_a_placeholder_in_sync_on_its_own_handle_makes_a_deletion_receipt()
    {
        Assert.True(WithCloudFiles, "Windows Cloud Files API (cldapi.dll) is required for real CFAPI tests.");
        using var syncRoot = new ConnectedSyncRoot("CryptDrive deletion receipt test");
        var (file, sha) = syncRoot.Write("report.bin", 200_000);
        Assert.Equal(CloudFilesProvider.MarkOutcome.Marked, CloudFilesProvider.TryMarkInSync(file, "report.bin", 200_000, Convert.FromHexString(sha), null, convertToPlaceholder: true, out _));
        Assert.True(CloudFilesProvider.IsInSyncPlaceholder(file));
        Assert.Equal(sha, Convert.ToHexString(LocalCleanup.Verified.InSyncPlaceholder(file)!.Sha256!));
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            Assert.Null(LocalCleanup.Verified.InSyncPlaceholder(file));
        using (var edit = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read)) edit.Write("saved here"u8);
        Assert.False(CloudFilesProvider.IsInSyncPlaceholder(file));
        Assert.NotNull(LocalCleanup.Verified.InSync(file));
        Assert.Null(LocalCleanup.Verified.InSyncPlaceholder(file));
    }

    // ================================================================= helpers

    private CloudFilesProvider Provider(string syncRoot, MemoryVault vault, string vaultId, long maxCompareBytes = 1024) =>
        new(syncRoot, vault)
        {
            DisplayName = "CryptDrive loop test", VaultId = vaultId, BaselineFile = Path.Combine(_root, vaultId + ".baseline"),
            // (2 MB stands for the 712 MB video: too large to compare byte for byte)
            MaxCompareBytes = maxCompareBytes
        };

    private static string SyncRootPath() => Path.Combine(Path.GetTempPath(), "CryptDriveLoopTest-" + Guid.NewGuid().ToString("N")[..8], "Vault");

    /// <summary>Takes the test's sync root out of Explorer and deletes it (the provider is disconnected by then).</summary>
    private static void CleanUp(string syncRoot)
    {
        try { if (ShellSyncRootRegistration.IsRegistered(syncRoot)) LockedExplorerFolder.HideWhileLocked(syncRoot, "test"); }
        catch (COMException) { }
        try { if (ShellSyncRootRegistration.IsRegistered(syncRoot)) ShellSyncRootRegistration.Unregister(syncRoot); }
        catch (COMException) { }
        try { Directory.Delete(Path.GetDirectoryName(syncRoot)!, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Waits until <paramref name="done"/> holds (30 s at most, or <paramref name="timeout"/>), trying <paramref name="again"/> every 3 s meanwhile (as each minute's scan would).</summary>
    private static async Task WaitUntilAsync(Func<bool> done, Func<Task>? again = null, TimeSpan? timeout = null)
    {
        var started = DateTime.UtcNow;
        var tried = started;
        while (!done() && DateTime.UtcNow - started < (timeout ?? TimeSpan.FromSeconds(30)))
        {
            await Task.Delay(100);
            if (again is null || DateTime.UtcNow - tried < TimeSpan.FromSeconds(3)) continue;
            tried = DateTime.UtcNow;
            await again();
        }
    }

    private static string IdOf(string file) => FileHandles.IdentityOf(file, directory: false)!.Value.ToString();

    /// <summary>A sync root of the test's own, registered and connected as the provider connects (no callbacks: nothing is fetched, and the process's own reads never wait for a fetch), taken away when disposed.</summary>
    private sealed class ConnectedSyncRoot : IDisposable
    {
        private readonly CF_CALLBACK_REGISTRATION[] _callbacks = [CF_CALLBACK_REGISTRATION.CF_CALLBACK_REGISTRATION_END];
        private readonly CF_CONNECTION_KEY _key;
        public string Root { get; } = SyncRootPath();

        public ConnectedSyncRoot(string name)
        {
            Directory.CreateDirectory(Root);
            ShellSyncRootRegistration.Register(Root, name);
            CfConnectSyncRoot(Root, _callbacks, IntPtr.Zero, CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH | CF_CONNECT_FLAGS.CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION, out _key).ThrowIfFailed();
        }

        /// <summary>A plain file of random bytes in the sync root, and their SHA-256.</summary>
        public (string Path, string Sha256) Write(string name, int size)
        {
            var bytes = RandomNumberGenerator.GetBytes(size);
            var path = Path.Combine(Root, name);
            File.WriteAllBytes(path, bytes);
            return (path, Sha256Of(bytes));
        }

        public void Dispose()
        {
            CfDisconnectSyncRoot(_key);
            GC.KeepAlive(_callbacks);
            CleanUp(Root);
        }
    }

    /// <summary>
    /// Windows' Cloud Files as the test says: each file read as it is (<see cref="CloudFilesProvider.LocalEvidenceOf"/>), and
    /// whether the file gives way to the vault's version answered by <paramref name="takeVault"/> (counted); the placeholders
    /// made are only noted.
    /// </summary>
    private sealed class ScriptedPlaceholders(Func<bool> takeVault) : IPlaceholderSystem
    {
        public int Calls;
        /// <summary>How many times a file was read whole for its evidence (a look at the vault's folder).</summary>
        public int Evidences;
        public readonly ConcurrentQueue<string> Created = new();
        /// <summary>The vault's version and what the file was expected to be, at the last call.</summary>
        public VaultEntry? LastEntry;
        public LocalEvidence? LastExpected;
        public LocalEvidence Evidence(string path)
        {
            Interlocked.Increment(ref Evidences);
            return CloudFilesProvider.LocalEvidenceOf(path);
        }
        public string? FileId(string path) => FileHandles.IdentityOf(path, directory: false)?.ToString();
        public void Create(string parent, VaultEntry entry) => Created.Enqueue(entry.Path);

        public bool TakeVault(string path, VaultEntry entry, LocalEvidence expected)
        {
            Interlocked.Increment(ref Calls);
            (LastEntry, LastExpected) = (entry, expected);
            return takeVault();
        }
    }

    /// <summary>Windows' own placeholders, each full read of a file for its evidence counted.</summary>
    private sealed class CountingPlaceholders : IPlaceholderSystem
    {
        public int Evidences;
        public LocalEvidence Evidence(string path)
        {
            Interlocked.Increment(ref Evidences);
            return WindowsPlaceholders.Instance.Evidence(path);
        }
        // (a look at whether a file holds no data reads none of it: not counted)
        public LocalEvidence? NoDataEvidence(string path) => WindowsPlaceholders.Instance.NoDataEvidence(path);
        public LocalEvidence? MadeEvidence(string path, VaultEntry entry) => WindowsPlaceholders.Instance.MadeEvidence(path, entry);
        public string? FileId(string path) => WindowsPlaceholders.Instance.FileId(path);
        public void Create(string parent, VaultEntry entry) => WindowsPlaceholders.Instance.Create(parent, entry);
        public bool TakeVault(string path, VaultEntry entry, LocalEvidence expected) => WindowsPlaceholders.Instance.TakeVault(path, entry, expected);
    }

    /// <summary>
    /// Makes a plain file of a sync root a placeholder that is not in sync, its data kept here (the owner's 712 MB video on
    /// 2026-12-05: attributes 0x2420, NOT_IN_SYNC, data on this PC), the folder registered and connected only for that, as
    /// an earlier run of CryptDrive left it.
    /// </summary>
    private static void MakeOutOfSyncPlaceholder(string syncRoot, string path)
    {
        ShellSyncRootRegistration.Register(syncRoot, "CryptDrive loop test");
        CF_CALLBACK_REGISTRATION[] callbacks = [CF_CALLBACK_REGISTRATION.CF_CALLBACK_REGISTRATION_END];
        CfConnectSyncRoot(syncRoot, callbacks, IntPtr.Zero, CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH | CF_CONNECT_FLAGS.CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION, out var key).ThrowIfFailed();
        try { CloudFilesProvider.ConvertToPlaceholderOutOfSync(path, Path.GetRelativePath(syncRoot, path).Replace('\\', '/')); }
        finally
        {
            CfDisconnectSyncRoot(key);
            GC.KeepAlive(callbacks);
        }
    }

    /// <summary>A vault in memory with objects and versions (each write a new version), what was sent to it, and what it was asked.</summary>
    private sealed class MemoryVault : IVaultBackend
    {
        private readonly ConcurrentDictionary<string, (byte[] Bytes, VaultEntry Entry)> _files = new(StringComparer.OrdinalIgnoreCase);
        private int _versions;
        public VaultIndex Index { get; } = new();
        public readonly ConcurrentQueue<string> Puts = new();
        public int CurrentAsked;
        /// <summary>How many reads of a file's bytes began (each read from its first byte).</summary>
        public int ReadsStarted;
        /// <summary>Waited for before any range of a file's bytes is read.</summary>
        public Task? BeforeRead { get; set; }
        /// <summary>Whether the index learns of the files only as they are listed (not as they are added).</summary>
        public bool IndexOnList { get; init; }
        /// <summary>How long a listing takes.</summary>
        public TimeSpan ListDelay { get; init; }
        /// <summary>Waited for before a file is written.</summary>
        public Func<string, Task>? BeforePut { get; set; }
        /// <summary>The paths the vault cannot be asked about now (a timeout, a 5xx): asking throws.</summary>
        public Func<string, bool>? FailCurrent { get; set; }
        /// <summary>Whether a file is moved when asked (else nothing is: the vault no longer has the item).</summary>
        public bool Moves { get; init; }

        public VaultEntry Add(string path, byte[] bytes)
        {
            var entry = new VaultEntry(path, false, bytes.Length, DateTimeOffset.UtcNow.AddHours(-1), "r" + Interlocked.Increment(ref _versions), "o:" + path);
            _files[path] = (bytes, entry);
            if (!IndexOnList) Index.Entries[path] = entry;
            return entry;
        }

        public VaultEntry Entry(string path) => _files[path].Entry;
        public byte[] Bytes(string path) => _files[path].Bytes;
        public string Text(string path) => System.Text.Encoding.UTF8.GetString(Bytes(path));

        private static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

        public async Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
        {
            if (ListDelay > TimeSpan.Zero) await Task.Delay(ListDelay, cancellationToken);
            var children = _files.Values.Select(file => file.Entry).Where(entry => Parent(entry.Path).Equals(directory.Trim('/'), StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var child in children) Index.Entries[child.Path] = child;
            return children;
        }

        public async Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) =>
            await destination.WriteAsync(Bytes(vaultPath), cancellationToken);

        public async Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (offset == 0) Interlocked.Increment(ref ReadsStarted);
            if (BeforeRead is { } gate) await gate.WaitAsync(cancellationToken);
            var data = Bytes(vaultPath);
            var count = (int)Math.Max(0, Math.Min(destination.Length, data.Length - offset));
            data.AsMemory((int)offset, count).CopyTo(destination);
            return count;
        }

        public async Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            if (await CurrentFileAsync(vaultPath, cancellationToken) is not { IsDirectory: false } now
                || now.PlaintextSize != expectedSize
                || (expectedVersion is not null && !string.Equals(now.Revision, expectedVersion, StringComparison.Ordinal)))
                throw new StorageFileChangedException(vaultPath);
            var snapshot = Bytes(vaultPath);
            return new VaultReadHandle(async (offset, destination, token) =>
            {
                if (offset == 0) Interlocked.Increment(ref ReadsStarted);
                if (BeforeRead is { } gate) await gate.WaitAsync(token);
                var count = (int)Math.Max(0, Math.Min(destination.Length, snapshot.Length - offset));
                snapshot.AsMemory((int)offset, count).CopyTo(destination);
                return count;
            });
        }

        public async Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default)
        {
            if (BeforePut is { } before) await before(vaultPath);
            using var copy = new MemoryStream();
            await plaintext.CopyToAsync(copy, cancellationToken);
            var entry = new VaultEntry(vaultPath, false, copy.Length, DateTimeOffset.UtcNow, "r" + Interlocked.Increment(ref _versions), "o:" + vaultPath + ":" + _versions);
            _files[vaultPath] = (copy.ToArray(), entry);
            Index.Entries[vaultPath] = entry;
            Puts.Enqueue(vaultPath);
        }

        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => throw new InvalidOperationException("nothing is deleted in these tests");
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
        {
            if (!Moves || !_files.TryRemove(oldPath, out var file)) return Task.FromResult(false);
            var moved = file.Entry with { Path = newPath };
            _files[newPath] = (file.Bytes, moved);
            Index.Entries.TryRemove(oldPath, out _);
            Index.Entries[newPath] = moved;
            return Task.FromResult(true);
        }

        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref CurrentAsked);
            if (FailCurrent?.Invoke(vaultPath) == true) throw new HttpRequestException("The vault did not answer in time (a test's stand-in).");
            return Task.FromResult(_files.TryGetValue(vaultPath, out var file) ? file.Entry : null);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
