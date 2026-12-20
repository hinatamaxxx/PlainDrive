#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Windows.Controls;
using System.Windows.Threading;
using CryptDrive.Crypto;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The notification-area flyout's "最近のアクティビティ": what is moving comes first (by what it does), what finished
/// follows newest first (<see cref="ActivityLog"/>: the uploads, downloads, saves, moves, copies, renames, deletions,
/// failures and transfers called off, each with its own line under the name), a large batch is one line, nothing of a
/// locked vault stays, and the transfer queue keeps only its last finished jobs.
/// </summary>
public sealed class ActivityFeedTests
{
    private static readonly TransferActivity Idle = new(0, 0, null, 0, 0, null);
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0);

    private static TransferJob Job(string title, TransferState state, string vault = "v", TransferKind kind = TransferKind.Upload, string destination = "文書")
    {
        var job = new TransferJob(title, destination, (_, _) => Task.CompletedTask, vault) { Kind = kind };
        if (state != TransferState.Waiting) job.State = state;
        return job;
    }

    /// <summary>A log of the test's own, on a clock the test moves.</summary>
    private sealed class Clock
    {
        public DateTime Now = Noon;
        public ActivityLog Log() => new() { Clock = () => Now };
    }

    private static string? VaultName(string id) => id == "v" ? "保管庫" : null;

    private static IReadOnlyList<ActivityEntry> Feed(ActivityLog log, DateTime now, IEnumerable<TransferJob>? jobs = null, Func<string, bool>? visible = null) =>
        ActivityFeed.Build(jobs ?? [], Idle, log.Snapshot(), VaultName, visible ?? (_ => true), now);

    [Fact]
    public void OnlyTheLastFinishedJobsAreKeptAndActiveOnesAlwaysStay()
    {
        var jobs = new List<TransferJob>();
        var running = Job("送っている", TransferState.Running);
        var waiting = Job("待っている", TransferState.Waiting);
        jobs.Add(running);
        jobs.Add(waiting);
        var finished = Enumerable.Range(0, TransferQueue.KeptFinished + 5).Select(index =>
        {
            var job = Job($"終わった {index}", index % 3 == 0 ? TransferState.Failed : TransferState.Completed);
            Thread.Sleep(1);
            return job;
        }).ToList();
        jobs.AddRange(finished);

        TransferQueue.TrimFinished(jobs);

        Assert.Contains(running, jobs);
        Assert.Contains(waiting, jobs);
        Assert.Equal(TransferQueue.KeptFinished, jobs.Count(job => !job.IsActive));
        // The ones that ended last stay; the five oldest went.
        Assert.All(finished.Take(5), job => Assert.DoesNotContain(job, jobs));
        Assert.All(finished.Skip(5), job => Assert.Contains(job, jobs));
    }

    [Fact]
    public void AJobKnowsWhenItEnded()
    {
        var job = Job("x", TransferState.Running);
        Assert.Null(job.FinishedAt);
        job.State = TransferState.Completed;
        Assert.NotNull(job.FinishedAt);
        Assert.False(job.IsActive);
    }

    [Fact]
    public void NothingMovingAndNothingFinishedIsAnEmptyList()
    {
        Assert.Empty(ActivityFeed.Build([], Idle, [], VaultName, _ => true, DateTime.Now));
        Assert.Equal("すべて最新の状態", ActivityFeed.Status(Idle, signedIn: true, problems: 0));
        Assert.Equal("Google にログインしていません", ActivityFeed.Status(Idle, signedIn: false, problems: 0));
    }

    /// <summary>
    /// What moves comes first, each by what it does (an upload, a save to this PC, a move, a copy — never all "uploading"),
    /// a paused one says so; then Explorer's sending and fetching, and what finished, newest first.
    /// </summary>
    [Fact]
    public void WhatIsMovingComesFirstByWhatItDoesThenWhatFinishedNewestFirst()
    {
        var clock = new Clock();
        var log = clock.Log();
        log.AddItems("v", ActivityKind.Uploaded, "文書", [("文書/古い.txt", false)]);
        clock.Now = Noon.AddMinutes(1);
        log.Add(new ActivityRecord("v", ActivityKind.Failed, "a をアップロード", "文書", true, "文書", clock.Now, ErrorMessage: "容量不足"));
        var upload = Job("送信", TransferState.Running);
        upload.Progress = new TransferProgress("a.mp4", 734L << 20, 1210L << 20, 18.4 * (1 << 20), TimeSpan.FromSeconds(26), 0, 1);
        var save = Job("保存", TransferState.Running, kind: TransferKind.Download, destination: @"C:\Users\you\Downloads");
        var move = Job("移動", TransferState.Running, kind: TransferKind.Move);
        var copy = Job("コピー", TransferState.Running, kind: TransferKind.Copy);
        var paused = Job("止めた", TransferState.Running);
        Assert.True(paused.Pause());
        var waiting = Job("待機", TransferState.Waiting);
        var activity = new TransferActivity(2, 0, null, 2, 1024 * 1024, @"写真\旅行\a.jpg", ExplorerUploads: 1, CurrentExplorerUpload: "メモ/b.docx");

        var entries = ActivityFeed.Build([upload, save, move, copy, paused, waiting], activity, log.Snapshot(), VaultName, _ => true, Noon.AddMinutes(2));

        Assert.Equal([ActivityKind.Uploading, ActivityKind.SavingToPc, ActivityKind.Moving, ActivityKind.Copying, ActivityKind.Paused, ActivityKind.Waiting,
            ActivityKind.Uploading, ActivityKind.Downloading, ActivityKind.Failed, ActivityKind.Uploaded], entries.Select(entry => entry.Kind));
        Assert.Contains("一時停止中", entries[4].Detail);
        // A moving line says what is done and how fast first, then where it goes (Windows' copy dialog's units).
        Assert.Equal("734 MB / 1.18 GB  ·  18.4 MB/秒  ·  保管庫 / 文書", entries[0].Detail);
        Assert.Equal("保管庫 / 文書  ·  待機中", entries[5].Detail);
        Assert.Equal(("b.docx", "b.docx"), (entries[6].Title, entries[6].IconName));
        Assert.Equal("a.jpg", entries[7].Title);
        Assert.Contains("1.0 MB/秒", entries[7].Detail);
        Assert.Equal(ActivityEntry.Indeterminate, entries[7].Percent);
        Assert.Equal("できませんでした（1 分前）：容量不足", entries[8].Detail);
        Assert.Null(entries[8].IconName);
        Assert.Equal("古い.txt", entries[^1].Title);
        Assert.Equal("古い.txt", entries[^1].IconName);
        Assert.Null(entries[^1].Percent);
        Assert.Equal(entries.Count, entries.Select(entry => entry.Key).Distinct().Count());
        Assert.All(entries.Take(8), entry => Assert.True(entry.IsActive));
        // A line moving now shows a Windows icon too (a job of several items, or not naming one, a folder's).
        Assert.All(entries.Take(6), entry => Assert.Equal(("", true), (entry.IconName, entry.IconIsDirectory)));
        Assert.False(entries[^1].IsActive);
        Assert.True(entries[^1].IsOpenable);
        Assert.False(entries[8].IsOpenable);
    }

    /// <summary>
    /// A transfer about one item (OneDrive's "旅行の動画.mp4 をアップロード") shows that item's own Windows icon while it
    /// runs, waits or is paused, as the line it leaves once it is over; the paused and waiting ones carry a grey badge.
    /// </summary>
    [Fact]
    public void ATransferOfOneItemShowsThatItemsIconWhileItMoves()
    {
        var running = new TransferJob("旅行の動画.mp4 をアップロード", "動画", (_, _) => Task.CompletedTask, "v") { IconName = "旅行の動画.mp4", IconIsDirectory = false };
        running.State = TransferState.Running;
        var waiting = new TransferJob("写真 をアップロード", "", (_, _) => Task.CompletedTask, "v") { IconName = "写真", IconIsDirectory = true };
        var paused = new TransferJob("見積.xlsx をPCへ保存", @"C:\Users\you\Downloads", (_, _) => Task.CompletedTask, "v")
            { Kind = TransferKind.Download, IconName = "見積.xlsx", IconIsDirectory = false };
        paused.State = TransferState.Running;
        Assert.True(paused.Pause());
        var activity = new TransferActivity(0, 0, null, 0, 0, null);

        var entries = ActivityFeed.Build([running, waiting, paused], activity, [], VaultName, _ => true, Noon);

        Assert.Equal([ActivityKind.Uploading, ActivityKind.Paused, ActivityKind.Waiting], entries.Select(entry => entry.Kind));
        Assert.Equal(("旅行の動画.mp4", false), (entries[0].IconName, entries[0].IconIsDirectory));
        Assert.Equal(("見積.xlsx", false), (entries[1].IconName, entries[1].IconIsDirectory));
        Assert.Equal(("写真", true), (entries[2].IconName, entries[2].IconIsDirectory));
        Assert.Equal("AccentFillColorDefaultBrush", CryptDrive.Windows.TrayFlyoutWindow.ActivityRow.BadgeOf(entries[0])!.Value.Color);
        Assert.Equal("#6B7280", CryptDrive.Windows.TrayFlyoutWindow.ActivityRow.BadgeOf(entries[1])!.Value.Color);
        Assert.Equal("#6B7280", CryptDrive.Windows.TrayFlyoutWindow.ActivityRow.BadgeOf(entries[2])!.Value.Color);
    }

    /// <summary>Every kind of finished line reads as OneDrive's: the name above, what happened, where and when below.</summary>
    [Fact]
    public void EachFinishedOperationHasItsOwnLine()
    {
        var clock = new Clock();
        var log = clock.Log();
        log.AddItems("v", ActivityKind.Uploaded, "写真/旅行", [("写真/旅行/IMG_1.jpg", false)]);
        log.AddDownloaded("v", "契約書.pdf");
        log.AddItems("v", ActivityKind.SavedToPc, @"C:\Users\you\Downloads", [(@"C:\Users\you\Downloads\見積.xlsx", false)], onPc: true);
        log.AddItems("v", ActivityKind.Moved, "保管箱", [("保管箱/古いメモ.txt", false)]);
        log.AddItems("v", ActivityKind.Copied, "", [("報告書 - コピー.docx", false)]);
        log.Add(new ActivityRecord("v", ActivityKind.Renamed, "新しい名前.txt", "メモ/新しい名前.txt", false, "メモ", clock.Now, OldName: "古い名前.txt"));
        log.AddDeleted("v", "ごみ/不要.tmp", isDirectory: false);
        log.Add(new ActivityRecord("v", ActivityKind.Canceled, "大きい.zip をアップロード", "動画", true, "動画", clock.Now));

        var entries = Feed(log, Noon.AddMinutes(5));
        string Detail(ActivityKind kind) => entries.Single(entry => entry.Kind == kind).Detail;

        Assert.Equal("「旅行」にアップロードしました  ·  5 分前", Detail(ActivityKind.Uploaded));
        Assert.Equal("「保管庫」からダウンロードしました  ·  5 分前", Detail(ActivityKind.Downloaded));
        Assert.Equal("「Downloads」に保存しました  ·  5 分前", Detail(ActivityKind.SavedToPc));
        Assert.Equal("「保管箱」に移動しました  ·  5 分前", Detail(ActivityKind.Moved));
        Assert.Equal("「保管庫」にコピーしました  ·  5 分前", Detail(ActivityKind.Copied));
        Assert.Equal("「古い名前.txt」から名前を変更しました  ·  5 分前", Detail(ActivityKind.Renamed));
        Assert.Equal("新しい名前.txt", entries.Single(entry => entry.Kind == ActivityKind.Renamed).Title);
        Assert.Equal("「ごみ」から削除しました  ·  5 分前", Detail(ActivityKind.Deleted));
        Assert.Equal("動画  ·  中止しました  ·  5 分前", Detail(ActivityKind.Canceled));
        Assert.Equal("見積.xlsx", entries.Single(entry => entry.Kind == ActivityKind.SavedToPc).Title);
        // What opens: everything but the deleted and the called off (and the failures, which show their message).
        Assert.Equal([ActivityKind.Uploaded, ActivityKind.Downloaded, ActivityKind.SavedToPc, ActivityKind.Moved, ActivityKind.Copied, ActivityKind.Renamed],
            entries.Where(entry => entry.IsOpenable).Select(entry => entry.Kind).Reverse());
        // Newest first: the last one recorded is at the top.
        Assert.Equal(ActivityKind.Canceled, entries[0].Kind);
        // "たった今" turns into minutes as the flyout is drawn again later.
        Assert.EndsWith("たった今", Feed(log, Noon.AddSeconds(20))[0].Detail);
        Assert.EndsWith("2 時間前", Feed(log, Noon.AddHours(2))[0].Detail);
    }

    /// <summary>
    /// Up to five items done at once each get a line of their own; more are one line ("a ほか n 個の項目") that opens the
    /// folder they went to, so one large drop does not push the rest out. At most 30 lines are kept.
    /// </summary>
    [Fact]
    public void ABatchOfMoreThanFiveIsOneLineAndThirtyAreKept()
    {
        var log = new Clock().Log();
        log.AddItems("v", ActivityKind.Uploaded, "写真", Enumerable.Range(1, 5).Select(index => ($"写真/{index}.jpg", false)).ToList());
        Assert.Equal(["1.jpg", "2.jpg", "3.jpg", "4.jpg", "5.jpg"], log.Snapshot().Select(record => record.ItemName));

        log.AddItems("v", ActivityKind.Uploaded, "写真", Enumerable.Range(1, 12).Select(index => ($"写真/a{index}.jpg", index == 1)).ToList());
        var summary = log.Snapshot()[0];
        Assert.Equal(6, log.Snapshot().Count);
        Assert.Equal((11, "a1.jpg ほか 11 個の項目", "写真", true, true), (summary.ExtraCount, summary.Title, summary.Path, summary.IsSummary, summary.OpensFolder));

        // One folder dropped (one item): its own line, a folder's.
        log.AddItems("v", ActivityKind.Uploaded, "", [("旅行の写真", true)]);
        Assert.Equal(("旅行の写真", true, false), (log.Snapshot()[0].Title, log.Snapshot()[0].IsDirectory, log.Snapshot()[0].IsSummary));

        for (var index = 0; index < 40; index++) log.AddItems("v", ActivityKind.Uploaded, "", [($"f{index}.txt", false)]);
        Assert.Equal(ActivityLog.Capacity, log.Snapshot().Count);
        Assert.Equal("f39.txt", log.Snapshot()[0].ItemName);
    }

    /// <summary>A file Windows fetches in parts (or a player streams) is one "ダウンロードしました", not one line per part.</summary>
    [Fact]
    public void AFileFetchedAgainWithinSecondsIsOneDownload()
    {
        var clock = new Clock();
        var log = clock.Log();
        log.AddDownloaded("v", "動画/旅行.mp4");
        clock.Now = Noon.AddSeconds(4);
        log.AddDownloaded("v", "動画/旅行.mp4");
        clock.Now = Noon.AddSeconds(9);
        log.AddDownloaded("v", "動画/旅行.mp4");
        var only = Assert.Single(log.Snapshot());
        Assert.Equal(Noon.AddSeconds(9), only.Timestamp);
        // Another file, or the same one much later, is a line of its own.
        log.AddDownloaded("v", "動画/別.mp4");
        clock.Now = Noon.AddMinutes(5);
        log.AddDownloaded("v", "動画/旅行.mp4");
        Assert.Equal(["旅行.mp4", "別.mp4", "旅行.mp4"], log.Snapshot().Select(record => record.ItemName));
    }

    /// <summary>A folder deleted in Explorer (its items one by one, then itself) is the folder's one line.</summary>
    [Fact]
    public void AFolderDeletedItemByItemIsOneLine()
    {
        var log = new Clock().Log();
        log.AddDeleted("v", "旧/a.txt", false);
        log.AddDeleted("v", "旧/sub/b.txt", false);
        log.AddDeleted("v", "旧", true);
        log.AddDeleted("v", "旧/c.txt", false);
        var only = Assert.Single(log.Snapshot());
        Assert.Equal(("旧", true, ActivityKind.Deleted), (only.ItemName, only.IsDirectory, only.Kind));
    }

    /// <summary>
    /// The transfer queue writes what a job did once it is over: each item it made, its failure, or that it was called
    /// off — a move and a copy as such (never as uploads), a save with where it is on this PC.
    /// </summary>
    [Fact]
    public void TheQueueRecordsWhatEachJobDid()
    {
        var log = new Clock().Log();
        var queue = new TransferQueue(Dispatcher.CurrentDispatcher) { Activities = log };
        TransferJob Finished(TransferKind kind, TransferState state, params (string Path, bool IsDirectory)[] made)
        {
            var job = Job($"{kind} {state}", TransferState.Running, kind: kind, destination: kind == TransferKind.Download ? @"C:\Users\you\Downloads" : "先");
            foreach (var (path, isDirectory) in made) job.Made(path, isDirectory);
            job.State = state;
            if (state == TransferState.Failed) job.Detail = "ネットワークに接続できません";
            queue.Record(job);
            return job;
        }

        Finished(TransferKind.Upload, TransferState.Completed, ("先/a.txt", false), ("先/写真", true));
        Finished(TransferKind.Download, TransferState.Completed, (@"C:\Users\you\Downloads\b.pdf", false));
        Finished(TransferKind.Move, TransferState.Completed, ("先/c.txt", false));
        Finished(TransferKind.Copy, TransferState.Completed, ("先/d - コピー.txt", false));
        Finished(TransferKind.Upload, TransferState.Completed, Enumerable.Range(0, 8).Select(index => ($"先/{index}.png", false)).ToArray());
        Finished(TransferKind.Upload, TransferState.Failed);
        Finished(TransferKind.Download, TransferState.Canceled);

        var records = log.Snapshot().Reverse().ToList();
        Assert.Equal([ActivityKind.Uploaded, ActivityKind.Uploaded, ActivityKind.SavedToPc, ActivityKind.Moved, ActivityKind.Copied, ActivityKind.Uploaded, ActivityKind.Failed, ActivityKind.Canceled],
            records.Select(record => record.Kind));
        // (one job's items stay in their order at the top: read from the oldest, the job's last item comes first)
        Assert.Equal(("a.txt", "先/a.txt", "先"), (records[1].ItemName, records[1].Path, records[1].Folder));
        Assert.True(records[0].IsDirectory);
        Assert.Equal((@"C:\Users\you\Downloads\b.pdf", true, "b.pdf"), (records[2].Path, records[2].OnPc, records[2].ItemName));
        Assert.Equal("0.png ほか 7 個の項目", records[5].Title);
        Assert.Equal(("Upload Failed", "ネットワークに接続できません"), (records[6].Title, records[6].ErrorMessage));
        Assert.True(records[7].OnPc);
        var entries = Feed(log, Noon);
        Assert.Equal("Downloads  ·  中止しました  ·  たった今", entries[0].Detail);
        Assert.StartsWith("できませんでした（たった今）：ネットワークに接続できません", entries[1].Detail);
    }

    /// <summary>
    /// A vault being locked: everything it did leaves the log and its finished jobs leave the queue at once, and nothing
    /// of a vault that is not open is shown or taken afterwards (the log refuses it).
    /// </summary>
    [Fact]
    public async Task LockingAVaultForgetsItsActivityAtOnce()
    {
        var open = new HashSet<string> { "v", "w" };
        var log = new ActivityLog { Accepts = open.Contains };
        var queue = new TransferQueue(Dispatcher.CurrentDispatcher) { Activities = log };
        log.AddItems("v", ActivityKind.Uploaded, "", [("秘密.txt", false)]);
        log.AddItems("w", ActivityKind.Uploaded, "", [("公開.txt", false)]);
        var finished = Job("秘密.txt をアップロード", TransferState.Completed, vault: "v");
        var other = Job("公開.txt をアップロード", TransferState.Completed, vault: "w");
        var running = Job("動画 をアップロード", TransferState.Running, vault: "v");
        queue.Jobs.Add(finished);
        queue.Jobs.Add(other);
        queue.Jobs.Add(running);

        // Shown while it is open; hidden from the flyout the moment it is not, even before anything is forgotten.
        Assert.Contains(Feed(log, Noon), entry => entry.Title == "秘密.txt");
        Assert.DoesNotContain(Feed(log, Noon, visible: id => id != "v"), entry => entry.Title == "秘密.txt");
        Assert.DoesNotContain(Feed(log, Noon, [running], visible: id => id != "v"), entry => entry.Job == running);

        open.Remove("v");
        await queue.ForgetVaultAsync("v");

        Assert.Equal(["公開.txt"], log.Snapshot().Select(record => record.ItemName));
        Assert.DoesNotContain(finished, queue.Jobs);
        Assert.Contains(other, queue.Jobs);
        // (what still runs is called off by the lock, not forgotten here)
        Assert.Contains(running, queue.Jobs);
        // A record that comes late (an Explorer folder's last callback) is not taken.
        log.AddDownloaded("v", "秘密2.txt");
        Assert.DoesNotContain(log.Snapshot(), record => record.VaultId == "v");
        // CryptDrive's own log takes nothing of a vault that is not unlocked.
        var locked = "locked-" + Guid.NewGuid().ToString("N");
        ActivityLog.Shared.AddItems(locked, ActivityKind.Uploaded, "", [("x.txt", false)]);
        Assert.DoesNotContain(ActivityLog.Shared.Snapshot(), record => record.VaultId == locked);
    }

    [Fact]
    public void AgoReadsShort()
    {
        Assert.Equal("たった今", ActivityFeed.Ago(TimeSpan.FromSeconds(30)));
        Assert.Equal("5 分前", ActivityFeed.Ago(TimeSpan.FromMinutes(5.5)));
        Assert.Equal("2 時間前", ActivityFeed.Ago(TimeSpan.FromHours(2.2)));
        Assert.Equal("3 日前", ActivityFeed.Ago(TimeSpan.FromDays(3.1)));
    }

    [Fact]
    public void TheSpaceReadsLikeGooglesStoragePage()
    {
        const long gb = 1L << 30;
        const long tb = 1L << 40;
        Assert.Equal("2 TB", DriveSpace.Size(2 * tb));
        Assert.Equal("1.25 TB", DriveSpace.Size(tb + tb / 4));
        Assert.Equal("15 GB", DriveSpace.Size(15 * gb));
        Assert.Equal("1.5 GB", DriveSpace.Size(gb + gb / 2));
        Assert.Equal("512 MB", DriveSpace.Size(512L << 20));
        Assert.Equal("1.75 TB 空き / 2 TB", DriveSpace.Summary(2 * tb, tb / 4));
        Assert.Equal(0.125, DriveSpace.Used(2 * tb, tb / 4));
        // More used than the limit (Google allows a little over): nothing free, the meter full.
        Assert.Equal("0 KB 空き / 15 GB", DriveSpace.Summary(15 * gb, 16 * gb));
        Assert.Equal(1, DriveSpace.Used(15 * gb, 16 * gb));
        Assert.Equal("3 GB 使用（容量の上限なし）", DriveSpace.Summary(null, 3 * gb));
        Assert.Equal(0, DriveSpace.Used(null, 3 * gb));
    }

    [Fact]
    public void TheClickThatClosedTheFlyoutDoesNotOpenItAgain()
    {
        // Clicking the icon while the flyout is open: the flyout loses the focus and hides first, then the click arrives.
        Assert.False(FlyoutClicks.Opens(visible: false, sinceHidden: TimeSpan.FromMilliseconds(40)));
        Assert.True(FlyoutClicks.Opens(visible: false, sinceHidden: TimeSpan.FromSeconds(2)));
        Assert.False(FlyoutClicks.Opens(visible: true, sinceHidden: TimeSpan.FromSeconds(2)));
    }
}

