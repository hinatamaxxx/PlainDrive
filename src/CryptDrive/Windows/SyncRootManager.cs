using System.Runtime.InteropServices;

namespace CryptDrive.Windows;

/// <summary>
/// Windows' StorageProviderSyncRootManager (registering a folder as a cloud folder in Explorer), called through its
/// WinRT interfaces directly. The C# projection of the Windows SDK (Microsoft.Windows.SDK.NET.dll, 24 MB) would be
/// needed otherwise, for these few calls. Interface IDs and method order are those of the Windows SDK's
/// windows.storage.provider.h (contract Windows.Storage.Provider.CloudFilesContract).
/// </summary>
internal static class SyncRootManager
{
    private const string InfoClass = "Windows.Storage.Provider.StorageProviderSyncRootInfo";
    private const string ManagerClass = "Windows.Storage.Provider.StorageProviderSyncRootManager";
    private static readonly Guid InfoInterface = new("7c1305c4-99f9-41ac-8904-ab055d654926");      // IStorageProviderSyncRootInfo
    private static readonly Guid ManagerStatics = new("3e99fbbf-8fe3-4b40-abc7-f6fc3d74c98e");     // IStorageProviderSyncRootManagerStatics
    private static readonly Guid StorageFolderInterface = new("72d1cb78-b3ef-4f75-a80b-6fd9dae2944b"); // IStorageFolder
    private static readonly Guid StorageItemHandler = new("404e2109-77d2-4699-a5a0-4fdf10db9837");   // BHID_StorageItem
    private static readonly Guid ShellItemInterface = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");   // IShellItem

    // IStorageProviderSyncRootInfo methods after IInspectable's six.
    private const int PutId = 7, PutPath = 11, PutDisplayNameResource = 13, PutIconResource = 15, PutHydrationPolicy = 17,
        PutHydrationPolicyModifier = 19, PutPopulationPolicy = 21, PutInSyncPolicy = 23, PutVersion = 29;
    // IStorageProviderSyncRootManagerStatics.
    private const int RegisterMethod = 6, UnregisterMethod = 7;

    public const int HydrationFull = 2;                 // StorageProviderHydrationPolicy.Full
    public const int HydrationAutoDehydrationAllowed = 4; // StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed
    public const int PopulationFull = 1;
    public const int InSyncFileLastWriteTime = 0x100;

    public static void Register(string id, string folder, string displayName, string icon, string version, int population)
    {
        using var com = new WinRt.ComScope();
        var info = Activate(InfoClass, InfoInterface);
        // (the folder is looked up inside the try: when that fails, the info made above is released too, sec-neon §7.6)
        var storageFolder = IntPtr.Zero;
        try
        {
            storageFolder = StorageFolderFor(folder);
            SetString(info, PutId, id);
            Check(Method<PutPointer>(info, PutPath)(info, storageFolder), "Path");
            SetString(info, PutDisplayNameResource, displayName);
            SetString(info, PutIconResource, icon);
            SetString(info, PutVersion, version);
            Check(Method<PutInt>(info, PutHydrationPolicy)(info, HydrationFull), "HydrationPolicy");
            Check(Method<PutInt>(info, PutHydrationPolicyModifier)(info, HydrationAutoDehydrationAllowed), "HydrationPolicyModifier");
            Check(Method<PutInt>(info, PutPopulationPolicy)(info, population), "PopulationPolicy");
            Check(Method<PutInt>(info, PutInSyncPolicy)(info, InSyncFileLastWriteTime), "InSyncPolicy");
            var manager = Factory(ManagerClass, ManagerStatics);
            try
            {
                var register = Method<PutPointer>(manager, RegisterMethod);
                var hr = register(manager, info);
                for (var attempt = 0; hr < 0 && attempt < 3; attempt++)
                {
                    Thread.Sleep(50 * (attempt + 1));
                    hr = register(manager, info);
                }
                Check(hr, "Register");
            }
            finally { Marshal.Release(manager); }
        }
        finally
        {
            if (storageFolder != IntPtr.Zero) Marshal.Release(storageFolder);
            Marshal.Release(info);
        }
    }

    public static void Unregister(string id)
    {
        using var com = new WinRt.ComScope();
        var manager = Factory(ManagerClass, ManagerStatics);
        var text = HString(id);
        try { Check(Method<PutPointer>(manager, UnregisterMethod)(manager, text), "Unregister"); }
        finally
        {
            WindowsDeleteString(text);
            Marshal.Release(manager);
        }
    }

    /// <summary>The folder as a WinRT IStorageFolder, from the shell (what StorageFolder.GetFolderFromPathAsync gives).</summary>
    private static IntPtr StorageFolderFor(string folder)
    {
        var shellItemInterface = ShellItemInterface;
        Check(SHCreateItemFromParsingName(folder, IntPtr.Zero, ref shellItemInterface, out var shellItem), "SHCreateItemFromParsingName");
        try
        {
            // IShellItem::BindToHandler is the first method after IUnknown's three.
            var handler = StorageItemHandler;
            var folderInterface = StorageFolderInterface;
            Check(Method<BindToHandler>(shellItem, 3)(shellItem, IntPtr.Zero, ref handler, ref folderInterface, out var storageFolder), "BindToHandler");
            return storageFolder;
        }
        finally { Marshal.Release(shellItem); }
    }

    private static IntPtr Activate(string className, Guid interfaceId)
    {
        var name = HString(className);
        try
        {
            Check(RoActivateInstance(name, out var instance), "RoActivateInstance");
            try
            {
                Check(Marshal.QueryInterface(instance, in interfaceId, out var result), "QueryInterface");
                return result;
            }
            finally { Marshal.Release(instance); }
        }
        finally { WindowsDeleteString(name); }
    }

    private static IntPtr Factory(string className, Guid interfaceId)
    {
        var name = HString(className);
        try
        {
            Check(RoGetActivationFactory(name, ref interfaceId, out var factory), "RoGetActivationFactory");
            return factory;
        }
        finally { WindowsDeleteString(name); }
    }

    private static void SetString(IntPtr instance, int method, string value)
    {
        var text = HString(value);
        try { Check(Method<PutPointer>(instance, method)(instance, text), "property"); }
        finally { WindowsDeleteString(text); }
    }

    private static IntPtr HString(string value)
    {
        Check(WindowsCreateString(value, value.Length, out var text), "WindowsCreateString");
        return text;
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private static void Check(int result, string step)
    {
        if (result < 0) throw new COMException($"Could not register the cloud folder ({step}).", result);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutPointer(IntPtr self, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutInt(IntPtr self, int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int BindToHandler(IntPtr self, IntPtr bindContext, ref Guid handler, ref Guid interfaceId, out IntPtr result);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string text, int length, out IntPtr hstring);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")] private static extern int RoActivateInstance(IntPtr className, out IntPtr instance);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr className, ref Guid interfaceId, out IntPtr factory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid interfaceId, out IntPtr item);
}
