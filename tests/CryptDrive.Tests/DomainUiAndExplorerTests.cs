#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Windows;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using System.Windows;
using Xunit.Abstractions;
using Xunit;

namespace CryptDrive.Tests;

// ---------------------------------------------------------------- AstraQaTests.cs
/// <summary>
/// A file's bytes that stop arriving half way (GPT-6.2-astra's QA, collab-audit-astra-low-part2.md §3). At the time of
/// the audit the read failed with what had arrived; since 1.0 the rest of the range is asked for again from where it
/// stopped (<see cref="DriveApi.ReadAsync"/>), each byte is counted once, and a connection that keeps dropping still
/// fails the read after a few tries.
/// </summary>
public class AstraQaTests
{
    /// <summary>A body handed out one byte per read; after <paramref name="dropAfter"/> bytes the connection drops.</summary>
    private sealed class Body(byte[] bytes, int? dropAfter) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (dropAfter is { } after && Position == after) throw new IOException("fixture disconnect");
            return base.ReadAsync(buffer[..1], token);
        }
    }

    /// <summary>A file of seven bytes (…, 10, 20 at 5 and 6); <paramref name="dropAfter"/> says after how many bytes the answer to each request (by its number) drops.</summary>
    private sealed class Handler(Func<int, int?> dropAfter) : HttpMessageHandler
    {
        private static readonly byte[] File = [1, 2, 3, 4, 5, 10, 20];
        public readonly List<string> Ranges = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var range = request.Headers.Range!.Ranges.Single();
            Ranges.Add(request.Headers.Range.ToString());
            var (from, to) = ((int)range.From!.Value, (int)Math.Min(range.To!.Value, File.Length - 1));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new Body(File[from..(to + 1)], dropAfter(Ranges.Count)))
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RangeBodyRead(bool drop)
    {
        // (the first answer drops after one byte; the next ones arrive whole)
        using var handler = new Handler(request => drop && request == 1 ? 1 : null);
        var api = new DriveApi(_ => Task.FromResult("fixture"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var bytes = new byte[2];
        var received = 0;
        Assert.Equal(2, await api.ReadAsync("fixture", 5, bytes, CancellationToken.None, n => received += n));
        Assert.Equal(2, received);
        Assert.Equal(new byte[] { 10, 20 }, bytes);
        // The rest only is asked for again, from where it stopped.
        Assert.Equal(drop ? ["bytes=5-6", "bytes=6-6"] : new[] { "bytes=5-6" }, handler.Ranges);
    }

    [Fact]
    public async Task A_body_that_keeps_dropping_fails_the_read_after_a_few_tries()
    {
        using var handler = new Handler(_ => 0);
        var api = new DriveApi(_ => Task.FromResult("fixture"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var received = 0;
        await Assert.ThrowsAsync<IOException>(() => api.ReadAsync("fixture", 5, new byte[2], CancellationToken.None, n => received += n));
        Assert.Equal(0, received);
        Assert.Equal(5, handler.Ranges.Count);
        Assert.All(handler.Ranges, range => Assert.Equal("bytes=5-6", range));
    }

    /// <summary>
    /// A read that reaches the end the reader knows asks for one byte more: a file that grew since is "changed", never
    /// read as the whole file up to its old end (F52-07).
    /// </summary>
    [Fact]
    public async Task A_read_to_the_end_the_reader_knows_tells_a_file_that_grew()
    {
        using var handler = new Handler(_ => null);
        var api = new DriveApi(_ => Task.FromResult("fixture"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        // The reader knows the file as 5 bytes long; it holds 7.
        var error = await Assert.ThrowsAsync<DriveItemChangedException>(() => api.ReadAsync("fixture", 0, new byte[5], CancellationToken.None, null, expectedSize: 5));
        Assert.True(error.ActualSize > 5);
        Assert.Equal(["bytes=0-5"], handler.Ranges);
        // As long as the reader is right about the end, the same read is an ordinary one.
        var whole = new byte[7];
        Assert.Equal(7, await api.ReadAsync("fixture", 0, whole, CancellationToken.None, null, expectedSize: 7));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 10, 20 }, whole);
    }
}

// ---------------------------------------------------------------- SearchBoxCaretTests.cs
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

// ---------------------------------------------------------------- SteadyDialogTests.cs
/// <summary>
/// A check box, a switch or the eye of a password never changes the size of the window it is in: the lock dialog's
/// words under "このPCに保存した自動解錠キーも削除する" keep room for the longer of their two texts in every language, and
/// a password input is as tall shown as hidden.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class SteadyDialogTests
{
    private static T Find<T>(DependencyObject parent, Func<T, bool> which) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T found && which(found)) return found;
            if (Find(child, which) is { } deeper) return deeper;
        }
        return null!;
    }

    [Fact]
    public void TheLockDialogKeepsItsSizeWhenItsBoxIsCheckedInEveryLanguage()
    {
        WindowPagesTests.OnSta(() =>
        {
            try
            {
                foreach (var (code, _) in Loc.Languages.Where(language => language.Code.Length > 0))
                {
                    Loc.SetForTesting(code);
                    var sizes = new List<(double Width, double Height)>();
                    string? first = null, checkedText = null;
                    Dialogs.ShowForTesting = window =>
                    {
                        // (the app's icon is made once, on another test's thread)
                        window.Icon = null;
                        window.ShowActivated = false;
                        window.Left = -20000;
                        window.Top = -20000;
                        window.Show();
                        window.UpdateLayout();
                        var box = Find<CheckBox>(window, check => System.Windows.Automation.AutomationProperties.GetAutomationId(check) == "ConfirmOption");
                        var note = Find<TextBlock>(window, text => System.Windows.Automation.AutomationProperties.GetAutomationId(text) == "ConfirmOptionNote");
                        first = note.Text;
                        sizes.Add((window.ActualWidth, window.ActualHeight));
                        foreach (var on in new[] { true, false, true })
                        {
                            box.IsChecked = on;
                            window.UpdateLayout();
                            if (on) checkedText = note.Text;
                            sizes.Add((window.ActualWidth, window.ActualHeight));
                        }
                        window.Close();
                    };
                    const string shortNote = "Option is off: current settings stay unchanged.";
                    const string longNote = "Option is on: this longer explanatory note wraps across multiple lines to verify that Dialogs.ConfirmWithCheck reserves enough vertical room up front so toggling the checkbox never resizes the dialog window.";
                    string NoteFor(bool on) => on ? longNote : shortNote;
                    Dialogs.ConfirmWithCheck(null, "Confirm action?", "Verify steady height when toggling an option.", "Enable additional option", NoteFor, Loc.T("ロックする"), cancelText: Loc.T("しない"));
                    Assert.Equal(4, sizes.Count);
                    // The words do change; the window does not, not by a fraction of a DIP.
                    Assert.Equal(shortNote, first);
                    Assert.Equal(longNote, checkedText);
                    Assert.All(sizes, size => Assert.Equal(sizes[0], size));
                }
            }
            finally
            {
                Dialogs.ShowForTesting = null;
                Loc.SetForTesting(Loc.Source);
            }
        });
    }

    [Fact]
    public void ThePasswordInputIsAsTallShownAsHidden()
    {
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var box = new SecretBox { Width = 400 };
            var window = new Window { Content = box, SizeToContent = SizeToContent.Height, Width = 440, ShowActivated = false, Left = -20000, Top = -20000 };
            try
            {
                window.Show();
                box.Password = "pa ss 日本語!";
                window.UpdateLayout();
                var heights = new List<double> { window.ActualHeight };
                foreach (var show in new[] { true, false, true, false })
                {
                    box.Reveal(show);
                    window.UpdateLayout();
                    heights.Add(window.ActualHeight);
                }
                Assert.All(heights, height => Assert.Equal(heights[0], height));
                Assert.Equal("pa ss 日本語!", box.Password);
            }
            finally { window.Close(); }
        });
    }

    /// <summary>The room kept for words that change: the longest of them, whichever is shown.</summary>
    [Fact]
    public void ASteadyNoteIsAsTallAsItsLongestText()
    {
        WindowPagesTests.OnSta(() =>
        {
            var (area, said) = Dialogs.SteadyNote(["短い", string.Concat(Enumerable.Repeat("長い文章です。", 30))], () => new TextBlock { TextWrapping = TextWrapping.Wrap });
            said.Text = "短い";
            area.Measure(new Size(300, double.PositiveInfinity));
            var tall = area.DesiredSize.Height;
            said.Text = string.Concat(Enumerable.Repeat("長い文章です。", 30));
            area.Measure(new Size(300, double.PositiveInfinity));
            Assert.Equal(tall, area.DesiredSize.Height);
            Assert.True(tall > 40);
            Assert.All(area.Children.OfType<TextBlock>().Where(text => !ReferenceEquals(text, said)), sizer =>
            {
                Assert.Equal(Visibility.Hidden, sizer.Visibility);
                Assert.False(sizer.IsHitTestVisible);
                Assert.False(sizer.Focusable);
            });
        });
    }
}

// ---------------------------------------------------------------- ThemeTests.cs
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
                    var languages = All<ComboBox>(page).Single(box => box.Items.Cast<ComboBoxItem>().Any(item => (string)item.Content == "自動（Windows の設定）"));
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

// ---------------------------------------------------------------- TransferWindowLayoutTests.cs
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

