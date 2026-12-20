#pragma warning disable WPF0001 // (WPF's Windows 11 theme, as the app uses it, is marked experimental)
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// PlainDrive's 5 Japanese Microsoft Store screenshots (1920 x 1080, 24-bit opaque RGB PNGs, zero alpha),
/// adapted directly from CryptDrive's proven off-screen screenshot foundation (<c>0da4fc5:StoreScreenshots.cs</c>).
/// Fast no-op unless <c>PLAINDRIVE_STORE_SHOTS</c> names the output directory (e.g. <c>artifacts\store-assets\ja-jp</c>).
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class StoreScreenshots : IDisposable
{
    private const string FolderVariable = "PLAINDRIVE_STORE_SHOTS";
    private const double Scale = 1.3;
    private readonly string _root = Path.Combine(TestIsolation.Root, "screenshots", Guid.NewGuid().ToString("N"));

    internal static readonly string[] ExpectedFiles =
    [
        "Screenshot-1-drives-ja.png",
        "Screenshot-2-explorer-transfer-ja.png",
        "Screenshot-3-drive-settings-ja.png",
        "Screenshot-4-demo-drive-ja.png",
        "Screenshot-5-tray-flyout-ja.png"
    ];

    private static string? JapaneseTypeName(string name, bool isDirectory)
    {
        var kind = isDirectory ? "folder" : Path.GetExtension(name).ToLowerInvariant();
        return kind switch
        {
            "folder" => "ファイル フォルダー",
            ".url" => "インターネット ショートカット",
            ".xlsx" => "Microsoft Excel ワークシート",
            ".docx" => "Microsoft Word 文書",
            ".pdf" => "PDF ファイル",
            ".txt" => "テキスト ドキュメント",
            ".zip" => "圧縮 (zip 形式) フォルダー",
            ".jpg" => "JPG ファイル",
            ".png" => "PNG ファイル",
            ".mp4" => "MP4 ファイル",
            _ => null
        };
    }

    [Fact]
    public void Draws_the_store_listings_screenshots()
    {
        if (Environment.GetEnvironmentVariable(FolderVariable) is not { Length: > 0 } output) return;
        Directory.CreateDirectory(output);

        var myDriveFolder = Path.Combine(_root, "sample-mydrive");
        var workDriveFolder = Path.Combine(_root, "sample-work");
        var explorerParent = Path.Combine(_root, "explorer");
        var workSyncFolder = Path.Combine(explorerParent, "マイドライブ (仕事用)");
        Directory.CreateDirectory(myDriveFolder);
        Directory.CreateDirectory(workDriveFolder);
        Directory.CreateDirectory(workSyncFolder);

        FillMyDrive(myDriveFolder);
        FillWorkDrive(workDriveFolder);

        var myDriveLocation = VaultStorage.GoogleDrivePrefix + "shot-mydrive-" + Guid.NewGuid().ToString("N");
        var workDriveLocation = VaultStorage.GoogleDrivePrefix + "shot-work-" + Guid.NewGuid().ToString("N");
        DriveBackendFactory.RegisterForTesting(myDriveLocation, () => new LocalFolderPassthroughBackend(myDriveFolder));
        DriveBackendFactory.RegisterForTesting(workDriveLocation, () => new LocalFolderPassthroughBackend(workDriveFolder));

        var myDrive = new VaultProfile
        {
            Id = "shot-mydrive",
            Name = "マイドライブ",
            EncryptedFolder = myDriveLocation,
            DrivePath = "/マイドライブ",
            AccountEmail = "sato.yuki@example.com",
            UsbDriveMount = true,
            UsbDriveLetter = "Z",
            IsMyDriveRoot = true
        };
        var workDrive = new VaultProfile
        {
            Id = "shot-work",
            Name = "マイドライブ (仕事用)",
            EncryptedFolder = workDriveLocation,
            DrivePath = "/マイドライブ",
            AccountEmail = "work@example.com",
            ExplorerSync = true,
            SyncFolder = workSyncFolder,
            IsMyDriveRoot = true
        };

        var settingsPath = Path.Combine(_root, "settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        var signedInRegistry = new GoogleAccountRegistry(null, null);
        signedInRegistry.AddForTesting("sato.yuki@example.com", sub: "sub-yuki-sato");
        signedInRegistry.AddForTesting("work@example.com", sub: "sub-work-studio");
        GoogleAccounts.ForTesting.Value = signedInRegistry;
        DriveSpace.SetForTesting((2L << 40, 312L << 30));
        MsixPackage.KindForTesting.Value = PackageKind.Store;
        StoreLicense.LicensedForTesting.Value = true;
        VaultCatalog.IsDevModeForTesting.Value = false;
        VaultCatalog.ExperimentalFeaturesForTesting.Value = false;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
        DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>(StringComparer.Ordinal)
        {
            [myDrive.Id] = 'Z'
        };

        new AppSettings
        {
            Vaults = [myDrive, workDrive],
            Theme = "",
            Language = "ja",
            ShowGoogleDocsShortcuts = true
        }.Save();

        var previousTheme = AppTheme.Current;
        try
        {
            OnSta(() =>
            {
                try
                {
                    AppSettings.PathForTesting.Value = settingsPath;
                    GoogleAccounts.ForTesting.Value = signedInRegistry;
                    MsixPackage.KindForTesting.Value = PackageKind.Store;
                    StoreLicense.LicensedForTesting.Value = true;
                    VaultCatalog.IsDevModeForTesting.Value = false;
                    VaultCatalog.ExperimentalFeaturesForTesting.Value = false;
                    DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
                    DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>(StringComparer.Ordinal)
                    {
                        [myDrive.Id] = 'Z'
                    };
                    CryptDriveWindow.SuppressAutoSetupPopupForTesting.Value = true;
                    CryptDriveWindow.ShownFolderForTesting = shown =>
                        shown.Replace(explorerParent, @"C:\Users\you\PlainDrive", StringComparison.OrdinalIgnoreCase);

                    Loc.SetForTesting("ja");
                    Thread.CurrentThread.CurrentCulture = new CultureInfo(UiFonts.Tag("ja"));
                    ShellIcons.TypeNameForTesting = JapaneseTypeName;

                    AppTheme.Start(AppTheme.Light);
                    var theme = ThemeMode.Light;
                    const bool dark = false;

                    NativeUnlock.ResetForTesting();
                    NativeUnlock.Connect(myDrive);
                    NativeUnlock.Connect(workDrive);

                    using var workProvider = new CloudFilesProvider(workSyncFolder, new LocalFolderPassthroughBackend(workDriveFolder));

                    // 1. Main Drives page ("ドライブ") with マイドライブ (virtual USB Z:\) & 仕事・制作データ (Explorer standard)
                    // 3. Drive Settings dialog over Drives page showing 仮想 USB ドライブとしてマウント (Z:)
                    {
                        var window = NewWindow(workDrive.Id, workProvider, theme);
                        try
                        {
                            Save(Draw(window, CryptDriveWindow.Page.Vaults, vaultId: null, theme, dark, windowHeight: 688),
                                Path.Combine(output, "Screenshot-1-drives-ja.png"));
                            Save(Draw(window, CryptDriveWindow.Page.Vaults, vaultId: myDrive.Id, theme, dark),
                                Path.Combine(output, "Screenshot-3-drive-settings-ja.png"));
                        }
                        finally
                        {
                            window.AllowClose = true;
                            window.Close();
                        }
                    }

                    // 2. Dedicated Explorer + Active Transfer Window (speed waveform graph)
                    // 5. Notification Area Flyout over Explorer
                    {
                        const double explorerWidth = VaultExplorerWindow.DefaultWidth;
                        const double explorerHeight = VaultExplorerWindow.DefaultHeight;
                        var explorer = DrawExplorer(myDrive, theme);

                        var transfer = DrawTransferWindow(myDrive, theme);
                        Save(Compose(explorer, explorerWidth, explorerHeight, dark, transfer, bottomRightInside: true),
                            Path.Combine(output, "Screenshot-2-explorer-transfer-ja.png"));

                        var flyout = DrawFlyout(myDrive, workDrive, theme, workProvider);
                        Save(Compose(explorer, explorerWidth, explorerHeight, dark, flyout, cornered: true),
                            Path.Combine(output, "Screenshot-5-tray-flyout-ja.png"));
                    }

                    // 4. Pre-purchase unlicensed view: built-in デモドライブ (閲覧専用デモ) & free OAuth check guidance
                    {
                        var emptyRegistry = new GoogleAccountRegistry(null, null);
                        StoreLicense.LicensedForTesting.Value = false;
                        GoogleAccounts.ForTesting.Value = emptyRegistry;
                        GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "no-google-client.json");
                        DemoVault.EnsureInitializedAndUnlocked();

                        var demoWindow = new CryptDriveWindow(_ => null, () => []) { ThemeMode = theme };
                        UseLanguage(demoWindow);
                        try
                        {
                            Save(Draw(demoWindow, CryptDriveWindow.Page.Vaults, vaultId: null, theme, dark),
                                Path.Combine(output, "Screenshot-4-demo-drive-ja.png"));
                        }
                        finally
                        {
                            demoWindow.AllowClose = true;
                            demoWindow.Close();
                            GoogleAuth.ClientFileForTesting.Value = null;
                            GoogleAccounts.ForTesting.Value = signedInRegistry;
                            StoreLicense.LicensedForTesting.Value = true;
                        }
                    }
                }
                finally
                {
                    Loc.SetForTesting(Loc.Source);
                    ShellIcons.TypeNameForTesting = null;
                    CryptDriveWindow.ShownFolderForTesting = null;
                    CryptDriveWindow.SuppressAutoSetupPopupForTesting.Value = false;
                    NativeUnlock.ResetForTesting();
                }
            });

            foreach (var name in ExpectedFiles)
                Assert.True(File.Exists(Path.Combine(output, name)), $"Missing expected Store screenshot: {name}");
        }
        finally
        {
            AppTheme.Start(previousTheme);
            MsixPackage.KindForTesting.Value = null;
            StoreLicense.LicensedForTesting.Value = null;
            VaultCatalog.IsDevModeForTesting.Value = null;
            VaultCatalog.ExperimentalFeaturesForTesting.Value = null;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = null;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = null;
            AppSettings.PathForTesting.Value = null;
            GoogleAuth.ClientFileForTesting.Value = null;
            GoogleAccounts.ForTesting.Value = null;
            GoogleAccount.SignedInForTesting.Value = null;
            DriveSpace.SetForTesting(null);
            DriveBackendFactory.ClearForTesting();
            DemoVault.LockAndCleanUpOnLicense();
            NativeUnlock.ResetForTesting();
        }
    }

    private static void OnSta(Action draw)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { draw(); }
            catch (Exception error) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(3)), "the screenshots were not drawn in time");
        failure?.Throw();
    }

    private static CryptDriveWindow NewWindow(string workDriveId, CloudFilesProvider workProvider, ThemeMode theme)
    {
        var window = new CryptDriveWindow(id => id == workDriveId ? workProvider : null, () => [workProvider]) { ThemeMode = theme };
        UseLanguage(window);
        return window;
    }

    private static void UseLanguage(Window window) => UiFonts.Apply(window);

    private static void Pump()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        Thread.Sleep(20);
    }

    private static void FillMyDrive(string root)
    {
        var baseTime = new DateTime(2026, 11, 24, 14, 30, 0, DateTimeKind.Utc);
        foreach (var folder in new[] { "仕事", "写真", "確定申告 2026" })
        {
            var dir = Path.Combine(root, folder);
            Directory.CreateDirectory(dir);
            Directory.SetLastWriteTimeUtc(dir, baseTime.AddDays(-2));
        }

        WriteFile(Path.Combine(root, "企画書_2026.url"),
            DriveNameCodec.BuildInternetShortcutBytes("sample-gdoc-plan", "https://docs.google.com/document/d/sample-gdoc-plan/edit"),
            baseTime.AddHours(-3));
        WriteFile(Path.Combine(root, "家計簿 2026.txt"), new byte[12_800], baseTime.AddDays(-1));
        WriteFile(Path.Combine(root, "契約書.zip"), new byte[389_120], baseTime.AddDays(-3));
        WriteFile(Path.Combine(root, "旅行の動画.mp4"), new byte[8_400_000], baseTime.AddDays(-6));
        WriteFile(Path.Combine(root, "家族写真.jpg"), new byte[1_240_000], baseTime.AddDays(-9));
    }

    private static void FillWorkDrive(string root)
    {
        var baseTime = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(Path.Combine(root, "デザイン案"));
        WriteFile(Path.Combine(root, "進行表.url"),
            DriveNameCodec.BuildInternetShortcutBytes("sample-gsheet-schedule", "https://docs.google.com/spreadsheets/d/sample-gsheet-schedule/edit"),
            baseTime);
        WriteFile(Path.Combine(root, "納品データ.zip"), new byte[640_000], baseTime.AddDays(-1));
    }

    private static void WriteFile(string path, byte[] bytes, DateTime modifiedUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, modifiedUtc);
    }

    private static RenderTargetBitmap DrawExplorer(VaultProfile drive, ThemeMode theme)
    {
        var host = new ExplorerHost
        {
            Queue = new TransferQueue(System.Windows.Threading.Dispatcher.CurrentDispatcher),
            ShowTransfer = (_, _) => { },
            ProviderFor = _ => null,
            OpenSettings = _ => { }
        };
        var window = new VaultExplorerWindow(host, drive.Id) { ThemeMode = theme, ShowActivated = false, ShowInTaskbar = false };
        UseLanguage(window);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        (window.Left, window.Top, window.Width, window.Height) = (-20000, -20000, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight);
        try
        {
            window.Show();
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (window.RowsForTesting.Count < 8 && DateTime.UtcNow < end) Pump();
            Assert.Equal(8, window.RowsForTesting.Count);
            window.ListForTesting.SelectedItem = window.RowsForTesting.FirstOrDefault(row => row.Name == "企画書_2026.url");
            Pump();
            return Shot((FrameworkElement)window.Content, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight);
        }
        finally { window.Close(); }
    }

    private static (RenderTargetBitmap Image, double Width, double Height) DrawTransferWindow(VaultProfile drive, ThemeMode theme)
    {
        const string from = @"C:\Users\you\Pictures\旅行の写真";
        const string to = @"Z:\写真";
        var job = new TransferJob(Loc.F("{0} をアップロード", "旅行の写真"), to, (_, token) => Task.Delay(Timeout.Infinite, token), drive.Id) { Kind = TransferKind.Upload };
        job.State = TransferState.Running;
        job.Progress = new TransferProgress(Path.Combine(from, "IMG_2048.jpg"), 734L << 20, 1210L << 20, 18.4 * (1 << 20), TimeSpan.FromSeconds(26), 41, 96);
        var window = new TransferStatusWindow { ThemeMode = theme, ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000, WindowStartupLocation = WindowStartupLocation.Manual };
        UseLanguage(window);
        try
        {
            window.Add(job, new TransferPlaces(from, to));
            var section = window.SectionOf(job)!;
            for (var second = 0; second < 40; second++)
                section.History.Sample(TimeSpan.FromSeconds(second + 2), (14 + 5 * Math.Sin(second / 4.0) + second % 7 * 0.4) * (1 << 20));
            window.Refresh();
            window.Show();
            Pump();
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(TransferStatusWindow.WindowWidth, double.PositiveInfinity));
            var height = Math.Ceiling(root.DesiredSize.Height);
            return (Shot(root, TransferStatusWindow.WindowWidth, height), TransferStatusWindow.WindowWidth, height);
        }
        finally
        {
            job.Cancel();
            window.Close();
        }
    }

    private static (RenderTargetBitmap Image, double Width, double Height) DrawFlyout(VaultProfile myDrive, VaultProfile workDrive, ThemeMode theme, CloudFilesProvider workProvider)
    {
        var window = NewWindow(workDrive.Id, workProvider, theme);
        var now = DateTime.Now;
        var log = new ActivityLog { Clock = () => now };
        window.Queue.Activities = log;
        void At(TimeSpan ago, Action add) { now = DateTime.Now - ago; add(); }
        At(TimeSpan.FromHours(2), () => log.AddDeleted(myDrive.Id, "仕事/古い下書き.txt", false));
        At(TimeSpan.FromMinutes(52), () => log.AddItems(myDrive.Id, ActivityKind.Uploaded, "写真",
            Enumerable.Range(1, 48).Select(index => ($"写真/IMG_{2000 + index}.jpg", false)).ToList()));
        At(TimeSpan.FromMinutes(31), () => log.AddItems(workDrive.Id, ActivityKind.Moved, "確定申告 2026", [("確定申告 2026/領収書.png", false)]));
        At(TimeSpan.FromMinutes(18), () => log.Add(new ActivityRecord(myDrive.Id, ActivityKind.Renamed, "企画書_最終版.txt", "仕事/企画書_最終版.txt", false, "仕事", now, OldName: "企画書.txt")));
        At(TimeSpan.FromMinutes(9), () => log.AddItems(myDrive.Id, ActivityKind.SavedToPc, @"C:\Users\you\Downloads", [(@"C:\Users\you\Downloads\家計簿 2026.txt", false)], onPc: true));
        At(TimeSpan.FromMinutes(4), () => log.AddDownloaded(myDrive.Id, "写真/家族写真.jpg"));
        At(TimeSpan.FromSeconds(20), () => log.AddItems(myDrive.Id, ActivityKind.Uploaded, "写真", [("写真/海.jpg", false)]));
        now = DateTime.Now;
        var started = new TaskCompletionSource();
        var running = new TransferJob(Loc.F("{0} をアップロード", "旅行の動画.mp4"), "写真", async (job, token) =>
        {
            window.Queue.Report(job, new TransferProgress("旅行の動画.mp4", 734L << 20, 1210L << 20, 18.4 * (1 << 20), TimeSpan.FromSeconds(26), 0, 1), "");
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, myDrive.Id) { Kind = TransferKind.Upload, IconName = "旅行の動画.mp4", IconIsDirectory = false };
        var flyout = new TrayFlyoutWindow(window, new TrayFlyoutActions(() => { }, _ => { }, () => { }, () => { }, (_, _, _) => { }, (_, _) => { })) { ThemeMode = theme };
        UseLanguage(flyout);
        try
        {
            window.Queue.Enqueue(running);
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!started.Task.IsCompleted && DateTime.UtcNow < end) Pump();
            Pump();
            typeof(CryptDriveWindow).GetMethod("UpdateActivity", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
            Pump();
            flyout.RefreshAll();
            Pump();
            const double width = TrayFlyoutWindow.FlyoutWidth, height = TrayFlyoutWindow.FlyoutHeight;
            return (Shot((FrameworkElement)flyout.Content, width, height), width, height);
        }
        finally
        {
            running.Cancel();
            flyout.Close();
            window.AllowClose = true;
            window.Close();
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!running.Finished.IsCompleted && DateTime.UtcNow < end) Pump();
        }
    }

    private static BitmapSource Draw(CryptDriveWindow window, CryptDriveWindow.Page page, string? vaultId, ThemeMode theme, bool dark, double windowHeight = CryptDriveWindow.DefaultHeight)
    {
        const double width = CryptDriveWindow.DefaultWidth;
        var height = windowHeight;
        window.BuildPageForTesting(page, width);
        var shot = Shot((FrameworkElement)window.Content, width, height);
        if (vaultId is null) return Compose(shot, width, height, dark);
        var dialog = window.BuildVaultSettingsWindow(vaultId)!;
        try
        {
            dialog.ThemeMode = theme;
            UseLanguage(dialog);
            var content = (FrameworkElement)dialog.Content;
            foreach (var button in LogicalDescendants(content).OfType<Button>().Where(button => button.IsDefault))
                button.Style = (Style)window.FindResource("AccentButtonStyle");
            foreach (var combo in LogicalDescendants(content).OfType<ComboBox>())
            {
                if (combo.SelectedItem is ComboBoxItem { Content: FrameworkElement chosen })
                {
                    chosen.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    chosen.Arrange(new Rect(chosen.DesiredSize));
                    var index = combo.SelectedIndex;
                    combo.SelectedIndex = -1;
                    combo.SelectedIndex = index;
                }
            }
            content.Measure(new Size(dialog.Width, double.PositiveInfinity));
            var dialogHeight = Math.Ceiling(content.DesiredSize.Height);
            return Compose(shot, width, height, dark, (Shot(content, dialog.Width, dialogHeight), dialog.Width, dialogHeight));
        }
        finally { window.CloseVaultSettingsForTesting(); }
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var inner in LogicalDescendants(child)) yield return inner;
        }
    }

    private static RenderTargetBitmap Shot(FrameworkElement root, double width, double height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        var shot = new RenderTargetBitmap((int)Math.Ceiling(width * Scale), (int)Math.Ceiling(height * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        shot.Render(root);
        return shot;
    }

    private static SolidColorBrush WindowBack(bool dark) => new(dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3));

    private static BitmapSource Compose(BitmapSource shot, double width, double height, bool dark, (RenderTargetBitmap Image, double Width, double Height)? over = null, bool cornered = false, bool bottomRightInside = false)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // PlainDrive sky-blue Store backdrop (matches Generate-StoreAssets.ps1)
            var background = dark
                ? new LinearGradientBrush(Color.FromRgb(0x0F, 0x27, 0x3D), Color.FromRgb(0x09, 0x13, 0x21), new Point(0, 0), new Point(1, 1))
                : new LinearGradientBrush(Color.FromRgb(0xF0, 0xF9, 0xFF), Color.FromRgb(0xBA, 0xE6, 0xFD), new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(background, null, new Rect(0, 0, 1920, 1080));
            var frame = new Rect((1920 - width * Scale) / 2 - (cornered ? 150 : 0), (1080 - height * Scale) / 2, width * Scale, height * Scale);
            DrawWindow(dc, frame, shot, dark, 12, 5);
            if (over is { } small)
            {
                var size = new Size(small.Width * Scale, small.Height * Scale);
                var place = cornered
                    ? new Rect(new Point(1920 - size.Width - 40, 1080 - size.Height - 40), size)
                    : bottomRightInside
                        ? new Rect(new Point(frame.Right - size.Width - 36, frame.Bottom - size.Height - 48), size)
                        : new Rect(new Point(frame.X + (frame.Width - size.Width) / 2, frame.Y + (frame.Height - size.Height) / 2), size);
                DrawWindow(dc, place, small.Image, dark, 14, 7);
            }
        }
        var image = new RenderTargetBitmap(1920, 1080, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        return image;
    }

    private static void DrawWindow(DrawingContext dc, Rect frame, BitmapSource shot, bool dark, int rings, byte shade)
    {
        for (var ring = 1; ring <= rings; ring++)
        {
            var spread = ring * 2.5;
            var shadow = dark ? Color.FromArgb((byte)(shade * 2), 0, 0, 0) : Color.FromArgb(shade, 0x0C, 0x4A, 0x6E);
            dc.DrawRoundedRectangle(new SolidColorBrush(shadow), null, new Rect(frame.X - spread, frame.Y - spread + 10, frame.Width + 2 * spread, frame.Height + 2 * spread), 10 + spread, 10 + spread);
        }
        var corners = new RectangleGeometry(frame, 10, 10);
        dc.PushClip(corners);
        dc.DrawRectangle(WindowBack(dark), null, frame);
        dc.DrawImage(shot, frame);
        dc.Pop();
        var edge = dark ? Color.FromArgb(0x50, 0x80, 0x80, 0x80) : Color.FromArgb(0x30, 0, 0, 0);
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(edge), 1), corners);
    }

    private static void Save(BitmapSource image, string path)
    {
        // 24-bit opaque RGB (zero alpha channel) for Microsoft Store Partner Center compliance.
        var opaque = new FormatConvertedBitmap(image, PixelFormats.Rgb24, null, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(opaque));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
