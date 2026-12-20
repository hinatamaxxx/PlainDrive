using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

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
