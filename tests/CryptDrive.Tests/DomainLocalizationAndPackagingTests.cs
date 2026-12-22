using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Windows;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using Xunit;

namespace CryptDrive.Tests;

// ---------------------------------------------------------------- AppUpdaterTests.cs
/// <summary>Store-only distribution metadata exposed by <see cref="AppUpdater"/> (Velopack removed).</summary>
public sealed class AppUpdaterTests
{
    [Fact]
    public void Updates_are_delivered_by_microsoft_store_only()
    {
        Assert.True(AppUpdater.UpdatedByStore);
        Assert.False(string.IsNullOrWhiteSpace(AppUpdater.CurrentVersion));
        Assert.Equal("https://github.com/hinatamaxxx/PlainDrive", AppUpdater.RepositoryUrl);
        Assert.Equal(AppUpdater.RepositoryUrl, AppUpdater.ReleasesUrl);
    }
}

// ---------------------------------------------------------------- HardeningTests.cs
/// <summary>
/// UI safety checks: choice dialogs laid out so no choice is cut off, and password advice without refusing a short one.
/// </summary>
public sealed class HardeningTests
{
    [Theory]
    [InlineData(new[] { "はい", "いいえ" }, false)]
    [InlineData(new[] { "パスワードで解錠", "回復キーで解錠" }, false)]
    [InlineData(new[] { "Unlock with password", "Unlock with recovery key" }, true)]
    [InlineData(new[] { "Fotos", "Arbeit", "Privat" }, true)]
    public void Many_or_long_choices_are_stacked(string[] options, bool stacked) =>
        Assert.Equal(stacked, Dialogs.StacksChoices(options));

    [Fact]
    public void A_short_password_gets_a_hint_but_is_not_refused()
    {
        Assert.NotNull(CryptDriveWindow.PasswordAdvice("short"));
        Assert.Null(CryptDriveWindow.PasswordAdvice("long enough"));
        Assert.Null(CryptDriveWindow.PasswordAdvice(""));
    }
}