// ---------------------------------------------------------------- TransferWindowTests.cs
/// <summary>
/// The transfers' figures (the speed and time left as the queue estimates them, src/CryptDrive/Upload/TransferProgress.cs,
/// and their wording), and the transfer window made as Windows 11 Explorer's (src/CryptDrive/Windows/NativeTransferProgress.cs,
/// TransferStatusWindow.cs): its icon and taskbar button (the explorer's), its title, its sections, the details shown
/// or hidden, the speed graph, and a failure said once the job ends. The window is made on an STA thread of its own,
/// with its handle, never put on the screen (<see cref="NativeTransferProgress.Visible"/>). In the language collection
/// (T-2): the window's details choice is a static that <see cref="TransferWindowLayoutTests"/> changes too, and the
/// words checked are the Japanese source's.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TransferWindowTests
{
    public TransferWindowTests() => CryptDrive.Localization.Loc.SetForTesting(CryptDrive.Localization.Loc.Source);

    private static TransferJob Job(string title = "a.txt をアップロード") => new(title, "文書", (_, _) => Task.CompletedTask, "vault");

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    // ---------------------------------------------------------------- the estimate

    [Fact]
    public void TheSpeedIsUnknownUntilHalfASecondWasMeasured()
    {
        var estimate = new TransferEstimate();
        Assert.Equal(0, estimate.BytesPerSecond);
        Assert.Null(estimate.Remaining(1000));
        estimate.Sample(Seconds(0.2), 200);
        Assert.Equal(0, estimate.BytesPerSecond);
        Assert.Null(estimate.Remaining(800));
        estimate.Sample(Seconds(0.5), 500);
        Assert.Equal(1000, estimate.BytesPerSecond, 1);
        Assert.Equal(Seconds(0.5), estimate.Remaining(500)!.Value);
    }

    [Fact]
    public void TheSpeedIsOverTheLastSecondsNotSinceTheStart()
    {
        // 1 MB/s for 10 s, then a stall: the speed measured over the last 5 s falls towards 0 instead of staying near the average.
        var estimate = new TransferEstimate(Seconds(5));
        for (var second = 1; second <= 10; second++) estimate.Sample(Seconds(second), second * 1_000_000L);
        Assert.Equal(1_000_000, estimate.BytesPerSecond, 1);
        for (var second = 11; second <= 30; second++) estimate.Sample(Seconds(second), 10_000_000L);
        Assert.True(estimate.BytesPerSecond < 10_000, $"speed after a 20 s stall: {estimate.BytesPerSecond}");
        // A speedup is followed too (smoothed, so not at once).
        for (var second = 31; second <= 50; second++) estimate.Sample(Seconds(second), 10_000_000L + (second - 30) * 2_000_000L);
        Assert.InRange(estimate.BytesPerSecond, 1_900_000, 2_000_001);
    }

    [Fact]
    public void TheSpeedIsSmoothedSoItDoesNotJumpAtEverySample()
    {
        var estimate = new TransferEstimate(Seconds(5));
        for (var second = 1; second <= 5; second++) estimate.Sample(Seconds(second), second * 1000L);
        var steady = estimate.BytesPerSecond;
        // One sample at ten times the pace moves the estimate, but by much less than the raw window speed would.
        estimate.Sample(Seconds(6), 5000 + 10_000);
        Assert.True(estimate.BytesPerSecond > steady);
        Assert.True(estimate.BytesPerSecond < 2 * steady, $"{estimate.BytesPerSecond} after one fast sample from {steady}");
    }

    [Fact]
    public void TheTimeLeftFollowsTheSpeedAndIsCapped()
    {
        var estimate = new TransferEstimate();
        estimate.Sample(Seconds(1), 2000);
        Assert.Equal(Seconds(5), estimate.Remaining(10_000)!.Value);
        Assert.Equal(TimeSpan.Zero, estimate.Remaining(0)!.Value);
        Assert.Equal(TimeSpan.Zero, estimate.Remaining(-5)!.Value);
        Assert.Equal(TimeSpan.FromDays(100), estimate.Remaining(long.MaxValue)!.Value);
    }

    [Theory]
    [InlineData(null, "計算しています…")]
    [InlineData(0.0, "約 5 秒")]
    [InlineData(1.0, "約 5 秒")]
    [InlineData(12.0, "約 15 秒")]
    [InlineData(59.0, "約 1 分")]
    [InlineData(61.0, "約 1 分 5 秒")]
    [InlineData(150.0, "約 2 分 30 秒")]
    [InlineData(3600.0, "約 1 時間")]
    [InlineData(3900.0, "約 1 時間 5 分")]
    [InlineData(3601.0, "約 1 時間")]
    [InlineData(86400.0, "1 日以上")]
    [InlineData(1e9, "1 日以上")]
    public void TheTimeLeftIsWordedAsExplorersInStepsOfFiveSeconds(double? seconds, string expected) =>
        Assert.Equal(expected, TransferEstimate.FormatRemaining(seconds is { } value ? TimeSpan.FromSeconds(value) : null));

    // ---------------------------------------------------------------- the progress record

    [Fact]
    public void TheProgressFiguresFollowFromTheBytes()
    {
        var progress = new TransferProgress("a.txt", 250, 1000, 100, Seconds(7.5), 1, 4);
        Assert.Equal(25, progress.Percent);
        Assert.Equal(750, progress.BytesLeft);
        Assert.Equal(3, progress.ItemsLeft);
        Assert.Equal(0, new TransferProgress(null, 0, 0, 0, null, 0, 0).Percent);
        Assert.Equal(100, new TransferProgress(null, 2000, 1000, 0, null, 5, 4).Percent);
        Assert.Equal(0, new TransferProgress(null, 2000, 1000, 0, null, 5, 4).ItemsLeft);
    }

    // ---------------------------------------------------------------- what the transfer window is given

    [Fact]
    public void BeforeAnythingIsCountedTheWindowCountsAndFollowsThePercent()
    {
        var job = Job();
        var figures = TransferProgressFigures.Of(job);
        Assert.True(figures.Counting);
        Assert.False(figures.Over);
        Assert.Equal(100UL, figures.PointsTotal);
        Assert.Equal(0UL, figures.PointsCurrent);
        job.State = TransferState.Running;
        job.Percent = 38.7;
        Assert.Equal(39UL, TransferProgressFigures.Of(job).PointsCurrent);
    }

    [Fact]
    public void ThePointsAreTheBytesTheSizeAndTheItemsTheQueuesFigures()
    {
        var job = Job();
        job.State = TransferState.Running;
        job.Progress = new TransferProgress("b.txt", 250, 1000, 100, Seconds(7.5), 1, 4);
        var figures = TransferProgressFigures.Of(job);
        Assert.False(figures.Counting);
        Assert.Equal((250UL, 1000UL), (figures.PointsCurrent, figures.PointsTotal));
        Assert.Equal((250UL, 1000UL), (figures.SizeCurrent, figures.SizeTotal));
        Assert.Equal((1UL, 4UL), (figures.ItemsCurrent, figures.ItemsTotal));
        Assert.Equal("b.txt", figures.CurrentFile);
        // No bytes known (empty files only): the items carry the bar.
        job.Progress = new TransferProgress(null, 0, 0, 0, null, 2, 5);
        Assert.Equal((2UL, 5UL), (TransferProgressFigures.Of(job).PointsCurrent, TransferProgressFigures.Of(job).PointsTotal));
        // Never more done than in all (a file grew while it was sent), never below zero.
        job.Progress = new TransferProgress(null, 2000, 1000, 0, null, 9, 4);
        var capped = TransferProgressFigures.Of(job);
        Assert.Equal(1000UL, capped.SizeCurrent);
        Assert.Equal(4UL, capped.ItemsCurrent);
    }

    [Fact]
    public void AJobThatIsOverFillsTheBarOrSaysItFailed()
    {
        var job = Job();
        job.Progress = new TransferProgress(null, 300, 1000, 0, null, 1, 3);
        job.State = TransferState.Completed;
        var done = TransferProgressFigures.Of(job);
        Assert.True(done.Over);
        Assert.False(done.Failed);
        Assert.Equal(done.PointsTotal, done.PointsCurrent);
        job.State = TransferState.Failed;
        var failed = TransferProgressFigures.Of(job);
        Assert.True(failed.Over);
        Assert.True(failed.Failed);
        Assert.Equal(300UL, failed.PointsCurrent);
    }

    [Fact]
    public void AFailedJobFollowedWithoutTheWindowIsSaidOnceItEnds()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            NativeTransferProgress.Enabled = false;
            try
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                var job = Job();
                TransferJob? said = null;
                var frame = new System.Windows.Threading.DispatcherFrame();
                NativeTransferProgress.Show(job, Places, dispatcher, failed => { said = failed; frame.Continue = false; });
                Assert.Null(NativeTransferProgress.Window);
                Assert.True(NativeTransferProgress.Shows(job));
                job.State = TransferState.Running;
                job.Detail = "disk full";
                job.State = TransferState.Failed;
                job.SetFinished();
                var timer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(5), System.Windows.Threading.DispatcherPriority.Normal, (_, _) => frame.Continue = false, dispatcher);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                timer.Stop();
                Assert.Same(job, said);
                Assert.False(NativeTransferProgress.Shows(job));
            }
            catch (Exception failure) { error = failure; }
            finally { NativeTransferProgress.Enabled = true; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(error);
    }

    // ---------------------------------------------------------------- the transfer window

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
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the STA test did not finish");
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    /// <summary>Runs the dispatcher until <paramref name="done"/> holds (or 5 seconds went by).</summary>
    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, _) => { if (done()) frame.Continue = false; }, Dispatcher.CurrentDispatcher);
        var limit = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Normal, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
        timer.Stop();
        limit.Stop();
    }

    private static void Click(System.Windows.Controls.Button button) =>
        button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>The pixels of an icon image (its largest frame).</summary>
    private static byte[] Pixels(System.Windows.Media.ImageSource? image)
    {
        var bitmap = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(image);
        var converted = new System.Windows.Media.Imaging.FormatConvertedBitmap(bitmap, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return pixels;
    }

    /// <summary>
    /// The image is CryptDrive's explorer's icon (CryptDrive-explorer.ico), not CryptDrive's own (CryptDrive.ico): the
    /// shared <see cref="CryptDriveWindow.ExplorerIconImage"/> itself, or its copy when another test thread loaded it.
    /// </summary>
    private static void AssertExplorerIcon(System.Windows.Media.ImageSource? icon)
    {
        Assert.NotNull(icon);
        if (ReferenceEquals(icon, CryptDriveWindow.ExplorerIconImage)) return;
        Assert.Equal(Pixels(CryptDriveWindow.LoadAppIcon("PlainDrive-explorer.ico")), Pixels(icon));
        Assert.NotEqual(Pixels(CryptDriveWindow.LoadAppIcon("PlainDrive.ico")), Pixels(icon));
    }

    private static readonly TransferPlaces Places = new(@"C:\Users\me\写真", @"C:\Users\me\AppData\Local\Temp\保管庫\文書");

    [Fact]
    public void TheWindowHasTheExplorersIconAndTaskbarButton()
    {
        Sta(() =>
        {
            var prevDev = VaultCatalog.IsDevModeForTesting.Value;
            VaultCatalog.IsDevModeForTesting.Value = false;
            var window = new TransferStatusWindow();
            try
            {
                new WindowInteropHelper(window).EnsureHandle();
                Assert.NotNull(CryptDriveWindow.ExplorerIconImage);
                AssertExplorerIcon(window.Icon);
                // (one taskbar button with CryptDrive's explorer: the taskbar shows the settings and the explorer only)
                Assert.Equal(WindowIdentity.Explorer, TransferStatusWindow.AppUserModelIdOf(window));
                Assert.True(window.ShowInTaskbar);
                Assert.Null(window.Owner);
                Assert.NotNull(window.TaskbarItemInfo);
                Assert.Equal(TransferStatusWindow.WindowWidth, window.Width);
            }
            finally
            {
                window.Close();
                VaultCatalog.IsDevModeForTesting.Value = prevDev;
            }
        });
    }

    [Fact]
    public void TheWindowsBackgroundIsNeutral()
    {
        Sta(() =>
        {
            var window = new TransferStatusWindow();
            try
            {
                var background = Assert.IsType<System.Windows.Media.SolidColorBrush>(window.Background).Color;
                Assert.Contains(background, new[] { System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20), System.Windows.Media.Color.FromRgb(0xF3, 0xF3, 0xF3) });
                Assert.Equal(background.R, background.G);
                Assert.Equal(background.G, background.B);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void TheTitleSaysThePercentAsExplorersDoes()
    {
        var job = Job();
        job.State = TransferState.Running;
        Assert.Equal("コピーの準備中…", TransferStatusWindow.TitleFor([job]));
        job.Progress = new TransferProgress("b.txt", 429, 1000, 100, Seconds(5), 1, 4);
        Assert.Equal("42% 完了", TransferStatusWindow.TitleFor([job]));
        job.Pause();
        Assert.Equal("一時停止中 - 42% 完了", TransferStatusWindow.TitleFor([job]));
        job.Resume();
        var other = Job("c.txt をアップロード");
        other.State = TransferState.Running;
        other.Progress = new TransferProgress("c.txt", 0, 1000, 0, null, 0, 2);
        // Together, by their bytes: 429 of 2000.
        Assert.Equal("2 件の操作を実行中 - 21% 完了", TransferStatusWindow.TitleFor([job, other]));
        // A move counts as "移動の準備中…"; a copy (an upload, a save) as "コピーの準備中…".
        var move = new TransferJob("a を移動", "文書", (_, _) => Task.CompletedTask, "vault") { Kind = TransferKind.Move };
        move.State = TransferState.Running;
        Assert.Equal("移動の準備中…", TransferStatusWindow.TitleFor([move]));
        var copy = new TransferJob("a をコピー", "文書", (_, _) => Task.CompletedTask, "vault") { Kind = TransferKind.Copy };
        copy.State = TransferState.Running;
        Assert.Equal("コピーの準備中…", TransferStatusWindow.TitleFor([copy]));
    }

    /// <summary>
    /// Owner's check 2026-12-05: the transfers' progress shows on CryptDrive's explorer's taskbar button (the folder with
    /// the shield), in every explorer window open, also while the transfer window is closed: counting, then the percent
    /// (read again by the window as the job goes), yellow while paused, gone once it is over. The settings' window (the
    /// cloud with the shield) shows no progress at all.
    /// </summary>
    [Fact]
    public void TheExplorersTaskbarButtonShowsTheTransfersAndTheSettingsWindowShowsNone()
    {
        var settings = Path.Combine(TestIsolation.Root, "taskbar-" + Guid.NewGuid().ToString("N"), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        Sta(() =>
        {
            AppSettings.PathForTesting.Value = settings;
            new AppSettings().Save();
            CryptDrive.Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var queue = new TransferQueue(Dispatcher.CurrentDispatcher);
            var host = new CryptDrive.Explorer.ExplorerHost
            {
                Queue = queue, ShowTransfer = (_, _) => { }, ProviderFor = _ => null, OpenSettings = _ => { }
            };
            var explorer = new CryptDrive.Explorer.VaultExplorerWindow(host) { ShowActivated = false };
            var another = new CryptDrive.Explorer.VaultExplorerWindow(host) { ShowActivated = false };
            var settingsWindow = new CryptDriveWindow(_ => null, () => []) { AllowClose = true };
            var finish = new TaskCompletionSource();
            try
            {
                Assert.Null(settingsWindow.TaskbarItemInfo);
                Assert.NotNull(explorer.TaskbarItemInfo);
                Assert.Equal((TaskbarItemProgressState.None, 0d), (explorer.TaskbarItemInfo!.ProgressState, explorer.TaskbarItemInfo.ProgressValue));

                var job = queue.Enqueue(new TransferJob("b.txt をアップロード", "文書", (_, _) => finish.Task, "vault"));
                PumpUntil(() => job.State == TransferState.Running);
                Assert.Equal(TaskbarItemProgressState.Indeterminate, explorer.TaskbarItemInfo!.ProgressState);
                job.Progress = new TransferProgress("b.txt", 250, 1000, 100, null, 0, 1);
                // (read by the windows themselves as the job goes)
                PumpUntil(() => explorer.TaskbarItemInfo.ProgressState == TaskbarItemProgressState.Normal && another.TaskbarItemInfo!.ProgressState == TaskbarItemProgressState.Normal);
                Assert.Equal((TaskbarItemProgressState.Normal, 0.25), (explorer.TaskbarItemInfo.ProgressState, explorer.TaskbarItemInfo.ProgressValue));
                Assert.Equal((TaskbarItemProgressState.Normal, 0.25), (another.TaskbarItemInfo!.ProgressState, another.TaskbarItemInfo.ProgressValue));
                Assert.True(job.Pause());
                PumpUntil(() => explorer.TaskbarItemInfo.ProgressState == TaskbarItemProgressState.Paused);
                Assert.Equal((TaskbarItemProgressState.Paused, 0.25), (explorer.TaskbarItemInfo.ProgressState, explorer.TaskbarItemInfo.ProgressValue));
                Assert.True(job.Resume());
                Assert.Null(settingsWindow.TaskbarItemInfo);

                // A window closed follows the transfers no more; the one left open does.
                another.Close();
                finish.SetResult();
                PumpUntil(() => !job.IsActive && explorer.TaskbarItemInfo.ProgressState == TaskbarItemProgressState.None);
                Assert.Equal((TaskbarItemProgressState.None, 0d), (explorer.TaskbarItemInfo.ProgressState, explorer.TaskbarItemInfo.ProgressValue));
                Assert.Null(settingsWindow.TaskbarItemInfo);
            }
            finally
            {
                finish.TrySetResult();
                foreach (var window in new System.Windows.Window[] { explorer, another, settingsWindow })
                {
                    try { window.Close(); }
                    catch (InvalidOperationException) { }
                }
            }
        });
    }

    [Fact]
    public void TheTaskbarButtonShowsTheProgressPausedOrCounting()
    {
        var job = Job();
        job.State = TransferState.Running;
        Assert.Equal(TaskbarItemProgressState.Indeterminate, TransferStatusWindow.TaskbarProgress([job]).State);
        job.Progress = new TransferProgress("b.txt", 250, 1000, 100, null, 0, 1);
        Assert.Equal((TaskbarItemProgressState.Normal, 0.25), TransferStatusWindow.TaskbarProgress([job]));
        job.Pause();
        Assert.Equal((TaskbarItemProgressState.Paused, 0.25), TransferStatusWindow.TaskbarProgress([job]));
        job.Resume();
        job.State = TransferState.Completed;
        Assert.Equal(TaskbarItemProgressState.None, TransferStatusWindow.TaskbarProgress([job]).State);
    }

    /// <summary>
    /// Sol P3-1: the explorer's taskbar button is shared by the transfer window and CryptDrive's explorer windows (Windows
    /// groups them and shows one window's progress). Each counts the same transfers: those still going, of the queue and of
    /// the transfer window's own, each once. A transfer finished a moment ago (still shown in the transfer window for half
    /// a second) is in none, so the percent no longer changes with the window it is taken from.
    /// </summary>
    [Fact]
    public void EveryWindowOfTheExplorersButtonCountsTheSameTransfers()
    {
        var going = Job("b.txt をアップロード");
        going.State = TransferState.Running;
        going.Progress = new TransferProgress("b.txt", 250, 1000, 100, null, 0, 1);
        var finished = Job("a.txt をアップロード");
        finished.Progress = new TransferProgress("a.txt", 1000, 1000, 100, null, 1, 1);
        finished.State = TransferState.Completed;
        var other = Job("c.txt をアップロード");
        other.State = TransferState.Running;
        other.Progress = new TransferProgress("c.txt", 500, 1000, 100, null, 0, 1);
        IReadOnlyList<TransferJob> queue = [finished, going, other];
        var transferWindow = TransferStatusWindow.TaskbarProgress(TransferStatusWindow.TaskbarJobs(queue, [finished, going]));
        var explorer = TransferStatusWindow.TaskbarProgress(TransferStatusWindow.TaskbarJobs(queue, []));
        Assert.Equal(explorer, transferWindow);
        Assert.Equal([going, other], TransferStatusWindow.TaskbarJobs(queue, [finished, going]));
        Assert.Equal(TransferStatusWindow.TaskbarProgress([going, other]), transferWindow);
        Assert.Equal(TaskbarItemProgressState.Normal, transferWindow.State);
    }

    [Fact]
    public void TheHeadingNamesTheFoldersAsExplorersDoes()
    {
        var job = Job();
        Assert.Equal("コピー中: 写真 から 文書", TransferSection.HeadingFor(job, Places));
        job.Progress = new TransferProgress("a.txt", 0, 10, 0, null, 0, 120);
        Assert.Equal("120 個の項目をコピー中: 写真 から 文書", TransferSection.HeadingFor(job, Places));
        // The folders' names are parts of their own (drawn in the accent colour), the words around them not.
        Assert.Equal([("120 個の項目をコピー中: ", false), ("写真", true), (" から ", false), ("文書", true)], TransferSection.HeadingParts(job, Places));
        var move = new TransferJob("a を移動", "文書", (_, _) => Task.CompletedTask, "vault") { Kind = TransferKind.Move };
        Assert.Equal("移動中: 写真 から 文書", TransferSection.HeadingFor(move, Places));
        move.Progress = new TransferProgress("a", 0, 0, 0, null, 1, 3);
        Assert.Equal("3 個の項目を移動中: 写真 から 文書", TransferSection.HeadingFor(move, Places));
        Assert.Equal("C:", TransferSection.PlaceName(@"C:\"));
        Assert.Equal("文書", TransferSection.PlaceName("保管庫/文書/"));
    }

    [Fact]
    public void TheSpeedHistoryKeepsTheWholeTransferAlongItsProgress()
    {
        var history = new SpeedHistory();
        Assert.True(history.Sample(Seconds(0), 100, 0.1));
        Assert.False(history.Sample(Seconds(0.1), 999, 0.2));
        Assert.True(history.Sample(Seconds(1), double.NaN, 0.3));
        Assert.True(history.Sample(Seconds(2), -5, 0.25));
        Assert.Equal([100.0, 0, 0], history.Values);
        // (the progress never goes back)
        Assert.Equal([0.1, 0.3, 0.3], history.Progresses);
        for (var second = 3; second < 3 + 2 * SpeedHistory.Capacity; second++) history.Sample(Seconds(second), second, 0.3 + second / 10_000.0);
        Assert.InRange(history.Values.Count, SpeedHistory.Capacity / 2, SpeedHistory.Capacity);
        // (a long transfer keeps its whole line: the first speed and the last stay)
        Assert.Equal(100, history.Values[0]);
        Assert.Equal(2 + 2 * SpeedHistory.Capacity, history.Values[^1]);
        Assert.Equal(2 + 2 * SpeedHistory.Capacity, history.Peak);
    }

    [Fact]
    public void TheGraphRunsAlongThePartDoneWithTheSpeedsInItsLowerHalf()
    {
        var inner = new System.Windows.Rect(2, 2, 300, 80);
        Assert.Empty(SpeedGraph.Points([], [], inner, 0.5));
        // (as Windows' graph: across is how far the transfer was, up is the speed on a scale of twice the highest)
        var points = SpeedGraph.Points([10, 20, 5], [0, 0.25, 0.5], inner, 0.5);
        Assert.Equal([2.0, 77.0, 152.0], points.Select(point => point.X));
        Assert.Equal(40, SpeedGraph.Top([10, 20, 5]));
        Assert.Equal(82 - 20.0 / 40 * 80, points[1].Y, 3);
        Assert.Equal(82 - 10.0 / 40 * 80, points[0].Y, 3);
        Assert.All(points, point => Assert.InRange(point.Y, 42, 82));
        // (speeds kept without their progress spread evenly along the part done)
        var spread = SpeedGraph.Points([1, 1, 1], [double.NaN, double.NaN, double.NaN], inner, 0.5);
        Assert.Equal([2.0, 77.0, 152.0], spread.Select(point => point.X));
    }

    [Fact]
    public void JobsShowInOneWindowWithTheirGraphsAndItClosesWhenTheyAreOver()
    {
        Sta(() =>
        {
            var prevDev = VaultCatalog.IsDevModeForTesting.Value;
            VaultCatalog.IsDevModeForTesting.Value = false;
            NativeTransferProgress.Visible = false;
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var first = Job();
                var second = Job("b.txt をアップロード");
                var failures = new List<TransferJob>();
                first.State = TransferState.Running;
                NativeTransferProgress.Show(first, Places, dispatcher, failures.Add);
                NativeTransferProgress.Show(second, Places, dispatcher, failures.Add);
                var window = NativeTransferProgress.Window;
                Assert.NotNull(window);
                Assert.Equal([first, second], window!.Jobs);
                AssertExplorerIcon(window.Icon);
                Assert.Equal(WindowIdentity.Explorer, TransferStatusWindow.AppUserModelIdOf(window));

                // Details shown by default: the graph, the percent, the speed and the three lines.
                first.Progress = new TransferProgress(@"C:\Users\me\写真\a.txt", 500, 1000, 2 * 1024 * 1024, Seconds(12), 1, 3);
                window.SetDetailed(true);
                var section = window.SectionOf(first)!;
                Assert.True(section.ShowsGraph);
                Assert.Equal("3 個の項目をコピー中: 写真 から 文書", section.Heading);
                Assert.Equal("50% 完了", section.PercentText);
                Assert.Equal("速度: 2.0 MB/秒", section.SpeedText);
                Assert.Equal("名前: a.txt", section.NameLine);
                Assert.Equal("残り時間: 約 15 秒", section.RemainingLine);
                Assert.Equal("残りの項目: 2 (500 B)", section.ItemsLine);
                Assert.Equal([2.0 * 1024 * 1024], section.History.Values);
                Assert.Equal(section.History.Values, section.Graph.Samples);
                Assert.Equal(0.5, section.Graph.Progress);
                Assert.Equal("待機中", window.SectionOf(second)!.PercentText);
                Assert.StartsWith("2 件の操作を実行中 - ", window.Title);

                // ⏸ pauses the job (the graph turns yellow and stops), ▶ resumes it.
                Click(section.PauseButton);
                Assert.True(first.IsPaused);
                Assert.True(section.Graph.Paused);
                Assert.Equal("一時停止中 - 50% 完了", section.PercentText);
                Assert.Equal("操作を再開", section.PauseButton.ToolTip);
                // (the resume button is Windows 11's filled triangle: Segoe Fluent Icons' PlaySolid in dark mode)
                var resume = Assert.IsType<TransferIcon>(section.PauseButton.Content);
                Assert.Equal(TransferIconKind.Resume, resume.Kind);
                Assert.Equal(((char)0xF5B0).ToString(), TransferIcon.FluentGlyph(resume.Kind));
                Click(section.PauseButton);
                Assert.False(first.IsPaused);
                Assert.Equal("操作を一時停止", section.PauseButton.ToolTip);

                // Details hidden: the slim bar alone, for every section.
                window.SetDetailed(false);
                Assert.False(window.Detailed);
                Assert.False(section.ShowsGraph);
                Assert.Equal(0.5, section.Bar.Value);
                window.SetDetailed(true);
                Assert.True(section.ShowsGraph);

                // ✕ calls the job off; a failed one leaves the window and is said; the window closes with the last.
                second.State = TransferState.Running;
                Click(window.SectionOf(second)!.CancelButton);
                Assert.True(second.Token.IsCancellationRequested);
                second.State = TransferState.Canceled;
                second.SetFinished();
                PumpUntil(() => window.SectionOf(second) is null);
                Assert.Equal([first], window.Jobs);
                var closed = false;
                window.Closed += (_, _) => closed = true;
                first.Detail = "disk full";
                first.State = TransferState.Failed;
                first.SetFinished();
                PumpUntil(() => closed && failures.Count > 0);
                Assert.True(closed);
                Assert.Equal([first], failures);
                Assert.False(NativeTransferProgress.Shows(first));
                Assert.Null(NativeTransferProgress.Window);
            }
            finally
            {
                NativeTransferProgress.Visible = true;
                NativeTransferProgress.Window?.Close();
                VaultCatalog.IsDevModeForTesting.Value = prevDev;
            }
        });
    }

    [Fact]
    public void ClosingTheWindowCallsItsTransfersOff()
    {
        Sta(() =>
        {
            NativeTransferProgress.Visible = false;
            try
            {
                var job = Job();
                job.State = TransferState.Running;
                NativeTransferProgress.Show(job, Places, Dispatcher.CurrentDispatcher, _ => { });
                NativeTransferProgress.Window!.Close();
                Assert.True(job.Token.IsCancellationRequested);
                Assert.Null(NativeTransferProgress.Window);
            }
            finally { NativeTransferProgress.Visible = true; }
        });
    }

    [Fact]
    public void AJobThatIsOverGetsNoWindow()
    {
        Sta(() =>
        {
            NativeTransferProgress.Visible = false;
            try
            {
                var job = Job();
                job.State = TransferState.Completed;
                NativeTransferProgress.Show(job, Places, Dispatcher.CurrentDispatcher, _ => { });
                Assert.Null(NativeTransferProgress.Window);
            }
            finally { NativeTransferProgress.Visible = true; }
        });
    }

    // ---------------------------------------------------------------- speed spike & Y-axis scaling regressions

    [Fact]
    public async Task SkipResumeUploadMeasuresOnlyUploadedBytesNotSkippedFiles()
    {
        Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();

        try
        {
            const long skippedSize = 500_000_000L; // 500 MB each (1 GB skipped in < 1 ms)
            const long uploadedSize = 1_000_000L;  // 1 MB paced over ~1.0 s (~1 MB/s)
            var fs = new PacedSkipUploadFs(
            [
                new CryptDrive.Explorer.VaultFsItem("ep01.mp4", "ep01.mp4", false, skippedSize, DateTime.UtcNow),
                new CryptDrive.Explorer.VaultFsItem("ep02.mp4", "ep02.mp4", false, skippedSize, DateTime.UtcNow),
            ]);
            CryptDrive.Explorer.ITransferSource[] sources =
            [
                new VirtualUploadSource("ep01.mp4", skippedSize),
                new VirtualUploadSource("ep02.mp4", skippedSize),
                new VirtualUploadSource("ep03.mp4", uploadedSize),
            ];
            var snapshots = new List<TransferProgress>();
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() =>
            {
                var created = queue.Upload(fs, sources, "", ExistingFilePolicy.Skip, new HashSet<string>(StringComparer.OrdinalIgnoreCase), deleteSources: false);
                created.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(TransferJob.Progress) && created.Progress is { } p)
                        lock (snapshots) snapshots.Add(p);
                };
                return created;
            });

            await job.Finished.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(["ep03.mp4"], fs.Uploaded);

            List<TransferProgress> recorded;
            lock (snapshots) recorded = [.. snapshots];
            Assert.NotEmpty(recorded);
            // Skipped files advance completion % and BytesDone immediately (like Explorer).
            Assert.True(recorded[0].BytesDone >= 2 * skippedSize, $"expected first progress past skipped bytes, got {recorded[0].BytesDone}");
            Assert.True(recorded[0].Percent >= 99.0, $"expected first percent >= 99%, got {recorded[0].Percent}");
            Assert.Equal(2, recorded[0].ItemsDone);
            // Speed reflects ONLY the non-skipped paced upload (~1 MB/s), never spiking from the 1 GB skipped files.
            var maxSpeed = recorded.Max(p => p.BytesPerSecond);
            Assert.InRange(maxSpeed, 100_000, 20_000_000);
        }
        finally
        {
            dispatcher!.InvokeShutdown();
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void ResetWindowAfterPauseResumeHoldsSpeedSteadyWithoutSpikingAndGuardsNegativeElapsed()
    {
        var estimate = new TransferEstimate(Seconds(5));
        // Negative elapsed (e.g. pause before transfer clock starts) never produces bogus speed or corrupts the window.
        estimate.Sample(Seconds(-3), 0);
        Assert.Equal(0, estimate.BytesPerSecond);
        Assert.Null(estimate.Remaining(10_000_000));

        // Establish steady 8 MB/s over 5 s.
        for (var second = 1; second <= 5; second++)
            estimate.Sample(Seconds(second), second * 8_000_000L);
        Assert.Equal(8_000_000, estimate.BytesPerSecond, 1);
        Assert.Equal(Seconds(10), estimate.Remaining(80_000_000)!.Value);

        // Out-of-order timestamp is clamped monotonically (no negative span or spike).
        estimate.Sample(Seconds(4.5), 40_000_000L);
        Assert.Equal(8_000_000, estimate.BytesPerSecond, 1);

        // Pause -> Resume with an immediate 8 MiB RAM buffer burst in 3 ms: ResetWindow keeps smoothed speed & ETA steady.
        estimate.ResetWindow(Seconds(5.003), 40_000_000L + (8L << 20));
        Assert.Equal(8_000_000, estimate.BytesPerSecond, 1);
        Assert.Equal(Seconds(10), estimate.Remaining(80_000_000)!.Value);

        // Sub-MinimumSpan sample after reset keeps steady speed; paced post-resume samples measure true ~8 MB/s without spiking.
        estimate.Sample(Seconds(5.203), 40_000_000L + (8L << 20) + 1_600_000L);
        Assert.Equal(8_000_000, estimate.BytesPerSecond, 1);
        estimate.Sample(Seconds(6.003), 40_000_000L + (8L << 20) + 8_000_000L);
        Assert.InRange(estimate.BytesPerSecond, 7_900_000, 8_100_000);

        // TransferJob.ResumeCount increments only on genuine active resumes, never on cancel or completion.
        var job = Job();
        job.State = TransferState.Running;
        Assert.Equal(0, job.ResumeCount);
        Assert.True(job.Pause());
        Assert.True(job.Resume());
        Assert.Equal(1, job.ResumeCount);
        Assert.True(job.Pause());
        job.Cancel();
        Assert.Equal(1, job.ResumeCount);

        var completed = Job();
        completed.State = TransferState.Running;
        Assert.True(completed.Pause());
        completed.State = TransferState.Completed;
        Assert.Equal(0, completed.ResumeCount);
    }

    [Fact]
    public void OutlierSpikeDoesNotCrushGraphScaleOnceEnoughSamplesExist()
    {
        // Under 20 samples: exact 2 * max behavior is preserved, and NaN never leaks out.
        Assert.Equal(40, SpeedGraph.Top([10, 20, 5]));
        Assert.Equal(1, SpeedGraph.Top([]));
        Assert.Equal(1, SpeedGraph.Top([double.NaN]));
        Assert.Equal(1, SpeedGraph.Top([10, 20], double.NaN));

        // 1 brief 1 GB/s spike followed by 30 steady 8 MB/s samples: 95th percentile scales Y-axis to 2 * 8 MB/s = 16 MB/s.
        var samples = new List<double> { 1_000_000_000 };
        var progresses = new List<double> { 0.0 };
        for (var i = 1; i <= 30; i++)
        {
            samples.Add(8_000_000);
            progresses.Add(i / 30.0);
        }
        Assert.Equal(16_000_000, SpeedGraph.Top(samples, 8_000_000));
        // Live current speed is never clipped.
        Assert.Equal(50_000_000, SpeedGraph.Top(samples, 25_000_000));

        // 8 MB/s renders at 50% graph height instead of crushed to < 1 px, while the 1 GB/s spike clips cleanly at inner.Top.
        var inner = new System.Windows.Rect(2, 2, 300, 80);
        var points = SpeedGraph.Points(samples, progresses, inner, 1.0, 8_000_000);
        Assert.Equal(inner.Top, points[0].Y, 3);
        Assert.Equal(inner.Bottom - 0.5 * inner.Height, points[^1].Y, 3);

        // TransferSection.Refresh waits for a measured speed before sampling into History, then still records 0 on mid-transfer stalls.
        Sta(() =>
        {
            var window = new TransferStatusWindow();
            try
            {
                var job = Job();
                job.State = TransferState.Running;
                job.Progress = new TransferProgress("ep03.mp4", 1_000_000_000, 1_001_000_000, 0, null, 2, 3);
                window.Add(job, Places);
                var section = window.SectionOf(job)!;
                Assert.Empty(section.History.Values);

                job.Progress = new TransferProgress("ep03.mp4", 1_000_400_000, 1_001_000_000, 8_000_000, Seconds(1), 2, 3);
                section.Refresh(Seconds(1), detailed: true);
                Assert.Equal([8_000_000.0], section.History.Values);

                // Once history has started, a real stall (0 B/s) is still recorded.
                job.Progress = new TransferProgress("ep03.mp4", 1_000_400_000, 1_001_000_000, 0, null, 2, 3);
                section.Refresh(Seconds(2), detailed: true);
                Assert.Equal([8_000_000.0, 0.0], section.History.Values);
            }
            finally { window.Close(); }
        });
    }

    private sealed class VirtualUploadSource(string name, long length) : CryptDrive.Explorer.ITransferSource
    {
        public string Name => name;
        public bool IsDirectory => false;
        public long Length => length;
        public DateTime? ModifiedUtc => DateTime.UtcNow;
        public string? LocalPath => null;
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream(new byte[(int)Math.Min(length, 1 << 20)], writable: false));
        public Task<IReadOnlyList<CryptDrive.Explorer.ITransferSource>> ChildrenAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CryptDrive.Explorer.ITransferSource>>([]);
    }

    private sealed class PacedSkipUploadFs(IReadOnlyList<CryptDrive.Explorer.VaultFsItem> existing) : CryptDrive.Explorer.IVaultFileSystem
    {
        private readonly List<CryptDrive.Explorer.VaultFsItem> _items = [.. existing];
        public List<string> Uploaded { get; } = [];
        public string FsId => "skip-speed-test";
        public string DisplayName => "SkipSpeedTest";
        public event Action<string>? Changed { add { } remove { } }
        public Task<IReadOnlyList<CryptDrive.Explorer.VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CryptDrive.Explorer.VaultFsItem>>(folder.Length == 0 ? [.. _items] : []);
        public Task<CryptDrive.Explorer.VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.FirstOrDefault(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)));
        public Task CreateFolderAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task WriteAsync(string path, CryptDrive.Explorer.ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null)
        {
            Uploaded.Add(path);
            await using var stream = await source.OpenReadAsync(cancellationToken);
            var buffer = new byte[200_000];
            long totalRead = 0;
            while (totalRead < source.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, source.Length - totalRead)), cancellationToken);
                if (read == 0) break;
                await Task.Delay(220, cancellationToken);
                totalRead += read;
                progress?.Invoke(totalRead);
            }
            _items.Add(new CryptDrive.Explorer.VaultFsItem(path, Path.GetFileName(path), false, source.Length, DateTime.UtcNow));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

// ---------------------------------------------------------------- TrayClickTests.cs
/// <summary>
/// The notification-area icon's clicks (<see cref="TrayClickGate"/>): a left click acts at once when the double-click
/// does nothing; with a double-click action, a double-click never shows the single click's action, and a single click
/// acts only once Windows' double-click time is over.
/// </summary>
public sealed class TrayClickTests
{
    private static TrayClickGate Gate(TrayClickAction left, TrayClickAction right, TrayClickAction @double) =>
        new(() => new TrayClickSettings(left, right, @double));

    [Fact]
    public void A_new_installation_opens_the_progress_on_a_click_and_the_explorer_on_a_double_click()
    {
        Assert.Equal(new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer), TrayClickSettings.From(new AppSettings()));
        Assert.Equal(TrayClickSettings.Default, TrayClickSettings.From(new AppSettings()));
    }

    [Fact]
    public void Unknown_or_unsuitable_values_fall_back_to_the_defaults()
    {
        var read = TrayClickSettings.From(new AppSettings { TrayLeftClick = "Menu", TrayRightClick = "explorer", TrayDoubleClick = "nonsense" });
        Assert.Equal(TrayClickSettings.Default, read);
        var chosen = TrayClickSettings.From(new AppSettings { TrayLeftClick = "Flyout", TrayRightClick = "Menu", TrayDoubleClick = "Settings" });
        Assert.Equal(new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Menu, TrayClickAction.Settings), chosen);
    }

    [Fact]
    public void Without_a_double_click_action_a_left_click_acts_at_once()
    {
        var gate = Gate(TrayClickAction.Explorer, TrayClickAction.Flyout, TrayClickAction.None);
        var click = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Explorer, click.Run);
        Assert.False(click.StartWait);
        Assert.False(gate.Waiting);
        // The second click of a quick double-click does nothing (it does not undo the first).
        Assert.Equal(TrayClickAction.None, gate.LeftDoubleClick(flyoutOpen: false).Run);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void With_a_double_click_action_the_first_click_waits_and_a_double_click_shows_nothing_else()
    {
        var gate = Gate(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer);
        var first = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.None, first.Run);
        Assert.True(first.StartWait);
        Assert.True(gate.Waiting);

        var second = gate.LeftDoubleClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Explorer, second.Run);
        Assert.True(second.StopWait);
        Assert.False(gate.Waiting);
        // The wait was stopped: even if its tick came late, the single click's flyout never shows.
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void With_a_double_click_action_a_single_click_acts_once_the_wait_is_over()
    {
        var gate = Gate(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Settings);
        Assert.True(gate.LeftClick(flyoutOpen: false).StartWait);
        var over = gate.WaitOver();
        Assert.Equal(TrayClickAction.Flyout, over.Run);
        Assert.True(over.StopWait);
        Assert.False(gate.Waiting);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void A_click_on_the_open_flyout_closes_it_at_once()
    {
        var gate = Gate(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer);
        var left = gate.LeftClick(flyoutOpen: true);
        Assert.True(left.CloseFlyout);
        Assert.Equal(TrayClickAction.None, left.Run);
        Assert.False(left.StartWait);
        var right = gate.RightClick(flyoutOpen: true);
        Assert.True(right.CloseFlyout);
        Assert.Equal(TrayClickAction.None, right.Run);
    }

    [Fact]
    public void A_right_click_acts_at_once_and_drops_a_waiting_left_click()
    {
        var gate = Gate(TrayClickAction.Flyout, TrayClickAction.Menu, TrayClickAction.Explorer);
        Assert.True(gate.LeftClick(flyoutOpen: false).StartWait);
        var right = gate.RightClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Menu, right.Run);
        Assert.True(right.StopWait);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void A_changed_setting_applies_to_the_next_click()
    {
        var settings = new TrayClickSettings(TrayClickAction.Explorer, TrayClickAction.Flyout, TrayClickAction.None);
        var gate = new TrayClickGate(() => settings);
        Assert.Equal(TrayClickAction.Explorer, gate.LeftClick(false).Run);
        settings = settings with { Left = TrayClickAction.Settings, Double = TrayClickAction.Explorer };
        Assert.True(gate.LeftClick(false).StartWait);
        Assert.Equal(TrayClickAction.Settings, gate.WaitOver().Run);
    }

    [Fact]
    public void Two_left_clicks_within_double_click_wait_run_the_double_click_action_only()
    {
        var now = 1000L;
        var gate = new TrayClickGate(() => new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer), () => now, () => 500);
        var first = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.None, first.Run);
        Assert.True(first.StartWait);
        Assert.True(gate.Waiting);

        now += 120;
        var second = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Explorer, second.Run);
        Assert.True(second.StopWait);
        Assert.False(second.StartWait);
        Assert.False(gate.Waiting);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void Trailing_left_click_right_after_double_click_is_ignored()
    {
        var now = 2000L;
        var gate = new TrayClickGate(() => new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer), () => now, () => 500);
        Assert.True(gate.LeftClick(flyoutOpen: false).StartWait);

        now += 100;
        var dbl = gate.LeftDoubleClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Explorer, dbl.Run);
        Assert.True(dbl.StopWait);
        Assert.False(gate.Waiting);

        now += 20;
        var trailing = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickDecision.Nothing, trailing);
        Assert.False(gate.Waiting);
        Assert.Equal(TrayClickDecision.Nothing, gate.WaitOver());
    }

    [Fact]
    public void Duplicate_double_click_after_two_left_clicks_runs_once_and_recovers_after_window()
    {
        var now = 3000L;
        var gate = new TrayClickGate(() => new TrayClickSettings(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Settings), () => now, () => 500);
        Assert.True(gate.LeftClick(flyoutOpen: false).StartWait);

        now += 100;
        var second = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.Settings, second.Run);
        Assert.True(second.StopWait);

        now += 10;
        var duplicate = gate.LeftDoubleClick(flyoutOpen: false);
        Assert.Equal(TrayClickDecision.Nothing, duplicate);
        Assert.False(gate.Waiting);

        // Once the double-click window passes, a normal single click waits and runs Left as usual.
        now += 600;
        var nextSingle = gate.LeftClick(flyoutOpen: false);
        Assert.Equal(TrayClickAction.None, nextSingle.Run);
        Assert.True(nextSingle.StartWait);
        Assert.True(gate.Waiting);
        Assert.Equal(TrayClickAction.Flyout, gate.WaitOver().Run);
    }
}

