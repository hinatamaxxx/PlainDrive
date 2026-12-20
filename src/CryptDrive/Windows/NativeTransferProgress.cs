using System.Windows.Threading;
using CryptDrive.Upload;

namespace CryptDrive.Windows;

/// <summary>
/// Where a transfer goes, as Windows' copy window names it: the folder it comes from and the folder it goes to (paths;
/// a vault's folder is its folder in Windows Explorer, which need not be on this PC: its name is what shows).
/// </summary>
public sealed record TransferPlaces(string Source, string Target);

/// <summary>
/// The figures the transfer window shows for a transfer job, read from the job alone (<see cref="TransferJob.Progress"/>):
/// the progress points (the bytes, or the items while no byte count is known), the bytes, the items, whether the bytes
/// are known yet (the window counts first, as Explorer's "preflight"), the file being sent, and whether the job is over
/// or failed. Kept apart from the window, so it can be tested.
/// </summary>
public sealed record TransferProgressFigures(
    ulong PointsCurrent, ulong PointsTotal, ulong SizeCurrent, ulong SizeTotal, ulong ItemsCurrent, ulong ItemsTotal,
    bool Counting, string? CurrentFile, bool Over, bool Failed)
{
    public static TransferProgressFigures Of(TransferJob job)
    {
        var progress = job.Progress;
        var over = !job.IsActive;
        var failed = job.State == TransferState.Failed;
        if (progress is null)
            return new(over ? 100UL : (ulong)Math.Round(job.Percent), 100, 0, 0, 0, 0, Counting: !over, null, over, failed);
        var sizeTotal = (ulong)Math.Max(0, progress.BytesTotal);
        var sizeDone = Math.Min((ulong)Math.Max(0, progress.BytesDone), sizeTotal);
        var itemsTotal = (ulong)Math.Max(0, progress.ItemsTotal);
        var itemsDone = Math.Min((ulong)Math.Max(0, progress.ItemsDone), itemsTotal);
        // (points are what the bar follows: the bytes when there are any, else the items)
        var (points, pointsTotal) = sizeTotal > 0 ? (sizeDone, sizeTotal) : itemsTotal > 0 ? (itemsDone, itemsTotal) : (0UL, 1UL);
        if (over && !failed) points = pointsTotal;
        return new(points, pointsTotal, sizeDone, sizeTotal, itemsDone, itemsTotal, Counting: false, progress.CurrentFile, over, failed);
    }

    /// <summary>How far the job is, 0 to 100 (the points: bytes, else items, else the job's own percent).</summary>
    public double Percent => PointsTotal == 0 ? 0 : Math.Clamp(PointsCurrent * 100.0 / PointsTotal, 0, 100);
}

/// <summary>
/// Transfers shown in CryptDrive's transfer window (<see cref="TransferStatusWindow"/>), made as Windows 11's File
/// Explorer's own (its OperationStatusWindow): "n% 完了" in the title, one section per transfer with "「元」から「先」に
/// n 個の項目をコピー中", ⏸ / ▶ and ✕, the live speed graph, the file being sent, the time and the items left, "詳細の
/// 表示 / 非表示", and the progress on the taskbar. It is the only transfer window CryptDrive has (uploads and saves to
/// this PC started in CryptDrive's explorer); Windows Explorer's own copies of a vault's files show Windows' window by
/// themselves, fed by the provider (CfReportProviderProgress).
/// <para>
/// Windows' own CLSID_ProgressDialog is not used: made by any process but explorer.exe, Windows 11 gives it the old
/// look of Windows 7 (a white box with a blue band, no speed graph, no pause, never dark) and a taskbar button of
/// CryptDrive's settings. This window is WPF's, on the UI thread, owned by no window (closing CryptDrive's explorer
/// neither closes nor blocks it), with the explorer's icon and taskbar button (<see cref="WindowIdentity.Explorer"/>), so
/// the taskbar shows CryptDrive's two buttons only: the settings and the explorer. All the transfers shown at a time
/// share one window, as Explorer's do; it closes once they are all over. A job that fails leaves the window first, and
/// the error is said in a message on the UI thread, so a failure is never lost.
/// </para>
/// </summary>
public static class NativeTransferProgress
{
    private static readonly HashSet<TransferJob> Shown = [];

    /// <summary>The window open on this (the UI) thread, null when none is.</summary>
    [ThreadStatic] private static TransferStatusWindow? _window;

    /// <summary>For the tests: false keeps the transfer window from opening (the jobs are still followed).</summary>
    internal static bool Enabled { get; set; } = true;

    /// <summary>For the tests: false makes the window (with its handle) without putting it on the screen.</summary>
    internal static bool Visible { get; set; } = true;

    /// <summary>The transfer window open on the calling (UI) thread, if any.</summary>
    internal static TransferStatusWindow? Window => _window;

    /// <summary>Whether a job's progress is (or was) in the transfer window, which says its failure itself.</summary>
    public static bool Shows(TransferJob job)
    {
        lock (Shown) return Shown.Contains(job);
    }

    /// <summary>
    /// Shows a job in the transfer window (opened when none is, else the job gets a section of its own in it). Called
    /// on the UI thread, which raises the job's changes; <paramref name="failed"/> is called on it once the job failed
    /// (its section gone first). A job still waiting its turn in the queue shows as waiting; one that is over gets none.
    /// </summary>
    /// <param name="sharedJobs">All the transfers of CryptDrive's queue: the taskbar button's progress counts the same ones in every window of that button (<see cref="TransferStatusWindow.TaskbarJobs"/>).</param>
    public static void Show(TransferJob job, TransferPlaces places, Dispatcher ui, Action<TransferJob> failed, IReadOnlyCollection<TransferJob>? sharedJobs = null)
    {
        if (!ui.CheckAccess())
        {
            ui.Invoke(() => Show(job, places, ui, failed, sharedJobs));
            return;
        }
        lock (Shown) if (!Shown.Add(job)) return;
        _ = job.Finished.ContinueWith(_ => ui.BeginInvoke(() =>
        {
            // (the window lives on this thread: the continuation comes back to it)
            _window?.Ended(job);
            if (job.State == TransferState.Failed) failed(job);
            lock (Shown) Shown.Remove(job);
        }), TaskScheduler.Default);
        if (!Enabled || !job.IsActive) return;
        try
        {
            var window = _window ?? Open();
            if (sharedJobs is not null) window.SharedJobs = sharedJobs;
            window.Add(job, places);
            if (Visible && !window.IsVisible) window.Show();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        {
            // (the transfer goes on as it is: its progress stays in the notification area's panel)
            Console.Error.WriteLine($"The transfer window could not be shown: {error.Message}");
        }
    }

    private static TransferStatusWindow Open()
    {
        var window = new TransferStatusWindow();
        window.Closed += (_, _) => { if (ReferenceEquals(_window, window)) _window = null; };
        if (!Visible) new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
        return _window = window;
    }
}
