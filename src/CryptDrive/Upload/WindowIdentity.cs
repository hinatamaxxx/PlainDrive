using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using CryptDrive.Windows;

namespace CryptDrive.Upload;

/// <summary>
/// Which taskbar button a window belongs to. CryptDrive's settings and CryptDrive's explorer run in one process, so
/// Windows would stack them on one taskbar button; each gets an AppUserModelID of its own (the window's
/// PKEY_AppUserModel_ID), so they sit side by side, each with its own icon, one click apart. For unpackaged builds,
/// the Relaunch properties (command, icon resource, display name) are also written so pinning the explorer window
/// keeps its folder icon and launches straight into CryptDrive Explorer; for Store MSIX builds, the effective ID maps
/// to the manifest's <c>!CryptDrive</c> and <c>!Explorer</c> application entries.
/// </summary>
internal static class WindowIdentity
{
    /// <summary>The settings window's taskbar button.</summary>
    public const string Settings = AppBrand.SettingsAumid;

    /// <summary>PlainDrive's explorer (and its transfer window): a taskbar button of their own.</summary>
    public const string Explorer = AppBrand.ExplorerAumid;

    /// <summary>The dev experimental settings window's taskbar button (isolated from production Store icon).</summary>
    internal const string DevSettings = AppBrand.DevSettingsAumid;

    /// <summary>The dev experimental explorer window's taskbar button (isolated from production Store icon).</summary>
    internal const string DevExplorer = AppBrand.DevExplorerAumid;

    /// <summary>
    /// The AppUserModelID written to Windows: in the Store MSIX package, Windows resolves taskbar icons and pins through
    /// <c>PackageFamilyName!AppId</c> from <c>AppxManifest.xml</c>; unpackaged dev experimental builds use dedicated
    /// <c>.Dev.</c> IDs so Windows 11 Taskbar never reuses a cached/pinned blue production taskbar button.
    /// </summary>
    internal static string EffectiveId(string appUserModelId)
    {
        if (!MsixPackage.IsStorePackage)
        {
#if !STORE_BUILD
            if (VaultCatalog.IsDevMode)
            {
                return appUserModelId switch
                {
                    Settings => DevSettings,
                    Explorer => DevExplorer,
                    _ => appUserModelId
                };
            }
#endif
            return appUserModelId;
        }
        var family = MsixPackage.CurrentFamilyName() ?? MsixPackage.StoreFamilyName;
        return appUserModelId switch
        {
            Settings => $"{family}!{AppBrand.Name}",
            Explorer => $"{family}!Explorer",
            _ => appUserModelId
        };
    }

    /// <summary>
    /// Gives <paramref name="window"/> its own taskbar button (<paramref name="appUserModelId"/>) once it has a handle,
    /// and clears the window's property store on <c>WM_DESTROY</c> as required by <c>SHGetPropertyStoreForWindow</c>.
    /// </summary>
    public static void Use(Window window, string appUserModelId)
    {
        var hooked = false;
        void Apply()
        {
            var handle = new WindowInteropHelper(window).Handle;
            Set(handle, appUserModelId);
            if (!hooked && handle != IntPtr.Zero && HwndSource.FromHwnd(handle) is { } source)
            {
                hooked = true;
                source.AddHook((IntPtr hwnd, int msg, IntPtr _, IntPtr _, ref bool _) =>
                {
                    if (msg == WM_DESTROY) Clear(hwnd);
                    return IntPtr.Zero;
                });
            }
        }
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Apply();
        else window.SourceInitialized += (_, _) => Apply();
    }

