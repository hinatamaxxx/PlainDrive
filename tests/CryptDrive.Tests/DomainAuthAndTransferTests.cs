#pragma warning disable WPF0001
#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using CryptDrive.Crypto;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Microsoft.Win32;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows;
using Xunit;
using ActivityKind = CryptDrive.Upload.ActivityKind;

namespace CryptDrive.Tests;

// ---------------------------------------------------------------- ActivityFeedTests.cs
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

// ---------------------------------------------------------------- DriveApiTests.cs
public sealed class DriveApiTests
{
    /// <summary>
    /// Google's resumable upload, faked: it keeps what each chunk sends, and can drop a connection, keep only part of
    /// a chunk, or answer "busy", as a real network and Google sometimes do.
    /// </summary>
    private sealed class FakeDrive : HttpMessageHandler
    {
        public MemoryStream Received { get; } = new();
        public long Total;
        public int Puts;
        /// <summary>Called for each chunk with its number; returns what to do with it.</summary>
        public Func<int, string> Behaviour = _ => "ok";
        public int BusyAnswers;
        public int Requests;

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private HttpResponseMessage Partial()
        {
            var answer = new HttpResponseMessage((HttpStatusCode)308);
            if (Received.Length > 0) answer.Headers.TryAddWithoutValidation("Range", $"bytes=0-{Received.Length - 1}");
            return answer;
        }

