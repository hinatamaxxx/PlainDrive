using System.Text;
using CryptDrive.Google;

namespace CryptDrive.Vault;

/// <summary>
/// A Google Drive child resolved into a deterministic, collision-free Windows display name bound to its immutable <see cref="DriveItem.Id"/>.
/// </summary>
public sealed record ResolvedDriveChild(
    DriveItem Item,
    string WindowsName,
    bool IsDisambiguated,
    bool IsGoogleDocShortcut,
    byte[]? ShortcutBytes,
    long ConfirmedAtTick = 0,
    bool ConfirmedByMutation = false);

/// <summary>
/// Bijective rclone-style filename codec between raw Google Drive names and valid Windows names,
/// plus Google Workspace web-only shortcut helpers, deterministic duplicate disambiguation, and path helpers.
/// </summary>
public static class DriveNameCodec
{
    /// <summary>Escape character (U+201B SINGLE HIGH-REVERSED-9 QUOTATION MARK) ensuring strict bijection.</summary>
    public const char Quote = '\u201B';

    public const string ShortcutMimeType = "application/vnd.google-apps.shortcut";
    public const string GoogleAppsMimePrefix = "application/vnd.google-apps.";
    public const int MaxDepth = 64;
    public const int MaxWindowsNameLength = 255;

    private const char FullwidthBackslash = '\uFF3C'; // ＼
    private const char FullwidthSlash = '\uFF0F';     // ／
    private const char FullwidthColon = '\uFF1A';     // ：
    private const char FullwidthAsterisk = '\uFF0A';  // ＊
    private const char FullwidthQuestion = '\uFF1F';  // ？
    private const char FullwidthQuote = '\uFF02';     // ＂
    private const char FullwidthLess = '\uFF1C';      // ＜
    private const char FullwidthGreater = '\uFF1E';   // ＞
    private const char FullwidthPipe = '\uFF5C';      // ｜
    private const char FullwidthDot = '\uFF0E';       // ．
    private const char SymbolSpace = '\u2420';        // ␠
    private const char SymbolDelete = '\u2421';       // ␡

    internal const string AsideMark = ".plaindrive-aside-";

    /// <summary>
    /// Converts a raw Google Drive name into a valid Windows filename.
    /// Strictly bijective: <c>ToDriveName(ToWindowsName(s)) == s</c> holds for all non-empty strings.
    /// </summary>
    public static string ToWindowsName(string driveName)
    {
        ArgumentNullException.ThrowIfNull(driveName);
        if (driveName.Length == 0) return "";

        var sb = new StringBuilder(driveName.Length + 4);
        var lastIndex = driveName.Length - 1;
        for (var i = 0; i < driveName.Length; i++)
        {
            var c = driveName[i];
            if (IsEscapedInvisibleControl(c))
            {
                sb.Append(Quote).Append('u').Append(((int)c).ToString("X4"));
                continue;
            }
            if (TryMapForbiddenChar(c, out var mapped))
            {
                sb.Append(mapped);
            }
            else if (c == Quote)
            {
                sb.Append(Quote).Append(Quote);
            }
            else if (IsEverywhereTargetChar(c))
            {
                sb.Append(Quote).Append(c);
            }
            else if (i == lastIndex && c == '.')
            {
                sb.Append(FullwidthDot);
            }
            else if (i == lastIndex && c == ' ')
            {
                sb.Append(SymbolSpace);
            }
            else if (i == lastIndex && (c == FullwidthDot || c == SymbolSpace))
            {
                sb.Append(Quote).Append(c);
            }
            else
            {
                sb.Append(c);
            }
        }

        var encoded = sb.ToString();
        if (IsReservedDeviceName(encoded))
            return Quote + encoded;

        return encoded;
    }

