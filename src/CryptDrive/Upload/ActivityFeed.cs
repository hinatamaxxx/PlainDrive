namespace CryptDrive.Upload;

/// <summary>What one line of the notification-area flyout's "最近のアクティビティ" is about.</summary>
public enum ActivityKind
{
    // ---- moving now (the transfer queue's jobs, the Explorer folders' uploads and downloads, the mirrors)
    /// <summary>A file sent into a vault: CryptDrive's explorer's upload, or a file put into a vault's Explorer folder.</summary>
    Uploading,
    /// <summary>A transfer waiting its turn behind another.</summary>
    Waiting,
    /// <summary>A transfer paused in the transfer window (⏸).</summary>
    Paused,
    /// <summary>Windows Explorer fetching a file of a vault's folder (hydration).</summary>
    Downloading,
    /// <summary>"PCへ保存…" (decrypting out of a vault into a folder of this PC).</summary>
    SavingToPc,
    /// <summary>A move inside a vault (CryptDrive's explorer's cut and paste, or a drag).</summary>
    Moving,
    /// <summary>A copy inside a vault.</summary>
    Copying,
    /// <summary>Deleting items inside a vault.</summary>
    Deleting,

    // ---- what finished (ActivityLog's records)
    Uploaded,
    Downloaded,
    SavedToPc,
    Moved,
    Copied,
    Renamed,
    Deleted,
    Failed,
    Canceled
}

/// <summary>
/// What finished, as <see cref="ActivityLog"/> keeps it (in memory only, never on disk): the vault
/// (<paramref name="VaultId"/>, "" for none), what happened, the item's name and where it is now
/// (<paramref name="Path"/>: a vault path, '/' separated, or a path of this PC when <see cref="OnPc"/>), whether it is a
/// folder, the folder it is in (<paramref name="Folder"/>: what the line's "… に" names), when, the name it had before
/// (a rename), the error (a failure), and how many items beside it a batch summary stands for
/// (<paramref name="ExtraCount"/>: then <paramref name="Path"/> is the folder they went to).
/// </summary>
public sealed record ActivityRecord(
    string VaultId, ActivityKind Kind, string ItemName, string Path, bool IsDirectory, string Folder, DateTime Timestamp,
    string? OldName = null, string? ErrorMessage = null, int ExtraCount = 0)
{
    /// <summary>Tells the record apart from the others (the flyout keeps its line by it).</summary>
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>Whether <see cref="Path"/> and <see cref="Folder"/> are paths of this PC ("PCへ保存…"), not of the vault.</summary>
    public bool OnPc { get; init; }

    /// <summary>Whether the record stands for several items (more than <see cref="ActivityLog.BatchLimit"/> at once).</summary>
    public bool IsSummary => ExtraCount > 0;

    /// <summary>The line's title: the item's name, or "name ほか n 個の項目" for a batch.</summary>
    public string Title => IsSummary ? Loc.F("{0} ほか {1} 個の項目", ItemName, ExtraCount) : ItemName;

    /// <summary>Whether a click on the line opens what it names (and the line shows 📁 under the pointer).</summary>
    public bool IsOpenable => Kind is ActivityKind.Uploaded or ActivityKind.Downloaded or ActivityKind.SavedToPc or ActivityKind.Moved
        or ActivityKind.Copied or ActivityKind.Renamed;

    /// <summary>Whether the line opens what it names as a folder (a folder, or a batch's folder) rather than a file in its program.</summary>
    public bool OpensFolder => IsDirectory || IsSummary;
}

/// <summary>
/// The notification-area flyout's history of what finished, as OneDrive's "最近のアクティビティ": the uploads, saves to
/// this PC, moves, copies, renames and deletions made in CryptDrive's explorer (through the transfer queue), and those
/// made in the vaults' Windows Explorer folders (through <see cref="Windows.CloudFilesProvider"/>), with the transfers
/// that failed or were called off. Newest first, at most <see cref="Capacity"/>. In memory only: nothing is written to
/// disk, and a vault's records go the moment it is locked (<see cref="Purge"/>); records of a vault that is not open are
/// not taken (<see cref="Accepts"/>). Thread-safe.
/// </summary>
public sealed class ActivityLog
{
    /// <summary>How many records are kept (the most recent).</summary>
    public const int Capacity = 30;

