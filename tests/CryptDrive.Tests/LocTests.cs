using System.Globalization;
using System.Text;
using CryptDrive.Localization;
using Xunit;

namespace CryptDrive.Tests;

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
    [InlineData("en-US", "ja")]
    [InlineData("en-GB", "ja")]
    [InlineData("fr-FR", "ja")]
    [InlineData("es-ES", "ja")]
    [InlineData("zh-CN", "ja")]
    [InlineData("zh-TW", "ja")]
    [InlineData("ko-KR", "ja")]
    [InlineData("de-DE", "ja")]
    [InlineData("", "ja")]
    public void Windows_language_picks_Japanese_first_for_initial_release(string culture, string expected) =>
        Assert.Equal(expected, Loc.Detect(CultureInfo.GetCultureInfo(culture)));

    [Fact]
    public void Unsupported_or_auto_language_resolves_to_Japanese()
    {
        var japanese = CultureInfo.GetCultureInfo("ja-JP");
        Assert.Equal(["", "ja"], Loc.Languages.Select(l => l.Code));
        Assert.Equal("ja", Loc.Resolve("ja", japanese, japanese));
        Assert.Equal("ja", Loc.Resolve("", japanese, CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("ja", Loc.Resolve("en", japanese, CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("ja", Loc.Resolve("de", japanese, japanese));
        Assert.Equal("ja", Loc.Resolve(null, CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("ko-KR")));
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
        Assert.Equal(["ja-JP"], Loc.Languages.Where(language => language.Code.Length > 0).Select(language => UiFonts.Tag(language.Code)));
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
