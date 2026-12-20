using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;

namespace CryptDrive.Windows;

/// <summary>
/// What CryptDrive writes to its console (progress and errors), kept in %LOCALAPPDATA%\CryptDrive\logs with the
/// time: a file a day, the last two weeks kept. A window app has no console, so without this nothing would be kept.
/// <para>
/// The log is not encrypted by CryptDrive, and it outlives a lock, a vault taken off the list and an uninstall. So
/// nothing a vault holds goes into it: not a file's or folder's name, not a path below a vault's folder, and no
/// error text that may quote one. A line about an item names it by <see cref="Redacted"/> (a mark that tells items
/// apart within one run and says nothing of their names), and says of an error what kind it was
/// (<see cref="Describe"/>), not its message. ArchitectureInvariantTests keeps the code that handles vault contents
/// to that.
/// </para>
/// </summary>
public static class AppLog
{
    /// <summary>Made anew at every start and never written anywhere: what turns a name into its mark.</summary>
    private static readonly byte[] RedactionKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// What a log line says of a file or folder of a vault instead of its name or path: "[item 1a2b3c4d]", the same
    /// for the same path within one run of CryptDrive (so the lines about one item can be told to belong together), and
    /// nothing that leads back to the name (a keyed hash; the key is gone when CryptDrive exits).
    /// </summary>
    public static string Redacted(string? path) => string.IsNullOrEmpty(path)
        ? "[top]"
        : "[item " + Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(RedactionKey, Encoding.UTF8.GetBytes(path)), 0, 4).ToLowerInvariant() + "]";

    /// <summary>
    /// What a log line says of an error met while handling a vault's contents: its kind and code, never its message
    /// (Windows' and the vault's own messages quote the path they are about).
    /// </summary>
    public static string Describe(Exception error)
    {
        var first = error is AggregateException { InnerException: { } inner } ? inner : error;
        return first switch
        {
            CryptDrive.Google.DriveApiException api => $"{first.GetType().Name} ({(int)api.StatusCode} {api.Reason})",
            OperationCanceledException => first.GetType().Name,
            _ => $"{first.GetType().Name} (0x{first.HResult:X8})"
        };
    }

    public static string Folder => Upload.AppSettings.SandboxFolder is { Length: > 0 } sandbox
        ? Path.Combine(sandbox, "logs")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName, "logs");

    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(14);

    /// <summary>Sends the console to today's log; output already sent somewhere (started from a terminal with a redirect) stays there.</summary>
    public static void Start()
    {
        var (output, errors) = (SentSomewhere(StdOutput), SentSomewhere(StdError));
        if (output && errors) return;
        try
        {
            Directory.CreateDirectory(Folder);
            foreach (var old in new DirectoryInfo(Folder).EnumerateFiles("*.log").Where(file => file.LastWriteTimeUtc < DateTime.UtcNow - KeepFor))
            {
                try { old.Delete(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            // Another CryptDrive (such as one started from Explorer's menu to hand its request over) writes to the same file.
            var stream = OpenAppend(Path.Combine(Folder, $"{AppBrand.Name}-{DateTime.Now:yyyy-MM-dd}.log"));
            var file = new StreamWriter(stream, new UTF8Encoding(false));
            if (!output) Console.SetOut(new StampedWriter(file, ""));
            if (!errors) Console.SetError(new StampedWriter(file, "エラー: "));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Opens a log file with OS-level FILE_APPEND_DATA so concurrent processes always append at EOF without overwriting each other.</summary>
    internal static FileStream OpenAppend(string path) =>
        new FileInfo(path).Create(FileMode.Append, FileSystemRights.AppendData, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None, null);

    private const int StdOutput = -11, StdError = -12;

    /// <summary>
    /// Whether a standard output goes to a file or a pipe. A window app started without one has none, which .NET
    /// also counts as redirected.
    /// </summary>
    private static bool SentSomewhere(int which) => GetFileType(GetStdHandle(which)) is 1 or 3; // disk, pipe

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll")]
    private static extern int GetFileType(IntPtr handle);

    /// <summary>Puts the time (and the kind) in front of each line. Output and errors share the file: one writes at a time.</summary>
    internal sealed class StampedWriter(TextWriter inner, string kind) : TextWriter
    {
        private bool _lineStart = true;

        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value) => WriteCore([value], false);
        public override void Write(string? value) => WriteCore(value, false);
        public override void WriteLine(string? value) => WriteCore(value, true);

        private void WriteCore(ReadOnlySpan<char> value, bool newline)
        {
            try
            {
                lock (inner)
                {
                    foreach (var c in value) Put(c);
                    if (newline) Put('\n');
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        }

        public override void Flush()
        {
            try { lock (inner) inner.Flush(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        }

        private void Put(char value)
        {
            if (_lineStart && value is not ('\r' or '\n')) { inner.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {kind}"); _lineStart = false; }
            inner.Write(value);
            if (value != '\n') return;
            _lineStart = true;
            inner.Flush();
        }
    }
}