    /// <summary>Up to this many items done at once each get a line; more are summed up in one ("a.jpg ほか 11 個の項目").</summary>
    public const int BatchLimit = 5;

    /// <summary>A file fetched again within this time is the same download (Windows reads a file in parts, programs stream it).</summary>
    public static readonly TimeSpan DedupWindow = TimeSpan.FromSeconds(10);

    /// <summary>
    /// CryptDrive's own log (the transfer queue and the Explorer folders write to it): it takes records only for vaults
    /// whose key is in memory (unlocked), so a locked vault's names never come back.
    /// </summary>
    public static ActivityLog Shared { get; } = new() { Accepts = vaultId => vaultId.Length == 0 || NativeUnlock.HasKeyInMemory(vaultId) };

    private readonly object _gate = new();
    private readonly List<ActivityRecord> _records = [];

    /// <summary>The time records are stamped with (the tests set their own).</summary>
    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;

    /// <summary>Whether a vault's records are taken now (null: every vault's). A record of a vault it refuses is dropped.</summary>
    public Func<string, bool>? Accepts { get; init; }

    /// <summary>A record was added or records went (raised on the thread that changed them).</summary>
    public event Action? Changed;

    /// <summary>The records, newest first.</summary>
    public IReadOnlyList<ActivityRecord> Snapshot()
    {
        lock (_gate) return _records.ToArray();
    }

    public DateTime Now => Clock();

    /// <summary>Adds a record at the top (the oldest beyond <see cref="Capacity"/> go).</summary>
    public void Add(ActivityRecord record) => AddRange([record]);

