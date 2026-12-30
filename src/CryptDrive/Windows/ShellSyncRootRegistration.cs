using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace CryptDrive.Windows;

/// <summary>
/// Registers vault folders with Windows as cloud folders (sync roots) and shows them in Explorer's navigation pane.
/// Each vault shown in Explorer is one entry of its own, "(cloud icon) vault name", through the navigation-pane entry
/// Windows itself makes for a registered cloud folder (StorageProviderSyncRootManager): opening it opens the vault's root
/// at once, as CryptDrive's own Explorer and the Microsoft Store's package show it. Nothing else of the folder holding the
/// vault folders (C:\Users\me\CryptDrive, which may hold other folders too) is shown.
/// <para>
/// Versions before 1.0 showed the vaults through one "CryptDrive" entry pointing at that holding folder (and hid Windows'
/// entries): that entry is removed and Windows' entries are shown again (<see cref="SetVaultFolders"/>).
/// </para>
/// <para>
/// The Microsoft Store's package (<see cref="MsixPackage.IsStorePackage"/>, runFullTrust only) writes HKCU\Software\Classes
/// into the package's own registry (virtualized), which Explorer never sees, so it writes nothing there: Windows' entries
/// are shown as Windows makes them.
/// </para>
/// </summary>
public static class ShellSyncRootRegistration
{
    private const string SyncRootManagerKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";
    private const string NameSpaceKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace";
    private const string HideDesktopIconsKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";