// ---------------------------------------------------------------- UiInteractionTests.cs
/// <summary>
/// The window's controls as a user drives them, on a WPF (STA) thread of their own: the password box with its eye
/// button, the on/off switch that waits for its change to be saved, the drop-down list that the mouse wheel does not
/// switch, and the progress ring. Nothing is shown on screen and no setting is read or written.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class UiInteractionTests
{
    /// <summary>Runs <paramref name="test"/> on a new STA thread (WPF's controls need one), rethrowing what it threw.</summary>
    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "the STA test did not finish");
        failure?.Throw();
    }

    private static PasswordBox HiddenBox(SecretBox box) => box.Children.OfType<PasswordBox>().Single();
    private static TextBox ShownBox(SecretBox box) => box.Children.OfType<TextBox>().Single();
    private static Button Eye(SecretBox box) => box.Children.OfType<Button>().Single();
    private static void Click(ButtonBase button) => typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(button, null);

    // ---------------------------------------------------------------- the password box

    [Fact]
    public void ThePasswordTypedHiddenIsShownExactlyByTheEyeAndHiddenAgain()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            var changes = 0;
            box.PasswordChanged += () => changes++;
            HiddenBox(box).Password = "pa ss 日本語!";
            Assert.Equal("pa ss 日本語!", box.Password);
            Assert.False(box.IsRevealed);
            Assert.Equal(1, changes);

            // The eye: the same text in plain sight, and the hidden box emptied (never kept in both).
            Click(Eye(box));
            Assert.True(box.IsRevealed);
            Assert.Equal(Visibility.Visible, ShownBox(box).Visibility);
            // (hidden, not taken away: the input keeps its height)
            Assert.Equal(Visibility.Hidden, HiddenBox(box).Visibility);
            Assert.Equal("pa ss 日本語!", ShownBox(box).Text);
            Assert.Equal("", HiddenBox(box).Password);
            // Moving between the boxes is not a change.
            Assert.Equal(1, changes);

            // Typed while shown: the password follows, and says so (the hint under it follows the same event).
            ShownBox(box).Text = "longer password";
            Assert.Equal("longer password", box.Password);
            Assert.Equal(2, changes);

            // Hidden again: in the password box only.
            Click(Eye(box));
            Assert.False(box.IsRevealed);
            Assert.Equal("longer password", HiddenBox(box).Password);
            Assert.Equal("", ShownBox(box).Text);
            Assert.Equal("longer password", box.Password);
            Assert.Equal(2, changes);
        });
    }

    [Fact]
    public void ClearingThePasswordEmptiesBothBoxes()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            var changes = 0;
            box.PasswordChanged += () => changes++;
            box.Password = "secret";
            box.Reveal(true);
            Assert.Equal("secret", ShownBox(box).Text);
            box.Clear();
            Assert.Equal("", box.Password);
            Assert.Equal("", ShownBox(box).Text);
            Assert.Equal("", HiddenBox(box).Password);
            Assert.Equal(2, changes);
            // Shown or hidden, nothing comes back.
            box.Reveal(false);
            Assert.Equal("", box.Password);
        });
    }

    [Fact]
    public void TheEyeSitsInsideTheBoxAtItsRightEnd()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            // One cell: the eye over the input, at its right end, the text kept clear of it by the input's padding.
            Assert.Empty(box.ColumnDefinitions);
            var eye = Eye(box);
            Assert.Equal(HorizontalAlignment.Right, eye.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Center, eye.VerticalAlignment);
            Assert.True(eye.Width + eye.Margin.Right <= SecretBox.InputPadding.Right);
            Assert.Equal(SecretBox.InputPadding, HiddenBox(box).Padding);
            Assert.Equal(SecretBox.InputPadding, ShownBox(box).Padding);
            box.Measure(new Size(300, 100));
            box.Arrange(new Rect(0, 0, 300, 40));
            Assert.Equal(300, HiddenBox(box).ActualWidth);
        });
    }

    [Fact]
    public void ThePasswordSetWhileShownGoesToTheShownBox()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            box.Reveal(true);
            box.Password = "abc";
            Assert.Equal("abc", ShownBox(box).Text);
            Assert.Equal("", HiddenBox(box).Password);
        });
    }

    // ---------------------------------------------------------------- the on/off switch

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSwitchDoesNotTurnOverBeforeItsChangeIsSaved(bool on)
    {
        OnSta(() =>
        {
            var asked = new List<bool>();
            var toggle = CryptDriveWindow.ToggleSwitch(on, asked.Add);
            Assert.Equal(on, toggle.IsChecked);
            // A click (the mouse, or Space): the change asked for is the other state, but the switch still shows the
            // state in effect (the page is built again with the new one once it is saved).
            Click(toggle);
            Assert.Equal(new[] { !on }, asked);
            Assert.Equal(on, toggle.IsChecked);
            Click(toggle);
            Assert.Equal(new[] { !on, !on }, asked);
            Assert.Equal(on, toggle.IsChecked);
        });
    }

    // ---------------------------------------------------------------- the drop-down list

    private static bool Wheel(UIElement target, int delta)
    {
        var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
        target.RaiseEvent(preview);
        if (preview.Handled) return true;
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent };
        target.RaiseEvent(wheel);
        return wheel.Handled;
    }

    private static ComboBox Languages()
    {
        var box = new ComboBox();
        foreach (var name in new[] { "自動", "日本語", "English", "Deutsch", "한국어" }) box.Items.Add(new ComboBoxItem { Content = name });
        box.SelectedIndex = 1;
        return box;
    }

    [Fact]
    public void TheWheelOverAClosedListDoesNotChangeWhatIsChosen()
    {
        OnSta(() =>
        {
            var box = CryptDriveWindow.GuardDropDown(Languages());
            var changed = 0;
            box.SelectionChanged += (_, _) => changed++;
            box.Focus();
            for (var turn = 0; turn < 3; turn++)
            {
                Assert.True(Wheel(box, -120));
                Assert.True(Wheel(box, 120));
            }
            Assert.Equal(1, box.SelectedIndex);
            Assert.Equal(0, changed);
        });
    }

    [Fact]
    public void AClosedListIsNotTakenForAnOpenOne()
    {
        OnSta(() =>
        {
            var box = CryptDriveWindow.GuardDropDown(Languages());
            var item = (ComboBoxItem)box.Items[2];
            Assert.Equal(360, box.MaxDropDownHeight);
            // Neither the box nor what is in it says a list is open (so the page scrolls as usual).
            Assert.Null(CryptDriveWindow.OpenDropDown(box));
            Assert.Null(CryptDriveWindow.OpenDropDown(item));
            Assert.Null(CryptDriveWindow.OpenDropDown(null));
        });
    }

    [Fact]
    public void GuardDropDownAlignsSelectedItemCenterOverComboBoxCenter()
    {
        OnSta(() =>
        {
            var box = CryptDriveWindow.GuardDropDown(Languages());
            var window = new Window
            {
                Width = 420,
                Height = 300,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = new StackPanel
                {
                    Margin = new Thickness(40, 80, 40, 40),
                    Children = { box }
                }
            };
            window.Show();
            try
            {
                window.UpdateLayout();
                foreach (var index in new[] { 0, 2, 4 })
                {
                    box.SelectedIndex = index;
                    box.IsDropDownOpen = true;
                    window.UpdateLayout();
                    // Pump DispatcherPriority.Loaded so DropDownOpened reposition completes.
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    box.Dispatcher.BeginInvoke(() => frame.Continue = false, System.Windows.Threading.DispatcherPriority.Background);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);

                    var popup = Assert.IsType<System.Windows.Controls.Primitives.Popup>(box.Template.FindName("PART_Popup", box));
                    Assert.Equal(System.Windows.Controls.Primitives.PlacementMode.Custom, popup.Placement);
                    Assert.NotNull(popup.CustomPopupPlacementCallback);

                    var popupRoot = Assert.IsAssignableFrom<FrameworkElement>(popup.Child);
                    popupRoot.UpdateLayout();
                    var item = Assert.IsType<ComboBoxItem>(box.ItemContainerGenerator.ContainerFromIndex(index));
                    Assert.True(item.ActualHeight > 0, $"Expected ComboBoxItem {index} to have positive height.");

                    var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(box);
                    var targetSize = new Size(box.ActualWidth * dpi.DpiScaleX, box.ActualHeight * dpi.DpiScaleY);
                    var popupSize = new Size(popupRoot.ActualWidth * dpi.DpiScaleX, popupRoot.ActualHeight * dpi.DpiScaleY);
                    var placements = CryptDriveWindow.ComputeComboBoxPlacements(box, popup, popupSize, targetSize);

                    var itemCenterInPopupDip = item.TranslatePoint(new Point(0, item.ActualHeight / 2.0), popupRoot);
                    var placedItemCenterYPx = placements[0].Point.Y + itemCenterInPopupDip.Y * dpi.DpiScaleY;
                    var targetCenterYPx = targetSize.Height / 2.0;
                    Assert.True(Math.Abs(placedItemCenterYPx - targetCenterYPx) <= 1.0,
                        $"Index {index}: expected placed item center {placedItemCenterYPx:F2}px to align with target center {targetCenterYPx:F2}px");

                    if ((box.Template.FindName("DropDownBorder", box) ?? box.Template.FindName("dropDownBorder", box)) is FrameworkElement dropBorder)
                    {
                        if (SystemParameters.ClientAreaAnimation)
                            Assert.IsType<System.Windows.Media.ScaleTransform>(dropBorder.RenderTransform);
                        else
                            Assert.Same(System.Windows.Media.Transform.Identity, dropBorder.RenderTransform);
                    }

                    box.IsDropDownOpen = false;
                    var closeFrame = new System.Windows.Threading.DispatcherFrame();
                    box.Dispatcher.BeginInvoke(() => closeFrame.Continue = false, System.Windows.Threading.DispatcherPriority.Background);
                    System.Windows.Threading.Dispatcher.PushFrame(closeFrame);
                    if ((box.Template.FindName("DropDownBorder", box) ?? box.Template.FindName("dropDownBorder", box)) is FrameworkElement closedBorder)
                    {
                        Assert.Same(System.Windows.Media.Transform.Identity, closedBorder.RenderTransform);
                        Assert.Equal(1.0, closedBorder.Opacity);
                    }
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DialogsCreateRecentersOnHeightChangeUnlessMovedByUser()
    {
        OnSta(() =>
        {
            static void Pump()
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.Background);
                Dispatcher.PushFrame(frame);
            }
            var area = SystemParameters.WorkArea;
            var owner = new Window
            {
                Width = 520,
                Height = 420,
                Left = area.Left + 80,
                Top = area.Top + 60,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = new Grid()
            };
            Window? dialog = null;
            owner.Show();
            try
            {
                dialog = Dialogs.Create(owner, "テスト", 360);
                dialog.ShowActivated = false;
                var spacer = new Border { Height = 120 };
                var body = Dialogs.Content(dialog, Dialogs.Footer(Dialogs.Action("閉じる", resourceHost: dialog)));
                body.Children.Add(spacer);
                dialog.Show();
                Pump();

                var initialTop = dialog.Top;
                var initialHeight = dialog.ActualHeight;
                var ownerCenterY = owner.Top + owner.ActualHeight / 2.0;
                Assert.True(Math.Abs((initialTop + initialHeight / 2.0) - ownerCenterY) <= 2.0);

                // Growing dialog height re-centers vertically on owner automatically.
                spacer.Height = 240;
                Pump();
                Assert.True(dialog.ActualHeight > initialHeight + 80);
                Assert.True(Math.Abs((dialog.Top + dialog.ActualHeight / 2.0) - ownerCenterY) <= 2.0,
                    $"Expected dialog center {dialog.Top + dialog.ActualHeight / 2.0:F1} to stay aligned with owner center {ownerCenterY:F1}");

                // Once moved by the user, subsequent height changes preserve the user's Top position.
                var manualTop = area.Top + 20;
                dialog.Top = manualTop;
                Pump();
                spacer.Height = 140;
                Pump();
                Assert.True(Math.Abs(dialog.Top - manualTop) <= 2.0,
                    $"Expected user-moved dialog to stay at Top={manualTop:F1}, got {dialog.Top:F1}");
            }
            finally
            {
                dialog?.Close();
                owner.Close();
            }
        });
    }

    // ---------------------------------------------------------------- the progress ring

    [Fact]
    public void TheProgressRingTurnsFromTheStartAndStopsWhenItLeavesTheWindow()
    {
        OnSta(() =>
        {
            foreach (var size in new[] { 10.0, 12, 14, 24 })
            {
                var ring = CryptDriveWindow.Spinner(size);
                Assert.Equal(size, ring.Width);
                Assert.Equal(size, ring.Height);
                Assert.False(ring.IsHitTestVisible);
                var rotation = Assert.IsType<RotateTransform>(ring.RenderTransform);
                Assert.Equal(new Point(0.5, 0.5), ring.RenderTransformOrigin);
                // Turning from the moment it is made (put in a button, a dialog, anywhere), with Windows' animations off
                // too: it never looks stuck.
                Assert.True(rotation.HasAnimatedProperties);
                ring.Measure(new Size(100, 100));
                ring.Arrange(new Rect(0, 0, size, size));
                // Gone from the page (built again): the turning stops, so no clock is left running behind it.
                ring.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                Assert.False(rotation.HasAnimatedProperties);
                // Back in a window: it turns again.
                ring.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.True(rotation.HasAnimatedProperties);
                ring.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            }
        });
    }

    [Fact]
    public void ABusyAccentButtonShowsTheRingInItsTextColourAndAShortWord()
    {
        OnSta(() =>
        {
            var busy = Dialogs.BusyContent("解錠中…");
            var ring = Assert.IsAssignableFrom<FrameworkElement>(busy.Children[0]);
            Assert.True(((RotateTransform)ring.RenderTransform).HasAnimatedProperties);
            Assert.Equal("解錠中…", Assert.IsType<TextBlock>(busy.Children[1]).Text);
            ring.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        });
    }

    // ---------------------------------------------------------------- standard ToolTipService placement

    [Fact]
    public void DisabledControlsUseStandardToolTipPlacementAbove()
    {
        OnSta(() =>
        {
            var greyed = CryptDriveWindow.ConfigureEnabled(new Button { Content = "解錠する" }, false, "先にログインしてください");
            Assert.Equal(PlacementMode.Top, ToolTipService.GetPlacement(greyed));
            Assert.True(ToolTipService.GetShowOnDisabled(greyed));
            Assert.Equal("先にログインしてください", greyed.ToolTip);

            var menuItem = CryptDriveWindow.ConfigureEnabled(new MenuItem(), false, "理由");
            Assert.NotEqual(PlacementMode.Top, ToolTipService.GetPlacement(menuItem));
        });
    }

    [Fact]
    public void TheSettingsAndTheExplorerHaveTaskbarButtonsOfTheirOwn()
    {
        Assert.NotEqual(WindowIdentity.Settings, WindowIdentity.Explorer);
        Assert.StartsWith(AppBrand.IdentityName + ".", WindowIdentity.Settings);
        Assert.StartsWith(AppBrand.IdentityName + ".", WindowIdentity.Explorer);
        // (no window yet: nothing is set, and nothing fails)
        Assert.False(WindowIdentity.Set(IntPtr.Zero, WindowIdentity.Explorer));
        // The explorer's own icon (a folder with PlainDrive's badge) is in the app, every size up to 256.
        Assert.NotNull(CryptDriveWindow.ExplorerIconImage);
        Assert.Equal(256, ((System.Windows.Media.Imaging.BitmapSource)CryptDriveWindow.ExplorerIconImage!).PixelWidth);
        using var stream = typeof(CryptDriveWindow).Assembly.GetManifestResourceStream("CryptDrive.Assets.PlainDrive-explorer.ico");
        Assert.NotNull(stream);
        var sizes = new System.Windows.Media.Imaging.IconBitmapDecoder(stream!, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames.Select(frame => frame.PixelWidth).ToHashSet();
        Assert.Superset(new HashSet<int> { 16, 24, 32, 48, 64, 128, 256 }, sizes);
    }

    [Fact]
    public void AWorkingLineHasTheRingAndTheWords()
    {
        OnSta(() =>
        {
            var line = CryptDriveWindow.Working("確認しています…", 12);
            Assert.Equal(2, line.Children.Count);
            Assert.IsType<Grid>(line.Children[0]);
            var words = Assert.IsType<TextBlock>(line.Children[1]);
            Assert.Equal("確認しています…", words.Text);
            Assert.Equal(TextWrapping.Wrap, words.TextWrapping);
            line.Measure(new Size(300, 200));
            Assert.True(line.DesiredSize.Height > 0);
        });
    }

    // ---------------------------------------------------------------- the password hint

    [Fact]
    public void AShortPasswordGetsAHintThatDoesNotStopIt()
    {
        Assert.Null(CryptDriveWindow.PasswordAdvice(""));
        Assert.NotNull(CryptDriveWindow.PasswordAdvice("a"));
        Assert.NotNull(CryptDriveWindow.PasswordAdvice(new string('x', 7)));
        Assert.Null(CryptDriveWindow.PasswordAdvice(new string('x', 8)));
    }

    // ---------------------------------------------------------------- the dialogs that wait for typing

    /// <summary>
    /// A dialog's main button ("表示する", "解錠する", "次へ") is not there until something is typed: a blue button that
    /// cannot be pressed reads as one to press. It comes, able to take Enter, with the first character (asked twice:
    /// once both inputs have one), and goes again when the input is emptied.
    /// </summary>
    [Fact]
    public void TheMainButtonShowsOnlyOnceSomethingIsTyped()
    {
        Assert.False(Dialogs.SecretTyped("", null, trim: false));
        Assert.True(Dialogs.SecretTyped("a", null, trim: false));
        // (a password is taken as typed, spaces too; a recovery key without the spaces around it)
        Assert.True(Dialogs.SecretTyped(" ", null, trim: false));
        Assert.False(Dialogs.SecretTyped("   ", null, trim: true));
        Assert.False(Dialogs.SecretTyped("a", "", trim: false));
        Assert.True(Dialogs.SecretTyped("a", "b", trim: false));
        OnSta(() =>
        {
            var button = new Button { IsDefault = true };
            Dialogs.ShowWhenReady(button, false);
            Assert.Equal(Visibility.Collapsed, button.Visibility);
            Assert.False(button.IsEnabled);
            Dialogs.ShowWhenReady(button, true);
            Assert.Equal(Visibility.Visible, button.Visibility);
            Assert.True(button.IsEnabled);
            Assert.True(button.IsDefault);
        });
    }

    /// <summary>
    /// The password box itself can be given the focus (by a window, by a password manager) and hands it on to its input at
    /// once; it is no stop of its own for Tab (auto-type presses Tab from input to input).
    /// </summary>
    [Fact]
    public void ThePasswordBoxHandsItsFocusToItsInput()
    {
        OnSta(() =>
        {
            var box = new SecretBox();
            var window = new Window { Content = box };
            Assert.True(box.Focusable);
            Assert.False(KeyboardNavigation.GetIsTabStop(box));
            box.RaiseEvent(new RoutedEventArgs(UIElement.GotFocusEvent, box));
            Assert.Same(HiddenBox(box), FocusManager.GetFocusedElement(window));
            // (the focus coming up from the input itself is not handed on again)
            HiddenBox(box).RaiseEvent(new RoutedEventArgs(UIElement.GotFocusEvent, HiddenBox(box)));
            Assert.Same(HiddenBox(box), FocusManager.GetFocusedElement(window));
            window.Close();
        });
    }

    /// <summary>
    /// Nothing of the app names a particular password manager or its shortcuts (1Password's Quick Access was taken out
    /// in 1.0, kept for a later update): not the password dialogs, not "新しい保管庫を作成", not the recovery key, in no
    /// language.
    /// </summary>
    [Fact]
    [LegacyArchiveVerification(TestAntiPattern.AP1_SrcTextReadOutsideZ5, "Legacy src text scan checking third-party password manager names are absent.")]
    public void NoPasswordManagerIsNamedAnywhereInTheApp()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CryptDrive.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var source = Path.Combine(folder!.FullName, "src", "CryptDrive");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(source, "Localization"), "*.json"))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.False(text.Contains("1Password", StringComparison.OrdinalIgnoreCase), $"{file} names 1Password");
            Assert.False(text.Contains("クイックアクセス", StringComparison.Ordinal), $"{file} names a password manager's Quick Access");
            Assert.False(text.Contains("Ctrl+Shift+Space", StringComparison.Ordinal), $"{file} names a password manager's keys");
        }
        Assert.Equal("パスワード管理アプリや紙に控え、他人に見られない場所に保管してください。",
            Loc.T("パスワード管理アプリや紙に控え、他人に見られない場所に保管してください。"));
    }

    /// <summary>
    /// A dialog opened from CryptDrive's explorer takes the explorer's icon (its window's and its strip's), as Windows'
    /// own dialogs take their program's; any other takes CryptDrive's. Only those two icons are ever shown.
    /// </summary>
    [Fact]
    public void ADialogOfTheExplorerHasTheExplorersIcon()
    {
        OnSta(() =>
        {
            Assert.False(Dialogs.IsExplorerWindow(null));
            var settings = new Window { Icon = CryptDriveWindow.AppIconImage };
            Assert.False(Dialogs.IsExplorerWindow(settings));
            Assert.Same(CryptDriveWindow.AppIconImage, Dialogs.StripIcon(settings));
            if (CryptDriveWindow.ExplorerIconImage is { } explorerIcon)
            {
                var explorer = new Window { Icon = explorerIcon };
                Assert.True(Dialogs.IsExplorerWindow(explorer));
                // (a dialog of the explorer's has its icon: its strip shows it too)
                Assert.Same(explorerIcon, Dialogs.StripIcon(explorer));
                explorer.Close();
            }
            settings.Close();
        });
    }
}

