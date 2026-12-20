using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>Store-only distribution metadata exposed by <see cref="AppUpdater"/> (Velopack removed).</summary>
public sealed class AppUpdaterTests
{
    [Fact]
    public void Updates_are_delivered_by_microsoft_store_only()
    {
        Assert.True(AppUpdater.UpdatedByStore);
        Assert.False(string.IsNullOrWhiteSpace(AppUpdater.CurrentVersion));
        Assert.Equal("https://github.com/hinatamaxxx/PlainDrive", AppUpdater.RepositoryUrl);
        Assert.Equal(AppUpdater.RepositoryUrl, AppUpdater.ReleasesUrl);
    }
}
