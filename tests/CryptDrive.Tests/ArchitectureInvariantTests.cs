using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The structural invariants of the release audit (specs/CRYPTDRIVE-BACKEND-SPEC.md chapter 15, AGENTS.md §3–§4),
/// checked on the product's source by every <c>dotnet test</c>, so a change that brings back one of the patterns behind
/// 1.0's worst bugs fails here, whatever its own tests say:
/// <list type="bullet">
/// <item>no recursive delete of a folder outside <see cref="CryptDrive.Upload.LocalCleanup"/> (what was checked and what
/// is deleted must be one list: astra 02/08/09/28);</item>
/// <item>no local walk that recurses on its own (<c>SearchOption.AllDirectories</c>, <c>RecurseSubdirectories = true</c>):
/// every walk goes folder by folder and skips links (run-5-opus 4.2, astra 29);</item>
/// <item>no Windows program started by a bare name: <c>explorer.exe</c> and <c>control.exe</c> only through
/// <see cref="CryptDrive.Windows.SystemPrograms"/> (run-5-opus 4.1, N1);</item>
/// <item>no <c>catch (OperationCanceledException)</c> (or <c>TaskCanceledException</c>) without a <c>when</c> that asks
/// the token it owns (<see cref="CryptDrive.Cancellation"/>: a timeout is not a stop, astra part2 §3, opus M-1);</item>
/// <item>Velopack only in Windows\AppUpdater.cs, inside <c>#if !STORE_BUILD</c>, and the Store's build made without it
/// (F52-18, sec-opus §6.2);</item>
/// <item>no name or path of a vault's contents, nor an error's message, in a log line of the code that handles them
/// (only <see cref="CryptDrive.Windows.AppLog.Redacted"/> and <see cref="CryptDrive.Windows.AppLog.Describe"/>, F52-11,
/// run-5-opus 4.3);</item>
/// <item>the vault's table of directory ids written by its resolver only (a private class of
/// Vault/NativeVault.Directories.cs: the search index and the reads never write ids, F52-01, neon C-01);</item>
/// <item>no read-modify-write of settings.json outside <see cref="CryptDrive.Upload.AppSettings.Update"/> (neon C-06);</item>
/// <item>no unconditional change of a Drive item: every trash and every rename or move of an item that is there carries
/// the version it was looked at in, and there is no upload over an existing file (round 3, contract B);</item>
/// <item>no read that drops the version it expects: the storages' reads are openings of one file
/// (<see cref="CryptDrive.Vault.IStorageReadSession"/>, no default, no range read by path in the vault's code: contract C);</item>
/// <item>no removal of a file of this PC by its name in the code that removes what was sent or synced (LocalCleanup and its
/// callers): only through the handle its receipt was checked on (contract E).</item>
/// <item>the tray's window thread has its dispatcher context before the tray is made (neon C-03).</item>
/// </list>
/// Each rule is a function of one file's source; each is tried on a short sample that breaks it and one that keeps it
/// (so a rule that finds nothing because it is broken fails too), then on every file of src\CryptDrive. The source is
/// read with its comments taken out (a comment that names a pattern is no use of it) and its strings kept.
/// </summary>
[MeaningfulVerification(VerificationTier.Gate, zone: "Z5_StaticArchPackagingAndLegal")]
public sealed class ArchitectureInvariantTests
{
    // ---------------------------------------------------------------- the source

    private static readonly string Source = FindSource();