    /// <summary>
    /// Registers a vault's folder as a cloud folder of its own (its own sync root id, <see cref="SyncRootId"/>), shown in
    /// Explorer's navigation pane as "<paramref name="displayName"/>" with <paramref name="icon"/> ("file,index"; CryptDrive's
    /// icon when null: a vault's own icon can be given here later). Registering again (the vault renamed) updates the
    /// entry's name and icon.
    /// </summary>
    public static void Register(string root, string displayName, string? icon = null)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        icon ??= DefaultIcon;
        // Full hydration that may be dehydrated automatically, files in sync by their last write time; the folders are
        // populated when opened.
        SyncRootManager.Register(GetId(root), root, displayName, icon, "0.2.0", SyncRootManager.PopulationFull);
        // (the Store's package: Windows' own entry is shown as it is, see above)
        if (MsixPackage.IsStorePackage) { NotifyNavigationPane(); return; }
        // Windows' own entry is the vault's, under its name (an earlier version hid it); a running Explorer only picks up
        // navigation-pane changes when told.
        ShowWindowsEntry(root, true, displayName, icon);
        NotifyNavigationPane();
    }

    /// <summary>Takes a vault's folder out of Explorer: its entry leaves the navigation pane at once.</summary>
    public static void Unregister(string root)
    {
        SyncRootManager.Unregister(GetId(Path.GetFullPath(root)));
        NotifyNavigationPane();
    }

    /// <summary>CryptDrive's icon, the entries' when a vault has none of its own.</summary>
    private static string DefaultIcon => $"{AppIcon.IconFile},0";

    /// <summary>
    /// The id Windows knows a vault's folder by: "CryptDrive!(user)!(the folder's hash)", one for each folder, so each
    /// vault is a cloud folder (and a navigation-pane entry) of its own.
    /// </summary>
    internal static string SyncRootId(string root) => GetId(Path.GetFullPath(root));

    /// <summary>Tells a running Explorer that the navigation pane changed.</summary>
    private static void NotifyNavigationPane() => SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);

    /// <summary>The single "CryptDrive" entry of versions before 1.0 (a fixed CLSID), removed when found.</summary>
    private static string LegacyTopClsid { get; } = ClsidFor(AppBrand.Name + " top entry");

    /// <summary>
    /// Shows the vault folders shown in Explorer each as an entry of its own in the navigation pane (Windows' entry for
    /// the cloud folder, under the vault's name), and removes the single "CryptDrive" entry earlier versions showed for
    /// the folder holding them.
    /// </summary>
    public static void SetVaultFolders(IReadOnlyList<string> roots)
    {
        // (the Store's package: Windows' own entries show the vaults; nothing of the package's registry would reach Explorer)
        if (MsixPackage.IsStorePackage || TrayApplication.IsSandboxMode) return;
        var changed = RemoveNavigationEntry(LegacyTopClsid);
        foreach (var root in roots) changed |= ShowWindowsEntry(Path.GetFullPath(root), true);
        if (changed) SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    private static string ClsidFor(string syncRootId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(AppBrand.Name + " navigation pane " + syncRootId))[..16];
        hash[7] = (byte)((hash[7] & 0x0F) | 0x50); // a name-based GUID (version 5 layout)
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash).ToString("B").ToUpperInvariant();
    }

    /// <summary>
    /// Shows or hides the navigation-pane entry Windows makes for a registered cloud folder (shown: the vault's own entry;
    /// an earlier version hid it, with 0). With a name and an icon, the entry gets them too (Windows writes them when the
    /// folder is first registered, and may keep the old ones when it is registered again after a rename).
    /// </summary>
    private static bool ShowWindowsEntry(string root, bool show, string? displayName = null, string? icon = null)
    {
        using var manager = Registry.LocalMachine.OpenSubKey($@"{SyncRootManagerKey}\{GetId(root)}");
        if (manager?.GetValue("NamespaceCLSID") is not string clsid) return false;
        using var entry = Registry.CurrentUser.OpenSubKey($@"Software\Classes\CLSID\{clsid}", writable: true);
        if (entry is null) return false;
        var changed = SetValue(entry, "System.IsPinnedToNamespaceTree", show ? 1 : 0, RegistryValueKind.DWord);
        if (displayName is not null) changed |= SetValue(entry, "", displayName, RegistryValueKind.String);
        if (icon is not null)
            using (var key = entry.OpenSubKey("DefaultIcon", writable: true))
                if (key is not null) changed |= SetValue(key, "", icon, key.GetValue("") is not null && key.GetValueKind("") is RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
        return changed;
    }

    private static bool RemoveNavigationEntry(string clsid)
    {
        using (var existing = Registry.CurrentUser.OpenSubKey($@"Software\Classes\CLSID\{clsid}")) if (existing is null) return false;
        Registry.CurrentUser.DeleteSubKeyTree($@"{NameSpaceKey}\{clsid}", throwOnMissingSubKey: false);
        using (var hidden = Registry.CurrentUser.OpenSubKey(HideDesktopIconsKey, writable: true)) hidden?.DeleteValue(clsid, throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\CLSID\{clsid}", throwOnMissingSubKey: false);
        return true;
    }

    private static bool SetValue(RegistryKey key, string name, object value, RegistryValueKind kind)
    {
        var current = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (current is not null && key.GetValueKind(name) == kind && Equals(current, value)) return false;
        key.SetValue(name, value, kind);
        return true;
    }

    /// <summary>Deletes the registration of a sync root whose folder is gone (Windows cannot unregister it).</summary>
    private static bool RemoveEmptyRegistration(string id)
    {
        try
        {
            using (var registration = Registry.LocalMachine.OpenSubKey($@"{SyncRootManagerKey}\{id}"))
                if (registration is null || registration.GetSubKeyNames().Contains("UserSyncRoots", StringComparer.OrdinalIgnoreCase)) return false;
            Registry.LocalMachine.DeleteSubKeyTree($@"{SyncRootManagerKey}\{id}", throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return false; }
    }

    /// <summary>Whether Windows has the folder registered as one of CryptDrive's sync roots (for the self-check).</summary>
    public static bool IsRegistered(string root)
    {
        try
        {
            using var registration = Registry.LocalMachine.OpenSubKey($@"{SyncRootManagerKey}\{GetId(Path.GetFullPath(root))}");
            return registration is not null;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return true; }
    }

    /// <summary>
    /// Removes this user's CryptDrive sync roots that are not in <paramref name="keepRoots"/>: left
    /// over from earlier setups (old folders or drive letters) or vaults removed from the list.
    /// </summary>
    public static void RemoveStaleRegistrations(IEnumerable<string> keepRoots)
    {
        var keep = keepRoots.Select(root => GetId(Path.GetFullPath(root))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prefix = $"{AppBrand.SyncRootPrefix}{WindowsIdentity.GetCurrent().User?.Value}!";
        using var manager = Registry.LocalMachine.OpenSubKey(SyncRootManagerKey);
        foreach (var id in manager?.GetSubKeyNames() ?? [])
        {
            if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || keep.Contains(id)) continue;
            // Early versions (before 0.7) gave each vault its own navigation-pane entry (CLSID from the sync root's id): it goes
            // with the registration, so nothing of it stays in HKCU (a quick check when there is none).
            try { if (!MsixPackage.IsStorePackage && RemoveNavigationEntry(ClsidFor(id))) SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
            try
            {
                SyncRootManager.Unregister(id);
                NotifyNavigationPane();
                Console.WriteLine($"Removed old Explorer registration {AppLog.Redacted(id)}.");
            }
            catch (Exception error)
            {
                // A registration left without its folder (no UserSyncRoots) cannot be unregistered by Windows; its
                // empty key belongs to this user and is deleted instead.
                if (RemoveEmptyRegistration(id))
                {
                    NotifyNavigationPane();
                    Console.WriteLine($"Removed old empty Explorer registration {AppLog.Redacted(id)}.");
                }
                else Console.Error.WriteLine($"Could not remove old Explorer registration {AppLog.Redacted(id)}: {AppLog.Describe(error)}");
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    private static string GetId(string root)
    {
        var userId = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("No Windows user SID.");
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var rootHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        return $"{AppBrand.SyncRootPrefix}{userId}!{rootHash}";
    }
}
