using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;
using CryptDrive.Upload;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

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
            finally { window.Close(); }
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
                Assert.Equal((TaskbarItemProgressState.None, 0d), explorer.TaskbarProgressForTesting);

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
