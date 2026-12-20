namespace CryptDrive.Windows;

/// <summary>
/// Identifies OS shell metadata files and transient editor/browser temporary files (OneDrive / Google Drive / iCloud parity).
/// </summary>
public static class TransientSyncFiles
{
    /// <summary>
    /// OS shell metadata files (<c>desktop.ini</c>, <c>Thumbs.db</c>, <c>ehthumbs.db</c>, <c>.DS_Store</c>) that Windows
    /// Explorer or thumbnailers may hold open briefly and that must neither block vault operations nor upload to the cloud.
    /// </summary>
    public static bool IsOsShellMetadata(string? fileName) =>
        !string.IsNullOrEmpty(fileName) && (
            fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("ehthumbs.db", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Files excluded from cloud upload and remote directory sync: OS shell metadata, Microsoft Office / LibreOffice lock
    /// files (<c>~$*</c>, <c>.~lock.*#</c>), and transient download/save extensions (<c>.tmp</c>, <c>.temp</c>,
    /// <c>.crdownload</c>, <c>.part</c>, <c>.partial</c>).
    /// </summary>
    public static bool IsIgnoredForCloudSync(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (IsOsShellMetadata(fileName)) return true;
        if (fileName.StartsWith("~$", StringComparison.Ordinal)) return true;
        if (fileName.StartsWith(".~lock.", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith('#')) return true;
        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".temp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase);
    }
}
