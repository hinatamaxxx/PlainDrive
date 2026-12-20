using System.Diagnostics;
using CryptDrive.Upload;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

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
}
