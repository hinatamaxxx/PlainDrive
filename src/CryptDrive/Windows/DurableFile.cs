namespace CryptDrive.Windows;

/// <summary>
/// A small record of this PC kept so that a crash never leaves it half written and nobody else can read it (contracts
/// D and F): its bytes are sealed with DPAPI for this Windows account (with an entropy of the record's kind), written
/// to a new temporary file in the same folder, flushed to the disk (<c>Flush(true)</c>), and swapped in atomically
/// with <c>File.Move(..., overwrite: true)</c>. A record that cannot be written so throws: the step it is the record
/// of is not taken.
/// <para>
/// Three-valued (Wave 3, the three-valued verification principle): <see cref="Read"/> tells "there is no record" (null)
/// from "there is one, and it cannot be read now" (it throws), never one for the other; the callers keep a record they
/// could not read rather than write an empty one over it.
/// </para>
/// </summary>
internal static class DurableFile
{
    /// <summary>How often a swap that met another program holding the record (a virus scan, a backup) is tried (Fable R-6).</summary>
    private const int SwapAttempts = 5;

    public static void Write(string path, byte[] content, byte[] entropy)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var sealedBytes = Crypto.DataProtection.Protect(content, entropy);
        var temporary = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                output.Write(sealedBytes);
                output.Flush(flushToDisk: true);
            }
            // (a sharing violation is another program reading the record for a moment: tried again shortly, as AppSettings does)
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, overwrite: true);
                    break;
                }
                catch (IOException error) when (attempt < SwapAttempts && IsHeldElsewhere(error)) { Thread.Sleep(100 * attempt); }
                catch (UnauthorizedAccessException) when (attempt < SwapAttempts) { Thread.Sleep(100 * attempt); }
            }
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The record's content, or null only when there is none (the file, or its folder, is not there: a first start).
    /// A record that is there but cannot be read now (held by another program, refused, damaged, of another account)
    /// throws: never taken for "none".
    /// </summary>
    public static byte[]? Read(string path, byte[] entropy)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        return Crypto.DataProtection.Unprotect(bytes, entropy);
    }

    /// <summary>ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION.</summary>
    private static bool IsHeldElsewhere(IOException error) => error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);
}
