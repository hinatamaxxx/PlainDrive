using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CryptDrive.Windows;

/// <summary>The app icon and how CryptDrive shows up in Explorer.</summary>
public static class AppIcon
{
    private static readonly string ResourcePrefix = typeof(AppBrand).Namespace + ".Assets.";
    private const string IconFileName = AppBrand.Name + ".ico";
    private const string DevIconFileName = AppBrand.Name + "-dev.ico";
    private const string SyncIconFileName = AppBrand.Name + "-sync.ico";
    private const string DevSyncIconFileName = AppBrand.Name + "-sync-dev.ico";
    private const string ExplorerIconFileName = AppBrand.Name + "-explorer.ico";
    private const string DevExplorerIconFileName = AppBrand.Name + "-explorer-dev.ico";
    private static readonly object IconFileGate = new();

    /// <summary>For the tests: where extracted .ico files are written instead of %LOCALAPPDATA%\PlainDrive.</summary>
    internal static string? IconFolderForTesting { get; set; }

    public static Icon Load() => Load(Upload.VaultCatalog.IsDevMode ? DevIconFileName : IconFileName, new Size(32, 32));

    /// <summary>The notification area uses the small icon size for the current DPI; a scaled 32px image looks blurry there.</summary>
    public static Icon LoadSmall() => Load(Upload.VaultCatalog.IsDevMode ? DevIconFileName : IconFileName, System.Windows.Forms.SystemInformation.SmallIconSize);

    /// <summary>Notification-area icon shown while files are uploading or downloading.</summary>
    public static Icon LoadSmallSyncing() => Load(Upload.VaultCatalog.IsDevMode ? DevSyncIconFileName : SyncIconFileName, System.Windows.Forms.SystemInformation.SmallIconSize);

