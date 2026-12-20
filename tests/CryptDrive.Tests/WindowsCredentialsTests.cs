using System.Security.Cryptography;
using CryptDrive.Crypto;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Windows' Credential Manager, where the keys of automatic unlocking are kept: written, read, listed and deleted under
/// a name of the test's own ("CryptDrive-UnitTest-…", never a "CryptDrive:Vault:…" of the user's), deleted again
/// whatever happens.
/// </summary>
public sealed class WindowsCredentialsTests
{
    [Fact]
    public void ACredentialIsWrittenReadListedAndDeleted()
    {
        var target = "PlainDrive-UnitTest-" + Guid.NewGuid().ToString("N");
        var secret = RandomNumberGenerator.GetBytes(200);
        try
        {
            Assert.False(WindowsCredentials.Exists(target));
            Assert.Null(WindowsCredentials.Read(target));
            WindowsCredentials.Write(target, secret, "PlainDrive unit test", "PlainDrive unit test (deleted at once)");
            Assert.True(WindowsCredentials.Exists(target));
            Assert.Equal(secret, WindowsCredentials.Read(target));
            Assert.Contains(target, WindowsCredentials.Targets("PlainDrive-UnitTest-*"));
            // Written again: replaced.
            var other = RandomNumberGenerator.GetBytes(64);
            WindowsCredentials.Write(target, other, "PlainDrive unit test");
            Assert.Equal(other, WindowsCredentials.Read(target));
            Assert.True(WindowsCredentials.Delete(target));
            Assert.False(WindowsCredentials.Exists(target));
            Assert.False(WindowsCredentials.Delete(target));
            Assert.DoesNotContain(target, WindowsCredentials.Targets("PlainDrive-UnitTest-*"));
        }
        finally { WindowsCredentials.Delete(target); }
    }

    [Fact]
    public void CredentialTargetPrefixIsIsolatedToPlainDrive()
    {
        Assert.Equal(AppBrand.CredentialPrefix, WindowsCredentials.TargetPrefix);
        Assert.StartsWith("PlainDrive/", WindowsCredentials.TargetPrefix, StringComparison.Ordinal);
        Assert.DoesNotContain("CryptDrive", WindowsCredentials.TargetPrefix, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheCredentialManagerOpensOnWindowsCredentials() =>
        // (checked by hand on Windows 11: without /page it opens on "Web 資格情報")
        Assert.Equal("/name Microsoft.CredentialManager /page ?SelectedVault=CredmanVault", WindowsCredentials.WindowsCredentialsPage);
}
