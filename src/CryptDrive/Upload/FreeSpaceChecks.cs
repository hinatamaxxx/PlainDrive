namespace CryptDrive.Upload;

/// <summary>
/// Lightweight pre-flight free space checks using standard <see cref="DriveInfo"/>.
/// Never false-blocks when free space cannot be determined (e.g. UNC paths, disconnected drives, or inaccessible volumes).
/// </summary>
internal static class FreeSpaceChecks
{
    /// <summary>Test seam overriding local free-space lookup (returns available bytes or <c>null</c> for unknown).</summary>
    internal static Func<string, long?>? LocalFreeBytesForTesting { get; set; }

    /// <summary>
    /// Returns available free bytes for the volume containing <paramref name="targetPath"/>, or <c>null</c> if unknown
    /// (such as UNC network shares where <see cref="DriveInfo"/> does not apply, or I/O errors).
    /// </summary>
    internal static long? TryGetAvailableFreeSpace(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return null;
        if (LocalFreeBytesForTesting is { } probe) return probe(targetPath);
        try
        {
            var full = Path.GetFullPath(targetPath);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Byte size stored on Google Drive for <paramref name="plaintextBytes"/> (passthrough, zero encryption overhead).</summary>
    internal static long CiphertextSize(long plaintextBytes) => Math.Max(0L, plaintextBytes);
}
