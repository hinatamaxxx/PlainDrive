using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CryptDrive.Localization;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The texts to translate: every <c>Loc.T("…")</c> and <c>Loc.F("…")</c> in src\CryptDrive. Writes them to
/// artifacts\loc-keys.json (<c>{ "日本語": "" }</c>, sorted; the dictionaries in src\CryptDrive\Localization are filled
/// from it) and artifacts\loc-keys.context.json (where each is used), and checks the dictionaries against them.
/// </summary>
public sealed partial class LocKeysTests
{
    [GeneratedRegex("""Loc\.(?<kind>[TF])\(\s*"(?<text>(?:[^"\\\r\n]|\\.)*)"\s*[,)]""")]
    private static partial Regex Call();

    [GeneratedRegex("""Loc\.[TF]\(\s*[^"\s]""")]
    private static partial Regex NotLiteral();

    [GeneratedRegex(@"(?<!\{)\{(\d+)[^{}]*\}")]
    private static partial Regex Place();

    private static DirectoryInfo Repository()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CryptDrive.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        return folder!;
    }

    private static string Unescape(string literal)
    {
        var text = new StringBuilder();
        for (var i = 0; i < literal.Length; i++)
        {
            if (literal[i] != '\\') { text.Append(literal[i]); continue; }
            var c = literal[++i];
            switch (c)
            {
                case 'n': text.Append('\n'); break;
                case 'r': text.Append('\r'); break;
                case 't': text.Append('\t'); break;
                case '0': text.Append('\0'); break;
                case 'u': text.Append((char)Convert.ToInt32(literal.Substring(i + 1, 4), 16)); i += 4; break;
                default: text.Append(c); break;
            }
        }
        return text.ToString();
    }

    /// <summary>The keys, each with where it is used ("Upload/UploadDialog.cs:61") and whether it has places (Loc.F).</summary>
    private static SortedDictionary<string, (SortedSet<string> Uses, bool Template)> Keys(DirectoryInfo repository)
    {
        var source = Path.Combine(repository.FullName, "src", "CryptDrive");
        var keys = new SortedDictionary<string, (SortedSet<string>, bool)>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            if (relative.StartsWith("obj/") || relative.StartsWith("bin/") || relative == "Localization/Loc.cs") continue;
            var lines = File.ReadAllLines(file);
            for (var number = 0; number < lines.Length; number++)
            {
                var line = lines[number];
                if (line.TrimStart().StartsWith("//")) continue;
                Assert.False(NotLiteral().IsMatch(line), $"{relative}:{number + 1}: Loc.T and Loc.F take the Japanese text itself, so it can be found here: {line.Trim()}");
                foreach (Match call in Call().Matches(line))
                {
                    var text = Unescape(call.Groups["text"].Value);
                    if (!keys.TryGetValue(text, out var entry)) keys[text] = entry = (new SortedSet<string>(StringComparer.Ordinal), false);
                    entry.Item1.Add($"{relative}:{number + 1}");
                    if (call.Groups["kind"].Value == "F") keys[text] = (entry.Item1, true);
                }
            }
        }
        return keys;
    }

    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static SortedSet<string> Places(string text) => new(Place().Matches(text).Select(match => match.Groups[1].Value), StringComparer.Ordinal);

    [Fact]
    public void Writes_the_texts_to_translate()
    {
        var repository = Repository();
        var keys = Keys(repository);
        Assert.True(keys.Count > 200, $"Only {keys.Count} texts found");
        // Texts the language picker and the switches need are there.
        Assert.Contains("自動", keys.Keys);
        Assert.Contains("オン", keys.Keys);
        Assert.Contains("ドライブ", keys.Keys);

        var artifacts = Directory.CreateDirectory(Path.Combine(repository.FullName, "artifacts"));
        var manifest = JsonSerializer.Serialize(keys.ToDictionary(key => key.Key, _ => ""), Readable).Replace("\r\n", "\n") + "\n";
        File.WriteAllText(Path.Combine(artifacts.FullName, "loc-keys.json"), manifest, new UTF8Encoding(false));
        var context = JsonSerializer.Serialize(keys.ToDictionary(key => key.Key, key => key.Value.Uses.ToArray()), Readable).Replace("\r\n", "\n") + "\n";
        File.WriteAllText(Path.Combine(artifacts.FullName, "loc-keys.context.json"), context, new UTF8Encoding(false));
    }

    [Fact]
    public void The_dictionaries_translate_texts_of_the_code_with_the_same_places()
    {
        var repository = Repository();
        var keys = Keys(repository);
        var problems = new List<string>();
        foreach (var (code, _) in Loc.Languages.Where(language => language.Code is not ("" or Loc.Source)))
        {
            var path = Path.Combine(repository.FullName, "src", "CryptDrive", "Localization", code + ".json");
            Assert.True(File.Exists(path), $"{path} is missing");
            using var stream = File.OpenRead(path);
            var dictionary = Loc.Parse(stream);
            foreach (var (key, text) in dictionary)
            {
                if (!keys.TryGetValue(key, out var entry)) continue;
                // Loc.F fills the places: the translation has the same ones, in any order.
                if (entry.Template && !Places(key).SetEquals(Places(text))) problems.Add($"{code}: other places than the Japanese: {key} → {text}");
                if (entry.Template)
                {
                    try { _ = string.Format(System.Globalization.CultureInfo.InvariantCulture, text, Enumerable.Range(0, 10).Select(i => (object)i).ToArray()); }
                    catch (FormatException) { problems.Add($"{code}: not a valid template: {text}"); }
                }
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
