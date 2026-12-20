using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace CryptDrive.Upload;

/// <summary>
/// The documents "このアプリについて" opens inside the app: CryptDrive's own terms of use (LICENSE.txt, laid out as
/// headings and clause cards: in Japanese alone when CryptDrive is shown in Japanese, otherwise in the current display
/// language's reference translation with the authoritative Japanese folded below) and the third-party notices (the
/// components CryptDrive uses under the MIT License, with a card saying CryptDrive itself is not open source).
/// <para>
/// Everything is TextBlocks on cards: nothing is a TextBox, so nothing changes colour when pointed at or clicked, and
/// the text is read at 14 px. "利用規約をコピー（日本語）" / "利用規約をコピー（{0}）" copy that language's terms instead of selecting them.
/// </para>
/// </summary>
public sealed partial class CryptDriveWindow
{
    internal const double DocumentFontSize = 14, DocumentLineHeight = 22;

    /// <summary>A clause of the license: "1. 許諾されること", its paragraphs and its lettered items.</summary>
    internal sealed record LicenseClause(string Title, List<string> Paragraphs, List<LicenseItem> Items);

    /// <summary>A lettered item of a clause: "(a)", its title (when it has one, "公式配布版の利用…") and its text.</summary>
    internal sealed record LicenseItem(string Label, string? Title, string Text);

    /// <summary>One language of the license: its lead paragraph and its clauses.</summary>
    internal sealed record LicenseText(string Lead, List<LicenseClause> Clauses);

    [GeneratedRegex(@"^=+\n(?<language>[^\n=]+)\n=+\n", RegexOptions.Multiline)]
    private static partial Regex LanguageBanner();

    [GeneratedRegex(@"^(?<number>\d+\.)\s+(?<title>.+)$")]
    private static partial Regex ClauseLine();

    [GeneratedRegex(@"^\s+(?<label>\([a-z]\))\s+(?<rest>.+)$")]
    private static partial Regex ItemLine();

    /// <summary>
    /// LICENSE.txt read into its parts: the titles and copyright line above the languages, and each language's text
    /// ("日本語", "English") as clauses.
    /// </summary>
    internal static (List<string> Header, Dictionary<string, LicenseText> Languages) ParseLicense(string text)
    {
        text = text.Replace("\r\n", "\n");
        var parts = LanguageBanner().Split(text);
        var header = parts[0].Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        var languages = new Dictionary<string, LicenseText>(StringComparer.Ordinal);
        // (Split keeps the captured language names: header, name, body, name, body …)
        for (var i = 1; i + 1 < parts.Length; i += 2) languages[parts[i].Trim()] = ParseLicenseBody(parts[i + 1]);
        return (header, languages);
    }