    private void AddRange(IReadOnlyList<ActivityRecord> records, Func<ActivityRecord, bool>? replaces = null)
    {
        if (records.Count == 0) return;
        lock (_gate)
        {
            if (Accepts is { } accepts && !accepts(records[0].VaultId)) return;
            if (replaces is not null) _records.RemoveAll(record => replaces(record));
            _records.InsertRange(0, records);
            if (_records.Count > Capacity) _records.RemoveRange(Capacity, _records.Count - Capacity);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Items done at once by one operation (<paramref name="items"/>: each item's path and whether it is a folder), in
    /// <paramref name="folder"/>: up to <see cref="BatchLimit"/> each get a record of their own; more are one summary
    /// record (the first item's name, "ほか n 個の項目", opening <paramref name="folder"/>), so one large drop does not
    /// push everything else out.
    /// </summary>
    public void AddItems(string vaultId, ActivityKind kind, string folder, IReadOnlyList<(string Path, bool IsDirectory)> items, bool onPc = false)
    {
        if (items.Count == 0) return;
        var now = Now;
        if (items.Count <= BatchLimit)
        {
            AddRange(items.Select(item => new ActivityRecord(vaultId, kind, NameOf(item.Path, onPc), item.Path, item.IsDirectory, folder, now) { OnPc = onPc }).ToList());
            return;
        }
        var first = items[0];
        Add(new ActivityRecord(vaultId, kind, NameOf(first.Path, onPc), folder, first.IsDirectory, folder, now, ExtraCount: items.Count - 1) { OnPc = onPc });
    }

    /// <summary>
    /// A file of a vault's Explorer folder fetched (hydrated) to its end. Fetched again within <see cref="DedupWindow"/>
    /// of the last time (Windows reads a file in parts; a player streams it), it stays one line, stamped anew.
    /// </summary>
    public void AddDownloaded(string vaultId, string path)
    {
        var now = Now;
        var record = new ActivityRecord(vaultId, ActivityKind.Downloaded, NameOf(path, false), path, false, ParentOf(path), now);
        AddRange([record], existing => existing.Kind == ActivityKind.Downloaded && existing.VaultId == vaultId
                                       && existing.Path == path && now - existing.Timestamp < DedupWindow);
    }

    /// <summary>
    /// An item deleted. Windows deletes a folder's items one by one before the folder: the lines of what was inside a
    /// folder deleted within <see cref="DedupWindow"/> become the folder's one line (and an item of a folder whose
    /// deletion is there already adds none).
    /// </summary>
    public void AddDeleted(string vaultId, string path, bool isDirectory)
    {
        var now = Now;
        lock (_gate)
        {
            if (Accepts is { } accepts && !accepts(vaultId)) return;
            if (_records.Any(existing => existing.Kind == ActivityKind.Deleted && existing.VaultId == vaultId && existing.IsDirectory && !existing.IsSummary
                                         && path.StartsWith(existing.Path + "/", StringComparison.Ordinal) && now - existing.Timestamp < DedupWindow))
                return;
            if (isDirectory)
                _records.RemoveAll(existing => existing.Kind == ActivityKind.Deleted && existing.VaultId == vaultId
                                               && existing.Path.StartsWith(path + "/", StringComparison.Ordinal) && now - existing.Timestamp < DedupWindow);
            _records.Insert(0, new ActivityRecord(vaultId, ActivityKind.Deleted, NameOf(path, false), path, isDirectory, ParentOf(path), now));
            if (_records.Count > Capacity) _records.RemoveRange(Capacity, _records.Count - Capacity);
        }
        Changed?.Invoke();
    }

    /// <summary>Takes away the failure lines of a path (it went through after all).</summary>
    public void RemoveFailures(string vaultId, string path) =>
        RemoveWhere(record => record.Kind == ActivityKind.Failed && record.VaultId == vaultId && record.Path == path);

    /// <summary>Forgets every record of a vault at once (it is being locked, or was taken off the list).</summary>
    public void Purge(string vaultId) => RemoveWhere(record => record.VaultId == vaultId);

    /// <summary>Forgets the records of every vault <paramref name="keep"/> refuses (those locked or no longer listed).</summary>
    public void PurgeExcept(Func<string, bool> keep) => RemoveWhere(record => record.VaultId.Length > 0 && !keep(record.VaultId));

    public void Clear() => RemoveWhere(_ => true);

    private void RemoveWhere(Predicate<ActivityRecord> which)
    {
        int removed;
        lock (_gate) removed = _records.RemoveAll(which);
        if (removed > 0) Changed?.Invoke();
    }

    /// <summary>The name of an item (a vault path's last part, or a file of this PC's name).</summary>
    public static string NameOf(string path, bool onPc)
    {
        if (onPc) return System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 ? trimmed : trimmed[(slash + 1)..];
    }

    /// <summary>The folder a vault path is in ("" for the vault's root).</summary>
    public static string ParentOf(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 ? "" : trimmed[..slash];
    }
}

/// <summary>
/// One line of the activity list: what (<paramref name="Title"/>), where and how far (<paramref name="Detail"/>), and the
/// progress bar's percent (null: no bar; <see cref="Indeterminate"/>: a moving bar). <paramref name="Job"/> is the
/// transfer it shows (a line moving now); <paramref name="Record"/> what finished (from <see cref="ActivityLog"/>).
/// <paramref name="IconName"/> is the item whose Windows icon the line shows (null: a Fluent glyph for what it is).
/// </summary>
public sealed record ActivityEntry(string Key, ActivityKind Kind, string Title, string Detail, double? Percent, TransferJob? Job = null, ActivityRecord? Record = null,
    string? IconName = null, bool IconIsDirectory = false)
{
    public const double Indeterminate = -1;

    public bool IsActive => Kind is ActivityKind.Uploading or ActivityKind.Waiting or ActivityKind.Paused or ActivityKind.Downloading
        or ActivityKind.SavingToPc or ActivityKind.Moving or ActivityKind.Copying or ActivityKind.Deleting;

    /// <summary>A finished line that opens what it names (and shows 📁 under the pointer).</summary>
    public bool IsOpenable => Record?.IsOpenable == true;
}

/// <summary>
/// The notification-area flyout's activity list, as OneDrive's: what is moving now first (the transfers, by what they
/// do; the files Windows Explorer sends and fetches), then what finished (<see cref="ActivityLog"/>),
/// newest first. Vaults <c>visible</c> refuses (locked, or no longer listed) show nothing at all.
/// </summary>
public static class ActivityFeed
{
    public static IReadOnlyList<ActivityEntry> Build(IEnumerable<TransferJob> jobs, TransferActivity activity,
        IEnumerable<ActivityRecord> records, Func<string, string?> vaultName, Func<string, bool> visible, DateTime now)
    {
        bool Shown(string vaultId) => vaultId.Length == 0 || visible(vaultId);
        var active = jobs.Where(job => job.IsActive && Shown(job.VaultId)).ToList();
        var entries = new List<ActivityEntry>();
        foreach (var job in active.Where(job => job.State == TransferState.Running).Concat(active.Where(job => job.State == TransferState.Waiting)))
        {
            var where = Where(job, vaultName);
            // (the item's own Windows icon, as for what finished: the one file or folder the job is about, else a folder)
            if (job.IsPaused) entries.Add(new($"job:{job.Id}", ActivityKind.Paused, job.Title, Loc.F("{0}  ·  一時停止中", where), job.Percent, job, IconName: job.IconName, IconIsDirectory: job.IconIsDirectory));
            else if (job.State == TransferState.Waiting) entries.Add(new($"job:{job.Id}", ActivityKind.Waiting, job.Title, Loc.F("{0}  ·  待機中", where), 0, job, IconName: job.IconName, IconIsDirectory: job.IconIsDirectory));
            else entries.Add(new($"job:{job.Id}", RunningKind(job), job.Title, RunningDetail(job, where), job.Percent, job, IconName: job.IconName, IconIsDirectory: job.IconIsDirectory));
        }
        if (activity.ExplorerUploads > 0)
            entries.Add(new("explorer-uploads", ActivityKind.Uploading,
                activity.CurrentExplorerUpload is { Length: > 0 } sending ? ActivityLog.NameOf(sending, false) : Loc.T("ファイルをアップロードしています"),
                Loc.F("Google ドライブへアップロード中  ·  {0} 件", activity.ExplorerUploads), ActivityEntry.Indeterminate,
                // (a file whose name is not known yet: Windows' plain file icon)
                IconName: activity.CurrentExplorerUpload is { Length: > 0 } uploading ? ActivityLog.NameOf(uploading, false) : UnnamedFile));
        if (activity.Downloads > 0)
            entries.Add(new("downloads", ActivityKind.Downloading,
                activity.CurrentDownload is { Length: > 0 } current ? Path.GetFileName(current.TrimEnd('\\', '/')) : Loc.T("ファイルをダウンロードしています"),
                Loc.F("エクスプローラーへダウンロード中  ·  {0} 件{1}", activity.Downloads, (activity.DownloadBytesPerSecond > 0 ? $"  ·  {TransferActivity.FormatSpeed(activity.DownloadBytesPerSecond)}" : "")),
                ActivityEntry.Indeterminate,
                IconName: activity.CurrentDownload is { Length: > 0 } fetching ? Path.GetFileName(fetching.TrimEnd('\\', '/')) : UnnamedFile));
        foreach (var record in records.Where(record => Shown(record.VaultId)).OrderByDescending(record => record.Timestamp).Take(ActivityLog.Capacity))
            entries.Add(new($"record:{record.Id}", record.Kind, record.Title, Subtitle(record, vaultName, now), null, Record: record,
                // (a failure or a transfer called off names the transfer, not an item: a glyph)
                IconName: record.Kind is ActivityKind.Failed or ActivityKind.Canceled ? null : record.ItemName, IconIsDirectory: record.IsDirectory));
        return entries;
    }

    /// <summary>The icon name of a file not named yet (no extension: Windows' plain file icon).</summary>
    internal const string UnnamedFile = "file";

    private static ActivityKind RunningKind(TransferJob job) => job.Kind switch
    {
        TransferKind.Download => job.HasOpenWhenDoneOption ? ActivityKind.Downloading : ActivityKind.SavingToPc,
        TransferKind.Move => ActivityKind.Moving,
        TransferKind.Copy => ActivityKind.Copying,
        TransferKind.Delete => ActivityKind.Deleting,
        _ => ActivityKind.Uploading
    };

    /// <summary>The line under a finished item's name: what happened, where, and how long ago (worked out anew each time the flyout is drawn).</summary>
    public static string Subtitle(ActivityRecord record, Func<string, string?> vaultName, DateTime now)
    {
        var ago = Ago(now - record.Timestamp);
        var place = PlaceLabel(record, vaultName);
        return record.Kind switch
        {
            ActivityKind.Uploaded => Loc.F("「{0}」にアップロードしました  ·  {1}", place, ago),
            ActivityKind.Downloaded => Loc.F("「{0}」からダウンロードしました  ·  {1}", place, ago),
            ActivityKind.SavedToPc => Loc.F("「{0}」に保存しました  ·  {1}", place, ago),
            ActivityKind.Moved => Loc.F("「{0}」に移動しました  ·  {1}", place, ago),
            ActivityKind.Copied => Loc.F("「{0}」にコピーしました  ·  {1}", place, ago),
            ActivityKind.Renamed => Loc.F("「{0}」から名前を変更しました  ·  {1}", record.OldName ?? "", ago),
            ActivityKind.Deleted => Loc.F("「{0}」から削除しました  ·  {1}", place, ago),
            ActivityKind.Failed => Loc.F("できませんでした（{0}）：{1}", ago, record.ErrorMessage ?? ""),
            ActivityKind.Canceled => Loc.F("{0}  ·  中止しました  ·  {1}", place, ago),
            _ => ago
        };
    }

    /// <summary>
    /// The place a finished line names: the folder of this PC's name (a save), the vault's name for its root, or the
    /// folder's name inside it.
    /// </summary>
    public static string PlaceLabel(ActivityRecord record, Func<string, string?> vaultName)
    {
        if (record.OnPc) return FolderName(record.Folder);
        var folder = record.Folder.Trim('/');
        return folder.Length > 0 ? ActivityLog.NameOf(folder, false) : vaultName(record.VaultId) ?? "";
    }

    /// <summary>Where a job goes, as shown: "保管庫 / フォルダー" (the vault's name alone for its root), or the folder of this PC a save goes to.</summary>
    public static string Where(TransferJob job, Func<string, string?> vaultName)
    {
        if (job.Kind == TransferKind.Download && !job.HasOpenWhenDoneOption) return job.Destination;
        var name = vaultName(job.VaultId);
        return name is null ? job.Destination : job.Destination.Length == 0 ? name : $"{name} / {job.Destination}";
    }

    private static string RunningDetail(TransferJob job, string where)
    {
        if (job.Progress is not { } progress) return job.Detail == TransferJob.PreparingText ? Loc.F("{0}  ·  準備中…", where) : $"{where}  ·  {job.Detail}";
        // (a move or copy inside a vault counts items: nothing is sent, there are no bytes)
        if (progress.BytesTotal <= 0) return Loc.F("{0}  ·  {1} / {2} 個の項目", where, progress.ItemsDone, progress.ItemsTotal);
        // (the figures first: the flyout's line is narrow, and what is done and how fast is what a moving line is for;
        // the place, at the end, may give way to "…" and is whole in the line's tooltip)
        var text = $"{FileSizes.Short(progress.BytesDone)} / {FileSizes.Short(progress.BytesTotal)}";
        if (progress.BytesPerSecond > 0) text += $"  ·  {TransferActivity.FormatSpeed(progress.BytesPerSecond)}";
        return $"{text}  ·  {where}";
    }

    private static string FolderName(string folder) => Path.GetFileName(folder.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : folder;

    /// <summary>How long ago, as a short Japanese phrase ("たった今", "5 分前", "2 時間前", "3 日前").</summary>
    public static string Ago(TimeSpan elapsed) => elapsed switch
    {
        { TotalMinutes: < 1 } => Loc.T("たった今"),
        { TotalHours: < 1 } => Loc.F("{0} 分前", (int)elapsed.TotalMinutes),
        { TotalDays: < 1 } => Loc.F("{0} 時間前", (int)elapsed.TotalHours),
        _ => Loc.F("{0} 日前", (int)elapsed.TotalDays)
    };

    /// <summary>The flyout's line under "CryptDrive": what is moving now, or that everything is up to date.</summary>
    public static string Status(TransferActivity activity, bool signedIn, int problems)
    {
        if (!signedIn) return Loc.T("Google にログインしていません");
        if (activity.IsBusy) return activity.BriefSummary;
        if (problems > 0) return Loc.T("確認が必要な項目があります");
        return Loc.T("すべて最新の状態");
    }
}