// ---------------------------------------------------------------- Win11ComboBoxTests.cs
/// <summary>
/// Real-HWND tests for CryptDrive's standard WPF Fluent <see cref="FittedComboBox"/> +
/// <see cref="CryptDriveWindow.GuardDropDown"/> (replacing the deleted 901-line Win11ComboBox).
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class Win11ComboBoxTests
{
    [Fact]
    public void Standard_fitted_combobox_opens_selects_blocks_closed_wheel_and_closes_on_host_move()
    {
        WindowPagesTests.OnSta(() =>
        {
            var box = new FittedComboBox();
            box.Items.Add(new ComboBoxItem { Content = "短" });
            box.Items.Add(new ComboBoxItem { Content = "とても長い選択肢の名前 (Deutsch / 日本語)" });
            box.Items.Add(new ComboBoxItem { Content = "English" });
            box.SelectedIndex = 0;
            CryptDriveWindow.GuardDropDown(box);

            var window = new Window
            {
                Width = 420,
                Height = 260,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = new StackPanel { Children = { box } }
            };
            window.Show();
            try
            {
                // Real HWND exists and FittedComboBox sizes to widest item even when shortest is selected.
                Assert.NotEqual(IntPtr.Zero, new WindowInteropHelper(window).Handle);
                window.UpdateLayout();
                Assert.Equal(360, box.MaxDropDownHeight);
                var shortWidth = box.ActualWidth;
                box.SelectedIndex = 1;
                window.UpdateLayout();
                Assert.True(Math.Abs(box.ActualWidth - shortWidth) < 2, $"Width shifted from {shortWidth} to {box.ActualWidth}");

                // Closed wheel must be swallowed so scrolling a settings page never silently flips a dropdown.
                box.SelectedIndex = 0;
                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = box
                };
                box.RaiseEvent(wheel);
                Assert.True(wheel.Handled);
                Assert.Equal(0, box.SelectedIndex);

                // Opening with real HWND works cleanly, changing selection works, and moving host window closes it.
                box.IsDropDownOpen = true;
                window.UpdateLayout();
                Assert.True(box.IsDropDownOpen);

                box.SelectedIndex = 2;
                Assert.Equal(2, box.SelectedIndex);

                box.IsDropDownOpen = true;
                window.Left += 10;
                Assert.False(box.IsDropDownOpen);
            }
            finally
            {
                window.Close();
            }
        });
    }
}

