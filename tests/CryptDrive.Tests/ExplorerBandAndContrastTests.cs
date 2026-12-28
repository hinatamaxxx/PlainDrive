#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CryptDrive.Explorer;
using CryptDrive.Localization;
using CryptDrive.Upload;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Verifies Windows 11 item check-box additive marquee selection (and mid-drag shrinking / blank-click clearing)
/// and the Fluent 2 dark/light color hierarchy &amp; contrast resources of <see cref="VaultExplorerWindow"/>.
/// </summary>
[Collection(LanguageCollection.Name)]
[MeaningfulVerification(VerificationTier.Gate, zone: "Z4_GuiVisualAndInteractiveGlue")]
public sealed class ExplorerBandAndContrastTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "explorer-band-contrast-" + Guid.NewGuid().ToString("N"));

    public ExplorerBandAndContrastTests()
    {
        Directory.CreateDirectory(_root);
        Loc.SetForTesting(Loc.Source);
    }

    private void UseSettings(AppSettings settings)
    {
        AppSettings.PathForTesting.Value = Path.Combine(_root, "settings.json");
        Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
        settings.Save();
    }

    private static VaultExplorerWindow NewWindow(ThemeMode? themeMode = null)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var host = new ExplorerHost
        {
            Queue = new TransferQueue(Dispatcher.CurrentDispatcher),
            ShowTransfer = (_, _) => { },
            ProviderFor = _ => null,
            OpenSettings = _ => { }
        };
        return new VaultExplorerWindow(host) { ThemeMode = themeMode ?? ThemeMode.Light, ShowActivated = false };
    }

    private static void Layout(VaultExplorerWindow window)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight));
        content.Arrange(new Rect(0, 0, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight));
        content.UpdateLayout();
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static Rect InsetItemRect(ListView list, ExplorerRow row)
    {
        var item = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(row));
        var bounds = item.TransformToVisual(list).TransformBounds(new Rect(0, 0, item.ActualWidth, item.ActualHeight));
        return new Rect(bounds.X + 4, bounds.Y + 4, Math.Max(4, bounds.Width - 8), Math.Max(4, bounds.Height - 8));
    }

    private static IReadOnlyList<string> SelectedNames(ListView list) =>
        list.SelectedItems.Cast<ExplorerRow>().Select(row => row.Name).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void Band_selection_is_additive_with_item_check_boxes_and_replaces_when_off()
    {
        // With ExplorerItemCheckBoxes = true, marquee band over item 2 keeps pre-selected item 0 and adds item 2.
        UseSettings(new AppSettings { ExplorerItemCheckBoxes = true });
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var window = NewWindow();
            try
            {
                window.ShowItemsForTesting(Enumerable.Range(1, 4).Select(index => new VaultFsItem($"f{index}.txt", $"f{index}.txt", false, index * 10, DateTime.UtcNow)));
                Layout(window);
                var list = window.ListForTesting;
                var rows = window.RowsForTesting;

                window.SelectForTesting([rows[0]]);
                Assert.Equal(["f1.txt"], SelectedNames(list));

                window.BandForTesting(InsetItemRect(list, rows[2]));
                Assert.Equal(["f1.txt", "f3.txt"], SelectedNames(list));
            }
            finally { window.Close(); }
        });

        // With ExplorerItemCheckBoxes = false, marquee band over item 2 selects only item 2.
        UseSettings(new AppSettings { ExplorerItemCheckBoxes = false });
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var window = NewWindow();
            try
            {
                window.ShowItemsForTesting(Enumerable.Range(1, 4).Select(index => new VaultFsItem($"f{index}.txt", $"f{index}.txt", false, index * 10, DateTime.UtcNow)));
                Layout(window);
                var list = window.ListForTesting;
                var rows = window.RowsForTesting;

                window.SelectForTesting([rows[0]]);
                Assert.Equal(["f1.txt"], SelectedNames(list));

                window.BandForTesting(InsetItemRect(list, rows[2]));
                Assert.Equal(["f3.txt"], SelectedNames(list));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Shrinking_band_mid_drag_with_check_boxes_unselects_left_items_while_preserving_initial_and_blank_click_clears()
    {
        UseSettings(new AppSettings { ExplorerItemCheckBoxes = true });
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var window = NewWindow();
            try
            {
                window.ShowItemsForTesting(Enumerable.Range(1, 4).Select(index => new VaultFsItem($"f{index}.txt", $"f{index}.txt", false, index * 10, DateTime.UtcNow)));
                Layout(window);
                var list = window.ListForTesting;
                var rows = window.RowsForTesting;

                // Pre-select item 0, drag over items 1..2, then shrink back to item 1 before release.
                window.SelectForTesting([rows[0]]);
                var r1 = InsetItemRect(list, rows[1]);
                var r2 = InsetItemRect(list, rows[2]);
                var expanded = Rect.Union(r1, r2);

                window.DragBandForTesting([expanded, r1]);
                Assert.Equal(["f1.txt", "f2.txt"], SelectedNames(list));

                // Single-clicking empty space with Ctrl held preserves selection.
                window.DragBandForTesting([], ctrl: true);
                Assert.Equal(["f1.txt", "f2.txt"], SelectedNames(list));

                // Single-clicking empty space without Ctrl clears all selection.
                window.DragBandForTesting([], ctrl: false);
                Assert.Empty(list.SelectedItems);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Rubber_band_clamps_and_clips_inside_item_viewport_in_details_and_icon_views()
    {
        UseSettings(new AppSettings());
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var window = NewWindow();
            try
            {
                Assert.True(window.BandClipToBoundsForTesting);
                window.ShowItemsForTesting(Enumerable.Range(1, 6).Select(index => new VaultFsItem($"f{index}.txt", $"f{index}.txt", false, index * 10, DateTime.UtcNow)));
                var list = window.ListForTesting;

                foreach (var mode in new[] { "Details", "LargeIcons" })
                {
                    window.SetViewForTesting(settings => settings with { ExplorerViewMode = mode });
                    Layout(window);

                    var bounds = window.BandBounds();
                    Assert.True(bounds.Width > 0 && bounds.Height > 0, $"{mode}: viewport bounds must be non-empty");
                    if (mode == "Details")
                        Assert.True(bounds.Top > 0, "Details view viewport must start below the column headers");

                    var start = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);

                    // Dragging far into the left navigation pane, column headers, and command bar clamps to top-left of viewport.
                    var topLeft = window.DragBandFrameForTesting(start, new Point(-200, -150));
                    Assert.Equal(bounds.Left, topLeft.Left, precision: 3);
                    Assert.Equal(bounds.Top, topLeft.Top, precision: 3);
                    Assert.Equal(start.X, topLeft.Right, precision: 3);
                    Assert.Equal(start.Y, topLeft.Bottom, precision: 3);

                    // Dragging far into the right scroll bar, status bar, and outside the window clamps to bottom-right of viewport.
                    var bottomRight = window.DragBandFrameForTesting(start, new Point(list.ActualWidth + 200, list.ActualHeight + 200));
                    Assert.Equal(start.X, bottomRight.Left, precision: 3);
                    Assert.Equal(start.Y, bottomRight.Top, precision: 3);
                    Assert.Equal(bounds.Right, bottomRight.Right, precision: 3);
                    Assert.Equal(bounds.Bottom, bottomRight.Bottom, precision: 3);
                }
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Dark_and_light_themes_populate_distinct_fluent2_zone_brushes_with_readable_contrast()
    {
        UseSettings(new AppSettings());
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var window = NewWindow(ThemeMode.Dark);
            try
            {
                Color BrushColor(string key) => Assert.IsType<SolidColorBrush>(window.Resources[key]).Color;

                void AssertThemeHierarchy(bool dark)
                {
                    window.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
                    window.IsDarkForTesting = () => dark;
                    window.FollowWindowsTheme();

                    var content = BrushColor("PlainDriveContentBrush");
                    var rowHover = BrushColor("PlainDriveRowHoverBrush");
                    var rowSelected = BrushColor("PlainDriveRowSelectedBrush");
                    var rowSelectedBorder = BrushColor("PlainDriveRowSelectedBorderBrush");
                    var rowSelectedHover = BrushColor("PlainDriveRowSelectedHoverBrush");
                    var tabStrip = BrushColor("PlainDriveTabStripBrush");
                    var addressLayer = BrushColor("PlainDriveAddressLayerBrush");
                    var commandBar = BrushColor("PlainDriveCommandBarBrush");
                    var navPane = BrushColor("PlainDriveNavPaneBrush");
                    var statusBar = BrushColor("PlainDriveStatusBarBrush");
                    var statusForeground = BrushColor("PlainDriveStatusForegroundBrush");
                    var columnHeaderForeground = BrushColor("PlainDriveColumnHeaderForegroundBrush");
                    var secondaryText = BrushColor("PlainDriveSecondaryTextBrush");

                    Assert.Equal(VaultExplorerWindow.ContentBrush(dark).Color, content);
                    Assert.NotEqual(rowHover, rowSelected);
                    Assert.NotEqual(rowHover, content);
                    Assert.NotEqual(rowSelected, content);
                    Assert.NotEqual(rowSelectedHover, rowSelected);
                    Assert.NotEqual(rowSelectedBorder, rowSelected);

                    Assert.NotEqual(tabStrip, addressLayer);
                    Assert.NotEqual(commandBar, content);
                    Assert.NotEqual(navPane, content);
                    Assert.NotEqual(statusBar, content);

                    Assert.True(ContrastRatio(secondaryText, content) >= 7.0, $"dark={dark}: secondary text vs content");
                    Assert.True(ContrastRatio(secondaryText, rowSelected) >= 4.5, $"dark={dark}: secondary text vs selected row");
                    Assert.True(ContrastRatio(columnHeaderForeground, content) >= 7.0, $"dark={dark}: column header vs content");
                    Assert.True(ContrastRatio(statusForeground, statusBar) >= 6.5, $"dark={dark}: status text vs status bar");
                }

                AssertThemeHierarchy(dark: true);
                AssertThemeHierarchy(dark: false);
            }
            finally { window.Close(); }
        });
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            var s = value / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static double ContrastRatio(Color a, Color b)
    {
        var l1 = RelativeLuminance(a);
        var l2 = RelativeLuminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    public void Dispose()
    {
        AppSettings.PathForTesting.Value = null;
        Google.GoogleAccount.SignedInForTesting.Value = null;
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
