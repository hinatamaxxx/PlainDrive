using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

public sealed class CloudCallbackPathTests
{
    [Theory]
    [InlineData(@"X:\Cryptomator", @"\Cryptomator", "")]
    [InlineData(@"X:\Cryptomator", @"\Cryptomator\docs\note.txt", "docs/note.txt")]
    [InlineData(@"C:\Users\test\Vault", @"\Users\test\Vault\note.txt", "note.txt")]
    public void ConvertsVolumeRelativeCallbackPaths(string syncRoot, string pathOnVolume, string expected)
    {
        Assert.Equal(expected, CloudCallbackPath.RelativePath(syncRoot, pathOnVolume));
    }

    [Fact]
    public void RejectsPathsOutsideTheSyncRoot()
    {
        Assert.Throws<IOException>(() => CloudCallbackPath.RelativePath(@"X:\Cryptomator", @"\Other\note.txt"));
    }

    [Theory]
    [InlineData(@"\Users\test\Vault\a\note.txt", true)]
    [InlineData(@"\$Recycle.Bin\S-1-5-21-1\$R60LPY2.txt", false)]
    [InlineData(@"\Users\test\Vault2\note.txt", false)]
    public void AMoveToTheRecycleBinLeavesTheSyncRoot(string target, bool inside) =>
        Assert.Equal(inside, CloudCallbackPath.IsInside(@"C:\Users\test\Vault", target));
}
