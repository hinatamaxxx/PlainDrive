using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace CryptDrive.Upload;

public enum TransferState { Waiting, Running, Completed, Failed, Canceled }

/// <summary>
/// What a transfer does: send into a vault, save/download out of one to this PC, or move, copy or delete items inside a vault
/// (on the cloud's side: nothing downloaded nor sent; CryptDrive's explorer's cut / copy and paste, drags, and delete).
/// </summary>
public enum TransferKind { Upload, Download, Move, Copy, Delete }

/// <summary>
/// One item of a move or copy inside a vault (<see cref="TransferQueue.VaultItems"/>): its name as the transfer window
/// shows it, and what moves or copies it (run on the queue's thread, one item after the other).
/// </summary>
public sealed record VaultItemStep(string Name, Func<CancellationToken, Task> Run)
{
    /// <summary>
    /// Whether the item is a folder (the activity list shows a folder's icon for it). An item not shown where the move
    /// or copy was asked for (dragged from elsewhere) is known only once its step ran: the step says so then.
    /// </summary>
    public bool IsDirectory { get; set; }

    /// <summary>
    /// Where the item went once <see cref="Run"/> is over (it may have taken another name), or null when it was skipped;
    /// left out, it went to the destination under its own name. The activity list names it.
    /// </summary>
    public Func<string?>? MadePath { get; init; }
}

/// <summary>An item a transfer makes in a vault (its path, whether it is a folder, its size): CryptDrive's explorer shows it coming.</summary>
public sealed record TransferTarget(string Path, bool IsDirectory, long Size);

/// <summary>What to do with an item whose name is already at the destination.</summary>
public enum ExistingFilePolicy { Skip, Overwrite, KeepBoth }

/// <summary>
/// What is moving right now: uploads (CryptDrive's transfers, and <paramref name="ExplorerUploads"/> of them the files
/// of the vaults' Explorer folders being sent, <paramref name="CurrentExplorerUpload"/> one of them) and downloads into
/// the Explorer folders.
/// </summary>
public sealed record TransferActivity(int Uploads, double UploadPercent, string? UploadSpeed, int Downloads, double DownloadBytesPerSecond, string? CurrentDownload,
    int ExplorerUploads = 0, string? CurrentExplorerUpload = null)
{
    public bool IsBusy => Uploads > 0 || Downloads > 0;

    /// <summary>What is moving, with the speeds ("↑ アップロード 1 件 58% 18.4 MB/秒"): the icon's tooltip.</summary>
    public string Summary => Describe(withSpeed: true);

    /// <summary>
    /// What is moving, without the speeds ("↑ アップロード 1 件 58%"): the line under "CryptDrive" in the notification
    /// area's flyout, where the room is narrow (the moving lines below show the speed).
    /// </summary>
    public string BriefSummary => Describe(withSpeed: false);

    private string Describe(bool withSpeed)
    {
        if (!IsBusy) return Loc.T("すべて最新の状態");
        var parts = new List<string>();
        if (Uploads > 0) parts.Add(Loc.F("↑ アップロード {0} 件 {1:0}%{2}", Uploads, UploadPercent, (!withSpeed || string.IsNullOrEmpty(UploadSpeed) ? "" : $" {UploadSpeed}")));
        if (Downloads > 0) parts.Add(Loc.F("↓ ダウンロード {0} 件{1}", Downloads, (withSpeed && DownloadBytesPerSecond > 0 ? $" {FormatSpeed(DownloadBytesPerSecond)}" : "")));
        return string.Join("  ", parts);
    }

    public static string FormatSpeed(double bytesPerSecond) => bytesPerSecond switch
    {
        >= 1024 * 1024 => Loc.F("{0:0.0} MB/秒", bytesPerSecond / (1024 * 1024)),
        >= 1024 => Loc.F("{0:0} KB/秒", bytesPerSecond / 1024),
        _ => Loc.F("{0:0} B/秒", bytesPerSecond)
    };
}

public sealed class TransferJob : INotifyPropertyChanged
{
    private readonly CancellationTokenSource _cancel = new();
    private TransferState _state = TransferState.Waiting;
    private double _percent;
    private string _detail = Loc.T("待機中");

    /// <summary>The detail while the job gets ready (before the engine reports anything).</summary>
    public static string PreparingText => Loc.T("準備中…");
    private string _speed = "";
    private TransferProgress? _progress;

    public TransferJob(string title, string destination, Func<TransferJob, CancellationToken, Task> run, string vaultId = "")
        => (Title, Destination, _run, VaultId) = (title, destination, run, vaultId);

    /// <summary>The vault the job writes to (or reads from).</summary>
    public string VaultId { get; }

    /// <summary>
    /// The Google account the job works in, when it is not a vault's of the list yet (a vault being moved to Google Drive,
    /// 案A): that account is not signed out while it runs.
    /// </summary>
    public CryptDrive.Google.GoogleAccountKey? Account { get; init; }

    /// <summary>Whether it sends into a vault, saves/downloads out of one, or acts inside one.</summary>
    public TransferKind Kind { get; init; } = TransferKind.Upload;

    /// <summary>Whether the transfer window offers "ダウンロード完了後に既定のアプリで開く" for this download job.</summary>
    public bool HasOpenWhenDoneOption { get; init; }

    private volatile bool _openWhenDone = true;

    /// <summary>Whether the downloaded file opens in Windows' default app once the job completes (default true).</summary>
    public bool OpenWhenDone
    {
        get => _openWhenDone;
        set
        {
            if (_openWhenDone == value) return;
            _openWhenDone = value;
            OnChanged(nameof(OpenWhenDone));
        }
    }

    /// <summary>Deduplication key (e.g. "{fsId}:{path}") for opening an online file so repeated double-clicks focus the active job.</summary>
    public string? OpenTargetKey { get; init; }

    /// <summary>The items an upload makes in the vault (empty for other jobs).</summary>
    public IReadOnlyList<TransferTarget> Targets { get; init; } = [];

    /// <summary>
    /// The item whose Windows icon the activity list shows for the job (as for what finished, <see cref="Explorer.ShellIcons"/>):
    /// the one file or folder it is about; left out (several items, a vault's migration), a folder.
    /// </summary>
    public string IconName { get; init; } = "";

    /// <summary>Whether <see cref="IconName"/> is a folder (a folder's icon; otherwise its extension's).</summary>
    public bool IconIsDirectory { get; init; } = true;