        private HttpResponseMessage Done() => Json($$"""{"id":"file1","name":"x.c9r","mimeType":"application/octet-stream","size":"{{Received.Length}}","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["folder"]}""");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (BusyAnswers > 0) { BusyAnswers--; return Json("""{"error":{"message":"Rate Limit Exceeded"}}""", HttpStatusCode.TooManyRequests); }
            var url = request.RequestUri!.ToString();
            if (url.Contains("uploadType=multipart"))
            {
                // The metadata part, then the file's bytes.
                var parts = (MultipartContent)request.Content!;
                Received.Write(await parts.Last().ReadAsByteArrayAsync(cancellationToken));
                return Done();
            }
            if (url.Contains("uploadType=resumable"))
            {
                Total = long.Parse(request.Headers.GetValues("X-Upload-Content-Length").Single());
                var start = new HttpResponseMessage(HttpStatusCode.OK);
                start.Headers.Location = new Uri("https://fake.example/session");
                return start;
            }
            if (url.StartsWith("https://fake.example/session", StringComparison.Ordinal))
            {
                var range = request.Content!.Headers.ContentRange!;
                var body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                if (range.From is null) return Received.Length == Total ? Done() : Partial(); // "how much do you have?"
                if (range.From != Received.Length) throw new InvalidOperationException($"sent from {range.From}, but {Received.Length} were received");
                var behaviour = Behaviour(Puts++);
                if (behaviour == "drop-half") { Received.Write(body, 0, body.Length / 2); throw new HttpRequestException("connection dropped"); }
                if (behaviour == "keep-third") { Received.Write(body, 0, body.Length / 3); return Partial(); }
                Received.Write(body);
                if (behaviour == "drop-after") throw new HttpRequestException("connection dropped after the data");
                return Received.Length == Total ? Done() : Partial();
            }
            if (url.Contains("/files?q="))
                return Json("""{"files":[{"id":"a","name":"one","mimeType":"application/vnd.google-apps.folder","parents":["p"]}]}""");
            throw new InvalidOperationException("Unexpected request " + url);
        }
    }

    private static DriveApi Api(FakeDrive fake) => new(_ => Task.FromResult("token"), fake) { RetryDelay = TimeSpan.FromMilliseconds(1), ChunkSize = 8 * 1024 * 1024 };

    private static async Task<byte[]> Upload(FakeDrive fake, int size)
    {
        var data = RandomNumberGenerator.GetBytes(size);
        var item = await Api(fake).UploadAsync("folder", "x.c9r", data.Length, null, async stream =>
        {
            // Written in odd pieces, as the encryption writes.
            for (var offset = 0; offset < data.Length; offset += 100_003)
                await stream.WriteAsync(data.AsMemory(offset, Math.Min(100_003, data.Length - offset)));
        }, CancellationToken.None);
        Assert.Equal(data.Length, item.Size);
        return data;
    }

    [Theory]
    [InlineData("drop-half")]   // the connection drops halfway through a chunk
    [InlineData("keep-third")]  // Google keeps only part of a chunk
    [InlineData("drop-after")]  // the connection drops after the data arrived
    public async Task AnInterruptedChunkIsSentOnFromWhereGoogleGot(string trouble)
    {
        var fake = new FakeDrive { Behaviour = chunk => chunk == 1 ? trouble : "ok" };
        var data = await Upload(fake, 20 * 1024 * 1024 + 12345);
        Assert.Equal(data, fake.Received.ToArray());
    }

    [Fact]
    public async Task TheLastChunkDroppedAfterItArrivedEndsTheUpload()
    {
        var fake = new FakeDrive { Behaviour = chunk => chunk == 2 ? "drop-after" : "ok" };
        var data = await Upload(fake, 17 * 1024 * 1024);
        Assert.Equal(data, fake.Received.ToArray());
    }

    [Fact]
    public async Task ASmallFileGoesUpInOneRequest()
    {
        var fake = new FakeDrive();
        var data = await Upload(fake, 300_000);
        Assert.Equal(data, fake.Received.ToArray());
        Assert.Equal(1, fake.Requests);
    }

    [Fact]
    public async Task BusyAnswersAreTriedAgain()
    {
        var fake = new FakeDrive { BusyAnswers = 3 };
        var items = await Api(fake).ListAsync("p", CancellationToken.None);
        Assert.Equal("one", Assert.Single(items).Name);
        Assert.Equal(4, fake.Requests);
    }

    /// <summary>Answers every request with the same error.</summary>
    private sealed class Refusing(HttpStatusCode status, string reason) : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent($$$"""{"error":{"code":{{{(int)status}}},"message":"Limit","errors":[{"reason":"{{{reason}}}"}]}}""", Encoding.UTF8, "application/json")
            });
        }
    }

    [Theory]
    [InlineData("uploadLimitExceeded", "アップロード上限")]
    [InlineData("storageQuotaExceeded", "容量がいっぱい")]
    public async Task DrivesLimitsAreSaidInJapaneseAndNotTriedAgain(string reason, string said)
    {
        var refusing = new Refusing(HttpStatusCode.Forbidden, reason);
        var api = new DriveApi(_ => Task.FromResult("token"), refusing) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var error = await Assert.ThrowsAsync<DriveLimitException>(() => api.ListAsync("p", CancellationToken.None));
        Assert.Contains(said, error.Message);
        Assert.Equal(1, refusing.Requests);
    }

    [Fact]
    public async Task AnUploadOfAnotherSizeThanAnnouncedFails()
    {
        var fake = new FakeDrive();
        await Assert.ThrowsAsync<IOException>(() => Api(fake).UploadAsync("folder", "x.c9r", 1000, null,
            stream => stream.WriteAsync(new byte[999]).AsTask(), CancellationToken.None));
    }

    [Fact]
    public async Task UploadAsync_with_existingFileId_sends_small_PATCH_without_parents()
    {
        var drive = new MemoryDrive();
        var original = drive.Add(MemoryDrive.RootId, "doc.c9r", false, "before"u8.ToArray());
        var firstHead = original.Head;
        string? seenMeta = null;
        HttpMethod? seenMethod = null;
        var dropFirstResponse = true;
        drive.Intercept = (request, id, body) =>
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal)) return null;
            seenMethod = request.Method;
            seenMeta = body;
            Assert.Equal(original.Id, id);
            if (!dropFirstResponse) return null;
            dropFirstResponse = false;
            // Simulate response lost AFTER Drive already applied the PATCH: next lookup finds it landed.
            drive.Overwrite(original.Id, "after!"u8.ToArray());
            return MemoryDrive.Dropped();
        };

        var api = drive.Api();
        var updated = await api.UploadAsync(MemoryDrive.RootId, "doc.c9r", 6, DateTime.UtcNow,
            stream => stream.WriteAsync("after!"u8.ToArray()).AsTask(), CancellationToken.None, existingFileId: original.Id);

        Assert.Equal(HttpMethod.Patch, seenMethod);
        Assert.NotNull(seenMeta);
        Assert.DoesNotContain("\"parents\"", seenMeta, StringComparison.Ordinal);
        Assert.DoesNotContain("\"name\"", seenMeta, StringComparison.Ordinal);
        Assert.Equal(original.Id, updated.Id);
        Assert.NotEqual(firstHead, updated.HeadRevisionId);
        Assert.Single(drive.Children(MemoryDrive.RootId));
        Assert.True(original.Revisions.Count >= 2);
    }

    [Fact]
    public async Task UploadAsync_with_existingFileId_resumable_PATCH_cancel_leaves_existing_intact()
    {
        var drive = new MemoryDrive();
        var before = RandomNumberGenerator.GetBytes(256);
        var original = drive.Add(MemoryDrive.RootId, "movie.c9r", false, before);
        var originalHead = original.Head;
        var api = drive.Api();
        var bigLength = DriveApi.SmallUpload + 64 * 1024L;
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.UploadAsync(MemoryDrive.RootId, "movie.c9r", bigLength, null, async stream =>
        {
            await stream.WriteAsync(new byte[1024 * 1024], cts.Token);
            cts.Cancel();
            await stream.WriteAsync(new byte[1024 * 1024], cts.Token);
        }, cts.Token, existingFileId: original.Id));

        // Cancelled resumable PATCH must leave existing file content and head revision completely untouched.
        Assert.Equal(before, original.Content);
        Assert.Equal(originalHead, original.Head);
        Assert.Equal(1, drive.CancelledUploads);
        Assert.Empty(drive.PermanentDeletes);

        // Completing a resumable PATCH updates content and advances headRevisionId while keeping prior revision.
        var replacement = RandomNumberGenerator.GetBytes((int)bigLength);
        var done = await api.UploadAsync(MemoryDrive.RootId, "movie.c9r", replacement.Length, null,
            stream => stream.WriteAsync(replacement).AsTask(), CancellationToken.None, existingFileId: original.Id);

        Assert.Equal(original.Id, done.Id);
        Assert.Equal(replacement, original.Content);
        Assert.NotEqual(originalHead, done.HeadRevisionId);
        Assert.Equal(2, original.Revisions.Count);
        Assert.Equal(before, original.Revisions[originalHead!]);
    }

    [Fact]
    public async Task DriveApi_sets_HTTP2_on_explicit_requests_uses_16MiB_chunks_and_updates_modifiedTime()
    {
        Assert.Equal(16 * 1024 * 1024, DriveApi.UploadChunk);

        var drive = new MemoryDrive();
        var item = drive.Add(MemoryDrive.RootId, "meta.c9r", false, "hello"u8.ToArray());
        var seenVersions = new List<(HttpMethod Method, Version Version, HttpVersionPolicy Policy)>();
        drive.Intercept = (request, _, _) =>
        {
            seenVersions.Add((request.Method, request.Version, request.VersionPolicy));
            return null;
        };

        var api = drive.Api();
        var fetched = await api.GetAsync(item.Id, CancellationToken.None);
        Assert.NotNull(fetched);

        var targetUtc = new DateTime(2024, 5, 15, 12, 34, 56, 789, DateTimeKind.Utc);
        var updated = await api.SetModifiedTimeAsync(item.Id, targetUtc, CancellationToken.None);
        Assert.Equal(targetUtc, updated.ModifiedUtc);
        Assert.Equal(targetUtc, item.Modified);

        Assert.True(seenVersions.Count >= 2);
        Assert.All(seenVersions, v =>
        {
            Assert.Equal(HttpVersion.Version20, v.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, v.Policy);
        });
    }

    [Fact]
    public async Task DriveApi_uses_HTTP2_for_Base_and_isolates_UploadBase_and_sessions_to_HTTP11()
    {
        var recorded = new List<(string Kind, HttpMethod Method, Uri Uri, Version Version, HttpVersionPolicy Policy)>();
        var dropFirstChunkOnce = true;

        var handler = new DelegateHandler(async (request, ct) =>
        {
            var uri = request.RequestUri!;
            var url = uri.AbsoluteUri;
            if (url.Contains("uploadType=multipart", StringComparison.Ordinal))
            {
                recorded.Add(("multipart", request.Method, uri, request.Version, request.VersionPolicy));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"mp1","name":"small.bin","mimeType":"application/octet-stream","size":"5","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"],"md5Checksum":"5d41402abc4b2a76b9719d911017c592","version":"1"}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("uploadType=resumable", StringComparison.Ordinal))
            {
                recorded.Add(("resumable-init", request.Method, uri, request.Version, request.VersionPolicy));
                var init = new HttpResponseMessage(HttpStatusCode.OK);
                // Use a distinct upload host to verify forceHttp11 works even when Location is not UploadBase.
                init.Headers.Location = new Uri("https://alt-upload.example/resumable-session-1");
                return init;
            }
            if (uri.Host.Equals("alt-upload.example", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Method == HttpMethod.Delete)
                {
                    recorded.Add(("resumable-cancel", request.Method, uri, request.Version, request.VersionPolicy));
                    return new HttpResponseMessage((HttpStatusCode)499);
                }
                var range = request.Content?.Headers.ContentRange;
                if (range?.From is null)
                {
                    recorded.Add(("resumable-resume", request.Method, uri, request.Version, request.VersionPolicy));
                    return new HttpResponseMessage((HttpStatusCode)308);
                }
                recorded.Add(("resumable-chunk", request.Method, uri, request.Version, request.VersionPolicy));
                if (dropFirstChunkOnce)
                {
                    dropFirstChunkOnce = false;
                    throw new HttpRequestException("simulated transient drop");
                }
                var total = range.Length ?? 0;
                var end = (range.To ?? -1) + 1;
                if (end < total)
                {
                    var partial = new HttpResponseMessage((HttpStatusCode)308);
                    partial.Headers.TryAddWithoutValidation("Range", $"bytes=0-{end - 1}");
                    return partial;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"res1","name":"big.bin","mimeType":"application/octet-stream","size":"{{total}}","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"],"version":"1"}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("alt=media", StringComparison.Ordinal))
            {
                recorded.Add(("media-read", request.Method, uri, request.Version, request.VersionPolicy));
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent("hello"u8.ToArray())
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4, 5);
                return resp;
            }
            if (url.Contains("/files?q=", StringComparison.Ordinal))
            {
                recorded.Add(("list", request.Method, uri, request.Version, request.VersionPolicy));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"files":[]}""", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Get && url.Contains("/drive/v3/files/", StringComparison.Ordinal))
            {
                recorded.Add(("get", request.Method, uri, request.Version, request.VersionPolicy));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"f1","name":"a.txt","mimeType":"application/octet-stream","size":"5","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"],"version":"1"}""", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Patch && url.Contains("/drive/v3/files/", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                var kind = body.Contains("modifiedTime", StringComparison.Ordinal) ? "set-mtime" : "update";
                recorded.Add((kind, request.Method, uri, request.Version, request.VersionPolicy));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"f1","name":"b.txt","mimeType":"application/octet-stream","size":"5","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"],"version":"2"}""", Encoding.UTF8, "application/json")
                };
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {url}");
        });

        var api = new DriveApi(_ => Task.FromResult("token"), handler)
        {
            RetryDelay = TimeSpan.FromMilliseconds(1),
            ChunkSize = 256 * 1024
        };

        // Base endpoints: metadata & alt=media downloads -> HTTP/2.0
        _ = await api.ListAsync("root", CancellationToken.None);
        _ = await api.GetAsync("f1", CancellationToken.None);
        _ = await api.UpdateAsync("f1", "b.txt", "root", "root", CancellationToken.None);
        _ = await api.SetModifiedTimeAsync("f1", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        var buf = new byte[5];
        Assert.Equal(5, await api.ReadAsync("f1", 0, buf, CancellationToken.None));

        // UploadBase multipart POST & PATCH -> HTTP/1.1
        _ = await api.UploadAsync("root", "small.bin", 5, null, s => s.WriteAsync("hello"u8.ToArray()).AsTask(), CancellationToken.None);
        _ = await api.UploadAsync("root", "small.bin", 5, null, s => s.WriteAsync("hello"u8.ToArray()).AsTask(), CancellationToken.None, existingFileId: "mp1");

        // Resumable initiation + chunk PUT + transient drop -> resume PUT -> retry chunk PUT -> HTTP/1.1
        var bigPayload = new byte[DriveApi.SmallUpload + 64 * 1024];
        _ = await api.UploadAsync("root", "big.bin", bigPayload.Length, null, s => s.WriteAsync(bigPayload).AsTask(), CancellationToken.None);

        // Resumable cancel DELETE -> HTTP/1.1
        using var cancelCts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            api.UploadAsync("root", "cancel.bin", bigPayload.Length, null, async s =>
            {
                await s.WriteAsync(new byte[256 * 1024], cancelCts.Token);
                cancelCts.Cancel();
                await s.WriteAsync(new byte[256 * 1024], cancelCts.Token);
            }, cancelCts.Token));

        var baseKinds = new HashSet<string>(StringComparer.Ordinal) { "list", "get", "update", "set-mtime", "media-read" };
        var uploadKinds = new HashSet<string>(StringComparer.Ordinal) { "multipart", "resumable-init", "resumable-chunk", "resumable-resume", "resumable-cancel" };

        foreach (var kind in baseKinds)
            Assert.Contains(recorded, r => r.Kind == kind);
        foreach (var kind in uploadKinds)
            Assert.Contains(recorded, r => r.Kind == kind);

        Assert.All(recorded.Where(r => baseKinds.Contains(r.Kind)), r =>
        {
            Assert.Equal(HttpVersion.Version20, r.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, r.Policy);
        });
        Assert.All(recorded.Where(r => uploadKinds.Contains(r.Kind)), r =>
        {
            Assert.Equal(HttpVersion.Version11, r.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, r.Policy);
        });
    }

    [Fact]
    public async Task Upload_resolves_standard_IANA_mime_type_from_filename_without_setting_metadata_mimeType()
    {
        var seenMultipart = new List<(string Name, string? ContentType, string MetadataJson)>();
        var seenResumable = new List<(string? UploadContentType, string MetadataJson)>();

        var handler = new DelegateHandler(async (request, ct) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("uploadType=multipart", StringComparison.Ordinal))
            {
                var parts = ((MultipartContent)request.Content!).ToList();
                var meta = await parts[0].ReadAsStringAsync(ct);
                var name = (string)System.Text.Json.Nodes.JsonNode.Parse(meta)!["name"]!;
                var ctHeader = parts[1].Headers.ContentType?.MediaType;
                seenMultipart.Add((name, ctHeader, meta));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"m1","name":"{{name}}","mimeType":"{{ctHeader}}","size":"5","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"],"version":"1"}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("uploadType=resumable", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                var meta = await request.Content!.ReadAsStringAsync(ct);
                var header = request.Headers.TryGetValues("X-Upload-Content-Type", out var vals) ? vals.First() : null;
                seenResumable.Add((header, meta));
                var resp = new HttpResponseMessage(HttpStatusCode.OK);
                resp.Headers.Location = new Uri("https://alt-upload.example/res-mime-1");
                return resp;
            }
            if (request.RequestUri.Host.Equals("alt-upload.example", StringComparison.OrdinalIgnoreCase))
            {
                var range = request.Content!.Headers.ContentRange!;
                var total = range.Length ?? 0;
                var end = (range.To ?? -1) + 1;
                if (end < total)
                {
                    var partial = new HttpResponseMessage((HttpStatusCode)308);
                    partial.Headers.TryAddWithoutValidation("Range", $"bytes=0-{end - 1}");
                    return partial;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"r1","name":"clip.MP4","mimeType":"video/mp4","size":"{{total}}","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"],"version":"1"}""", Encoding.UTF8, "application/json")
                };
            }
            throw new InvalidOperationException($"Unexpected: {request.Method} {url}");
        });

        var api = new DriveApi(_ => Task.FromResult("token"), handler)
        {
            RetryDelay = TimeSpan.FromMilliseconds(1),
            ChunkSize = 256 * 1024
        };

        await api.UploadAsync("root", "report.PDF", 5, null, s => s.WriteAsync("hello"u8.ToArray()).AsTask(), CancellationToken.None);
        await api.UploadAsync("root", "photo.jpg", 5, null, s => s.WriteAsync("hello"u8.ToArray()).AsTask(), CancellationToken.None);
        await api.UploadAsync("root", "vault.c9r", 5, null, s => s.WriteAsync("hello"u8.ToArray()).AsTask(), CancellationToken.None);
        await api.UploadAsync("root", "README", 5, null, s => s.WriteAsync("hello"u8.ToArray()).AsTask(), CancellationToken.None);

        var big = new byte[DriveApi.SmallUpload + 1024];
        await api.UploadAsync("root", "clip.MP4", big.Length, null, s => s.WriteAsync(big).AsTask(), CancellationToken.None);

        Assert.Equal("application/pdf", seenMultipart[0].ContentType);
        Assert.Equal("image/jpeg", seenMultipart[1].ContentType);
        Assert.Equal("application/octet-stream", seenMultipart[2].ContentType);
        Assert.Equal("application/octet-stream", seenMultipart[3].ContentType);
        Assert.All(seenMultipart, m => Assert.DoesNotContain("mimeType", m.MetadataJson, StringComparison.OrdinalIgnoreCase));

        var res = Assert.Single(seenResumable);
        Assert.Equal("video/mp4", res.UploadContentType);
        Assert.DoesNotContain("mimeType", res.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SmallUpload_patch_recheck_does_not_accept_trashed_item_as_committed()
    {
        var payload = "hello"u8.ToArray();
        var md5 = DriveApi.Md5Of(payload);
        var patchCalls = 0;

        var handler = new DelegateHandler((request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (request.Method == HttpMethod.Patch && url.Contains("uploadType=multipart", StringComparison.Ordinal))
            {
                patchCalls++;
                if (patchCalls == 1)
                    throw new HttpRequestException("simulated drop before reaching Drive");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":{"message":"File not found","errors":[{"reason":"notFound"}]}}""", Encoding.UTF8, "application/json")
                });
            }
            if (request.Method == HttpMethod.Get && url.Contains("/drive/v3/files/f-trashed", StringComparison.Ordinal))
            {
                // File on Drive is in trash with the exact same md5/length as payload.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"f-trashed","name":"a.txt","mimeType":"text/plain","size":"{{payload.Length}}","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"],"trashed":true,"md5Checksum":"{{md5}}","version":"2"}""", Encoding.UTF8, "application/json")
                });
            }
            throw new InvalidOperationException($"Unexpected: {request.Method} {url}");
        });

        var api = new DriveApi(_ => Task.FromResult("token"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var verifyCalledWithTrashed = false;

        await Assert.ThrowsAsync<CryptDrive.Vault.StorageConflictException>(() =>
            api.UploadAsync(
                "root",
                "a.txt",
                payload.Length,
                null,
                s => s.WriteAsync(payload).AsTask(),
                CancellationToken.None,
                existingFileId: "f-trashed",
                verifyBeforeRetry: current =>
                {
                    if (current?.Trashed == true)
                    {
                        verifyCalledWithTrashed = true;
                        throw new CryptDrive.Vault.StorageConflictException("a.txt", "trashed");
                    }
                }));

        Assert.True(verifyCalledWithTrashed);
    }

    [Fact]
    public void Failure_classifies_downloadQuotaExceeded_and_cannotDownloadAbusiveFile()
    {
        var quotaEx = DriveApi.Failure(
            "ダウンロード失敗",
            HttpStatusCode.Forbidden,
            """{"error":{"message":"Download quota exceeded","errors":[{"reason":"downloadQuotaExceeded"}]}}""");
        var limit = Assert.IsType<DriveLimitException>(quotaEx);
        Assert.Equal("downloadQuotaExceeded", limit.Reason);
        Assert.Equal(TimeSpan.FromMinutes(30), limit.WaitBeforeRetry);

        var abuseEx = DriveApi.Failure(
            "ダウンロード失敗",
            HttpStatusCode.Forbidden,
            """{"error":{"message":"Identified as malware","errors":[{"reason":"cannotDownloadAbusiveFile"}]}}""");
        Assert.IsType<DriveApiException>(abuseEx);
        Assert.IsNotType<DriveLimitException>(abuseEx);
        Assert.Equal("cannotDownloadAbusiveFile", abuseEx.Reason);
        Assert.Contains("ブラウザー版 Google ドライブ", abuseEx.Message);
    }

    [Theory]
    [InlineData("own1", true, null)]
    [InlineData("shared1", false, null)]
    [InlineData("unk1", null, "rev1")]
    public async Task ReadAsync_never_bypasses_cannotDownloadAbusiveFile_even_when_owned_by_me(string fileId, bool? ownedByMe, string? revisionId)
    {
        var seenUrls = new List<string>();
        var handler = new DelegateHandler((request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            seenUrls.Add(url);
            if (url.Contains("alt=media", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""{"error":{"message":"Abusive file","errors":[{"reason":"cannotDownloadAbusiveFile"}]}}""", Encoding.UTF8, "application/json")
                });
            }
            var ownerJson = ownedByMe is { } own ? $",\"ownedByMe\":{(own ? "true" : "false")}" : "";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"{{fileId}}","name":"suspect.zip","mimeType":"application/zip","size":"5","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"]{{ownerJson}},"version":"1"}""", Encoding.UTF8, "application/json")
            });
        });

        var api = new DriveApi(_ => Task.FromResult("token"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var thrown = await Assert.ThrowsAsync<DriveApiException>(() =>
            api.ReadAsync(fileId, 0, new byte[5], CancellationToken.None, revisionId: revisionId));

        Assert.Equal(HttpStatusCode.Forbidden, thrown.StatusCode);
        Assert.Equal("cannotDownloadAbusiveFile", thrown.Reason);
        Assert.Contains("セキュリティ警告", thrown.Message);
        Assert.Contains("ブラウザー版 Google ドライブ", thrown.Message);
        var singleUrl = Assert.Single(seenUrls);
        Assert.Contains("alt=media", singleUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("acknowledgeAbuse", singleUrl, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("a.pdf", "application/pdf")]
    [InlineData("a.JPG", "image/jpeg")]
    [InlineData("a.jpeg", "image/jpeg")]
    [InlineData("a.png", "image/png")]
    [InlineData("a.gif", "image/gif")]
    [InlineData("a.webp", "image/webp")]
    [InlineData("a.svg", "image/svg+xml")]
    [InlineData("a.bmp", "image/bmp")]
    [InlineData("a.ico", "image/x-icon")]
    [InlineData("a.heic", "image/heic")]
    [InlineData("a.avif", "image/avif")]
    [InlineData("a.mp4", "video/mp4")]
    [InlineData("a.webm", "video/webm")]
    [InlineData("a.mov", "video/quicktime")]
    [InlineData("a.mkv", "video/x-matroska")]
    [InlineData("a.avi", "video/x-msvideo")]
    [InlineData("a.mp3", "audio/mpeg")]
    [InlineData("a.wav", "audio/wav")]
    [InlineData("a.flac", "audio/flac")]
    [InlineData("a.ogg", "audio/ogg")]
    [InlineData("a.m4a", "audio/mp4")]
    [InlineData("a.txt", "text/plain")]
    [InlineData("a.log", "text/plain")]
    [InlineData("a.ini", "text/plain")]
    [InlineData("a.cfg", "text/plain")]
    [InlineData("a.md", "text/markdown")]
    [InlineData("a.csv", "text/csv")]
    [InlineData("a.tsv", "text/tab-separated-values")]
    [InlineData("a.json", "application/json")]
    [InlineData("a.xml", "application/xml")]
    [InlineData("a.html", "text/html")]
    [InlineData("a.htm", "text/html")]
    [InlineData("a.css", "text/css")]
    [InlineData("a.js", "text/javascript")]
    [InlineData("a.mjs", "text/javascript")]
    [InlineData("a.zip", "application/zip")]
    [InlineData("a.7z", "application/x-7z-compressed")]
    [InlineData("a.gz", "application/gzip")]
    [InlineData("a.tar", "application/x-tar")]
    [InlineData("a.rar", "application/vnd.rar")]
    [InlineData("a.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("a.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("a.pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation")]
    [InlineData("a.doc", "application/msword")]
    [InlineData("a.xls", "application/vnd.ms-excel")]
    [InlineData("a.ppt", "application/vnd.ms-powerpoint")]
    [InlineData("a.rtf", "application/rtf")]
    [InlineData("a.epub", "application/epub+zip")]
    [InlineData("a.bin", "application/octet-stream")]
    [InlineData("a.c9r", "application/octet-stream")]
    [InlineData("noext", "application/octet-stream")]
    [InlineData("", "application/octet-stream")]
    public async Task ContentTypeForName_resolves_standard_extensions_and_falls_back_to_octet_stream(string name, string expected)
    {
        string? seenMediaType = null;
        var handler = new DelegateHandler(async (request, ct) =>
        {
            var parts = ((MultipartContent)request.Content!).ToList();
            seenMediaType = parts[1].Headers.ContentType?.MediaType;
            _ = await parts[0].ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"m1","name":"x","mimeType":"{{seenMediaType}}","size":"1","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["root"],"version":"1"}""", Encoding.UTF8, "application/json")
            };
        });
        var api = new DriveApi(_ => Task.FromResult("token"), handler);
        await api.UploadAsync("root", name, 1, null, s => s.WriteAsync(new byte[] { 1 }).AsTask(), CancellationToken.None);
        Assert.Equal(expected, seenMediaType);
    }

    [Fact]
    public async Task SmallUpload_post_recheck_excludes_preExistingIds_so_old_duplicate_is_not_mistaken_for_new_upload()
    {
        var payload = "SAME-BODY"u8.ToArray();
        var md5 = DriveApi.Md5Of(payload);
        var postAttempts = 0;

        var handler = new DelegateHandler((request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (request.Method == HttpMethod.Post && url.Contains("uploadType=multipart", StringComparison.Ordinal))
            {
                postAttempts++;
                if (postAttempts == 1)
                    throw new HttpRequestException("dropped before reaching Drive");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"new-id-2","name":"dup.txt","mimeType":"text/plain","size":"{{payload.Length}}","modifiedTime":"2026-10-28T00:00:00.000Z","parents":["root"],"trashed":false,"md5Checksum":"{{md5}}","version":"1"}""", Encoding.UTF8, "application/json")
                });
            }
            if (request.Method == HttpMethod.Get && url.Contains("/files?q=", StringComparison.Ordinal))
            {
                // Only the pre-existing duplicate exists on Drive.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"files":[{"id":"old-dup-1","name":"dup.txt","mimeType":"text/plain","size":"{{payload.Length}}","modifiedTime":"2026-10-01T00:00:00.000Z","parents":["root"],"trashed":false,"md5Checksum":"{{md5}}","version":"1"}]}""", Encoding.UTF8, "application/json")
                });
            }
            throw new InvalidOperationException($"Unexpected: {request.Method} {url}");
        });

        var api = new DriveApi(_ => Task.FromResult("token"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var preExisting = new HashSet<string>(StringComparer.Ordinal) { "old-dup-1" };
        var created = await api.UploadAsync(
            "root",
            "dup.txt",
            payload.Length,
            null,
            s => s.WriteAsync(payload).AsTask(),
            CancellationToken.None,
            preExistingIds: preExisting);

        Assert.Equal(2, postAttempts);
        Assert.Equal("new-id-2", created.Id);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}

// ---------------------------------------------------------------- EditionAndAccountTests.cs
/// <summary>
/// The user's own Google client, the vaults' locations, and the cleanup of what earlier versions put in Explorer's
/// right-click menu.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class EditionAndAccountTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "edition-" + Guid.NewGuid().ToString("N"));

    public EditionAndAccountTests()
    {
        Directory.CreateDirectory(_root);
        Loc.SetForTesting(Loc.Source);
    }

    // ---------------------------------------------------------------- the user's own Google client

    [Fact]
    public void A_desktop_clients_json_is_taken_and_a_web_clients_is_refused_with_what_to_do()
    {
        var (id, secret, project) = GoogleAuth.ReadClientJson("""{"installed":{"client_id":" id-1 ","client_secret":"s","project_id":"p"}}""");
        Assert.Equal(("id-1", "s", "p"), (id, secret, project));
        var web = Assert.Throws<InvalidOperationException>(() => GoogleAuth.ReadClientJson("""{"web":{"client_id":"a","client_secret":"b"}}"""));
        Assert.Contains("デスクトップ アプリ", web.Message);
        Assert.Contains("ウェブ アプリケーション", web.Message);
        Assert.Throws<InvalidOperationException>(() => GoogleAuth.ReadClientJson("""{"type":"service_account"}"""));
        Assert.Throws<InvalidOperationException>(() => GoogleAuth.ReadClientJson("not json"));
    }

    [Fact]
    public void Registering_a_client_keeps_it_for_the_sign_in()
    {
        var file = Path.Combine(_root, "google-client.json");
        GoogleAuth.ClientFileForTesting.Value = file;
        try
        {
            Assert.False(GoogleAuth.HasClient);
            GoogleAuth.RegisterClient("client-id", "client-secret", "my-project");
            Assert.True(GoogleAuth.HasClient);
            Assert.Equal("my-project", GoogleAuth.ClientProject);
            Assert.Equal(("client-id", "client-secret", "my-project"), GoogleAuth.ReadClientJson(File.ReadAllText(file)));
            Assert.Throws<ArgumentException>(() => GoogleAuth.RegisterClient(" ", "x", null));
        }
        finally { GoogleAuth.ClientFileForTesting.Value = null; }
    }

    // ---------------------------------------------------------------- where vaults are

    [Theory]
    [InlineData("googledrive:1AbC_x-9", "googledrive", null, "1AbC_x-9")]
    [InlineData("googledrive:work@example.com:1AbC", "googledrive", "work@example.com", "1AbC")]
    [InlineData(@"C:\vaults\one", "", null, @"C:\vaults\one")]
    [InlineData("memory:3", "memory", null, "3")] // (a cloud this build has no provider for: kept whole, final audit T1-13)
    [InlineData("onedrive:abc", "onedrive", null, "abc")] // (no OneDrive provider in this build: an unsupported location, never a folder of this PC)
    public void A_location_names_its_cloud_its_account_and_its_folder(string location, string scheme, string? account, string folder)
    {
        var parsed = VaultLocation.Parse(location);
        Assert.Equal((scheme, account, folder), (parsed.Scheme, parsed.Account, parsed.Folder));
        Assert.Equal(location, parsed.ToString());
        Assert.Equal(scheme == GoogleDriveProvider.SchemeName, VaultStorage.IsGoogleDrive(location));
    }

    [Fact]
    public void A_provider_added_later_opens_its_own_locations()
    {
        var provider = new TestProvider();
        CloudProviders.Register(provider);
        var location = "testcloud:account-1:folder-9";
        Assert.True(VaultStorage.IsCloud(location));
        Assert.Equal("Test Cloud", VaultStorage.ProviderName(location));
        var storage = VaultStorage.Open(location);
        Assert.Same(storage, VaultStorage.Open(location));
        Assert.Equal(new VaultLocation("testcloud", "account-1", "folder-9"), provider.Opened);
    }

    private sealed class TestProvider : ICloudStorageProvider
    {
        public VaultLocation? Opened;
        public string Scheme => "testcloud";
        public string DisplayName => "Test Cloud";
        public bool IsSignedIn(string? account) => true;

        public IVaultStorage Open(VaultLocation location)
        {
            Opened = location;
            return new LocalVaultStorage(Path.Combine(Path.GetTempPath(), "CryptDriveTestCloud"));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}

// ---------------------------------------------------------------- GoogleApiSetupGuideTests.cs
/// <summary>The prompt the window copies for an AI assistant is the one in docs\google-api-setup-guide.md.</summary>
[Collection(LanguageCollection.Name)]
public sealed class GoogleApiSetupGuideTests
{
    private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();

    [Fact]
    public void The_copied_prompt_is_the_guides()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", GoogleApiSetupGuide.FileName))) folder = folder.Parent;
        Assert.NotNull(folder);
        var guide = Normalize(File.ReadAllText(Path.Combine(folder!.FullName, "docs", GoogleApiSetupGuide.FileName)));
        var prompt = Normalize(GoogleApiSetupGuide.AiPrompt);
        Assert.StartsWith("Google Cloud で、PlainDrive", prompt);
        Assert.Contains("```text\n" + prompt + "\n```", guide);
        Assert.Equal("https://hinatamaxxx.github.io/PlainDrive/" + GoogleApiSetupGuide.HtmlFileName, GoogleApiSetupGuide.OnlineUrl);

        var htmlPath = Path.Combine(folder.FullName, "docs", GoogleApiSetupGuide.HtmlFileName);
        Assert.True(File.Exists(htmlPath), "Browser HTML setup guide is missing");
        var html = Normalize(File.ReadAllText(htmlPath));
        Assert.Contains("https://console.cloud.google.com/projectcreate", html);
        Assert.Contains("https://console.cloud.google.com/apis/library/drive.googleapis.com", html);
        Assert.Contains("https://console.cloud.google.com/auth/clients", html);
        Assert.False(string.IsNullOrWhiteSpace(GoogleApiSetupGuide.PromptPreview));
    }

    /// <summary>
    /// Offline, the guide opens only from docs\ next to CryptDrive.exe or from the repository a source build runs in (the
    /// folder that holds CryptDrive.slnx): a docs\ higher up (C:\docs, which any user of the PC can make) falls back to the web.
    /// </summary>
    [Fact]
    public void The_offline_guide_is_never_taken_from_an_untrusted_ancestor()
    {
        var root = Path.Combine(Path.GetTempPath(), "CryptDriveGuideTests", Guid.NewGuid().ToString("N"));
        try
        {
            // A planted docs\ above an install without its own docs\, and no repository marker: the web URL (null).
            var planted = Path.Combine(root, "docs", GoogleApiSetupGuide.HtmlFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(planted)!);
            File.WriteAllText(planted, "<html>planted</html>");
            var install = Directory.CreateDirectory(Path.Combine(root, "Users", "owner", "Tools", "CryptDrive")).FullName;
            Assert.Null(GoogleApiSetupGuide.ResolveLocalHtml(install));

            // The copy shipped next to CryptDrive.exe is used as it is.
            var shipped = Path.Combine(install, "docs", GoogleApiSetupGuide.HtmlFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(shipped)!);
            File.WriteAllText(shipped, "<html>shipped</html>");
            Assert.Equal(shipped, GoogleApiSetupGuide.ResolveLocalHtml(install));

            // A source build inside a repository (src\Directory.Build.props next to docs\) uses the repository's guide.
            var repository = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            Directory.CreateDirectory(Path.Combine(repository, "src"));
            File.WriteAllText(Path.Combine(repository, "src", "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(repository, "CryptDrive.slnx"), "<Solution />");
            var repositoryGuide = Path.Combine(repository, "docs", GoogleApiSetupGuide.HtmlFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(repositoryGuide)!);
            File.WriteAllText(repositoryGuide, "<html>repository</html>");
            var build = Directory.CreateDirectory(Path.Combine(repository, "src", "CryptDrive", "bin", "Release")).FullName;
            Assert.Equal(repositoryGuide, GoogleApiSetupGuide.ResolveLocalHtml(build));

            // A repository marker without its guide stops the search there: nothing above it is trusted.
            File.Delete(repositoryGuide);
            Assert.Null(GoogleApiSetupGuide.ResolveLocalHtml(build));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>The web guide's copyable Japanese prompt matches the app's prompt word for word (Japanese-first).</summary>
    [Theory]
    [InlineData("prompt-ja", "ask-ja", "ja", "AI質問用の説明文をコピー")]
    public void The_web_guides_prompts_are_the_apps(string promptId, string askId, string lang, string askButtonLabel)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", GoogleApiSetupGuide.HtmlFileName))) folder = folder.Parent;
        Assert.NotNull(folder);
        var html = File.ReadAllText(Path.Combine(folder!.FullName, "docs", GoogleApiSetupGuide.HtmlFileName));
        var match = System.Text.RegularExpressions.Regex.Match(html, "<pre id=\"" + promptId + "\">(.*?)</pre>", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(match.Success, $"<pre id=\"{promptId}\"> is missing");
        var expected = GoogleApiSetupGuide.PromptFor(lang);
        Assert.Equal(Normalize(expected), Normalize(System.Net.WebUtility.HtmlDecode(match.Groups[1].Value)));
        // The public guide never points at the private development repository (intentional shared OAuth naming
        // such as "CryptDrive / PlainDrive" or "cryptdrive-*" is allowed for sister-app key reuse).
        Assert.DoesNotContain("PlainDrive-dev", html);
        Assert.DoesNotContain("CryptDrive-dev", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cryptdrive://", html, StringComparison.OrdinalIgnoreCase);

        // Muse runs inside Chrome's sandbox and cannot see local disk paths, so prompts never ask for a full file path.
        Assert.DoesNotContain("フルパス", expected);
        Assert.DoesNotContain("full path", expected, StringComparison.OrdinalIgnoreCase);

        // PlainDrive is not in an AI's training data: the prompt and the text for asking an AI about a screenshot both
        // carry where to read about it and the spec of the client to make.
        var ask = System.Text.RegularExpressions.Regex.Match(html, "<pre class=\"ask\" id=\"" + askId + "\">(.*?)</pre>", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(ask.Success, $"<pre class=\"ask\" id=\"{askId}\"> is missing");
        foreach (var text in new[] { expected, System.Net.WebUtility.HtmlDecode(ask.Groups[1].Value) })
        {
            Assert.Contains("https://github.com/hinatamaxxx/PlainDrive", text);
            Assert.Contains("https://github.com/hinatamaxxx/PlainDrive/blob/main/AGENTS.md", text);
            Assert.Contains(GoogleApiSetupGuide.OnlineUrl, text);
            Assert.Contains("https://www.googleapis.com/auth/drive", text);
        }
        Assert.Contains("https://hinatamaxxx.github.io/PlainDrive/", expected);
        Assert.Contains("https://hinatamaxxx.github.io/PlainDrive/privacy.html", expected);
        Assert.Contains("hinatamaxxx.github.io", expected);
        Assert.Contains("https://developers.google.com/workspace/guides/create-credentials", expected);
        Assert.Contains(askButtonLabel, html);

        try
        {
            Loc.SetForTesting(lang);
            Assert.Equal(expected, GoogleApiSetupGuide.Prompt);
        }
        finally
        {
            Loc.SetForTesting(Loc.Source);
        }
    }

    [Fact]
    public void The_published_ai_prompts_json_matches_every_built_in_language()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", GoogleApiSetupGuide.PromptsFileName))) folder = folder.Parent;
        Assert.NotNull(folder);

        var path = Path.Combine(folder!.FullName, "docs", GoogleApiSetupGuide.PromptsFileName);
        var bytes = File.ReadAllBytes(path);
        // UTF-8 without BOM and well below the app's 256 KB response cap.
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "docs/ai-prompts.json must be UTF-8 without BOM");
        Assert.True(bytes.Length <= GoogleApiSetupGuide.MaxPromptsBytes);

        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal(GoogleApiSetupGuide.PromptsSchemaMarker, doc.RootElement.GetProperty("schema").GetString());
        var prompts = doc.RootElement.GetProperty("prompts");

        foreach (var code in new[] { "ja", "en", "de", "ko", "zh-Hans", "zh-Hant", "es", "pt-BR", "fr", "id", "th", "vi" })
        {
            Assert.True(prompts.TryGetProperty(code, out var value), $"docs/ai-prompts.json is missing language '{code}'");
            Assert.Equal(Normalize(GoogleApiSetupGuide.PromptFor(code)), Normalize(value.GetString()!));
        }
    }

    [Fact]
    public async Task FetchLatestPromptAsync_returns_remote_update_when_schema_and_language_are_valid()
    {
        const string updatedJa = "更新された最新 Muse プロンプト（Store 再提出なし）";
        Uri? seenUri = null;
        HttpMethod? seenMethod = null;
        var payload = JsonSerializer.Serialize(new
        {
            schema = GoogleApiSetupGuide.PromptsSchemaMarker,
            prompts = new Dictionary<string, string> { ["ja"] = updatedJa, ["en"] = "Updated EN" }
        });
        using var client = new HttpClient(new StubHandler((req, _) =>
        {
            seenUri = req.RequestUri;
            seenMethod = req.Method;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }));

        var actual = await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client);
        Assert.Equal(HttpMethod.Get, seenMethod);
        Assert.Equal(new Uri(GoogleApiSetupGuide.PromptsOnlineUrl), seenUri);
        Assert.Equal(updatedJa, actual);
    }

    [Fact]
    public async Task FetchLatestPromptAsync_falls_back_cleanly_on_errors_timeouts_and_invalid_payloads()
    {
        var expectedJa = GoogleApiSetupGuide.PromptFor("ja");

        // 404 Not Found and 500 Internal Server Error
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.InternalServerError })
        {
            using var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status))));
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }

        // Offline / DNS failure (HttpRequestException)
        using (var client = new HttpClient(new StubHandler((_, _) => throw new HttpRequestException("offline"))))
        {
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }

        // Slow / hanging server exceeding timeout
        using (var client = new HttpClient(new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        })) { Timeout = TimeSpan.FromMilliseconds(80) })
        {
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }

        // Captive portal HTML, JSON missing schema, wrong schema, missing "ja" (with "en" present), blank string, NUL char, oversized prompt
        var invalidBodies = new[]
        {
            "<html><body>Wi-Fi Login</body></html>",
            """{"prompts":{"ja":"no schema"}}""",
            """{"schema":"wrong-schema","prompts":{"ja":"wrong schema"}}""",
            JsonSerializer.Serialize(new { schema = GoogleApiSetupGuide.PromptsSchemaMarker, prompts = new Dictionary<string, string> { ["en"] = "Remote EN only" } }),
            JsonSerializer.Serialize(new { schema = GoogleApiSetupGuide.PromptsSchemaMarker, prompts = new Dictionary<string, string> { ["ja"] = "   " } }),
            JsonSerializer.Serialize(new { schema = GoogleApiSetupGuide.PromptsSchemaMarker, prompts = new Dictionary<string, string> { ["ja"] = "has\0nul" } }),
            JsonSerializer.Serialize(new { schema = GoogleApiSetupGuide.PromptsSchemaMarker, prompts = new Dictionary<string, string> { ["ja"] = new('a', GoogleApiSetupGuide.MaxSinglePromptChars + 1) } })
        };
        foreach (var body in invalidBodies)
        {
            using var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            })));
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }

        // Oversized response (> 256 KB) both with Content-Length and chunked stream without Content-Length
        var huge = new string('x', GoogleApiSetupGuide.MaxPromptsBytes + 1024);
        using (var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(huge, Encoding.UTF8, "application/json")
        }))))
        {
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }
        using (var client = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(huge)))
        }))))
        {
            Assert.Equal(expectedJa, await GoogleApiSetupGuide.FetchLatestPromptAsync("ja", client));
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}

