#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CryptDrive.Explorer;
using CryptDrive.Localization;
using CryptDrive.Upload;
using Xunit;
using Xunit.Abstractions;

namespace CryptDrive.Tests;

/// <summary>
/// The search box's caret, typed words and placeholder where Windows 11's File Explorer has them (owner, 2026-12-05: "the
/// | of the search box is in the wrong place"; it blinked 27 DIP in, in the placeholder's second character). Measured on
/// Windows 11 26H2 at 300 % (its search box 96 px high): the caret is 1 × 19 DIP from 11 DIP in and 6 DIP down (its
/// pixels the 34th to 36th columns, the 19th to 75th rows); the typed words start there ("H" from 36.57 px, its rows 33
/// to 62); the placeholder stays while the box has the focus, its words one space further in (UI Automation reads
/// " CryptDriveの検索"), on the same baseline; the words are 14 DIP. The drawing is checked off screen (as the other
/// window tests); the caret itself only shows in a window with the focus, which <see cref="Screen_captures_match_windows_11"/>
/// draws on the screen when <c>CRYPTDRIVE_SEARCH_CARET_PNG</c> names a folder for its enlarged pictures.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class SearchBoxCaretTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "search-caret-" + Guid.NewGuid().ToString("N"));

    /// <summary>Windows 11's search box at 300 % (pixels from the box's top left corner): the caret's columns and rows, the typed "H"'s rows and left edge.</summary>
    private const int CaretLeftPx = 33, CaretRightPx = 36, CaretTopPx = 18, CaretBottomPx = 75, InkTopPx = 33, InkBottomPx = 63;
    private const double TypedHLeftPx = 36.57;

    private readonly ITestOutputHelper _output;

    public SearchBoxCaretTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void UseSettings()
    {
        AppSettings.PathForTesting.Value = Path.Combine(_root, "settings.json");
        Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
        new AppSettings().Save();
    }

    private static VaultExplorerWindow NewWindow(ThemeMode theme, bool shown = false)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var host = new ExplorerHost
        {
            Queue = new TransferQueue(Dispatcher.CurrentDispatcher),
            ShowTransfer = (_, _) => { }, ProviderFor = _ => null, OpenSettings = _ => { }
        };
        return new VaultExplorerWindow(host) { ThemeMode = theme, ShowActivated = shown };
    }

    /// <summary>
    /// The window laid out at its first size, without showing it (as <see cref="ExplorerTests"/> does), with its handle
    /// made (never shown): WPF puts its Windows 11 theme's brushes on a window then.
    /// </summary>
    private static void Layout(VaultExplorerWindow window)
    {
        new WindowInteropHelper(window).EnsureHandle();
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight));
        content.Arrange(new Rect(0, 0, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight));
        content.UpdateLayout();
        Pump(0);
    }

    private static void Pump(int milliseconds)
    {
        var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
        do
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            if (milliseconds > 0) Thread.Sleep(10);
        } while (DateTime.UtcNow < end);
    }

    private static (Grid Box, TextBox Text, TextBlock Placeholder, ScrollViewer Host) Parts(VaultExplorerWindow window)
    {
        var box = (Grid)window.SearchBoxForTesting.SearchBox!;
        var text = window.SearchTextBoxForTesting;
        var placeholder = box.Children.OfType<TextBlock>().First(block => block.Text.EndsWith(" の検索", StringComparison.Ordinal));
        var host = (ScrollViewer)text.Template.FindName("PART_ContentHost", text);
        return (box, text, placeholder, host);
    }

    /// <summary>
    /// The caret and the typed words start 11 DIP in (WPF's own 2 DIP inside a text box taken back, the box's Padding not
    /// put there twice), on a 19 DIP line 6 DIP down: where Windows 11's are. WPF draws its caret across the insertion
    /// point, so its layer is moved on by half the caret's width (Windows 11's starts at it).
    /// </summary>
    [Fact]
    public void The_caret_starts_11_DIP_in_on_a_19_DIP_line_6_DIP_down()
    {
        UseSettings();
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var window = NewWindow(ThemeMode.Light);
            try
            {
                Layout(window);
                var (box, text, _, host) = Parts(window);
                Assert.Equal(11, VaultExplorerWindow.SearchTextLeft);
                Assert.Equal((19.0, 6.0, 14.0), (VaultExplorerWindow.SearchLineHeight, VaultExplorerWindow.SearchLineTop, VaultExplorerWindow.SearchFontSize));
                Assert.Equal(VaultExplorerWindow.AddressBoxHeight, box.ActualHeight, 0.01);
                Assert.Equal(VaultExplorerWindow.SearchBoxPadding, text.Padding);
                Assert.Equal(VaultExplorerWindow.SearchFontSize, text.FontSize);

                foreach (var typed in new[] { "", "H", "保管庫" })
                {
                    text.Text = typed;
                    text.UpdateLayout();
                    var caret = text.GetRectFromCharacterIndex(0);
                    var at = text.TranslatePoint(caret.TopLeft, box);
                    Assert.Equal(VaultExplorerWindow.SearchTextLeft, at.X, 0.01);
                    Assert.Equal(VaultExplorerWindow.SearchLineTop, at.Y, 0.01);
                    Assert.Equal(VaultExplorerWindow.SearchLineHeight, caret.Height, 0.01);
                }
                // (the content host is the line itself: the words start at its left edge)
                var hostAt = host.TranslatePoint(new Point(0, 0), box);
                Assert.Equal(new Point(VaultExplorerWindow.SearchTextLeft, VaultExplorerWindow.SearchLineTop), hostAt);
                Assert.Equal(VaultExplorerWindow.SearchLineHeight, host.ActualHeight, 0.01);

                // The caret's layer: on by half the caret's width (WPF centres its caret on the insertion point).
                var layer = AdornerLayer.GetAdornerLayer((Visual)host.Content);
                Assert.NotNull(layer);
                var shift = Assert.IsType<TranslateTransform>(layer.RenderTransform);
                Assert.Equal((SystemParameters.CaretWidth / 2, 0.0), (shift.X, shift.Y));
                // (only the search box's: the window's own layer is not moved)
                var windowLayer = AdornerLayer.GetAdornerLayer(box);
                Assert.NotSame(layer, windowLayer);
                Assert.True(windowLayer is null || windowLayer.RenderTransform is not TranslateTransform { X: > 0 });
            }
            finally { window.Close(); }
        });
    }

    /// <summary>
    /// The placeholder's block starts where the typed words do, on their line (the same font, size and line: its top 6
    /// DIP down, 19 high), its words one space of Segoe UI further in, in the words' secondary colour (Windows 11's
    /// placeholder grey); it stays while the box has the focus and nothing is typed, and goes when something is.
    /// </summary>
    [Fact]
    public void The_placeholder_starts_one_space_after_the_caret_on_its_line()
    {
        UseSettings();
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            foreach (var dark in new[] { false, true })
            {
                var look = AppTheme.Current;
                AppTheme.Start(dark ? AppTheme.Dark : AppTheme.Light);
                var window = NewWindow(dark ? ThemeMode.Dark : ThemeMode.Light);
                try
                {
                    Layout(window);
                    var (box, text, placeholder, _) = Parts(window);
                    Assert.EndsWith(" の検索", placeholder.Text, StringComparison.Ordinal);
                    var at = placeholder.TranslatePoint(new Point(0, 0), box);
                    Assert.Equal(new Point(VaultExplorerWindow.SearchTextLeft, VaultExplorerWindow.SearchLineTop), at);
                    Assert.Equal(VaultExplorerWindow.SearchLineHeight, placeholder.ActualHeight, 0.01);
                    // (cut short where Windows 11's is cut: 45 DIP before the box's right edge, with "…")
                    Assert.Equal(box.ActualWidth - VaultExplorerWindow.SearchPlaceholderRight, at.X + placeholder.ActualWidth, 0.01);
                    Assert.Equal(TextTrimming.CharacterEllipsis, placeholder.TextTrimming);
                    Assert.Equal(14 * 0.27392578125, VaultExplorerWindow.SearchPlaceholderIndent, 1e-9);
                    Assert.Equal(VaultExplorerWindow.SearchPlaceholderIndent, placeholder.Padding.Left);
                    Assert.Same(text.FontFamily, placeholder.FontFamily);
                    Assert.Equal(text.FontSize, placeholder.FontSize);
                    // (the line is Windows 11's, whatever the language's font: 19 DIP, the baseline 15.1 DIP down it)
                    Assert.Equal(VaultExplorerWindow.SearchLineHeight / VaultExplorerWindow.SearchFontSize, text.FontFamily.LineSpacing, 1e-9);
                    Assert.Equal(2210.0 / 2048, text.FontFamily.Baseline, 1e-9);
                    Assert.Equal(UiFonts.Font.Source, Assert.Single(text.FontFamily.FamilyMaps).Target);

                    // Windows 11's placeholder grey (the theme's TextFillColorSecondary) as an opaque colour at its
                    // opacity (WPF draws words in a see-through colour more opaque than it is).
                    var secondary = ((SolidColorBrush)window.FindResource("TextFillColorSecondaryBrush")).Color;
                    var (ink, inkOpacity) = VaultExplorerWindow.SearchPlaceholderInk(dark);
                    Assert.Equal(Color.FromRgb(secondary.R, secondary.G, secondary.B), ink);
                    Assert.Equal(secondary.A / 255.0, inkOpacity, 1e-9);
                    Assert.Equal(ink, ((SolidColorBrush)placeholder.Foreground).Color);
                    Assert.Equal(inkOpacity, placeholder.Opacity);
                    // The caret: Windows 11's measured colour in the dark look, the words' in the light one.
                    var caret = ((SolidColorBrush)text.CaretBrush).Color;
                    Assert.Equal(dark ? VaultExplorerWindow.SearchCaretDark : ((SolidColorBrush)window.FindResource("TextFillColorPrimaryBrush")).Color, caret);

                    Assert.Equal(Visibility.Visible, placeholder.Visibility);
                    text.Text = "H";
                    Assert.Equal(Visibility.Hidden, placeholder.Visibility);
                    text.Text = "";
                    Assert.Equal(Visibility.Visible, placeholder.Visibility);
                }
                finally
                {
                    window.Close();
                    AppTheme.Start(look);
                }
            }
        });
    }

    /// <summary>
    /// Drawn at 300 % (off screen), the typed "H" is where Windows 11's is (its left edge 36.57 px in, its rows 33 to 62),
    /// and the placeholder's "H" one space (11.5 px) further in on the same rows; the accent line along the bottom while
    /// the box is typed in is the rounded box's bottom 2 DIP (6 rows, its corners rounded as the box's).
    /// </summary>
    [Fact]
    public void Drawn_at_300_percent_the_words_are_where_windows_11s_are()
    {
        UseSettings();
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var look = AppTheme.Current;
            AppTheme.Start(AppTheme.Light);
            var window = NewWindow(ThemeMode.Light);
            // (shown far off the screen, as StoreScreenshots draws the windows: a window never shown draws no words)
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            (window.Left, window.Top, window.Width, window.Height) = (-20000, -20000, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight);
            try
            {
                window.Show();
                Pump(300);
                var (box, text, placeholder, _) = Parts(window);
                text.Text = "H";
                Pump(0);
                var typed = Ink(Render(box, 3));
                text.Text = "";
                placeholder.Text = "H";
                Pump(0);
                var shown = Ink(Render(box, 3));
                _output.WriteLine($"typed H: left {typed.Left:F2} px, rows {typed.Top}..{typed.Bottom - 1}; placeholder H: left {shown.Left:F2} px, rows {shown.Top}..{shown.Bottom - 1}");

                Assert.Equal(TypedHLeftPx, typed.Left, 0.5);
                Assert.Equal((InkTopPx, InkBottomPx), (typed.Top, typed.Bottom));
                Assert.Equal((InkTopPx, InkBottomPx), (shown.Top, shown.Bottom));
                Assert.Equal(VaultExplorerWindow.SearchPlaceholderIndent * 3, shown.Left - typed.Left, 0.5);

                // The accent line: the bottom 6 rows of the rounded box (its corners too), nothing above them.
                var underline = (FrameworkElement)text.Template.FindName("Underline", text);
                underline.Visibility = Visibility.Visible;
                Pump(0);
                var (pixels, width, height) = Render(box, 3);
                var accent = ((SolidColorBrush)window.FindResource("AccentFillColorDefaultBrush")).Color;
                bool IsAccent(int x, int y) => Near(pixels, width, x, y, accent);
                Assert.Equal(96, height);
                for (var y = 0; y < 90; y++) Assert.False(IsAccent(width / 2, y), $"row {y} is the accent's");
                for (var y = 90; y < 96; y++) Assert.True(IsAccent(width / 2, y), $"row {y} is not the accent's");
                // (Windows 11's first accent pixel of each of those rows, from the left edge: 3, 4, 5, 6, 8, 10 for its
                // corner of 4 DIP; WPF draws the same corner, its antialiasing up to a pixel further out)
                int[] windows11 = [3, 4, 5, 6, 8, 10];
                _output.WriteLine("underline's first accent pixels: " + string.Join(", ", Enumerable.Range(90, 6).Select(y => Enumerable.Range(0, 20).FirstOrDefault(x => IsAccent(x, y), -1))));
                for (var row = 0; row < 6; row++)
                {
                    var first = Enumerable.Range(0, 20).First(x => IsAccent(x, 90 + row));
                    Assert.InRange(first, windows11[row] - 1, windows11[row] + 1);
                }
            }
            finally { window.Close(); AppTheme.Start(look); }
        });
    }

    /// <summary>
    /// <paramref name="element"/> as its window draws it at <paramref name="scale"/> times its size (premultiplied BGRA):
    /// the window's content drawn whole (as StoreScreenshots does), the element's part of it cut out.
    /// </summary>
    private static (byte[] Pixels, int Width, int Height) Render(FrameworkElement element, int scale)
    {
        var root = (FrameworkElement)Window.GetWindow(element)!.Content;
        var whole = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale), (int)Math.Ceiling(root.ActualHeight * scale), 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        whole.Render(root);
        var at = element.TranslatePoint(new Point(0, 0), root);
        int x = (int)Math.Round(at.X * scale), y = (int)Math.Round(at.Y * scale);
        int width = (int)Math.Round(element.ActualWidth * scale), height = (int)Math.Round(element.ActualHeight * scale);
        var pixels = new byte[width * height * 4];
        new CroppedBitmap(whole, new Int32Rect(x, y, width, height)).CopyPixels(pixels, width * 4, 0);
        return (pixels, width, height);
    }

    private static bool Near(byte[] pixels, int width, int x, int y, Color color)
    {
        var at = (y * width + x) * 4;
        return Math.Abs(pixels[at + 2] - color.R) < 40 && Math.Abs(pixels[at + 1] - color.G) < 40 && Math.Abs(pixels[at] - color.B) < 40 && pixels[at + 3] > 200;
    }

    /// <summary>
    /// The words' ink in the box's left part (the magnifier and the border left out): its left edge to a fraction of a
    /// pixel (by how much of the first column it covers), its first row and the row after its last.
    /// </summary>
    private static (double Left, int Top, int Bottom) Ink((byte[] Pixels, int Width, int Height) picture)
    {
        var (pixels, width, height) = picture;
        // (the box's fill: the colour in the middle of its right half, away from words and the magnifier)
        int Gray(int x, int y) { var at = (y * width + x) * 4; return (pixels[at] + pixels[at + 1] + pixels[at + 2]) / 3; }
        var fill = Gray(width / 2 + 40, height / 2);
        int Depth(int x, int y) => Math.Max(0, fill - Gray(x, y));
        var full = 0;
        for (var y = 6; y < height - 9; y++) for (var x = 6; x < width / 2; x++) full = Math.Max(full, Depth(x, y));
        Assert.True(full > 80, "no words drawn");
        var columns = Enumerable.Range(6, width / 2 - 6).Where(x => Enumerable.Range(6, height - 15).Any(y => Depth(x, y) > full / 8)).ToList();
        var rows = Enumerable.Range(6, height - 15).Where(y => columns.Any(x => Depth(x, y) > full / 2)).ToList();
        var first = columns[0];
        var cover = Enumerable.Range(6, height - 15).Max(y => Depth(first, y)) / (double)full;
        return (first + 1 - cover, rows[0], rows[^1] + 1);
    }

    // ---- On the screen: the caret itself, and the pictures ----

    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool on);

    private sealed record Shot(byte[] Pixels, int Width, int Height)
    {
        public int Gray(int x, int y) { var at = (y * Width + x) * 4; return (Pixels[at] + Pixels[at + 1] + Pixels[at + 2]) / 3; }

        public BitmapSource Enlarged(int times)
        {
            var big = new byte[Width * times * Height * times * 4];
            for (var y = 0; y < Height * times; y++)
                for (var x = 0; x < Width * times; x++)
                    Array.Copy(Pixels, ((y / times) * Width + x / times) * 4, big, (y * Width * times + x) * 4, 4);
            for (var at = 3; at < big.Length; at += 4) big[at] = 255;
            var source = BitmapSource.Create(Width * times, Height * times, 96, 96, PixelFormats.Bgra32, null, big, Width * times * 4);
            source.Freeze();
            return source;
        }
    }

    private static Shot Grab(Int32Rect r)
    {
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, r.Width, r.Height);
        var old = SelectObject(memory, bitmap);
        BitBlt(memory, 0, 0, r.Width, r.Height, screen, r.X, r.Y, 0x00CC0020 | 0x40000000);
        SelectObject(memory, old);
        var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(0, screen);
        var pixels = new byte[r.Width * r.Height * 4];
        new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, r.Width * 4, 0);
        return new Shot(pixels, r.Width, r.Height);
    }

    private static void SavePng(BitmapSource source, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>The caret's columns and rows in a picture of the box from <paramref name="margin"/> pixels out: the one tall bright (or dark) line.</summary>
    private static (int Left, int Right, int Top, int Bottom)? Caret(Shot shot, Shot without, int marginX, int marginY)
    {
        var changed = new List<(int X, int Y)>();
        for (var y = 0; y < shot.Height; y++)
            for (var x = 0; x < shot.Width; x++)
                if (Math.Abs(shot.Gray(x, y) - without.Gray(x, y)) > 60) changed.Add((x, y));
        if (changed.Count == 0) return null;
        return (changed.Min(p => p.X) - marginX, changed.Max(p => p.X) + 1 - marginX, changed.Min(p => p.Y) - marginY, changed.Max(p => p.Y) + 1 - marginY);
    }

    /// <summary>
    /// The search box on the screen (in CryptDrive's dark look, as this PC's Windows), unfocused, with the focus and its
    /// caret, and with "C" typed: the caret's pixels are Windows 11's (at a whole scale), and the three pictures are
    /// written enlarged four times to the folder <c>CRYPTDRIVE_SEARCH_CARET_PNG</c> names (with Windows 11's own beside
    /// them when <c>CRYPTDRIVE_SEARCH_CARET_REFERENCE</c> names a folder of them: 1-unfocused.png, 2-focused.png,
    /// 3-typed.png, the box from 24 × 18 px out). Otherwise nothing is drawn.
    /// </summary>
    [Fact]
    public void Screen_captures_match_windows_11()
    {
        var folder = Environment.GetEnvironmentVariable("CRYPTDRIVE_SEARCH_CARET_PNG");
        if (string.IsNullOrEmpty(folder)) return;
        var reference = Environment.GetEnvironmentVariable("CRYPTDRIVE_SEARCH_CARET_REFERENCE");
        Directory.CreateDirectory(folder);
        UseSettings();
        var log = new System.Text.StringBuilder();
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            AppTheme.Start(AppTheme.Dark);
            var previous = GetForegroundWindow();
            var window = NewWindow(ThemeMode.Dark, shown: true);
            try
            {
                window.Left = 40; window.Top = 40; window.Width = 1200; window.Height = 700;
                window.Topmost = true;
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                var foreground = GetWindowThreadProcessId(GetForegroundWindow(), out _);
                AttachThreadInput(GetCurrentThreadId(), foreground, true);
                SetForegroundWindow(handle);
                AttachThreadInput(GetCurrentThreadId(), foreground, false);
                window.Activate();
                Pump(1000);
                var (box, text, placeholder, _) = Parts(window);
                // (what a vault named "CryptDrive" shows, as the folder Windows 11's pictures were taken in)
                placeholder.Text = Loc.F("{0} の検索", "CryptDrive");
                Pump(200);
                var scale = VisualTreeHelper.GetDpi(box).PixelsPerDip;
                var topLeft = box.PointToScreen(new Point(0, 0));
                const int marginX = 24, marginY = 18;
                var area = new Int32Rect((int)Math.Round(topLeft.X) - marginX, (int)Math.Round(topLeft.Y) - marginY,
                    (int)Math.Round(box.ActualWidth * scale) + 2 * marginX, (int)Math.Round(box.ActualHeight * scale) + 2 * marginY);
                log.AppendLine($"scale {scale}, box at {topLeft}, {box.ActualWidth} x {box.ActualHeight} DIP, window active {window.IsActive}");
                var unfocused = Grab(area);

                text.Focus();
                Keyboard.Focus(text);
                // (the caret blinks: the pictures with it and without it)
                Shot? on = null, off = null;
                for (var i = 0; i < 40 && (on is null || off is null); i++)
                {
                    Pump(40);
                    var frame = Grab(area);
                    var bright = Enumerable.Range(marginY + 10, (int)(box.ActualHeight * scale) - 20).Count(y => frame.Gray(marginX + (int)(11.5 * scale), y) > 150);
                    if (bright > 10 * scale) on ??= frame; else off ??= frame;
                }
                log.AppendLine($"keyboard focus {text.IsKeyboardFocused}, caret seen {on is not null}, without {off is not null}");
                log.AppendLine($"placeholder {placeholder.Foreground} opacity {placeholder.Opacity}, words {text.Foreground}, caret {text.CaretBrush}, fill {text.Background}");
                text.Text = "C";
                text.CaretIndex = 1;
                Shot? typedOn = null, typedOff = null;
                for (var i = 0; i < 40 && (typedOn is null || typedOff is null); i++)
                {
                    Pump(40);
                    var frame = Grab(area);
                    var caretX = marginX + (int)Math.Round((text.TranslatePoint(text.GetRectFromCharacterIndex(1).TopLeft, box).X + 0.5) * scale);
                    var bright = Enumerable.Range(marginY + 10, (int)(box.ActualHeight * scale) - 20).Count(y => frame.Gray(caretX, y) > 150);
                    if (bright > 10 * scale) typedOn ??= frame; else typedOff ??= frame;
                }

                SavePng(unfocused.Enlarged(4), Path.Combine(folder, "1-unfocused-x4.png"));
                if (on is not null) SavePng(on.Enlarged(4), Path.Combine(folder, "2-focused-caret-x4.png"));
                if (typedOn is not null) SavePng(typedOn.Enlarged(4), Path.Combine(folder, "3-typed-x4.png"));
                if (on is not null && off is not null && Caret(on, off, marginX, marginY) is { } caret)
                {
                    log.AppendLine($"caret (empty box): columns {caret.Left}..{caret.Right - 1}, rows {caret.Top}..{caret.Bottom - 1}");
                    if (scale == 3)
                    {
                        Assert.Equal((CaretLeftPx, CaretRightPx, CaretTopPx, CaretBottomPx), caret);
                    }
                }
                if (typedOn is not null && typedOff is not null && Caret(typedOn, typedOff, marginX, marginY) is { } after)
                    log.AppendLine($"caret (after \"C\"): columns {after.Left}..{after.Right - 1}, rows {after.Top}..{after.Bottom - 1}");

                if (!string.IsNullOrEmpty(reference))
                {
                    foreach (var (name, ours) in new[] { ("1-unfocused", unfocused), ("2-focused", on), ("3-typed", typedOn) })
                    {
                        var path = Path.Combine(reference, name + ".png");
                        if (ours is null || !File.Exists(path)) continue;
                        var theirs = new FormatConvertedBitmap(new BitmapImage(new Uri(path)), PixelFormats.Bgra32, null, 0);
                        // Windows 11's above, CryptDrive's below, both from the box's left edge, 4 times.
                        int width = Math.Min(theirs.PixelWidth, ours.Width), height = theirs.PixelHeight + 6 + ours.Height;
                        var pixels = new byte[width * height * 4];
                        var top = new byte[theirs.PixelWidth * theirs.PixelHeight * 4];
                        theirs.CopyPixels(top, theirs.PixelWidth * 4, 0);
                        for (var y = 0; y < theirs.PixelHeight; y++) Array.Copy(top, y * theirs.PixelWidth * 4, pixels, y * width * 4, width * 4);
                        for (var y = theirs.PixelHeight; y < theirs.PixelHeight + 6; y++) for (var x = 0; x < width; x++) { var at = (y * width + x) * 4; pixels[at] = 0; pixels[at + 1] = 0; pixels[at + 2] = 200; pixels[at + 3] = 255; }
                        for (var y = 0; y < ours.Height; y++) Array.Copy(ours.Pixels, y * ours.Width * 4, pixels, (theirs.PixelHeight + 6 + y) * width * 4, width * 4);
                        SavePng(new Shot(pixels, width, height).Enlarged(4), Path.Combine(folder, $"{name}-windows11-above-cryptdrive-below-x4.png"));
                    }
                }
            }
            finally
            {
                window.Close();
                AppTheme.Start(null);
                if (previous != 0) SetForegroundWindow(previous);
            }
        });
        File.WriteAllText(Path.Combine(folder, "measured.txt"), log.ToString());
        _output.WriteLine(log.ToString());
    }
}
