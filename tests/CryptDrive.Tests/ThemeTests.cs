#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CryptDrive.Localization;
using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The look chosen in "全般" ("外観（テーマ）"): saved in settings.json ("" follows Windows, "Light", "Dark"), mapped to
/// WPF's theme and to the dark frame Windows draws, and changed from the list on "全般" at once. The settings are a file of
/// the test's own; nothing of this PC's is read or written.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class ThemeTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "theme", Guid.NewGuid().ToString("N"));

    public ThemeTests() => AppSettings.PathForTesting.Value = Path.Combine(_root, "settings.json");

    public void Dispose()
    {
        AppTheme.Start(AppTheme.FollowWindows);
        AppSettings.PathForTesting.Value = null;
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("System", "")]
    [InlineData("Light", "Light")]
    [InlineData("Dark", "Dark")]
    [InlineData("dark", "Dark")]
    [InlineData("Sepia", "")]
    public void The_theme_is_saved_and_an_unknown_one_follows_Windows(string saved, string expected)
    {
        Directory.CreateDirectory(_root);
        // (as an older or newer version, or a hand edit, may have left it in the file)
        File.WriteAllText(AppSettings.SettingsPath, $$"""{ "Theme": "{{saved}}", "Language": "en" }""");
        var read = AppSettings.Load();
        Assert.Equal(expected, read.Theme);
        Assert.Equal("en", read.Language);
        // Round trip: what is saved is read back as it is.
        (read with { Theme = AppTheme.Dark }).Save();
        Assert.Equal(AppTheme.Dark, AppSettings.Load().Theme);
        (AppSettings.Load() with { Theme = AppTheme.FollowWindows }).Save();
        Assert.Equal(AppTheme.FollowWindows, AppSettings.Load().Theme);
    }

    [Fact]
    public void A_new_settings_file_follows_Windows() => Assert.Equal(AppTheme.FollowWindows, new AppSettings().Theme);

    [Fact]
    public void Each_choice_maps_to_WPFs_theme_and_to_the_dark_frame()
    {
        Assert.Equal(ThemeMode.System, AppTheme.ToThemeMode(""));
        Assert.Equal(ThemeMode.System, AppTheme.ToThemeMode("System"));
        Assert.Equal(ThemeMode.System, AppTheme.ToThemeMode(null));
        Assert.Equal(ThemeMode.Light, AppTheme.ToThemeMode("Light"));
        Assert.Equal(ThemeMode.Dark, AppTheme.ToThemeMode("Dark"));
        Assert.True(ModernChrome.IsDark("Dark"));
        Assert.False(ModernChrome.IsDark("Light"));
        // Following Windows: as Windows' own setting for apps says.
        Assert.Equal(ModernChrome.WindowsIsDark(), ModernChrome.IsDark(""));
        Assert.Equal(ModernChrome.WindowsIsDark(), ModernChrome.IsDark("System"));
        // The look in use is the one IsDark() answers for.
        Assert.Equal(ThemeMode.Dark, AppTheme.Start("Dark"));
        Assert.True(ModernChrome.IsDark());
        Assert.Equal(ThemeMode.Light, AppTheme.Start("Light"));
        Assert.False(ModernChrome.IsDark());
        Assert.Equal(ThemeMode.System, AppTheme.Start(""));
        Assert.Equal(ModernChrome.WindowsIsDark(), ModernChrome.IsDark());
    }

    [Fact]
    public void Choosing_a_look_on_General_saves_it_and_uses_it_at_once()
    {
        var changes = 0;
        void Count() => changes++;
        AppTheme.Changed += Count;
        try
        {
            new AppSettings().Save();
            WindowPagesTests.OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);
                AppSettings.PathForTesting.Value = Path.Combine(_root, "settings.json");
                Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
                var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    var page = window.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                    // Not a list of words: a bar of three icons, as websites switch their look (☀, ☾, the PC's screen).
                    Assert.DoesNotContain(All<ComboBox>(page), box => System.Windows.Automation.AutomationProperties.GetAutomationId(box) == "ThemePicker");
                    var picker = ThemeButtons(page);
                    Assert.Equal(["ライト", "ダーク", "自動（Windows の設定）"], picker.Select(button => System.Windows.Automation.AutomationProperties.GetName(button)));
                    Assert.Equal(["ライト", "ダーク", "自動（Windows の設定）"], picker.Select(button => (string)button.ToolTip));
                    Assert.Equal(["\uE706", "\uE708", "\uE7F4"], picker.Select(button => ((TextBlock)button.Content).Text));
                    Assert.Equal(["ThemeLight", "ThemeDark", "ThemeAuto"], picker.Select(System.Windows.Automation.AutomationProperties.GetAutomationId));
                    Assert.All(picker, button => Assert.Equal(CryptDriveWindow.IconFont, ((TextBlock)button.Content).FontFamily));
                    // (Windows' look is the one in use: only its icon is chosen)
                    Assert.Equal([false, false, true], picker.Select(button => button.IsChecked == true));
                    // A small bar of its own width (not stretched to the list of languages under it), at the right of its
                    // row as the list is: three 34 × 24 segments that fill it top to bottom, 114 wide in all.
                    var bar = All<Border>(page).Single(border => System.Windows.Automation.AutomationProperties.GetAutomationId(border) == "ThemePicker");
                    Assert.Equal(32, bar.Height);
                    var languages = All<ComboBox>(page).Single(box => box.Items.Cast<ComboBoxItem>().Any(item => (string)item.Content == "自動"));
                    // (the list of languages as wide as its own choices: FittedComboBox; the bar its own 114 DIP)
                    Assert.IsType<FittedComboBox>(languages);
                    Assert.Equal(HorizontalAlignment.Right, bar.HorizontalAlignment);
                    bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var barWidth = bar.DesiredSize.Width - bar.Margin.Left - bar.Margin.Right;
                    Assert.Equal(114, barWidth, 0.5);
                    Assert.Equal(1, Grid.GetColumn(bar));
                    Assert.Equal(1, Grid.GetColumn(languages));
                    Assert.All(picker, button =>
                    {
                        Assert.Null(button.Style);
                        Assert.Equal((CryptDriveWindow.ThemeSegmentWidth, CryptDriveWindow.ThemeSegmentHeight), (button.Width, button.Height));
                        Assert.Equal(VerticalAlignment.Stretch, button.VerticalAlignment);
                    });
                    Assert.Equal([0.0, 2.0, 2.0], picker.Select(button => button.Margin.Left));
                    // (32 high: the 1 px outline and 3 px of room around the 24 px segments, top and bottom)
                    Assert.Equal(32, bar.BorderThickness.Top + bar.Padding.Top + CryptDriveWindow.ThemeSegmentHeight + bar.Padding.Bottom + bar.BorderThickness.Bottom);
                    // The chosen one is a raised pill (white with a faint outline when light), not a flat accent fill;
                    // the others are clear.
                    var (lightPill, lightEdge) = CryptDriveWindow.ThemePill(dark: false);
                    Assert.Equal(Colors.White, lightPill.Color);
                    Assert.Equal(Color.FromArgb(0x1F, 0, 0, 0), lightEdge.Color);
                    var (darkPill, darkEdge) = CryptDriveWindow.ThemePill(dark: true);
                    Assert.Equal(Color.FromRgb(0x3B, 0x3B, 0x3B), darkPill.Color);
                    Assert.Equal(Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF), darkEdge.Color);
                    // (the app's look decides: Windows' here) One pill behind the icons, under the chosen one (no face of
                    // its own on the buttons, so no square ever covers it).
                    var chosen = picker[2];
                    var (pill, edge) = ModernChrome.IsDark() ? (darkPill, darkEdge) : (lightPill, lightEdge);
                    var selection = Pill(page);
                    Assert.Equal(pill.Color, ((SolidColorBrush)selection.Background).Color);
                    Assert.Equal(edge.Color, ((SolidColorBrush)selection.BorderBrush).Color);
                    Assert.Equal((CryptDriveWindow.ThemeSegmentWidth, CryptDriveWindow.ThemeSegmentHeight, new Thickness(1), false), (selection.Width, selection.Height, selection.BorderThickness, selection.IsHitTestVisible));
                    Assert.Equal(72, ((TranslateTransform)selection.RenderTransform).X);
                    Assert.Equal(((SolidColorBrush)chosen.FindResource("AccentTextFillColorPrimaryBrush")).Color, ((SolidColorBrush)chosen.Foreground).Color);
                    Assert.All(picker, button => Assert.Equal(Colors.Transparent, ((SolidColorBrush)button.Background).Color));
                    Assert.Equal([0.0, 36.0, 72.0], CryptDriveWindow.ThemeOrder.Select(CryptDriveWindow.ThemeSegmentX));
                    // "表示と言語" holds the look and the language, in one card.
                    Assert.Contains(All<TextBlock>(page), block => block.Text == "表示と言語");
                    Assert.DoesNotContain(All<TextBlock>(page), block => block.Text == "言語");
                    var size = Measured(page);
                    var from = 72.0;
                    foreach (var (index, theme, dark) in new[] { (1, AppTheme.Dark, (bool?)true), (0, AppTheme.Light, false), (2, AppTheme.FollowWindows, null) })
                    {
                        // One click on its icon: chosen, saved and used at once; the others are not chosen. The pill slides
                        // at once from where it was to the icon chosen (the page may stay: the look need not change).
                        picker[index].IsChecked = true;
                        Assert.Equal(Enumerable.Range(0, 3).Select(other => other == index), picker.Select(button => button.IsChecked == true));
                        Assert.Equal(theme, AppSettings.Load().Theme);
                        Assert.Equal(theme, AppTheme.Current);
                        Assert.Equal(dark ?? ModernChrome.WindowsIsDark(), ModernChrome.IsDark());
                        Assert.Equal((from, index * 36.0), window.LastThemeSlideForTesting);
                        Assert.Equal(index * 36.0, (double)((TranslateTransform)selection.RenderTransform).GetAnimationBaseValue(TranslateTransform.XProperty));
                        // (the switch keeps its size: only the pill moves)
                        Assert.Equal(size, Measured(page));
                        // Built again in the new look just after the click: the new switch's pill slides from the look before.
                        var rebuilt = window.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                        Assert.Equal((from, index * 36.0), window.LastThemeSlideForTesting);
                        Assert.Equal(index * 36.0, (double)((TranslateTransform)Pill(rebuilt).RenderTransform).GetAnimationBaseValue(TranslateTransform.XProperty));
                        Assert.Equal(size, Measured(rebuilt));
                        from = index * 36.0;
                    }
                    // A page built later (not just after a click) places the pill at once, without a slide.
                    var slides = window.LastThemeSlideForTesting;
                    window.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                    Assert.Equal(slides, window.LastThemeSlideForTesting);
                    // Built again, the page shows the saved look.
                    (AppSettings.Load() with { Theme = AppTheme.Dark }).Save();
                    var again = window.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                    Assert.Equal([false, true, false], ThemeButtons(again).Select(button => button.IsChecked == true));
                }
                finally
                {
                    window.AllowClose = true;
                    window.Close();
                    Google.GoogleAccount.SignedInForTesting.Value = null;
                }
            });
            // Auto → dark → light → auto: the look changes twice (once of auto → dark and light → auto is the look
            // Windows has already); a choice that looks the same leaves the pages as they are.
            Assert.Equal(2, changes);
        }
        finally { AppTheme.Changed -= Count; }
    }

    /// <summary>The pill under the chosen icon of "外観（テーマ）".</summary>
    private static Border Pill(DependencyObject page) =>
        All<Border>(All<Border>(page).Single(border => System.Windows.Automation.AutomationProperties.GetAutomationId(border) == "ThemePicker"))
            .Single(border => System.Windows.Automation.AutomationProperties.GetAutomationId(border) == "ThemeSelectionPill");

    /// <summary>The switch's size as laid out.</summary>
    private static Size Measured(DependencyObject page)
    {
        var bar = All<Border>(page).Single(border => System.Windows.Automation.AutomationProperties.GetAutomationId(border) == "ThemePicker");
        bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return bar.DesiredSize;
    }

    /// <summary>The three icons of "外観（テーマ）" on a page, in their order.</summary>
    private static List<RadioButton> ThemeButtons(DependencyObject page) =>
        All<RadioButton>(All<Border>(page).Single(border => System.Windows.Automation.AutomationProperties.GetAutomationId(border) == "ThemePicker")).ToList();

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }
}
