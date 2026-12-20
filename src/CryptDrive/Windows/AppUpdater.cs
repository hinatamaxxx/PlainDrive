namespace CryptDrive.Windows;

/// <summary>
/// Application version, repository URL, and Microsoft Store build identity.
/// PlainDrive is distributed exclusively via the Microsoft Store, which delivers all updates
/// via official <c>StoreContext</c> package update APIs (Microsoft Store Policy 10.2.4).
/// </summary>
public static class AppUpdater
{
    /// <summary>Public source-inspection repository URL.</summary>
    public const string RepositoryUrl = "https://github.com/hinatamaxxx/PlainDrive";

    /// <summary>Compatibility alias for <see cref="RepositoryUrl"/>.</summary>
    public const string ReleasesUrl = RepositoryUrl;

    /// <summary>Official support and troubleshooting guide URL.</summary>
    public const string SupportUrl = "https://hinatamaxxx.github.io/PlainDrive/support.html";

    /// <summary>Official contact and feedback form page URL (hosted on GitHub Pages, embedding/linking the Google Form).</summary>
    public const string ContactUrl = "https://hinatamaxxx.github.io/PlainDrive/contact.html";

    /// <summary>Public GitHub Issues URL.</summary>
    public const string IssuesUrl = RepositoryUrl + "/issues";

    public static string CurrentVersion =>
        typeof(AppUpdater).Assembly.GetName().Version is { } version ? $"{version.Major}.{version.Minor}.{version.Build}" : "?";

    /// <summary>Built for the Microsoft Store's package (Pack-StoreMsix.ps1, StoreBuild=true).</summary>
#if STORE_BUILD
    public static bool IsStoreBuild => true;
#else
    public static bool IsStoreBuild { get; } = HasMetadata("StoreBuild");
#endif

    /// <summary>The Store delivers all updates for CryptDrive.</summary>
    public static bool UpdatedByStore => true;

    private static bool HasMetadata(string key) => typeof(AppUpdater).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false).Cast<System.Reflection.AssemblyMetadataAttribute>()
        .Any(attribute => attribute.Key == key && attribute.Value == "true");
}
