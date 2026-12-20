namespace CryptDrive.Windows;

public static class CloudCallbackPath
{
    public static string FullPath(string syncRoot, string pathOnVolume)
    {
        syncRoot = Path.GetFullPath(syncRoot).TrimEnd(Path.DirectorySeparatorChar);
        var volumeRoot = Path.GetPathRoot(syncRoot) ?? throw new ArgumentException("Sync root has no volume.", nameof(syncRoot));
        var fullPath = Path.GetFullPath(Path.IsPathFullyQualified(pathOnVolume)
            ? pathOnVolume
            : Path.Combine(volumeRoot, pathOnVolume.TrimStart(Path.DirectorySeparatorChar)));
        if (!fullPath.Equals(syncRoot, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(syncRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Cloud callback path escapes the sync root: {pathOnVolume}");
        return fullPath;
    }

    /// <summary>Whether a callback path is inside the sync root (a move to the Recycle Bin, for example, is not).</summary>
    public static bool IsInside(string syncRoot, string pathOnVolume)
    {
        try { FullPath(syncRoot, pathOnVolume); return true; }
        catch (IOException) { return false; }
    }

    public static string RelativePath(string syncRoot, string pathOnVolume)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(syncRoot), FullPath(syncRoot, pathOnVolume));
        return relative == "." ? string.Empty : relative.Replace('\\', '/');
    }
}