    /// <summary>An embedded icon (its file name among the Assets).</summary>
    private static Icon Load(string file, Size size)
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream(ResourcePrefix + file)
            ?? throw new InvalidOperationException("Application icon is missing.");
        using var icon = new Icon(stream, size);
        return (Icon)icon.Clone();
    }

    public static string IconFile =>
        MsixPackage.IsStorePackage && Environment.ProcessPath is { } exe
            ? exe
            : Upload.VaultCatalog.IsDevMode
                ? ExtractIconFile(ResourcePrefix + DevIconFileName, DevIconFileName)
                : ExtractIconFile(ResourcePrefix + IconFileName, IconFileName);

    public static string ExplorerIconFile => Upload.VaultCatalog.IsDevMode
        ? ExtractIconFile(ResourcePrefix + DevExplorerIconFileName, DevExplorerIconFileName)
        : ExtractIconFile(ResourcePrefix + ExplorerIconFileName, ExplorerIconFileName);

    internal static byte[] ReadIconBytes()
    {
        var resourceName = ResourcePrefix + (Upload.VaultCatalog.IsDevMode ? DevIconFileName : IconFileName);
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream(resourceName)
            ?? typeof(AppIcon).Assembly.GetManifestResourceStream(ResourcePrefix + IconFileName)
            ?? throw new InvalidOperationException($"Embedded icon resource '{resourceName}' is missing.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    internal static string SandboxIconCacheFolder => Path.Combine(Path.GetTempPath(), AppBrand.Name + "-icons");

    private static string ExtractIconFile(string resourceName, string fileName)
    {
        var folder = IconFolderForTesting
            ?? (TrayApplication.IsSandboxMode
                ? SandboxIconCacheFolder
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName));
        var path = Path.Combine(folder, fileName);
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded icon resource '{resourceName}' is missing.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();
        var updated = false;
        lock (IconFileGate)
        {
            if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
            {
                Directory.CreateDirectory(folder);
                var temp = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(fileName)}.{Guid.NewGuid():N}.ico.tmp");
                try
                {
                    File.WriteAllBytes(temp, bytes);
                    File.Move(temp, path, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                updated = true;
            }
        }
        // Same path, new picture (after an update): let Explorer drop its cached icon.
        if (updated && IconFolderForTesting is null) SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        return path;
    }

    /// <summary>
    /// Opens a vault folder (or a folder inside it) in Windows Explorer under the vault's own entry in the navigation
    /// pane (Windows' "☁ vault" item of the cloud folder), so the pane selects that entry and the address bar reads
    /// "vault > sub" (not "PC > C: > Users > …"). explorer.exe with the folder's path parses the path on its own and
    /// lands under "PC"; so the folder is opened by its shell item instead (ShellExecuteEx with an ID list): the sync
    /// root's shell namespace item ("shell:::{NamespaceCLSID}", the CLSID Windows wrote under SyncRootManager for the
    /// folder's sync root), with the relative path parsed by that item's own folder. Checked on Windows 11 (26300): that
    /// opens "デスクトップ > vault > sub" for the root and its subfolders alike. Falls back to the folder's own parsed
    /// shell item, and last to explorer.exe with the path, when the namespace item cannot be found or opened.
    /// </summary>
    /// <param name="syncRoot">The vault's Explorer folder (or any folder inside it: the sync root is found above it).</param>
    /// <param name="relativePath">A folder inside it ('/' or '\' separated), "" for the folder itself.</param>
    public static void OpenInExplorer(string syncRoot, string relativePath = "")
    {
        var folder = Path.GetFullPath(Path.Combine(syncRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (ShellLocation(folder) is { } location && OpenShellItem($"shell:::{location.Clsid}", location.Relative)) return;
        if (OpenShellItem(folder, "")) return;
        Process.Start(SystemPrograms.Explorer(folder));
    }

    /// <summary>
    /// The registered sync root a folder is in, as its shell namespace CLSID ("{…}", SyncRootManager's NamespaceCLSID)
    /// and the folder's path inside it ('\' separated, "" for the root); null when it is in none.
    /// </summary>
    internal static (string Clsid, string Relative)? ShellLocation(string folder, Func<string, string?>? namespaceClsid = null)
    {
        namespaceClsid ??= NamespaceClsid;
        for (var root = Path.TrimEndingDirectorySeparator(folder); !string.IsNullOrEmpty(root); root = Path.GetDirectoryName(root))
        {
            if (namespaceClsid(root) is { } clsid) return (clsid, RelativeInside(root, folder));
            if (string.Equals(Path.GetPathRoot(root), root, StringComparison.OrdinalIgnoreCase)) break;
        }
        return null;
    }

    /// <summary>The path of <paramref name="folder"/> inside <paramref name="root"/> ('\' separated, "" for the root itself).</summary>
    internal static string RelativeInside(string root, string folder)
    {
        var relative = Path.GetRelativePath(root, folder);
        return relative == "." ? "" : relative.Replace('/', '\\').Trim('\\');
    }

    /// <summary>The NamespaceCLSID Windows registered for the sync root of <paramref name="root"/> (null when it is not one).</summary>
    private static string? NamespaceClsid(string root)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\{ShellSyncRootRegistration.SyncRootId(root)}");
            return key?.GetValue("NamespaceCLSID") is string { Length: > 0 } clsid ? clsid : null;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Opens a shell item in Explorer by its ID list: <paramref name="parsing"/> (a parsing name: "shell:::{clsid}" or a
    /// path) and, inside it, <paramref name="relative"/> parsed by that folder itself, so the item stays under it.
    /// </summary>
    private static bool OpenShellItem(string parsing, string relative)
    {
        IntPtr root = IntPtr.Zero, child = IntPtr.Zero, full = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(parsing, IntPtr.Zero, out root, 0, out _) != 0 || root == IntPtr.Zero) return false;
            var item = root;
            if (relative.Length > 0)
            {
                if (SHBindToObject(IntPtr.Zero, root, IntPtr.Zero, typeof(IShellFolder).GUID, out var bound) != 0 || bound is null) return false;
                try
                {
                    if (bound is not IShellFolder folder || folder.ParseDisplayName(IntPtr.Zero, IntPtr.Zero, relative, IntPtr.Zero, out child, IntPtr.Zero) != 0 || child == IntPtr.Zero) return false;
                }
                finally { if (Marshal.IsComObject(bound)) Marshal.ReleaseComObject(bound); }
                item = full = ILCombine(root, child);
                if (full == IntPtr.Zero) return false;
            }
            var info = new ShellExecuteInfo { Size = Marshal.SizeOf<ShellExecuteInfo>(), Mask = SeeMaskIdList, Verb = "open", IdList = item, Show = 1 };
            return ShellExecuteEx(ref info);
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            Console.Error.WriteLine($"Could not open {AppLog.Redacted(parsing)} {AppLog.Redacted(relative)} by its shell item: {AppLog.Describe(error)}");
            return false;
        }
        finally
        {
            if (full != IntPtr.Zero) Marshal.FreeCoTaskMem(full);
            if (child != IntPtr.Zero) Marshal.FreeCoTaskMem(child);
            if (root != IntPtr.Zero) Marshal.FreeCoTaskMem(root);
        }
    }

    private const uint SeeMaskIdList = 0x00000004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int Size;
        public uint Mask;
        public IntPtr Window;
        public string? Verb;
        public string? File;
        public string? Parameters;
        public string? Directory;
        public int Show;
        public IntPtr Instance;
        public IntPtr IdList;
        public string? Class;
        public IntPtr ClassKey;
        public uint HotKey;
        public IntPtr Icon;
        public IntPtr Process;
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig]
        int ParseDisplayName(IntPtr window, IntPtr bindContext, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr eaten, out IntPtr idList, IntPtr attributes);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr idList, uint attributesIn, out uint attributesOut);

    [DllImport("shell32.dll")]
    private static extern int SHBindToObject(IntPtr folder, IntPtr idList, IntPtr bindContext, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? bound);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILCombine(IntPtr first, IntPtr second);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
