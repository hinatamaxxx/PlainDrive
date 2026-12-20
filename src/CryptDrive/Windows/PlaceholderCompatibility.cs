using System.Runtime.InteropServices;

namespace CryptDrive.Windows;

/// <summary>
/// How this process sees Windows' Cloud Files placeholders (H-1 of the compound recheck, 2026-12-05). By default
/// (PHCM_DISGUISE_PLACEHOLDER) Windows shows them as they are only to a process connected to a sync root: once a
/// provider has disconnected (CfDisconnectSyncRoot) and the process holds no other connection, a placeholder with its
/// data here looks like a plain file — no reparse point, no in-sync state. The lock's note of the files kept in sync
/// (<see cref="LockedExplorerFolder.RecordKeptInSync"/>) is taken right after the disconnect, so for an owner with one vault
/// (and at every quit, and at a start that finds the vault locked) it noted nothing, and the next unlock sent every kept
/// file again (or, too large to compare and without an ancestor, as a conflict copy). Seen live at 02:07 on 2026-12-05.
/// <para>
/// CryptDrive asks to see placeholders as they are (PHCM_EXPOSE_PLACEHOLDERS) for the whole process, first thing at start
/// (Program.cs), whatever is connected; a connected provider sees them so anyway. The tests call it too.
/// </para>
/// </summary>
public static class PlaceholderCompatibility
{
    /// <summary>PHCM_DISGUISE_PLACEHOLDER: placeholders look like plain files to a process not connected to their sync root (Windows' default).</summary>
    public const sbyte Disguise = 1;

    /// <summary>PHCM_EXPOSE_PLACEHOLDERS: placeholders are seen as they are (reparse point, in-sync state), connected or not.</summary>
    public const sbyte Expose = 2;

    [DllImport("ntdll.dll")]
    private static extern sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);

    [DllImport("ntdll.dll")]
    private static extern sbyte RtlQueryProcessPlaceholderCompatibilityMode();

    [DllImport("ntdll.dll")]
    private static extern sbyte RtlSetThreadPlaceholderCompatibilityMode(sbyte mode);

    /// <summary>The mode of this process now (a negative number when Windows cannot say).</summary>
    public static sbyte Current
    {
        get
        {
            try { return RtlQueryProcessPlaceholderCompatibilityMode(); }
            catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return -1; }
        }
    }

    /// <summary>
    /// Placeholders are seen as they are by this process from now on (<see cref="Expose"/>). True when Windows took it;
    /// a refusal is written to the log and changes nothing else (the provider also notes the kept files while it is still
    /// connected: CloudFilesProvider.Dispose).
    /// </summary>
    public static bool ExposeForProcess() => Set(Expose) >= 0 && Current == Expose;

    /// <summary>
    /// What a folder of a vault's Explorer folder holds on this PC, each item looked at as it is (Wave 3). A folder whose
    /// names are not all here (never opened in Explorer — and a folder made on this PC, which Windows marks so too once it
    /// is converted with on-demand population: the same attributes, 0x00403410, checked live, with files of this PC in
    /// it) cannot be listed while its provider is not running (ERROR_CLOUD_FILE_PROVIDER_NOT_RUNNING / _TERMINATED,
    /// placeholders seen as they are: Fable N-3). It is then listed as Windows shows it to a program that is not
    /// connected (this thread alone disguised a moment: only what is on this PC, nothing asked of a provider, no error),
    /// and each item is looked at again as it is. The folder's attributes alone never say "nothing of this PC here".
    /// An error of another kind, or the second listing failing, throws: not known now.
    /// </summary>
    public static FileSystemInfo[] ListHere(DirectoryInfo folder, EnumerationOptions? options = null) => ListHere(folder, out _, options);

    /// <summary>As <see cref="ListHere(DirectoryInfo, EnumerationOptions)"/>; <paramref name="disguised"/> says whether the folder could only be listed so.</summary>
    public static FileSystemInfo[] ListHere(DirectoryInfo folder, out bool disguised, EnumerationOptions? options = null)
    {
        disguised = false;
        options ??= new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false };
        try { return folder.EnumerateFileSystemInfos("*", options).ToArray(); }
        catch (IOException error) when (FileHandles.IsCloudFileError(error))
        {
            FileSystemInfo[] entries;
            var before = SetThread(Disguise);
            try { entries = folder.EnumerateFileSystemInfos("*", options).ToArray(); }
            finally { if (before >= 0) SetThread(before); }
            if (before < 0) throw;
            foreach (var entry in entries) entry.Refresh();
            disguised = true;
            return entries;
        }
    }

    /// <summary>Sets the mode of this thread alone; the mode before (negative: refused).</summary>
    private static sbyte SetThread(sbyte mode)
    {
        try { return RtlSetThreadPlaceholderCompatibilityMode(mode); }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return -1; }
    }

    /// <summary>Sets the mode of this process; the mode before (negative: refused, said in the log). For the tests: <see cref="Disguise"/> stands for Windows' default.</summary>
    public static sbyte Set(sbyte mode)
    {
        try
        {
            var before = RtlSetProcessPlaceholderCompatibilityMode(mode);
            if (before < 0) Console.Error.WriteLine($"Windows did not change how this process sees cloud placeholders (mode {mode}): {before}.");
            return before;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
        {
            Console.Error.WriteLine($"Windows cannot change how this process sees cloud placeholders: {error.Message}");
            return -1;
        }
    }
}
