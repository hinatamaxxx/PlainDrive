using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CryptDrive.Explorer;

/// <summary>
/// Windows' own icon and type name for a file extension or folder, so CryptDrive's explorer looks like Explorer. Looked
/// up by extension only (SHGFI_USEFILEATTRIBUTES), which never touches a file, and kept: one look-up per extension.
/// </summary>
public static class ShellIcons
{
    private const int MaxCache = 512;
    private static readonly ConcurrentDictionary<string, (ImageSource? Icon, string TypeName)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Icon(string name, bool isDirectory) => Lookup(name, isDirectory).Icon;

    public static string TypeName(string name, bool isDirectory) =>
        TypeNameForTesting?.Invoke(name, isDirectory) ?? Lookup(name, isDirectory).TypeName;

    /// <summary>
    /// For the Store's screenshots: the type names a Windows of the listing's language shows (Windows gives this PC's
    /// language's); null in the app, and for a name the tests leave to Windows.
    /// </summary>
    /// <remarks>(the drawing thread's own: the other tests, running beside it, still ask Windows)</remarks>
    [ThreadStatic] internal static Func<string, bool, string?>? TypeNameForTesting;

    private static (ImageSource? Icon, string TypeName) Lookup(string name, bool isDirectory)
    {
        var key = isDirectory ? "\\folder" : Path.GetExtension(name) is { Length: > 0 } extension ? extension : "\\file";
        if (Cache.TryGetValue(key, out var cached)) return cached;
        if (Cache.Count >= MaxCache) Cache.Clear();
        return Cache.GetOrAdd(key, _ =>
        {
            var info = new SHFILEINFO();
            var path = isDirectory ? "folder" : "file" + Path.GetExtension(name);
            const uint flags = SHGFI_ICON | SHGFI_SMALLICON | SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES;
            if (SHGetFileInfo(path, isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags) == IntPtr.Zero)
                return (null, isDirectory ? Loc.T("ファイル フォルダー") : Loc.T("ファイル"));
            try
            {
                var image = info.hIcon == IntPtr.Zero ? null
                    : Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image?.Freeze();
                return (image, string.IsNullOrEmpty(info.szTypeName) ? Loc.T("ファイル") : info.szTypeName);
            }
            finally { if (info.hIcon != IntPtr.Zero) DestroyIcon(info.hIcon); }
        });
    }

    private const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1, SHGFI_TYPENAME = 0x400, SHGFI_USEFILEATTRIBUTES = 0x10;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}
