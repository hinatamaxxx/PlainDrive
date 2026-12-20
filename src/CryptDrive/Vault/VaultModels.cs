using System.Collections.Concurrent;

namespace CryptDrive.Vault;

public sealed class VaultIndex
{
    public ConcurrentDictionary<string, VaultEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// An item of a drive as the backends show it. <see cref="Revision"/> is the content version at the storage
/// (contract D's remote revision) and <see cref="ObjectId"/> is the storage's object identifier (e.g. Google Drive fileId).
/// </summary>
public sealed record VaultEntry(
    string Path,
    bool IsDirectory,
    long PlaintextSize,
    DateTimeOffset ModifiedUtc,
    string? Revision = null,
    string? ObjectId = null);

/// <summary>
/// The folder a change was to go into is no longer the directory the user saw there (renamed or deleted, and another made
/// under its name, here or elsewhere): nothing was written (contract A).
/// </summary>
public sealed class DirectoryReplacedException(string path)
    : IOException(Loc.F("フォルダー「{0}」は別のフォルダーに置き換わりました。最新の情報に更新してからもう一度お試しください。", VaultStorage.Name(path)))
{
    public string Path { get; } = path;
}

/// <summary>
/// A folder's path changed twice while it was being resolved (renamed, moved or deleted here or elsewhere): nothing was
/// registered for it, and the caller tries again later (contract A).
/// </summary>
public sealed class DirectoryChangingException(string path)
    : IOException(Loc.F("フォルダー「{0}」は変更中です。少し待ってからもう一度お試しください。", path))
{
    public string Path { get; } = path;
}

/// <summary>Names Windows and PlainDrive both accept.</summary>
public static class VaultFileNames
{
    /// <summary>
    /// Throws for a name that is invalid on Windows (reserved device names such as CON or NUL, trailing dot or space,
    /// bidirectional controls, or forbidden filename characters).
    /// </summary>
    public static void Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !DriveNameCodec.IsSafeName(name) || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException(Loc.F("「{0}」は名前に使えません。", name));
    }
}

/// <summary>
/// The words of a search and how a name matches them: the query is split at spaces (ASCII and full-width "　"), and a
/// name matches when it contains every word, ignoring case (ordinal: the same on every PC, whatever its language).
/// </summary>
public static class VaultSearch
{
    private static readonly char[] Separators = [' ', '　'];

    /// <summary>The words of a query, in Unicode's composed form (NFC).</summary>
    public static string[] Tokens(string? query) =>
        (query ?? "").Normalize(System.Text.NormalizationForm.FormC).Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool Matches(ReadOnlySpan<char> name, string[] tokens)
    {
        foreach (var token in tokens)
            if (!name.Contains(token, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public static bool Matches(string name, string query) => Matches(name, Tokens(query));

    /// <summary>Whether <paramref name="path"/> is inside <paramref name="folder"/> (at any depth; not the folder itself). Everything is inside the top ("").</summary>
    public static bool IsInside(string path, string folder) =>
        folder.Length == 0 ? path.Length > 0 : path.Length > folder.Length + 1 && path[folder.Length] == '/' && path.StartsWith(folder, StringComparison.Ordinal);
}
