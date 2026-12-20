using CryptDrive.Vault;

namespace CryptDrive.Upload;

/// <summary>
/// Pure in-memory read-only pre-purchase demo drive (never stored in <c>settings.json</c> and never registered as a
/// CFAPI SyncRoot). Backed directly by <see cref="InMemoryDemoDriveBackend"/> with zero HTTP fetches, zero encryption,
/// and zero local disk mirror.
/// </summary>
internal static class DemoVault
{
    public const string VaultId = "plaindrive-local-demo";
    public const string DemoAccountEmail = "demo@example.com";
    public const string DemoAccountGroupKey = "gdrive:demo";
    public const string LocationScheme = "demodrive";

    private static readonly object Gate = new();
    private static readonly HashSet<string> DownloadedPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> CachedExtracts = new(StringComparer.OrdinalIgnoreCase);

    static DemoVault()
    {
        SeedDefaultPrefetchedLocked();
    }

    internal static bool InstantDownloadForTesting { get; set; }

    public static bool IsDemoLocation(string? location) =>
        !string.IsNullOrEmpty(location)
        && location.StartsWith(LocationScheme + ":", StringComparison.Ordinal);

    public static string LocationFor(string language) =>
        $"{LocationScheme}:{(string.IsNullOrWhiteSpace(language) ? "ja" : language.Trim())}";

    public static string CurrentLocation => LocationFor(Loc.EffectiveLanguage);

    public static bool IsReadyForCurrentLanguage => true;

    public static VaultProfile Profile => new()
    {
        Id = VaultId,
        Name = Loc.T("デモドライブ"),
        EncryptedFolder = CurrentLocation,
        DrivePath = "/" + Loc.T("デモドライブ"),
        SyncFolder = "",
        ExplorerSync = false
    };

    /// <summary>Only the built-in read-only in-memory demo drive is independent of Google setup and license.</summary>
    internal static bool IsAllowed(VaultProfile vault) =>
        vault is not null
        && string.Equals(vault.Id, VaultId, StringComparison.Ordinal)
        && IsDemoLocation(vault.EncryptedFolder);

    private static string NormalizePath(string path) => path.Replace('\\', '/').Trim('/');

    private static void SeedDefaultPrefetchedLocked()
    {
        foreach (var path in InMemoryDemoDriveBackend.DefaultPrefetchedPaths)
            DownloadedPaths.Add(NormalizePath(path));
    }

    public static bool IsDownloaded(string path)
    {
        var normalized = NormalizePath(path);
        lock (Gate) return DownloadedPaths.Contains(normalized);
    }

    public static Explorer.LocalState StateOf(string path, bool isDirectory)
    {
        var normalized = NormalizePath(path);
        if (!isDirectory)
        {
            lock (Gate) return DownloadedPaths.Contains(normalized) ? Explorer.LocalState.Available : Explorer.LocalState.OnlineOnly;
        }

        var descendants = InMemoryDemoDriveBackend.VisibleDescendantFiles(
            normalized,
            AppSettings.CachedShowGoogleDocsShortcuts,
            AppSettings.Load().ExplorerHiddenItems);
        if (descendants.Count == 0) return Explorer.LocalState.OnlineOnly;
        lock (Gate) return descendants.All(DownloadedPaths.Contains) ? Explorer.LocalState.Available : Explorer.LocalState.OnlineOnly;
    }

    public static void MarkDownloaded(string path, string? windowId = null, string? extractedFile = null)
    {
        var normalized = NormalizePath(path);
        lock (Gate)
        {
            DownloadedPaths.Add(normalized);
            if (!string.IsNullOrEmpty(windowId) && !string.IsNullOrEmpty(extractedFile))
                CachedExtracts[$"{windowId}:{normalized}"] = extractedFile;
        }
    }

    public static string? TryGetCachedExtract(string windowId, string path)
    {
        var key = $"{windowId}:{NormalizePath(path)}";
        lock (Gate)
        {
            if (CachedExtracts.TryGetValue(key, out var file) && File.Exists(file))
                return file;
            CachedExtracts.Remove(key);
            return null;
        }
    }

    /// <summary>Resets demo download progress back to the initial mixed <c>✓</c>/<c>☁</c> prefetched state.</summary>
    public static void ResetDownloads()
    {
        lock (Gate)
        {
            DownloadedPaths.Clear();
            CachedExtracts.Clear();
            SeedDefaultPrefetchedLocked();
        }
    }

    public static void ClearDownloads() => ResetDownloads();

    public static void ForgetCache() => ResetDownloads();

    public static Task EnsureInitializedAndUnlockedAsync(CancellationToken cancellationToken = default)
    {
        NativeUnlock.Connect(Profile);
        return Task.CompletedTask;
    }

    public static void EnsureInitializedAndUnlocked() => NativeUnlock.Connect(Profile);

    public static Task<bool> RefreshManifestAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public static void LockAndCleanUpOnLicense()
    {
        ResetDownloads();
        NativeUnlock.Forget(Profile);
        Explorer.OpenedFiles.CleanUpVault(VaultId);
    }
}