    private static LicenseText ParseLicenseBody(string body)
    {
        var lead = new StringBuilder();
        var clauses = new List<LicenseClause>();
        LicenseClause? clause = null;
        string? label = null, title = null;
        var current = new StringBuilder();
        var paragraph = new StringBuilder();

        void EndItem()
        {
            if (clause is not null && label is not null) clause.Items.Add(new LicenseItem(label, title, current.ToString()));
            label = null;
            title = null;
            current.Clear();
        }
        void EndParagraph()
        {
            if (paragraph.Length == 0) return;
            if (clause is null) Join(lead, paragraph.ToString());
            else clause.Paragraphs.Add(paragraph.ToString());
            paragraph.Clear();
        }

        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0)
            {
                EndItem();
                EndParagraph();
                continue;
            }
            if (ClauseLine().Match(line) is { Success: true } start && !char.IsWhiteSpace(line[0]))
            {
                EndItem();
                EndParagraph();
                clause = new LicenseClause($"{start.Groups["number"].Value} {start.Groups["title"].Value.Trim()}", [], []);
                clauses.Add(clause);
                continue;
            }
            if (clause is not null && ItemLine().Match(line) is { Success: true } item)
            {
                EndItem();
                EndParagraph();
                label = item.Groups["label"].Value;
                var rest = item.Groups["rest"].Value.Trim();
                // "(a) 公式配布版の利用（…）:" names the item; "(c) 著作権表示と…なりません。" is the item itself.
                if (rest.EndsWith(':') || rest.EndsWith('：')) title = rest.TrimEnd(':', '：').Trim();
                else Join(current, rest);
                continue;
            }
            if (label is not null) Join(current, line.Trim());
            else Join(paragraph, line.Trim());
        }
        EndItem();
        EndParagraph();
        return new LicenseText(lead.ToString(), clauses);
    }

    /// <summary>
    /// Adds a line of wrapped text to what came before it: CJK lines join as they are; a space goes between
    /// non-whitespace characters of other scripts (Latin with diacritics, Hangul, Thai, etc.).
    /// </summary>
    private static bool IsNoSpaceScript(char c) =>
        c is (>= '\u2E80' and <= '\u9FFF') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFFEF');

    private static void Join(StringBuilder text, string line)
    {
        if (line.Length == 0) return;
        if (text.Length > 0 && !char.IsWhiteSpace(text[^1]) && !char.IsWhiteSpace(line[0])
            && !(IsNoSpaceScript(text[^1]) && IsNoSpaceScript(line[0])))
        {
            text.Append(' ');
        }
        text.Append(line);
    }

    // ---------------------------------------------------------------- the pieces of a document

    private static TextBlock DocumentHeading(string text, double size = 16, double top = 0) => new()
    {
        Text = text, FontSize = size, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 8)
    };

    private static TextBlock DocumentParagraph(string text, double bottom = 8) => new()
    {
        Text = text, FontSize = DocumentFontSize, LineHeight = DocumentLineHeight, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, bottom)
    };

    private static TextBlock DocumentCaption(string text) => new()
    {
        Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Opacity = 0.72, Margin = new Thickness(0, 0, 0, 2)
    };

    /// <summary>A card of the document (the Settings cards' colours), never changing when pointed at.</summary>
    private static Border DocumentCard(UIElement child, double bottom = 8)
    {
        var card = new Border { Child = child, Padding = new Thickness(18, 14, 18, 12), Margin = new Thickness(0, 0, 0, bottom), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        return card;
    }

    /// <summary>
    /// A part of a document folded under a line to click (as the settings' collapsible cards): closed at first, the
    /// chevron turning when it opens.
    /// </summary>
    internal static Border DocumentFold(string title, UIElement body, bool open = false)
    {
        var chevron = new TextBlock { Text = open ? "" : "", FontFamily = IconFont, FontSize = 12, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        var line = new Grid { Background = Brushes.Transparent };
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(new TextBlock { Text = title, FontSize = DocumentFontSize, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(chevron, 1);
        line.Children.Add(chevron);
        var template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ToggleButton">
              <Border x:Name="Back" Background="Transparent" CornerRadius="6" Padding="{TemplateBinding Padding}">
                <ContentPresenter HorizontalAlignment="Stretch" VerticalAlignment="Center"/>
              </Border>
              <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorSecondaryBrush}"/></Trigger>
                <Trigger Property="IsPressed" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorTertiaryBrush}"/></Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """);
        var header = new ToggleButton
        {
            Template = template, Content = line, IsChecked = open, Padding = new Thickness(16, 12, 16, 12), Cursor = System.Windows.Input.Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        System.Windows.Automation.AutomationProperties.SetName(header, title);
        var holder = new Border { Child = body, Padding = new Thickness(16, 2, 16, 14), Visibility = open ? Visibility.Visible : Visibility.Collapsed };
        header.Click += (_, e) =>
        {
            e.Handled = true;
            var shown = header.IsChecked == true;
            holder.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            chevron.Text = shown ? "" : "";
        };
        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(holder);
        var card = new Border { Child = stack, Padding = new Thickness(1), Margin = new Thickness(0, 4, 0, 8), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        return card;
    }

    /// <summary>A note that stands out at the top of a document (an informational bar, as Windows 11's).</summary>
    private static Border DocumentNotice(string text)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new TextBlock { Text = "", FontFamily = IconFont, FontSize = 18, Margin = new Thickness(0, 2, 14, 0), VerticalAlignment = VerticalAlignment.Top };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        grid.Children.Add(icon);
        var words = new TextBlock { Text = text, FontSize = DocumentFontSize, LineHeight = DocumentLineHeight, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(words, 1);
        grid.Children.Add(words);
        var notice = new Border { Child = grid, Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 16), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        // The accent's own colour, faint behind and stronger around (the same in light and dark).
        notice.Background = new SolidColorBrush(Color.FromArgb(0x1F, 0x00, 0x78, 0xD4));
        notice.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x00, 0x78, 0xD4));
        return notice;
    }

    /// <summary>A copy button (<paramref name="label"/>): copies <paramref name="text"/>, saying so on the button for a moment.</summary>
    private static Button CopyButton(string label, string text, Thickness? padding = null)
    {
        var copiedLabel = Loc.T("コピーしました");
        var words = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new TextBlock { Text = "\uE8C8", FontFamily = IconFont, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(words);
        var button = new Button
        {
            Content = content,
            Padding = padding ?? new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        void LockWidth()
        {
            var current = words.Text;
            words.Text = label;
            var w1 = NaturalWidth(button);
            words.Text = copiedLabel;
            var w2 = NaturalWidth(button);
            words.Text = current;
            button.MinWidth = Math.Ceiling(Math.Max(w1, w2));
        }
        LockWidth();
        button.Loaded += (_, _) => LockWidth();
        System.Windows.Threading.DispatcherTimer? timer = null;
        button.Click += (_, _) =>
        {
            try { Clipboard.SetText(text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine)); }
            catch (System.Runtime.InteropServices.ExternalException) { return; }
            if (button.ActualWidth > 0) button.MinWidth = Math.Max(button.MinWidth, button.ActualWidth);
            words.Text = copiedLabel;
            timer?.Stop();
            timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (_, _) => { timer.Stop(); words.Text = label; };
            timer.Start();
        };
        return button;
    }

    /// <summary>
    /// One language of LICENSE.txt, to copy: the titles and the copyright above the languages, then that language's part
    /// (its banner and its text). The whole file when it has no such part.
    /// </summary>
    internal static string LicenseTextOf(string raw, string language)
    {
        raw = raw.Replace("\r\n", "\n");
        var banners = LanguageBanner().Matches(raw);
        if (banners.Count == 0) return raw;
        var header = raw[..banners[0].Index].TrimEnd();
        for (var i = 0; i < banners.Count; i++)
        {
            if (banners[i].Groups["language"].Value.Trim() != language) continue;
            var end = i + 1 < banners.Count ? banners[i + 1].Index : raw.Length;
            return header + "\n\n" + raw[banners[i].Index..end].TrimEnd() + "\n";
        }
        return raw;
    }

    // ---------------------------------------------------------------- the terms of use

    /// <summary>
    /// "ソフトウェア利用規約（ライセンス）": LICENSE.txt as a document. Shown in Japanese, it is the Japanese terms alone, and
    /// "利用規約をコピー（日本語）" copies them. Any of the other 11 languages shows that display language's reference
    /// translation (falling back to English if absent), with a copy button for that language and the authoritative
    /// Japanese terms folded below with a copy button of their own.
    /// </summary>
    internal static StackPanel LicenseDocument()
    {
        var raw = EmbeddedText("LICENSE.txt");
        var (header, languages) = ParseLicense(raw);
        var japaneseFirst = Loc.EffectiveLanguage == Loc.Source;
        var currentBanner = Loc.Languages.FirstOrDefault(l => l.Code == Loc.EffectiveLanguage).Name ?? "English";
        var mainName = japaneseFirst ? "日本語" : languages.ContainsKey(currentBanner) ? currentBanner : "English";
        var page = new StackPanel();

        // The license's own title (in the language shown), its copyright, and the button that copies the terms shown.
        var top = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel();
        var title = Loc.T("PlainDrive 利用規約・ソースコード閲覧ライセンス（個人・法人・業務利用可・再配布および転売禁止）");
        if (title.Length > 0) titles.Children.Add(DocumentHeading(title, 16));
        foreach (var line in header.Where(line => line.StartsWith("Copyright", StringComparison.OrdinalIgnoreCase))) titles.Children.Add(DocumentCaption(line));
        top.Children.Add(titles);
        var copy = japaneseFirst
            ? CopyButton(Loc.T("利用規約をコピー（日本語）"), LicenseTextOf(raw, "日本語"))
            : CopyButton(Loc.F("利用規約をコピー（{0}）", mainName), LicenseTextOf(raw, mainName));
        copy.Margin = new Thickness(16, 0, 0, 0);
        Grid.SetColumn(copy, 1);
        top.Children.Add(copy);
        page.Children.Add(top);

        page.Children.Add(DocumentNotice(Loc.T("PlainDrive 本体の利用規約です（商用ライセンス：個人・法人利用可、再配布・転売禁止）。")));

        if (!languages.TryGetValue(mainName, out var main))
        {
            // (a LICENSE.txt of another shape: shown as its paragraphs)
            foreach (var block in raw.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)) page.Children.Add(DocumentParagraph(block.Trim()));
            return page;
        }
        AddLicenseText(page, main);
        // (shown in Japanese, the Japanese terms are all there is: no English below them)
        if (!japaneseFirst && languages.TryGetValue("日本語", out var japanese))
        {
            var folded = new StackPanel();
            var copyJapanese = CopyButton(Loc.T("利用規約をコピー（日本語）"), LicenseTextOf(raw, "日本語"));
            copyJapanese.Margin = new Thickness(0, 4, 0, 12);
            folded.Children.Add(copyJapanese);
            AddLicenseText(folded, japanese);
            page.Children.Add(DocumentFold(Loc.T("日本語の条文を表示（翻訳文との間に差異がある場合は、日本語の正本が優先されます）"), folded));
        }
        return page;
    }

    private static void AddLicenseText(Panel page, LicenseText text)
    {
        if (text.Lead.Length > 0) page.Children.Add(DocumentParagraph(text.Lead, 14));
        foreach (var clause in text.Clauses)
        {
            var card = new StackPanel();
            card.Children.Add(DocumentHeading(clause.Title, 16));
            foreach (var paragraph in clause.Paragraphs) card.Children.Add(DocumentParagraph(paragraph));
            foreach (var item in clause.Items)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Children.Add(new TextBlock { Text = item.Label, FontSize = DocumentFontSize, LineHeight = DocumentLineHeight, Opacity = 0.75 });
                var words = new StackPanel();
                Grid.SetColumn(words, 1);
                if (item.Title is { } itemTitle)
                    words.Children.Add(new TextBlock { Text = itemTitle, FontSize = DocumentFontSize, LineHeight = DocumentLineHeight, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 2) });
                if (item.Text.Length > 0) words.Children.Add(DocumentParagraph(item.Text, 0));
                row.Children.Add(words);
                card.Children.Add(row);
            }
            page.Children.Add(DocumentCard(card));
        }
    }

    // ---------------------------------------------------------------- the third-party notices

    /// <summary>
    /// "サードパーティ製ソフトウェアと参考資料の通知": first that CryptDrive itself is commercial software (not open source),
    /// then ① the components it uses under the MIT License (.NET Runtime / WPF, Vanara), ② the public specifications it
    /// follows (written in C# by CryptDrive itself), ③ the public references consulted for the Windows integration, UI,
    /// typography and icons (no code or image copied), each with its links (clicked, the browser opens them), and, folded,
    /// the MIT License's text that applies to the components of ① only. As THIRD-PARTY-NOTICES.txt says it.
    /// </summary>
    internal static StackPanel OpenSourceDocument()
    {
        var page = new StackPanel();
        Border Item(string name, string? by, string what, params string[] links)
        {
            var item = new StackPanel();
            item.Children.Add(new TextBlock { Text = name, FontSize = DocumentFontSize, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, by is null ? 6 : 0) });
            if (by is not null) item.Children.Add(new TextBlock { Text = by, FontSize = 12.5, Opacity = 0.72, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });
            item.Children.Add(DocumentParagraph(what, links.Length > 0 ? 4 : 0));
            if (links.Length > 0) item.Children.Add(DocumentLinks(links));
            return DocumentCard(item, 6);
        }
        page.Children.Add(DocumentNotice(Loc.T("PlainDrive 本体は商用ソフトウェアであり、オープンソース（MIT ライセンス）ではありません。以下のライセンスは、内部で利用している外部コンポーネントおよび同梱ランタイム（.NET Runtime / WPF / Windows Forms・Vanara・GitHub Octicons・DokanNet・LTRData.Extensions）にのみ適用されます。")));

        // ① the components used and bundled runtime
        page.Children.Add(DocumentHeading(Loc.T("内部で利用している外部コンポーネント・同梱ランタイム")));
        page.Children.Add(Item(".NET Runtime / WPF / Windows Forms & .NET Libraries", "Copyright (c) .NET Foundation and Contributors",
            Loc.T("PlainDrive の実行環境と UI の基盤です（Microsoft Store 自己完結パッケージに同梱）。マネージドおよびオープンソースの .NET ライブラリ（Microsoft.Bcl.AsyncInterfaces、System.IO.FileSystem.AccessControl、System.ValueTuple を含む）には MIT License が適用されます。また、自己完結パッケージにはランタイム内部 OSS 通知（DOTNET-RUNTIME-THIRD-PARTY-NOTICES.TXT）を同梱するほか、Windows 用ネイティブバイナリ（coreclr.dll / Microsoft.DiaSymReader.Native.amd64.dll / PresentationNative_cor3.dll / vcruntime140_cor3.dll / wpfgfx_cor3.dll）には Microsoft .NET Library License、D3DCompiler_47_cor3.dll には Microsoft Windows SDK License が適用されます。"),
            "https://github.com/dotnet/runtime",
            "https://github.com/dotnet/wpf",
            "https://github.com/dotnet/winforms",
            "https://github.com/dotnet/maintenance-packages",
            "https://github.com/dotnet/core/blob/main/license-information-windows.md"));
        page.Children.Add(Item("Vanara (Vanara.Core, Vanara.PInvoke.CldApi, Vanara.PInvoke.Cryptography, Vanara.PInvoke.Kernel32, Vanara.PInvoke.Ole, Vanara.PInvoke.Rpc, Vanara.PInvoke.Security)", "Copyright (c) 2017 David Hall",
            Loc.T("エクスプローラーへドライブを表示するための Windows クラウド ファイル API 呼び出しなどに使っています（MIT License）。"),
            "https://github.com/dahall/Vanara"));
        page.Children.Add(Item("GitHub Primer Octicons (mark-github-16)", "Copyright (c) GitHub, Inc.",
            Loc.T("GitHub リポジトリおよび GitHub Issues へのリンクボタンに公式の Invertocat マークを使用しています（MIT License。GitHub および Invertocat マークは GitHub, Inc. の商標です）。"),
            "https://github.com/primer/octicons"));
        page.Children.Add(Item("DokanNet (.NET wrapper for Dokan user-mode file system)",
            "Copyright (C) 2015 - 2019 Adrien J. <liryna.stark@gmail.com> and Maxime C. <maxime@islog.com>\nCopyright (c) 2007 Hiroki Asakawa\nCopyright (C) 2025 Dokan-dev\n(Optional user-installed Dokan Library — dokan2.dll / dokan2.sys — is separate external open-source software under LGPL / MIT and is not bundled with PlainDrive.)",
            Loc.T("仮想 USB ドライブ機能で利用する MIT ライセンスの .NET マネージド ラッパーです（MIT ライセンスの DokanNet とその依存ライブラリ LTRData.Extensions のみを同梱し、Dokan カーネル ドライバーや dokan2.dll は一切同梱しません。任意で Dokan Library v2 を別途導入した場合のみ Windows システムディレクトリから動的読み込みします）。"),
            "https://github.com/dokan-dev/dokan-dotnet"));
        page.Children.Add(Item("LTRData.Extensions / LTRData.Extensions.Native", "Copyright (c) 2011-2025 Olof Lagerkvist, LTR Data",
            Loc.T("DokanNet が利用する MIT ライセンスの .NET 補助ライブラリです。"),
            "https://github.com/LTRData/Library"));

        // ② the public specifications followed
        page.Children.Add(DocumentHeading(Loc.T("準拠している公開仕様"), top: 12));
        page.Children.Add(DocumentParagraph(Loc.T("Google ドライブ通信（OAuth 2.0 / PKCE・Drive API v3）および Windows エクスプローラー統合・仮想 USB マウントを以下の公開仕様に基づき C# で実装しています（他ソフトウェアのソースコード非転載）。")));
        page.Children.Add(Item("Google Drive API v3", Loc.T("Google 公式プロトコル仕様"),
            Loc.T("Google ログイン（OAuth 2.0 / PKCE）、中断後に再開できるアップロード、変更点だけを反映する差分同期。"),
            "https://developers.google.com/drive/api/v3/about-sdk"));

        // ③ the public references consulted (no code copied)
        page.Children.Add(DocumentHeading(Loc.T("設計・OS連携検証・UI・アイコン制作で参考にした公開資料（コード非転載）"), top: 12));
        page.Children.Add(DocumentParagraph(Loc.T("以下のオープンソース プロジェクトおよび公式ガイドラインは、Windows OS の挙動調査や UI・アイコン設計の参考として公開仕様・文書・Issue および参考 OSS の挙動を調査したものであり、他プロジェクトのソースコードや画像素材は一切転載していません。")));
        page.Children.Add(Item("Microsoft Windows-classic-samples — CloudMirror", "Microsoft · MIT License · Microsoft Learn (cldapi.h)",
            Loc.T("Windows クラウド ファイル API（cldapi.h）のプレースホルダー制御、Oplock 処理、ハイドレーション応答パターンの公式参照実装および技術文書。"),
            "https://github.com/microsoft/Windows-classic-samples/tree/main/Samples/CloudMirror"));
        page.Children.Add(Item("ownCloud / Nextcloud / Cryptomator", Loc.T("公開仕様・Issue・挙動の調査（コード非転載）"),
            Loc.T("Windows エクスプローラー連携（cfapi）におけるハイドレーション時のサイズ整合性、削除取り消しフラグ（IS_UNDELETE）、プレースホルダー識別子照合、Office 等の一時ファイル置換保存などのエッジケース検証において公開知見を参照しました。"),
            "https://github.com/owncloud/client", "https://github.com/nextcloud/desktop", "https://github.com/cryptomator/cryptomator"));
        page.Children.Add(Item("Microsoft WinUI 3 (microsoft-ui-xaml)", Loc.T("UI コントロール寸法・モーション設計の参考"),
            Loc.T("ドロップダウン等のコントロール寸法・配置・アニメーション挙動を Windows 11 標準に合わせるための設計参考として公開仕様・ソース挙動を参照しています（コード非転載）。"),
            "https://github.com/microsoft/microsoft-ui-xaml"));
        page.Children.Add(Item("Chromium", Loc.T("UI アニメーション設計の参考"),
            Loc.T("PlainDrive エクスプローラーのタブ開閉アニメーション（200 ミリ秒・二次イーズアウト曲線）の設計で TabContainer の挙動を参考にしています。"),
            "https://chromium.googlesource.com/chromium/src"));
        page.Children.Add(Item("yomiyasu (nanaism/yomiyasu)", Loc.T("日本語 UI テキストの可読性・余白設計の参考"),
            Loc.T("日本語 UI テキストの読みやすさ、見出しと本文の余白バランス、字間・改行設計の参考として参照しています（コード非転載）。"),
            "https://github.com/nanaism/yomiyasu"));
        page.Children.Add(Item(Loc.T("アプリアイコン制作参考およびシステム UI フォント"), Loc.T("Fluent Iconography・アイコン制作ワークフロー参考 / 独自ベクター描画・Windows 標準フォント"),
            Loc.T("水色の雲と USB コネクタのアイコンは、Windows 11 Fluent Iconography（48×48 キーライン比率）および公開アイコン制作ワークフローの知見を参考に、WPF ベクター幾何計算（Generate-AppIcon.ps1）で独自制作したものです（他プロジェクトの画像素材は非転載）。画面内の記号には（① の GitHub マークを除き）Windows 標準搭載の Segoe Fluent Icons / Segoe MDL2 Assets を使用しています。"),
            "https://github.com/RianStudio/app_logo_design_skill",
            "https://github.com/sergiobanhos/generate-icons",
            "https://github.com/microsoft/fluentui-system-icons"));

        // The MIT License's text, folded: it is the components', not PlainDrive's.
        var notices = EmbeddedText("THIRD-PARTY-NOTICES.txt");
        var start = notices.IndexOf("Permission is hereby granted", StringComparison.Ordinal);
        var end = start < 0 ? -1 : notices.IndexOf("SOFTWARE.", start, StringComparison.Ordinal);
        var license = start >= 0 && end > start ? notices[start..(end + "SOFTWARE.".Length)] : notices;
        var mit = new StackPanel();
        mit.Children.Add(DocumentCaption(Loc.T("上記のうち MIT License が適用される外部コンポーネント（.NET のオープンソース部分・Vanara・GitHub Octicons・DokanNet・LTRData.Extensions）に対する MIT License の原文です。PlainDrive 本体および上記の Microsoft ライセンス対象 Windows ネイティブランタイムバイナリには適用されません。")));
        mit.Children.Add(new Border { Height = 8 });
        foreach (var paragraph in license.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var joined = new StringBuilder();
            foreach (var line in paragraph.Split('\n')) Join(joined, line.Trim());
            mit.Children.Add(DocumentParagraph(joined.ToString(), 10));
        }
        page.Children.Add(new Border { Height = 8 });
        page.Children.Add(DocumentFold(Loc.T("MIT License 対象の外部コンポーネント（.NET OSS 部分 / Vanara / GitHub Octicons / DokanNet / LTRData.Extensions）の MIT License 原文を表示"), mit));
        return page;
    }

    /// <summary>
    /// The web pages of an entry of the notices, one per line as links (only these fixed https addresses): a click opens
    /// it in the user's browser. Words of a TextBlock, as the rest of the document.
    /// </summary>
    internal static TextBlock DocumentLinks(IEnumerable<string> urls)
    {
        var block = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        var first = true;
        foreach (var url in urls)
        {
            if (!url.StartsWith("https://", StringComparison.Ordinal)) continue;
            if (!first) block.Inlines.Add(new System.Windows.Documents.LineBreak());
            first = false;
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(url)) { NavigateUri = new Uri(url), ToolTip = url };
            link.RequestNavigate += (_, e) =>
            {
                e.Handled = true;
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { Console.Error.WriteLine($"Could not open a link: {error.Message}"); }
            };
            block.Inlines.Add(link);
        }
        return block;
    }

    // ---------------------------------------------------------------- support and sanitized diagnostics

    private const int DiagnosticLogMaxLines = 60;
    private const int DiagnosticLogReadTailBytes = 64 * 1024;

    [GeneratedRegex(@"([A-Za-z]:[\\/]+Users[\\/]+)[^\\/\s""'<>|:,;)\]}]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfilePathPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9])S-1-\d+(?:-\d+){2,}", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsSidPattern();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailAddressPattern();

    [GeneratedRegex(@"googledrive:[A-Za-z0-9_\-]+", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleDriveLocationPattern();

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9._\-~+/]+=*|GOCSPX-[A-Za-z0-9_\-]+|ya29\.[A-Za-z0-9._\-]+|1//[A-Za-z0-9._\-]+")]
    private static partial Regex AuthTokenPattern();

    [GeneratedRegex(@"(?i)(""?(?:access_token|refresh_token|id_token|client_secret|password|masterkey|recovery_key)""?\s*[:=]\s*""?)[^""\s,&}\]]+")]
    private static partial Regex SecretFieldPattern();

    /// <summary>"トラブル解決・お問い合わせ": AI-first troubleshooting prompt, contact form &amp; GitHub Issues links, and explicit-copy sanitized diagnostic preview.</summary>
    private void ShowSupport() => Dialogs.ShowDocument(DialogOwner, Loc.T("トラブル解決・お問い合わせ"), SupportDocument(DialogOwner));

    /// <summary>Localized support guide URL with the user's current UI language query parameter.</summary>
    internal static string LocalizedSupportUrl => Windows.AppUpdater.SupportUrl + "?lang=" + Uri.EscapeDataString(Loc.EffectiveLanguage);

    /// <summary>Localized contact and feedback form URL with the user's current UI language query parameter.</summary>
    internal static string LocalizedContactUrl => Windows.AppUpdater.ContactUrl + "?lang=" + Uri.EscapeDataString(Loc.EffectiveLanguage);

    /// <summary>Localized contact form URL with <c>&amp;diag=1</c> to display the clipboard diagnostic banner when the user has copied diagnostics.</summary>
    internal static string LocalizedContactUrlWithDiagnostic => LocalizedContactUrl + "&diag=1";

    /// <summary>
    /// Builds the in-app support document: (1) AI-first self-troubleshooting prompt + guide link, (2) Contact form &amp; GitHub Issues for
    /// feedback and unresolved bugs (and Microsoft Store note for billing), and (3) a visual preview of sanitized troubleshooting metadata
    /// and recent log lines. Never touches the clipboard automatically: copying happens only when the user explicitly clicks
    /// a copy button.
    /// </summary>
    internal static StackPanel SupportDocument(Window? owner = null, string? logFolder = null)
    {
        var page = new StackPanel();
        var reportText = BuildDiagnosticReport(logFolder);
        var aiPromptText = BuildAiSupportPrompt(reportText);
        var supportUrl = LocalizedSupportUrl;
        var contactUrl = LocalizedContactUrl;
        var contactWithDiagUrl = LocalizedContactUrlWithDiagnostic;
        var diagnosticCopied = false;

        // Card 1: Ask AI first (recommended) — explicit copy prompt + troubleshooting guide in browser.
        var aiCard = new StackPanel();
        aiCard.Children.Add(DocumentHeading(Loc.T("1. まずは AI に聞いて原因と対処法を確認する（推奨）")));
        aiCard.Children.Add(DocumentParagraph(Loc.T("PlainDrive は AI 向けの公式仕様書（llms.txt）とソースコードを公開しています。下の「AI相談用テキストをコピー」を押して普段お使いの AI（ChatGPT・Claude・Gemini 等）に貼り付けて質問すると、設定ミスや使い方の疑問の原因と対処法を素早く確認できます。"), bottom: 10));
        var aiButtons = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        var copyAiPrompt = CopyButton(Loc.T("AI相談用テキストをコピー"), aiPromptText, new Thickness(14, 6, 14, 6));
        copyAiPrompt.HorizontalAlignment = HorizontalAlignment.Left;
        copyAiPrompt.VerticalAlignment = VerticalAlignment.Center;
        copyAiPrompt.Margin = new Thickness(0, 0, 8, 6);
        System.Windows.Automation.AutomationProperties.SetAutomationId(copyAiPrompt, "CopyAiSupportPromptButton");
        var openGuide = DocumentActionButton(owner, Loc.T("トラブル対処ガイドを開く"),
            () => OpenBrowserUrl(owner, supportUrl), glyph: "\uE774");
        aiButtons.Children.Add(copyAiPrompt);
        aiButtons.Children.Add(openGuide);
        aiCard.Children.Add(aiButtons);
        page.Children.Add(DocumentCard(aiCard, bottom: 12));

        // Card 2: Contact form & GitHub Issues (browser only, zero app network requests).
        var issuesCard = new StackPanel();
        issuesCard.Children.Add(DocumentHeading(Loc.T("2. お問い合わせフォーム・不具合報告")));
        issuesCard.Children.Add(DocumentParagraph(Loc.T("機能のご要望・ご意見や、GitHub アカウントをお持ちでない方の不具合報告は「お問い合わせフォーム」からお送りください（個人開発のため原則として個別返信は行っていませんが、すべて確認し改善に反映します）。公開でのバグ報告は GitHub Issues もご利用いただけます。なお、購入・決済・領収書・返金は Microsoft Store サポートが窓口です。"), bottom: 10));
        var issuesButtons = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        var openContact = DocumentActionButton(owner, Loc.T("お問い合わせフォームを開く"),
            () => OpenBrowserUrl(owner, diagnosticCopied ? contactWithDiagUrl : contactUrl), accent: true, glyph: "\uE715");
        System.Windows.Automation.AutomationProperties.SetAutomationId(openContact, "OpenContactFormButton");
        var openIssues = DocumentActionButton(owner, Loc.T("GitHub Issues を開く"),
            () => OpenBrowserUrl(owner, Windows.AppUpdater.IssuesUrl), accent: false, icon: GitHubMarkIcon());
        System.Windows.Automation.AutomationProperties.SetAutomationId(openIssues, "OpenGitHubIssuesButton");
        issuesButtons.Children.Add(openContact);
        issuesButtons.Children.Add(openIssues);
        issuesCard.Children.Add(issuesButtons);
        page.Children.Add(DocumentCard(issuesCard, bottom: 12));

        // Card 3: Sanitized diagnostic report preview + explicit copy button + log folder shortcut.
        var diagnostics = new StackPanel();
        diagnostics.Children.Add(DocumentHeading(Loc.T("診断情報と動作ログ")));
        var notice = DocumentNotice(Loc.T("メールアドレス・ドライブ名・ファイル名などの個人情報は含まれません。"));
        notice.Margin = new Thickness(0, 0, 0, 12);
        diagnostics.Children.Add(notice);

        var diagButtons = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var copy = CopyButton(Loc.T("診断ログのみコピー"), reportText, new Thickness(14, 6, 14, 6));
        copy.Click += (_, _) => diagnosticCopied = true;
        copy.HorizontalAlignment = HorizontalAlignment.Left;
        copy.VerticalAlignment = VerticalAlignment.Center;
        copy.Margin = new Thickness(0, 0, 8, 6);
        System.Windows.Automation.AutomationProperties.SetAutomationId(copy, "CopyDiagnosticReportButton");
        var openLogs = DocumentActionButton(owner, Loc.T("ログフォルダーを開く"), () => OpenLogFolder(owner), glyph: "\uE8B7");
        diagButtons.Children.Add(copy);
        diagButtons.Children.Add(openLogs);
        diagnostics.Children.Add(diagButtons);

        var previewText = new TextBlock
        {
            Text = reportText,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(12, 10, 12, 10)
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(previewText, "DiagnosticReportPreview");
        var previewScroll = new ScrollViewer
        {
            Content = previewText,
            MaxHeight = 240,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var previewFrame = new Border
        {
            Child = previewScroll,
            Margin = new Thickness(0, 2, 0, 4),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1)
        };
        previewFrame.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        previewFrame.SetResourceReference(Border.BackgroundProperty, "LayerFillColorDefaultBrush");
        diagnostics.Children.Add(previewFrame);
        page.Children.Add(DocumentCard(diagnostics, bottom: 0));
        return page;
    }

    /// <summary>
    /// Builds a ready-to-paste AI troubleshooting prompt referencing CryptDrive's public specification (<c>llms.txt</c>)
    /// and Google API setup guide, followed by a symptom placeholder and the sanitized diagnostic report.
    /// Uses Japanese when CryptDrive is displayed in Japanese, and English otherwise.
    /// </summary>
    internal static string BuildAiSupportPrompt(string reportText)
    {
        if (Loc.EffectiveLanguage == Loc.Source)
        {
            return string.Join("\n",
            [
                "Windows アプリ「PlainDrive」（Google ドライブを通常の非暗号化仮想 USB ドライブ／エクスプローラー統合ドライブとしてマウントするクライアント）について質問があります。",
                "まず以下の公式ドキュメントを参照したうえで、原因と解決手順を分かりやすく教えてください。",
                $"- 公式仕様（llms.txt）: {AppBrand.SiteBaseUrl}/llms.txt",
                $"- Google API 設定・トラブル対処: {AppBrand.SiteBaseUrl}/google-api-setup-guide.md",
                "",
                "[起きている症状 / Describe what happened]: ",
                "",
                "--- 診断情報（個人情報なし） ---",
                reportText
            ]);
        }

        return string.Join("\n",
        [
            "I need help troubleshooting PlainDrive (a Windows client that mounts Google Drive directly as a plain virtual USB drive or Explorer cloud folder).",
            "Please consult these official docs first, then explain the likely cause and step-by-step fix:",
            $"- Official specification (llms.txt): {AppBrand.SiteBaseUrl}/llms.txt",
            $"- Google API setup & troubleshooting: {AppBrand.SiteBaseUrl}/google-api-setup-guide.md",
            "",
            "[起きている症状 / Describe what happened]: ",
            "",
            "--- Sanitized diagnostics (no personal data) ---",
            reportText
        ]);
    }

    private static Button DocumentActionButton(Window? owner, string text, Action click, bool accent = false, string? glyph = null, UIElement? icon = null)
    {
        object content = text;
        if (icon is not null || glyph is not null)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(icon ?? new TextBlock { Text = glyph, FontFamily = IconFont, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            content = panel;
        }
        var button = new Button { Content = content, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 6) };
        if (accent && (owner?.TryFindResource("AccentButtonStyle") ?? Application.Current?.TryFindResource("AccentButtonStyle")) is Style style)
            button.Style = style;
        System.Windows.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    private static void OpenBrowserUrl(Window? owner, string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Dialogs.Message(owner, Loc.T("開けませんでした"), error.Message);
        }
    }

    internal static string ResolveLogFolderForExplorer(string? logFolder = null, string? localAppData = null, string? familyName = null, bool? isStorePackage = null)
    {
        var folder = logFolder ?? Windows.AppLog.Folder;
        if (isStorePackage ?? Windows.MsixPackage.IsStorePackage)
        {
            var baseLocal = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var family = familyName ?? Windows.MsixPackage.CurrentFamilyName() ?? Windows.MsixPackage.StoreFamilyName;
            if (!string.IsNullOrEmpty(baseLocal) && !string.IsNullOrEmpty(family))
            {
                var virtualized = Path.Combine(baseLocal, "Packages", family, "LocalCache", "Local", AppBrand.AppDataFolderName, "logs");
                if (Directory.Exists(virtualized)) return virtualized;
            }
        }
        return folder;
    }

    private static void OpenLogFolder(Window? owner)
    {
        try
        {
            Directory.CreateDirectory(Windows.AppLog.Folder);
            System.Diagnostics.Process.Start(Windows.SystemPrograms.Explorer(ResolveLogFolderForExplorer()));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Dialogs.Message(owner, Loc.T("開けませんでした"), error.Message);
        }
    }

    /// <summary>
    /// Builds a privacy-safe diagnostic summary (version, packaging, edition, OS, language/theme, account &amp; vault counts)
    /// plus up to the last 60 sanitized lines of today's log file. Never includes passwords, keys, tokens, vault names/IDs,
    /// Drive folder IDs, file names, email addresses, or Windows usernames.
    /// </summary>
    internal static string BuildDiagnosticReport(string? logFolder = null)
    {
        var settings = AppSettings.Load();
        var packaging = Windows.MsixPackage.IsStorePackage ? "Store MSIX" : "Unpackaged";
        var edition = Windows.StoreLicense.IsLicensed ? "Full" : "Trial";
        var arch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
        var theme = AppTheme.Normalize(settings.Theme) is { Length: > 0 } namedTheme ? namedTheme : "Auto";
        var apiClient = Google.GoogleAccount.HasOwnClient ? "registered" : "none";
        var activeAccounts = Google.GoogleAccounts.Current.ActiveSessions.Count;
        var totalVaults = settings.Vaults.Count;
        var connectedDrives = settings.Vaults.Count(NativeUnlock.IsConnected);
        var explorerSyncVaults = settings.Vaults.Count(vault => vault.ExplorerSync);

        var scrubbers = BuildDiagnosticScrubbers(settings);
        var lines = ReadRecentLogLines(logFolder ?? Windows.AppLog.Folder, DiagnosticLogMaxLines);

        var report = new StringBuilder();
        report.AppendLine($"{AppBrand.Name}: {Windows.AppUpdater.CurrentVersion} ({packaging}, Edition: {edition})");
        report.AppendLine($"OS: Windows {Environment.OSVersion.Version} ({arch})");
        report.AppendLine($"Language / Theme: {Loc.EffectiveLanguage} / {theme}");
        report.AppendLine($"Google API client: {apiClient}, Active accounts: {activeAccounts}");
        report.AppendLine($"Drives: {totalVaults} (connected: {connectedDrives}, Explorer sync enabled: {explorerSyncVaults}, Google Docs shortcuts: {settings.ShowGoogleDocsShortcuts})");
        report.AppendLine($"Recent log (last <= {DiagnosticLogMaxLines} sanitized lines):");
        if (lines.Count == 0)
            report.AppendLine("(none)");
        else
            foreach (var line in lines)
                report.AppendLine(SanitizeDiagnosticLine(line, scrubbers));
        return report.ToString().TrimEnd();
    }

    internal readonly record struct DiagnosticScrubber(string Value, string Replacement, Regex? Pattern = null);

    internal static List<DiagnosticScrubber> BuildDiagnosticScrubbers(AppSettings settings, string? userProfile = null, string? gcpProject = null)
    {
        var map = new Dictionary<string, DiagnosticScrubber>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value, string replacement, int minLength = 1, bool wordBoundaryWhenShort = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var trimmed = value.Trim();
            if (trimmed.Length < minLength) return;
            Regex? pattern = wordBoundaryWhenShort && trimmed.Length < 6
                ? new Regex(@"(?<![\p{L}\p{N}])" + Regex.Escape(trimmed) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                : null;
            map.TryAdd(trimmed, new DiagnosticScrubber(trimmed, replacement, pattern));
        }

        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add(profile, "<user-profile>", minLength: 4);
        if (!string.IsNullOrWhiteSpace(profile) && profile.Contains('\\'))
            Add(profile.Replace('\\', '/'), "<user-profile>", minLength: 4);
        Add(gcpProject ?? Google.GoogleAccount.Project, "<gcp-project>", minLength: 4);

        foreach (var vault in settings.Vaults)
        {
            Add(vault.SyncFolder, "<vault-folder>");
            Add(vault.EncryptedFolder, "<vault-location>");
            if (vault.EncryptedFolder.StartsWith(Vault.VaultStorage.GoogleDrivePrefix, StringComparison.OrdinalIgnoreCase))
                Add(vault.EncryptedFolder[Vault.VaultStorage.GoogleDrivePrefix.Length..], "<drive-id>", minLength: 6);
            Add(vault.DrivePath, "<drive-path>");
            Add(vault.Id, "<vault-id>", minLength: 6);
            if (!string.Equals(vault.Name.Trim(), AppBrand.Name, StringComparison.OrdinalIgnoreCase))
                Add(vault.Name, "<drive>", minLength: 2, wordBoundaryWhenShort: true);
        }
        foreach (var session in Google.GoogleAccounts.Current.Sessions)
            Add(session.Identity.Sub, "<account-id>", minLength: 6);

        return map.Values.OrderByDescending(entry => entry.Value.Length).ToList();
    }

    internal static string SanitizeDiagnosticLine(string line, IReadOnlyList<DiagnosticScrubber> scrubbers)
    {
        if (string.IsNullOrEmpty(line)) return line;
        var clean = SecretFieldPattern().Replace(line, "$1<redacted>");
        clean = AuthTokenPattern().Replace(clean, match => match.Groups[1].Success ? match.Groups[1].Value + "<redacted>" : "<redacted>");
        clean = GoogleDriveLocationPattern().Replace(clean, "googledrive:<id>");
        foreach (var scrubber in scrubbers)
        {
            clean = scrubber.Pattern is not null
                ? scrubber.Pattern.Replace(clean, scrubber.Replacement)
                : clean.Replace(scrubber.Value, scrubber.Replacement, StringComparison.OrdinalIgnoreCase);
        }
        clean = UserProfilePathPattern().Replace(clean, "$1<user>");
        clean = WindowsSidPattern().Replace(clean, "<sid>");
        clean = EmailAddressPattern().Replace(clean, "<email>");
        return clean;
    }

    private static IReadOnlyList<string> ReadRecentLogLines(string logFolder, int maxLines)
    {
        try
        {
            var today = Path.Combine(logFolder, $"{AppBrand.Name}-{DateTime.Now:yyyy-MM-dd}.log");
            string? logPath = File.Exists(today) ? today : null;
            if (logPath is null && Directory.Exists(logFolder))
                logPath = new DirectoryInfo(logFolder).EnumerateFiles($"{AppBrand.Name}-*.log")
                    .OrderByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault()?.FullName;
            if (logPath is null) return [];

            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var seeked = stream.Length > DiagnosticLogReadTailBytes;
            if (seeked) stream.Seek(-DiagnosticLogReadTailBytes, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: !seeked);
            if (seeked) _ = reader.ReadLine();
            var tail = new Queue<string>(maxLines + 1);
            while (reader.ReadLine() is { } line)
            {
                if (tail.Count == maxLines) tail.Dequeue();
                tail.Enqueue(line);
            }
            return [.. tail];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