    private static string FindSource()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, "src", "CryptDrive");
            if (File.Exists(Path.Combine(candidate, "CryptDrive.csproj"))) return candidate;
        }
        throw new InvalidOperationException("src\\CryptDrive was not found above the test's folder.");
    }

    /// <summary>The product's C# files (relative paths with '/'), with their code (comments out).</summary>
    private static IReadOnlyList<(string File, string Code)> ProductFiles() =>
        Directory.EnumerateFiles(Source, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(path => (Path.GetRelativePath(Source, path).Replace('\\', '/'), WithoutComments(File.ReadAllText(path))))
            .OrderBy(file => file.Item1, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The code with its comments replaced by spaces (line breaks kept, so line numbers stay), its strings, characters and
    /// interpolations as they are: "//" in a URL is no comment, and a comment that names a pattern is no use of it.
    /// </summary>
    internal static string WithoutComments(string text, bool blankStrings = false)
    {
        var output = new StringBuilder(text.Length);
        var index = 0;
        Code(0);
        return output.ToString();

        // Code until a '}' at depth 0 when inside an interpolation hole (inHole), else to the end.
        void Code(int holeDepth)
        {
            var depth = 0;
            while (index < text.Length)
            {
                var c = text[index];
                if (c == '/' && Next(1) == '/')
                {
                    while (index < text.Length && text[index] is not '\n') { output.Append(text[index] == '\r' ? '\r' : ' '); index++; }
                    continue;
                }
                if (c == '/' && Next(1) == '*')
                {
                    output.Append("  ");
                    index += 2;
                    while (index < text.Length && !(text[index] == '*' && Next(1) == '/')) { output.Append(text[index] is '\n' or '\r' ? text[index] : ' '); index++; }
                    if (index < text.Length) { output.Append("  "); index += 2; }
                    continue;
                }
                if (c == '\'') { CharLiteral(); continue; }
                if (c is '"' or '$' or '@' && StringStart() is { } start) { StringLiteral(start); continue; }
                if (holeDepth > 0)
                {
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        if (depth == 0) return;
                        depth--;
                    }
                }
                output.Append(c);
                index++;
            }
        }

        char Next(int ahead) => index + ahead < text.Length ? text[index + ahead] : '\0';

        void CharLiteral()
        {
            output.Append(text[index++]);
            while (index < text.Length && text[index] != '\'')
            {
                if (text[index] == '\\') output.Append(text[index++]);
                if (index < text.Length) output.Append(text[index++]);
            }
            if (index < text.Length) output.Append(text[index++]);
        }

        // (dollars, verbatim, quotes) of a string starting here, or null when none starts here
        (int Dollars, bool Verbatim, int Quotes)? StringStart()
        {
            var at = index;
            var dollars = 0;
            var verbatim = false;
            while (at < text.Length && (text[at] == '$' || text[at] == '@'))
            {
                if (text[at] == '$') dollars++;
                else verbatim = true;
                at++;
            }
            if (at >= text.Length || text[at] != '"') return null;
            // (an identifier such as @"" is a verbatim string; @class is not a string)
            var quotes = 0;
            while (at + quotes < text.Length && text[at + quotes] == '"') quotes++;
            return (dollars, verbatim, quotes);
        }

        // A character of a string's text: as it is, or a space when the strings are blanked (a line break stays).
        void Text(char c) => output.Append(blankStrings && c is not ('\n' or '\r') ? ' ' : c);

        void StringLiteral((int Dollars, bool Verbatim, int Quotes) start)
        {
            while (text[index] is '$' or '@') output.Append(text[index++]);
            if (start.Quotes >= 3)
            {
                // A raw string: ends at the same number of quotes; its holes take as many braces as it has dollars.
                var quotes = start.Quotes;
                output.Append(text, index, quotes);
                index += quotes;
                while (index < text.Length)
                {
                    if (text[index] == '"' && Run('"') >= quotes) { output.Append(text, index, quotes); index += quotes; return; }
                    if (start.Dollars > 0 && text[index] == '{' && Run('{') >= start.Dollars)
                    {
                        var braces = Run('{');
                        output.Append(text, index, braces);
                        index += braces;
                        Code(1);
                        if (index < text.Length) output.Append(text[index++]);
                        continue;
                    }
                    Text(text[index++]);
                }
                return;
            }
            if (start.Quotes == 2 && !start.Verbatim)
            {
                // "" : an empty string
                output.Append("\"\"");
                index += 2;
                return;
            }
            output.Append(text[index++]); // the opening quote
            while (index < text.Length)
            {
                var c = text[index];
                if (start.Verbatim && c == '"' && Next(1) == '"') { Text('"'); Text('"'); index += 2; continue; }
                if (!start.Verbatim && c == '\\') { Text(c); index++; if (index < text.Length) Text(text[index++]); continue; }
                if (c == '"') { output.Append(c); index++; return; }
                if (start.Dollars > 0 && c == '{')
                {
                    if (Next(1) == '{') { Text('{'); Text('{'); index += 2; continue; }
                    output.Append(c);
                    index++;
                    Code(1);
                    if (index < text.Length) output.Append(text[index++]);
                    continue;
                }
                Text(c);
                index++;
            }
        }

        int Run(char what)
        {
            var count = 0;
            while (index + count < text.Length && text[index + count] == what) count++;
            return count;
        }
    }

    private static int LineOf(string code, int at) => code.AsSpan(0, Math.Min(at, code.Length)).Count('\n') + 1;

    // ---------------------------------------------------------------- the rules

    /// <summary>
    /// Folders deleted with what is in them. Allowed only for a local vault's own encrypted storage removing one of its
    /// encrypted directories (LocalVaultStorage.Delete: ciphertext the vault deletes, never a folder of plain files).
    /// </summary>
    internal static IEnumerable<string> RecursiveDeletes(string file, string code)
    {
        if (file is "Vault/IVaultStorage.cs") yield break;
        foreach (Match match in Regex.Matches(code, @"\.Delete\s*\((?<args>[^;]*?)\)\s*;"))
        {
            var args = match.Groups["args"].Value;
            if (Regex.IsMatch(args, @"(^|,)\s*(recursive\s*:\s*)?true\s*$"))
                yield return $"{file}:{LineOf(code, match.Index)}: a folder deleted with what is in it ({match.Value.Trim()}); remove the checked files and empty folders with LocalCleanup";
        }
    }

    /// <summary>A walk of local folders that recurses by itself (and so may go through a link) instead of folder by folder.</summary>
    internal static IEnumerable<string> RecursiveWalks(string file, string code)
    {
        foreach (Match match in Regex.Matches(code, @"SearchOption\.AllDirectories|RecurseSubdirectories\s*=\s*true"))
            yield return $"{file}:{LineOf(code, match.Index)}: a walk that recurses by itself ({match.Value}); walk folder by folder and skip links (LinkTarget != null)";
    }

    /// <summary>Windows' own programs started by a bare name (looked for in the current folder first).</summary>
    internal static IEnumerable<string> BareSystemPrograms(string file, string code)
    {
        if (file == "Windows/SystemPrograms.cs") yield break;
        foreach (Match match in Regex.Matches(code, @"""(explorer|control)(\.exe)?""", RegexOptions.IgnoreCase))
            yield return $"{file}:{LineOf(code, match.Index)}: {match.Value} started by its name; use Windows.SystemPrograms (its full path)";
    }

    /// <summary>A cancellation caught without asking whose it is (a timeout taken for a stop).</summary>
    internal static IEnumerable<string> BareCancellationCatches(string file, string code)
    {
        foreach (Match match in Regex.Matches(code, @"catch\s*\(\s*(System\.Threading\.Tasks\.|System\.)?(OperationCanceledException|TaskCanceledException)(\s+\w+)?\s*\)\s*(?<after>\S+)"))
            if (match.Groups["after"].Value != "when")
                yield return $"{file}:{LineOf(code, match.Index)}: {match.Value.Trim()} without a when: ask the token it owns (Cancellation.IsRequested / IsTimeout)";
    }

    /// <summary>Velopack is completely removed (Store-only distribution): zero references anywhere in src\CryptDrive.</summary>
    internal static IEnumerable<string> NoVelopackAnywhere(string file, string code)
    {
        foreach (Match use in Regex.Matches(WithoutComments(code, blankStrings: true), @"\bVelopack\b|\bUpdateManager\b|\bUpdateInfo\b|\bVelopackApp\b|\bGithubSource\b"))
            yield return $"{file}:{LineOf(code, use.Index)}: {use.Value} is forbidden (Microsoft Store-only distribution; Velopack removed)";
    }

    /// <summary>AGENTS.md §4: no BindingFlags.NonPublic reflection against WPF / System.Windows internals.</summary>
    internal static IEnumerable<string> NoNonPublicWpfReflection(string file, string code)
    {
        if (!file.StartsWith("Upload/", StringComparison.Ordinal) && !file.StartsWith("Explorer/", StringComparison.Ordinal)) yield break;
        foreach (Match match in Regex.Matches(WithoutComments(code, blankStrings: true), @"BindingFlags\.NonPublic"))
            yield return $"{file}:{LineOf(code, match.Index)}: BindingFlags.NonPublic reflection is forbidden in UI code (AGENTS.md §4)";
    }

    /// <summary>AGENTS.md §4: no global WPF InputManager.Current.PreProcessInput hooks.</summary>
    internal static IEnumerable<string> NoGlobalInputHooks(string file, string code)
    {
        foreach (Match match in Regex.Matches(WithoutComments(code, blankStrings: true), @"InputManager\.Current\.PreProcessInput"))
            yield return $"{file}:{LineOf(code, match.Index)}: InputManager.Current.PreProcessInput global hook is forbidden (AGENTS.md §4)";
    }

    /// <summary>AGENTS.md §4: no async void methods in core backend layers (Windows, Vault, Google, Crypto).</summary>
    internal static IEnumerable<string> NoAsyncVoidInBackend(string file, string code)
    {
        if (!file.StartsWith("Windows/", StringComparison.Ordinal) && !file.StartsWith("Vault/", StringComparison.Ordinal)
            && !file.StartsWith("Google/", StringComparison.Ordinal) && !file.StartsWith("Crypto/", StringComparison.Ordinal)) yield break;
        foreach (Match match in Regex.Matches(WithoutComments(code, blankStrings: true), @"\basync\s+void\b"))
            yield return $"{file}:{LineOf(code, match.Index)}: async void is forbidden in backend code; return Task and track/await it (AGENTS.md §4)";
    }

    /// <summary>AGENTS.md §4: no RuntimeHelpers.GetHashCode used as cache/dictionary keys (use ConditionalWeakTable).</summary>
    internal static IEnumerable<string> NoHashCodeCacheKeys(string file, string code)
    {
        foreach (Match match in Regex.Matches(WithoutComments(code, blankStrings: true), @"RuntimeHelpers\.GetHashCode\s*\("))
            yield return $"{file}:{LineOf(code, match.Index)}: RuntimeHelpers.GetHashCode must not be used as a cache key; use ConditionalWeakTable (AGENTS.md §4)";
    }

    /// <summary>The files that handle a vault's contents (names and paths of its files): their log lines name none.</summary>
    private static readonly string[] ContentFiles =
    [
        "Windows/CloudFilesProvider.cs", "Windows/CloudSyncRules.cs", "Windows/LockedExplorerFolder.cs", "Windows/DokanUsbDriveProvider.cs",
        "Upload/TransferQueue.cs", "Upload/LocalCleanup.cs", "Upload/VaultProfile.cs",
        "Explorer/VaultFileSystem.cs", "Explorer/PassthroughVaultFileSystem.cs",
        "Explorer/VaultExplorerWindow.cs", "Explorer/VaultExplorerWindow.Operations.cs", "Explorer/VaultExplorerWindow.Menus.cs",
        "Explorer/ExplorerPane.cs", "Vault/PassthroughDriveBackend.cs", "Vault/DriveBackendFactory.cs", "Vault/InMemoryDemoDriveBackend.cs"
    ];

    /// <summary>What a log line may not say as it is: an error itself or its message (they quote paths), or a path or name of an item.</summary>
    private static readonly Regex Revealing = new(
        @"^(error|ex|e|exception|failure)(\.Message|\.ToString\(\))?$|\.FullName$|\.Message$|^(path|relative|relativePath|fullPath|localPath|sourcePath|targetPath|source|target|destination|file|fileName|itemName|oldPath|newPath|stale)$|^(item|entry|file|source|target|info)\.(Name|Path|NormalizedPath)$",
        RegexOptions.CultureInvariant);

    /// <summary>A log line (Console.Write/WriteLine, to the output or the errors) of a content file that says a name, a path or an error's message.</summary>
    internal static IEnumerable<string> RevealingLogLines(string file, string code)
    {
        if (!ContentFiles.Contains(file)) yield break;
        foreach (Match call in Regex.Matches(code, @"Console\.(Error\.)?Write(Line)?\s*\("))
        {
            var (argument, end) = Argument(code, call.Index + call.Length);
            if (end < 0) continue;
            var text = argument.Trim();
            // A bare value written out: an exception, or a path.
            if (!text.StartsWith('$') && !text.StartsWith('"') && Revealing.IsMatch(text))
            {
                yield return $"{file}:{LineOf(code, call.Index)}: logs {text} as it is; write AppLog.Redacted(…) / AppLog.Describe(…)";
                continue;
            }
            foreach (var hole in Holes(text))
                if (Revealing.IsMatch(hole.Trim()))
                    yield return $"{file}:{LineOf(code, call.Index)}: logs {{{hole.Trim()}}}; write AppLog.Redacted(…) / AppLog.Describe(…)";
        }
    }

    /// <summary>The text of a call's first argument (to its closing parenthesis at depth 0), and where it ends.</summary>
    private static (string Text, int End) Argument(string code, int start)
    {
        var depth = 0;
        var quoted = false;
        for (var at = start; at < code.Length; at++)
        {
            var c = code[at];
            if (c == '"' && (at == 0 || code[at - 1] != '\\')) quoted = !quoted;
            if (quoted) continue;
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']')
            {
                if (depth == 0) return (code[start..at], at);
                depth--;
            }
            else if (c == ';') return ("", -1);
        }
        return ("", -1);
    }

    /// <summary>The holes of an interpolated string ("{x}" and "{x:format}": the expression x).</summary>
    private static IEnumerable<string> Holes(string interpolated)
    {
        if (!interpolated.StartsWith('$')) yield break;
        var depth = 0;
        var hole = new StringBuilder();
        for (var at = 0; at < interpolated.Length; at++)
        {
            var c = interpolated[at];
            if (depth == 0)
            {
                if (c == '{' && at + 1 < interpolated.Length && interpolated[at + 1] == '{') { at++; continue; }
                if (c == '{') { depth = 1; hole.Clear(); }
                continue;
            }
            if (c == '{') depth++;
            if (c == '}' && --depth == 0)
            {
                var expression = hole.ToString();
                var format = TopLevelColon(expression);
                yield return format < 0 ? expression : expression[..format];
                continue;
            }
            hole.Append(c);
        }
    }

    private static int TopLevelColon(string expression)
    {
        var depth = 0;
        for (var at = 0; at < expression.Length; at++)
        {
            var c = expression[at];
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == ':' && depth == 0) return at;
        }
        return -1;
    }

    /// <summary>A read-modify-write of settings.json that is not AppSettings.Update (a stand-in read while the file was held could be written over it).</summary>
    internal static IEnumerable<string> SettingsWrittenOutsideUpdate(string file, string code)
    {
        if (file == "Upload/AppSettings.cs") yield break;
        foreach (Match match in Regex.Matches(code, @"AppSettings\.Load\(\)[^;{}]*\)\s*\.Save\(\)|\(\s*AppSettings\.Load\(\)\s*with[^;]*\.Save\(\)"))
            yield return $"{file}:{LineOf(code, match.Index)}: settings read and written outside AppSettings.Update";
    }

    /// <summary>The tray's thread without its dispatcher context while the tray is made.</summary>
    internal static IEnumerable<string> TrayThreadBoundary(string file, string code)
    {
        if (file != "Windows/TrayApplication.cs") yield break;
        var context = code.IndexOf("SetSynchronizationContext(new DispatcherSynchronizationContext(", StringComparison.Ordinal);
        var made = code.IndexOf("new TrayApplication(", StringComparison.Ordinal);
        if (context < 0 || made < 0 || context > made)
            yield return $"{file}: the window thread's DispatcherSynchronizationContext must be set before new TrayApplication(…)";
    }

    /// <summary>
    /// Extracts literal text segments from C# string literals (excluding code inside interpolation <c>{...}</c> holes)
    /// along with their starting character offset in <paramref name="code"/>.
    /// </summary>
    internal static IEnumerable<(int Index, string Text)> StringLiteralSegments(string code)
    {
        var index = 0;
        var results = new List<(int, string)>();
        ScanCode(0);
        return results;

        char Next(int ahead) => index + ahead < code.Length ? code[index + ahead] : '\0';
        int Run(char what)
        {
            var count = 0;
            while (index + count < code.Length && code[index + count] == what) count++;
            return count;
        }

        void ScanCode(int holeDepth)
        {
            var depth = 0;
            while (index < code.Length)
            {
                var c = code[index];
                if (c == '\'')
                {
                    index++;
                    while (index < code.Length && code[index] != '\'')
                    {
                        if (code[index] == '\\') index++;
                        if (index < code.Length) index++;
                    }
                    if (index < code.Length) index++;
                    continue;
                }
                if (c is '"' or '$' or '@' && TryStringStart() is { } start)
                {
                    ScanString(start);
                    continue;
                }
                if (holeDepth > 0)
                {
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        if (depth == 0) return;
                        depth--;
                    }
                }
                index++;
            }
        }

        (int Dollars, bool Verbatim, int Quotes)? TryStringStart()
        {
            var at = index;
            var dollars = 0;
            var verbatim = false;
            while (at < code.Length && (code[at] == '$' || code[at] == '@'))
            {
                if (code[at] == '$') dollars++;
                else verbatim = true;
                at++;
            }
            if (at >= code.Length || code[at] != '"') return null;
            var quotes = 0;
            while (at + quotes < code.Length && code[at + quotes] == '"') quotes++;
            return (dollars, verbatim, quotes);
        }

        void ScanString((int Dollars, bool Verbatim, int Quotes) start)
        {
            while (code[index] is '$' or '@') index++;
            if (start.Quotes >= 3)
            {
                var quotes = start.Quotes;
                index += quotes;
                var segStart = index;
                var sb = new StringBuilder();
                while (index < code.Length)
                {
                    if (code[index] == '"' && Run('"') >= quotes)
                    {
                        if (sb.Length > 0) results.Add((segStart, sb.ToString()));
                        index += quotes;
                        return;
                    }
                    if (start.Dollars > 0 && code[index] == '{' && Run('{') >= start.Dollars)
                    {
                        if (sb.Length > 0) { results.Add((segStart, sb.ToString())); sb.Clear(); }
                        index += Run('{');
                        ScanCode(1);
                        if (index < code.Length) index++;
                        segStart = index;
                        continue;
                    }
                    sb.Append(code[index++]);
                }
                if (sb.Length > 0) results.Add((segStart, sb.ToString()));
                return;
            }
            if (start.Quotes == 2 && !start.Verbatim)
            {
                index += 2;
                return;
            }
            index++; // opening quote
            var literalStart = index;
            var buf = new StringBuilder();
            while (index < code.Length)
            {
                var c = code[index];
                if (start.Verbatim && c == '"' && Next(1) == '"') { buf.Append('"'); index += 2; continue; }
                if (!start.Verbatim && c == '\\') { buf.Append(c); index++; if (index < code.Length) buf.Append(code[index++]); continue; }
                if (c == '"')
                {
                    if (buf.Length > 0) results.Add((literalStart, buf.ToString()));
                    index++;
                    return;
                }
                if (start.Dollars > 0 && c == '{')
                {
                    if (Next(1) == '{') { buf.Append('{'); index += 2; continue; }
                    if (buf.Length > 0) { results.Add((literalStart, buf.ToString())); buf.Clear(); }
                    index++;
                    ScanCode(1);
                    if (index < code.Length) index++;
                    literalStart = index;
                    continue;
                }
                buf.Append(c);
                index++;
            }
            if (buf.Length > 0) results.Add((literalStart, buf.ToString()));
        }
    }

    private static readonly Regex IsolationLeakPattern = new(
        @"CryptDrive|cryptdrive|CRYPTDRIVE_|vault\.cryptomator|masterkey\.cryptomator",
        RegexOptions.CultureInvariant);

    private static readonly Regex SisterBrandConstLine = new(
        @"^\s*public\s+const\s+string\s+Sister(?:Name|AppDataFolderName|StoreFamilyName)\s*=",
        RegexOptions.CultureInvariant);

    private static readonly Regex SisterSharingUiText = new(
        @"(?:^(?:この PC で設定済みの )?CryptDrive の\s*(?:Google ドライブ接続キー|接続キー|設定済み接続キー|キー)|姉妹アプリ（CryptDrive）)",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 100% PlainDrive isolation invariant: NO string literal in <c>src\CryptDrive</c> may contain
    /// <c>CryptDrive</c>, <c>cryptdrive</c>, <c>CRYPTDRIVE_</c>, <c>vault.cryptomator</c>, or <c>masterkey.cryptomator</c>,
    /// except for the explicit read-only sister-app OAuth client sharing constants in <c>AppBrand.cs</c>,
    /// the sister-app OAuth UI copy / dev preview synthetic descriptor, and the unified OAuth setup prompts in <c>Google/GoogleApiSetupGuide.cs</c>.
    /// </summary>
    internal static IEnumerable<string> NoCryptDriveIsolationLeaks(string file, string code)
    {
        var lines = code.Split('\n');
        foreach (var (offset, text) in StringLiteralSegments(code))
        {
            if (IsolationLeakPattern.Match(text) is not { Success: true } match) continue;
            var lineNumber = LineOf(code, offset);
            if (match.Value is "CryptDrive" or "cryptdrive")
            {
                if (file == "Google/GoogleApiSetupGuide.cs"
                    && !text.Contains("cryptdrive://", StringComparison.OrdinalIgnoreCase)
                    && !text.Contains("CRYPTDRIVE_", StringComparison.Ordinal))
                    continue;
                if (file == "Google/GoogleAuth.cs"
                    && (text == "<dev-preview>/CryptDrive/google-client.json" || text == "cryptdrive-plaindrive-demo"))
                    continue;
            }
            if (match.Value == "CryptDrive")
            {
                if (file == "AppBrand.cs" && lineNumber >= 1 && lineNumber <= lines.Length
                    && SisterBrandConstLine.IsMatch(lines[lineNumber - 1]))
                    continue;
                if (file is "Upload/CryptDriveWindow.Vaults.cs" or "Upload/CryptDriveWindow.Store.cs"
                    && SisterSharingUiText.IsMatch(text))
                    continue;
            }
            yield return $"{file}:{lineNumber}: string literal leaks '{match.Value}' (must use AppBrand / PlainDrive with zero CryptDrive or Cryptomator coupling)";
        }
    }

    /// <summary>The arguments of each call of <paramref name="method"/> (by its text: commas at the call's own depth).</summary>
    private static IEnumerable<(int At, int Arguments)> Calls(string code, string method)
    {
        foreach (Match match in Regex.Matches(code, Regex.Escape(method) + @"\s*\("))
        {
            var (depth, arguments, any) = (0, 1, false);
            for (var at = match.Index + match.Length; at < code.Length; at++)
            {
                var c = code[at];
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}')
                {
                    if (depth-- == 0) break;
                }
                else if (c == ',' && depth == 0) arguments++;
                else if (!char.IsWhiteSpace(c)) any = true;
            }
            yield return (match.Index, any ? arguments : 0);
        }
    }

    /// <summary>
    /// Option B Drive invariant: no custom CryptDrive appProperties state machine (cdOp / cdSupersedes / cdSupersededBy /
    /// cdSent / appProperties) anywhere in production code, and no permanent files.delete (HttpMethod.Delete on {Base}).
    /// Standard Google Drive API v3 PATCH /upload/drive/v3/files/{fileId} is allowed.
    /// </summary>
    internal static IEnumerable<string> NoPermanentDeleteOrCustomDriveProperties(string file, string code)
    {
        foreach (Match match in Regex.Matches(code, @"\b(appProperties|cdOp|cdSupersedes|cdSupersededBy|cdSent)\b"))
            yield return $"{file}:{LineOf(code, match.Index)}: custom Drive appProperties state machine ({match.Value}) is prohibited in Option B";
        if (file == "Google/DriveApi.cs")
        {
            foreach (Match match in Regex.Matches(code, @"HttpMethod\.Delete\s*,\s*\$?""(\{Base\}|https://www\.googleapis\.com/drive)"))
                yield return $"{file}:{LineOf(code, match.Index)}: a Drive item deleted for good (files.delete, contract B): deletions must use TrashAsync (trashed=true)";
        }
    }

    /// <summary>
    /// Every Google Drive deletion uses TrashAsync (trashed=true, 30-day restorable), never files.delete, and TrashAsync
    /// is called only from DriveVaultStorage (user deletes &amp; identical-content duplicate cleanup) or GoogleDriveVaults
    /// (vault folder removal).
    /// </summary>
    internal static IEnumerable<string> DriveDeletesUseTrashOnly(string file, string code)
    {
        if (file is "Google/DriveApi.cs" or "Vault/PassthroughDriveBackend.cs" or "Google/GoogleDriveVaults.cs") yield break;
        foreach (Match match in Regex.Matches(code, @"\.TrashAsync\s*\("))
            yield return $"{file}:{LineOf(code, match.Index)}: TrashAsync called outside PassthroughDriveBackend / GoogleDriveVaults";
    }

    /// <summary>
    /// A cut's receipt made from the path after the send (contract E, round 3): the transfers make it from what the
    /// sending read (<c>Verified.FromSend</c>, with the object and version the vault confirmed), never by looking at the
    /// path again (<c>Verified.AfterSend</c> / <c>Verified.InSync</c>).
    /// </summary>
    internal static IEnumerable<string> ReceiptsFromThePath(string file, string code)
    {
        if (file != "Upload/TransferQueue.cs") yield break;
        foreach (Match match in Regex.Matches(code, @"Verified\.(AfterSend|InSync)\s*\("))
            yield return $"{file}:{LineOf(code, match.Index)}: {match.Value.Trim()} (a cut's receipt from the path after the send: make it from the sending, Verified.FromSend, contract E)";
    }

    /// <summary>
    /// A read that drops what it expects (contract C): a default for <c>OpenReadSessionAsync</c> in the storage
    /// interface, a range read by path in the interface, or the vault's code reading a range by path.
    /// </summary>
    internal static IEnumerable<string> ReadsThatDropTheirVersion(string file, string code)
    {
        if (file == "Vault/IVaultStorage.cs")
        {
            var start = code.IndexOf("public interface IVaultStorage", StringComparison.Ordinal);
            var end = start < 0 ? -1 : code.IndexOf("public sealed record VaultLocation", start, StringComparison.Ordinal);
            var body = start < 0 || end < 0 ? "" : code[start..end];
            if (Regex.Match(body, @"OpenReadSessionAsync\([^;{]*\)\s*=>") is { Success: true } defaulted)
                yield return $"{file}:{LineOf(code, start + defaulted.Index)}: OpenReadSessionAsync has a default (every store says how it fixes the file it reads)";
            if (Regex.Match(body, @"Task<int>\s+ReadAsync\s*\(\s*string\s+path") is { Success: true } byPath)
                yield return $"{file}:{LineOf(code, start + byPath.Index)}: a range read by path in IVaultStorage (reads are openings: contract C)";
        }
    }

    /// <summary>
    /// A file of this PC removed by its name where what was sent or synced is removed (contract E): in LocalCleanup,
    /// FolderSync's release and the transfers' removal of what was cut. Only a handle that was checked is deleted.
    /// </summary>
    internal static IEnumerable<string> PathDeletesOfVerifiedFiles(string file, string code)
    {
        // (LocalCleanup itself deletes nothing by a name; in its callers a removal by name of what a receipt was made for,
        // or a receipt made from a name and a time, is what is looked for: CryptDrive's own temporary files are no such thing)
        var pattern = file switch
        {
            "Upload/LocalCleanup.cs" => @"\bFile\.Delete\s*\(|\bFileSystem\.DeleteFile\s*\(|\.Delete\s*\(\s*\)|\bDirectory\.Delete\s*\(",
            "Upload/TransferQueue.cs" or "Upload/VaultProfile.cs" or "Windows/CloudFilesProvider.cs" =>
                @"\bFileSystem\.DeleteFile\s*\(|\bVerified\.Of\s*\(|new\s+(Upload\.)?LocalCleanup\.Verified\s*\(",
            _ => null
        };
        if (pattern is null) yield break;
        foreach (Match match in Regex.Matches(code, pattern))
            yield return $"{file}:{LineOf(code, match.Index)}: {match.Value.Trim()} (a file removed by its name after its check: delete the checked handle, contract E)";
    }

    /// <summary>
    /// Unidirectional architectural layer boundaries with actionable <c>[REMEDIATION: ...]</c> guidance:
    /// foundational layers (<c>Crypto/</c>, <c>Localization/</c>, <c>Cancellation.cs</c>, <c>AppBrand.cs</c>) never depend
    /// upward on <c>Vault/Google/Upload/Explorer</c>, and headless backend layers (<c>Vault/</c>, <c>Google/</c>) never
    /// depend on <c>Explorer/</c> or WPF UI window types.
    /// </summary>
    internal static IEnumerable<string> UnidirectionalLayerBoundaries(string file, string code)
    {
        var stripped = WithoutComments(code, blankStrings: true);
        if (file is "Cancellation.cs" or "AppBrand.cs" || file.StartsWith("Localization/", StringComparison.Ordinal))
        {
            foreach (Match m in Regex.Matches(stripped, @"\b(CryptDrive\.(Vault|Google|Upload|Explorer)|(Vault|Google|Upload|Explorer)\.|CryptDriveWindow|VaultExplorerWindow|TrayFlyoutWindow|TransferStatusWindow)\b"))
                yield return $"{file}:{LineOf(code, m.Index)}: upward layer dependency '{m.Value}' from foundational layer '{file}' [REMEDIATION: Keep Cancellation.cs, AppBrand.cs, and Localization/ independent of Vault/Google/Upload/Explorer.]";
        }
        else if (file.StartsWith("Crypto/", StringComparison.Ordinal))
        {
            foreach (Match m in Regex.Matches(stripped, @"\b(CryptDrive\.(Vault|Google|Upload|Explorer)|(Vault|Google|Upload|Explorer)\.|CryptDriveWindow|VaultExplorerWindow|TrayFlyoutWindow|TransferStatusWindow)\b"))
                yield return $"{file}:{LineOf(code, m.Index)}: upward layer dependency '{m.Value}' from Crypto layer '{file}' [REMEDIATION: Keep Crypto/ free of Vault/Google/Upload/Explorer types.]";
        }
        else if (file.StartsWith("Vault/", StringComparison.Ordinal) || file.StartsWith("Google/", StringComparison.Ordinal))
        {
            var pattern = file is "Vault/DriveBackendFactory.cs" or "Vault/InMemoryDemoDriveBackend.cs"
                ? @"\b(CryptDriveWindow|VaultExplorerWindow|TrayFlyoutWindow|TransferStatusWindow|System\.Windows\.(Window|Controls))\b"
                : @"\b(CryptDrive\.Explorer|Explorer\.|CryptDriveWindow|VaultExplorerWindow|TrayFlyoutWindow|TransferStatusWindow|System\.Windows\.(Window|Controls))\b";
            foreach (Match m in Regex.Matches(stripped, pattern))
                yield return $"{file}:{LineOf(code, m.Index)}: UI/Explorer dependency '{m.Value}' from headless backend layer '{file}' [REMEDIATION: Keep Vault/ and Google/ strictly headless with zero Explorer/Window coupling.]";
        }
    }

    internal static IEnumerable<string> TestModeBranches(string file, string code)
    {
        var stripped = WithoutComments(code, blankStrings: true);
        foreach (Match m in Regex.Matches(stripped, @"\b(IsRunningInTest|xunit\.core|testhost\.exe)\b"))
            yield return $"{file}:{LineOf(code, m.Index)}: forbidden test-mode pattern '{m.Value}' in production code";
    }

    internal static IEnumerable<string> SkippedTestAttributes(string file, string code)
    {
        foreach (Match m in Regex.Matches(code, @"\[(Fact|Theory)\s*\([^\]]*\bSkip\s*="))
            yield return $"{file}:{LineOf(code, m.Index)}: skipped test attribute '{m.Value}' is forbidden";
    }

    private const int ForTestingRawRatchetCeiling = 260;

    internal static IEnumerable<string> DialogRoleFooterConstitution(string file, string code)
    {
        if (file is "Upload/CryptDriveWindow.Store.cs" or "Upload/CryptDriveWindow.Vaults.cs")
        {
            foreach (Match m in Regex.Matches(code, @"Dialogs\.Footer\s*\(\s*(?:aside\s*:\s*(?:restoreLink|otherKeyLink)|cancelBtn\s*,\s*confirmBtn)"))
                yield return $"{file}:{LineOf(code, m.Index)}: dialog footer violates RoleFooter constitution (must use Dialogs.RoleFooter with back at far left, middle between, accept at far right)";
            foreach (Match m in Regex.Matches(code, @"Dialogs\.Choose\s*\([^;]*ダウンロード元の JSON"))
                yield return $"{file}:{LineOf(code, m.Index)}: destructive JSON deletion prompt must use Dialogs.Confirm(..., cancelFirst: true) instead of Dialogs.Choose";
        }
    }

    private static readonly (string Name, Func<string, string, IEnumerable<string>> Rule)[] Rules =
    [
        ("no permanent delete or custom Drive properties", NoPermanentDeleteOrCustomDriveProperties),
        ("Drive deletes use trash only", DriveDeletesUseTrashOnly),
        ("receipts from the path", ReceiptsFromThePath),
        ("reads that drop their version", ReadsThatDropTheirVersion),
        ("path deletes of verified files", PathDeletesOfVerifiedFiles),
        ("no CryptDrive isolation leaks", NoCryptDriveIsolationLeaks),
        ("recursive deletes", RecursiveDeletes),
        ("recursive walks", RecursiveWalks),
        ("bare system programs", BareSystemPrograms),
        ("bare cancellation catches", BareCancellationCatches),
        ("no Velopack anywhere", NoVelopackAnywhere),
        ("no NonPublic WPF reflection", NoNonPublicWpfReflection),
        ("no global input hooks", NoGlobalInputHooks),
        ("no async void in backend", NoAsyncVoidInBackend),
        ("no RuntimeHelpers.GetHashCode cache keys", NoHashCodeCacheKeys),
        ("unidirectional layer boundaries", UnidirectionalLayerBoundaries),
        ("revealing log lines", RevealingLogLines),
        ("settings written outside Update", SettingsWrittenOutsideUpdate),
        ("tray thread boundary", TrayThreadBoundary),
        ("dialog RoleFooter constitution", DialogRoleFooterConstitution)
    ];

    // ---------------------------------------------------------------- the rules tried on samples

    [Fact]
    public void Comments_are_taken_out_and_strings_kept()
    {
        var code = WithoutComments(""""
            var url = "https://example.com"; // catch (OperationCanceledException) { }
            /* Directory.Delete(x, true); */ var raw = $"a{(b ? "c" : "d")}e"; var v = @"x\y""z"; var r = $$"""{{n}} //no""";
            """");
        Assert.Contains("\"https://example.com\"", code);
        Assert.DoesNotContain("catch", code);
        Assert.DoesNotContain("Directory.Delete", code);
        Assert.Contains("$\"a{(b ? \"c\" : \"d\")}e\"", code);
        Assert.Contains("@\"x\\y\"\"z\"", code);
        Assert.Contains("//no", code);
    }

    [Fact]
    public void Each_rule_finds_what_breaks_it_and_lets_its_allowed_form_be()
    {
        static void Try(Func<string, string, IEnumerable<string>> rule, string file, string breaks, string keeps)
        {
            Assert.NotEmpty(rule(file, WithoutComments(breaks)));
            Assert.Empty(rule(file, WithoutComments(keeps)));
        }
        Try(RecursiveDeletes, "Upload/VaultProfile.cs", "Directory.Delete(folder, recursive: true);", "Directory.Delete(folder, recursive: false); LocalCleanup.Remove(files, folders);");
        Try(NoPermanentDeleteOrCustomDriveProperties, "Google/DriveApi.cs",
            "new HttpRequestMessage(HttpMethod.Delete, $\"{Base}/files/{Uri.EscapeDataString(id)}?supportsAllDrives=true\")",
            "new HttpRequestMessage(HttpMethod.Patch, $\"{UploadBase}/files/{id}?uploadType=resumable\")");
        Try(NoPermanentDeleteOrCustomDriveProperties, "Google/DriveApi.cs",
            "var body = new JsonObject { [\"appProperties\"] = new JsonObject { [\"cdSupersedes\"] = x } };",
            "new HttpRequestMessage(HttpMethod.Delete, session)");
        Try(DriveDeletesUseTrashOnly, "Vault/DriveBackendFactory.cs", "await drive.TrashAsync(id, token);", "await _backend.DeleteAsync(path, token);");
        Try(DriveDeletesUseTrashOnly, "Windows/CloudFilesProvider.cs", "await api.TrashAsync(id, token);", "await _vault.DeleteAsync(path, token);");
        Assert.Empty(DriveDeletesUseTrashOnly("Vault/PassthroughDriveBackend.cs", WithoutComments("await api.TrashAsync(item.Id, token);")));
        Assert.Empty(DriveDeletesUseTrashOnly("Google/GoogleDriveVaults.cs", WithoutComments("await Api.TrashAsync(folder.Id, token);")));
        Try(ReadsThatDropTheirVersion, "Vault/IVaultStorage.cs",
            "public interface IVaultStorage { Task<IStorageReadSession> OpenReadSessionAsync(string path, string? expectedRevision, CancellationToken cancellationToken) => throw null!; }\npublic sealed record VaultLocation(string S);",
            "public interface IVaultStorage { Task<IStorageReadSession> OpenReadSessionAsync(string path, string? expectedRevision, CancellationToken cancellationToken); }\npublic sealed record VaultLocation(string S);");
        Try(NoCryptDriveIsolationLeaks, "Upload/AppSettings.cs",
            "var folder = Path.Combine(appData, \"CryptDrive\");",
            "var folder = Path.Combine(appData, CryptDrive.AppBrand.AppDataFolderName);");
        Try(NoCryptDriveIsolationLeaks, "Google/GoogleDriveVaults.cs",
            "var marker = \"vault.cryptomator\";",
            "var marker = \"root\";");
        Try(ReceiptsFromThePath, "Upload/TransferQueue.cs", "if (LocalCleanup.Verified.AfterSend(local, sent.Sha256, sent.Count) is { } verified) cut.Add(verified);",
            "if (LocalCleanup.Verified.FromSend(opened, sent.Sha256, sent.Count, landed?.ObjectId, landed?.Version) is { } verified) cut.Add(verified);");
        Try(PathDeletesOfVerifiedFiles, "Upload/LocalCleanup.cs", "if (verified.StillThis(file)) file.Delete();", "if (receipt.Matches(handle)) FileHandles.MarkForDeletion(handle);");
        Try(PathDeletesOfVerifiedFiles, "Upload/TransferQueue.cs", "Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);",
            "LocalCleanup.Remove(sent, folders);");
        Try(PathDeletesOfVerifiedFiles, "Upload/VaultProfile.cs", "unchanged.Add(new Upload.LocalCleanup.Verified(file.FullName, file.Length, file.LastWriteTimeUtc));",
            "if (Upload.LocalCleanup.Verified.InSync(file.FullName, Convert.FromHexString(sha256)) is { } verified) unchanged.Add(verified);");
        Try(RecursiveDeletes, "Upload/VaultProfile.cs", "new DirectoryInfo(full).Delete(true);", "new DirectoryInfo(full).Delete();");
        Try(RecursiveWalks, "Upload/TransferQueue.cs", "Directory.EnumerateFiles(source, \"*\", SearchOption.AllDirectories);",
            "folder.EnumerateFileSystemInfos(\"*\", new EnumerationOptions { RecurseSubdirectories = false });");
        Try(BareSystemPrograms, "Windows/AppIcon.cs", "Process.Start(new ProcessStartInfo(\"explorer.exe\") { ArgumentList = { folder } });",
            "Process.Start(SystemPrograms.Explorer(folder));");
        Try(BareCancellationCatches, "Windows/CloudFilesProvider.cs", "try { } catch (OperationCanceledException) { return; }",
            "try { } catch (OperationCanceledException error) when (Cancellation.IsRequested(error, token)) { return; }");
        Try(BareCancellationCatches, "Upload/TransferQueue.cs", "try { } catch (TaskCanceledException e) { }", "try { } catch (TaskCanceledException) when (stop.IsCancellationRequested) { }");
        Try(NoVelopackAnywhere, "Upload/CryptDriveWindow.Settings.cs", "private Velopack.UpdateInfo? _update;", "var status = \"Microsoft Store\";");
        Try(NoVelopackAnywhere, "Windows/AppUpdater.cs", "using Velopack;\nclass A { }", "public static class AppUpdater { }");
        Try(NoNonPublicWpfReflection, "Upload/CryptDriveWindow.cs", "typeof(ComboBox).GetProperty(\"IsDropDownOpen\", BindingFlags.NonPublic | BindingFlags.Instance);",
            "box.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);");
        Try(NoGlobalInputHooks, "Upload/WindowIdentity.cs", "InputManager.Current.PreProcessInput += OnInput;", "ToolTipService.SetPlacement(element, PlacementMode.Top);");
        Try(NoAsyncVoidInBackend, "Windows/CloudFilesProvider.cs", "private async void LocalCreated(object s, EventArgs e) { await Task.CompletedTask; }",
            "private async Task LocalCreatedAsync(EventArgs e) { await Task.CompletedTask; }");
        Try(NoHashCodeCacheKeys, "Vault/ReplacementJournal.cs", "var key = RuntimeHelpers.GetHashCode(vault);",
            "private static readonly ConditionalWeakTable<NativeVault, Lazy<Task>> Recovered = new();");
        Try(RevealingLogLines, "Windows/CloudFilesProvider.cs", "Console.Error.WriteLine($\"Upload failed for {fullPath}: {error.Message}\");",
            "Console.Error.WriteLine($\"Upload failed for {AppLog.Redacted(relative)}: {AppLog.Describe(error)} ({count} left)\");");
        Try(RevealingLogLines, "Vault/PassthroughDriveBackend.cs", "Console.Error.WriteLine(error);", "Console.Error.WriteLine(\"A second file of one name could not be named.\");");
        Try(SettingsWrittenOutsideUpdate, "Upload/CryptDriveWindow.cs", "(AppSettings.Load() with { Theme = theme }).Save();", "AppSettings.Update(settings => settings with { Theme = theme });");
        Try(TrayThreadBoundary, "Windows/TrayApplication.cs",
            "using var tray = new TrayApplication(app); SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));",
            "SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher)); using var tray = new TrayApplication(app);");
        Try(DialogRoleFooterConstitution, "Upload/CryptDriveWindow.Store.cs",
            "var body = Dialogs.Content(dlg, Dialogs.Footer(aside: restoreLink, laterBtn, buyBtn));",
            "var body = Dialogs.Content(dlg, Dialogs.RoleFooter(dlg, back: laterBtn, accept: buyBtn, harm: DialogHarm.None, middle: restoreLink));");
        Try(DialogRoleFooterConstitution, "Upload/CryptDriveWindow.Vaults.cs",
            "var footer = Dialogs.Footer(cancelBtn, confirmBtn);",
            "var footer = Dialogs.RoleFooter(window, back: cancelBtn, accept: confirmBtn);");
    }

    // ---------------------------------------------------------------- the product

    [Fact]
    public void The_product_keeps_every_invariant()
    {
        var files = ProductFiles();
        Assert.True(files.Count > 50, $"only {files.Count} source files were found under {Source}");
        var broken = files.SelectMany(file => Rules.SelectMany(rule => rule.Rule(file.File, file.Code).Select(found => $"[{rule.Name}] {found}"))).ToList();
        Assert.True(broken.Count == 0, "The product breaks the structural invariants (AGENTS.md §3–§4):\n" + string.Join('\n', broken));
    }

    /// <summary>S2-1 / S2-7: decrypted copies opened from the explorer go before anything else the few seconds of a session's end are spent on, and when CryptDrive is quit.</summary>
    [Fact]
    public void Opened_copies_are_swept_first_when_the_session_ends_and_when_the_app_quits()
    {
        var code = WithoutComments(File.ReadAllText(Path.Combine(Source, "Windows", "TrayApplication.cs")));
        string Body(string signature) => code[code.IndexOf(signature, StringComparison.Ordinal)..] is var rest ? rest[..rest.IndexOf("\n    }", StringComparison.Ordinal)] : "";
        var ending = Body("private void EndSession()");
        Assert.InRange(ending.IndexOf("OpenedFiles.CleanUp()", StringComparison.Ordinal), 0, ending.IndexOf("StopAllForSessionEnding(", StringComparison.Ordinal));
        var quitting = Body("private async Task ExitAsync(bool ask");
        Assert.InRange(quitting.IndexOf("OpenedFiles.CleanUp()", StringComparison.Ordinal), quitting.IndexOf("finally", StringComparison.Ordinal), quitting.IndexOf("_app.Shutdown()", StringComparison.Ordinal));
    }

    [Fact]
    public void The_stores_build_is_made_without_velopack()
    {
        var project = File.ReadAllText(Path.Combine(Source, "CryptDrive.csproj"));
        Assert.DoesNotMatch(@"<PackageReference\s+Include=""Velopack""", project);
        Assert.Matches(@"<PropertyGroup\s+Condition=""'\$\(StoreBuild\)'\s*==\s*'true'"">\s*<DefineConstants>\$\(DefineConstants\);STORE_BUILD</DefineConstants>", project);
        // The Store's package is checked for Velopack*.dll when it is made.
        Assert.Contains("Velopack*.dll", File.ReadAllText(Path.Combine(Source, "..", "..", "Pack-StoreMsix.ps1")));
    }

    [Fact]
    public void Purged_bloat_files_stay_absent()
    {
        foreach (var removed in new[]
        {
            "Upload/Win11ComboBox.cs",
            "Windows/Efs.cs",
            "Windows/Mirrors.cs",
            "Windows/ReinstallSettings.cs",
            "Sync/FolderSync.cs",
            "Sync/MirrorRunner.cs",
            "Sync/SubfolderBackend.cs",
            "Sync/SharedChangeFeed.cs",
            "Media/JellyfinLibrary.cs",
            "Media/StreamServer.cs",
            "Explorer/MediaStreamWindow.cs",
            "Crypto/CryptomatorFormat.cs",
            "Crypto/CryptomatorVaultCreator.cs",
            "Crypto/RecoveryKey.cs",
            "Crypto/VaultKeys.cs",
            "Vault/NativeVault.cs",
            "Vault/NativeVault.Directories.cs",
            "Vault/NativeVault.Reads.cs",
            "Vault/NativeVault.Search.cs",
            "Vault/NativeVaultBackend.cs",
            "Vault/DriveVaultStorage.cs",
            "Vault/HttpDemoVaultStorage.cs",
            "Upload/VaultUnlocking.cs"
        })
        {
            Assert.False(File.Exists(Path.Combine(Source, removed.Replace('/', Path.DirectorySeparatorChar))),
                $"{removed} must stay deleted (AGENTS.md §4)");
        }
        foreach (var removedRoot in new[] { "Pack-CryptDrive.ps1", ".github/workflows/release.yml", "dotnet-tools.json" })
        {
            Assert.False(File.Exists(Path.Combine(Source, "..", "..", removedRoot.Replace('/', Path.DirectorySeparatorChar))),
                $"{removedRoot} must stay deleted (Store-only distribution)");
        }
    }

    [Fact]
    public void Every_restore_audits_the_packages_and_the_program_says_who_makes_it()
    {
        var props = File.ReadAllText(Path.Combine(Source, "..", "Directory.Build.props"));
        Assert.Contains("<NuGetAudit>true</NuGetAudit>", props);
        Assert.Contains("<NuGetAuditMode>all</NuGetAuditMode>", props);
        Assert.Contains("<Product>PlainDrive</Product>", props);
        Assert.Contains("<Company>hinatamaxxx</Company>", props);
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(CryptDrive.Windows.AppUpdater).Assembly.Location);
        Assert.Equal("PlainDrive", info.ProductName);
        Assert.Equal("hinatamaxxx", info.CompanyName);
        Assert.Contains("hinatamaxxx", info.LegalCopyright);
    }

    [Fact]
    public void PassthroughDriveBackend_overrides_versioned_and_safe_empty_directory_IVaultBackend_methods()
    {
        var map = typeof(CryptDrive.Vault.PassthroughDriveBackend).GetInterfaceMap(typeof(CryptDrive.Vault.IVaultBackend));
        void AssertImplementedOnBackend(string methodName, Type[] parameterTypes)
        {
            var ifaceMethod = typeof(CryptDrive.Vault.IVaultBackend).GetMethod(methodName, parameterTypes);
            Assert.NotNull(ifaceMethod);
            var index = Array.IndexOf(map.InterfaceMethods, ifaceMethod);
            Assert.True(index >= 0, $"Interface method {methodName} not found in map.");
            Assert.Equal(typeof(CryptDrive.Vault.PassthroughDriveBackend), map.TargetMethods[index].DeclaringType);
        }

        AssertImplementedOnBackend(
            nameof(CryptDrive.Vault.IVaultBackend.DeleteEmptyDirectoryAsync),
            [typeof(string), typeof(CancellationToken)]);
        AssertImplementedOnBackend(
            nameof(CryptDrive.Vault.IVaultBackend.OpenReadAsync),
            [typeof(string), typeof(long), typeof(string), typeof(CancellationToken)]);
        AssertImplementedOnBackend(
            nameof(CryptDrive.Vault.IVaultBackend.PutVersionAsync),
            [typeof(string), typeof(Stream), typeof(CryptDrive.Vault.VaultEntry), typeof(DateTime?), typeof(CancellationToken)]);
    }

    [Fact]
    public void AiDrivenConfigAndProjectHygiene()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Source, "..", ".."));

        // 1. Common checks (both private dev repository and exported public snapshot tree)
        static string? UnconditionalProp(XDocument doc, string name) =>
            doc.Descendants()
                .Where(e => e.Name.LocalName == name
                    && e.Parent?.Name.LocalName == "PropertyGroup"
                    && e.Parent.Attribute("Condition") is null)
                .Select(e => e.Value.Trim())
                .LastOrDefault();

        static void AssertNotOverriddenFalse(XDocument doc, string name, string fileName)
        {
            var hasFalse = doc.Descendants()
                .Any(e => e.Name.LocalName == name
                    && e.Parent?.Name.LocalName == "PropertyGroup"
                    && string.Equals(e.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase));
            Assert.False(hasFalse, $"{fileName} must not override <{name}> to false.");
        }

        static bool HasWarningCode(string? list, string code) =>
            (list ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Contains(code, StringComparer.OrdinalIgnoreCase);

        var propsDoc = XDocument.Load(Path.Combine(repoRoot, "src", "Directory.Build.props"));
        Assert.Equal("true", UnconditionalProp(propsDoc, "TreatWarningsAsErrors"));
        Assert.Equal("true", UnconditionalProp(propsDoc, "Deterministic"));
        Assert.Equal("true", UnconditionalProp(propsDoc, "NuGetAudit"));
        Assert.Equal("all", UnconditionalProp(propsDoc, "NuGetAuditMode"));
        Assert.True(HasWarningCode(UnconditionalProp(propsDoc, "WarningsNotAsErrors"), "NU1900"),
            "src/Directory.Build.props must include NU1900 in WarningsNotAsErrors.");

        var appProjectDoc = XDocument.Load(Path.Combine(repoRoot, "src", "CryptDrive", "CryptDrive.csproj"));
        AssertNotOverriddenFalse(appProjectDoc, "TreatWarningsAsErrors", "src/CryptDrive/CryptDrive.csproj");
        AssertNotOverriddenFalse(appProjectDoc, "Deterministic", "src/CryptDrive/CryptDrive.csproj");
        AssertNotOverriddenFalse(appProjectDoc, "NuGetAudit", "src/CryptDrive/CryptDrive.csproj");

        var testProjectDoc = XDocument.Load(Path.Combine(repoRoot, "tests", "CryptDrive.Tests", "CryptDrive.Tests.csproj"));
        Assert.Equal("true", UnconditionalProp(testProjectDoc, "TreatWarningsAsErrors"));
        Assert.Equal("true", UnconditionalProp(testProjectDoc, "Deterministic"));
        Assert.True(HasWarningCode(UnconditionalProp(testProjectDoc, "WarningsNotAsErrors"), "NU1900"),
            "tests/CryptDrive.Tests/CryptDrive.Tests.csproj must include NU1900 in WarningsNotAsErrors.");
        AssertNotOverriddenFalse(testProjectDoc, "TreatWarningsAsErrors", "tests/CryptDrive.Tests/CryptDrive.Tests.csproj");
        AssertNotOverriddenFalse(testProjectDoc, "Deterministic", "tests/CryptDrive.Tests/CryptDrive.Tests.csproj");

        // 2. Private dev repository checks only (public snapshot omits specs/ and swaps AGENTS.md for docs/agent-setup-guide.md)
        if (!Directory.Exists(Path.Combine(repoRoot, "specs"))) return;

        var agentsPath = Path.Combine(repoRoot, "AGENTS.md");
        var claudePath = Path.Combine(repoRoot, "CLAUDE.md");
        var geminiPath = Path.Combine(repoRoot, "GEMINI.md");
        Assert.True(File.Exists(agentsPath), "AGENTS.md must exist at dev repository root.");
        Assert.True(File.Exists(claudePath), "CLAUDE.md must exist at dev repository root.");
        Assert.True(File.Exists(geminiPath), "GEMINI.md must exist at dev repository root.");

        var agentsLines = File.ReadAllLines(agentsPath);
        var claudeLines = File.ReadAllLines(claudePath);
        var geminiLines = File.ReadAllLines(geminiPath);
        Assert.True(agentsLines.Length <= 120, $"AGENTS.md must stay <= 120 lines (actual: {agentsLines.Length}).");
        Assert.True(claudeLines.Length <= 10, $"CLAUDE.md must stay <= 10 lines (actual: {claudeLines.Length}).");
        Assert.True(geminiLines.Length <= 10, $"GEMINI.md must stay <= 10 lines (actual: {geminiLines.Length}).");
        Assert.Equal("@AGENTS.md", File.ReadAllText(claudePath).Trim());
        Assert.Equal("@AGENTS.md", File.ReadAllText(geminiPath).Trim());

        var agentsText = File.ReadAllText(agentsPath);
        Assert.True(
            agentsText.Contains("code-atlas", StringComparison.OrdinalIgnoreCase)
            || agentsText.Contains("CodeAtlas", StringComparison.OrdinalIgnoreCase),
            "AGENTS.md must mandate code-atlas / CodeAtlas zero-exploration extraction.");
        Assert.Contains("DeterministicStateMachineFuzzTests", agentsText);

        var legacyTerms = new[]
        {
            "5外国語", "6言語", "BOOTH公開", @"C:\Claude", "CryptDrive-exp-dokan",
            "gpt-5.", "GPT-6.2", "Fable 5.1", "Test-TrialMode",
            "Win11ComboBox", "DriveRetirements", "ReplacementJournal"
        };
        var foundLegacy = legacyTerms
            .Where(term => agentsText.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.True(foundLegacy.Count == 0, "AGENTS.md contains retired legacy terms: " + string.Join(", ", foundLegacy));
    }

    [Fact]
    public void No_test_mode_branches_or_new_ForTesting_bloat()
    {
        Assert.NotEmpty(TestModeBranches("Upload/Sample.cs", WithoutComments("if (IsRunningInTest) return;")));
        Assert.Empty(TestModeBranches("Upload/Sample.cs", WithoutComments("var normal = AppSettings.Load();")));

        var files = ProductFiles();
        var branchViolations = files.SelectMany(f => TestModeBranches(f.File, f.Code)).ToList();
        Assert.True(branchViolations.Count == 0, "Test-mode branches found in src/CryptDrive:\n" + string.Join('\n', branchViolations));

        var rawCount = Directory.EnumerateFiles(Source, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Sum(path => Regex.Matches(File.ReadAllText(path), @"\b\w*ForTesting\b").Count);
        Assert.True(rawCount <= ForTestingRawRatchetCeiling,
            $"*ForTesting occurrences in src/CryptDrive increased above ratchet ceiling ({rawCount} > {ForTestingRawRatchetCeiling}). Do not add new *ForTesting hooks to production code.");
    }

    /// <summary>
    /// Authoritative 1:1 subsystem verification ledger mapping every C# source file under <c>src/CryptDrive</c>
    /// to the automated test file(s) verifying it (enforced with live declared-type reference verification).
    /// </summary>
    private static readonly Dictionary<string, string[]> SubsystemVerificationLedger = new(StringComparer.Ordinal)
    {
        ["AppBrand.cs"] = ["ArchitectureInvariantTests.cs", "DocsCodeTruthInvariantTests.cs"],
        ["Cancellation.cs"] = ["ArchitectureInvariantTests.cs", "ZeroGapModelCheckingAndDstTests.cs"],
        ["Crypto/DataProtection.cs"] = ["FullStackGuiAndGlueVerificationTests.cs"],
        ["Explorer/ExplorerPane.cs"] = ["DomainUiAndExplorerTests.cs", "UiVisualParityFormalTests.cs"],
        ["Explorer/PassthroughVaultFileSystem.cs"] = ["PlainDriveCoreTests.cs", "LeanFormalOptimizationRegressionTests.cs"],
        ["Explorer/ShellIcons.cs"] = ["DomainUiAndExplorerTests.cs"],
        ["Explorer/VaultExplorerWindow.cs"] = ["FullStackGuiAndGlueVerificationTests.cs", "UiVisualParityFormalTests.cs", "DomainUiAndExplorerTests.cs"],
        ["Explorer/VaultExplorerWindow.Menus.cs"] = ["DomainUiAndExplorerTests.cs", "FullStackGuiAndGlueVerificationTests.cs"],
        ["Explorer/VaultExplorerWindow.Operations.cs"] = ["DomainUiAndExplorerTests.cs", "UiVisualParityFormalTests.cs"],
        ["Explorer/VaultFileSystem.cs"] = ["DomainUiAndExplorerTests.cs", "DomainVfsAndSyncTests.cs"],
        ["Google/DriveApi.cs"] = ["PlainDriveCoreTests.cs", "DeterministicStateMachineFuzzTests.cs"],
        ["Google/GoogleAccount.cs"] = ["DomainAuthAndTransferTests.cs", "FullStackGuiAndGlueVerificationTests.cs"],
        ["Google/GoogleAccounts.cs"] = ["DomainAuthAndTransferTests.cs", "FullStackGuiAndGlueVerificationTests.cs"],
        ["Google/GoogleApiSetupGuide.cs"] = ["DomainAuthAndTransferTests.cs"],
        ["Google/GoogleAuth.cs"] = ["FullStackGuiAndGlueVerificationTests.cs", "SignInAndProtocolTests.cs"],
        ["Google/GoogleAuthPage.cs"] = ["FullStackGuiAndGlueVerificationTests.cs", "SignInAndProtocolTests.cs"],
        ["Google/GoogleDriveVaults.cs"] = ["DomainAuthAndTransferTests.cs", "PlainDriveCoreTests.cs"],
        ["Localization/Loc.cs"] = ["DomainLocalizationAndPackagingTests.cs", "UiVisualParityFormalTests.cs"],
        ["Localization/UiFonts.cs"] = ["DomainLocalizationAndPackagingTests.cs", "DomainUiAndExplorerTests.cs"],
        ["Program.cs"] = ["ArchitectureInvariantTests.cs", "DokanUsbDriveTests.cs"],
        ["Upload/ActivityFeed.cs"] = ["ConflictCopyLoopTests.cs", "DomainAuthAndTransferTests.cs"],
        ["Upload/AppSettings.cs"] = ["ArchitectureInvariantTests.cs", "DomainAuthAndTransferTests.cs"],
        ["Upload/AppTheme.cs"] = ["DomainUiAndExplorerTests.cs", "UiVisualParityFormalTests.cs"],
        ["Upload/CryptDriveWindow.Account.cs"] = ["WindowPagesTests.cs", "FullStackGuiAndGlueVerificationTests.cs"],
        ["Upload/CryptDriveWindow.cs"] = ["FullStackGuiAndGlueVerificationTests.cs", "UiVisualParityFormalTests.cs", "WindowPagesTests.cs"],
        ["Upload/CryptDriveWindow.Documents.cs"] = ["DocsCodeTruthInvariantTests.cs", "WindowPagesTests.cs"],
        ["Upload/CryptDriveWindow.Settings.cs"] = ["FullStackGuiAndGlueVerificationTests.cs", "WindowPagesTests.cs"],
        ["Upload/CryptDriveWindow.Store.cs"] = ["InAppSetupAndLicenseGateTests.cs", "StorePackageTests.cs"],
        ["Upload/CryptDriveWindow.Vaults.cs"] = ["DomainVfsAndSyncTests.cs", "WindowPagesTests.cs"],
        ["Upload/DemoVault.cs"] = ["InAppSetupAndLicenseGateTests.cs", "UiVisualParityFormalTests.cs"],
        ["Upload/Dialogs.cs"] = ["UiVisualParityFormalTests.cs", "DomainUiAndExplorerTests.cs"],
        ["Upload/DriveSpace.cs"] = ["DomainAuthAndTransferTests.cs", "StorePackageTests.cs"],
        ["Upload/FittedComboBox.cs"] = ["DomainUiAndExplorerTests.cs"],
        ["Upload/FreeSpaceChecks.cs"] = ["DomainVfsAndSyncTests.cs"],
        ["Upload/LocalCleanup.cs"] = ["ConflictCopyLoopTests.cs", "ArchitectureInvariantTests.cs"],
        ["Upload/ModernChrome.cs"] = ["DomainUiAndExplorerTests.cs"],
        ["Upload/NativeUnlock.cs"] = ["UiVisualParityFormalTests.cs", "InAppSetupAndLicenseGateTests.cs"],
        ["Upload/SecretBox.cs"] = ["DomainUiAndExplorerTests.cs"],
        ["Upload/SentContent.cs"] = ["DomainAuthAndTransferTests.cs"],
        ["Upload/TransferProgress.cs"] = ["DomainAuthAndTransferTests.cs", "DomainUiAndExplorerTests.cs"],
        ["Upload/TransferQueue.cs"] = ["DomainAuthAndTransferTests.cs", "FullStackGuiAndGlueVerificationTests.cs"],
        ["Upload/UploadChecks.cs"] = ["DomainAuthAndTransferTests.cs"],
        ["Upload/VaultAccounts.cs"] = ["DomainAuthAndTransferTests.cs", "DokanUsbDriveTests.cs"],
        ["Upload/VaultCloudStatus.cs"] = ["DokanUsbDriveTests.cs"],
        ["Upload/VaultProfile.cs"] = ["DomainVfsAndSyncTests.cs", "DokanUsbDriveTests.cs"],
        ["Upload/WindowIdentity.cs"] = ["DomainUiAndExplorerTests.cs", "ArchitectureInvariantTests.cs"],
        ["Vault/DriveBackendFactory.cs"] = ["DomainUiAndExplorerTests.cs", "DomainVfsAndSyncTests.cs"],
        ["Vault/DriveNameCodec.cs"] = ["PlainDriveCoreTests.cs", "LeanFormalOptimizationRegressionTests.cs"],
        ["Vault/InMemoryDemoDriveBackend.cs"] = ["PlainDriveCoreTests.cs", "DeterministicStateMachineFuzzTests.cs"],
        ["Vault/IVaultBackend.cs"] = ["ArchitectureInvariantTests.cs", "PlainDriveCoreTests.cs"],
        ["Vault/IVaultStorage.cs"] = ["ArchitectureInvariantTests.cs", "DomainVfsAndSyncTests.cs"],
        ["Vault/PassthroughDriveBackend.cs"] = ["PlainDriveCoreTests.cs", "ZeroGapModelCheckingAndDstTests.cs"],
        ["Vault/VaultModels.cs"] = ["PlainDriveCoreTests.cs", "DomainVfsAndSyncTests.cs"],
        ["Windows/AppIcon.cs"] = ["UiVisualParityFormalTests.cs", "PlainDriveIsolationAndUiTests.cs"],
        ["Windows/AppLog.cs"] = ["ArchitectureInvariantTests.cs", "PlainDriveIsolationAndUiTests.cs"],
        ["Windows/AppUpdater.cs"] = ["ArchitectureInvariantTests.cs", "StorePackageTests.cs"],
        ["Windows/CloudCallbackPath.cs"] = ["DomainVfsAndSyncTests.cs"],
        ["Windows/CloudFilesProvider.cs"] = ["ConflictCopyLoopTests.cs", "DomainVfsAndSyncTests.cs", "ZeroGapModelCheckingAndDstTests.cs"],
        ["Windows/CloudHydrationPolicy.cs"] = ["DomainVfsAndSyncTests.cs"],
        ["Windows/CloudSyncRules.cs"] = ["ConflictCopyLoopTests.cs", "LeanFormalOptimizationRegressionTests.cs"],
        ["Windows/DokanUsbDriveProvider.cs"] = ["DokanUsbDriveTests.cs", "ZeroGapModelCheckingAndDstTests.cs", "DeterministicStateMachineFuzzTests.cs"],
        ["Windows/DurableFile.cs"] = ["FullStackGuiAndGlueVerificationTests.cs", "ZeroGapModelCheckingAndDstTests.cs"],
        ["Windows/FileHandles.cs"] = ["ConflictCopyLoopTests.cs", "DomainVfsAndSyncTests.cs"],
        ["Windows/LockedExplorerFolder.cs"] = ["DomainVfsAndSyncTests.cs", "ConflictCopyLoopTests.cs"],
        ["Windows/MsixPackage.cs"] = ["StorePackageTests.cs", "DomainLocalizationAndPackagingTests.cs"],
        ["Windows/NativeTransferProgress.cs"] = ["DomainAuthAndTransferTests.cs", "DomainUiAndExplorerTests.cs"],
        ["Windows/PackageStartupTask.cs"] = ["StorePackageTests.cs"],
        ["Windows/PlaceholderCompatibility.cs"] = ["ConflictCopyLoopTests.cs"],
        ["Windows/ShellSyncRootRegistration.cs"] = ["DomainVfsAndSyncTests.cs", "ConflictCopyLoopTests.cs"],
        ["Windows/StartupRegistration.cs"] = ["DokanUsbDriveTests.cs", "ArchitectureInvariantTests.cs"],
        ["Windows/StoreLicense.cs"] = ["InAppSetupAndLicenseGateTests.cs", "StorePackageTests.cs"],
        ["Windows/StorePackageUpdater.cs"] = ["StorePackageTests.cs"],
        ["Windows/SyncRootManager.cs"] = ["DomainVfsAndSyncTests.cs"],
        ["Windows/SyncState.cs"] = ["LeanFormalOptimizationRegressionTests.cs", "ConflictCopyLoopTests.cs"],
        ["Windows/SystemPrograms.cs"] = ["ArchitectureInvariantTests.cs"],
        ["Windows/TransferPowerGuard.cs"] = ["DomainVfsAndSyncTests.cs"],
        ["Windows/TransferShutdownGuard.cs"] = ["DomainUiAndExplorerTests.cs", "DomainAuthAndTransferTests.cs"],
        ["Windows/TransferStatusWindow.cs"] = ["DomainUiAndExplorerTests.cs", "FullStackGuiAndGlueVerificationTests.cs"],
        ["Windows/TransientSyncFiles.cs"] = ["DomainVfsAndSyncTests.cs"],
        ["Windows/TrayApplication.cs"] = ["DomainVfsAndSyncTests.cs", "DomainUiAndExplorerTests.cs", "ArchitectureInvariantTests.cs"],
        ["Windows/TrayClicks.cs"] = ["FullStackGuiAndGlueVerificationTests.cs", "DomainUiAndExplorerTests.cs"],
        ["Windows/TrayFlyoutWindow.cs"] = ["DomainAuthAndTransferTests.cs", "DomainUiAndExplorerTests.cs"],
        ["Windows/UriProtocol.cs"] = ["SignInAndProtocolTests.cs", "PlainDriveIsolationAndUiTests.cs"],
        ["Windows/VaultFilesInUse.cs"] = ["DomainVfsAndSyncTests.cs", "DokanUsbDriveTests.cs"],
        ["Windows/WinRt.cs"] = ["StorePackageTests.cs"],
    };

    private static readonly Regex DeclaredTypeRegex = new(
        @"(?m)^\s*(?:public|internal)\s+(?:(?:static|sealed|abstract|partial|readonly|ref|unsafe)\s+)*(?:class|struct|record(?:\s+struct|\s+class)?|interface|enum)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.CultureInvariant);

    [Fact]
    public void Every_product_source_file_is_registered_in_the_subsystem_verification_ledger_with_type_refs()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Source, "..", ".."));
        var testsDir = Path.Combine(repoRoot, "tests", "CryptDrive.Tests");
        var productFiles = ProductFiles().ToDictionary(f => f.File, f => f.Code, StringComparer.Ordinal);
        var actualFiles = productFiles.Keys.ToHashSet(StringComparer.Ordinal);

        var unmapped = actualFiles.Where(f => !SubsystemVerificationLedger.ContainsKey(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
        Assert.True(unmapped.Count == 0, "Unmapped src/CryptDrive files in SubsystemVerificationLedger:\n" + string.Join('\n', unmapped));
        var stale = SubsystemVerificationLedger.Keys.Where(f => !actualFiles.Contains(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0, "Stale entries in SubsystemVerificationLedger:\n" + string.Join('\n', stale));

        var testCache = new Dictionary<string, string>(StringComparer.Ordinal);
        string ReadTest(string name) => testCache.TryGetValue(name, out var cached) ? cached
            : testCache[name] = WithoutComments(File.ReadAllText(Path.Combine(testsDir, name)));

        var errors = new List<string>();
        foreach (var (srcFile, testFiles) in SubsystemVerificationLedger)
        {
            Assert.NotEmpty(testFiles);
            var declaredTypes = DeclaredTypeRegex.Matches(productFiles[srcFile]).Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal).ToList();
            Assert.True(declaredTypes.Count > 0, $"{srcFile} declared no public/internal types.");
            var anyTypeReferenced = false;
            foreach (var testFile in testFiles)
            {
                var full = Path.Combine(testsDir, testFile);
                if (!File.Exists(full)) { errors.Add($"{srcFile} -> missing {testFile}"); continue; }
                var code = ReadTest(testFile);
                if (!Regex.IsMatch(code, @"\[\s*(Fact|Theory)\b"))
                    errors.Add($"{srcFile} -> {testFile} has no [Fact]/[Theory]");
                if (declaredTypes.Any(t => Regex.IsMatch(code, $@"\b{Regex.Escape(t)}\b")))
                    anyTypeReferenced = true;
            }
            if (!anyTypeReferenced)
                errors.Add($"{srcFile} ({string.Join(", ", declaredTypes)}) -> none of [{string.Join(", ", testFiles)}] references any declared type");
        }
        Assert.True(errors.Count == 0, "SubsystemVerificationLedger violations:\n" + string.Join('\n', errors));
    }

    internal static IReadOnlyList<string> SilentEarlyReturnSkipViolations(string file, string code)
    {
        if (file is "StoreScreenshots.cs" or "StoreShowcaseScreenshots.cs" or "WebsiteMediaGeneratorTests.cs")
            return [];
        var issues = new List<string>();
        var stripped = WithoutComments(code);
        var methodRegex = new Regex(@"\[\s*(?:Fact|Theory)\b[^\]]*\](?:\s*\[[^\]]*\])*\s*(?:public|internal)\s+(?:static\s+)?(?:async\s+)?(?:Task|void)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\([^)]*\)\s*\{", RegexOptions.CultureInvariant);
        foreach (Match m in methodRegex.Matches(stripped))
        {
            var methodName = m.Groups["name"].Value;
            var openBrace = m.Index + m.Length - 1;
            var depth = 0;
            var closeBrace = -1;
            for (var i = openBrace; i < stripped.Length; i++)
            {
                if (stripped[i] == '{') depth++;
                else if (stripped[i] == '}' && --depth == 0) { closeBrace = i; break; }
            }
            if (closeBrace < 0) continue;
            var body = stripped[(openBrace + 1)..closeBrace];
            var firstAssert = body.IndexOf("Assert.", StringComparison.Ordinal);
            var prefix = firstAssert >= 0 ? body[..firstAssert] : body;
            static bool InsideLambdaOrLocalFunc(string text, int offset)
            {
                var stack = new Stack<bool>();
                for (var i = 0; i < offset; i++)
                {
                    if (text[i] == '{')
                    {
                        var before = text[..i].TrimEnd();
                        var isFunc = before.EndsWith("=>", StringComparison.Ordinal)
                            || Regex.IsMatch(before, @"(?:^|[;{}])\s*(?:static\s+)?(?:async\s+)?[A-Za-z_][A-Za-z0-9_<>,\.\?\s]*\s+[A-Za-z_][A-Za-z0-9_]*\s*\([^()]*\)\s*$");
                        stack.Push(isFunc);
                    }
                    else if (text[i] == '}' && stack.Count > 0) stack.Pop();
                }
                return stack.Contains(true);
            }
            foreach (Match ret in Regex.Matches(prefix, @"\bif\s*\((?<cond>[^)]*)\)\s*(?:\{[^{}]*\breturn\s*;[^{}]*\}|\breturn\s*;)"))
            {
                if (InsideLambdaOrLocalFunc(prefix, ret.Index)) continue;
                var cond = ret.Groups["cond"].Value;
                var allowed =
                    (file == "DocsCodeTruthInvariantTests.cs" && cond.Contains("Directory.Exists(", StringComparison.Ordinal) && (body.Contains("\"specs\"", StringComparison.Ordinal) || methodName.Contains("PrivateRepository", StringComparison.Ordinal)))
                    || (file == "DokanUsbDriveTests.cs" && cond.Contains("DokanUsbDriveProvider.IsDriverInstalled", StringComparison.Ordinal))
                    || (file == "DomainUiAndExplorerTests.cs" && methodName == "Screen_captures_match_windows_11" && cond.Contains("folder", StringComparison.Ordinal))
                    || cond.Contains("PrivilegeNotHeld", StringComparison.Ordinal)
                    || cond.Contains("symlink", StringComparison.OrdinalIgnoreCase);
                if (!allowed)
                    issues.Add($"{file}:{LineOf(code, openBrace + 1 + ret.Index)} ({methodName}): silent early-return skip 'if ({cond.Trim()}) return;' before first Assert");
            }
        }
        return issues;
    }

    [Fact]
    public void Test_suite_contains_zero_skipped_tests()
    {
        Assert.NotEmpty(SkippedTestAttributes("SampleTests.cs", WithoutComments("[Fact(Skip = \"todo\")]\npublic void X() {}")));
        Assert.NotEmpty(SkippedTestAttributes("SampleTests.cs", WithoutComments("[Theory(DisplayName = \"a\", Skip = \"flaky\")]\npublic void Y() {}")));
        Assert.Empty(SkippedTestAttributes("SampleTests.cs", WithoutComments("[Fact]\npublic void Ok() { var checkSkip = true; }")));

        // Self-sabotage checks for silent early-return skip detector
        Assert.NotEmpty(SilentEarlyReturnSkipViolations("ConflictCopyLoopTests.cs", "[Fact]\npublic void Sneaky() { if (!WithCloudFiles) return; Assert.True(true); }"));
        Assert.NotEmpty(SilentEarlyReturnSkipViolations("SampleTests.cs", "[Fact]\npublic void EnvSkip() { if (Env == \"1\") return; Assert.True(true); }"));
        Assert.Empty(SilentEarlyReturnSkipViolations("SampleTests.cs", "[Fact]\npublic void Clean() { Assert.True(true); if (done) return; }"));

        var repoRoot = Path.GetFullPath(Path.Combine(Source, "..", ".."));
        var testsDir = Path.Combine(repoRoot, "tests", "CryptDrive.Tests");
        var testFiles = Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        var skipped = testFiles
            .SelectMany(path => SkippedTestAttributes(
                Path.GetRelativePath(testsDir, path).Replace('\\', '/'),
                WithoutComments(File.ReadAllText(path), blankStrings: true)))
            .ToList();
        Assert.True(skipped.Count == 0, "Skipped tests (Skip =) are forbidden in tests/CryptDrive.Tests:\n" + string.Join('\n', skipped));

        var earlySkips = testFiles
            .SelectMany(path => SilentEarlyReturnSkipViolations(
                Path.GetRelativePath(testsDir, path).Replace('\\', '/'),
                File.ReadAllText(path)))
            .ToList();
        Assert.True(earlySkips.Count == 0, "Silent early-return skips before first Assert are forbidden:\n" + string.Join('\n', earlySkips));
    }

    internal static IReadOnlyList<string> PublicVerificationViolations(
        string? verifyYml,
        string? verifyMd,
        string? syncScript,
        bool isExportedPublicTree,
        int formalLeanCount,
        bool hasGoldenVectors,
        bool hasTheoremStatements)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(verifyYml))
        {
            issues.Add("missing .github/workflows/verify.yml");
            return issues;
        }
        if (string.IsNullOrWhiteSpace(verifyMd))
            issues.Add("missing VERIFY.md");

        if (!Regex.IsMatch(verifyYml, @"permissions\s*:\s*\r?\n\s+contents\s*:\s*read\b"))
            issues.Add("verify.yml must enforce read-only 'permissions: contents: read'");
        if (Regex.IsMatch(verifyYml, @"(?i)(contents\s*:\s*write|gh\s+release|action-gh-release|upload-artifact|Pack-StoreMsix)"))
            issues.Add("verify.yml must never contain write permissions or release/artifact upload steps");
        if (Regex.IsMatch(verifyYml, @"actions/(checkout|setup-dotnet|upload-artifact|download-artifact|cache|github-script)@v[1-4]\b", RegexOptions.IgnoreCase))
            issues.Add("verify.yml must never reference deprecated Node 16/20 GitHub Action majors (@v1..@v4); use Node 24+ majors");
        if (!verifyYml.Contains("/warnaserror", StringComparison.Ordinal))
            issues.Add("verify.yml must enforce /warnaserror on dotnet build");
        var longpathsIdx = verifyYml.IndexOf("core.longpaths true", StringComparison.Ordinal);
        var checkoutIdx = verifyYml.IndexOf("actions/checkout@", StringComparison.Ordinal);
        if (longpathsIdx < 0 || checkoutIdx < 0 || longpathsIdx > checkoutIdx)
            issues.Add("verify.yml must configure 'core.longpaths true' BEFORE actions/checkout for 260+ char paths");
        if (verifyYml.Contains("hashFiles('formal/", StringComparison.Ordinal) || verifyYml.Contains("skipping standalone Lean", StringComparison.Ordinal))
            issues.Add("verify.yml must be Fail-Closed on formal/ proofs (conditional hashFiles/skip bypass is forbidden)");
        if (!verifyYml.Contains("MISSING_FORMAL_PROOFS", StringComparison.Ordinal) || !verifyYml.Contains("LEAN_KERNEL_AUDIT_PASS", StringComparison.Ordinal))
            issues.Add("verify.yml must execute Fail-Closed Lean 4.37.1 kernel audit (MISSING_FORMAL_PROOFS + LEAN_KERNEL_AUDIT_PASS)");
        if (!verifyYml.Contains("EmitGoldenVectors", StringComparison.Ordinal)
            || !verifyYml.Contains("GOLDEN_VECTORS_STALE", StringComparison.Ordinal)
            || !verifyYml.Contains("GOLDEN_VECTORS_PARITY_PASS", StringComparison.Ordinal))
            issues.Add("verify.yml must run live Lean EmitGoldenVectors parity check (GOLDEN_VECTORS_STALE + GOLDEN_VECTORS_PARITY_PASS)");
        if (Regex.IsMatch(verifyYml, @"if\s*\(\s*Test-Path[^\r\n]*golden-vectors\.json"))
            issues.Add("verify.yml must be Fail-Closed on formal/golden-vectors.json (optional if(Test-Path) bypass is forbidden)");
        if (!verifyYml.Contains("MISSING_PUBLIC_VERIFY_ASSET", StringComparison.Ordinal) || !verifyYml.Contains("AIFACTORY_GOLDEN_VECTORS", StringComparison.Ordinal))
            issues.Add("verify.yml must require formal/golden-vectors.json, formal/theorem-statements.json, and VERIFY.md");
        if (!verifyYml.Contains("dotnet test CryptDrive.slnx -c Release", StringComparison.Ordinal)
            || !verifyYml.Contains("RunConfiguration.TreatNoTestsAsError=true", StringComparison.Ordinal)
            || !verifyYml.Contains("-lt 800", StringComparison.Ordinal))
            issues.Add("verify.yml must run full Release dotnet test with RunConfiguration.TreatNoTestsAsError=true and enforce Passed >= 800, Failed == 0, Skipped == 0");

        foreach (var mandatorySuite in new[]
        {
            "LeanFormalOptimizationRegressionTests",
            "UiVisualParityFormalTests",
            "ZeroGapModelCheckingAndDstTests",
            "DeterministicStateMachineFuzzTests",
            "FullStackGuiAndGlueVerificationTests",
            "DomainVfsAndSyncTests",
            "ArchitectureInvariantTests",
            "DocsCodeTruthInvariantTests"
        })
        {
            if (verifyYml.Contains($"!~{mandatorySuite}", StringComparison.Ordinal) || verifyYml.Contains($"!={mandatorySuite}", StringComparison.Ordinal))
                issues.Add($"verify.yml must never filter out mandatory blind-spot suite '{mandatorySuite}'");
        }

        if (syncScript is not null)
        {
            if (!syncScript.Contains("ai-factory\\formal", StringComparison.Ordinal)
                || !syncScript.Contains("exportedLeanCount -lt 11", StringComparison.Ordinal)
                || !syncScript.Contains("formal\\golden-vectors.json", StringComparison.Ordinal)
                || !syncScript.Contains("gh run watch", StringComparison.Ordinal)
                || !syncScript.Contains("GOLDEN_VECTORS_PARITY_PASS", StringComparison.Ordinal)
                || !syncScript.Contains("LEAN_KERNEL_AUDIT_PASS", StringComparison.Ordinal)
                || !syncScript.Contains("select(.conclusion != \"success\")", StringComparison.Ordinal))
            {
                issues.Add("Sync-PublicRepository.ps1 must fail-closed on >=11 formal/*.lean + golden-vectors.json export and verify LEAN_KERNEL_AUDIT_PASS + GOLDEN_VECTORS_PARITY_PASS + CI steps");
            }
            var enableActionsIdx = syncScript.IndexOf("actions/permissions", StringComparison.Ordinal);
            var pushMainIdx = syncScript.IndexOf("push origin main", StringComparison.Ordinal);
            var watchCiIdx = syncScript.IndexOf("gh run watch", StringComparison.Ordinal);
            var pushTagIdx = syncScript.IndexOf("push origin \"refs/tags/$Tag\"", StringComparison.Ordinal);
            if (enableActionsIdx < 0 || pushMainIdx < 0 || enableActionsIdx > pushMainIdx)
                issues.Add("Sync-PublicRepository.ps1 must enable GitHub Actions permissions BEFORE 'push origin main'");
            if (watchCiIdx < 0 || pushTagIdx < 0 || watchCiIdx > pushTagIdx)
                issues.Add("Sync-PublicRepository.ps1 must verify Public CI (gh run watch) BEFORE creating/pushing the release tag");

            var checkRunsIdx = syncScript.IndexOf("check-runs/", StringComparison.Ordinal);
            var annotationsIdx = syncScript.IndexOf("/annotations", StringComparison.Ordinal);
            var logWarningIdx = syncScript.IndexOf("##[warning]", StringComparison.Ordinal);
            var deprecationIdx = syncScript.IndexOf("DeprecationWarning", StringComparison.Ordinal);
            var dependabotAlertsIdx = syncScript.IndexOf("dependabot/alerts?state=open", StringComparison.Ordinal);
            var secretAlertsIdx = syncScript.IndexOf("secret-scanning/alerts?state=open", StringComparison.Ordinal);
            if (checkRunsIdx < 0 || annotationsIdx < 0 || logWarningIdx < 0 || deprecationIdx < 0 || dependabotAlertsIdx < 0 || secretAlertsIdx < 0)
                issues.Add("Sync-PublicRepository.ps1 must enforce Fail-Closed zero-annotation (check-runs/*/annotations), zero-warning (##[warning] / DeprecationWarning), and zero open Dependabot/Secret-Scanning alert gates");
            else if (pushTagIdx >= 0 && (checkRunsIdx > pushTagIdx || annotationsIdx > pushTagIdx || logWarningIdx > pushTagIdx || deprecationIdx > pushTagIdx || dependabotAlertsIdx > pushTagIdx || secretAlertsIdx > pushTagIdx))
                issues.Add("Sync-PublicRepository.ps1 must execute zero-annotation, zero-warning, and zero open security alert gates BEFORE 'push origin \"refs/tags/$Tag\"'");
        }

        if (isExportedPublicTree)
        {
            if (formalLeanCount < 11)
                issues.Add($"exported public tree must bundle >= 11 formal/*.lean modules (found {formalLeanCount})");
            if (!hasGoldenVectors)
                issues.Add("exported public tree is missing formal/golden-vectors.json");
            if (!hasTheoremStatements)
                issues.Add("exported public tree is missing formal/theorem-statements.json");
        }

        return issues;
    }

    [Fact]
    public void Public_verification_kit_and_sync_pipeline_are_fail_closed()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Source, "..", ".."));
        var verifyYmlPath = Path.Combine(repoRoot, ".github", "workflows", "verify.yml");
        var verifyMdPath = Path.Combine(repoRoot, "VERIFY.md");
        var syncScriptPath = Path.Combine(repoRoot, "specs", "tools", "Sync-PublicRepository.ps1");
        var isPublicTree = !Directory.Exists(Path.Combine(repoRoot, "specs"));

        var verifyYml = File.Exists(verifyYmlPath) ? File.ReadAllText(verifyYmlPath) : null;
        var verifyMd = File.Exists(verifyMdPath) ? File.ReadAllText(verifyMdPath) : null;
        var syncScript = File.Exists(syncScriptPath) ? File.ReadAllText(syncScriptPath) : null;

        Assert.NotEmpty(PublicVerificationViolations(verifyYml?.Replace("core.longpaths true", ""), verifyMd, syncScript, false, 11, true, true));
        Assert.NotEmpty(PublicVerificationViolations((verifyYml ?? "") + "\nif: ${{ hashFiles('formal/VerifyAll.lean') != '' }}", verifyMd, syncScript, false, 11, true, true));
        Assert.NotEmpty(PublicVerificationViolations((verifyYml ?? "").Replace("actions/checkout@v7", "actions/checkout@v4"), verifyMd, syncScript, false, 11, true, true));
        Assert.NotEmpty(PublicVerificationViolations((verifyYml ?? "").Replace("/warnaserror", ""), verifyMd, syncScript, false, 11, true, true));
        Assert.NotEmpty(PublicVerificationViolations(verifyYml, verifyMd, syncScript, isExportedPublicTree: true, formalLeanCount: 0, hasGoldenVectors: false, hasTheoremStatements: false));
        var syncScriptWithoutAnnotationsGate = (syncScript
            ?? "ai-factory\\formal exportedLeanCount -lt 11 formal\\golden-vectors.json actions/permissions push origin main gh run watch LEAN_KERNEL_AUDIT_PASS GOLDEN_VECTORS_PARITY_PASS select(.conclusion != \"success\") ##[warning] DeprecationWarning dependabot/alerts?state=open secret-scanning/alerts?state=open push origin \"refs/tags/$Tag\"")
            .Replace("check-runs/", "")
            .Replace("/annotations", "");
        Assert.NotEmpty(PublicVerificationViolations(verifyYml, verifyMd, syncScriptWithoutAnnotationsGate, false, 11, true, true));
        if (syncScript is not null)
        {
            Assert.NotEmpty(PublicVerificationViolations(verifyYml, verifyMd, syncScript.Replace("##[warning]", ""), false, 11, true, true));
            Assert.NotEmpty(PublicVerificationViolations(verifyYml, verifyMd, syncScript.Replace("dependabot/alerts?state=open", ""), false, 11, true, true));
        }

        var formalDir = Path.Combine(repoRoot, "formal");
        var leanCount = Directory.Exists(formalDir) ? Directory.GetFiles(formalDir, "*.lean").Length : 0;
        var hasGolden = File.Exists(Path.Combine(formalDir, "golden-vectors.json"));
        var hasTheorems = File.Exists(Path.Combine(formalDir, "theorem-statements.json"));

        var violations = PublicVerificationViolations(verifyYml, verifyMd, syncScript, isPublicTree, leanCount, hasGolden, hasTheorems);
        Assert.True(violations.Count == 0, "Public verification Fail-Closed contract violations:\n" + string.Join('\n', violations));
    }
}