    /// <summary>
    /// What a notification says of the job (a balloon stays in Windows' notification center, beyond a lock): its kind and
    /// how many items, never an item's name ("3 個の項目 をアップロード", sec-opus N4). Null: <see cref="Title"/>, which
    /// names nothing of a vault's contents (a vault's migration names the vault).
    /// </summary>
    public string? NotifiedTitle { get; init; }

    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Path, bool IsDirectory)> _made = new();

    /// <summary>
    /// What the job made so far, in order: each item uploaded or moved or copied (its vault path), or saved (its path on
    /// this PC), with whether it is a folder. The activity list names them once the job is over.
    /// </summary>
    public IReadOnlyList<(string Path, bool IsDirectory)> MadeItems => _made.ToArray();

    internal void Made(string path, bool isDirectory) => _made.Enqueue((path, isDirectory));

    /// <summary>
    /// Whether the job waits its turn behind the other transfers (uploads and saves, one at a time). A move or copy inside
    /// a vault does not: it only renames or copies on the cloud's side, and never waits behind a long upload.
    /// </summary>
    public bool Queued { get; init; } = true;

    /// <summary>Tells the job apart from the others (the activity list keeps its line by it).</summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");

    public string Title { get; }
    /// <summary>Vault folder the job writes to ('/' separated, "" for the vault root); a folder of this PC for a save.</summary>
    public string Destination { get; }
    private Func<TransferJob, CancellationToken, Task>? _run;

    /// <summary>What the job does. Run once: it is let go of when the job has ended (see <see cref="Release"/>).</summary>
    internal Func<TransferJob, CancellationToken, Task> Run => _run ?? ((_, _) => Task.CompletedTask);

    /// <summary>
    /// The job has ended: what it ran is let go. The list keeps finished jobs for the activity list, and what a job ran
    /// holds on to the window that started it (its file system, its rows, what it shows when something failed): kept,
    /// a closed explorer window stayed in memory as long as its job stayed on the list.
    /// </summary>
    internal void Release() => _run = null;

    /// <summary>The items of the job that failed while the others went through (a move or copy of several items); 0 when all did what was asked.</summary>
    public int FailedItems { get; internal set; }

    /// <summary>
    /// The files of what was cut on this PC that were sent but left where they were (an upload with deleteSources): no
    /// receipt could be made for them (a drive that gives no file ids, FAT32 / exFAT / a NAS: contract E) or they changed
    /// while they were sent. Said when the job ends (its detail and its notification), never left silent. 0 otherwise.
    /// </summary>
    public int KeptSources { get; internal set; }

    internal CancellationToken Token => _cancel.Token;

    public TransferState State
    {
        get => _state;
        internal set
        {
            if (!Set(ref _state, value)) return;
            if (!IsActive)
            {
                FinishedAt ??= DateTime.Now;
                // (a job that ended is never left paused)
                Resume();
            }
            OnChanged(nameof(IsActive));
            OnChanged(nameof(StateText));
        }
    }
    /// <summary>When the job ended (completed, failed or canceled); null while it is waiting or running.</summary>
    public DateTime? FinishedAt { get; private set; }
    public double Percent { get => _percent; internal set => Set(ref _percent, Math.Clamp(value, 0, 100)); }
    public string Detail { get => _detail; internal set => Set(ref _detail, value); }
    /// <summary>Current transfer speed as reported by the engine, e.g. "12.3 MB/sec".</summary>
    public string Speed { get => _speed; internal set => Set(ref _speed, value); }
    /// <summary>Progress in numbers (the file being sent, bytes, speed, time left, items), when the engine reports them; null before.</summary>
    public TransferProgress? Progress { get => _progress; internal set => Set(ref _progress, value); }
    public bool IsActive => State is TransferState.Waiting or TransferState.Running;
    public string StateText => State switch
    {
        TransferState.Waiting or TransferState.Running when IsPaused => Loc.T("一時停止中"),
        TransferState.Waiting => Loc.T("待機中"),
        TransferState.Running => Loc.T("実行中"),
        TransferState.Completed => Loc.T("完了"),
        TransferState.Failed => Loc.T("失敗"),
        _ => Loc.T("中止済み")
    };

    /// <summary>
    /// Calls the job off. A paused job stops at once too: what waits for <see cref="Resume"/> waits with the job's
    /// token (<see cref="WaitIfPausedAsync"/>), which this cancels.
    /// </summary>
    public void Cancel()
    {
        _cancel.Cancel();
        Resume();
    }

    // ---------------------------------------------------------------- pausing (the transfer window's ⏸ / ▶)

    private readonly object _pauseLock = new();
    /// <summary>Set while the job is paused: completed by <see cref="Resume"/>.</summary>
    private TaskCompletionSource? _resumed;
    private long _pausedSince;
    private TimeSpan _pausedBefore;
    private int _resumeCount;

    /// <summary>How many times the user resumed this job while it was still active (used to reset the speed window cleanly).</summary>
    internal int ResumeCount
    {
        get { lock (_pauseLock) return _resumeCount; }
    }

    /// <summary>Whether the job is paused (its streams wait in <see cref="WaitIfPausedAsync"/> until it is resumed or called off).</summary>
    public bool IsPaused
    {
        get { lock (_pauseLock) return _resumed is not null; }
    }

    /// <summary>
    /// Pauses the job: the transfer stops before its next chunk is read and waits there until <see cref="Resume"/> (or
    /// <see cref="Cancel"/>, or the vault being locked, which cancels it). False when it is paused already, has ended or
    /// was called off. Thread-safe; <see cref="IsPaused"/> is raised on the calling thread (the UI's).
    /// </summary>
    public bool Pause()
    {
        lock (_pauseLock)
        {
            if (_resumed is not null || !IsActive || _cancel.IsCancellationRequested) return false;
            _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pausedSince = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        OnPauseChanged();
        return true;
    }

    /// <summary>Lets a paused job go on from where it stopped; false when it was not paused. Thread-safe.</summary>
    public bool Resume()
    {
        TaskCompletionSource? resumed;
        lock (_pauseLock)
        {
            resumed = _resumed;
            if (resumed is null) return false;
            _resumed = null;
            _pausedBefore += System.Diagnostics.Stopwatch.GetElapsedTime(_pausedSince);
            if (IsActive && !_cancel.IsCancellationRequested) _resumeCount++;
        }
        resumed.TrySetResult();
        OnPauseChanged();
        return true;
    }

    /// <summary>The time the job has spent paused so far (taken off its clock, so the speed and time left measure only the time it ran).</summary>
    public TimeSpan PausedTime
    {
        get
        {
            lock (_pauseLock) return _pausedBefore + (_resumed is null ? TimeSpan.Zero : System.Diagnostics.Stopwatch.GetElapsedTime(_pausedSince));
        }
    }

    /// <summary>
    /// Ends at once while the job runs; while it is paused, once it is resumed. Throws
    /// <see cref="OperationCanceledException"/> as soon as <paramref name="token"/> is canceled (the job called off, its
    /// vault locked), paused or not.
    /// </summary>
    public Task WaitIfPausedAsync(CancellationToken token)
    {
        Task resumed;
        lock (_pauseLock)
        {
            if (_resumed is null) return token.IsCancellationRequested ? Task.FromCanceled(token) : Task.CompletedTask;
            resumed = _resumed.Task;
        }
        return resumed.WaitAsync(token);
    }

    /// <summary><see cref="WaitIfPausedAsync"/> for a synchronous read (blocks the calling thread, never the UI's).</summary>
    public void WaitIfPaused(CancellationToken token) => WaitIfPausedAsync(token).GetAwaiter().GetResult();

    private void OnPauseChanged()
    {
        OnChanged(nameof(IsPaused));
        OnChanged(nameof(StateText));
    }

    /// <summary>
    /// What the job alone uses and closes when it ends (completed, failed or canceled, also before it started): the
    /// vault opened for it (its own copy of the key), so closing CryptDrive's explorer does not take it from under the job,
    /// and the key is wiped only once the job writes no more.
    /// </summary>
    public IAsyncDisposable? Owned { get; init; }

    private readonly TaskCompletionSource _workStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Ends once the job's background work and owned vault disposal have completed (never waits on the UI dispatcher).</summary>
    internal Task WorkStopped => _workStopped.Task;

    /// <summary>Ends when the job has ended and what it owned is closed: nothing it started writes any more.</summary>
    public Task Finished => _finished.Task;

    internal void SetWorkStopped() => _workStopped.TrySetResult();
    internal void SetFinished() => _finished.TrySetResult();

    /// <summary>Settles final state during dispatcher shutdown without firing UI PropertyChanged callbacks off-thread (C-04).</summary>
    internal void EndSilently(TransferState state)
    {
        _state = state;
        FinishedAt ??= DateTime.Now;
        TaskCompletionSource? resumed;
        lock (_pauseLock) { resumed = _resumed; _resumed = null; }
        resumed?.TrySetResult();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(name);
        return true;
    }
}

/// <summary>Runs transfers one at a time and reports progress on the UI thread.</summary>
public sealed class TransferQueue
{
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TransferQueue(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        // A vault being locked: its transfers stop first (their own keys are wiped once they write no more), and what it
        // did leaves the activity list at once.
        NativeUnlock.Locking += vaultId => _ = LockingAsync(vaultId);
    }

    /// <summary>
    /// Where what finished is written for the notification-area flyout's "最近のアクティビティ" (in memory only).
    /// CryptDrive's own (<see cref="ActivityLog.Shared"/>) unless the tests give theirs.
    /// </summary>
    public ActivityLog Activities { get; set; } = ActivityLog.Shared;

    /// <summary>
    /// A vault is being locked: its records and its finished jobs are forgotten at once, its transfers called off, and
    /// once they have stopped, what they left (their "中止しました") is forgotten too: nothing of a locked vault's names
    /// stays in memory.
    /// </summary>
    internal async Task LockingAsync(string vaultId)
    {
        try
        {
            await ForgetVaultAsync(vaultId);
            await CancelVaultAsync(vaultId);
            await ForgetVaultAsync(vaultId);
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException) { }
    }

    /// <summary>Forgets the records of a vault and its finished jobs (the list is looked at on the window's thread).</summary>
    public async Task ForgetVaultAsync(string vaultId)
    {
        Activities.Purge(vaultId);
        if (_dispatcher.CheckAccess()) ForgetFinished(job => job.VaultId == vaultId);
        else await _dispatcher.InvokeAsync(() => ForgetFinished(job => job.VaultId == vaultId));
    }

    /// <summary>Takes the finished jobs <paramref name="which"/> picks off the list (on the window's thread). Jobs waiting or running stay.</summary>
    public void ForgetFinished(Func<TransferJob, bool> which)
    {
        foreach (var job in Jobs.Where(job => !job.IsActive && which(job)).ToArray()) Jobs.Remove(job);
    }

    /// <summary>
    /// Cancels every transfer of the vault that is waiting or running, and ends once they have all stopped (nothing of
    /// theirs writes any more, and the vaults they opened are closed).
    /// </summary>
    public Task CancelVaultAsync(string vaultId) => CancelWhereAsync(job => job.VaultId == vaultId);

    /// <summary>Cancels every transfer (CryptDrive ends), and ends once they have all stopped.</summary>
    public Task CancelAllAsync() => CancelWhereAsync(_ => true);

    /// <summary>
    /// Synchronously cancels all active transfers during <c>Application.SessionEnding</c> (which runs on the UI thread)
    /// and waits up to <paramref name="timeout"/> for their background work and owned vault handles to close without
    /// waiting on the blocked UI dispatcher (eliminating the SessionEnding UI-thread deadlock).
    /// </summary>
    internal void StopAllForSessionEnding(TimeSpan timeout)
    {
        var jobs = Jobs.Where(job => !job.WorkStopped.IsCompleted).ToArray();
        foreach (var job in jobs) job.Cancel();
        if (jobs.Length == 0) return;
        try { Task.WhenAll(jobs.Select(job => job.WorkStopped)).Wait(timeout); }
        catch (AggregateException) { }
    }

    private async Task CancelWhereAsync(Func<TransferJob, bool> which)
    {
        // (the list is the window's: looked at on its thread)
        TransferJob[] jobs = [];
        void Pick()
        {
            jobs = Jobs.Where(job => which(job) && !job.Finished.IsCompleted).ToArray();
            foreach (var job in jobs) job.Cancel();
        }
        if (_dispatcher.CheckAccess()) Pick();
        else await _dispatcher.InvokeAsync(Pick);
        await Task.WhenAll(jobs.Select(job => job.Finished));
    }

    public ObservableCollection<TransferJob> Jobs { get; } = [];

    /// <summary>Whether a transfer of the vault is waiting or running (looked at on the window's thread).</summary>
    public bool HasActiveJobs(string vaultId) => Jobs.Any(job => job.VaultId == vaultId && job.IsActive);

    public event Action<TransferJob>? JobFinished;
    public event Action<string>? Log;

    public TransferJob Enqueue(TransferJob job)
    {
        Jobs.Insert(0, job);
        _ = RunAsync(job);
        return job;
    }

    /// <summary>How many finished jobs are kept (the most recent ones; the activity list shows them). Older ones go by themselves.</summary>
    public const int KeptFinished = 20;

    /// <summary>
    /// Takes away the finished jobs beyond the <paramref name="keep"/> that ended last, so the list never needs clearing
    /// by hand. Jobs waiting or running always stay.
    /// </summary>
    internal static void TrimFinished(IList<TransferJob> jobs, int keep = KeptFinished)
    {
        var old = jobs.Where(job => !job.IsActive).OrderByDescending(job => job.FinishedAt ?? DateTime.MinValue).Skip(keep).ToArray();
        foreach (var job in old) jobs.Remove(job);
    }