/// <summary>
/// The flyout itself, on a WPF (STA) thread with a vault of the test's own: its upright OneDrive-like size, ⋯ holding
/// only "CryptDrive を終了", what a click on a line and its 📁 open (CryptDrive's explorer with the item selected), and a
/// locked vault's lines gone at once.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TrayFlyoutTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "flyout", Guid.NewGuid().ToString("N"));

    private (VaultProfile Vault, string Folder) Setup()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "vault")).FullName;
        var location = VaultStorage.GoogleDrivePrefix + "flyout-" + Guid.NewGuid().ToString("N");
        VaultStorage.Register(new WindowPagesTests.DriveFolder(location, folder));
        DriveBackendFactory.RegisterForTesting(location, () => new LocalFolderPassthroughBackend(folder));
        var vault = new VaultProfile
        {
            Name = "PlainDrive", EncryptedFolder = location, DrivePath = "/My Drive/PlainDrive",
            ExplorerSync = false
        };
        AppSettings.PathForTesting.Value = Path.Combine(_root, "settings.json");
        new AppSettings { Vaults = [vault] }.Save();
        Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
        DriveSpace.SetForTesting((2L << 40, 200L << 30));
        return (vault, folder);
    }

    private static void PumpUntil(Func<bool> done, string what)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < end, what);
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(20);
        }
    }

    [Fact]
    public async Task TheFlyoutIsUprightItsMenuOnlyQuitsAndItsLinesOpenWhatTheyName()
    {
        var (vault, folder) = Setup();
        NativeUnlock.Connect(vault);
        await using (var open = new LocalFolderPassthroughBackend(folder))
        {
            await open.AddDirectoryAsync("写真");
            await open.AddDirectoryAsync("写真/旅行");
            for (var index = 0; index < 30; index++)
                await open.PutFileAsync($"写真/IMG_{index:00}.jpg", new MemoryStream([1, 2, 3]));
        }
        try
        {
            WindowPagesTests.OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);
                var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = System.Windows.ThemeMode.Light };
                var log = new ActivityLog();
                window.Queue.Activities = log;
                var shown = new List<Explorer.VaultExplorerWindow>();
                window.ShowExplorerForTesting = explorer =>
                {
                    shown.Add(explorer);
                    explorer.ShowActivated = false;
                    explorer.Show();
                };
                var opened = new List<string>();
                var exited = 0;
                var flyout = new TrayFlyoutWindow(window, new TrayFlyoutActions(() => { }, page => opened.Add($"page:{page}"), () => exited++, () => { },
                    (id, path, select) => { opened.Add($"explorer:{id}:{path}:{select}"); window.OpenExplorer(id, path, selectItemPath: select); },
                    (id, path) => opened.Add($"file:{id}:{path}"))
                {
                    OpenOnPc = (path, select) => opened.Add($"pc:{path}:{select}"),
                    ShowMessage = (title, text) => opened.Add($"message:{title}:{text}")
                });
                try
                {
                    // 340 × 480 DIP, upright as OneDrive's.
                    Assert.Equal((340.0, 480.0), (flyout.Width, flyout.Height));
                    // ⋯ holds "PlainDrive を終了" alone.
                    var menu = flyout.BuildMenu();
                    var only = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
                    Assert.Equal("PlainDrive を終了", ((TextBlock)only.Header).Text);
                    only.RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.Equal(1, exited);
                    // It opens under ⋯ with its right edge under the button's (inside the panel, not past its edge).
                    var placements = Windows.TrayFlyoutWindow.MenuPlacement(new System.Windows.Size(180, 48), new System.Windows.Size(32, 32), default);
                    Assert.Equal(new System.Windows.Point(-148, 32), placements[0].Point);
                    Assert.Equal(new System.Windows.Point(-148, -48), placements[1].Point);

                    // Nothing yet: the empty state's words say what comes here.
                    flyout.RefreshActivity();
                    Assert.Empty(flyout.Entries);

                    log.AddItems(vault.Id, ActivityKind.Uploaded, "写真", [("写真/IMG_07.jpg", false)]);
                    log.AddItems(vault.Id, ActivityKind.Uploaded, "写真", [("写真/旅行", true)]);
                    log.AddItems(vault.Id, ActivityKind.SavedToPc, @"C:\Users\you\Downloads", [(@"C:\Users\you\Downloads\IMG_01.jpg", false)], onPc: true);
                    log.AddDeleted(vault.Id, "写真/不要.jpg", false);
                    log.Add(new ActivityRecord(vault.Id, ActivityKind.Failed, "動画 をアップロード", "", true, "", log.Now, ErrorMessage: "容量が足りません"));
                    flyout.RefreshActivity();
                    ActivityEntry Line(Func<ActivityRecord, bool> which) => flyout.Entries.Single(entry => entry.Record is { } record && which(record));
                    var file = Line(record => record.ItemName == "IMG_07.jpg");
                    var folder = Line(record => record.ItemName == "旅行");
                    var saved = Line(record => record.OnPc);
                    var deleted = Line(record => record.Kind == ActivityKind.Deleted);
                    var failed = Line(record => record.Kind == ActivityKind.Failed);

                    // A click on a line: a file opens in its program, a folder in CryptDrive's explorer, a save's from this
                    // PC, a failure shows its message; a deleted line does nothing.
                    flyout.Open(file);
                    flyout.Open(saved);
                    flyout.Open(failed);
                    flyout.Open(deleted);
                    Assert.Equal([$"file:{vault.Id}:写真/IMG_07.jpg", @"pc:C:\Users\you\Downloads\IMG_01.jpg:False", "message:動画 をアップロード:容量が足りません"], opened);
                    opened.Clear();
                    // 📁: a save's in Windows Explorer with it selected.
                    flyout.OpenLocation(saved);
                    flyout.OpenLocation(deleted);
                    Assert.Equal([@"pc:C:\Users\you\Downloads\IMG_01.jpg:True"], opened);
                    opened.Clear();

                    // 📁 on a vault's file: CryptDrive's explorer on its folder, the file selected and scrolled into sight
                    // (among 30 others).
                    flyout.OpenLocation(file);
                    Assert.Equal([$"explorer:{vault.Id}:写真:写真/IMG_07.jpg"], opened);
                    var explorer = Assert.Single(shown);
                    PumpUntil(() => explorer.SelectedPathForTesting == "写真/IMG_07.jpg", "the explorer did not select the item");
                    // A click on a folder's line opens the folder itself; 📁 on it, its parent with it selected (same window).
                    opened.Clear();
                    flyout.Open(folder);
                    Assert.Equal([$"explorer:{vault.Id}:写真/旅行:"], opened);
                    flyout.OpenLocation(folder);
                    PumpUntil(() => explorer.SelectedPathForTesting == "写真/旅行", "the explorer did not select the folder");
                    Assert.Single(shown);

                    // Locked: every line of the vault is gone at once (and its finished jobs).
                    var job = new TransferJob("x をアップロード", "", (_, _) => Task.CompletedTask, vault.Id);
                    window.Queue.Jobs.Add(job);
                    job.State = TransferState.Completed;
                    NativeUnlock.Lock(vault);
                    Assert.Empty(log.Snapshot());
                    Assert.DoesNotContain(job, window.Queue.Jobs);
                    flyout.RefreshActivity();
                    Assert.Empty(flyout.Entries);
                }
                finally
                {
                    flyout.Close();
                    foreach (var explorer in window.ExplorerWindows.ToList()) explorer.Close();
                    window.AllowClose = true;
                    window.Close();
                }
            });
        }
        finally { NativeUnlock.Forget(vault); }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
