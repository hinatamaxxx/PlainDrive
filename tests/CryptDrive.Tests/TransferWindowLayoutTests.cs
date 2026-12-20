using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CryptDrive.Upload;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The transfer window laid out and drawn as Windows 11's own copy window (explorer.exe's OperationStatusWindow), which
/// was measured on the real window at 300 % (UI Automation's rectangles, DWM's frame, the pixels; Windows 11 26H2, build
/// 26300): its client area 447 DIP wide (259.67 high with one transfer's details, 134.67 without), the tile's parts at
/// their places, the footer, more transfers scrolling in one tile's height, and the light and dark colours. Laid out at
/// the screen's scale, where WPF rounds each place to a whole pixel (at 96 DPI, a third of a DIP: the tolerance); the
/// pictures are drawn at that scale too, so every hairline is one pixel. In the language collection (T-2): the window's
/// details choice is a static shared with <see cref="TransferWindowTests"/>, and its words are the Japanese source's.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TransferWindowLayoutTests
{
    private const double Tolerance = 0.5;

    public TransferWindowLayoutTests() => CryptDrive.Localization.Loc.SetForTesting(CryptDrive.Localization.Loc.Source);

    private static readonly TransferPlaces Places = new(@"C:\Users\me\写真", @"C:\Users\me\AppData\Local\Temp\保管庫\文書");

    /// <summary>A transfer under way: half done, 2 MB a second, with a minute of speeds along its first half.</summary>
    private static TransferJob Running(string title = "a.txt をアップロード")
    {
        var job = new TransferJob(title, "文書", (_, _) => Task.CompletedTask, "vault");
        job.State = TransferState.Running;
        job.Progress = new TransferProgress(@"C:\Users\me\写真\a.txt", 500, 1000, 2 * 1024 * 1024, TimeSpan.FromSeconds(12), 1, 3);
        return job;
    }

    /// <summary>Runs <paramref name="test"/> on a new STA thread (WPF's windows need one), rethrowing what it threw.</summary>
    private static void Sta(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception failure) { error = failure; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        // (a thread left behind by a test that timed out never keeps the test host alive, T-5)
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the STA test did not finish");
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    /// <summary>A window with <paramref name="jobs"/> transfers, details shown or not, in a look, laid out at its width.</summary>
    private static TransferStatusWindow Window(int jobs, bool detailed, TransferPalette palette)
    {
        var window = new TransferStatusWindow();
        for (var index = 0; index < jobs; index++)
        {
            var job = Running($"{index}.txt をアップロード");
            // (waiting while it is added, so the window's first reading keeps no speed: the speeds below are the whole line)
            job.State = TransferState.Waiting;
            window.Add(job, Places);
            var section = window.SectionOf(job)!;
            for (var second = 0; second <= 40; second++)
                section.History.Sample(TimeSpan.FromSeconds(10 + second), (1.8 + 0.2 * Math.Sin(second / 3.0)) * 1024 * 1024, 0.5 * second / 40);
            job.State = TransferState.Running;
        }
        window.SetDetailed(detailed);
        window.ApplyTheme(palette);
        Layout(window);
        // (read once more at the laid out size: the speed's line is where the graph draws it)
        window.Refresh();
        Layout(window);
        return window;
    }

    /// <summary>
    /// Lays out what the window shows (its frame, never shown on the screen) at the window's width and the height of what
    /// it shows, at the screen's scale: taken out of the window, which lays out nothing without a screen, in the language's font.
    /// </summary>
    private static void Layout(TransferStatusWindow window)
    {
        var root = window.FrameBorder;
        if (root.Parent is not null)
        {
            window.Content = null;
            CryptDrive.Localization.UiFonts.Apply(root);
        }
        root.Measure(new Size(TransferStatusWindow.WindowWidth, double.PositiveInfinity));
        root.Arrange(new Rect(new Size(TransferStatusWindow.WindowWidth, root.DesiredSize.Height)));
        root.UpdateLayout();
    }

    /// <summary>Where <paramref name="part"/> is in <paramref name="ancestor"/> (DIP), and its size.</summary>
    private static Rect Box(FrameworkElement part, Visual ancestor)
    {
        var origin = part.TransformToAncestor(ancestor).Transform(new Point(0, 0));
        return new Rect(origin, new Size(part.ActualWidth, part.ActualHeight));
    }

    /// <summary><paramref name="actual"/> is <paramref name="expected"/> as laid out: each of <paramref name="parts"/> rounded to a whole pixel.</summary>
    private static void Near(double expected, double actual, string what, int parts = 1) =>
        Assert.True(Math.Abs(expected - actual) <= Tolerance * parts + 1e-9, $"{what}: expected {expected:0.###}, was {actual:0.###}");

    private static void At(Rect box, double left, double top, string what)
    {
        Near(left, box.Left, what + " left");
        Near(top, box.Top, what + " top");
    }

    // ---------------------------------------------------------------- the window and its client area

    [Fact]
    public void TheWindowIsWindowsWidthWithItsClientArea447Wide()
    {
        Assert.Equal(449, TransferStatusWindow.WindowWidth);
        Assert.Equal(447, TransferLayout.ClientWidth);
        Assert.Equal(44, TransferLayout.FooterHeight);
        Assert.Equal(259.667, TransferLayout.ClientHeight(detailed: true), 3);
        Assert.Equal(134.667, TransferLayout.ClientHeight(detailed: false), 3);
        Sta(() =>
        {
            var window = Window(1, detailed: true, TransferPalette.Dark);
            try
            {
                Assert.Equal(TransferStatusWindow.WindowWidth, window.Width);
                Assert.Equal(new Thickness(1), window.FrameBorder.BorderThickness);
                var client = Box(window.ClientArea, window.FrameBorder);
                // (the headless title strip above it is CryptDrive's own: the client area starts under it)
                At(client, TransferLayout.Frame, TransferLayout.Frame + ModernChrome.CaptionHeight, "client area");
                Near(TransferLayout.ClientWidth, client.Width, "client width");
                Near(TransferLayout.ClientHeight(detailed: true), client.Height, "client height with the details", parts: 2);
                window.SetDetailed(false);
                Layout(window);
                Near(TransferLayout.ClientHeight(detailed: false), Box(window.ClientArea, window.FrameBorder).Height, "client height without the details", parts: 2);
            }
            finally { window.Close(); }
        });
    }

    // ---------------------------------------------------------------- a tile

    [Fact]
    public void ATileWithItsDetailsIsLaidOutAsWindows()
    {
        Sta(() =>
        {
            var window = Window(1, detailed: true, TransferPalette.Dark);
            try
            {
                var section = window.SectionOf(window.Jobs[0])!;
                var tile = section.Tile;
                Near(647.0 / 3, tile.ActualHeight, "tile height");
                Assert.Equal(12, section.HeadingBlock.FontSize);
                Assert.Equal(16, section.PercentBlock.FontSize);
                At(Box(section.HeadingBlock, tile), 26, 12, "heading");
                Near(395, section.HeadingBlock.ActualWidth, "heading width");
                At(Box(section.PercentBlock, tile), 26, 30, "percent");
                // ⏸ and ✕: 18.67 × 18, 28 DIP apart, ✕ ending at 422.
                var pause = Box(section.PauseButton, tile);
                var cancel = Box(section.CancelButton, tile);
                At(pause, 1070.0 / 3, 104.0 / 3, "pause");
                At(cancel, 1210.0 / 3, 104.0 / 3, "cancel");
                Near(56.0 / 3, pause.Width, "pause width");
                Near(18, pause.Height, "pause height");
                Near(422, cancel.Right, "cancel right", parts: 2);
                Assert.Equal(28, TransferLayout.CancelLeft - (TransferLayout.PauseLeft + TransferLayout.ButtonWidth), 6);
                Near(28, cancel.Left - pause.Right, "the gap between pause and cancel", parts: 3);
                // The graph's frame: 394.67 × 83.33 at (26, 57.33).
                var graph = Box(section.GraphHost, tile);
                At(graph, 26, 172.0 / 3, "graph");
                Near(1184.0 / 3, graph.Width, "graph width");
                Near(250.0 / 3, graph.Height, "graph height");
                Assert.True(section.ShowsGraph);
                Assert.Equal(Visibility.Collapsed, section.Bar.Visibility);
                // "名前:", "残り時間:", "残りの項目:" at 150.67, 17 DIP apart; the value 5 DIP after the label.
                for (var row = 0; row < 3; row++)
                {
                    var line = section.Lines[row];
                    At(Box(line.Root, tile), 26, 452.0 / 3 + 17 * row, $"line {row}");
                    Assert.Equal(12, line.Label.FontSize);
                    Near(5, Box(line.Value, line.Root).Left - line.Label.ActualWidth, $"line {row}'s gap");
                }
                Assert.Equal("名前:", section.Lines[0].Label.Text);
                Assert.Equal("a.txt", section.Lines[0].Value.Text);
                Assert.Equal("名前: a.txt", section.NameLine);
                Assert.Equal("残りの項目: 2 (500 B)", section.ItemsLine);
                // The speed's words: their box 18 DIP above the line, 5 DIP inside the frame's right.
                var speedLine = Assert.IsType<double>(section.Graph.SpeedLineY);
                var speed = Box(section.SpeedBlock, section.GraphHost);
                Near(speedLine - 18, speed.Top, "speed words' top");
                Near(1184.0 / 3 - 5, speed.Right, "speed words' right");
                Assert.Equal("速度: 2.0 MB/秒", section.SpeedText);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void ATileWithoutItsDetailsHasWindowsBar()
    {
        Sta(() =>
        {
            var window = Window(1, detailed: false, TransferPalette.Light);
            try
            {
                var section = window.SectionOf(window.Jobs[0])!;
                Near(272.0 / 3, section.Tile.ActualHeight, "tile height");
                var bar = Box(section.Bar, section.Tile);
                At(bar, 26, 182.0 / 3, "bar");
                Near(395, bar.Width, "bar width");
                Near(15, bar.Height, "bar height");
                Assert.False(section.ShowsGraph);
                Assert.All(section.Lines, line => Assert.Equal(Visibility.Collapsed, line.Root.Visibility));
                // (the percent and the buttons stay where they are with the details)
                At(Box(section.PercentBlock, section.Tile), 26, 30, "percent");
                At(Box(section.PauseButton, section.Tile), 1070.0 / 3, 104.0 / 3, "pause");
                Assert.Equal(0.5, section.Bar.Value);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void TheFooterIsADividerAndTheToggleAsWindows()
    {
        Sta(() =>
        {
            var window = Window(1, detailed: true, TransferPalette.Dark);
            try
            {
                var footer = Box(window.Footer, window.ClientArea);
                Near(647.0 / 3, footer.Top, "footer top (under the tile)");
                Near(44, footer.Height, "footer height");
                Assert.Equal(new Thickness(0, 1, 0, 0), window.Footer.BorderThickness);
                var toggle = Box(window.DetailsToggle, window.ClientArea);
                At(toggle, 26, 647.0 / 3 + 1 + 11, "toggle");
                Near(21, toggle.Height, "toggle height");
                // The arrow in a 19-DIP box, the words 23.67 DIP after the button's left.
                Near(19, window.DetailsCircle.ActualWidth, "circle");
                Near(71.0 / 3, Box(window.DetailsText, window.DetailsToggle).Left, "toggle words");
                Assert.Equal(12, window.DetailsText.FontSize);

                // Dark, details shown: "⌃" (9) in a hairline circle, both in the secondary grey.
                Assert.Equal(Visibility.Visible, window.DetailsCircle.Visibility);
                Assert.Equal(((char)0xE70E).ToString(), window.DetailsGlyph.Text);
                Assert.Equal(9, window.DetailsGlyph.FontSize);
                Assert.Same(TransferPalette.Dark.Secondary, window.DetailsCircle.Stroke);
                Assert.Same(TransferPalette.Dark.Secondary, window.DetailsGlyph.Foreground);
                Assert.Equal("詳細情報の非表示", window.DetailsText.Text);
                // Light, details shown: the bare "⌃" (Windows' light window draws no circle).
                window.ApplyTheme(TransferPalette.Light);
                Assert.Equal(Visibility.Collapsed, window.DetailsCircle.Visibility);
                Assert.Equal(9.5, window.DetailsGlyph.FontSize);
                // Details hidden: a bare "⌄" in the text's colour, in both looks.
                window.SetDetailed(false);
                Assert.Equal(((char)0xE70D).ToString(), window.DetailsGlyph.Text);
                Assert.Same(TransferPalette.Light.Text, window.DetailsGlyph.Foreground);
                // (Windows 11's own word for it while the details are hidden)
                Assert.Equal("詳細情報", window.DetailsText.Text);
                window.ApplyTheme(TransferPalette.Dark);
                Assert.Equal(Visibility.Collapsed, window.DetailsCircle.Visibility);
                Layout(window);
                Near(90.0 + 2.0 / 3 + 12, Box(window.DetailsToggle, window.ClientArea).Top, "toggle without the details");
            }
            finally
            {
                window.SetDetailed(true);
                window.Close();
            }
        });
    }

    // ---------------------------------------------------------------- several transfers

    [Fact]
    public void SeveralTransfersStackAndScrollInOneTilesHeightAsWindows()
    {
        Sta(() =>
        {
            // Two with their details: one tile's height shows (Windows' window does not grow), the other scrolls.
            var two = Window(2, detailed: true, TransferPalette.Dark);
            try
            {
                Near(647.0 / 3, two.TileList.ActualHeight, "list with two detailed tiles");
                Near(2 * 647.0 / 3 + 1, two.TileList.ExtentHeight, "two tiles and the divider between them", parts: 2);
                Near(TransferLayout.ClientHeight(detailed: true), Box(two.ClientArea, two.FrameBorder).Height, "client height", parts: 2);
                var sections = two.Jobs.Select(job => two.SectionOf(job)!).ToArray();
                Assert.Equal(new Thickness(0), sections[0].Root.BorderThickness);
                Assert.Equal(new Thickness(0, 1, 0, 0), sections[1].Root.BorderThickness);
                Assert.Same(TransferPalette.Dark.Divider, sections[1].Root.BorderBrush);
                // (every tile keeps its parts where the first has them)
                At(Box(sections[1].PauseButton, sections[1].Tile), 1070.0 / 3, 104.0 / 3, "second tile's pause");
                // Without the details, two fit; a third scrolls.
                two.SetDetailed(false);
                Layout(two);
                Near(2 * 272.0 / 3 + 1, two.TileList.ActualHeight, "list with two compact tiles", parts: 2);
            }
            finally
            {
                two.SetDetailed(true);
                two.Close();
            }
            var three = Window(3, detailed: false, TransferPalette.Light);
            try
            {
                Near(647.0 / 3, three.TileList.ActualHeight, "list with three compact tiles");
                Near(3 * 272.0 / 3 + 2, three.TileList.ExtentHeight, "three tiles", parts: 3);
            }
            finally
            {
                three.SetDetailed(true);
                three.Close();
            }
        });
    }

    // ---------------------------------------------------------------- the colours

    [Fact]
    public void TheColoursAreWindowsOwnInBothLooks()
    {
        var dark = TransferPalette.Dark;
        var light = TransferPalette.Light;
        Assert.True(dark.IsDark);
        Assert.False(light.IsDark);
        // Dark: the surface #2C2C2C, the accent blue's graph and bar, caution yellow while paused, a circle round "⌃".
        Assert.Equal(Color.FromRgb(0x2C, 0x2C, 0x2C), Of(dark.Surface));
        Assert.Equal(Color.FromRgb(0x4D, 0x4D, 0x4D), Of(dark.Divider));
        Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), Of(dark.Text));
        Assert.Equal(Color.FromRgb(0x99, 0xEB, 0xFF), Of(dark.Link));
        Assert.Equal(Color.FromRgb(0x60, 0xCD, 0xFF), Of(dark.Area));
        Assert.Equal(Color.FromRgb(0x60, 0xCD, 0xFF), Of(dark.BarFill));
        Assert.Equal(Color.FromRgb(0xFC, 0xE1, 0x00), Of(dark.PausedArea));
        Assert.Equal(Color.FromRgb(0xFC, 0xE1, 0x00), Of(dark.BarPaused));
        Assert.Equal(Color.FromRgb(0x57, 0x57, 0x57), Of(dark.ChartBorder));
        Assert.Equal(Color.FromRgb(0x38, 0x38, 0x38), Of(dark.ChartTrack));
        Assert.True(dark.ToggleCircle);
        Assert.False(dark.ClassicIcons);
        // Light: white, Windows' classic green graph (#06B025) and bar (#0F7B0F), brown while paused, no circle, classic icons.
        Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), Of(light.Surface));
        Assert.Equal(Color.FromRgb(0xE3, 0xE3, 0xE3), Of(light.Divider));
        Assert.Equal(Color.FromRgb(0x00, 0x00, 0x00), Of(light.Text));
        Assert.Equal(Color.FromRgb(0x00, 0x66, 0xCC), Of(light.Link));
        Assert.Equal(Color.FromRgb(0x06, 0xB0, 0x25), Of(light.Area));
        Assert.Equal(Color.FromRgb(0x0F, 0x7B, 0x0F), Of(light.BarFill));
        Assert.Equal(Color.FromRgb(0xB0, 0x98, 0x00), Of(light.PausedArea));
        Assert.Equal(Color.FromRgb(0x9D, 0x5D, 0x00), Of(light.BarPaused));
        Assert.Equal(Color.FromRgb(0xBC, 0xBC, 0xBC), Of(light.ChartBorder));
        Assert.Equal(Color.FromRgb(0xE6, 0xE6, 0xE6), Of(light.ChartTrack));
        Assert.False(light.ToggleCircle);
        Assert.True(light.ClassicIcons);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheWindowIsDrawnInWindowsColours(bool dark)
    {
        Sta(() =>
        {
            var palette = dark ? TransferPalette.Dark : TransferPalette.Light;
            var window = Window(1, detailed: true, palette);
            try
            {
                var picture = Picture.Of(window.FrameBorder);
                // (every probe is taken from the laid out boxes, rounded as WPF rounds them, never from sums of DIP that
                // land between two pixels at 150 %, T-3: the client area under the title strip, the footer's divider)
                var client = Box(window.ClientArea, window.FrameBorder).Top;
                Assert.Equal(Of(palette.Frame), picture.At(0.2, 120));
                Assert.Equal(Of(palette.Caption), picture.At(220, 6));
                Assert.Equal(Of(palette.Surface), picture.At(10, client + 10));
                var divider = picture.Pixel(200, Box(window.Footer, window.FrameBorder).Top);
                Assert.Equal(Of(palette.Divider), picture.Px(divider.X, divider.Y));
                Assert.Equal(Of(palette.Surface), picture.Px(divider.X, divider.Y + (int)Math.Ceiling(2 * picture.Scale)));
                // The graph's frame: one pixel of the border's colour, one of the track's inside it.
                var section = window.SectionOf(window.Jobs[0])!;
                var graph = Box(section.GraphHost, window.FrameBorder);
                var (left, top) = picture.Pixel(graph.Left, graph.Top);
                Assert.Equal(Of(palette.ChartBorder), picture.Px(left, top + 10));
                Assert.Equal(Of(palette.ChartTrack), picture.Px(left + 1, top + 10));
                Assert.Equal(Of(palette.ChartBorder), picture.Px(left + 200, top));
                Assert.Equal(Of(palette.ChartTrack), picture.Px(left + 200, top + 1));
                // The part done (half) is the band above the speeds and the area under them; the rest is the surface.
                var graphTop = graph.Top;
                Assert.Equal(Of(palette.Band), picture.At(40, graphTop + 4));
                Assert.Equal(Of(palette.Area), picture.At(40, graphTop + 80));
                Assert.Equal(Of(palette.Surface), picture.At(300, graphTop + 4));
                // The current speed's line: one pixel across, the whole way.
                var line = top + (int)Math.Round(section.Graph.SpeedLineY!.Value * picture.Scale);
                Assert.Equal(Of(palette.SpeedLine), picture.Px(left + (int)(300 * picture.Scale), line));
                Assert.Equal(Of(palette.SpeedLine), picture.Px(left + (int)(390 * picture.Scale), line));
                // The grid: 10 columns across the inside (the first line about 39.5 DIP in).
                var row = top + (int)(4 * picture.Scale);
                var column = Enumerable.Range(left + 2, (int)(60 * picture.Scale))
                    .First(x => picture.Px(x, row) == Of(palette.GridInBand) || picture.Px(x, row) == Of(palette.Grid));
                Assert.InRange((column - left) / picture.Scale, 38, 41);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePausedGraphAndBarTurnWindowsPausedColours(bool dark)
    {
        Sta(() =>
        {
            var palette = dark ? TransferPalette.Dark : TransferPalette.Light;
            var window = Window(1, detailed: true, palette);
            try
            {
                var job = window.Jobs[0];
                job.Pause();
                window.Refresh();
                Layout(window);
                var section = window.SectionOf(job)!;
                // (no speed line and no words while paused, as Windows')
                Assert.Null(section.Graph.SpeedLineY);
                Assert.Equal("", section.SpeedText);
                Assert.Equal(TransferIconKind.Resume, ((TransferIcon)section.PauseButton.Content).Kind);
                // (probes from the laid out boxes, T-3)
                var picture = Picture.Of(window.FrameBorder);
                var graphTop = Box(section.GraphHost, window.FrameBorder).Top;
                Assert.Equal(Of(palette.PausedBand), picture.At(40, graphTop + 4));
                Assert.Equal(Of(palette.PausedArea), picture.At(40, graphTop + 80));
                window.SetDetailed(false);
                Layout(window);
                picture = Picture.Of(window.FrameBorder);
                var bar = Box(section.Bar, window.FrameBorder);
                var barMiddle = bar.Top + bar.Height / 2;
                Assert.Equal(Of(palette.BarPaused), picture.At(40, barMiddle));
                Assert.Equal(Of(palette.ChartTrack), picture.At(300, barMiddle));
                var (left, _) = picture.Pixel(bar.Left, 0);
                Assert.Equal(Of(palette.ChartBorder), picture.Px(left, picture.Pixel(0, barMiddle).Y));
            }
            finally
            {
                window.SetDetailed(true);
                window.Close();
            }
        });
    }

    // ---------------------------------------------------------------- the icons

    [Fact]
    public void TheIconsAreWindowsOwnInEachLook()
    {
        // Light: Windows' classic ⏸ (two bars 2 × 8, 3.33 apart), ▶ (7.67 × 8) and a heavy ✕ (8 × 8).
        var pause = TransferIcon.Shape(TransferIconKind.Pause, classic: true, 1).Bounds;
        Assert.Equal(22.0 / 3, pause.Width, 3);
        Assert.Equal(8, pause.Height, 3);
        var resume = TransferIcon.Shape(TransferIconKind.Resume, classic: true, 1).Bounds;
        Assert.Equal(23.0 / 3, resume.Width, 3);
        Assert.Equal(8, resume.Height, 3);
        var cancel = TransferIcon.Shape(TransferIconKind.Cancel, classic: true, 1).Bounds;
        Assert.Equal(8, cancel.Width, 1);
        Assert.Equal(8, cancel.Height, 1);
        // Dark: Segoe Fluent Icons' PauseSolid, PlaySolid and Cancel, about 8 DIP and 6.67 DIP wide.
        Assert.Equal("\uE62E", TransferIcon.FluentGlyph(TransferIconKind.Pause));
        Assert.Equal("\uF5B0", TransferIcon.FluentGlyph(TransferIconKind.Resume));
        Assert.Equal("\uE711", TransferIcon.FluentGlyph(TransferIconKind.Cancel));
        Assert.InRange(TransferIcon.Shape(TransferIconKind.Pause, classic: false, 1).Bounds.Width, 7, 9);
        Assert.InRange(TransferIcon.Shape(TransferIconKind.Cancel, classic: false, 1).Bounds.Width, 5.67, 7.67);
    }

    private static Color Of(Brush brush) => Assert.IsType<SolidColorBrush>(brush).Color;

    /// <summary>
    /// An element drawn at its own scale (the screen's, as WPF lays it out: whole pixels of it), as its pixels row after
    /// row: <see cref="At"/> reads the pixel under a point in DIP, <see cref="Px"/> a pixel.
    /// </summary>
    private sealed record Picture(Color[] Pixels, int Width, double Scale)
    {
        public static Picture Of(FrameworkElement element)
        {
            var scale = VisualTreeHelper.GetDpi(element).DpiScaleX;
            var width = (int)Math.Ceiling(element.ActualWidth * scale);
            var height = (int)Math.Ceiling(element.ActualHeight * scale);
            var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(element);
            var raw = new byte[width * height * 4];
            bitmap.CopyPixels(raw, width * 4, 0);
            var pixels = new Color[width * height];
            for (var index = 0; index < pixels.Length; index++)
                pixels[index] = Color.FromArgb(raw[index * 4 + 3], raw[index * 4 + 2], raw[index * 4 + 1], raw[index * 4]);
            return new Picture(pixels, width, scale);
        }

        /// <summary>The pixel a laid out edge at (<paramref name="x"/>, <paramref name="y"/>) DIP starts (WPF rounds it to the screen's pixels).</summary>
        public (int X, int Y) Pixel(double x, double y) => ((int)Math.Round(x * Scale), (int)Math.Round(y * Scale));

        public Color Px(int x, int y) => Pixels[y * Width + x];

        public Color At(double x, double y) => Px((int)Math.Floor(x * Scale), (int)Math.Floor(y * Scale));
    }
}
