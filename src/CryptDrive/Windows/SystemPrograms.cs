using System.Diagnostics;
using System.Text;

namespace CryptDrive.Windows;

/// <summary>
/// Windows' own programs PlainDrive starts (Explorer, the Control Panel): always by their full path in Windows' own
/// folders, with their arguments passed one by one (never a command line put together from a path). Started by a bare
/// name ("explorer.exe"), Windows looked for the program in the current folder first: PlainDrive started from a folder
/// another user can write to would have run whatever was put there as "explorer.exe", with the owner's rights
/// (sec-opus 4.1, N1). Program.cs also sets the current folder to PlainDrive's own at start.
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

    private const int MaxInternetShortcutBytes = 8192;

    /// <summary>
    /// Whether <paramref name="filePath"/> contains an NTFS Alternate Data Stream colon (e.g. <c>foo.url::$DATA</c> or
    /// <c>C:\dir\doc.txt:stream</c>) or an unexpected URI scheme colon (e.g. <c>http:</c>, <c>file:</c>, <c>search-ms:</c>).
    /// </summary>
    internal static bool HasAlternateDataStreamOrSchemeColon(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return false;
        var span = filePath.AsSpan();
        if ((span.StartsWith(@"\\?\", StringComparison.Ordinal) || span.StartsWith(@"\??\", StringComparison.Ordinal))
            && !span.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            && !span.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            span = span[4..];
        }
        if (span.Length >= 2 && char.IsAsciiLetter(span[0]) && span[1] == ':')
            return span[2..].IndexOf(':') >= 0;
        return span.IndexOf(':') >= 0;
    }

    /// <summary>
    /// Whether <paramref name="filePath"/> has an Internet Shortcut (<c>.url</c>) extension (ignoring trailing spaces/dots
    /// Windows ShellExecute strips, and checking before any NTFS Alternate Data Stream colon suffix).
    /// </summary>
    internal static bool IsInternetShortcutPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (filePath.TrimEnd(' ', '.').EndsWith(".url", StringComparison.OrdinalIgnoreCase)) return true;
        var start = 0;
        if ((filePath.StartsWith(@"\\?\", StringComparison.Ordinal) || filePath.StartsWith(@"\??\", StringComparison.Ordinal))
            && !filePath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            && !filePath.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
            start = 4;
        if (filePath.Length >= start + 2 && char.IsAsciiLetter(filePath[start]) && filePath[start + 1] == ':')
            start += 2;
        var adsColon = filePath.IndexOf(':', start);
        if (adsColon < 0) return false;
        return filePath[..adsColon].TrimEnd(' ', '.').EndsWith(".url", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads a Windows Internet Shortcut (<c>.url</c>) file up to 8 KiB and extracts a single safe <c>https://</c> URL
    /// from its <c>[InternetShortcut]</c> section. Rejects NTFS ADS paths, missing/oversized files, missing or duplicate
    /// <c>URL=</c> entries, replacement characters (<c>U+FFFD</c>), control characters, non-<c>https</c> schemes
    /// (<c>file://</c>, <c>http://</c>, <c>search-ms:</c>, <c>javascript:</c>, etc.), UNC paths, empty hosts, and embedded
    /// userinfo so <c>url.dll</c> never parses untrusted <c>.url</c> fields such as <c>IconFile=</c>. Decodes as strict UTF-8
    /// first and falls back once to the active Windows ANSI code page on invalid UTF-8 byte sequences.
    /// </summary>
    internal static bool TryReadSafeHttpsShortcut(string filePath, out string httpsUrl)
    {
        httpsUrl = "";
        if (string.IsNullOrWhiteSpace(filePath) || HasAlternateDataStreamOrSchemeColon(filePath)) return false;
        try
        {
            if (!File.Exists(filePath)) return false;
            var info = new FileInfo(filePath);
            if (info.Length is <= 0 or > MaxInternetShortcutBytes) return false;
            var buffer = new byte[MaxInternetShortcutBytes + 1];
            var totalRead = 0;
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                while (totalRead < buffer.Length)
                {
                    var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                    if (read == 0) break;
                    totalRead += read;
                }
            }
            if (totalRead is <= 0 or > MaxInternetShortcutBytes) return false;

            try
            {
                return TryParseSafeHttpsShortcutBytes(buffer, totalRead,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                    detectEncodingFromByteOrderMarks: true, out httpsUrl);
            }
            catch (DecoderFallbackException)
            {
                var ansi = CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.Latin1;
                return TryParseSafeHttpsShortcutBytes(buffer, totalRead, ansi,
                    detectEncodingFromByteOrderMarks: false, out httpsUrl);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryParseSafeHttpsShortcutBytes(byte[] buffer, int length, Encoding encoding, bool detectEncodingFromByteOrderMarks, out string httpsUrl)
    {
        httpsUrl = "";
        using var reader = new StreamReader(new MemoryStream(buffer, 0, length), encoding, detectEncodingFromByteOrderMarks);
        var inInternetShortcut = false;
        string? foundUrl = null;
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed[0] == '[' && trimmed[^1] == ']')
            {
                inInternetShortcut = trimmed[1..^1].Trim().Equals("InternetShortcut", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inInternetShortcut) continue;
            var equals = line.IndexOf('=');
            if (equals <= 0) continue;
            if (!line[..equals].Trim().Equals("URL", StringComparison.OrdinalIgnoreCase)) continue;
            var rawValue = line[(equals + 1)..];
            foreach (var ch in rawValue)
                if (ch <= 0x1F || ch == 0x7F) return false;
            var candidate = rawValue.Trim();
            if (candidate.Length == 0 || foundUrl is not null) return false;
            foundUrl = candidate;
        }
        if (foundUrl is null || foundUrl.Contains('\uFFFD')) return false;
        if (!Uri.TryCreate(foundUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.IsUnc
            || uri.Host.Length == 0
            || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        httpsUrl = uri.AbsoluteUri;
        return true;
    }

    /// <summary>
    /// Resolves a launch target safe to pass to <c>ShellExecute</c>: already-validated <c>https://</c> URLs pass through
    /// unchanged; NTFS ADS and unexpected URI scheme colons are rejected fail-closed; <c>.url</c> files are never passed to
    /// <c>ShellExecute</c> directly and instead resolve exclusively to their validated <c>https://</c> target URL; other
    /// plain filesystem paths pass through unchanged.
    /// </summary>
    internal static bool TryResolveSafeLaunchTarget(string filePath, out string launchTarget)
    {
        launchTarget = "";
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (filePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var ch in filePath)
                if (ch <= 0x1F || ch == 0x7F) return false;
            if (Uri.TryCreate(filePath, UriKind.Absolute, out var directUri)
                && string.Equals(directUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !directUri.IsUnc
                && directUri.Host.Length > 0
                && string.IsNullOrEmpty(directUri.UserInfo))
            {
                launchTarget = directUri.AbsoluteUri;
                return true;
            }
            return false;
        }
        if (HasAlternateDataStreamOrSchemeColon(filePath)) return false;
        if (IsInternetShortcutPath(filePath)) return TryReadSafeHttpsShortcut(filePath, out launchTarget);
        launchTarget = filePath;
        return true;
    }

    private static ProcessStartInfo With(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program)! };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }
}