// ---------------------------------------------------------------- SisterClientSharingTests.cs
/// <summary>
/// End-to-end tests for sharing the sister app's (CryptDrive) Google OAuth desktop client JSON:
/// detection/security boundaries, startup prompt (enable / error+retry / later / other key),
/// deferred normal restart, real WPF layout measurement, and 1-click activation from Account,
/// Onboarding bar, and Setup Wizard (unlicensed &amp; licensed).
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class SisterClientSharingTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "sister-client", Guid.NewGuid().ToString("N"));

    public SisterClientSharingTests()
    {
        Directory.CreateDirectory(_root);
        Loc.SetForTesting(Loc.Source);
    }

    public void Dispose()
    {
        StoreLicense.LicensedForTesting.Value = null;
        StoreLicense.ResetForTesting();
        MsixPackage.KindForTesting.Value = null;
        AppSettings.PathForTesting.Value = null;
        GoogleAccount.SignedInForTesting.Value = null;
        GoogleAccounts.ForTesting.Value = null;
        GoogleAuth.ClientFileForTesting.Value = null;
        GoogleAuth.SisterClientCandidatesForTesting.Value = null;
        GoogleAuth.VerifyClientForTesting.Value = null;
        DriveSpace.SetForTesting(null);
        CryptDriveWindow.EnableStandaloneClosePromptForTesting.Value = false;
        CryptDriveWindow.OpenBrowserForTesting.Value = null;
        CryptDriveWindow.PickClientJsonForTesting = null;
        Dialogs.ShowForTesting = null;
        DemoVault.ResetDownloads();
        NativeUnlock.ResetForTesting();
        Loc.SetForTesting(Loc.Source);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static string WriteDesktopClientJson(string path, string clientId, string secret, string? projectId = "sister-proj")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var projectPart = projectId is null ? "" : $",\n    \"project_id\": \"{projectId}\"";
        File.WriteAllText(path, $$"""
            {
              "installed": {
                "client_id": "{{clientId}}",
                "client_secret": "{{secret}}"{{projectPart}},
                "auth_uri": "https://accounts.google.com/o/oauth2/auth",
                "token_uri": "https://oauth2.googleapis.com/token",
                "redirect_uris": ["http://localhost"]
              }
            }
            """);
        return path;
    }

    private static string WriteWebClientJson(string path, string clientId, string secret)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""
            {
              "web": {
                "client_id": "{{clientId}}",
                "client_secret": "{{secret}}",
                "auth_uri": "https://accounts.google.com/o/oauth2/auth",
                "token_uri": "https://oauth2.googleapis.com/token"
              }
            }
            """);
        return path;
    }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }

    private static T ById<T>(DependencyObject root, string id) where T : DependencyObject =>
        All<T>(root).Single(element => System.Windows.Automation.AutomationProperties.GetAutomationId(element) == id);

    private static T? FindById<T>(DependencyObject root, string id) where T : DependencyObject =>
        All<T>(root).FirstOrDefault(element => System.Windows.Automation.AutomationProperties.GetAutomationId(element) == id);

    private static string Words(Button button) => button.Content switch
    {
        string text => text,
        TextBlock textBlock => textBlock.Text,
        StackPanel panel => panel.Children.OfType<TextBlock>().LastOrDefault()?.Text ?? "",
        _ => ""
    };

    private static void Press(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private static void Pump(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> done, int timeoutSeconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!done() && DateTime.UtcNow < deadline)
            Pump(dispatcher);
        Assert.True(done(), "Condition did not settle in time.");
    }

    private static void ConfigureOffscreen(Window window)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
    }

    private static void AssertFitsHorizontally(FrameworkElement element, FrameworkElement container)
    {
        Assert.True(element.ActualWidth > 0, $"Element '{System.Windows.Automation.AutomationProperties.GetAutomationId(element)}' should have ActualWidth > 0");
        Assert.True(element.ActualHeight > 0, $"Element '{System.Windows.Automation.AutomationProperties.GetAutomationId(element)}' should have ActualHeight > 0");
        var topLeft = element.TranslatePoint(new Point(0, 0), container);
        var bottomRight = element.TranslatePoint(new Point(element.ActualWidth, element.ActualHeight), container);
        Assert.True(topLeft.X >= -1, $"Element overflows container left: {topLeft.X}");
        Assert.True(bottomRight.X <= container.ActualWidth + 1, $"Element right edge {bottomRight.X} exceeds container width {container.ActualWidth}");
    }

    // ---------------------------------------------------------------- 1. Detection & Security Boundaries

    [Fact]
    public void TryFindSisterClient_detects_msix_and_appdata_prefers_newest_rejects_web_reparse_and_registered()
    {
        // Under test isolation, default candidate enumeration returns empty so real %APPDATA% is never probed.
        GoogleAuth.SisterClientCandidatesForTesting.Value = null;
        Assert.Empty(GoogleAuth.SisterClientCandidatePaths());

        var ownClient = Path.Combine(_root, "own", "google-client.json");
        GoogleAuth.ClientFileForTesting.Value = ownClient;

        var msixPath = Path.Combine(_root, "Packages", AppBrand.SisterStoreFamilyName, "LocalCache", "Roaming", AppBrand.SisterAppDataFolderName, "google-client.json");
        var appDataPath = Path.Combine(_root, "Roaming", AppBrand.SisterAppDataFolderName, "google-client.json");
        var webPath = Path.Combine(_root, "WebOnly", "google-client.json");
        var oversizedPath = Path.Combine(_root, "Oversized", "google-client.json");

        WriteDesktopClientJson(msixPath, "msix-client-id.apps.googleusercontent.com", "msix-secret", "proj-msix");
        WriteDesktopClientJson(appDataPath, "appdata-client-id.apps.googleusercontent.com", "appdata-secret", "proj-appdata");
        WriteWebClientJson(webPath, "web-client-id.apps.googleusercontent.com", "web-secret");
        Directory.CreateDirectory(Path.GetDirectoryName(oversizedPath)!);
        File.WriteAllText(oversizedPath, new string(' ', 70 * 1024));

        var olderTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newerTime = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(msixPath, olderTime);
        File.SetLastWriteTimeUtc(appDataPath, newerTime);
        File.SetLastWriteTimeUtc(webPath, newerTime.AddDays(1));
        File.SetLastWriteTimeUtc(oversizedPath, newerTime.AddDays(2));

        // 1. Newest valid desktop client wins (AppData newer than MSIX); web & oversized are ignored.
        GoogleAuth.SisterClientCandidatesForTesting.Value = [msixPath, appDataPath, webPath, oversizedPath];
        var foundAppData = GoogleAuth.TryFindSisterClient();
        Assert.NotNull(foundAppData);
        Assert.Equal(AppBrand.SisterName, foundAppData.AppName);
        Assert.Equal("appdata-client-id.apps.googleusercontent.com", foundAppData.Id);
        Assert.Equal("appdata-secret", foundAppData.Secret);
        Assert.Equal("proj-appdata", foundAppData.Project);

        // 2. Make MSIX newer -> MSIX wins.
        File.SetLastWriteTimeUtc(msixPath, newerTime.AddDays(5));
        var foundMsix = GoogleAuth.TryFindSisterClient();
        Assert.NotNull(foundMsix);
        Assert.Equal("msix-client-id.apps.googleusercontent.com", foundMsix.Id);
        Assert.Equal("proj-msix", foundMsix.Project);

        // 3. Web-only candidate returns null.
        GoogleAuth.SisterClientCandidatesForTesting.Value = [webPath, oversizedPath];
        Assert.Null(GoogleAuth.TryFindSisterClient());

        // 4. Directory junction (ReparsePoint) is rejected.
        var junctionTarget = Path.Combine(_root, "junction-target");
        WriteDesktopClientJson(Path.Combine(junctionTarget, "google-client.json"), "junction-id.apps.googleusercontent.com", "junction-secret", "proj-junction");
        var junctionLink = Path.Combine(_root, "junction-link");
        using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionLink}\" \"{junctionTarget}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        })!)
        {
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
        }
        try
        {
            Assert.True((new DirectoryInfo(junctionLink).Attributes & FileAttributes.ReparsePoint) != 0);
            GoogleAuth.SisterClientCandidatesForTesting.Value = [Path.Combine(junctionLink, "google-client.json")];
            Assert.Null(GoogleAuth.TryFindSisterClient());
        }
        finally
        {
            if (Directory.Exists(junctionLink))
                Directory.Delete(junctionLink, recursive: false);
        }

        // 5. Same Client ID already registered -> excluded when excludeRegisteredClient == true, found when false.
        WriteDesktopClientJson(ownClient, "msix-client-id.apps.googleusercontent.com", "msix-secret", "proj-msix");
        GoogleAuth.SisterClientCandidatesForTesting.Value = [ownClient, msixPath];
        Assert.Null(GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true));
        var included = GoogleAuth.TryFindSisterClient(excludeRegisteredClient: false);
        Assert.NotNull(included);
        Assert.Equal(Path.GetFullPath(msixPath), included.SourcePath);
    }

    // ---------------------------------------------------------------- 2. Startup Popup -> Enable (with Failure + Retry) & Real WPF Layout

    [Fact]
    public void Startup_popup_renders_cleanly_handles_error_retry_and_enables_sister_client()
    {
        var ownClient = Path.Combine(_root, "enable-flow", "google-client.json");
        var settingsPath = Path.Combine(_root, "enable-flow", "settings.json");
        var sisterPath = Path.Combine(_root, "enable-flow", "sister", "google-client.json");
        WriteDesktopClientJson(sisterPath, "sister-enable-id.apps.googleusercontent.com", "sister-enable-secret", "proj-enable");

        GoogleAuth.ClientFileForTesting.Value = ownClient;
        GoogleAuth.SisterClientCandidatesForTesting.Value = [sisterPath];
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings().Save();

        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            StoreLicense.LicensedForTesting.Value = null;
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            CryptDriveWindow.EnableStandaloneClosePromptForTesting.Value = true;

            var main = new CryptDriveWindow(_ => null, () => []);
            ConfigureOffscreen(main);

            var verifyAttempts = 0;
            var errorDialogs = new List<string>();
            var sawPromptLayout = false;
            var stayedOpenAfterError = false;
            var buttonRestoredAfterError = false;

            GoogleAuth.VerifyClientForTesting.Value = (_, _, _) =>
            {
                verifyAttempts++;
                if (verifyAttempts == 1)
                    return Task.FromException(new IOException("offline-probe-error"));
                return Task.CompletedTask;
            };

            Dialogs.ShowForTesting = dlg =>
            {
                var id = System.Windows.Automation.AutomationProperties.GetAutomationId(dlg);
                if (id == "SisterClientPromptDialog")
                {
                    ConfigureOffscreen(dlg);
                    dlg.Loaded += async (_, _) =>
                    {
                        dlg.UpdateLayout();
                        var otherLink = ById<Button>(dlg, "SisterPromptOtherKeyLink");
                        var laterBtn = ById<Button>(dlg, "SisterPromptLaterButton");
                        var enableBtn = ById<Button>(dlg, "SisterPromptEnableButton");

                        Assert.True(dlg.ActualWidth > 0);
                        Assert.True(dlg.ActualHeight > 0);
                        AssertFitsHorizontally(otherLink, dlg);
                        AssertFitsHorizontally(laterBtn, dlg);
                        AssertFitsHorizontally(enableBtn, dlg);
                        sawPromptLayout = true;

                        // First attempt fails -> error shown, prompt stays open, button restored.
                        Press(enableBtn);
                        await Task.Yield();
                        PumpUntil(dlg.Dispatcher, () => errorDialogs.Count == 1 && enableBtn.IsEnabled);
                        stayedOpenAfterError = dlg.IsVisible && !GoogleAuth.HasClient;
                        buttonRestoredAfterError = Words(enableBtn) == Loc.T("有効にする") && laterBtn.IsEnabled && otherLink.IsEnabled;

                        // Second attempt succeeds -> client registered and dialog closes.
                        Press(enableBtn);
                    };
                    dlg.ShowDialog();
                }
                else
                {
                    errorDialogs.Add(dlg.Title);
                    dlg.Close();
                }
            };

            try
            {
                // First launch opens the main window directly without auto-popping the sister prompt.
                Assert.False(main.NeedsInitialSetupFirst);
                main.ShowInitialSetupOrMainWindow();
                Assert.False(sawPromptLayout);
                Assert.True(main.IsVisible);

                // Explicit PromptSisterClientStartupDialog renders cleanly, retries after error, and enables the client.
                var sister = Assert.IsType<Google.SisterClientInfo>(GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true));
                var outcome = main.PromptSisterClientStartupDialog(sister);

                Assert.Equal(CryptDriveWindow.SisterPromptOutcome.Enabled, outcome);
                Assert.True(sawPromptLayout);
                Assert.Single(errorDialogs);
                Assert.Equal(Loc.T("接続キーを確認できませんでした"), errorDialogs[0]);
                Assert.True(stayedOpenAfterError);
                Assert.True(buttonRestoredAfterError);
                Assert.Equal(2, verifyAttempts);
                Assert.True(GoogleAuth.HasClient);
                Assert.Equal("sister-enable-id.apps.googleusercontent.com", GoogleAuth.RegisteredClientId);
                Assert.True(main.IsVisible);
            }
            finally
            {
                main.AllowClose = true;
                main.Close();
            }
        });
    }

    [Fact]
    public void Startup_popup_other_key_link_remembers_dismissal_and_opens_setup_wizard()
    {
        var ownClient = Path.Combine(_root, "other-key-flow", "google-client.json");
        var settingsPath = Path.Combine(_root, "other-key-flow", "settings.json");
        var sisterPath = Path.Combine(_root, "other-key-flow", "sister", "google-client.json");
        WriteDesktopClientJson(sisterPath, "sister-other-id.apps.googleusercontent.com", "sister-other-secret", "proj-other");

        GoogleAuth.ClientFileForTesting.Value = ownClient;
        GoogleAuth.SisterClientCandidatesForTesting.Value = [sisterPath];
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings().Save();

        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            StoreLicense.LicensedForTesting.Value = null;
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            CryptDriveWindow.EnableStandaloneClosePromptForTesting.Value = true;

            var main = new CryptDriveWindow(_ => null, () => []);
            ConfigureOffscreen(main);
            var openedWizardChoice = false;

            Dialogs.ShowForTesting = dlg =>
            {
                var id = System.Windows.Automation.AutomationProperties.GetAutomationId(dlg);
                if (id == "SisterClientPromptDialog")
                {
                    Press(ById<Button>(dlg, "SisterPromptOtherKeyLink"));
                }
                else if (FindById<Grid>(dlg, "GoogleSetupWizardChoiceView") is not null)
                {
                    openedWizardChoice = true;
                    // Close cleanly without exit prompt
                    main.AllowClose = true;
                    dlg.Close();
                }
                else
                {
                    dlg.Close();
                }
            };

            try
            {
                var sister = Assert.IsType<Google.SisterClientInfo>(GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true));
                var outcome = main.PromptSisterClientStartupDialog(sister);
                Assert.Equal(CryptDriveWindow.SisterPromptOutcome.ConfigureOtherKey, outcome);
                main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: false);
                Assert.True(openedWizardChoice);
                Assert.Equal("sister-other-id.apps.googleusercontent.com", AppSettings.Load().DismissedSisterClientId);
            }
            finally
            {
                main.AllowClose = true;
                main.Close();
            }
        });
    }

    // ---------------------------------------------------------------- 3. Later -> Demo & Settings -> Restart -> 1-Click Activation (Unlicensed & Licensed + Wizard)

    [Fact]
    public void Later_defers_across_restart_and_allows_one_click_activation_from_onboarding_account_and_wizard()
    {
        var ownClient = Path.Combine(_root, "later-flow", "google-client.json");
        var settingsPath = Path.Combine(_root, "later-flow", "settings.json");
        var sisterPath = Path.Combine(_root, "later-flow", "sister", "google-client.json");
        WriteDesktopClientJson(sisterPath, "sister-later-id.apps.googleusercontent.com", "sister-later-secret", "proj-later");

        GoogleAuth.ClientFileForTesting.Value = ownClient;
        GoogleAuth.SisterClientCandidatesForTesting.Value = [sisterPath];
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings().Save();

        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            StoreLicense.LicensedForTesting.Value = null;
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            CryptDriveWindow.EnableStandaloneClosePromptForTesting.Value = true;
            GoogleAuth.VerifyClientForTesting.Value = (_, _, _) => Task.CompletedTask;

            // --- Phase A: First launch -> click "あとで" -> browse Demo & Settings ---
            var firstWindow = new CryptDriveWindow(_ => null, () => []);
            ConfigureOffscreen(firstWindow);
            var promptShownCount = 0;

            Dialogs.ShowForTesting = dlg =>
            {
                if (System.Windows.Automation.AutomationProperties.GetAutomationId(dlg) == "SisterClientPromptDialog")
                {
                    promptShownCount++;
                    Press(ById<Button>(dlg, "SisterPromptLaterButton"));
                }
                else
                {
                    dlg.Close();
                }
            };

            try
            {
                // First launch opens the main window directly with zero upfront popups.
                firstWindow.ShowInitialSetupOrMainWindow();
                Assert.Equal(0, promptShownCount);
                Assert.True(firstWindow.IsVisible);
                Assert.False(GoogleAuth.HasClient);

                // Explicit dismissal still records DismissedSisterClientId.
                var sister = Assert.IsType<Google.SisterClientInfo>(GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true));
                var deferOutcome = firstWindow.PromptSisterClientStartupDialog(sister);
                Assert.Equal(CryptDriveWindow.SisterPromptOutcome.Later, deferOutcome);
                Assert.Equal(1, promptShownCount);
                Assert.Equal("sister-later-id.apps.googleusercontent.com", AppSettings.Load().DismissedSisterClientId);

                // Browse Demo Drive (Page.Vaults), Settings (Page.General), and Account (Page.Account) with real layout measurement.
                firstWindow.Show(CryptDriveWindow.Page.Vaults);
                firstWindow.UpdateLayout();
                var onboardingCard = ById<Border>(firstWindow, "LicenseOnboardingCard");
                var onboardingPurchaseBtn = ById<Button>(firstWindow, "PurchaseLicenseButton");
                var onboardingImportBtn = ById<Button>(firstWindow, "OnboardingImportSisterClientButton");
                var onboardingWizardBtn = ById<Button>(firstWindow, "OnboardingOpenSetupWizardButton");
                var onboardingRestoreBtn = ById<Button>(firstWindow, "RefreshLicenseButton");
                AssertFitsHorizontally(onboardingPurchaseBtn, onboardingCard);
                AssertFitsHorizontally(onboardingImportBtn, onboardingCard);
                AssertFitsHorizontally(onboardingWizardBtn, onboardingCard);
                AssertFitsHorizontally(onboardingRestoreBtn, onboardingCard);

                firstWindow.Show(CryptDriveWindow.Page.General);
                firstWindow.UpdateLayout();
                Assert.Equal(CryptDriveWindow.Page.General, firstWindow.CurrentPageForTesting);

                firstWindow.Show(CryptDriveWindow.Page.Account);
                firstWindow.UpdateLayout();
                var connectCard = ById<StackPanel>(firstWindow, "DirectGoogleConnectCard");
                var accountImportBtn = ById<Button>(firstWindow, "ImportSisterGoogleClientButton");
                var accountWizardBtn = ById<Button>(firstWindow, "OpenGoogleSetupWizardButton");
                AssertFitsHorizontally(accountImportBtn, connectCard);
                AssertFitsHorizontally(accountWizardBtn, connectCard);
            }
            finally
            {
                firstWindow.AllowClose = true;
                firstWindow.Close();
            }

            // --- Phase B: Restart (Unlicensed) -> No popup, normal main window -> Activate via Onboarding bar ---
            var secondWindow = new CryptDriveWindow(_ => null, () => []);
            ConfigureOffscreen(secondWindow);
            var anyDialogOpenedOnRestart = false;
            Dialogs.ShowForTesting = dlg =>
            {
                anyDialogOpenedOnRestart = true;
                dlg.Close();
            };

            try
            {
                Assert.True(secondWindow.IsSisterSetupDeferred);
                Assert.False(secondWindow.NeedsInitialSetupFirst);
                secondWindow.ShowInitialSetupOrMainWindow();
                Pump(secondWindow.Dispatcher);
                Assert.False(anyDialogOpenedOnRestart);
                Assert.True(secondWindow.IsVisible);

                // 1-click activation from Onboarding bar
                Press(ById<Button>(secondWindow, "OnboardingImportSisterClientButton"));
                PumpUntil(secondWindow.Dispatcher, () => GoogleAuth.HasClient);
                Assert.Equal("sister-later-id.apps.googleusercontent.com", GoogleAuth.RegisteredClientId);
                Assert.Equal("", AppSettings.Load().DismissedSisterClientId);
                Assert.NotNull(FindById<Button>(secondWindow, "PurchaseLicenseButton"));
            }
            finally
            {
                secondWindow.AllowClose = true;
                secondWindow.Close();
            }

            // --- Phase C: Restart (Licensed, still dismissed & no client) -> No popup -> Activate via Account card ---
            File.Delete(ownClient);
            AppSettings.Update(s => s with { DismissedSisterClientId = "sister-later-id.apps.googleusercontent.com" });
            StoreLicense.LicensedForTesting.Value = true;

            var licensedWindow = new CryptDriveWindow(_ => null, () => []);
            ConfigureOffscreen(licensedWindow);
            var dialogOpenedOnLicensedRestart = false;
            Dialogs.ShowForTesting = dlg =>
            {
                dialogOpenedOnLicensedRestart = true;
                dlg.Close();
            };

            try
            {
                Assert.True(licensedWindow.IsSisterSetupDeferred);
                Assert.False(licensedWindow.NeedsInitialSetupFirst);
                licensedWindow.ShowInitialSetupOrMainWindow();
                Pump(licensedWindow.Dispatcher);
                Assert.False(dialogOpenedOnLicensedRestart);
                Assert.True(licensedWindow.IsVisible);
                var navAfterLicensedRestart = All<Button>(licensedWindow).Where(b => b.Tag is CryptDriveWindow.Page).ToList();
                Assert.Equal(5, navAfterLicensedRestart.Count);
                Assert.All(navAfterLicensedRestart, b => Assert.True(b.IsEnabled, $"Nav button {b.Tag} should be enabled"));

                licensedWindow.Show(CryptDriveWindow.Page.Account);
                licensedWindow.UpdateLayout();
                var importBtn = ById<Button>(licensedWindow, "ImportSisterGoogleClientButton");
                AssertFitsHorizontally(importBtn, licensedWindow);

                Press(importBtn);
                PumpUntil(licensedWindow.Dispatcher, () => GoogleAuth.HasClient);
                Assert.Equal("sister-later-id.apps.googleusercontent.com", GoogleAuth.RegisteredClientId);
                Assert.Equal("", AppSettings.Load().DismissedSisterClientId);
                Assert.NotNull(FindById<Button>(licensedWindow, "SignInGoogleButton"));
            }
            finally
            {
                licensedWindow.AllowClose = true;
                licensedWindow.Close();
            }

            // --- Phase D: Setup Wizard 1-click button + failure retry (VerifyRetrySisterButton) + real WPF layout ---
            File.Delete(ownClient);
            AppSettings.Update(s => s with { DismissedSisterClientId = "sister-later-id.apps.googleusercontent.com" });
            StoreLicense.LicensedForTesting.Value = null;
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);

            var wizardAttempts = 0;
            GoogleAuth.VerifyClientForTesting.Value = (_, _, _) =>
            {
                wizardAttempts++;
                if (wizardAttempts == 1)
                    return Task.FromException(new IOException("wizard-probe-error"));
                return Task.CompletedTask;
            };

            var wizardWindow = new CryptDriveWindow(_ => null, () => []);
            ConfigureOffscreen(wizardWindow);
            var wizardButtonMeasured = false;
            var sawSisterRetryButton = false;
            var wizardVerified = false;

            Dialogs.ShowForTesting = dlg =>
            {
                ConfigureOffscreen(dlg);
                dlg.Loaded += (_, _) =>
                {
                    dlg.UpdateLayout();
                    var sisterBtn = ById<Button>(dlg, "WizardChoiceImportSisterJson");
                    AssertFitsHorizontally(sisterBtn, dlg);
                    wizardButtonMeasured = true;

                    // First click fails -> VerifyRetrySisterButton ("もう一度試す") appears (NOT VerifyReselectJsonButton).
                    Press(sisterBtn);
                    PumpUntil(dlg.Dispatcher, () => FindById<Button>(dlg, "VerifyRetrySisterButton") is not null);
                    Assert.Null(FindById<Button>(dlg, "VerifyReselectJsonButton"));
                    var retryBtn = ById<Button>(dlg, "VerifyRetrySisterButton");
                    Assert.Equal(Loc.T("もう一度試す"), Words(retryBtn));
                    sawSisterRetryButton = true;

                    // Retry succeeds -> WizardDoneOkButton appears and client is registered.
                    Press(retryBtn);
                    PumpUntil(dlg.Dispatcher, () => FindById<Button>(dlg, "WizardDoneOkButton") is not null);
                    wizardVerified = GoogleAuth.HasClient && AppSettings.Load().DismissedSisterClientId == "";
                    Press(ById<Button>(dlg, "WizardDoneOkButton"));
                };
                dlg.ShowDialog();
            };

            try
            {
                wizardWindow.ShowGoogleSetupWizardDialog(standaloneFirstWindow: false);
                Assert.True(wizardButtonMeasured);
                Assert.True(sawSisterRetryButton);
                Assert.True(wizardVerified);
                Assert.Equal(2, wizardAttempts);
            }
            finally
            {
                wizardWindow.AllowClose = true;
                wizardWindow.Close();
            }
        });
    }

    [Fact]
    public void Licensed_later_keeps_all_navigation_buttons_enabled_immediately_and_after_restart()
    {
        var ownClient = Path.Combine(_root, "licensed-later", "google-client.json");
        var settingsPath = Path.Combine(_root, "licensed-later", "settings.json");
        var sisterPath = Path.Combine(_root, "licensed-later", "sister", "google-client.json");
        WriteDesktopClientJson(sisterPath, "sister-lic-later-id.apps.googleusercontent.com", "sister-lic-later-secret", "proj-lic");

        GoogleAuth.ClientFileForTesting.Value = ownClient;
        GoogleAuth.SisterClientCandidatesForTesting.Value = [sisterPath];
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings().Save();

        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            StoreLicense.LicensedForTesting.Value = true;
            CryptDriveWindow.EnableStandaloneClosePromptForTesting.Value = true;

            static void AssertAllNavButtonsEnabled(CryptDriveWindow window)
            {
                var navButtons = All<Button>(window).Where(b => b.Tag is CryptDriveWindow.Page).ToList();
                Assert.Equal(5, navButtons.Count);
                Assert.Contains(navButtons, b => (CryptDriveWindow.Page)b.Tag == CryptDriveWindow.Page.Account);
                Assert.Contains(navButtons, b => (CryptDriveWindow.Page)b.Tag == CryptDriveWindow.Page.General);
                Assert.All(navButtons, b => Assert.True(b.IsEnabled, $"Nav button for {b.Tag} should be enabled"));
            }

            var firstWindow = new CryptDriveWindow(_ => null, () => []);
            ConfigureOffscreen(firstWindow);
            Dialogs.ShowForTesting = dlg =>
            {
                if (System.Windows.Automation.AutomationProperties.GetAutomationId(dlg) == "SisterClientPromptDialog")
                    Press(ById<Button>(dlg, "SisterPromptLaterButton"));
                else
                    dlg.Close();
            };

            try
            {
                firstWindow.ShowInitialSetupOrMainWindow();
                Assert.True(firstWindow.IsVisible);
                AssertAllNavButtonsEnabled(firstWindow);
                var sister = Assert.IsType<Google.SisterClientInfo>(GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true));
                Assert.Equal(CryptDriveWindow.SisterPromptOutcome.Later, firstWindow.PromptSisterClientStartupDialog(sister));
                AssertAllNavButtonsEnabled(firstWindow);
            }
            finally
            {
                firstWindow.AllowClose = true;
                firstWindow.Close();
            }

            var restartedWindow = new CryptDriveWindow(_ => null, () => []);
            ConfigureOffscreen(restartedWindow);
            var openedAnyDialog = false;
            Dialogs.ShowForTesting = dlg =>
            {
                openedAnyDialog = true;
                dlg.Close();
            };

            try
            {
                Assert.True(restartedWindow.IsSisterSetupDeferred);
                Assert.False(restartedWindow.NeedsInitialSetupFirst);
                restartedWindow.ShowInitialSetupOrMainWindow();
                Pump(restartedWindow.Dispatcher);
                Assert.False(openedAnyDialog);
                Assert.True(restartedWindow.IsVisible);
                AssertAllNavButtonsEnabled(restartedWindow);
            }
            finally
            {
                restartedWindow.AllowClose = true;
                restartedWindow.Close();
            }
        });
    }
}

// ---------------------------------------------------------------- TransferQueueTests.cs
/// <summary>
/// The direct upload's preparation that runs without a window (the destination folder in the vault), and pausing a
/// transfer: <see cref="TransferJob.Pause"/>, <see cref="TransferJob.Resume"/> and <see cref="TransferJob.Cancel"/> on the
/// streams the queue reads through.
/// </summary>
public sealed class TransferQueueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CryptDriveTransferQueueTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void SizesReadLikeExplorers()
    {
        Assert.Equal("0 KB", FileSizes.Format(0));
        Assert.Equal("1 KB", FileSizes.Format(1));
        Assert.Equal("2 KB", FileSizes.Format(1025));
        Assert.Equal("10.0 GB", FileSizes.Format(10L * 1024 * 1024 * 1024));
    }

    /// <summary>What moves (the flyout's lines, the transfer window's items left) reads as Windows' copy dialog: three figures.</summary>
    [Fact]
    public void AmountsMovingReadInThreeFigures()
    {
        Assert.Equal("0 B", FileSizes.Short(0));
        Assert.Equal("500 B", FileSizes.Short(500));
        Assert.Equal("1.00 KB", FileSizes.Short(1024));
        Assert.Equal("12.5 KB", FileSizes.Short(12_800));
        Assert.Equal("734 MB", FileSizes.Short(734L << 20));
        Assert.Equal("1.18 GB", FileSizes.Short(1210L << 20));
        Assert.Equal("0.98 MB", FileSizes.Short(1000 * 1024));
        Assert.Equal("2.00 TB", FileSizes.Short(2L << 40));
        // The flyout's line under "CryptDrive" leaves the speed to the lines below (the tooltip has it).
        var busy = new TransferActivity(1, 58, "18.4 MB/秒", 0, 0, null);
        Assert.Equal("↑ アップロード 1 件 58% 18.4 MB/秒", busy.Summary);
        Assert.Equal("↑ アップロード 1 件 58%", busy.BriefSummary);
        Assert.Equal(busy.BriefSummary, ActivityFeed.Status(busy, signedIn: true, problems: 0));
    }

    // ---------------------------------------------------------------- pausing (the transfer window's ⏸ / ▶ / ✕)

    private static TransferJob RunningJob()
    {
        var job = new TransferJob("a.txt をアップロード", "文書", (_, _) => Task.CompletedTask, "vault") { Kind = TransferKind.Upload };
        job.State = TransferState.Running;
        return job;
    }

    [Fact]
    public async Task APausedJobWaitsUntilItIsResumed()
    {
        var job = RunningJob();
        Assert.False(job.IsPaused);
        Assert.True(job.WaitIfPausedAsync(job.Token).IsCompletedSuccessfully);

        var changed = new List<string?>();
        job.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.True(job.Pause());
        Assert.False(job.Pause());
        Assert.True(job.IsPaused);
        Assert.Contains(nameof(TransferJob.IsPaused), changed);
        Assert.Equal("一時停止中", job.StateText);

        var waiting = job.WaitIfPausedAsync(job.Token);
        await Task.Delay(150);
        Assert.False(waiting.IsCompleted);
        Assert.True(job.PausedTime >= TimeSpan.FromMilliseconds(100));

        Assert.True(job.Resume());
        Assert.False(job.Resume());
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(job.IsPaused);
        Assert.Equal("実行中", job.StateText);
        // (the time paused stays counted, and stops growing)
        var paused = job.PausedTime;
        await Task.Delay(50);
        Assert.Equal(paused, job.PausedTime);
    }

    [Fact]
    public async Task CancelEndsAPausedJobAtOnce()
    {
        var job = RunningJob();
        job.Pause();
        var waiting = job.WaitIfPausedAsync(job.Token);
        Assert.False(waiting.IsCompleted);
        job.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(job.IsPaused);
        // Called off: it cannot be paused again, and whatever waits throws.
        Assert.False(job.Pause());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.WaitIfPausedAsync(job.Token));
    }

    [Fact]
    public async Task ALockedVaultEndsAPausedTransferThroughItsToken()
    {
        // (a vault locked cancels its jobs' tokens: a paused stream stops at once, it is not left waiting)
        var job = RunningJob();
        using var locked = new CancellationTokenSource();
        job.Pause();
        var waiting = job.WaitIfPausedAsync(locked.Token);
        locked.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(job.IsPaused);
    }

    [Fact]
    public void AJobThatEndedIsNeverLeftPausedNorPausedAgain()
    {
        var waitingJob = new TransferJob("b", "", (_, _) => Task.CompletedTask);
        Assert.True(waitingJob.Pause());
        Assert.Equal("一時停止中", waitingJob.StateText);
        waitingJob.State = TransferState.Running;
        waitingJob.State = TransferState.Completed;
        Assert.False(waitingJob.IsPaused);
        Assert.False(waitingJob.Pause());
    }

    [Fact]
    public async Task TheUploadStreamStopsBetweenChunksWhilePausedAndGoesOnWhereItStopped()
    {
        var job = RunningJob();
        var data = Enumerable.Range(0, 64).Select(index => (byte)index).ToArray();
        await using var stream = new TransferQueue.PausingStream(new MemoryStream(data), job, job.Token);
        var buffer = new byte[16];
        Assert.Equal(16, await stream.ReadAsync(buffer));
        Assert.Equal(data[..16], buffer);

        job.Pause();
        var next = stream.ReadAsync(buffer).AsTask();
        await Task.Delay(150);
        Assert.False(next.IsCompleted);
        job.Resume();
        Assert.Equal(16, await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(data[16..32], buffer);

        // A synchronous read waits as well (on its own thread), and a cancel ends it.
        job.Pause();
        var blocked = Task.Run(() => stream.Read(buffer, 0, 16));
        await Task.Delay(150);
        Assert.False(blocked.IsCompleted);
        job.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ThePausableSourceIsTheFileItselfReadThroughThePausingStream()
    {
        var file = Path.Combine(_root, "a.txt");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(file, "hello");
        var job = RunningJob();
        var inner = new CryptDrive.Explorer.LocalTransferSource(file);
        var source = new TransferQueue.PausableSource(inner, job, job.Token);
        Assert.Equal(("a.txt", false, 5L, file), (source.Name, source.IsDirectory, source.Length, source.LocalPath));
        await using var stream = await source.OpenReadAsync(CancellationToken.None);
        Assert.IsType<TransferQueue.PausingStream>(stream);
        using var reader = new StreamReader(stream);
        Assert.Equal("hello", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task PausingStream_delegates_seek_and_position_while_preserving_pause_and_cancel()
    {
        var job = RunningJob();
        var data = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        await using var seekable = new TransferQueue.PausingStream(new MemoryStream(data), job, job.Token);
        Assert.True(seekable.CanSeek);
        Assert.Equal(10, seekable.Seek(10, SeekOrigin.Begin));
        Assert.Equal(10, seekable.Position);
        seekable.Position = 16;
        Assert.Equal(16, seekable.Position);

        // Pause still blocks reads after seeking.
        job.Pause();
        var buffer = new byte[8];
        var pending = seekable.ReadAsync(buffer).AsTask();
        await Task.Delay(120);
        Assert.False(pending.IsCompleted);
        job.Resume();
        Assert.Equal(8, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(data[16..24], buffer);

        // Non-seekable inner stream stays CanSeek == false.
        await using var nonSeekable = new TransferQueue.PausingStream(new NonSeekableMemoryStream(data), job, job.Token);
        Assert.False(nonSeekable.CanSeek);
    }

    private sealed class NonSeekableMemoryStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    /// <summary>
    /// A move or copy inside a vault (CryptDrive's explorer's paste) is a job of its own: one item after the other, the
    /// item being moved and the items done shown as it goes, paused between two items, never waiting behind an upload,
    /// and the items that failed told once it is over (the others still done).
    /// </summary>
    [Fact]
    public async Task AMoveRunsItemByItemPausesBetweenItemsAndTellsWhatFailed()
    {
        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var queue = new TransferQueue(dispatcher!);
            // (an upload that never ends holds the queue: the move does not wait behind it)
            var blocker = queue.Enqueue(new TransferJob("big をアップロード", "", (_, token) => Task.Delay(Timeout.Infinite, token), "vault"));
            var done = new List<string>();
            var second = new TaskCompletionSource();
            IReadOnlyList<string>? failed = null;
            var told = new TaskCompletionSource();
            var job = dispatcher!.Invoke(() => queue.VaultItems(TransferKind.Move, "vault", "to",
            [
                new VaultItemStep("a.txt", _ => { lock (done) done.Add("a.txt"); return Task.CompletedTask; }),
                new VaultItemStep("b.txt", async _ => { await second.Task; lock (done) done.Add("b.txt"); }),
                new VaultItemStep("c.txt", _ => throw new IOException("gone")),
            ], failures => { failed = failures; told.TrySetResult(); }));
            Assert.Equal(TransferKind.Move, job.Kind);
            Assert.False(job.Queued);
            Assert.Equal("3 個の項目 を移動", job.Title);
            for (var wait = 0; job.Progress?.CurrentFile != "b.txt" && wait < 200; wait++) await Task.Delay(20);
            Assert.Equal(("b.txt", 1, 3), (job.Progress!.CurrentFile, job.Progress.ItemsDone, job.Progress.ItemsTotal));
            // Paused while "b.txt" moves: it ends, and nothing more starts until resumed.
            Assert.True(dispatcher.Invoke(job.Pause));
            second.SetResult();
            await Task.Delay(200);
            Assert.Equal(["a.txt", "b.txt"], done);
            Assert.True(job.IsActive);
            dispatcher.Invoke(() => job.Resume());
            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            await told.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(["c.txt: gone"], failed);
            Assert.Equal((3, 3), (job.Progress!.ItemsDone, job.Progress.ItemsTotal));
            Assert.True(blocker.IsActive);
            blocker.Cancel();
            await blocker.Finished.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    [Fact]
    public async Task Upload_reports_immediate_local_progress_and_starts_first_file_without_precreating_sibling_folders()
    {
        var sourceRoot = Path.Combine(_root, "nested-tree");
        for (var i = 1; i <= 6; i++)
        {
            var sub = Path.Combine(sourceRoot, $"dir{i}", "leaf");
            Directory.CreateDirectory(sub);
            await File.WriteAllBytesAsync(Path.Combine(sub, $"file{i}.bin"), new byte[1024]);
        }
        Directory.CreateDirectory(Path.Combine(sourceRoot, "empty-sib", "deep-empty"));

        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var listGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fs = new TrackingNestedFolderFs(listStarted: listStarted, listGate: listGate.Task);
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() => queue.Upload(
                fs,
                [new CryptDrive.Explorer.LocalTransferSource(sourceRoot, requireReceipt: false)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: false));

            // Initial progress must already be reported from local pre-count even while the very first remote ListAsync is blocked.
            await listStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var wait = 0; job.Progress is null && wait < 100; wait++) await Task.Delay(10);
            Assert.NotNull(job.Progress);
            var figures = CryptDrive.Windows.TransferProgressFigures.Of(job);
            Assert.False(figures.Counting);
            Assert.Equal(6UL, figures.ItemsTotal);
            Assert.Equal(6UL * 1024UL, figures.SizeTotal);
            Assert.Equal("nested-tree", job.Progress!.CurrentFile);
            Assert.Equal(0, fs.FilesWritten);

            listGate.SetResult();
            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(6, fs.FilesWritten);
            // File #1 must begin uploading after creating ONLY its 3 ancestor folders (not sibling folders dir2..dir6 or empty-sib).
            Assert.NotNull(fs.FoldersCreatedBeforeFirstFile);
            Assert.Equal(3, fs.FoldersCreatedBeforeFirstFile!.Count);
            Assert.Equal("nested-tree", fs.FoldersCreatedBeforeFirstFile[0]);
            Assert.DoesNotContain(fs.FoldersCreatedBeforeFirstFile, f => f.Contains("empty-sib", StringComparison.Ordinal));
            // Empty subfolders are still created with valid parent DirectoryKeys before completion.
            Assert.Contains("nested-tree/empty-sib", fs.CreatedFolders);
            Assert.Contains("nested-tree/empty-sib/deep-empty", fs.CreatedFolders);
            Assert.Equal(0, fs.WarmTreeCalls);
            Assert.Empty(fs.ParentKeyMismatches);
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    [Fact]
    public async Task Upload_merging_into_existing_folder_calls_WarmTreeAsync_once_while_showing_live_progress()
    {
        var sourceRoot = Path.Combine(_root, "ExistingTree");
        Directory.CreateDirectory(Path.Combine(sourceRoot, "Sub1"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "Sub2"));
        await File.WriteAllBytesAsync(Path.Combine(sourceRoot, "Sub1", "a.bin"), new byte[2048]);
        await File.WriteAllBytesAsync(Path.Combine(sourceRoot, "Sub2", "b.bin"), new byte[3072]);

        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var warmStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var warmGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var existingListings = new Dictionary<string, IReadOnlyList<CryptDrive.Explorer.VaultFsItem>>(StringComparer.Ordinal)
            {
                [""] = [new CryptDrive.Explorer.VaultFsItem("ExistingTree", "ExistingTree", true, 0, DateTime.UtcNow)],
                ["ExistingTree"] =
                [
                    new CryptDrive.Explorer.VaultFsItem("ExistingTree/Sub1", "Sub1", true, 0, DateTime.UtcNow),
                    new CryptDrive.Explorer.VaultFsItem("ExistingTree/Sub2", "Sub2", true, 0, DateTime.UtcNow),
                ],
                ["ExistingTree/Sub1"] = [],
                ["ExistingTree/Sub2"] = [],
            };
            var fs = new TrackingNestedFolderFs(warmStarted: warmStarted, warmGate: warmGate.Task, existingListings: existingListings);
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() => queue.Upload(
                fs,
                [new CryptDrive.Explorer.LocalTransferSource(sourceRoot, requireReceipt: false)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: false));

            // While WarmTreeAsync is running (before conflict scan or any file write), job.Progress is already live.
            await warmStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var wait = 0; job.Progress is null && wait < 100; wait++) await Task.Delay(10);
            Assert.NotNull(job.Progress);
            var figures = CryptDrive.Windows.TransferProgressFigures.Of(job);
            Assert.False(figures.Counting);
            Assert.Equal(2UL, figures.ItemsTotal);
            Assert.Equal(5120UL, figures.SizeTotal);
            Assert.Equal(0, fs.FilesWritten);

            warmGate.SetResult();
            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(1, fs.WarmTreeCalls);
            Assert.Equal(2, fs.FilesWritten);
            Assert.Empty(fs.ParentKeyMismatches);
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    [Fact]
    public async Task ScanUploadConflictsAsync_in_nested_destination_stops_at_MaxDepth()
    {
        const string destination = "A/B";
        const int baseDepth = 2; // "A/B" -> top-level item has 2 slashes ("A/B/d0")
        var maxLocalLevels = DriveNameCodec.MaxDepth - baseDepth; // d0..d{maxLocalLevels-1} are < MaxDepth; d{maxLocalLevels} is == MaxDepth

        // Build remote listings and matching local fake sources down to depth MaxDepth + 1.
        var listings = new Dictionary<string, IReadOnlyList<CryptDrive.Explorer.VaultFsItem>>(StringComparer.Ordinal);
        var listedPaths = new List<string>();
        string PathAt(int level) => destination + "/" + string.Join('/', Enumerable.Range(0, level + 1).Select(i => $"d{i}"));

        listings[destination] = [new CryptDrive.Explorer.VaultFsItem(PathAt(0), "d0", true, 0, DateTime.UtcNow)];
        for (var level = 0; level <= maxLocalLevels; level++)
        {
            var cur = PathAt(level);
            var items = new List<CryptDrive.Explorer.VaultFsItem>
            {
                new(PathAt(level + 1), $"d{level + 1}", true, 0, DateTime.UtcNow)
            };
            if (level == maxLocalLevels - 1)
                items.Add(new(cur + "/ok.txt", "ok.txt", false, 1, DateTime.UtcNow));
            if (level == maxLocalLevels)
                items.Add(new(cur + "/too-deep.txt", "too-deep.txt", false, 1, DateTime.UtcNow));
            listings[cur] = items;
        }

        FakeTransferSource BuildSource(int level)
        {
            if (level > maxLocalLevels) return new FakeTransferSource($"d{level}", true, []);
            var children = new List<CryptDrive.Explorer.ITransferSource> { BuildSource(level + 1) };
            if (level == maxLocalLevels - 1) children.Add(new FakeTransferSource("ok.txt", false, []));
            if (level == maxLocalLevels) children.Add(new FakeTransferSource("too-deep.txt", false, []));
            return new FakeTransferSource($"d{level}", true, children);
        }

        var fs = new TrackingNestedFolderFs(existingListings: listings);
        var conflicts = await TransferQueue.ScanUploadConflictsAsync(
            fs,
            [BuildSource(0)],
            destination,
            localOnly: [],
            entriesAsync: async (folder, ct) =>
            {
                lock (listedPaths) listedPaths.Add(folder);
                var items = await fs.ListAsync(folder, ct);
                return items.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
            });

        Assert.Single(conflicts);
        Assert.EndsWith("/ok.txt", conflicts[0], StringComparison.Ordinal);
        Assert.DoesNotContain(conflicts, c => c.EndsWith("/too-deep.txt", StringComparison.Ordinal));
        Assert.DoesNotContain(listedPaths, p => p.Count(c => c == '/') >= DriveNameCodec.MaxDepth);
    }

    private sealed class FakeTransferSource(string name, bool isDirectory, IReadOnlyList<CryptDrive.Explorer.ITransferSource> children) : CryptDrive.Explorer.ITransferSource
    {
        public string Name => name;
        public bool IsDirectory => isDirectory;
        public long Length => 0;
        public DateTime? ModifiedUtc => null;
        public string? LocalPath => null;
        public CryptDrive.Explorer.OpenedSource? Opened => null;
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(Stream.Null);
        public Task<IReadOnlyList<CryptDrive.Explorer.ITransferSource>> ChildrenAsync(CancellationToken cancellationToken) => Task.FromResult(children);
    }

    [Fact]
    public async Task Cut_upload_creates_empty_subfolders_before_local_cleanup_removes_source()
    {
        var vaultFolder = Directory.CreateDirectory(Path.Combine(_root, "cut-empty-vault")).FullName;
        await using var fs = new CryptDrive.Vault.BackendVaultFileSystem("cut-empty", "Vault", new CryptDrive.Vault.LocalFolderPassthroughBackend(vaultFolder));

        var sourceRoot = Path.Combine(_root, "cut-tree");
        Directory.CreateDirectory(Path.Combine(sourceRoot, "sub-with-file"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "empty-a", "empty-b"));
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "sub-with-file", "hello.txt"), "hello");

        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() => queue.Upload(
                fs,
                [new CryptDrive.Explorer.LocalTransferSource(sourceRoot, requireReceipt: true)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: true,
                provenOutside: true));

            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.Equal(0, job.KeptSources);
            Assert.NotNull(await fs.FindAsync("cut-tree/sub-with-file/hello.txt"));
            Assert.NotNull(await fs.FindAsync("cut-tree/empty-a"));
            Assert.NotNull(await fs.FindAsync("cut-tree/empty-a/empty-b"));
            Assert.False(Directory.Exists(sourceRoot));
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    [Fact]
    public async Task Empty_folder_only_upload_advances_item_progress_to_completion()
    {
        var sourceRoot = Path.Combine(_root, "empty-tree");
        Directory.CreateDirectory(Path.Combine(sourceRoot, "a"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "b", "c"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "d"));

        System.Windows.Threading.Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher; ready.Set(); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        try
        {
            var fs = new TrackingNestedFolderFs();
            var queue = new TransferQueue(dispatcher!);
            var job = dispatcher!.Invoke(() => queue.Upload(
                fs,
                [new CryptDrive.Explorer.LocalTransferSource(sourceRoot, requireReceipt: false)],
                "",
                ExistingFilePolicy.Overwrite,
                conflictingNames: null,
                deleteSources: false));

            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Completed, job.State);
            Assert.NotNull(job.Progress);
            Assert.Equal(0L, job.Progress!.BytesTotal);
            Assert.Equal(5, job.Progress.ItemsTotal);
            Assert.Equal(5, job.Progress.ItemsDone);
            Assert.Equal(100.0, CryptDrive.Windows.TransferProgressFigures.Of(job).Percent);
            Assert.True(fs.MaxConcurrentFolderCreates >= 2, $"expected depth-level concurrency >= 2 for empty folders, observed {fs.MaxConcurrentFolderCreates}");
            Assert.Empty(fs.ParentKeyMismatches);
        }
        finally { dispatcher!.InvokeShutdown(); }
    }

    /// <summary>S2-7: Windows ends the session while "Replace or skip files" is open: the upload stops at once, though the window's thread is the one that waits for it (never the whole timeout).</summary>
    [Fact]
    public async Task The_session_ending_stops_an_upload_that_waits_for_the_conflict_dialog_at_once()
    {
        var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>();
        var thread = new Thread(() => { ready.SetResult(System.Windows.Threading.Dispatcher.CurrentDispatcher); System.Windows.Threading.Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task;
        try
        {
            var file = Path.Combine(_root, "same.txt");
            Directory.CreateDirectory(_root);
            await File.WriteAllTextAsync(file, "incoming");
            var fs = new TrackingNestedFolderFs(existingListings: new Dictionary<string, IReadOnlyList<CryptDrive.Explorer.VaultFsItem>> { [""] = [new("same.txt", "same.txt", false, 1, DateTime.UtcNow)] });
            var queue = new TransferQueue(dispatcher);
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialog = dispatcher.Invoke(() => new System.Windows.Threading.DispatcherFrame());
            var job = dispatcher.Invoke(() => queue.Upload(fs, [new CryptDrive.Explorer.LocalTransferSource(file, requireReceipt: false)], "", ExistingFilePolicy.Skip, conflictingNames: null, deleteSources: false,
                resolveConflicts: (_, ct) => dispatcher.InvokeAsync(() =>
                {
                    opened.TrySetResult();
                    System.Windows.Threading.Dispatcher.PushFrame(dialog);
                    return (ExistingFilePolicy?)null;
                }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task));
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var stopped = await dispatcher.InvokeAsync(() =>
            {
                queue.StopAllForSessionEnding(TimeSpan.FromSeconds(3));
                return job.WorkStopped.IsCompleted;
            });
            Assert.True(stopped, "the upload still waited for the dialog when the session's time was up");
            dialog.Continue = false;
            await job.Finished.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(TransferState.Canceled, job.State);
            Assert.Equal(0, fs.FilesWritten);
        }
        finally { dispatcher.InvokeShutdown(); }
    }

    private sealed class TrackingNestedFolderFs(
        TaskCompletionSource? folderStarted = null,
        Task? folderGate = null,
        TaskCompletionSource? listStarted = null,
        Task? listGate = null,
        TaskCompletionSource? warmStarted = null,
        Task? warmGate = null,
        IReadOnlyDictionary<string, IReadOnlyList<CryptDrive.Explorer.VaultFsItem>>? existingListings = null) : CryptDrive.Explorer.IVaultFileSystem
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CryptDrive.Explorer.DirectoryKey> _keys =
            new(StringComparer.Ordinal) { [""] = new("fs", CryptDrive.Explorer.DirectoryKey.Top) };
        private readonly object _logLock = new();
        public readonly System.Collections.Concurrent.ConcurrentBag<string> ParentKeyMismatches = [];
        public List<string> CreatedFolders { get; } = [];
        public List<string>? FoldersCreatedBeforeFirstFile { get; private set; }
        private int _active;
        public int MaxConcurrentFolderCreates;
        public int FilesWritten;
        public int WarmTreeCalls;

        public string FsId => "fs";
        public string DisplayName => "Vault";
        public event Action<string>? Changed { add { } remove { } }

        public async Task WarmTreeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref WarmTreeCalls);
            warmStarted?.TrySetResult();
            if (warmGate is not null) await warmGate.WaitAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<CryptDrive.Explorer.VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default)
        {
            listStarted?.TrySetResult();
            if (listGate is not null) await listGate.WaitAsync(cancellationToken);
            if (existingListings is not null && existingListings.TryGetValue(folder, out var items)) return items;
            return [];
        }

        public Task<CryptDrive.Explorer.VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<CryptDrive.Explorer.VaultFsItem?>(null);
        public Task CreateFolderAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<CryptDrive.Explorer.DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken cancellationToken = default) =>
            Task.FromResult<CryptDrive.Explorer.DirectoryKey?>(_keys.TryGetValue(folder, out var key) ? key : null);

        public async Task<CryptDrive.Explorer.DirectoryKey?> CreateFolderInAsync(string path, CryptDrive.Explorer.DirectoryKey? parent, CancellationToken cancellationToken)
        {
            folderStarted?.TrySetResult();
            if (folderGate is not null) await folderGate.WaitAsync(cancellationToken);
            var parentPath = VaultStorage.Parent(path);
            if (!_keys.TryGetValue(parentPath, out var expected) || parent != expected)
                ParentKeyMismatches.Add($"{path}: expected parent {expected}, got {parent}");
            var current = Interlocked.Increment(ref _active);
            int max;
            while (current > (max = Volatile.Read(ref MaxConcurrentFolderCreates)))
                Interlocked.CompareExchange(ref MaxConcurrentFolderCreates, current, max);
            try
            {
                await Task.Delay(30, cancellationToken);
                var created = new CryptDrive.Explorer.DirectoryKey(FsId, "id:" + path);
                _keys[path] = created;
                lock (_logLock) CreatedFolders.Add(path);
                return created;
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        public async Task<CryptDrive.Explorer.VaultFsItem?> WriteConfirmedAsync(string path, CryptDrive.Explorer.ITransferSource source, CryptDrive.Explorer.DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null)
        {
            lock (_logLock) FoldersCreatedBeforeFirstFile ??= [.. CreatedFolders];
            var parentPath = VaultStorage.Parent(path);
            if (!_keys.TryGetValue(parentPath, out var expected) || into != expected)
                ParentKeyMismatches.Add($"file {path}: expected parent {expected}, got {into}");
            await using var stream = await source.OpenReadAsync(cancellationToken);
            await stream.CopyToAsync(Stream.Null, cancellationToken);
            Interlocked.Increment(ref FilesWritten);
            return new CryptDrive.Explorer.VaultFsItem(path, VaultStorage.Name(path), false, source.Length, DateTime.UtcNow, "v1", "o1");
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<Stream>(Stream.Null);
        public Task WriteAsync(string path, CryptDrive.Explorer.ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingStorage(IVaultStorage inner) : IVaultStorage
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> FindCounts = new(StringComparer.Ordinal);
        public string Location => inner.Location;
        public bool IsRemote => inner.IsRemote;
        public StorageEntry? Find(string path) { FindCounts.AddOrUpdate(path, 1, (_, n) => n + 1); return inner.Find(path); }
        public Task<StorageEntry?> FindAsync(string path, CancellationToken cancellationToken = default) { FindCounts.AddOrUpdate(path, 1, (_, n) => n + 1); return inner.FindAsync(path, cancellationToken); }
        public IReadOnlyList<StorageEntry> List(string directory) => inner.List(directory);
        public Task<IReadOnlyList<StorageEntry>> ListAsync(string directory, CancellationToken cancellationToken = default) => inner.ListAsync(directory, cancellationToken);
        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
        public Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default) => inner.ReadAllBytesAsync(path, cancellationToken);
        public Task<byte[]> ReadSmallAsync(string path, CancellationToken cancellationToken = default) => inner.ReadSmallAsync(path, cancellationToken);
        public Task<IStorageReadSession> OpenReadSessionAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => inner.OpenReadSessionAsync(path, expectedVersion, cancellationToken);
        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);
        public Task WriteAllBytesAsync(string path, byte[] content, CancellationToken cancellationToken = default) => inner.WriteAllBytesAsync(path, content, cancellationToken);
        public Task WriteAsync(string path, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken) => inner.WriteAsync(path, length, modifiedUtc, write, cancellationToken);
        public Task<MutationResult> MutateAsync(StorageTarget expected, StorageMutation change, CancellationToken cancellationToken) => inner.MutateAsync(expected, change, cancellationToken);
        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => inner.CreateDirectoryAsync(path, cancellationToken);
        public void Forget(string path) => inner.Forget(path);
        public void Delete(string path) => inner.Delete(path);
        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteAsync(path, cancellationToken);
        public Task<bool> DeleteEmptyDirectoryAsync(string path, string? allowedFile = null, CancellationToken cancellationToken = default) => inner.DeleteEmptyDirectoryAsync(path, allowedFile, cancellationToken);
        public void Move(string oldPath, string newPath) => inner.Move(oldPath, newPath);
        public Task MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public void Dispose() => inner.Dispose();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}

// ---------------------------------------------------------------- TransferSafetyGuardsTests.cs
/// <summary>
/// Regression tests for <see cref="TransferShutdownGuard"/> OS shutdown / Restart Manager
/// (<c>WM_QUERYENDSESSION</c> / <c>WM_ENDSESSION</c> / <c>ENDSESSION_CLOSEAPP</c>) safety coordination.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TransferSafetyGuardsTests
{
    [Fact]
    public void RuleC_ShutdownGuard_blocks_query_when_active_preserves_on_cancel_and_cleans_up_on_forced_end()
    {
        var mainHwnd = new IntPtr(0x1001);
        var progressHwnd = new IntPtr(0x2002);
        var hasUnfinished = false;
        var exiting = false;
        var endSessionCalls = 0;
        var created = new List<(IntPtr Hwnd, string Reason)>();
        var destroyed = new List<IntPtr>();

        using var guard = new TransferShutdownGuard(
            () => hasUnfinished,
            () => exiting,
            () => [mainHwnd, progressHwnd],
            () => endSessionCalls++,
            (h, r) => { created.Add((h, r)); return true; },
            h => { destroyed.Add(h); return true; });

        // Idle: WM_QUERYENDSESSION is NOT blocked, ShouldCancelSessionEnding is false.
        var handled = false;
        _ = guard.HandleWindowMessage(mainHwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, IntPtr.Zero, ref handled);
        Assert.False(handled);
        Assert.False(guard.ShouldCancelSessionEnding());
        Assert.Empty(created);

        // Active (including paused unfinished transfers): registers ShutdownBlockReasonCreate on both HWNDs.
        hasUnfinished = true;
        guard.Update();
        Assert.True(guard.IsBlocking);
        Assert.Equal(2, created.Count);
        Assert.Equal(TransferShutdownGuard.ReasonText, created[0].Reason);
        Assert.Equal(mainHwnd, created[0].Hwnd);
        Assert.Equal(progressHwnd, created[1].Hwnd);

        // WM_QUERYENDSESSION returns FALSE (IntPtr.Zero) with handled = true, and does NOT end session.
        handled = false;
        var queryResult = guard.HandleWindowMessage(mainHwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, IntPtr.Zero, ref handled);
        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, queryResult);
        Assert.True(guard.ShouldCancelSessionEnding());
        Assert.Equal(0, endSessionCalls);

        // User clicks Cancel on Windows' shutdown screen -> WM_ENDSESSION(wParam == 0) preserves active transfers!
        handled = false;
        _ = guard.HandleWindowMessage(mainHwnd, TransferShutdownGuard.WmEndSession, IntPtr.Zero, IntPtr.Zero, ref handled);
        Assert.Equal(0, endSessionCalls);
        Assert.True(guard.IsBlocking);
        Assert.Empty(destroyed);

        // User clicks Shut down anyway -> WM_ENDSESSION(wParam != 0) releases block reasons and runs EndSession cleanup!
        _ = guard.HandleWindowMessage(mainHwnd, TransferShutdownGuard.WmEndSession, new IntPtr(1), IntPtr.Zero, ref handled);
        Assert.Equal(1, endSessionCalls);
        Assert.False(guard.IsBlocking);
        Assert.Contains(mainHwnd, destroyed);
        Assert.Contains(progressHwnd, destroyed);
    }

    [Fact]
    public void RuleC_ShutdownGuard_does_not_block_on_ENDSESSION_CRITICAL_and_runs_cleanup_immediately()
    {
        var hwnd = new IntPtr(0x4004);
        var endSessionCalls = 0;
        var destroyed = new List<IntPtr>();

        using var guard = new TransferShutdownGuard(
            () => true,
            () => false,
            () => [hwnd],
            () => endSessionCalls++,
            (_, _) => true,
            h => { destroyed.Add(h); return true; });

        guard.Update();
        Assert.True(guard.IsBlocking);

        var handled = false;
        _ = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCritical), ref handled);
        Assert.False(handled);
        Assert.False(guard.IsBlocking);
        Assert.Equal(1, endSessionCalls);
        Assert.Contains(hwnd, destroyed);
    }

    [Fact]
    public void RuleC_ShutdownGuard_handles_ENDSESSION_CLOSEAPP_for_intentional_update_restart_and_blocks_unexpected_transfers()
    {
        var hwnd = new IntPtr(0x5005);
        var hasUnfinished = true;
        var applyingUpdate = false;
        var events = new List<string>();

        using var guard = new TransferShutdownGuard(
            () => hasUnfinished,
            () => false,
            () => [hwnd],
            () => events.Add("EndSession"),
            (_, _) => true,
            _ => true,
            isApplyingUpdate: () => applyingUpdate,
            onCloseAppRestart: () => events.Add("CloseAppRestart"));

        guard.Update();
        Assert.True(guard.IsBlocking);

        // 1. External Restart Manager CLOSEAPP while transfers are active and NOT applying in-app update -> BLOCKED (returns 0).
        var handled = false;
        var blockedResult = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, blockedResult);
        Assert.True(guard.ShouldCancelSessionEnding());
        Assert.Empty(events);

        // 2. Even while ApplyingUpdate is true, unfinished transfers MUST still veto BOTH WM_QUERYENDSESSION and ShouldCancelSessionEnding:
        //    - Unexpected full system shutdown (lParam == 0) is blocked.
        applyingUpdate = true;
        handled = false;
        var sysShutdownResult = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, IntPtr.Zero, ref handled);
        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, sysShutdownResult);
        Assert.True(guard.ShouldCancelSessionEnding());

        //    - ENDSESSION_CLOSEAPP query is ALSO vetoed while unfinished transfers exist (100% agreement with SessionEnding).
        handled = false;
        var closeAppBlocked = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, closeAppBlocked);
        Assert.True(guard.ShouldCancelSessionEnding());
        Assert.True(guard.IsBlocking);
        Assert.Empty(events);

        // 3. Canceled WM_ENDSESSION (wParam == 0) while unfinished transfers exist restores IsBlocking via Update()
        //    and runs neither EndSession nor CloseAppRestart.
        guard.Release();
        Assert.False(guard.IsBlocking);
        handled = false;
        _ = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.True(guard.IsBlocking);
        Assert.Empty(events);

        // 4. Once unfinished transfers finish (hasUnfinished == false) during intentional ApplyingUpdate:
        //    - ShouldCancelSessionEnding is false, and ENDSESSION_CLOSEAPP explicitly returns TRUE (1) and releases block reason.
        hasUnfinished = false;
        Assert.False(guard.ShouldCancelSessionEnding());
        handled = false;
        var closeAppAllowed = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.True(handled);
        Assert.Equal(new IntPtr(1), closeAppAllowed);
        Assert.False(guard.IsBlocking);
        Assert.Empty(events);

        // 5. Confirmed WM_ENDSESSION (wParam != 0) with ENDSESSION_CLOSEAPP runs EndSession first, then CloseAppRestart.
        _ = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmEndSession, new IntPtr(1), new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.Equal(["EndSession", "CloseAppRestart"], events);

        // 6. Confirmed WM_ENDSESSION (wParam != 0) WITHOUT ENDSESSION_CLOSEAPP runs EndSession only (not CloseAppRestart).
        events.Clear();
        _ = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmEndSession, new IntPtr(1), IntPtr.Zero, ref handled);
        Assert.Equal(["EndSession"], events);
    }
}

// ---------------------------------------------------------------- UploadChecksTests.cs
/// <summary>What is checked before a direct upload, shared by the dialog and the paste into a vault folder.</summary>
public sealed class UploadChecksTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CryptDriveTests-" + Guid.NewGuid().ToString("N"));
    private readonly VaultProfile _vault;

    public UploadChecksTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Vault", "docs"));
        Directory.CreateDirectory(Path.Combine(_root, "Elsewhere"));
        File.WriteAllText(Path.Combine(_root, "Elsewhere", "a.txt"), "a");
        _vault = new VaultProfile { Name = "Work", ExplorerSync = true, SyncFolder = Path.Combine(_root, "Vault") + "\\" };
    }

    [Fact]
    public void TheExplorerFolderTellsTheVaultAndTheFolderInIt()
    {
        var vaults = new[] { new VaultProfile { Name = "Hidden", ExplorerSync = false, SyncFolder = Path.Combine(_root, "Vault") }, _vault };
        Assert.Equal((_vault, ""), VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Vault")));
        Assert.Equal((_vault, ""), VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Vault") + "\\"));
        Assert.Equal((_vault, "docs/2026"), VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Vault", "docs", "2026")));
        Assert.Equal((_vault, "DOCS"), VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "VAULT", "DOCS")));
        Assert.Null(VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Vault2")));
        Assert.Null(VaultCatalog.ExplorerFolderOf(vaults, Path.Combine(_root, "Elsewhere")));
    }

    [Fact]
    public void TheSourcesAreRefusedWhenMissingAWholeDriveOrAlreadyInAVault()
    {
        var profiles = new[] { _vault };
        Assert.Null(UploadChecks.SourceProblem([Path.Combine(_root, "Elsewhere", "a.txt"), Path.Combine(_root, "Elsewhere")], profiles));
        Assert.Equal("送るものがありません", UploadChecks.SourceProblem([], profiles)?.Title);
        Assert.Equal("見つかりません", UploadChecks.SourceProblem([Path.Combine(_root, "missing.txt")], profiles)?.Title);
        Assert.Equal("ドライブ全体は送れません", UploadChecks.SourceProblem([Path.GetPathRoot(_root)!.TrimEnd('\\')], profiles)?.Title);
        var inside = UploadChecks.SourceProblem([Path.Combine(_root, "Vault", "docs")], profiles);
        Assert.Equal("すでにドライブの中にあります", inside?.Title);
        Assert.Contains("Work", inside?.Message);
    }

    /// <summary>
    /// B6 (Sol #4): an item of a vault's Windows Explorer folder spelled so that its path does not start with the folder
    /// ("\\?\C:\…", a subst drive standing for the folder) is inside it all the same, by what its folders are: refused with
    /// the same message, never uploaded and then deleted. A source outside is proven outside; one whose folders cannot be
    /// read is sent but not proven outside (a cut keeps it).
    /// </summary>
    [Fact]
    public void AnAliasOfTheVaultsFolderIsInsideByWhatItIs()
    {
        var profiles = new[] { _vault };
        var placeholder = Path.Combine(_root, "Vault", "docs", "p.txt");
        File.WriteAllText(placeholder, "p");
        // "\\?\": the same file under a path that does not start with the vault's folder.
        var extended = @"\\?\" + placeholder;
        Assert.Null(VaultCatalog.ExplorerFolderOf(profiles, extended));
        var refused = UploadChecks.SourceProblem([extended], profiles, out var proven);
        Assert.Equal("すでにドライブの中にあります", refused?.Title);
        Assert.Contains("Work", refused?.Message);
        Assert.False(proven);
        // (the folder itself under that spelling, too)
        Assert.Equal("すでにドライブの中にあります", UploadChecks.SourceProblem([@"\\?\" + Path.Combine(_root, "Vault")], profiles)?.Title);
        // A file of elsewhere: outside, proven.
        Assert.Null(UploadChecks.SourceProblem([Path.Combine(_root, "Elsewhere", "a.txt")], profiles, out proven));
        Assert.True(proven);

        // A subst drive's spelling: "Alias" stands for the vault's folder (it is that folder, as S:\ is under subst).
        var alias = Path.Combine(_root, "Alias");
        Directory.CreateDirectory(Path.Combine(alias, "docs"));
        File.WriteAllText(Path.Combine(alias, "docs", "q.txt"), "q");
        var vaultFolder = Path.Combine(_root, "Vault");
        UploadChecks.IdentityForTesting.Value = (path, directory) =>
            CryptDrive.Windows.FileHandles.IdentityOf(string.Equals(path.TrimEnd('\\'), alias, StringComparison.OrdinalIgnoreCase) ? vaultFolder : path, directory);
        try
        {
            Assert.Equal("すでにドライブの中にあります", UploadChecks.SourceProblem([Path.Combine(alias, "docs", "q.txt")], profiles, out proven)?.Title);
            Assert.False(proven);
            // A folder above the vault's, under another spelling: it holds the vault.
            UploadChecks.IdentityForTesting.Value = (path, directory) =>
                CryptDrive.Windows.FileHandles.IdentityOf(string.Equals(path.TrimEnd('\\'), alias, StringComparison.OrdinalIgnoreCase) ? _root : path, directory);
            Assert.Equal("ドライブのフォルダーを含むフォルダーは送れません", UploadChecks.SourceProblem([alias], profiles)?.Title);
            // A folder above the source that cannot be read: sent, but not proven outside.
            var elsewhere = Path.Combine(_root, "Elsewhere");
            UploadChecks.IdentityForTesting.Value = (path, directory) =>
                string.Equals(path.TrimEnd('\\'), elsewhere, StringComparison.OrdinalIgnoreCase) ? null : CryptDrive.Windows.FileHandles.IdentityOf(path, directory);
            Assert.Null(UploadChecks.SourceProblem([Path.Combine(elsewhere, "a.txt")], profiles, out proven));
            Assert.False(proven);
        }
        finally { UploadChecks.IdentityForTesting.Value = null; }
    }

    [Fact]
    public void TheDestinationIsNormalizedAndChecked()
    {
        Assert.Equal("", UploadChecks.NormalizeDestination(" / "));
        Assert.Equal("docs/2026", UploadChecks.NormalizeDestination("\\docs\\2026/"));
        Assert.Equal("docs/photos", UploadChecks.NormalizeDestination("docs//photos"));
        Assert.Throws<ArgumentException>(() => UploadChecks.NormalizeDestination("docs/a:b"));
        Assert.Equal("Work", UploadChecks.DestinationName(_vault, ""));
        Assert.Equal("2026", UploadChecks.DestinationName(_vault, "docs/2026"));
        Assert.Equal("a/b", UploadChecks.Combine("a", "b"));
        Assert.Equal("b", UploadChecks.Combine("", "b"));
    }

    [Fact]
    public async Task HashingReadStream_and_HashingSource_compute_exact_sha256_and_byte_count()
    {
        var payload = "plaindrive-hashing-receipt-verification"u8.ToArray();
        var expectedSha = System.Security.Cryptography.SHA256.HashData(payload);
        var path = Path.Combine(_root, "sent-content.bin");
        File.WriteAllBytes(path, payload);

        var source = new HashingSource(new CryptDrive.Explorer.LocalTransferSource(path));
        Assert.Null(source.Sent);
        await using (var stream = await source.OpenReadAsync(CancellationToken.None))
        {
            var hs = Assert.IsType<HashingReadStream>(stream);
            var buf = new byte[11];
            var total = 0;
            while (await hs.ReadAsync(buf) is > 0 and var n) total += n;
            Assert.Equal(payload.Length, total);
            Assert.Equal(payload.Length, hs.Count);
        }
        Assert.NotNull(source.Sent);
        Assert.Equal(payload.Length, source.Sent!.Value.Count);
        Assert.Equal(expectedSha, source.Sent.Value.Sha256);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