    /// <summary>
    /// Inverse of <see cref="ToWindowsName"/>: converts a Windows display name back to its raw Google Drive name.
    /// For any valid unescaped Windows filename without <see cref="Quote"/>, <c>ToWindowsName(ToDriveName(win)) == win</c>.
    /// </summary>
    public static string ToDriveName(string windowsName)
    {
        ArgumentNullException.ThrowIfNull(windowsName);
        if (windowsName.Length == 0) return "";

        var start = 0;
        // Every literal leading Quote in a Drive name becomes an EVEN run of Quotes (2k >= 2).
        // Only a genuine reserved Windows device name receives a single leading Quote before an ASCII letter.
        if (windowsName.Length > 1
            && windowsName[0] == Quote
            && windowsName[1] != Quote
            && IsReservedDeviceName(windowsName.AsSpan(1)))
        {
            start = 1;
        }

        var sb = new StringBuilder(windowsName.Length - start);
        var lastIndex = windowsName.Length - 1;
        for (var i = start; i < windowsName.Length; i++)
        {
            var c = windowsName[i];
            if (c == Quote && i + 1 < windowsName.Length)
            {
                var next = windowsName[i + 1];
                if (next == 'u'
                    && TryParseUpperHex4(windowsName, i + 2, out var ctl)
                    && IsEscapedInvisibleControl(ctl))
                {
                    sb.Append(ctl);
                    i += 5;
                    continue;
                }
                if (next == Quote || IsEverywhereTargetChar(next)
                    || (i + 1 == lastIndex && (next == FullwidthDot || next == SymbolSpace)))
                {
                    sb.Append(next);
                    i++;
                    continue;
                }
            }

            if (TryUnmapTargetChar(c, out var original))
            {
                sb.Append(original);
            }
            else if (i == lastIndex && c == FullwidthDot)
            {
                sb.Append('.');
            }
            else if (i == lastIndex && c == SymbolSpace)
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Returns true when <paramref name="windowsName"/> is a canonical round-trip Windows name
    /// (i.e. <c>ToWindowsName(ToDriveName(nfc)) == nfc</c>, rejecting lone unescaped <see cref="Quote"/> or forbidden characters).
    /// </summary>
    public static bool IsCanonicalWindowsName(string windowsName)
    {
        if (string.IsNullOrEmpty(windowsName)) return false;
        var nfc = windowsName.IsNormalized(NormalizationForm.FormC)
            ? windowsName
            : windowsName.Normalize(NormalizationForm.FormC);
        return string.Equals(ToWindowsName(ToDriveName(nfc)), nfc, StringComparison.Ordinal);
    }

    private static bool TryMapForbiddenChar(char c, out char mapped)
    {
        switch (c)
        {
            case '\\': mapped = FullwidthBackslash; return true;
            case '/': mapped = FullwidthSlash; return true;
            case ':': mapped = FullwidthColon; return true;
            case '*': mapped = FullwidthAsterisk; return true;
            case '?': mapped = FullwidthQuestion; return true;
            case '"': mapped = FullwidthQuote; return true;
            case '<': mapped = FullwidthLess; return true;
            case '>': mapped = FullwidthGreater; return true;
            case '|': mapped = FullwidthPipe; return true;
            case '\u007F': mapped = SymbolDelete; return true;
            default:
                if (c <= '\u001F')
                {
                    mapped = (char)(0x2400 + c);
                    return true;
                }
                mapped = default;
                return false;
        }
    }

    private static bool TryUnmapTargetChar(char c, out char original)
    {
        switch (c)
        {
            case FullwidthBackslash: original = '\\'; return true;
            case FullwidthSlash: original = '/'; return true;
            case FullwidthColon: original = ':'; return true;
            case FullwidthAsterisk: original = '*'; return true;
            case FullwidthQuestion: original = '?'; return true;
            case FullwidthQuote: original = '"'; return true;
            case FullwidthLess: original = '<'; return true;
            case FullwidthGreater: original = '>'; return true;
            case FullwidthPipe: original = '|'; return true;
            case SymbolDelete: original = '\u007F'; return true;
            default:
                if (c is >= '\u2400' and <= '\u241F')
                {
                    original = (char)(c - 0x2400);
                    return true;
                }
                original = default;
                return false;
        }
    }

    private static bool IsEverywhereTargetChar(char c) =>
        c is FullwidthBackslash or FullwidthSlash or FullwidthColon or FullwidthAsterisk
            or FullwidthQuestion or FullwidthQuote or FullwidthLess or FullwidthGreater
            or FullwidthPipe or SymbolDelete
        || c is >= '\u2400' and <= '\u241F';

    private static bool IsEscapedInvisibleControl(char c) =>
        c is >= '\u0080' and <= '\u009F' || IsBidiControl(c);

    private static bool TryParseUpperHex4(string value, int start, out char decoded)
    {
        if (start + 4 > value.Length)
        {
            decoded = default;
            return false;
        }
        var acc = 0;
        for (var j = 0; j < 4; j++)
        {
            var h = value[start + j];
            int nibble;
            if (h is >= '0' and <= '9') nibble = h - '0';
            else if (h is >= 'A' and <= 'F') nibble = 10 + (h - 'A');
            else
            {
                decoded = default;
                return false;
            }
            acc = (acc << 4) | nibble;
        }
        decoded = (char)acc;
        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="name"/> is a Windows reserved device name (case-insensitive, alone or before the first dot):
    /// CON, PRN, AUX, NUL, CONIN$, CONOUT$, COM1..COM9, LPT1..LPT9, COM¹..COM³, LPT¹..LPT³.
    /// </summary>
    public static bool IsReservedDeviceName(string name) => IsReservedDeviceName(name.AsSpan());

    public static bool IsReservedDeviceName(ReadOnlySpan<char> name)
    {
        if (name.Length == 0) return false;
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(" .");
        if (stem.Length is 3 or 6 or 7)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase);
        }
        if (stem.Length == 4
            && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase)
                || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)))
        {
            return stem[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3';
        }
        return false;
    }

    /// <summary>True when <paramref name="mimeType"/> is a Google Drive shortcut item.</summary>
    public static bool IsGoogleShortcut(string? mimeType) =>
        string.Equals(mimeType, ShortcutMimeType, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="mimeType"/> is a Google Workspace web-only document (Docs, Sheets, Slides, etc., excluding folders and shortcuts).</summary>
    public static bool IsGoogleWorkspaceDoc(string? mimeType) =>
        mimeType is { Length: > 0 }
        && mimeType.StartsWith(GoogleAppsMimePrefix, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(mimeType, DriveApi.FolderType, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(mimeType, ShortcutMimeType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns a validated HTTPS URL for an Internet Shortcut, falling back to Drive's file open URL when unsafe or absent.</summary>
    public static string SafeShortcutUrl(string fileId, string? webViewLink)
    {
        if (!string.IsNullOrWhiteSpace(webViewLink))
        {
            var trimmed = webViewLink.Trim();
            if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !ContainsControlOrLineBreak(trimmed)
                && Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
        }
        return "https://drive.google.com/open?id=" + Uri.EscapeDataString(fileId);
    }

    private static bool ContainsControlOrLineBreak(string value)
    {
        foreach (var c in value)
            if (c is '\r' or '\n' || char.IsControl(c)) return true;
        return false;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Builds UTF-8 bytes of a Windows <c>.url</c> Internet Shortcut pointing to <paramref name="fileId"/>.</summary>
    public static byte[] BuildInternetShortcutBytes(string fileId, string? webViewLink) =>
        Encoding.UTF8.GetBytes("[InternetShortcut]\r\nURL=" + SafeShortcutUrl(fileId, webViewLink) + "\r\n");

    /// <summary>
    /// Returns true when <paramref name="pathOrName"/> refers to a Windows Internet Shortcut (<c>.url</c>),
    /// including NTFS Alternate Data Stream suffixes (e.g. <c>evil.url::$DATA</c>, <c>evil.url:stream</c>)
    /// and trailing Windows-normalized dots/spaces (e.g. <c>evil.url .</c>).
    /// </summary>
    public static bool IsInternetShortcutPath(string? pathOrName)
    {
        if (string.IsNullOrEmpty(pathOrName)) return false;
        var leaf = ExtractLeafSpan(pathOrName);
        if (leaf.IsEmpty) return false;
        var colon = leaf.IndexOf(':');
        var baseName = colon < 0 ? leaf : leaf[..colon];
        var stem = baseName.TrimEnd(" .");
        return stem.EndsWith(".url", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when the filename segment of <paramref name="pathOrName"/> carries an NTFS Alternate Data Stream suffix
    /// (a <c>':'</c> after stripping any leading drive specifier such as <c>C:</c>).
    /// </summary>
    public static bool HasAlternateDataStream(string? pathOrName)
    {
        if (string.IsNullOrEmpty(pathOrName)) return false;
        return ExtractLeafSpan(pathOrName).Contains(':');
    }

    private static ReadOnlySpan<char> ExtractLeafSpan(string pathOrName)
    {
        var span = pathOrName.AsSpan();
        var lastSep = span.LastIndexOfAny('/', '\\');
        var leaf = lastSep < 0 ? span : span[(lastSep + 1)..];
        if (lastSep < 0 && leaf.Length >= 2 && char.IsAsciiLetter(leaf[0]) && leaf[1] == ':')
            leaf = leaf[2..];
        return leaf;
    }

    /// <summary>
    /// Decodes raw <c>.url</c> file bytes (strict UTF-8 with optional BOM, falling back to system ANSI / Shift-JIS on invalid UTF-8)
    /// and extracts a validated <c>https://</c> URL, or returns null.
    /// </summary>
    public static string? TryParseInternetShortcutHttpsUrl(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return null;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        if (bytes.IsEmpty) return null;

        string content;
        try
        {
            content = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            content = Encoding.GetEncoding(0).GetString(bytes);
        }
        return TryParseInternetShortcutHttpsUrl(content);
    }

    /// <summary>Extracts a validated HTTPS URL from a Windows <c>.url</c> Internet Shortcut file; returns null for non-HTTPS, duplicate URL=, embedded userinfo, replacement chars, or malformed input.</summary>
    public static string? TryParseInternetShortcutHttpsUrl(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var inSection = false;
        string? foundUrl = null;
        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed[0] == '[' && trimmed[^1] == ']')
            {
                inSection = trimmed[1..^1].Trim().Equals("InternetShortcut", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSection) continue;
            var equals = rawLine.IndexOf('=');
            if (equals <= 0) continue;
            if (!rawLine[..equals].Trim().Equals("URL", StringComparison.OrdinalIgnoreCase)) continue;
            var rawValue = rawLine[(equals + 1)..];
            if (ContainsControlOrLineBreak(rawValue)) return null;
            var candidate = rawValue.Trim();
            if (candidate.Length == 0 || foundUrl is not null) return null;
            foundUrl = candidate;
        }
        if (foundUrl is null || foundUrl.Contains('\uFFFD')) return null;
        if (!foundUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        if (!Uri.TryCreate(foundUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.IsUnc
            || uri.Host.Length == 0
            || !string.IsNullOrEmpty(uri.UserInfo))
            return null;
        return uri.AbsoluteUri;
    }

    /// <summary>Removes one trailing Unicode scalar value without ever splitting a UTF-16 surrogate pair.</summary>
    private static string TrimOneScalarEnd(string value)
    {
        if (value.Length == 0) return "";
        if (value.Length >= 2 && char.IsLowSurrogate(value[^1]) && char.IsHighSurrogate(value[^2]))
            return value[..^2];
        return value[..^1];
    }

    /// <summary>Slices <paramref name="value"/> to at most <paramref name="maxLength"/> UTF-16 code units without splitting a surrogate pair.</summary>
    private static string SliceScalarsMaxLength(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        if (maxLength <= 0) return "";
        if (char.IsHighSurrogate(value[maxLength - 1]))
            maxLength--;
        return value[..maxLength];
    }

    private static string EncodeNormalized(string raw, string literalTail)
    {
        var encoded = ToWindowsName(raw);
        if (!encoded.IsNormalized(NormalizationForm.FormC))
            encoded = encoded.Normalize(NormalizationForm.FormC);
        return literalTail.Length == 0 ? encoded : encoded + literalTail;
    }

    /// <summary>
    /// Encodes <paramref name="rawStem"/> + <paramref name="suffix"/> + <paramref name="rawExt"/> (+ <paramref name="literalTail"/>)
    /// via <see cref="ToWindowsName"/> + NFC, iteratively trimming whole Unicode scalar values from <paramref name="rawStem"/>
    /// (and overlong <paramref name="rawExt"/> if <paramref name="rawStem"/> is exhausted) so the result is always
    /// <c>&lt;= MaxWindowsNameLength</c> UTF-16 code units and <see cref="IsSafeName"/> holds.
    /// </summary>
    private static string FitEncodedName(string rawStem, string suffix, string rawExt, string literalTail)
    {
        var full = EncodeNormalized(rawStem + suffix + rawExt, literalTail);
        if (full.Length <= MaxWindowsNameLength && IsSafeName(full))
            return full;

        var stem = SliceScalarsMaxLength(rawStem, MaxWindowsNameLength * 2);
        var ext = SliceScalarsMaxLength(rawExt, MaxWindowsNameLength * 2);

        while (true)
        {
            var raw = stem.Length > 0 ? stem + suffix + ext : suffix.TrimStart() + ext;
            var candidate = EncodeNormalized(raw, literalTail);
            if (candidate.Length <= MaxWindowsNameLength && IsSafeName(candidate))
                return candidate;
            if (stem.Length == 0) break;
            stem = TrimOneScalarEnd(stem);
        }

        while (ext.Length > 0)
        {
            ext = TrimOneScalarEnd(ext);
            if (ext == ".") ext = "";
            var candidate = EncodeNormalized(suffix.TrimStart() + ext, literalTail);
            if (candidate.Length <= MaxWindowsNameLength && IsSafeName(candidate))
                return candidate;
        }

        var trimmedSuffix = suffix.TrimStart();
        while (trimmedSuffix.Length > 0)
        {
            var candidate = EncodeNormalized(trimmedSuffix, literalTail);
            if (candidate.Length <= MaxWindowsNameLength && IsSafeName(candidate))
                return candidate;
            trimmedSuffix = trimmedSuffix.Length >= 2 && char.IsHighSurrogate(trimmedSuffix[0]) && char.IsLowSurrogate(trimmedSuffix[1])
                ? trimmedSuffix[2..]
                : trimmedSuffix[1..];
        }

        return literalTail.Length > 0 ? "item" + literalTail : "item";
    }

    /// <summary>
    /// Appends <paramref name="suffix"/> before the filename extension on the underlying raw Drive name
    /// and re-encodes via <see cref="ToWindowsName"/> + NFC so position-dependent escapes stay canonical,
    /// clamping the output to <see cref="MaxWindowsNameLength"/> UTF-16 code units on whole Unicode scalar boundaries.
    /// </summary>
    public static string AppendSuffixBeforeExtension(string windowsName, string suffix, bool isFolder = false)
    {
        ArgumentNullException.ThrowIfNull(windowsName);
        ArgumentNullException.ThrowIfNull(suffix);

        if (!isFolder
            && windowsName.EndsWith(".url", StringComparison.OrdinalIgnoreCase)
            && windowsName.Length > 4
            && !IsCanonicalWindowsName(windowsName))
        {
            var rawDocStem = ToDriveName(windowsName[..^4]);
            return FitEncodedName(rawDocStem, suffix, "", windowsName[^4..]);
        }

        var raw = ToDriveName(windowsName);
        string rawStem, rawExt;
        if (!isFolder && raw.LastIndexOf('.') is var dot and > 0)
        {
            rawStem = raw[..dot];
            rawExt = raw[dot..];
        }
        else
        {
            rawStem = raw;
            rawExt = "";
        }
        return FitEncodedName(rawStem, suffix, rawExt, "");
    }

    /// <summary>
    /// Resolves raw Google Drive siblings in one directory into deterministic, unique (case-insensitive) Windows display names.
    /// When <paramref name="pinnedNamesByFileId"/> supplies an existing session-pinned display name for an item whose raw
    /// Drive name has not changed, that pinned name is preserved (preventing mid-session promotion during Vim/Office
    /// rename-save). Otherwise earliest item by <c>(CreatedUtc, Id)</c> keeps the clean base name and collisions receive <c> (~&lt;idPrefix&gt;)</c>.
    /// </summary>
    public static IReadOnlyList<ResolvedDriveChild> ResolveDirectoryItems(
        IReadOnlyList<DriveItem> rawItems,
        bool showGoogleDocsShortcuts,
        IReadOnlyDictionary<string, string>? pinnedNamesByFileId = null)
    {
        ArgumentNullException.ThrowIfNull(rawItems);
        if (rawItems.Count == 0) return [];

        var entries = new List<(DriveItem Item, string BaseName, bool IsDocShortcut, byte[]? ShortcutBytes, string? PinnedName)>(rawItems.Count);
        foreach (var item in rawItems)
        {
            if (item.Trashed) continue;
            if (IsGoogleShortcut(item.MimeType)) continue;

            var isDocShortcut = !item.IsFolder && IsGoogleWorkspaceDoc(item.MimeType);
            if (isDocShortcut && !showGoogleDocsShortcuts) continue;

            var rawBase = string.IsNullOrEmpty(item.Name)
                ? "Untitled_" + item.Id[..Math.Min(8, item.Id.Length)]
                : ToWindowsName(item.Name);
            if (!rawBase.IsNormalized(NormalizationForm.FormC))
                rawBase = rawBase.Normalize(NormalizationForm.FormC);
            var baseWindowsName = isDocShortcut ? rawBase + ".url" : rawBase;
            var shortcutBytes = isDocShortcut ? BuildInternetShortcutBytes(item.Id, item.WebViewLink) : null;

            string? pinnedName = null;
            if (pinnedNamesByFileId is not null
                && pinnedNamesByFileId.TryGetValue(item.Id, out var rawPinned)
                && !string.IsNullOrEmpty(rawPinned))
            {
                pinnedName = rawPinned.IsNormalized(NormalizationForm.FormC)
                    ? rawPinned
                    : rawPinned.Normalize(NormalizationForm.FormC);
            }

            entries.Add((item, baseWindowsName, isDocShortcut, shortcutBytes, pinnedName));
        }

        if (entries.Count == 0) return [];

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolved = new List<ResolvedDriveChild>(entries.Count);
        var unpinnedGroups = new Dictionary<string, List<(DriveItem Item, string BaseName, bool IsDocShortcut, byte[]? ShortcutBytes)>>(StringComparer.OrdinalIgnoreCase);

        // Pass 0: honor session-pinned display names first in deterministic (CreatedUtc, Id) order so a disambiguated
        // sibling never auto-promotes into a vacated base name mid-session (e.g. Vim/Office rename-save).
        foreach (var entry in entries
            .Where(static e => e.PinnedName is not null)
            .OrderBy(static e => e.Item.CreatedUtc ?? DateTime.MinValue)
            .ThenBy(static e => e.Item.Id, StringComparer.Ordinal))
        {
            if (entry.PinnedName!.Length <= MaxWindowsNameLength
                && IsSafeName(entry.PinnedName!)
                && usedNames.Add(entry.PinnedName!))
            {
                var isDisambiguated = !string.Equals(entry.PinnedName!, entry.BaseName, StringComparison.OrdinalIgnoreCase);
                resolved.Add(new ResolvedDriveChild(entry.Item, entry.PinnedName!, isDisambiguated, entry.IsDocShortcut, entry.ShortcutBytes));
            }
            else
            {
                if (!unpinnedGroups.TryGetValue(entry.BaseName, out var list))
                {
                    list = [];
                    unpinnedGroups[entry.BaseName] = list;
                }
                list.Add((entry.Item, entry.BaseName, entry.IsDocShortcut, entry.ShortcutBytes));
            }
        }

        foreach (var entry in entries.Where(static e => e.PinnedName is null))
        {
            if (!unpinnedGroups.TryGetValue(entry.BaseName, out var list))
            {
                list = [];
                unpinnedGroups[entry.BaseName] = list;
            }
            list.Add((entry.Item, entry.BaseName, entry.IsDocShortcut, entry.ShortcutBytes));
        }

        var orderedGroups = unpinnedGroups
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value
                .OrderBy(entry => entry.Item.CreatedUtc ?? DateTime.MinValue)
                .ThenBy(entry => entry.Item.Id, StringComparer.Ordinal)
                .ToList())
            .ToList();

        var needDisambiguation = new List<(DriveItem Item, string BaseName, bool IsDocShortcut, byte[]? ShortcutBytes)>();

        // Pass 1: assign earliest unpinned item of each group its clean base name if valid (<= 255 chars) and still unoccupied.
        // Any overlong encoded name (> 255 chars, even a single non-duplicate item) is routed into Pass 2's pinned (~id) alias path.
        foreach (var group in orderedGroups)
        {
            var startDisambig = 0;
            var first = group[0];
            if (first.BaseName.Length <= MaxWindowsNameLength
                && IsSafeName(first.BaseName)
                && usedNames.Add(first.BaseName))
            {
                resolved.Add(new ResolvedDriveChild(first.Item, first.BaseName, IsDisambiguated: false, first.IsDocShortcut, first.ShortcutBytes));
                startDisambig = 1;
            }
            for (var i = startDisambig; i < group.Count; i++)
                needDisambiguation.Add(group[i]);
        }

        // Pass 2: disambiguate remaining colliding or overlong items deterministically against all occupied names,
        // reserving exact suffix + extension space and trimming whole Unicode scalar values so every entry is <= 255 chars.
        foreach (var entry in needDisambiguation)
        {
            var rawDriveName = string.IsNullOrEmpty(entry.Item.Name)
                ? "Untitled_" + entry.Item.Id[..Math.Min(8, entry.Item.Id.Length)]
                : entry.Item.Name;
            string rawStem, rawExt;
            if (!entry.Item.IsFolder && !entry.IsDocShortcut && rawDriveName.LastIndexOf('.') is var dot and > 0)
            {
                rawStem = rawDriveName[..dot];
                rawExt = rawDriveName[dot..];
            }
            else
            {
                rawStem = rawDriveName;
                rawExt = "";
            }

            var literalTail = entry.IsDocShortcut ? ".url" : "";
            var id = entry.Item.Id;
            var maxIdLen = Math.Min(id.Length, 128);
            var prefixLen = Math.Min(8, maxIdLen);
            string candidate;
            while (true)
            {
                candidate = FitEncodedName(rawStem, $" (~{id[..prefixLen]})", rawExt, literalTail);
                if (usedNames.Add(candidate)) break;
                if (prefixLen < maxIdLen)
                {
                    prefixLen++;
                    continue;
                }
                var counter = 2;
                while (true)
                {
                    candidate = FitEncodedName(rawStem, $" (~{id[..maxIdLen]}-{counter})", rawExt, literalTail);
                    if (usedNames.Add(candidate)) break;
                    counter++;
                }
                break;
            }

            resolved.Add(new ResolvedDriveChild(entry.Item, candidate, IsDisambiguated: true, entry.IsDocShortcut, entry.ShortcutBytes));
        }

        resolved.Sort((a, b) =>
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.WindowsName, b.WindowsName);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Item.Id, b.Item.Id);
        });
        return resolved;
    }

    // ---------------------------------------------------------------- Path & Safety Helpers

    /// <summary>
    /// Normalizes a virtual drive path to '/'-separated NFC form without leading/trailing slashes ("" is root).
    /// Treats "." as "" and rejects ".." traversal segments and fully qualified OS paths.
    /// </summary>
    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (Path.IsPathFullyQualified(path))
            throw new ArgumentException("Rooted or fully qualified paths are not allowed.", nameof(path));

        var replaced = path.Replace('\\', '/').Trim('/');
        if (replaced.Length == 0 || replaced == ".") return "";

        var normalized = replaced.IsNormalized(NormalizationForm.FormC)
            ? replaced
            : replaced.Normalize(NormalizationForm.FormC);

        var rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(rawSegments.Length);
        foreach (var segment in rawSegments)
        {
            if (segment == "..")
                throw new ArgumentException("Path traversal ('..') is not allowed.", nameof(path));
            if (segment == ".") continue;
            clean.Add(segment);
        }

        return clean.Count == 0 ? "" : string.Join('/', clean);
    }

    /// <summary>Parent directory of a normalized path ("" for top-level entries and root).</summary>
    public static string ParentPath(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath)) return "";
        var slash = normalizedPath.LastIndexOf('/');
        return slash < 0 ? "" : normalizedPath[..slash];
    }

    /// <summary>Leaf name of a normalized path ("" for root).</summary>
    public static string LeafName(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath)) return "";
        var slash = normalizedPath.LastIndexOf('/');
        return slash < 0 ? normalizedPath : normalizedPath[(slash + 1)..];
    }

    /// <summary>Combines a parent path and a child segment into a normalized path.</summary>
    public static string CombinePath(string parent, string name)
    {
        var normalizedParent = NormalizePath(parent);
        if (string.IsNullOrEmpty(name)) return normalizedParent;
        var normalizedName = name.IsNormalized(NormalizationForm.FormC) ? name : name.Normalize(NormalizationForm.FormC);
        return normalizedParent.Length == 0 ? normalizedName : normalizedParent + "/" + normalizedName;
    }

    /// <summary>True when <paramref name="candidate"/> is strictly inside <paramref name="folder"/> (case-insensitive).</summary>
    public static bool IsInside(string candidate, string folder) =>
        folder.Length > 0
        && candidate.Length > folder.Length + 1
        && candidate[folder.Length] == '/'
        && candidate.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="name"/> is a safe single Windows filename (&lt;= 255 UTF-16 code units, no separators, forbidden chars, controls, bidi controls, or reserved device names).</summary>
    public static bool IsSafeName(string name)
    {
        if (name.Length == 0 || name.Length > MaxWindowsNameLength || name is "." or ".." || name[^1] is '.' or ' ') return false;
        foreach (var c in name)
            if (c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) || IsBidiControl(c))
                return false;
        return !IsReservedDeviceName(name);
    }

    /// <summary>Bidirectional formatting controls that can spoof filename extensions (e.g. RLO U+202E).</summary>
    public static bool IsBidiControl(char c) =>
        c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\u061C';

    /// <summary>Generates a unique temporary aside name for safe rename/replace staging, clamped to <see cref="MaxWindowsNameLength"/> on whole Unicode scalar boundaries.</summary>
    public static string MakeAsideName(string name, DateTime utcNow)
    {
        var raw = ToDriveName(name);
        var suffix = $"{AsideMark}{utcNow:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N")[..8]}";
        return FitEncodedName(raw, suffix, "", "");
    }
}
