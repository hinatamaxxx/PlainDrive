using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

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
