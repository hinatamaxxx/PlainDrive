#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using CryptDrive.Explorer;
using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// What the live desktop check on small and common screens found: the size the windows open with on a small work
/// area, the bar at the top of "保管庫" in a narrow window, and the rows of CryptDrive's explorer.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class WindowSizingTests
{
    /// <summary>
    /// The window opens 924 × 612, low enough for 16:9 screens with generous room to spare: a 1920 × 1080 screen at
    /// 150 % / 3840 × 2160 at 300 % (1280 × 720, 672 px under the taskbar, the most common laptop in Japan), a 1920 ×
    /// 1080 screen at 125 % (816 px) and a 1366 × 768 laptop (720 px) all get it whole, with at least
    /// <see cref="CryptDriveWindow.ScreenMargin"/> free above and below (30 px each on 672 px); an even shorter screen
    /// gets the work area less a smaller margin (never under <see cref="CryptDriveWindow.SmallScreenMargin"/>):
    /// the window never touches the screen's edges nor reaches under the taskbar.
    /// </summary>
    [Theory]
    // (3840 × 2400 at 300 %: 1280 × 752)
    [InlineData(1280, 752, 924, 612)]
    // (1920 × 1080 at 125 %: 1536 × 816)
    [InlineData(1536, 816, 924, 612)]
    // (1920 × 1080 at 150 %, 3840 × 2160 at 300 %: 1280 × 672 — fits whole with 30 px free above and below)
    [InlineData(1280, 672, 924, 612)]
    // (1366 × 768 at 100 %)
    [InlineData(1366, 720, 924, 612)]
    // (1024 × 768 at 100 %)
    [InlineData(1024, 720, 924, 612)]
    // (1920 × 1200 at 100 %, 16:10)
    [InlineData(1920, 1152, 924, 612)]
    // (shorter work area where SmallScreenMargin clamping applies: 600 - 2 * 8 = 584)
    [InlineData(1024, 600, 924, 584)]
    public void TheWindowOpensAsLargeAsTheWorkAreaAllows(double areaWidth, double areaHeight, double width, double height)
    {
        Assert.Equal((924.0, 612.0), (CryptDriveWindow.DefaultWidth, CryptDriveWindow.DefaultHeight));
        var (fittedWidth, fittedHeight, minWidth, minHeight) =
            CryptDriveWindow.FittedSize(CryptDriveWindow.DefaultWidth, CryptDriveWindow.DefaultHeight, 680, 480, areaWidth, areaHeight);
        Assert.Equal(width, fittedWidth);
        Assert.Equal(height, fittedHeight);
        Assert.Equal(680, minWidth);
        Assert.Equal(480, minHeight);
        Assert.True(fittedHeight <= areaHeight - 2 * CryptDriveWindow.SmallScreenMargin);
        Assert.True(fittedWidth <= areaWidth - 2 * CryptDriveWindow.SmallScreenMargin);
        // (a screen with room keeps the whole margin free above and below)
        if (areaHeight >= CryptDriveWindow.DefaultHeight + 2 * CryptDriveWindow.ScreenMargin)
            Assert.True(fittedHeight <= areaHeight - 2 * CryptDriveWindow.ScreenMargin);
    }

    /// <summary>
    /// Where the window goes in its monitor's work area: left where it is while it lies inside; moved in just enough when
    /// it reaches under the taskbar or off the screen (a 16:10 screen changed to 16:9 while it was hidden, a monitor that
    /// is gone); in the middle the first time; and a window larger than the work area at its top left.
    /// </summary>
    [Fact]
    public void TheWindowIsKeptInsideTheWorkArea()
    {
        var laptop = new Rect(0, 0, 1280, 672);
        // (inside: stays)
        Assert.Equal(new Rect(100, 30, 924, 612), ModernChrome.Placement(new Rect(100, 30, 924, 612), laptop, 16, center: false));
        // (left at Top 300 on a 16:10 screen, now 16:9: its bottom was under the taskbar)
        var moved = ModernChrome.Placement(new Rect(100, 300, 924, 612), laptop, 16, center: false);
        Assert.Equal(new Rect(100, 44, 924, 612), moved);
        Assert.True(moved.Bottom <= laptop.Bottom && moved.Right <= laptop.Right);
        // (on a monitor at the right that is gone)
        var desk = new Rect(0, 0, 1920, 1040);
        Assert.Equal(new Rect(1920 - 924 - 16, 200, 924, 612), ModernChrome.Placement(new Rect(3000, 200, 924, 612), desk, 16, center: false));
        // (a monitor at the left, with negative coordinates)
        var left = new Rect(-1536, 0, 1536, 816);
        Assert.Equal(new Rect(-1536 + 16, 16, 924, 612), ModernChrome.Placement(new Rect(-2000, -50, 924, 612), left, 16, center: false));
        // (the first time: in the middle of the monitor's work area)
        var second = new Rect(1920, 0, 1536, 816);
        Assert.Equal(new Rect(1920 + 306, 102, 924, 612), ModernChrome.Placement(new Rect(0, 0, 924, 612), second, 16, center: true));
        // (larger than the work area: at its top left, the caption strip on the screen)
        Assert.Equal(new Rect(0, 0, 924, 612), ModernChrome.Placement(new Rect(-300, 400, 924, 612), new Rect(0, 0, 800, 600), 16, center: false));
    }

    /// <summary>
    /// A window with a handle (not shown) far off every screen is brought into the work area of its nearest monitor,
    /// in the window's own units (<see cref="ModernChrome.WorkAreaOf"/>), and a window larger than that work area shrinks
    /// to fit it.
    /// </summary>
    [Fact]
    public void AWindowOffTheScreenIsBroughtBack()
    {
        WindowPagesTests.OnSta(() =>
        {
            var window = new Window
            {
                Width = 420, Height = 300, Left = -20000, Top = -20000, WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false, ShowActivated = false
            };
            try
            {
                _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                ModernChrome.KeepInWorkArea(window);
                var area = ModernChrome.WorkAreaOf(window);
                Assert.True(area.Width > 0 && area.Height > 0);
                var bounds = new Rect(window.Left, window.Top, window.Width, window.Height);
                Assert.True(bounds.Left >= area.Left - 1 && bounds.Top >= area.Top - 1 && bounds.Right <= area.Right + 1 && bounds.Bottom <= area.Bottom + 1, $"{bounds} in {area}");

                window.Height = area.Height + 400;
                ModernChrome.KeepInWorkArea(window);
                Assert.True(window.Height <= area.Height - 2 * CryptDriveWindow.SmallScreenMargin + 0.5, $"{window.Height} in {area.Height}");
            }
            finally { window.Close(); }
        });
    }

    /// <summary>
    /// The windows have a flat, opaque background of Fluent's base neutral (#202020 dark, #F3F3F3 light) and no Mica:
    /// the desktop's wallpaper (green, blue) never shows through a window or a dialog.
    /// </summary>
    [Fact]
    public void TheWindowsShowNoWallpaperThroughThem()
    {
        Assert.Equal(System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20), ModernChrome.SolidBackground(dark: true));
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xF3, 0xF3, 0xF3), ModernChrome.SolidBackground(dark: false));
        WindowPagesTests.OnSta(() =>
        {
            var window = new Window();
            ModernChrome.UseMica(window);
            var brush = Assert.IsType<System.Windows.Media.SolidColorBrush>(window.Background);
            Assert.Equal(ModernChrome.SolidBackground(ModernChrome.IsDark()), brush.Color);
            Assert.Equal(0xFF, brush.Color.A);
            window.Close();
        });
    }

    [Fact]
    public void AWorkAreaSmallerThanTheSmallestSizeShrinksTheSmallestSize()
    {
        // (1280 × 720 at 150 %: 853 × 432; and an extreme 640 × 336)
        foreach (var (areaWidth, areaHeight) in new[] { (853.0, 432.0), (640.0, 336.0) })
        {
            var (width, height, minWidth, minHeight) = CryptDriveWindow.FittedSize(1000, 740, 680, 480, areaWidth, areaHeight);
            Assert.True(minWidth <= areaWidth && minHeight <= areaHeight);
            Assert.True(width <= areaWidth && height <= areaHeight, $"{width} × {height} on {areaWidth} × {areaHeight}");
        }
    }

    /// <summary>
    /// The rows of CryptDrive's explorer are the theme's rows of a GridView (their template draws the columns' cells):
    /// based on the plain ListViewItem style, every row showed "CryptDrive.Explorer.ExplorerRow" and no name, date,
    /// type or size. A row is named by its file for UI Automation.
    /// </summary>
    [Fact]
    public void TheExplorersRowsDrawTheColumns()
    {
        WindowPagesTests.OnSta(() =>
        {
            foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
            {
                var window = new Window { ThemeMode = theme };
                var style = VaultExplorerWindow.RowStyle(window);
                string? template = null;
                for (var current = style; current is not null && template is null; current = current.BasedOn)
                    foreach (var setter in current.Setters.OfType<Setter>())
                        if (setter.Property == Control.TemplateProperty && setter.Value is ControlTemplate value)
                            template = XamlWriter.Save(value);
                Assert.NotNull(template);
                Assert.Contains("GridViewRowPresenter", template);
                Assert.Contains(style.Setters.OfType<Setter>(), setter => setter.Property == System.Windows.Automation.AutomationProperties.NameProperty);
                window.Close();
            }
        });
    }

    /// <summary>
    /// The selection rectangle's layer lies over the list, beside it in the tree: a row is placed on it through their
    /// common ancestor. (Placed as on an ancestor, the first move of a drag on the list's empty space threw and showed
    /// "CryptDrive でエラーが発生しました" whenever the folder had rows.)
    /// </summary>
    [Fact]
    public void ARowIsPlacedOnTheSelectionLayerBesideTheList()
    {
        WindowPagesTests.OnSta(() =>
        {
            var root = new Grid();
            var list = new StackPanel { Margin = new Thickness(0, 40, 0, 0) };
            var row = new Border { Height = 30, Margin = new Thickness(10, 5, 0, 0) };
            list.Children.Add(row);
            var layer = new Canvas();
            root.Children.Add(list);
            root.Children.Add(layer);
            root.Measure(new Size(400, 300));
            root.Arrange(new Rect(0, 0, 400, 300));
            Assert.Throws<InvalidOperationException>(() => row.TransformToAncestor(layer));
            var bounds = VaultExplorerWindow.RowBounds(row, layer);
            Assert.NotNull(bounds);
            Assert.Equal(new Rect(10, 45, 390, 30), bounds.Value);
            // (a row not in the same window: none, rather than an error)
            Assert.Null(VaultExplorerWindow.RowBounds(new Border(), layer));
        });
    }

    /// <summary>
    /// A row of words and a wide list ("通知領域アイコンの動作" › "左クリック"): in a narrow window the list goes under the
    /// words, instead of squeezing them to nothing (live check at the window's smallest width: one letter a line).
    /// </summary>
    [Fact]
    public void AQuickSettingsListGoesUnderItsWordsWhenNarrow()
    {
        WindowPagesTests.OnSta(() =>
        {
            var list = new ComboBox { MinWidth = 280 };
            var row = CryptDriveWindow.QuickSetting("左ダブルクリック", null, list);
            CryptDriveWindow.PlaceQuickSettingControl(row, 700);
            Assert.Equal((0, 1), (Grid.GetRow(list), Grid.GetColumn(list)));
            // (300 px: the list's 280 and its 16 px of room leave the words 4 px)
            CryptDriveWindow.PlaceQuickSettingControl(row, 300);
            Assert.Equal((1, 0, 2), (Grid.GetRow(list), Grid.GetColumn(list), Grid.GetColumnSpan(list)));
            Assert.Equal(HorizontalAlignment.Left, list.HorizontalAlignment);
            CryptDriveWindow.PlaceQuickSettingControl(row, 700);
            Assert.Equal((0, 1, 1), (Grid.GetRow(list), Grid.GetColumn(list), Grid.GetColumnSpan(list)));
        });
    }

    /// <summary>
    /// A new explorer window ("新しいウィンドウで開く") opens 24 px down and to the right of the one before it, inside the
    /// work area of its screen: back to the area's left or top edge where it would go past the right or the bottom, and
    /// never larger than the area (a small screen, a monitor at the left of the primary one).
    /// </summary>
    [Fact]
    public void ANewExplorerWindowOpensALittleDownAndRightOfTheOneBeforeInsideTheScreen()
    {
        var area = new Rect(0, 0, 1920, 1032);
        Assert.Equal(new Rect(124, 124, 1120, 720), CryptDriveWindow.CascadedPlace(new Rect(100, 100, 1120, 720), area));
        // (past the right edge: back to the left; past the bottom: back to the top)
        Assert.Equal(new Rect(0, 124, 1120, 720), CryptDriveWindow.CascadedPlace(new Rect(790, 100, 1120, 720), area));
        Assert.Equal(new Rect(124, 0, 1120, 720), CryptDriveWindow.CascadedPlace(new Rect(100, 300, 1120, 720), area));
        // (larger than a small screen's work area: as large as it)
        Assert.Equal(new Rect(0, 0, 1280, 672), CryptDriveWindow.CascadedPlace(new Rect(0, 0, 1600, 900), new Rect(0, 0, 1280, 672)));
        // (a monitor at the left of the primary one)
        Assert.Equal(new Rect(-1896, 24, 1120, 720), CryptDriveWindow.CascadedPlace(new Rect(-1920, 0, 1120, 720), new Rect(-1920, 0, 1920, 1040)));
        Assert.Equal(24, CryptDriveWindow.ExplorerCascade);
    }

    /// <summary>
    /// The bar at the top of "保管庫": "すべての保管庫をロックする" at the left and the two buttons that add a vault at the
    /// right, on one row while they fit; in a narrow window the two stay at the top right and "すべての保管庫をロックする"
    /// goes to a row of its own below them (at the left), instead of cutting any button's words.
    /// </summary>
    [Fact]
    public void TheLockAllButtonIsAtTheLeftAndTheAddingButtonsAtTheRight()
    {
        WindowPagesTests.OnSta(() =>
        {
            var bar = new Grid();
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            var lockAll = new Button { Content = "すべての保管庫をロックする", Width = 200 };
            bar.Children.Add(lockAll);
            var adding = new WrapPanel();
            adding.Children.Add(new Button { Content = "既存の保管庫を取り込み", Width = 190, Margin = new Thickness(8, 0, 0, 0) });
            adding.Children.Add(new Button { Content = "保管庫を新規作成", Width = 160, Margin = new Thickness(8, 0, 0, 0) });
            bar.Children.Add(adding);

            CryptDriveWindow.PlaceTopButtons(bar, lockAll, adding, 700);
            Assert.Equal((0, 0, HorizontalAlignment.Left), (Grid.GetRow(lockAll), Grid.GetColumn(lockAll), lockAll.HorizontalAlignment));
            Assert.Equal((0, 1, HorizontalAlignment.Right), (Grid.GetRow(adding), Grid.GetColumn(adding), adding.HorizontalAlignment));
            // (narrower than all three side by side: 200 + 198 + 168 + 8)
            CryptDriveWindow.PlaceTopButtons(bar, lockAll, adding, 560);
            Assert.Equal((0, 0, 2, HorizontalAlignment.Right), (Grid.GetRow(adding), Grid.GetColumn(adding), Grid.GetColumnSpan(adding), adding.HorizontalAlignment));
            Assert.Equal((1, 0, HorizontalAlignment.Left), (Grid.GetRow(lockAll), Grid.GetColumn(lockAll), lockAll.HorizontalAlignment));
            // (wide again: one row)
            CryptDriveWindow.PlaceTopButtons(bar, lockAll, adding, 700);
            Assert.Equal((0, 0, 1), (Grid.GetRow(lockAll), Grid.GetRow(adding), Grid.GetColumnSpan(adding)));
        });
    }

    /// <summary>
    /// <see cref="ModernChrome.CenterOnOwner"/> places a dialog with a real Win32 handle at the exact center of its
    /// visible owner window (clamped to the monitor work area).
    /// </summary>
    [Fact]
    public void DialogIsCenteredExactlyOnItsVisibleOwner()
    {
        WindowPagesTests.OnSta(() =>
        {
            var area = SystemParameters.WorkArea;
            var ownerWidth = Math.Min(700, Math.Max(400, area.Width - 120));
            var ownerHeight = Math.Min(500, Math.Max(340, area.Height - 120));
            var owner = new Window
            {
                Width = ownerWidth,
                Height = ownerHeight,
                Left = area.Left + 60,
                Top = area.Top + 60,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                ShowActivated = false,
                Opacity = 0
            };
            Window? dlg = null;
            try
            {
                owner.Show();
                dlg = Dialogs.Create(owner, "CenterTest", 460);
                dlg.ShowActivated = false;
                dlg.Opacity = 0;
                var ok = Dialogs.Action("閉じる", accent: true);
                var body = Dialogs.Content(dlg, Dialogs.Footer(ok));
                body.Children.Add(Dialogs.Heading("見出し"));
                body.Children.Add(Dialogs.Body("本文テスト"));

                dlg.Show();
                // Offset deliberately, then invoke CenterOnOwner directly to verify exact centering.
                dlg.Left = owner.Left;
                dlg.Top = owner.Top;
                ModernChrome.CenterOnOwner(dlg);

                var expectedLeft = owner.Left + (owner.ActualWidth - dlg.ActualWidth) / 2.0;
                var expectedTop = owner.Top + (owner.ActualHeight - dlg.ActualHeight) / 2.0;
                Assert.InRange(Math.Abs(dlg.Left - expectedLeft), 0, 2.0);
                Assert.InRange(Math.Abs(dlg.Top - expectedTop), 0, 2.0);
            }
            finally
            {
                dlg?.Close();
                owner.Close();
            }
        });
    }

    /// <summary>
    /// WPF Fluent's default <c>AccentButtonBackgroundPointerOver</c> uses Opacity 0.9, which darkens slightly over dark
    /// cards instead of highlighting. <see cref="ModernChrome.UseSolidBackground"/> replaces it via standard public
    /// resource keys so hover is opaque and visibly brighter than the resting accent color, and pressed is darker.
    /// </summary>
    [Fact]
    public void AccentButtonHoverIsOpaqueAndBrighterThanDefaultInBothThemes()
    {
        static double Luminance(System.Windows.Media.Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

        WindowPagesTests.OnSta(() =>
        {
            foreach (var theme in new[] { ThemeMode.Dark, ThemeMode.Light })
            {
                var window = new Window { ThemeMode = theme };
                try
                {
                    ModernChrome.UseMica(window);

                    var normal = Assert.IsType<System.Windows.Media.SolidColorBrush>(window.TryFindResource("AccentFillColorDefaultBrush"));
                    var hover = Assert.IsType<System.Windows.Media.SolidColorBrush>(window.TryFindResource("AccentButtonBackgroundPointerOver"));
                    var hoverBorder = Assert.IsType<System.Windows.Media.LinearGradientBrush>(window.TryFindResource("AccentButtonBorderBrushPointerOver"));
                    var pressed = Assert.IsType<System.Windows.Media.SolidColorBrush>(window.TryFindResource("AccentButtonBackgroundPressed"));

                    Assert.Equal(1.0, hover.Opacity);
                    Assert.Equal(0xFF, hover.Color.A);
                    Assert.True(hover.IsFrozen);
                    Assert.True(hoverBorder.IsFrozen);
                    Assert.Equal(1.0, pressed.Opacity);
                    Assert.Equal(0xFF, pressed.Color.A);
                    Assert.True(pressed.IsFrozen);

                    var normalLum = Luminance(normal.Color);
                    var hoverLum = Luminance(hover.Color);
                    var pressedLum = Luminance(pressed.Color);
                    Assert.True(hoverLum > normalLum + 10.0, $"Theme={theme}: expected hover ({hover.Color}, lum={hoverLum:F1}) brighter than normal ({normal.Color}, lum={normalLum:F1})");
                    Assert.True(normalLum > pressedLum + 10.0, $"Theme={theme}: expected normal ({normal.Color}, lum={normalLum:F1}) brighter than pressed ({pressed.Color}, lum={pressedLum:F1})");
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }
}