    /// <summary>Sets the window's AppUserModelID (and Relaunch metadata when unpackaged); false when Windows did not take it.</summary>
    internal static bool Set(IntPtr handle, string appUserModelId)
    {
        if (handle == IntPtr.Zero) return false;

        // Resolve Relaunch metadata up front (before opening the COM property store) so icon extraction errors
        // fall back to the executable icon and never prevent PKEY_AppUserModel_ID from being applied.
        var isDevMode = false;
        var isDevExperimental = false;
#if !STORE_BUILD
        isDevMode = VaultCatalog.IsDevMode;
        isDevExperimental = VaultCatalog.ExperimentalFeatures;
#endif
        (string Command, string IconResource, string DisplayName)? relaunch = null;
        if (!MsixPackage.IsStorePackage && Environment.ProcessPath is { Length: > 0 } exe)
        {
            var devFlag = isDevExperimental ? " --dev-experimental" : "";
            if (appUserModelId == Explorer)
            {
                string iconFile;
                try { iconFile = AppIcon.ExplorerIconFile; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { iconFile = exe; }
                var displayName = isDevMode
                    ? $"{Loc.T("PlainDrive エクスプローラー")} (Dev)"
                    : Loc.T("PlainDrive エクスプローラー");
                relaunch = ($"\"{exe}\" explore{devFlag}", $"{iconFile},0", displayName);
            }
            else if (appUserModelId == Settings)
            {
                string settingsIconFile;
                try { settingsIconFile = AppIcon.IconFile; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { settingsIconFile = exe; }
                var displayName = isDevMode ? $"{AppBrand.Name} (Dev)" : AppBrand.Name;
                relaunch = ($"\"{exe}\" settings{devFlag}", $"{settingsIconFile},0", displayName);
            }
        }

        IPropertyStore? store = null;
        var allocated = new List<IntPtr>(4);
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(handle, ref iid, out store) != 0 || store is null) return false;

            bool SetString(PropertyKey key, string text)
            {
                var pointer = Marshal.StringToCoTaskMemUni(text);
                allocated.Add(pointer);
                var value = new PropVariant { vt = VT_LPWSTR, pointer = pointer };
                return store.SetValue(ref key, ref value) == 0;
            }

            // Per Microsoft's System.AppUserModel.ID specification, write Relaunch properties (pids 2-4)
            // before PKEY_AppUserModel_ID (pid 5). Failures on optional Relaunch properties are logged
            // and never block applying PKEY_AppUserModel_ID and committing the store.
            if (relaunch is { } r)
            {
                if (!SetString(RelaunchCommandKey, r.Command)
                    || !SetString(RelaunchIconResourceKey, r.IconResource)
                    || !SetString(RelaunchDisplayNameResourceKey, r.DisplayName))
                    Console.Error.WriteLine("AppUserModelID: optional Relaunch property could not be set; continuing with AppUserModelId.");
            }
            if (!SetString(AppUserModelIdKey, EffectiveId(appUserModelId))) return false;
            return store.Commit() == 0;
        }
        catch (Exception error) when (error is COMException or EntryPointNotFoundException or DllNotFoundException or InvalidCastException)
        {
            Console.Error.WriteLine($"AppUserModelID: {error.Message}");
            return false;
        }
        finally
        {
            foreach (var pointer in allocated) Marshal.FreeCoTaskMem(pointer);
            if (store is not null) Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>
    /// Removes the AppUserModel properties from a window's property store by writing <c>VT_EMPTY</c>, as required by
    /// <c>SHGetPropertyStoreForWindow</c> before a window is destroyed.
    /// </summary>
    internal static void Clear(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        IPropertyStore? store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(handle, ref iid, out store) != 0 || store is null) return;
            var empty = new PropVariant { vt = 0 };
            var key = RelaunchCommandKey; store.SetValue(ref key, ref empty);
            key = RelaunchIconResourceKey; store.SetValue(ref key, ref empty);
            key = RelaunchDisplayNameResourceKey; store.SetValue(ref key, ref empty);
            key = AppUserModelIdKey; store.SetValue(ref key, ref empty);
            store.Commit();
        }
        catch (Exception error) when (error is COMException or EntryPointNotFoundException or DllNotFoundException or InvalidCastException)
        {
            // Best-effort cleanup during window teardown.
        }
        finally
        {
            if (store is not null) Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>Reads an AppUserModel string property (by pid) from a window's property store; null when absent. For the tests.</summary>
    internal static string? GetProperty(IntPtr handle, uint pid)
    {
        if (handle == IntPtr.Zero) return null;
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(handle, ref iid, out var store) != 0 || store is null) return null;
        try
        {
            var key = new PropertyKey { fmtid = AppUserModelFormatId, pid = pid };
            if (store.GetValue(ref key, out var value) != 0) return null;
            try { return value.vt == VT_LPWSTR ? Marshal.PtrToStringUni(value.pointer) : null; }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    private const int WM_DESTROY = 0x0002;
    private const ushort VT_LPWSTR = 31;
    private static readonly Guid AppUserModelFormatId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    /// <summary>PKEY_AppUserModel_RelaunchCommand.</summary>
    private static readonly PropertyKey RelaunchCommandKey = new() { fmtid = AppUserModelFormatId, pid = 2 };
    /// <summary>PKEY_AppUserModel_RelaunchIconResource.</summary>
    private static readonly PropertyKey RelaunchIconResourceKey = new() { fmtid = AppUserModelFormatId, pid = 3 };
    /// <summary>PKEY_AppUserModel_RelaunchDisplayNameResource.</summary>
    private static readonly PropertyKey RelaunchDisplayNameResourceKey = new() { fmtid = AppUserModelFormatId, pid = 4 };
    /// <summary>PKEY_AppUserModel_ID.</summary>
    private static readonly PropertyKey AppUserModelIdKey = new() { fmtid = AppUserModelFormatId, pid = 5 };

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr handle, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