// ---------------------------------------------------------------- LocKeysTests.cs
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
        Assert.Contains("自動（Windows の設定）", keys.Keys);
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
            foreach (var required in keys.Keys)
            {
                if (!dictionary.TryGetValue(required, out var translated) || string.IsNullOrWhiteSpace(translated))
                    problems.Add($"{code}: missing or empty translation for: {required}");
            }
            foreach (var (key, text) in dictionary)
            {
                if (!keys.TryGetValue(key, out var entry)) { problems.Add($"{code}: not in the code (any more): {key}"); continue; }
                // Foreign dictionaries must use "hinatamaxxx" (never Japanese "ひなたMAX").
                if (text.Contains("ひなたMAX", StringComparison.Ordinal))
                    problems.Add($"{code}: foreign developer-name leak ('ひなたMAX'): {key} → {text}");
                // Foreign dictionaries must never contain "CryptDrive" unless the Japanese key intentionally mentions the sister app.
                if (!key.Contains("CryptDrive", StringComparison.Ordinal) && text.Contains("CryptDrive", StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{code}: unintended 'CryptDrive' leak in PlainDrive translation: {key} → {text}");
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

// ---------------------------------------------------------------- LocTests.cs
/// <summary>
/// The tests that change the language shown run on their own (the other tests expect Japanese, the language before
/// <see cref="Loc.UseLanguage"/> is called), and put Japanese back.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LanguageCollection
{
    public const string Name = "Language";
}

/// <summary>The languages: which one Windows' language means, the dictionaries, and texts with places filled in.</summary>
[Collection(LanguageCollection.Name)]
public sealed class LocTests
{
    [Theory]
    [InlineData("ja-JP", "ja")]
    [InlineData("ja", "ja")]
    [InlineData("en-US", "en")]
    [InlineData("en-GB", "en")]
    [InlineData("fr-FR", "fr")]
    [InlineData("es-ES", "es")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("zh-HK", "zh-Hant")]
    [InlineData("ko-KR", "ko")]
    [InlineData("de-DE", "de")]
    [InlineData("id-ID", "id")]
    [InlineData("th-TH", "th")]
    [InlineData("vi-VN", "vi")]
    [InlineData("", "en")]
    public void Windows_language_picks_the_closest_supported_language(string culture, string expected) =>
        Assert.Equal(expected, Loc.Detect(CultureInfo.GetCultureInfo(culture)));

    [Fact]
    public void Explicit_or_auto_language_resolves_across_all_12_languages()
    {
        var japanese = CultureInfo.GetCultureInfo("ja-JP");
        Assert.Equal(["", "ja", "en", "zh-Hans", "zh-Hant", "ko", "es", "pt-BR", "fr", "de", "id", "th", "vi"], Loc.Languages.Select(l => l.Code));
        Assert.Equal("ja", Loc.Resolve("ja", japanese, japanese));
        Assert.Equal("ja", Loc.Resolve("", japanese, CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("en", Loc.Resolve("en", japanese, CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("de", Loc.Resolve("de", japanese, japanese));
        Assert.Equal("ko", Loc.Resolve(null, CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("ko-KR")));
    }

    [Fact]
    public void Every_language_has_its_dictionary()
    {
        foreach (var (code, _) in Loc.Languages.Where(language => language.Code is not ("" or Loc.Source)))
            Assert.NotNull(typeof(Loc).Assembly.GetManifestResourceStream(Loc.ResourceName(code)));
    }

    [Fact]
    public void A_dictionary_keeps_only_translations()
    {
        var json = """{ "保管庫": "Vault", "空": "", "数": 3, "外す": "Remove", }""";
        var table = Loc.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(2, table.Count);
        Assert.Equal("Vault", table["保管庫"]);
        Assert.Equal("Remove", table["外す"]);
    }

    [Fact]
    public void Japanese_is_the_text_as_written()
    {
        try
        {
            Loc.SetForTesting("ja");
            Assert.Equal("ja", Loc.EffectiveLanguage);
            Assert.Equal("保管庫", Loc.T("保管庫"));
            Assert.Equal("「旅行」を解錠", Loc.F("「{0}」を解錠", "旅行"));
            // The places are filled the same way in every language (not by Windows' number format).
            Assert.Equal("1,234 ファイル", Loc.F("{0:N0} ファイル", 1234));
        }
        finally { Loc.SetForTesting(Loc.Source); }
    }

    [Fact]
    public void A_text_not_translated_yet_stays_Japanese()
    {
        try
        {
            Loc.SetForTesting("en", new Dictionary<string, string> { ["「{0}」を解錠"] = "Unlock \"{0}\"", ["{0} 件"] = "{1} items" });
            Assert.Equal("en", Loc.EffectiveLanguage);
            Assert.Equal("Unlock \"Trips\"", Loc.F("「{0}」を解錠", "Trips"));
            Assert.Equal("まだない", Loc.T("まだない"));
            // A translation with a broken place gives the Japanese rather than failing.
            Assert.Equal("3 件", Loc.F("{0} 件", 3));
        }
        finally { Loc.SetForTesting(Loc.Source); }
        Assert.Equal("「Trips」を解錠", Loc.F("「{0}」を解錠", "Trips"));
    }

    [Fact]
    public void Changing_the_language_is_told()
    {
        var told = 0;
        void Count() => told++;
        Loc.Changed += Count;
        try
        {
            Loc.SetForTesting("de", new Dictionary<string, string>());
            Assert.Equal(1, told);
        }
        finally
        {
            Loc.Changed -= Count;
            Loc.SetForTesting(Loc.Source);
        }
    }

    /// <summary>One item is one item: dictionary lookup and singular/plural placeholders work cleanly.</summary>
    [Fact]
    public void OneItemIsSaidInTheSingular()
    {
        try
        {
            Loc.SetForTesting("ja");
            Assert.Equal(("1 個の項目", "1 個の項目を選択"), (Loc.T("1 個の項目"), Loc.T("1 個の項目を選択")));

            Loc.SetForTesting("en", new Dictionary<string, string>
            {
                ["1 個の項目"] = "1 item",
                ["1 個の項目を選択"] = "1 item selected",
                ["{0} 個の項目"] = "{0} items",
                ["{0} 個の項目を選択"] = "{0} items selected"
            });
            Assert.Equal(("1 item", "1 item selected"), (Loc.T("1 個の項目"), Loc.T("1 個の項目を選択")));
            Assert.Equal(("2 items", "2 items selected"), (Loc.F("{0} 個の項目", 2), Loc.F("{0} 個の項目を選択", 2)));
        }
        finally { Loc.SetForTesting(Loc.Source); }
    }

    /// <summary>
    /// The windows are drawn in the language shown, with Windows' own UI font for it.
    /// </summary>
    [Fact]
    public void TheWindowsTakeTheLanguageShownAndItsFont()
    {
        Assert.Equal(["ja-JP", "en-US", "zh-CN", "zh-TW", "ko-KR", "es-ES", "pt-BR", "fr-FR", "de-DE", "id-ID", "th-TH", "vi-VN"], Loc.Languages.Where(language => language.Code.Length > 0).Select(language => UiFonts.Tag(language.Code)));
        Assert.StartsWith("Yu Gothic UI", UiFonts.FontNames("ja"));
        Assert.StartsWith("Segoe UI Variable Text", UiFonts.FontNames("en"));
        Assert.StartsWith("Segoe UI Variable Text", UiFonts.FontNames("es"));
        Assert.StartsWith("Segoe UI Variable Text", UiFonts.FontNames("pt-BR"));
        Assert.StartsWith("Segoe UI Variable Text", UiFonts.FontNames("fr"));
        Assert.StartsWith("Segoe UI Variable Text", UiFonts.FontNames("de"));
        Assert.StartsWith("Segoe UI Variable Text", UiFonts.FontNames("id"));
        Assert.StartsWith("Segoe UI Variable Text", UiFonts.FontNames("vi"));
        Assert.StartsWith("Malgun Gothic", UiFonts.FontNames("ko"));
        Assert.StartsWith("Microsoft YaHei UI", UiFonts.FontNames("zh-Hans"));
        Assert.StartsWith("Microsoft JhengHei UI", UiFonts.FontNames("zh-Hant"));
        Assert.StartsWith("Leelawadee UI", UiFonts.FontNames("th"));
        WindowPagesTests.OnSta(() =>
        {
            try
            {
                Loc.SetForTesting("en", new Dictionary<string, string>());
                var window = new System.Windows.Window { ShowActivated = false, Left = -20000, Top = -20000, Width = 200, Height = 100 };
                var root = new System.Windows.Controls.Grid();
                window.Content = root;
                CryptDrive.Upload.ModernChrome.Apply(window, root);
                // (set up twice, as some windows are: one subscription still)
                CryptDrive.Upload.ModernChrome.Apply(window, root);
                window.Show();
                Assert.Equal("en-us", window.Language.IetfLanguageTag.ToLowerInvariant());
                Assert.Equal(UiFonts.FontNames("en"), window.FontFamily.Source);
                Assert.Equal(window.FontFamily, System.Windows.Documents.TextElement.GetFontFamily(root));
                Loc.SetForTesting("zh-Hant", new Dictionary<string, string>());
                var frame = new System.Windows.Threading.DispatcherFrame();
                window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                Assert.Equal("zh-tw", window.Language.IetfLanguageTag.ToLowerInvariant());
                Assert.Equal(UiFonts.FontNames("zh-Hant"), System.Windows.Documents.TextElement.GetFontFamily(root).Source);
                window.Close();
                // A context menu is a window of its own: the explorer's take the language and its font too.
                var menu = CryptDrive.Explorer.VaultExplorerWindow.Compact(new System.Windows.Controls.ContextMenu());
                Assert.Equal(UiFonts.FontNames("zh-Hant"), menu.FontFamily.Source);
                Assert.Equal("zh-tw", menu.Language.IetfLanguageTag.ToLowerInvariant());
            }
            finally { Loc.SetForTesting(Loc.Source); }
        });
    }
}