    private async Task RunAsync(TransferJob job)
    {
        try
        {
            Exception? failure = null;
            try
            {
                var gated = job.Queued;
                if (gated) await _gate.WaitAsync(job.Token).ConfigureAwait(false);
                try
                {
                    Ui(() => { job.State = TransferState.Running; job.Detail = TransferJob.PreparingText; });
                    await job.WaitIfPausedAsync(job.Token).ConfigureAwait(false);
                    await Task.Run(() => job.Run(job, job.Token), job.Token).ConfigureAwait(false);
                }
                finally { if (gated) _gate.Release(); }
            }
            catch (Exception error) { failure = error; }
            // What the job opened is closed once it writes no more, before it is said to have ended.
            await CloseOwnedAsync(job).ConfigureAwait(false);
            job.SetWorkStopped();
            // A vault locked under the job (its keys wiped) ends it as called off, not as failed.
            if (failure is ObjectDisposedException && job.Token.IsCancellationRequested) failure = new OperationCanceledException(job.Token);
            // Called off only when the job's own token says so. A cancellation nobody asked for is a request that got
            // no answer in time: a failure of the connection, shown as one (never "中止しました" for what nobody stopped).
            if (failure is OperationCanceledException timeout && Cancellation.IsTimeout(timeout, job.Token)) failure = Cancellation.AsFailure(timeout);
            var settledOnUi = await UiAsync(() =>
            {
                switch (failure)
                {
                    case null:
                        job.State = TransferState.Completed;
                        job.Percent = 100;
                        if (job.Detail == TransferJob.PreparingText) job.Detail = Loc.T("完了");
                        break;
                    case OperationCanceledException:
                        job.State = TransferState.Canceled;
                        job.Detail = Loc.T("中止しました（送信済みの分は Google ドライブに残ります）");
                        break;
                    default:
                        // (the log says what kind of failure it was; the names stay with the window)
                        Log?.Invoke($"A transfer failed ({job.Kind}): {Windows.AppLog.Describe(failure)}\r\n");
                        job.State = TransferState.Failed;
                        job.Detail = failure.Message;
                        break;
                }
                Record(job);
                JobFinished?.Invoke(job);
                TrimFinished(Jobs);
            }).ConfigureAwait(false);
            if (!settledOnUi)
            {
                if (failure is not (null or OperationCanceledException))
                    Log?.Invoke($"A transfer failed ({job.Kind}): {Windows.AppLog.Describe(failure)}\r\n");
                job.EndSilently(failure is null ? TransferState.Completed : failure is OperationCanceledException ? TransferState.Canceled : TransferState.Failed);
            }
        }
        finally
        {
            job.SetWorkStopped();
            job.Release();
            job.SetFinished();
        }
    }

    /// <summary>
    /// Writes what a job did into <see cref="Activities"/> once it is over: each item it made (up to
    /// <see cref="ActivityLog.BatchLimit"/>; more are one line), or its failure, or that it was called off.
    /// </summary>
    internal void Record(TransferJob job)
    {
        var onPc = job.Kind == TransferKind.Download && !job.HasOpenWhenDoneOption;
        switch (job.State)
        {
            case TransferState.Completed:
                var kind = job.Kind switch
                {
                    TransferKind.Download => job.HasOpenWhenDoneOption ? ActivityKind.Downloaded : ActivityKind.SavedToPc,
                    TransferKind.Move => ActivityKind.Moved,
                    TransferKind.Copy => ActivityKind.Copied,
                    TransferKind.Delete => ActivityKind.Deleted,
                    _ => ActivityKind.Uploaded
                };
                var made = job.MadeItems;
                // (a vault moved to Google Drive makes no item of a vault: its line names the job)
                if (made.Count == 0 && job.VaultId.Length == 0)
                    Activities.Add(new ActivityRecord("", kind, job.Title, job.Destination, true, job.Destination, Activities.Now));
                else Activities.AddItems(job.VaultId, kind, job.Destination, made, onPc);
                break;
            case TransferState.Failed:
                Activities.Add(new ActivityRecord(job.VaultId, ActivityKind.Failed, job.Title, job.Destination, true, job.Destination, Activities.Now, ErrorMessage: job.Detail) { OnPc = onPc });
                break;
            case TransferState.Canceled:
                Activities.Add(new ActivityRecord(job.VaultId, ActivityKind.Canceled, job.Title, job.Destination, true, job.Destination, Activities.Now) { OnPc = onPc });
                break;
        }
    }

