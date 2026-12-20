namespace CryptDrive.Windows;

/// <summary>
/// Decides whether an implicit Cloud Files read (<c>CF_CALLBACK_TYPE_FETCH_DATA</c> without
/// <c>CF_CALLBACK_FETCH_DATA_FLAG_EXPLICIT_HYDRATION</c>) comes from a Windows background crawler or preview/AV
/// scanner that would otherwise hydrate the entire online-only vault when scanning Explorer folders.
/// </summary>
public static class CloudHydrationPolicy
{
    /// <summary>STATUS_CLOUD_FILE_ACCESS_DENIED (0xC000CF18) from ntstatus.h.</summary>
    public const uint StatusCloudFileAccessDenied = 0xC000CF18;

    private static readonly HashSet<string> BlockedBackgroundExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "SearchIndexer.exe",
        "SearchProtocolHost.exe",
        "SearchFilterHost.exe",
        "MsMpEng.exe",
        "MpCmdRun.exe",
        "prevhost.exe"
    };

    private static readonly string[] BlockedDllHostClsids =
    [
        "{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}", // Thumbnail Cache Out-of-Proc Server
        "{3EB3C877-1F16-487C-9050-104DBCD66683}", // Property System
        "{9AA2F32D-362A-42D9-9328-24A483E2CCC3}"  // Shell Thumbnail / Property host
    ];

    public static bool ShouldBlockImplicitHydration(string? imagePath, string? commandLine, bool isExplicitHydration)
    {
        if (isExplicitHydration || string.IsNullOrWhiteSpace(imagePath)) return false;
        var lastSlash = imagePath.LastIndexOfAny(['\\', '/']);
        var executable = (lastSlash >= 0 ? imagePath[(lastSlash + 1)..] : imagePath).Trim();
        if (executable.Length == 0) return false;
        if (BlockedBackgroundExecutables.Contains(executable)) return true;
        if (executable.Equals("dllhost.exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(commandLine))
            return BlockedDllHostClsids.Any(clsid => commandLine.Contains(clsid, StringComparison.OrdinalIgnoreCase));
        return false;
    }
}