// ---------------------------------------------------------------- WindowSizingTests.cs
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

    [Fact]
    public void ShellIcons_returns_non_empty_type_name_and_frozen_icon()
    {
        WindowPagesTests.OnSta(() =>
        {
            var prev = ShellIcons.TypeNameForTesting;
            ShellIcons.TypeNameForTesting = null;
            try
            {
                var fileType = ShellIcons.TypeName("report.txt", isDirectory: false);
                var folderType = ShellIcons.TypeName("Docs", isDirectory: true);
                Assert.False(string.IsNullOrWhiteSpace(fileType));
                Assert.False(string.IsNullOrWhiteSpace(folderType));
                var folderIcon = ShellIcons.Icon("Docs", isDirectory: true);
                Assert.NotNull(folderIcon);
                Assert.True(folderIcon!.IsFrozen);
            }
            finally { ShellIcons.TypeNameForTesting = prev; }
        });
    }

    private sealed class LateArrivalMergeFs(IVaultFileSystem inner, Func<Task> onBeforeEmptyDelete) : IVaultFileSystem
    {
        public string FsId => inner.FsId;
        public string DisplayName => inner.DisplayName;
        public event Action<string>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken ct = default) => inner.ListAsync(folder, ct);
        public Task<(IReadOnlyList<VaultFsItem>? Items, DirectoryKey? Key)> ListVerifiedAsync(string folder, DirectoryKey? expected, CancellationToken ct = default) => inner.ListVerifiedAsync(folder, expected, ct);
        public Task<VaultFsItem?> FindAsync(string path, CancellationToken ct = default) => inner.FindAsync(path, ct);
        public Task CreateFolderAsync(string path, CancellationToken ct = default) => inner.CreateFolderAsync(path, ct);
        public Task DeleteAsync(string path, CancellationToken ct = default) => inner.DeleteAsync(path, ct);
        public Task MoveAsync(string from, string to, CancellationToken ct = default) => inner.MoveAsync(from, to, ct);
        public Task MoveAsync(string from, string to, DirectoryKey? into, CancellationToken ct) => inner.MoveAsync(from, to, into, ct);
        public Task CopyAsync(string from, string to, CancellationToken ct = default) => inner.CopyAsync(from, to, ct);
        public Task CopyAsync(string from, string to, DirectoryKey? into, CancellationToken ct) => inner.CopyAsync(from, to, into, ct);
        public Task<Stream> OpenReadAsync(string path, CancellationToken ct = default) => inner.OpenReadAsync(path, ct);
        public Task WriteAsync(string path, ITransferSource source, CancellationToken ct = default, Action<long>? progress = null) => inner.WriteAsync(path, source, ct, progress);
        public Task<DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken ct = default) => inner.DirectoryKeyAsync(folder, ct);
        public async Task<bool> DeleteEmptyDirectoryAsync(string path, DirectoryKey? expectedKey, CancellationToken ct = default)
        {
            await onBeforeEmptyDelete();
            return await inner.DeleteEmptyDirectoryAsync(path, expectedKey, ct);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Ported from CryptDrive: verifies <see cref="VaultExplorerWindow.MergeVaultFolderAsync"/> protects numbered
    /// sibling folders when a file occupies the base name and retains the source folder if a late child arrives
    /// right before <c>DeleteEmptyDirectoryAsync</c>.
    /// </summary>
    [Fact]
    public async Task VaultExplorerWindow_MergeVaultFolderAsync_protects_siblings_and_retains_late_arrival()
    {
        var root = Directory.CreateDirectory(Path.Combine(TestIsolation.Root, "merge-folder-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            await using var backend = new CryptDrive.Vault.LocalFolderPassthroughBackend(root);
            await using var fs = new CryptDrive.Vault.BackendVaultFileSystem("merge-fs", "MergeDrive", backend, ownsBackend: false);

            static async Task<string> ReadTextAsync(CryptDrive.Vault.IVaultBackend b, string p)
            {
                using var ms = new MemoryStream();
                await b.ReadFileAsync(p, ms);
                return System.Text.Encoding.UTF8.GetString(ms.ToArray());
            }

            // 1) Dest/Docs/backup is a FILE; Src/Docs has DIR backup/a.txt ("v1") and DIR backup (2)/a.txt ("v2").
            await backend.AddDirectoryAsync("Dest");
            await backend.AddDirectoryAsync("Dest/Docs");
            await backend.PutFileAsync("Dest/Docs/backup", new MemoryStream("existing-file"u8.ToArray()));
            await backend.AddDirectoryAsync("Src");
            await backend.AddDirectoryAsync("Src/Docs");
            await backend.AddDirectoryAsync("Src/Docs/backup");
            await backend.PutFileAsync("Src/Docs/backup/a.txt", new MemoryStream("v1"u8.ToArray()));
            await backend.AddDirectoryAsync("Src/Docs/backup (2)");
            await backend.PutFileAsync("Src/Docs/backup (2)/a.txt", new MemoryStream("v2"u8.ToArray()));

            var destDocsKey = await fs.DirectoryKeyAsync("Dest/Docs");
            var movedAll = await VaultExplorerWindow.MergeVaultFolderAsync(
                fs, fs.FsId, "Src/Docs", "Dest/Docs", destDocsKey, move: true, ExistingFilePolicy.Overwrite, null, CancellationToken.None);

            Assert.True(movedAll);
            Assert.Equal("existing-file", await ReadTextAsync(backend, "Dest/Docs/backup"));
            var mergedDirs = (await backend.ListChildrenAsync("Dest/Docs")).Where(e => e.IsDirectory).ToList();
            var values = new List<string>();
            foreach (var d in mergedDirs) values.Add(await ReadTextAsync(backend, d.Path + "/a.txt"));
            values.Sort(StringComparer.Ordinal);
            Assert.Equal(["v1", "v2"], values);

            // 2) Late child arriving before DeleteEmptyDirectoryAsync must NOT be recursively deleted with Source/Pack!
            await backend.AddDirectoryAsync("Source");
            await backend.AddDirectoryAsync("Source/Pack");
            await backend.PutFileAsync("Source/Pack/first.txt", new MemoryStream("first"u8.ToArray()));
            await backend.AddDirectoryAsync("Dest2");
            await backend.AddDirectoryAsync("Dest2/Pack");

            var injected = false;
            var wrapped = new LateArrivalMergeFs(fs, async () =>
            {
                if (!injected)
                {
                    injected = true;
                    await backend.PutFileAsync("Source/Pack/late.txt", new MemoryStream("late-data"u8.ToArray()));
                }
            });
            var destPackKey = await fs.DirectoryKeyAsync("Dest2/Pack");
            var movedAll2 = await VaultExplorerWindow.MergeVaultFolderAsync(
                wrapped, fs.FsId, "Source/Pack", "Dest2/Pack", destPackKey, move: true, ExistingFilePolicy.Overwrite, null, CancellationToken.None);

            Assert.False(movedAll2);
            Assert.Equal("first", await ReadTextAsync(backend, "Dest2/Pack/first.txt"));
            Assert.Equal("late-data", await ReadTextAsync(backend, "Source/Pack/late.txt"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Real Win32 HWND message dispatch (<c>WM_QUERYENDSESSION = 0x0011</c>, <c>WM_ENDSESSION = 0x0016</c>) through the
    /// exact <see cref="HwndSource"/> hook wired by <see cref="TrayApplication"/> (<see cref="TransferShutdownGuard.HandleWindowMessage"/>).
    /// </summary>
    [Fact]
    public void TrayApplication_WmQueryEndSession_And_WmEndSession_Invoke_Actual_Message_Handler_And_Shutdown_Sequence()
    {
        WindowPagesTests.OnSta(() =>
        {
            var hasTransfers = true;
            var isExiting = false;
            var endSessionCalls = 0;
            var restartCalls = 0;
            var parameters = new HwndSourceParameters("PlainDriveWmEndSessionTest") { Width = 0, Height = 0, WindowStyle = 0 };
            using var source = new HwndSource(parameters);
            var hwnd = source.Handle;
            Assert.NotEqual(IntPtr.Zero, hwnd);

            using var guard = new TransferShutdownGuard(
                () => hasTransfers,
                () => isExiting,
                () => [hwnd],
                () => { isExiting = true; endSessionCalls++; },
                isApplyingUpdate: () => false,
                onCloseAppRestart: () => restartCalls++);
            source.AddHook(guard.HandleWindowMessage);
            try
            {
                // 1) Active transfer -> WM_QUERYENDSESSION (0x0011) returns FALSE (0) to block OS shutdown.
                var blocked = SendMessage(hwnd, 0x0011, IntPtr.Zero, IntPtr.Zero);
                Assert.Equal(IntPtr.Zero, blocked);
                Assert.Equal(0, endSessionCalls);

                // 2) User cancels OS shutdown -> WM_ENDSESSION (0x0016) with wParam == 0 does NOT end session!
                _ = SendMessage(hwnd, 0x0016, IntPtr.Zero, IntPtr.Zero);
                Assert.Equal(0, endSessionCalls);
                Assert.False(isExiting);

                // 3) Transfers complete -> WM_QUERYENDSESSION returns TRUE (1).
                hasTransfers = false;
                var allowed = SendMessage(hwnd, 0x0011, IntPtr.Zero, IntPtr.Zero);
                Assert.Equal(new IntPtr(1), allowed);

                // 4) Confirmed OS shutdown with ENDSESSION_CLOSEAPP -> WM_ENDSESSION (wParam == 1) invokes EndSession then CloseAppRestart!
                _ = SendMessage(hwnd, 0x0016, new IntPtr(1), new IntPtr(TransferShutdownGuard.EndSessionCloseApp));
                Assert.Equal(1, endSessionCalls);
                Assert.Equal(1, restartCalls);
            }
            finally
            {
                source.RemoveHook(guard.HandleWindowMessage);
            }
        });
    }
}