    private static async Task CloseOwnedAsync(TransferJob job)
    {
        if (job.Owned is not { } owned) return;
        try { await owned.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { Console.Error.WriteLine($"Could not close what a transfer opened: {Windows.AppLog.Describe(error)}"); }
    }

    public void Report(TransferJob job, double percent, string detail) => Ui(() => { job.Percent = percent; job.Detail = detail; });

    /// <summary>
    /// Progress in numbers: the job's <see cref="TransferJob.Progress"/>, and from it the percent (up to 95 until the job
    /// is over), the speed and the one-line detail ("file  ·  doing  ·  done / total  ·  speed").
    /// </summary>
    internal void Report(TransferJob job, TransferProgress progress, string doing) => Ui(() =>
    {
        job.Progress = progress;
        job.Percent = progress.Percent * 0.95;
        job.Speed = progress.BytesPerSecond > 0 ? TransferActivity.FormatSpeed(progress.BytesPerSecond) : "";
        job.Detail = $"{progress.CurrentFile}  ·  {doing}  ·  {FileSizes.Short(progress.BytesDone)} / {FileSizes.Short(progress.BytesTotal)}" +
                     (job.Speed.Length > 0 ? $"  ·  {job.Speed}" : "");
    });

    /// <summary>
    /// Uploading into a vault (CryptDrive's explorer: a drop, "ファイルを追加" / "フォルダーを追加", a paste of what was
    /// copied in Windows Explorer): each file is read from its source, encrypted and sent as it is read
    /// (<see cref="Explorer.IVaultFileSystem.WriteAsync"/>): nothing is copied anywhere on this PC first, and the cloud
    /// receives the encrypted bytes as they are made. The destination folder is made when it is not there yet. With
    /// <paramref name="deleteSources"/> (what was cut in Windows Explorer) a source of this PC goes to the Recycle Bin only
    /// after everything in it was saved: never when it (or any file inside a folder of it) was skipped because a
    /// same-named item existed, nor when it holds junctions or links (left out of the upload). Folders named in
    /// <paramref name="localOnly"/> inside a chosen folder are left out (and keep that folder from going to the Recycle Bin).
    /// The job's <see cref="TransferJob.Targets"/> are the items being made, for the explorer's rows that show them coming.
    /// </summary>
    /// <param name="destinationKey">
    /// The directory the user saw at <paramref name="destination"/> (contract A): the files go into that directory or
    /// nowhere (<see cref="Explorer.IVaultFileSystem.WriteConfirmedAsync"/>; another directory at the path refuses them).
    /// </param>
    public TransferJob Upload(Explorer.IVaultFileSystem fileSystem, IReadOnlyList<Explorer.ITransferSource> sources, string destination,
        ExistingFilePolicy policy, ISet<string>? conflictingNames, bool deleteSources, Action<string>? uploaded = null,
        IReadOnlyCollection<string>? localOnly = null, IAsyncDisposable? owned = null, Explorer.DirectoryKey? destinationKey = null, bool? provenOutside = null,
        CryptDrive.Google.GoogleAccountSession? quotaAccount = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<ExistingFilePolicy?>>? resolveConflicts = null,
        Action? onAccepted = null)
    {
        localOnly ??= [];
        destination = CryptDrive.Vault.DriveNameCodec.NormalizePath(destination);
        var canRemoveSources = deleteSources && (provenOutside ?? true);
        var title = sources.Count == 1 ? NormalizeName(sources[0].Name) : Loc.F("{0} 個の項目", sources.Count);
        var job = new TransferJob(Loc.F("{0} をアップロード", title), destination, async (job, token) =>
        {
            // Fast local-only pre-count (~30 ms for thousands of files) so TransferStatusWindow exits "コピーの準備中…"
            // immediately before any remote network calls, WarmTreeAsync, or conflict scan.
            var (preFiles, preFolders, preBytes) = sources.Count > 0
                ? await PreCountLocalAsync(sources, destination, localOnly, token)
                : (0, 0, 0L);
            var preFoldersOnly = preFiles == 0 && preFolders > 0;
            var preItemsTotal = preFoldersOnly ? preFolders : preFiles;
            var preBytesTotal = preFoldersOnly ? 0L : Math.Max(1, preBytes);
            var doing = Loc.T("Google ドライブへ直接アップロード中");
            var preflightGate = new object();
            var lastPreflightReport = DateTime.MinValue;
            void ReportPreflight(string currentName, bool force = false)
            {
                if (preItemsTotal <= 0) return;
                lock (preflightGate)
                {
                    var now = DateTime.UtcNow;
                    if (!force && now - lastPreflightReport < TimeSpan.FromMilliseconds(120)) return;
                    lastPreflightReport = now;
                    Report(job, new TransferProgress(currentName, 0, preBytesTotal, 0, null, 0, preItemsTotal), doing);
                }
            }
            if (sources.Count > 0 && (preFolders > 0 || resolveConflicts is not null))
                ReportPreflight(NormalizeName(sources[0].Name), force: true);

            // Every folder of the upload is bound to the directory it is in, level by level (contract A, round 4): check
            // or create the destination first so replaced directories fail fast and listing sees the exact destination.
            var keys = new System.Collections.Concurrent.ConcurrentDictionary<string, Explorer.DirectoryKey?>(StringComparer.Ordinal);
            if (destinationKey is { } key)
            {
                if (await fileSystem.DirectoryKeyAsync(destination, token) != key) throw new CryptDrive.Vault.DirectoryReplacedException(destination);
                keys[destination] = key;
            }
            else
            {
                await job.WaitIfPausedAsync(token);
                await fileSystem.CreateFolderAsync(destination, token);
                keys[destination] = await fileSystem.DirectoryKeyAsync(destination, token);
            }
            // The folders of what is cut, with their ids as the transfer begins (contract E): only those, still those
            // directories and empty by then, are removed afterwards; gated on provenOutside alongside file receipts (Sol P2-09).
            var folderIds = canRemoveSources
                ? sources.Select(source => source.LocalPath is { } path && Directory.Exists(path) ? LocalCleanup.FolderEvidence(path) : []).ToArray()
                : [];
            // Existing entries in each visited destination folder, compared case-insensitively as Windows does.
            var there = await EntriesInAsync(fileSystem, destination, token);
            var listed = new System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, Explorer.VaultFsItem>>(StringComparer.Ordinal);
            listed[destination] = there;
            async Task<Dictionary<string, Explorer.VaultFsItem>> EntriesAsync(string folder, CancellationToken ct)
            {
                if (listed.TryGetValue(folder, out var known)) return known;
                var entries = await EntriesInAsync(fileSystem, folder, ct);
                return listed.GetOrAdd(folder, entries);
            }

            // When merging into an existing destination folder tree, bulk-warm the encrypted folder tree once so
            // ScanUploadConflictsAsync resolves nested listings and dir.c9r/.c9s checks straight from memory.
            var mergingExistingFolder = sources.Any(source =>
                source.IsDirectory &&
                !(source.LocalPath is { } localDir && IsDirectoryLink(localDir)) &&
                there.TryGetValue(NormalizeName(source.Name), out var existing) &&
                existing.IsDirectory);
            if (mergingExistingFolder)
            {
                await job.WaitIfPausedAsync(token);
                try { await fileSystem.WarmTreeAsync(token); }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException && !token.IsCancellationRequested) { }
            }

            // Single parallelized preflight pass: lists every existing matching destination folder ONCE level-by-level
            // (bounded concurrency = 6) into `listed` and detects colliding leaf files / type mismatches in the same
            // walk, so TransferStatusWindow stays responsive from 0s and CollectAsync performs zero duplicate listings.
            var conflicts = await ScanUploadConflictsAsync(
                fileSystem, sources, destination, localOnly, EntriesAsync, job.WaitIfPausedAsync, token,
                onFolderScanned: folderName => ReportPreflight(folderName));

            if (conflicts.Count > 0 && resolveConflicts is not null)
            {
                if (await resolveConflicts(conflicts, token).WaitAsync(token) is not { } chosen)
                {
                    job.Cancel();
                    throw new OperationCanceledException(token);
                }
                policy = chosen;
                conflictingNames = new HashSet<string>(conflicts, StringComparer.OrdinalIgnoreCase);
            }
            else if (resolveConflicts is not null)
            {
                conflictingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
            onAccepted?.Invoke();

            // Per-folder names claimed by this upload job (Neon P1-2 / Sol P1-01): givenDirs tracks directories planned
            // by CollectAsync; writtenInFolder tracks files written during execution so siblings never clobber each other.
            var givenDirs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var writtenInFolder = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            HashSet<string> GivenDirsOf(string folder) =>
                givenDirs.TryGetValue(folder, out var set) ? set : givenDirs[folder] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> WrittenOf(string folder) =>
                writtenInFolder.TryGetValue(folder, out var set) ? set : writtenInFolder[folder] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool ClaimedInFolder(string folder, string candidate) =>
                (givenDirs.TryGetValue(folder, out var dirs) && dirs.Contains(candidate)) ||
                (writtenInFolder.TryGetValue(folder, out var written) && written.Contains(candidate));

            // Every file first (with where it goes, and which of the chosen items it belongs to), so the size of the
            // whole is known before the first byte is sent. Same-named folders automatically merge (Windows Explorer
            // behavior): only colliding leaf files (or file<->folder type mismatches) follow policy.
            var files = new List<UploadFile>();
            var folders = new List<UploadFolder>();
            var names = new string[sources.Count];
            var skippedTop = new bool[sources.Count];
            var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < sources.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var source = sources[index];
                var name = NormalizeName(source.Name);
                var existingDir = false;
                if (source.IsDirectory)
                {
                    if (given.Contains(name))
                    {
                        name = UniqueName(name, isDirectory: true, candidate => there.ContainsKey(candidate) || given.Contains(candidate));
                    }
                    else if (there.TryGetValue(name, out var existing))
                    {
                        if (existing.IsDirectory)
                        {
                            // Automatic folder merge: reuse existing folder's casing (never create "Foo (2)").
                            name = existing.Name;
                            existingDir = true;
                        }
                        else if (policy == ExistingFilePolicy.Skip)
                        {
                            skippedTop[index] = true;
                            names[index] = name;
                            continue;
                        }
                        else
                        {
                            // Type mismatch (incoming folder vs existing file): never clobber the file.
                            name = UniqueName(name, isDirectory: true, candidate => there.ContainsKey(candidate) || given.Contains(candidate));
                        }
                    }
                    GivenDirsOf(destination).Add(name);
                }
                else
                {
                    if (given.Contains(name))
                    {
                        name = UniqueName(name, isDirectory: false, candidate => there.ContainsKey(candidate) || given.Contains(candidate));
                    }
                    else if (there.TryGetValue(name, out var existing))
                    {
                        if (existing.IsDirectory)
                        {
                            // Type mismatch (incoming file vs existing folder): skip or uniquify, never overwrite folder.
                            if (policy != ExistingFilePolicy.Skip)
                                name = UniqueName(name, isDirectory: false, candidate => there.ContainsKey(candidate) || given.Contains(candidate));
                        }
                        else if (policy == ExistingFilePolicy.KeepBoth)
                        {
                            name = UniqueName(name, isDirectory: false, candidate => there.ContainsKey(candidate) || given.Contains(candidate));
                        }
                        else
                        {
                            name = existing.Name;
                        }
                    }
                }
                given.Add(name);
                names[index] = name;
                await CollectAsync(source, Combine(destination, name), index, files, folders, localOnly, policy, existingDir, folder => EntriesAsync(folder, token), GivenDirsOf, () => skippedTop[index] = true, token);
            }
            if (quotaAccount is not null && files.Count > 0)
            {
                var requiredCipher = 0L;
                foreach (var item in files)
                {
                    if (policy == ExistingFilePolicy.Skip
                        && listed.TryGetValue(CryptDrive.Vault.VaultStorage.Parent(item.Target), out var dirEntries)
                        && dirEntries.ContainsKey(NormalizeName(CryptDrive.Vault.VaultStorage.Name(item.Target))))
                        continue;
                    requiredCipher = SaturatingAdd(requiredCipher, FreeSpaceChecks.CiphertextSize(Math.Max(0L, LengthOrZero(item.Source))));
                }
                if (await DriveSpace.InsufficientSpaceAsync(quotaAccount, requiredCipher, token) is { } availDrive)
                    throw new IOException(Loc.F("アップロード先の Google ドライブの空き容量が不足しています（必要: 約 {0}、空き: {1}）。",
                        FileSizes.Short(requiredCipher), FileSizes.Short(availDrive)));
            }
            var foldersOnly = files.Count == 0 && folders.Count > 0;
            var totalBytes = 0L;
            if (!foldersOnly)
            {
                foreach (var item in files)
                    totalBytes = SaturatingAdd(totalBytes, LengthOrZero(item.Source));
            }
            var total = foldersOnly ? 0L : Math.Max(1L, totalBytes);
            long copied = 0;
            long sentBytes = 0;
            var filesDone = 0;
            var itemsTotal = foldersOnly ? folders.Count : files.Count;
            var estimate = new TransferEstimate();
            System.Diagnostics.Stopwatch? sendClock = null;
            var pausedAtSendStart = TimeSpan.Zero;
            var seenResumes = job.ResumeCount;
            var lastReport = DateTime.MinValue;
            var progressGate = new object();
            void Progress(string file, bool force = true)
            {
                lock (progressGate)
                {
                    var now = DateTime.UtcNow;
                    if (!force && now - lastReport < TimeSpan.FromMilliseconds(150)) return;
                    lastReport = now;
                    if (sendClock is not null)
                    {
                        var activeElapsed = sendClock.Elapsed - (job.PausedTime - pausedAtSendStart);
                        if (job.ResumeCount != seenResumes)
                        {
                            seenResumes = job.ResumeCount;
                            estimate.ResetWindow(activeElapsed, sentBytes);
                        }
                        else
                        {
                            estimate.Sample(activeElapsed, sentBytes);
                        }
                    }
                    Report(job, new TransferProgress(file, copied, total, estimate.BytesPerSecond, estimate.Remaining(copied >= total ? 0L : total - copied), Volatile.Read(ref filesDone), itemsTotal), doing);
                }
            }
            async ValueTask<Explorer.DirectoryKey?> EnsureFolderKeyAsync(string folder)
            {
                if (folder == destination) return keys.GetValueOrDefault(destination);
                if (keys.TryGetValue(folder, out var known)) return known;
                var chain = new Stack<string>();
                for (var cur = folder; cur != destination && !keys.ContainsKey(cur); cur = CryptDrive.Vault.VaultStorage.Parent(cur))
                {
                    chain.Push(cur);
                    if (cur.Length == 0) break;
                }
                while (chain.Count > 0)
                {
                    var anc = chain.Pop();
                    await job.WaitIfPausedAsync(token);
                    Progress(NormalizeName(CryptDrive.Vault.VaultStorage.Name(anc)), force: false);
                    keys[anc] = await fileSystem.CreateFolderInAsync(anc, keys.GetValueOrDefault(CryptDrive.Vault.VaultStorage.Parent(anc)), token);
                }
                return keys.GetValueOrDefault(folder);
            }
            async Task CreateFoldersParallelAsync(IEnumerable<string> folderPaths, bool trackProgress)
            {
                foreach (var level in folderPaths.Distinct(StringComparer.Ordinal).GroupBy(path => path.Count(c => c == '/')).OrderBy(group => group.Key))
                {
                    await Parallel.ForEachAsync(level, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = token }, async (folderPath, ct) =>
                    {
                        await job.WaitIfPausedAsync(ct);
                        var folderName = NormalizeName(CryptDrive.Vault.VaultStorage.Name(folderPath));
                        Progress(folderName, force: false);
                        keys[folderPath] = await fileSystem.CreateFolderInAsync(folderPath, keys.GetValueOrDefault(CryptDrive.Vault.VaultStorage.Parent(folderPath)), ct);
                        if (trackProgress)
                        {
                            Interlocked.Increment(ref filesDone);
                            Progress(folderName, force: false);
                        }
                    });
                }
            }
            // Empty-folder-only uploads have no files to trigger on-demand folder creation: create them depth-parallel now.
            if (foldersOnly)
            {
                Progress(NormalizeName(CryptDrive.Vault.VaultStorage.Name(folders[0].Path)));
                await CreateFoldersParallelAsync(folders.Select(f => f.Path), trackProgress: true);
                Progress(NormalizeName(CryptDrive.Vault.VaultStorage.Name(folders[^1].Path)));
            }
            var firstFileReported = false;
            // (the files of what was cut that were sent but stay where they were: said when the job ends, never silent)
            var kept = 0;
            for (var index = 0; index < sources.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var source = sources[index];
                var target = Combine(destination, names[index]);
                // (whether anything of this item stayed behind: then nothing of it is moved to the Recycle Bin)
                var skipped = skippedTop[index];
                var sent = new List<(LocalCleanup.Verified Receipt, long PreLength, DateTime PreLastWriteUtc)>();
                var written = 0;
                foreach (var (file, to, _) in files.Where(item => item.Top == index))
                {
                    // (a pause waits here, before the name is looked at: what "スキップ" and "両方残す" decide is decided on the
                    // vault as it is when the file is written, never on a look taken before a long pause, GPT IO-02)
                    await job.WaitIfPausedAsync(token);
                    var length = file.Length;
                    var destinationPath = to;
                    var folder = CryptDrive.Vault.VaultStorage.Parent(destinationPath);
                    var leafName = NormalizeName(CryptDrive.Vault.VaultStorage.Name(destinationPath));
                    var folderEntries = await EntriesAsync(folder, token);
                    var claimedByJob = ClaimedInFolder(folder, leafName);
                    var existing = folderEntries.GetValueOrDefault(leafName);
                    // Live existence check under Skip / KeepBoth so files created concurrently (or after a pause) are never overwritten.
                    if (!claimedByJob && existing is null && policy != ExistingFilePolicy.Overwrite && await fileSystem.FindAsync(destinationPath, token) is not null)
                    {
                        folderEntries = listed[folder] = await EntriesInAsync(fileSystem, folder, token);
                        existing = folderEntries.GetValueOrDefault(leafName);
                    }
                    var shown = NormalizeName(file.Name);
                    var relative = destination.Length == 0 ? to : to[(destination.Length + 1)..];
                    var createOnly = policy != ExistingFilePolicy.Overwrite || claimedByJob || existing is { IsDirectory: true }
                        || conflictingNames?.Contains(relative) == false;
                    if (claimedByJob)
                    {
                        var topLevel = !source.IsDirectory && destinationPath == target;
                        var free = UniqueName(leafName, isDirectory: false,
                            candidate => folderEntries.ContainsKey(candidate) || ClaimedInFolder(folder, candidate) || (topLevel && given.Contains(candidate)));
                        destinationPath = Combine(folder, free);
                        shown = free;
                        if (topLevel)
                        {
                            given.Add(free);
                            names[index] = free;
                            target = destinationPath;
                        }
                    }
                    else if (existing is not null)
                    {
                        if (policy == ExistingFilePolicy.Skip)
                        {
                            copied = SaturatingAdd(copied, length);
                            filesDone++;
                            skipped = true;
                            continue;
                        }
                        if (policy == ExistingFilePolicy.KeepBoth || existing.IsDirectory)
                        {
                            folderEntries = listed[folder] = await EntriesInAsync(fileSystem, folder, token);
                            var topLevel = !source.IsDirectory && destinationPath == target;
                            var free = UniqueName(leafName, isDirectory: false,
                                candidate => folderEntries.ContainsKey(candidate) || ClaimedInFolder(folder, candidate) || (topLevel && given.Contains(candidate)));
                            destinationPath = Combine(folder, free);
                            shown = free;
                            if (topLevel)
                            {
                                given.Add(free);
                                names[index] = free;
                                target = destinationPath;
                            }
                        }
                        else
                        {
                            destinationPath = Combine(folder, existing.Name);
                            shown = existing.Name;
                        }
                    }

                    // Create only this file's ancestor folder chain on demand (top-down, bound by DirectoryKey) BEFORE
                    // starting sendClock so File #1 begins streaming immediately without waiting on sibling folders.
                    var into = await EnsureFolderKeyAsync(folder);
                    // Create-only writes under Skip / KeepBoth / uniquified siblings refuse any file that arrived after listing (Sol P1-05).
                    Explorer.VaultFsItem? landed;
                    var skipOnConflict = false;
                    for (var attempt = 0; ; attempt++)
                    {
                        var before = copied;
                        var beforeSent = sentBytes;
                        await job.WaitIfPausedAsync(token);
                        if (sendClock is null)
                        {
                            sendClock = System.Diagnostics.Stopwatch.StartNew();
                            pausedAtSendStart = job.PausedTime;
                            seenResumes = job.ResumeCount;
                        }
                        if (!firstFileReported || DateTime.UtcNow - lastReport >= TimeSpan.FromMilliseconds(200))
                        {
                            firstFileReported = true;
                            Progress(shown);
                        }
                        // Only compute full-file SHA-256 receipts when deleting cut sources (Contract E); normal copy/drop skips redundant hashing.
                        (long Length, DateTime LastWriteUtc)? preUploadSnapshot = null;
                        if (canRemoveSources && file.LocalPath is { Length: > 0 } preLocalPath)
                        {
                            try
                            {
                                var fi = new FileInfo(preLocalPath);
                                if (fi.Exists) preUploadSnapshot = (fi.Length, fi.LastWriteTimeUtc);
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                        }
                        var pausable = new PausableSource(file, job, token);
                        HashingSource? hashed = canRemoveSources ? new HashingSource(pausable) : null;
                        Explorer.ITransferSource uploadSource = hashed is not null ? hashed : pausable;
                        // (into the very directory its folder was bound to above, at any depth: never one put at the path since)
                        try
                        {
                            landed = createOnly
                                ? await fileSystem.WriteConfirmedCreateOnlyAsync(destinationPath, uploadSource, into, token, read =>
                                {
                                    copied = SaturatingAdd(before, read);
                                    sentBytes = SaturatingAdd(beforeSent, read);
                                    if (DateTime.UtcNow - lastReport >= TimeSpan.FromMilliseconds(200)) Progress(shown);
                                })
                                : await fileSystem.WriteConfirmedAsync(destinationPath, uploadSource, into, token, read =>
                                {
                                    copied = SaturatingAdd(before, read);
                                    sentBytes = SaturatingAdd(beforeSent, read);
                                    if (DateTime.UtcNow - lastReport >= TimeSpan.FromMilliseconds(200)) Progress(shown);
                                });
                            // (the receipt of a file cut here, contract E: made from what the sending itself read (the file's and
                            // its folder's ids from the handles the bytes came through, the SHA-256 and length of those bytes) and
                            // the object and version the vault confirmed for them. Never from the path afterwards: a file put in
                            // its place since, however alike, is another file. Nothing confirmed, or no such handle: no receipt)
                            if (landed is { ObjectId: not null, Version: not null } &&
                                preUploadSnapshot is { } preSnap &&
                                hashed is not null && hashed.Opened is { } opened && hashed.Sent is { } sentContent)
                                sent.Add((LocalCleanup.Verified.FromSend(opened, sentContent.Sha256, sentContent.Count), preSnap.Length, preSnap.LastWriteUtc));
                            copied = SaturatingAdd(before, length);
                            sentBytes = SaturatingAdd(beforeSent, length);
                            break;
                        }
                        catch (CryptDrive.Vault.StorageConflictException) when (createOnly)
                        {
                            copied = before;
                            sentBytes = beforeSent;
                            var conflictedLeaf = NormalizeName(CryptDrive.Vault.VaultStorage.Name(destinationPath));
                            folderEntries[conflictedLeaf] = new Explorer.VaultFsItem(destinationPath, conflictedLeaf, false, 0, DateTime.UtcNow);
                            if (policy == ExistingFilePolicy.Skip && !claimedByJob)
                            {
                                copied = SaturatingAdd(copied, length);
                                filesDone++;
                                skipped = true;
                                skipOnConflict = true;
                                break;
                            }
                            if (attempt >= 16) throw;
                            folderEntries = listed[folder] = await EntriesInAsync(fileSystem, folder, token);
                            folderEntries.TryAdd(conflictedLeaf, new Explorer.VaultFsItem(destinationPath, conflictedLeaf, false, 0, DateTime.UtcNow));
                            var topLevel = !source.IsDirectory && destinationPath == target;
                            var free = UniqueName(leafName, isDirectory: false,
                                candidate => folderEntries.ContainsKey(candidate) || ClaimedInFolder(folder, candidate) || (topLevel && given.Contains(candidate)));
                            destinationPath = Combine(folder, free);
                            shown = free;
                            if (topLevel)
                            {
                                given.Add(free);
                                names[index] = free;
                                target = destinationPath;
                            }
                        }
                    }
                    if (skipOnConflict) continue;
                    var writtenLeaf = NormalizeName(CryptDrive.Vault.VaultStorage.Name(destinationPath));
                    folderEntries[writtenLeaf] = new Explorer.VaultFsItem(destinationPath, writtenLeaf, false, length, DateTime.UtcNow);
                    WrittenOf(folder).Add(writtenLeaf);
                    filesDone++;
                    written++;
                }
                // Ensure any remaining empty folders belonging to sources[index] exist in the vault BEFORE LocalCleanup.
                if (!foldersOnly)
                {
                    var remainingFolders = folders
                        .Where(f => f.Top == index && !keys.ContainsKey(f.Path))
                        .Select(f => f.Path)
                        .ToList();
                    if (remainingFolders.Count > 0)
                        await CreateFoldersParallelAsync(remainingFolders, trackProgress: false);
                }
                uploaded?.Invoke(target);
                // (a file skipped because its name was taken: nothing of it was uploaded)
                if (!(skipped && !source.IsDirectory) && !(skippedTop[index] && written == 0)) job.Made(target, source.IsDirectory);
                if (deleteSources && source.LocalPath is { } path)
                {
                    // (a file sent without a receipt or whose local Length/LastWriteTimeUtc changed never goes: counted with kept)
                    if (canRemoveSources && !skipped && !HoldsLeftOut(path, localOnly))
                    {
                        await job.WaitIfPausedAsync(token);
                        var verifiedStillMatching = new List<LocalCleanup.Verified>(sent.Count);
                        foreach (var (receipt, preLen, preWriteUtc) in sent)
                        {
                            try
                            {
                                var liveInfo = new FileInfo(receipt.Path);
                                if (liveInfo.Exists && liveInfo.Length == preLen && liveInfo.LastWriteTimeUtc == preWriteUtc)
                                    verifiedStillMatching.Add(receipt);
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                        }
                        kept += written - verifiedStillMatching.Count + RecycleSent(verifiedStillMatching, folderIds[index]);
                    }
                    else
                        kept += written > 0 ? written : (!canRemoveSources && source.IsDirectory ? 1 : 0);
                }
            }
            job.KeptSources = kept;
            Report(job, 100, kept > 0
                ? Loc.F("Google ドライブへアップロードしました。{0} 件は元の場所に残しました（送ったファイルと同じものか確かめられなかったため）。", kept)
                : Loc.T("Google ドライブへアップロードしました"));
        }, fileSystem.FsId)
        {
            Owned = owned,
            NotifiedTitle = Loc.F("{0} をアップロード", ItemCount(sources.Count)),
            Targets = sources.Select(source => new TransferTarget(Combine(destination, NormalizeName(source.Name)), source.IsDirectory, LengthOrZero(source))).ToList(),
            IconName = sources.Count == 1 ? NormalizeName(sources[0].Name) : "",
            IconIsDirectory = sources.Count != 1 || sources[0].IsDirectory
        };
        return Enqueue(job);
    }

    /// <summary>Adds two non-negative 64-bit byte counts without signed 64-bit overflow.</summary>
    internal static long SaturatingAdd(long current, long delta)
    {
        var left = Math.Max(0L, current);
        var right = Math.Max(0L, delta);
        return left >= long.MaxValue - right ? long.MaxValue : left + right;
    }

    /// <summary>A source's size for the row that shows it coming; 0 when it cannot be read now (gone a moment ago: the job itself says so when it runs).</summary>
    private static long LengthOrZero(Explorer.ITransferSource source)
    {
        try { return source.Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>One file of an upload: where it goes, and which of the chosen items (by its place among them) it belongs to.</summary>
    private readonly record struct UploadFile(Explorer.ITransferSource Source, string Target, int Top);

    /// <summary>One folder of an upload: its destination path, and which of the chosen items it belongs to.</summary>
    private readonly record struct UploadFolder(string Path, int Top);

    /// <summary>
    /// Fast local-only pre-count of the upload sources (skipping symlinks and <paramref name="localOnly"/> folders) so
    /// TransferStatusWindow can display real item counts and total size immediately before remote preflight starts.
    /// </summary>
    private static async Task<(int Files, int Folders, long Bytes)> PreCountLocalAsync(
        IReadOnlyList<Explorer.ITransferSource> sources,
        string destination,
        IReadOnlyCollection<string> localOnly,
        CancellationToken token)
    {
        int fileCount = 0, folderCount = 0;
        long totalBytes = 0;
        var baseDepth = destination.Length == 0 ? 0 : destination.Count(c => c == '/') + 1;
        var stack = new Stack<(Explorer.ITransferSource Source, int Depth)>();
        for (var i = sources.Count - 1; i >= 0; i--) stack.Push((sources[i], baseDepth));
        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (source, depth) = stack.Pop();
            if (!source.IsDirectory)
            {
                if (source.LocalPath is { } localFile && IsFileLink(localFile)) continue;
                fileCount++;
                totalBytes = SaturatingAdd(totalBytes, LengthOrZero(source));
                continue;
            }
            if (source.LocalPath is { } localDir && IsDirectoryLink(localDir)) continue;
            folderCount++;
            if (depth >= CryptDrive.Vault.DriveNameCodec.MaxDepth) continue;
            var children = await source.ChildrenAsync(token);
            for (var i = children.Count - 1; i >= 0; i--)
            {
                var child = children[i];
                if (child.IsDirectory && localOnly.Contains(NormalizeName(child.Name), StringComparer.OrdinalIgnoreCase)) continue;
                stack.Push((child, depth + 1));
            }
        }
        return (fileCount, folderCount, totalBytes);
    }

    /// <summary>
    /// Whether an item of this PC holds what an upload leaves out: a folder named in <paramref name="localOnly"/>, or a
    /// junction or link (never followed), the item itself being one too. Nothing of such an item is moved to the
    /// Recycle Bin after its upload. Links are not followed here either.
    /// </summary>
    internal static bool HoldsLeftOut(string path, IReadOnlyCollection<string> localOnly)
    {
        try
        {
            // (the chosen item itself a link: what it leads to is not what was chosen, and is never taken away)
            if (File.Exists(path)) return new FileInfo(path).LinkTarget is not null;
            if (!Directory.Exists(path)) return false;
            if (new DirectoryInfo(path).LinkTarget is not null) return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        while (pending.Count > 0)
        {
            FileSystemInfo[] entries;
            try { entries = pending.Pop().EnumerateFileSystemInfos().ToArray(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null) return true;
                if (entry is not DirectoryInfo folder) continue;
                if (localOnly.Contains(folder.Name, StringComparer.OrdinalIgnoreCase)) return true;
                pending.Push(folder);
            }
        }
        return false;
    }

    /// <summary>
    /// What was cut on this PC and pasted into a vault is taken away once it was sent: the very files that were sent,
    /// each only when it still holds exactly the bytes sent (its receipt, checked on the handle it is deleted through:
    /// contract E), and then the folders left empty (<see cref="LocalCleanup"/>). A file changed while the upload ran,
    /// or put into the folder meanwhile, was not sent: it stays where it is, in its folder. (Windows' Recycle Bin takes
    /// files by their name only, so the files sent go by their handle, as a move in Windows Explorer takes them.)
    /// Returns how many of the files sent were kept (the job says so when it ends).
    /// </summary>
    private static int RecycleSent(IReadOnlyList<LocalCleanup.Verified> sent, IReadOnlyList<(string Path, Windows.FileIdentity? Identity)> folders)
    {
        var kept = LocalCleanup.Remove(sent, folders).Kept;
        if (kept.Count > 0) Console.Error.WriteLine($"{kept.Count} file(s) of what was cut changed while they were uploaded: left where they are.");
        return kept.Count;
    }

    /// <summary>The files under a source (a folder's, all the way down), with where each goes, and the folders to make.</summary>
    private static async Task CollectAsync(Explorer.ITransferSource source, string target, int top, List<UploadFile> files, List<UploadFolder> folders,
        IReadOnlyCollection<string> localOnly, ExistingFilePolicy policy, bool existingDir,
        Func<string, Task<Dictionary<string, Explorer.VaultFsItem>>> entriesOf, Func<string, HashSet<string>> givenDirsOf, Action markSkipped,
        CancellationToken token)
    {
        if (!source.IsDirectory)
        {
            if (source.LocalPath is { } localFile && IsFileLink(localFile)) { markSkipped(); return; }
            files.Add(new UploadFile(source, target, top));
            return;
        }
        if (source.LocalPath is { } localDir && IsDirectoryLink(localDir)) { markSkipped(); return; }
        if (target.Count(c => c == '/') >= CryptDrive.Vault.DriveNameCodec.MaxDepth) throw new PathTooLongException();
        folders.Add(new UploadFolder(target, top));
        Dictionary<string, Explorer.VaultFsItem>? existingChildren = existingDir ? await entriesOf(target) : null;
        var folderGiven = givenDirsOf(target);
        foreach (var child in await source.ChildrenAsync(token))
        {
            var childName = NormalizeName(child.Name);
            if (child.IsDirectory && localOnly.Contains(childName, StringComparer.OrdinalIgnoreCase)) continue;
            var childExistingDir = false;
            if (child.IsDirectory)
            {
                if (folderGiven.Contains(childName))
                {
                    childName = UniqueName(childName, isDirectory: true,
                        candidate => (existingChildren?.ContainsKey(candidate) ?? false) || folderGiven.Contains(candidate));
                }
                else if (existingChildren is not null && existingChildren.TryGetValue(childName, out var existing))
                {
                    if (existing.IsDirectory)
                    {
                        childName = existing.Name;
                        childExistingDir = true;
                    }
                    else if (policy == ExistingFilePolicy.Skip)
                    {
                        markSkipped();
                        continue;
                    }
                    else
                    {
                        childName = UniqueName(childName, isDirectory: true,
                            candidate => existingChildren.ContainsKey(candidate) || folderGiven.Contains(candidate));
                    }
                }
                folderGiven.Add(childName);
            }
            await CollectAsync(child, Combine(target, childName), top, files, folders, localOnly, policy, childExistingDir, entriesOf, givenDirsOf, markSkipped, token);
        }
    }

    /// <summary>
    /// Explorer-identical parallel conflict scan for uploading items into a vault folder: lists every existing matching
    /// destination folder level-by-level (bounded concurrency = 6) and reports only colliding leaf files and
    /// file&lt;-&gt;folder type mismatches (never matching folders themselves).
    /// </summary>
    internal static async Task<List<string>> ScanUploadConflictsAsync(
        Explorer.IVaultFileSystem fileSystem,
        IReadOnlyList<Explorer.ITransferSource> sources,
        string destination,
        IReadOnlyCollection<string> localOnly,
        Func<string, CancellationToken, Task<Dictionary<string, Explorer.VaultFsItem>>>? entriesAsync = null,
        Func<CancellationToken, Task>? waitIfPausedAsync = null,
        CancellationToken token = default,
        Action<string>? onFolderScanned = null)
    {
        destination = CryptDrive.Vault.DriveNameCodec.NormalizePath(destination);
        var baseDepth = destination.Length == 0 ? 0 : destination.Count(c => c == '/') + 1;
        var fetchEntries = entriesAsync ?? ((folder, ct) => EntriesInAsync(fileSystem, folder, ct));
        var there = await fetchEntries(destination, token);
        var conflicts = new List<string>();
        var frontier = new List<(Explorer.ITransferSource Source, string RemotePath, string Relative, int Depth)>();
        var topSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            var name = NormalizeName(source.Name);
            if (string.IsNullOrEmpty(name) || !topSeen.Add(name)) continue;
            if (!there.TryGetValue(name, out var remoteEntry)) continue;
            if (!source.IsDirectory || !remoteEntry.IsDirectory)
            {
                if (source.LocalPath is { } lp && (source.IsDirectory ? IsDirectoryLink(lp) : IsFileLink(lp))) continue;
                conflicts.Add(name);
                continue;
            }
            if (source.LocalPath is { } localDir && IsDirectoryLink(localDir)) continue;
            frontier.Add((source, Combine(destination, remoteEntry.Name), name, baseDepth));
        }
        while (frontier.Count > 0)
        {
            if (waitIfPausedAsync is not null) await waitIfPausedAsync(token);
            var nextLevel = new System.Collections.Concurrent.ConcurrentBag<(Explorer.ITransferSource Source, string RemotePath, string Relative, int Depth)>();
            var levelConflicts = new System.Collections.Concurrent.ConcurrentBag<string>();
            await Parallel.ForEachAsync(frontier, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = token }, async (node, ct) =>
            {
                if (waitIfPausedAsync is not null) await waitIfPausedAsync(ct);
                if (node.Depth >= CryptDrive.Vault.DriveNameCodec.MaxDepth) return;
                onFolderScanned?.Invoke(NormalizeName(node.Source.Name));
                var remoteChildren = await fetchEntries(node.RemotePath, ct);
                if (remoteChildren.Count == 0) return;
                var localChildren = await node.Source.ChildrenAsync(ct);
                var seenInFolder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var child in localChildren)
                {
                    ct.ThrowIfCancellationRequested();
                    var childName = NormalizeName(child.Name);
                    if (string.IsNullOrEmpty(childName) || !seenInFolder.Add(childName)) continue;
                    if (child.IsDirectory && localOnly.Contains(childName, StringComparer.OrdinalIgnoreCase)) continue;
                    if (!remoteChildren.TryGetValue(childName, out var remoteChild)) continue;
                    var childRelative = node.Relative + "/" + childName;
                    if (!child.IsDirectory || !remoteChild.IsDirectory)
                    {
                        if (child.LocalPath is { } lp && (child.IsDirectory ? IsDirectoryLink(lp) : IsFileLink(lp))) continue;
                        levelConflicts.Add(childRelative);
                        continue;
                    }
                    if (child.LocalPath is { } childLocalDir && IsDirectoryLink(childLocalDir)) continue;
                    if (node.Depth + 1 < CryptDrive.Vault.DriveNameCodec.MaxDepth)
                        nextLevel.Add((child, Combine(node.RemotePath, remoteChild.Name), childRelative, node.Depth + 1));
                }
            });
            if (!levelConflicts.IsEmpty)
            {
                var sorted = levelConflicts.ToList();
                sorted.Sort(StringComparer.OrdinalIgnoreCase);
                conflicts.AddRange(sorted);
            }
            frontier = nextLevel.ToList();
        }
        return conflicts;
    }

