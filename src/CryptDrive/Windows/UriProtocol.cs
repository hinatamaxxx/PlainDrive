using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CryptDrive.Windows;

/// <summary>
/// "cryptdrive:" links: the Google sign-in's page in the browser (<see cref="Google.GoogleAuthPage"/>) opens
/// cryptdrive://auth-complete, which the browser asks about ("CryptDrive を開きますか？") and Windows hands to CryptDrive.exe.
/// The CryptDrive started so passes it to the one running (<see cref="TrayApplication.Ask"/>), whose window comes to the
/// front. A link never names a file or a vault, nor carries anything CryptDrive acts on: whatever follows the scheme,
/// it only brings the window forward (a web page that opens such a link can do nothing else).
/// <para>
/// The Microsoft Store's package declares the scheme in its manifest (StorePackage\AppxManifest.xml, windows.protocol).
/// Any other CryptDrive (the installer's, or one built by its user) registers it for this Windows user only, under
/// HKCU\Software\Classes\cryptdrive (no administrator), pointing at the CryptDrive.exe that runs (<see cref="Register"/>),
/// and its uninstaller takes it away again (<see cref="Unregister"/>). Another program's "cryptdrive" is left alone.
/// </para>
/// </summary>
public static class UriProtocol
{
    public const string Scheme = AppBrand.UriScheme;

    /// <summary>The request a "cryptdrive:" link asks of the running CryptDrive (its window to the front).</summary>
    public const string ActivateRequest = "activate";

    private const string KeyPath = @"Software\Classes\" + Scheme;

    /// <summary>Whether a command-line argument is a "cryptdrive:" link (as Windows passes it: the whole link, quoted).</summary>
    public static bool IsLink(string? argument) => argument is { Length: > 0 } && argument.Trim().Trim('"').StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What a link asks of the running CryptDrive: its window to the front, after a Google sign-in ("auth-complete") or
    /// for any other link alike. Nothing of the link is passed on but that one known word.
    /// </summary>
    public static string[] RequestFor(string link)
    {
        var rest = link.Trim().Trim('"')[(Scheme.Length + 1)..].TrimStart('/');
        var what = rest.Split('/', '?', '#')[0];
        return [ActivateRequest, what.Equals("auth-complete", StringComparison.OrdinalIgnoreCase) ? "auth-complete" : ""];
    }

    /// <summary>
    /// The command Windows runs for a link: this CryptDrive.exe, with the link as its one argument.
    /// </summary>
    internal static string CommandFor(string executable) => $"\"{executable}\" \"%1\"";

    /// <summary>
    /// Registers "cryptdrive:" for this Windows user (HKCU\Software\Classes\cryptdrive) to <paramref name="executable"/>
    /// (this CryptDrive.exe when null): written only when it is not there yet or is CryptDrive's own pointing elsewhere
    /// (another program's is left as it is), and only when something differs. Not in the Store's package (its manifest
    /// declares it). Never throws: a link that does not come back to CryptDrive is no reason to stop it.
    /// </summary>
    public static void Register(string? executable = null, RegistryKey? root = null)
    {
        try
        {
            if (root is null && (MsixPackage.IsStorePackage || TrayApplication.IsSandboxMode)) return;
            executable ??= Environment.ProcessPath;
            if (executable is null || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executable)) return;
            var classes = root ?? Registry.CurrentUser;
            var command = CommandFor(executable);
            using (var existing = classes.OpenSubKey(KeyPath + @"\shell\open\command"))
            {
                var now = existing?.GetValue(null) as string;
                if (now == command)
                {
                    using var protocol = classes.OpenSubKey(KeyPath);
                    if (protocol?.GetValue("URL Protocol") is not null) return;
                }
                // (another program's "cryptdrive" is not taken over)
                if (now is { Length: > 0 } && !IsCryptDriveCommand(now)) return;
            }
            using var key = classes.CreateSubKey(KeyPath);
            key.SetValue(null, "URL:" + AppBrand.Name);
            key.SetValue("URL Protocol", "");
            using (var icon = key.CreateSubKey("DefaultIcon")) icon.SetValue(null, $"\"{executable}\",0");
            using (var open = key.CreateSubKey(@"shell\open\command")) open.SetValue(null, command);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ObjectDisposedException)
        {
            Console.Error.WriteLine($"Could not register the {Scheme}: links: {error.Message}");
        }
    }

    /// <summary>Takes "cryptdrive:" away again (the uninstaller): only CryptDrive's own registration.</summary>
    public static void Unregister(RegistryKey? root = null)
    {
        try
        {
            var classes = root ?? Registry.CurrentUser;
            using (var existing = classes.OpenSubKey(KeyPath + @"\shell\open\command"))
                if (existing?.GetValue(null) is not string now || !IsCryptDriveCommand(now)) return;
            classes.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ObjectDisposedException)
        {
            Console.Error.WriteLine($"Could not take away the {Scheme}: links: {error.Message}");
        }
    }

    /// <summary>Whether a registered command starts a CryptDrive.exe.</summary>
    private static bool IsCryptDriveCommand(string command) => command.Contains($@"\{AppBrand.ExeName}""", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lets the running CryptDrive bring its window to the front: this CryptDrive, started by the browser for a link
    /// (it may come forward, as the browser was), passes that right on to the others of this Windows session (Windows
    /// keeps a program in the back from taking the front by itself).
    /// </summary>
    public static void LetRunningComeForward()
    {
        try
        {
            var self = Environment.ProcessId;
            var session = Process.GetCurrentProcess().SessionId;
            foreach (var running in Process.GetProcessesByName(AppBrand.ProcessName))
            {
                using (running)
                    if (running.Id != self && running.SessionId == session) AllowSetForegroundWindow((uint)running.Id);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or EntryPointNotFoundException) { }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
