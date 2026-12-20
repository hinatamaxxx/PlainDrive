using Microsoft.Win32;

namespace CryptDrive.Windows;

/// <summary>
/// Starting CryptDrive at sign-in with a shortcut in the user's Startup folder ("CryptDrive.lnk"), which needs no
/// administrator rights and writes nothing to the registry. It shows in Windows Settings (Apps &gt; Startup) and in
/// Task Manager's startup apps, where it can be turned off; Windows keeps that switch in StartupApproved, which
/// CryptDrive only reads.
/// <para>
/// The Store's package starts at sign-in with its startup task instead (<see cref="PackageStartupTask"/>): a shortcut
/// would point into the package's versioned folder, which a Store update replaces. Windows keeps that task's switch too
/// (Settings &gt; Apps &gt; Startup), and turned off there, only the user can turn it on again there.
/// </para>
/// </summary>
public static class StartupRegistration
{
    private const string LinkName = AppBrand.StartupLinkName;
    private const string ApprovedFolderKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    public static string LinkPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), LinkName);

    /// <summary>True when the shortcut is there (the Store's package: the startup task is on) and not turned off in Windows' startup apps.</summary>
    public static bool IsEnabled => MsixPackage.IsStorePackage
        ? PackageStartupTask.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy
        : File.Exists(LinkPath) && !TurnedOffInWindows;

    /// <summary>Whether starting at sign-in is on, and whether Windows' startup apps turned it off: read together, once.</summary>
    public readonly record struct Status(bool IsEnabled, bool TurnedOffInWindows);

    /// <summary>
    /// Both at once (<see cref="IsEnabled"/>, <see cref="TurnedOffInWindows"/>): for the Store's package one question to its
    /// startup task (which may take seconds to answer), not two.
    /// </summary>
    public static Status Read()
    {
        if (!MsixPackage.IsStorePackage) return new Status(IsEnabled, TurnedOffInWindows);
        var state = PackageStartupTask.State;
        return new Status(state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy, state is StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy);
    }

    /// <summary>
    /// <see cref="Read"/> off the window's thread (astra 20: the Store's startup task answers within up to twelve seconds,
    /// and "全般" asked it twice while it was drawn, the window frozen meanwhile).
    /// </summary>
    public static Task<Status> ReadAsync() => Task.Run(Read);

    /// <summary>The shortcut is there, but turned off in Windows' startup apps (CryptDrive leaves that switch to Windows).</summary>
    public static bool TurnedOffInWindows
    {
        get
        {
            if (MsixPackage.IsStorePackage) return PackageStartupTask.State is StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy;
            if (!File.Exists(LinkPath)) return false;
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedFolderKey);
            // Windows writes 12 bytes; the first is even (2) when on and odd (3) when the user turned it off.
            return approved?.GetValue(LinkName) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;
        }
    }

    /// <summary>Turns starting at sign-in on (creates or renews the shortcut for this CryptDrive.exe) or off (removes it).</summary>
    public static void Set(bool enabled, string? executable = null)
    {
        if (MsixPackage.IsStorePackage)
        {
            PackageStartupTask.Set(enabled);
            return;
        }
        if (!enabled)
        {
            File.Delete(LinkPath);
            return;
        }
        var exe = executable ?? Environment.ProcessPath ?? throw new InvalidOperationException("The program's path is not known.");
        // (Windows Script Host can be turned off by a policy: said as such, never a NullReferenceException, fable #19)
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows Script Host (WScript.Shell) is not available on this PC: the shortcut could not be made.");
        dynamic shell = Activator.CreateInstance(shellType) ?? throw new InvalidOperationException("Windows Script Host (WScript.Shell) could not be started: the shortcut could not be made.");
        dynamic link = shell.CreateShortcut(LinkPath);
        link.TargetPath = exe;
        link.Arguments = "tray";
        link.WorkingDirectory = Path.GetDirectoryName(exe);
        link.IconLocation = exe + ",0";
        link.Description = AppBrand.Name;
        link.Save();
    }

    /// <summary>After an update: points an existing shortcut at the updated CryptDrive.exe (an absent one stays absent).</summary>
    public static void Renew()
    {
        if (!MsixPackage.IsStorePackage && File.Exists(LinkPath)) Set(true);
    }

    /// <summary>Removes the shortcut and any Windows StartupApproved registry trace (when CryptDrive is uninstalled).</summary>
    public static void Remove()
    {
        File.Delete(LinkPath);
        try
        {
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedFolderKey, writable: true);
            approved?.DeleteValue(LinkName, throwOnMissingValue: false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }
}