    /// <summary>The entries in a vault folder, by name as Windows compares them (case aside), empty if the folder does not exist yet.</summary>
    private static async Task<Dictionary<string, Explorer.VaultFsItem>> EntriesInAsync(Explorer.IVaultFileSystem fileSystem, string folder, CancellationToken token)
    {
        var entries = new Dictionary<string, Explorer.VaultFsItem>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<Explorer.VaultFsItem> items;
        try { items = await fileSystem.ListAsync(folder, token); }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException) { return entries; }
        foreach (var item in items) entries.TryAdd(NormalizeName(item.Name), item);
        return entries;
    }

    /// <summary>Normalizes a filename to Unicode NFC so macOS-origin NFD names on NTFS match NFC vault listings.</summary>
    private static string NormalizeName(string name) =>
        name.IsNormalized(System.Text.NormalizationForm.FormC) ? name : name.Normalize(System.Text.NormalizationForm.FormC);

    /// <summary>Whether a local file path is a symbolic link or non-cloud reparse point (never uploaded; cloud placeholders stay uploadable).</summary>
    private static bool IsFileLink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null) return true;
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) == 0) return false;
            using var handle = Windows.FileHandles.Open(path, Windows.FileHandles.ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
            var (_, tag) = Windows.FileHandles.AttributeTag(handle);
            return Windows.FileHandles.IsForeignReparse(tag);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Whether a local directory path is a symbolic link or junction (never traversed).</summary>
    private static bool IsDirectoryLink(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// A name <paramref name="taken"/> does not have (compared as Windows does, case aside): the name itself, or
    /// "name (2).ext" and on ("name (2)" for a folder: a dot in a folder's name is part of the name).
    /// </summary>
    internal static string UniqueName(string name, bool isDirectory, Func<string, bool> taken)
    {
        var initial = name.Length <= CryptDrive.Vault.DriveNameCodec.MaxWindowsNameLength
            ? name
            : CryptDrive.Vault.DriveNameCodec.AppendSuffixBeforeExtension(name, "", isDirectory);
        if (!taken(initial)) return initial;
        for (var index = 2; ; index++)
        {
            var candidate = CryptDrive.Vault.DriveNameCodec.AppendSuffixBeforeExtension(name, $" ({index})", isDirectory);
            if (!taken(candidate)) return candidate;
        }
    }

    /// <summary>
    /// "PCへ保存…": files and folders of a vault (folders with everything in them) are decrypted into
    /// <paramref name="localFolder"/> of this PC. A name already there gets " (2)" and so on; nothing on this PC is replaced.
    /// </summary>
    public TransferJob SaveToPc(Explorer.IVaultFileSystem fileSystem, IReadOnlyList<Explorer.VaultFsItem> items, string localFolder, IAsyncDisposable? owned = null)
    {
        var title = items.Count == 1 ? items[0].Name : Loc.F("{0} 個の項目", items.Count);
        return Enqueue(new TransferJob(Loc.F("{0} をPCへ保存", title), localFolder, async (job, token) =>
        {
            var files = new List<(Explorer.VaultFsItem Item, string Local)>();
            var folders = new List<string>();
            // Every path this save writes to (as Windows compares them): none is given out twice.
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            async Task Collect(Explorer.VaultFsItem item, string local, int depth)
            {
                token.ThrowIfCancellationRequested();
                if (!item.IsDirectory) { taken.Add(local); files.Add((item, local)); return; }
                if (depth >= CryptDrive.Vault.DriveNameCodec.MaxDepth) { taken.Add(local); folders.Add(local); return; }
                IReadOnlyList<Explorer.VaultFsItem> children;
                try { children = await fileSystem.ListAsync(item.Path, token); }
                catch (DirectoryNotFoundException error) when (depth > 0)
                {
                    Console.Error.WriteLine($"Skipping unresolvable folder during SaveToPc: {Windows.AppLog.Describe(error)}");
                    return;
                }
                taken.Add(local);
                folders.Add(local);
                foreach (var child in children)
                    // (two names of a vault folder that differ by case only are one name on this PC: the second gets " (2)")
                    if (CryptDrive.Vault.DriveNameCodec.IsSafeName(child.Name)) await Collect(child, FreeLocalName(local, child.Name, taken, child.IsDirectory), depth + 1);
            }
            var saved = new List<(string Local, bool IsDirectory)>();
            foreach (var item in items)
            {
                if (!CryptDrive.Vault.DriveNameCodec.IsSafeName(item.Name)) continue;
                // (the names this save has given out count as taken too: two items of one name, from different folders
                // of the vault, are two files here, never one refused or one folder holding both)
                var local = FreeLocalName(localFolder, item.Name, taken, item.IsDirectory);
                saved.Add((local, item.IsDirectory));
                await Collect(item, local, 0);
            }
            var requiredBytes = 0L;
            foreach (var file in files)
                requiredBytes = SaturatingAdd(requiredBytes, file.Item.Size);
            if (requiredBytes > 0 && FreeSpaceChecks.TryGetAvailableFreeSpace(localFolder) is { } free && requiredBytes > free)
                throw new IOException(Loc.F("保存先のドライブの空き容量が不足しています（必要: {0}、空き: {1}）。", FileSizes.Short(requiredBytes), FileSizes.Short(free)));
            var total = Math.Max(1L, requiredBytes);
            long done = 0;
            var filesDone = 0;
            var estimate = new TransferEstimate();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var pausedAtStart = job.PausedTime;
            var seenResumes = job.ResumeCount;
            var lastReport = DateTime.MinValue;
            foreach (var folder in folders)
            {
                await job.WaitIfPausedAsync(token);
                Directory.CreateDirectory(folder);
            }
            foreach (var (item, local) in files)
            {
                await job.WaitIfPausedAsync(token);
                var before = done;
                long written = 0;
                Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                // Written under a temporary name of its own first (never a file that is there already): a save called off
                // or failed leaves no half file.
                var partial = PartialPath(local);
                var made = false;
                try
                {
                    var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
                    made = true;
                    long expected;
                    await using (output)
                    // (the version listed, contract C: another one there now is no save of what was chosen)
                    await using (var input = await fileSystem.OpenReadAsync(item.Path, item.Version, token))
                    {
                        // (the file as it was opened: one revision of it, of this length)
                        expected = input.Length;
                        var buffer = new byte[1 << 20];
                        try
                        {
                            while (true)
                            {
                                // (paused: waits here, between two chunks, until resumed or called off)
                                await job.WaitIfPausedAsync(token);
                                var read = await input.ReadAsync(buffer, token);
                                if (read == 0) break;
                                await output.WriteAsync(buffer.AsMemory(0, read), token);
                                done = SaturatingAdd(done, read);
                                written = SaturatingAdd(written, read);
                                if (done > total) total = done;
                                if (DateTime.UtcNow - lastReport < TimeSpan.FromMilliseconds(200)) continue;
                                lastReport = DateTime.UtcNow;
                                var activeElapsed = clock.Elapsed - (job.PausedTime - pausedAtStart);
                                if (job.ResumeCount != seenResumes)
                                {
                                    seenResumes = job.ResumeCount;
                                    estimate.ResetWindow(activeElapsed, done);
                                }
                                else
                                {
                                    estimate.Sample(activeElapsed, done);
                                }
                                Report(job, new TransferProgress(item.Name, done, total, estimate.BytesPerSecond, estimate.Remaining(done >= total ? 0L : total - done), filesDone, files.Count), Loc.T("PCへ保存中"));
                            }
                        }
                        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); }
                    }
                    // Checked before the file takes its name, in every build: what was written is the whole of the one
                    // revision that was opened. A file that ended early is never left on this PC as if it were complete.
                    if (written != expected) throw new CryptDrive.Vault.StorageFileChangedException(item.Path);
                    File.Move(partial, local, overwrite: false);
                    if (CryptDrive.Vault.VaultStorage.TryNormalizeFileTimeUtc(item.ModifiedUtc) is { } modifiedUtc)
                    {
                        try { File.SetLastWriteTimeUtc(local, modifiedUtc); }
                        catch (Exception error) when (error is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
                        {
                            // FAT32/exFAT reject timestamps outside 1980..2107; keep the saved file without failing.
                            Console.Error.WriteLine($"Could not set timestamp on saved file: {Windows.AppLog.Describe(error)}");
                        }
                    }
                }
                finally
                {
                    if (made && File.Exists(partial))
                    {
                        try { File.Delete(partial); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            Console.Error.WriteLine($"Could not delete partial download file: {Windows.AppLog.Describe(error)}");
                        }
                    }
                }
                var fileAdvance = Math.Max(Math.Max(0L, item.Size), written);
                done = Math.Max(done, SaturatingAdd(before, fileAdvance));
                if (done > total) total = done;
                filesDone++;
                var postElapsed = clock.Elapsed - (job.PausedTime - pausedAtStart);
                if (job.ResumeCount != seenResumes)
                {
                    seenResumes = job.ResumeCount;
                    estimate.ResetWindow(postElapsed, done);
                }
                else
                {
                    estimate.Sample(postElapsed, done);
                }
                Report(job, new TransferProgress(item.Name, done, total, estimate.BytesPerSecond, estimate.Remaining(done >= total ? 0L : total - done), filesDone, files.Count), Loc.T("PCへ保存中"));
            }
            foreach (var (local, isDirectory) in saved) job.Made(local, isDirectory);
            Report(job, 100, Loc.F("{0} に保存しました", localFolder));
        }, fileSystem.FsId)
        {
            Kind = TransferKind.Download, Owned = owned,
            NotifiedTitle = Loc.F("{0} をPCへ保存", ItemCount(items.Count)),
            IconName = items.Count == 1 ? items[0].Name : "", IconIsDirectory = items.Count != 1 || items[0].IsDirectory
        });
    }

    /// <summary>
    /// Moves or copies items inside a vault (<see cref="TransferKind.Move"/> or <see cref="TransferKind.Copy"/>: CryptDrive's
    /// explorer's paste and drags), one item after the other, as Windows Explorer's copy window shows them: the item being
    /// moved (<see cref="TransferProgress.CurrentFile"/>), the items done and in all, and the time left from the pace so
    /// far. The job can be paused between two items (⏸) and called off (✕). It does not wait behind the uploads
    /// (<see cref="TransferJob.Queued"/>). An item that fails does not stop the others: what failed ("名前: why") is
    /// given to <paramref name="failed"/> on the UI thread once the job is over (not called when nothing failed).
    /// </summary>
    public TransferJob VaultItems(TransferKind kind, string vaultId, string destination, IReadOnlyList<VaultItemStep> steps, Action<IReadOnlyList<string>>? failed = null)
    {
        if (kind is not (TransferKind.Move or TransferKind.Copy)) throw new ArgumentOutOfRangeException(nameof(kind));
        var title = steps.Count == 1 ? steps[0].Name : Loc.F("{0} 個の項目", steps.Count);
        var job = new TransferJob(kind == TransferKind.Move ? Loc.F("{0} を移動", title) : Loc.F("{0} をコピー", title), destination, async (job, token) =>
        {
            var failures = new List<string>();
            var estimate = new TransferEstimate();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var pausedAtStart = job.PausedTime;
            var seenResumes = job.ResumeCount;
            var done = 0;
            var doing = kind == TransferKind.Move ? Loc.T("移動中") : Loc.T("コピー中");
            void Progress(string? current)
            {
                // (the items carry the bar and the time left: a move or copy on the cloud's side has no bytes to count)
                var activeElapsed = clock.Elapsed - (job.PausedTime - pausedAtStart);
                if (job.ResumeCount != seenResumes)
                {
                    seenResumes = job.ResumeCount;
                    estimate.ResetWindow(activeElapsed, done);
                }
                else
                {
                    estimate.Sample(activeElapsed, done);
                }
                Ui(() =>
                {
                    job.Progress = new TransferProgress(current, 0, 0, 0, done == 0 ? null : estimate.Remaining(steps.Count - done), done, steps.Count);
                    job.Percent = steps.Count == 0 ? 0 : done * 95.0 / steps.Count;
                    job.Detail = current is null ? doing : $"{current}  ·  {doing}  ·  {done} / {steps.Count}";
                });
            }
            foreach (var step in steps)
            {
                await job.WaitIfPausedAsync(token);
                token.ThrowIfCancellationRequested();
                Progress(step.Name);
                try
                {
                    await step.Run(token);
                    var made = step.MadePath is { } madePath ? madePath() : Combine(destination, step.Name);
                    if (made is not null) job.Made(made, step.IsDirectory);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                // (a request that got no answer in time is this item's failure, like any other; the next items go on)
                catch (Exception error) when (error is not ObjectDisposedException) { failures.Add($"{step.Name}: {(error is OperationCanceledException timeout ? Cancellation.AsFailure(timeout).Message : error.Message)}"); }
                done++;
            }
            Progress(null);
            job.FailedItems = failures.Count;
            if (failures.Count > 0 && failed is not null && !_dispatcher.HasShutdownStarted) _ = _dispatcher.BeginInvoke(() => failed(failures));
            // Nothing of it was done: the job failed (it is not "完了" at 100% with a list of failures beside it).
            if (steps.Count > 0 && failures.Count == steps.Count) throw new IOException(failures[0]);
            Report(job, 100, kind == TransferKind.Move ? Loc.T("移動しました") : Loc.T("コピーしました"));
        }, vaultId)
        {
            Kind = kind, Queued = false,
            NotifiedTitle = kind == TransferKind.Move ? Loc.F("{0} を移動", ItemCount(steps.Count)) : Loc.F("{0} をコピー", ItemCount(steps.Count)),
            IconName = steps.Count == 1 ? steps[0].Name : "", IconIsDirectory = steps.Count != 1 || steps[0].IsDirectory
        };
        return Enqueue(job);
    }

    /// <summary>
    /// The temporary name a file is saved under before it takes its own: hidden-looking, unique and short
    /// (".cryptdrive-part-1a2b3c4d5e6f" beside it), so it is never a file that was there already. Nothing of the
    /// file's own name is in it: a name near Windows' limit of 255 characters is saved like any other.
    /// </summary>
    internal static string PartialPath(string local) =>
        Path.Combine(Path.GetDirectoryName(local)!, $".plaindrive-part-{Guid.NewGuid().ToString("N")[..12]}");

    /// <summary>
    /// A name in <paramref name="folder"/> of this PC that is not taken (by what is there, nor by a path in
    /// <paramref name="taken"/>, what the same save has given out before): the name itself, or "name (2).ext" and on
    /// ("name (2)" for a folder so dotted folder names like "v1.0" become "v1.0 (2)").
    /// </summary>
    internal static string FreeLocalName(string folder, string name, ISet<string>? taken = null, bool isDirectory = false)
    {
        bool Free(string candidate) => !File.Exists(candidate) && !Directory.Exists(candidate) && taken?.Contains(candidate) != true;
        var initial = name.Length <= CryptDrive.Vault.DriveNameCodec.MaxWindowsNameLength
            ? name
            : CryptDrive.Vault.DriveNameCodec.AppendSuffixBeforeExtension(name, "", isDirectory);
        var path = Path.Combine(folder, initial);
        if (Free(path)) return path;
        for (var index = 2; ; index++)
        {
            var candidateName = CryptDrive.Vault.DriveNameCodec.AppendSuffixBeforeExtension(name, $" ({index})", isDirectory);
            path = Path.Combine(folder, candidateName);
            if (Free(path)) return path;
        }
    }

    /// <summary>How many items, in words ("1 item", "3 items"): what a notification says of a job instead of its items' names.</summary>
    internal static string ItemCount(int count) => count == 1 ? Loc.T("1 個の項目") : Loc.F("{0} 個の項目", count);

    private static string Combine(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;

    /// <summary>
    /// A file to upload, read through <see cref="PausingStream"/>: the upload waits between two chunks while its job is
    /// paused. Everything else is the file's own.
    /// </summary>
    internal sealed class PausableSource(Explorer.ITransferSource inner, TransferJob job, CancellationToken token) : Explorer.ITransferSource
    {
        public string Name => inner.Name;
        public bool IsDirectory => inner.IsDirectory;
        public long Length => inner.Length;
        public DateTime? ModifiedUtc => inner.ModifiedUtc;
        public string? LocalPath => inner.LocalPath;
        public Explorer.OpenedSource? Opened => inner.Opened;
        public async Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => new PausingStream(await inner.OpenReadAsync(cancellationToken), job, token);
        public Task<IReadOnlyList<Explorer.ITransferSource>> ChildrenAsync(CancellationToken cancellationToken) => inner.ChildrenAsync(cancellationToken);
    }

    /// <summary>A stream read for a transfer that waits before each read while the job is paused (and throws once it is called off).</summary>
    internal sealed class PausingStream(Stream inner, TransferJob job, CancellationToken token) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            job.WaitIfPaused(token);
            return inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.CanBeCanceled && cancellationToken != token)
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
                await job.WaitIfPausedAsync(both.Token);
            }
            else await job.WaitIfPausedAsync(token);
            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }

    /// <summary>
    /// What a transfer tells the window while it runs (its progress, its state): handed to the window's thread and not
    /// waited for. A transfer never stands still because the window's thread is busy (a dialog open, a drag under way),
    /// and nothing is handed to a window's thread that is closing.
    /// </summary>
    private void Ui(Action action)
    {
        if (_dispatcher.CheckAccess()) { action(); return; }
        if (_dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(action);
    }

    /// <summary>
    /// What must be done on the window's thread before a job is said to have ended (its last state, its line in the
    /// activity list): waited for without holding a thread, after everything handed over before it. Returns false when
    /// the dispatcher is shutting down so UI-thread-only callbacks never run off-thread (C-04).
    /// </summary>
    private async Task<bool> UiAsync(Action action)
    {
        if (_dispatcher.CheckAccess()) { action(); return true; }
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return false;
        try { await _dispatcher.InvokeAsync(action); return true; }
        catch (TaskCanceledException) when (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) { return false; }
    }
}

