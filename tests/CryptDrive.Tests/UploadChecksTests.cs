using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>What is checked before a direct upload, shared by the dialog and the paste into a vault folder.</summary>
public sealed class UploadChecksTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CryptDriveTests-" + Guid.NewGuid().ToString("N"));
    private readonly VaultProfile _vault;

    public UploadChecksTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Vault", "docs"));
        Directory.CreateDirectory(Path.Combine(_root, "Elsewhere"));
        File.WriteAllText(Path.Combine(_root, "Elsewhere", "a.txt"), "a");
        _vault = new VaultProfile { Name = "Work", ExplorerSync = true, SyncFolder = Path.Combine(_root, "Vault") + "\\" };
    }

    [Fact]
    public void TheExplorerFolderTellsTheVaultAndTheFolderInIt()
    {
        var vaults = new[] { new VaultProfile { Name = "Hidden", ExplorerSync = false, SyncFolder = Path.Combine(_root, "Vault") }, _vault };
        Assert.Equal((_vault, ""), VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Vault")));
        Assert.Equal((_vault, ""), VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Vault") + "\\"));
        Assert.Equal((_vault, "docs/2026"), VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Vault", "docs", "2026")));
        Assert.Equal((_vault, "DOCS"), VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "VAULT", "DOCS")));
        Assert.Null(VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Vault2")));
        Assert.Null(VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Elsewhere")));
    }

    [Fact]
    public void TheSourcesAreRefusedWhenMissingAWholeDriveOrAlreadyInAVault()
    {
        var profiles = new[] { _vault };
        Assert.Null(UploadChecks.SourceProblem([Path.Combine(_root, "Elsewhere", "a.txt"), Path.Combine(_root, "Elsewhere")], profiles));
        Assert.Equal("送るものがありません", UploadChecks.SourceProblem([], profiles)?.Title);
        Assert.Equal("見つかりません", UploadChecks.SourceProblem([Path.Combine(_root, "missing.txt")], profiles)?.Title);
        Assert.Equal("ドライブ全体は送れません", UploadChecks.SourceProblem([Path.GetPathRoot(_root)!.TrimEnd('\\')], profiles)?.Title);
        var inside = UploadChecks.SourceProblem([Path.Combine(_root, "Vault", "docs")], profiles);
        Assert.Equal("すでにドライブの中にあります", inside?.Title);
        Assert.Contains("Work", inside?.Message);
    }

    /// <summary>
    /// B6 (Sol #4): an item of a vault's Windows Explorer folder spelled so that its path does not start with the folder
    /// ("\\?\C:\…", a subst drive standing for the folder) is inside it all the same, by what its folders are: refused with
    /// the same message, never uploaded and then deleted. A source outside is proven outside; one whose folders cannot be
    /// read is sent but not proven outside (a cut keeps it).
    /// </summary>
    [Fact]
    public void AnAliasOfTheVaultsFolderIsInsideByWhatItIs()
    {
        var profiles = new[] { _vault };
        var placeholder = Path.Combine(_root, "Vault", "docs", "p.txt");
        File.WriteAllText(placeholder, "p");
        // "\\?\": the same file under a path that does not start with the vault's folder.
        var extended = @"\\?\" + placeholder;
        Assert.Null(VaultCatalog.ExplorerFolderOf(profiles, extended));
        var refused = UploadChecks.SourceProblem([extended], profiles, out var proven);
        Assert.Equal("すでにドライブの中にあります", refused?.Title);
        Assert.Contains("Work", refused?.Message);
        Assert.False(proven);
        // (the folder itself under that spelling, too)
        Assert.Equal("すでにドライブの中にあります", UploadChecks.SourceProblem([@"\\?\" + Path.Combine(_root, "Vault")], profiles)?.Title);
        // A file of elsewhere: outside, proven.
        Assert.Null(UploadChecks.SourceProblem([Path.Combine(_root, "Elsewhere", "a.txt")], profiles, out proven));
        Assert.True(proven);

        // A subst drive's spelling: "Alias" stands for the vault's folder (it is that folder, as S:\ is under subst).
        var alias = Path.Combine(_root, "Alias");
        Directory.CreateDirectory(Path.Combine(alias, "docs"));
        File.WriteAllText(Path.Combine(alias, "docs", "q.txt"), "q");
        var vaultFolder = Path.Combine(_root, "Vault");
        UploadChecks.IdentityForTesting.Value = (path, directory) =>
            CryptDrive.Windows.FileHandles.IdentityOf(string.Equals(path.TrimEnd('\\'), alias, StringComparison.OrdinalIgnoreCase) ? vaultFolder : path, directory);
        try
        {
            Assert.Equal("すでにドライブの中にあります", UploadChecks.SourceProblem([Path.Combine(alias, "docs", "q.txt")], profiles, out proven)?.Title);
            Assert.False(proven);
            // A folder above the vault's, under another spelling: it holds the vault.
            UploadChecks.IdentityForTesting.Value = (path, directory) =>
                CryptDrive.Windows.FileHandles.IdentityOf(string.Equals(path.TrimEnd('\\'), alias, StringComparison.OrdinalIgnoreCase) ? _root : path, directory);
            Assert.Equal("ドライブのフォルダーを含むフォルダーは送れません", UploadChecks.SourceProblem([alias], profiles)?.Title);
            // A folder above the source that cannot be read: sent, but not proven outside.
            var elsewhere = Path.Combine(_root, "Elsewhere");
            UploadChecks.IdentityForTesting.Value = (path, directory) =>
                string.Equals(path.TrimEnd('\\'), elsewhere, StringComparison.OrdinalIgnoreCase) ? null : CryptDrive.Windows.FileHandles.IdentityOf(path, directory);
            Assert.Null(UploadChecks.SourceProblem([Path.Combine(elsewhere, "a.txt")], profiles, out proven));
            Assert.False(proven);
        }
        finally { UploadChecks.IdentityForTesting.Value = null; }
    }

    [Fact]
    public void TheDestinationIsNormalizedAndChecked()
    {
        Assert.Equal("", UploadChecks.NormalizeDestination(" / "));
        Assert.Equal("docs/2026", UploadChecks.NormalizeDestination("\\docs\\2026/"));
        Assert.Equal("docs/photos", UploadChecks.NormalizeDestination("docs//photos"));
        Assert.Throws<ArgumentException>(() => UploadChecks.NormalizeDestination("docs/a:b"));
        Assert.Equal("Work", UploadChecks.DestinationName(_vault, ""));
        Assert.Equal("2026", UploadChecks.DestinationName(_vault, "docs/2026"));
        Assert.Equal("a/b", UploadChecks.Combine("a", "b"));
        Assert.Equal("b", UploadChecks.Combine("", "b"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
