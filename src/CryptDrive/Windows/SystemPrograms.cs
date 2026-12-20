using System.Diagnostics;

namespace CryptDrive.Windows;

/// <summary>
/// Windows' own programs CryptDrive starts (Explorer, the Control Panel): always by their full path in Windows' own
/// folders, with their arguments passed one by one (never a command line put together from a path). Started by a bare
/// name ("explorer.exe"), Windows looked for the program in the current folder first: CryptDrive started from a folder
/// another user can write to would have run whatever was put there as "explorer.exe", with the owner's rights
/// (sec-opus 4.1, N1). Program.cs also sets the current folder to CryptDrive's own at start.
/// ArchitectureInvariantTests keeps every start of these programs here.
/// </summary>
internal static class SystemPrograms
{
    /// <summary>Windows Explorer: %WINDIR%\explorer.exe.</summary>
    public static string ExplorerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>The Control Panel: %WINDIR%\System32\control.exe.</summary>
    public static string ControlPanelPath => Path.Combine(Environment.SystemDirectory, "control.exe");

    /// <summary>How Windows Explorer is started with <paramref name="arguments"/> (each one argument, quoted as needed).</summary>
    public static ProcessStartInfo Explorer(params string[] arguments) => With(ExplorerPath, arguments);

    /// <summary>How the Control Panel is started with <paramref name="arguments"/>.</summary>
    public static ProcessStartInfo ControlPanel(params string[] arguments) => With(ControlPanelPath, arguments);

    private static ProcessStartInfo With(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program)! };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }
}