/// <summary>Sizes as Explorer shows them: whole KB, rounding up; GB from 10 GB.</summary>
public static class FileSizes
{
    /// <summary>A file's size as File Explorer's "サイズ" column shows it: whole KB (rounded up) below 10 GB.</summary>
    public static string Format(long bytes)
    {
        if (bytes < 1024L * 1024 * 1024 * 10) return $"{Math.Max(bytes == 0 ? 0 : 1, (bytes + 1023) / 1024):N0} KB";
        return $"{bytes / (1024.0 * 1024 * 1024):N1} GB";
    }

    /// <summary>
    /// An amount moving or left to move, as Windows' copy dialog says it: three figures in the largest unit that keeps
    /// them under 1000 ("500 B", "12.5 KB", "734 MB", "1.18 GB"). Short enough for the notification area's lines.
    /// </summary>
    public static string Short(long bytes)
    {
        if (bytes < 1000) return $"{Math.Max(0, bytes)} B";
        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        var value = bytes / 1024.0;
        var unit = 0;
        while (value >= 999.5 && unit < units.Length - 1) { value /= 1024; unit++; }
        var figures = value < 9.995 ? value.ToString("N2") : value < 99.95 ? value.ToString("N1") : value.ToString("N0");
        return $"{figures} {units[unit]}";
    }
}
