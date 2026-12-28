#pragma warning disable WPF0001
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using CryptDrive.Crypto;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Wave 2 verification suite for PlainDrive:
/// - 100% OS/storage/IPC/manifest isolation from CryptDrive
/// - Sky-Blue Cloud+USB icon &amp; Store asset verification
/// - Passwordless 1-click Connect / Disconnect state transitions and persistence
/// - My Drive root (<see cref="VaultProfile.IsMyDriveRoot"/>) rename/trash protection
/// - Offline in-memory <see cref="DemoVault"/> and safe HTTPS <c>.url</c> shortcut parsing
/// - <see cref="AppSettings.ShowGoogleDocsShortcuts"/> UI toggle, persistence, and cache invalidation
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class PlainDriveIsolationAndUiTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "wave2-" + Guid.NewGuid().ToString("N"));

    public PlainDriveIsolationAndUiTests()
    {
        Directory.CreateDirectory(_root);
        Loc.SetForTesting(Loc.Source);
    }

    public void Dispose()
    {
        AppSettings.PathForTesting.Value = null;
        GoogleAccount.SignedInForTesting.Value = null;
        StoreLicense.LicensedForTesting.Value = null;
        VaultCatalog.IsDevModeForTesting.Value = null;
        NativeUnlock.ResetForTesting();
        DemoVault.ResetDownloads();
        DriveBackendFactory.ClearForTesting();
        Loc.SetForTesting(Loc.Source);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CryptDrive.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in LogicalDescendants(child)) yield return nested;
        }
    }

    // ---------------------------------------------------------------- 1. 100% CryptDrive Isolation

    [Fact]
    [LegacyArchiveVerification(TestAntiPattern.AP1_SrcTextReadOutsideZ5, "Legacy manifest/src text check verifying OS boundary isolation from CryptDrive.")]
    public void Every_OS_boundary_path_mutex_scheme_env_and_manifest_is_100_percent_isolated_from_CryptDrive()
    {
        static void AssertIsolated(string label, string value, string expectedToken)
        {
            Assert.Contains(expectedToken, value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CryptDrive", value, StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(label));
        }

        // Brand & identity constants
        AssertIsolated("AppBrand.Name", AppBrand.Name, "PlainDrive");
        AssertIsolated("AppBrand.ExeName", AppBrand.ExeName, "PlainDrive.exe");
        AssertIsolated("AppBrand.IdentityName", AppBrand.IdentityName, "hinatamaxxx.PlainDrive");
        AssertIsolated("AppBrand.StartupTaskId", AppBrand.StartupTaskId, "PlainDriveStartup");
        AssertIsolated("AppBrand.StartupLinkName", AppBrand.StartupLinkName, "PlainDrive.lnk");
        AssertIsolated("AppBrand.CloudFolderName", AppBrand.CloudFolderName, "PlainDrive");
        AssertIsolated("AppBrand.SyncRootPrefix", AppBrand.SyncRootPrefix, "PlainDrive!");
        AssertIsolated("AppBrand.DriveIconMarker", AppBrand.DriveIconMarker, "PlainDriveManaged");
        AssertIsolated("AppBrand.ClipboardItemsFormat", AppBrand.ClipboardItemsFormat, "PlainDrive.DriveItems");
        AssertIsolated("AppBrand.TempOpenFolderName", AppBrand.TempOpenFolderName, "PlainDrive-open");

        // Paths, folders, credentials
        AssertIsolated("VaultCatalog.DefaultSyncParent", VaultCatalog.DefaultSyncParent, "PlainDrive");
        AssertIsolated("OpenedFiles.Folder", OpenedFiles.Folder, "PlainDrive-open");
        AssertIsolated("AppLog.Folder", AppLog.Folder, "PlainDrive");

        // Mutexes & kernel prefixes
        AssertIsolated("NormalKernelPrefix", TrayApplication.NormalKernelPrefix, @"Local\PlainDrive.");
        AssertIsolated("SandboxKernelPrefix", TrayApplication.SandboxKernelPrefix, @"Local\PlainDrive.Sandbox.");
        AssertIsolated("SettingsMutexPrefix", AppBrand.SettingsMutexPrefix, @"Local\PlainDrive.Settings.");
        AssertIsolated("GoogleAccountsMutexName", AppBrand.GoogleAccountsMutexName, @"Local\PlainDrive.GoogleAccounts");

        // Environment variables
        AssertIsolated("SandboxDirEnvVar", AppBrand.SandboxDirEnvVar, "PLAINDRIVE_");
        AssertIsolated("DevModeEnvVar", AppBrand.DevModeEnvVar, "PLAINDRIVE_");
        AssertIsolated("ExperimentalEnvVar", AppBrand.ExperimentalEnvVar, "PLAINDRIVE_");
        AssertIsolated("LicenseModeEnvVar", AppBrand.LicenseModeEnvVar, "PLAINDRIVE_");
        AssertIsolated("PackageModeEnvVar", AppBrand.PackageModeEnvVar, "PLAINDRIVE_");
        AssertIsolated("AddonStoreIdEnvVar", AppBrand.AddonStoreIdEnvVar, "PLAINDRIVE_");

        // URI scheme, OAuth loopback port (distinct from CryptDrive's 45907), AUMIDs
        AssertIsolated("UriProtocol.Scheme", UriProtocol.Scheme, "plaindrive");
        AssertIsolated("GoogleAuthPage.ReturnLink", GoogleAuthPage.ReturnLink, "plaindrive://auth-complete");
        Assert.Equal(47821, GoogleAuth.LoopbackPort);
        Assert.NotEqual(45907, GoogleAuth.LoopbackPort);
        AssertIsolated("WindowIdentity.Settings", WindowIdentity.Settings, "hinatamaxxx.PlainDrive.Settings");
        AssertIsolated("WindowIdentity.Explorer", WindowIdentity.Explorer, "hinatamaxxx.PlainDrive.Explorer");
        AssertIsolated("AppBrand.DevSettingsAumid", AppBrand.DevSettingsAumid, "hinatamaxxx.PlainDrive.Dev.Settings");
        AssertIsolated("AppBrand.DevExplorerAumid", AppBrand.DevExplorerAumid, "hinatamaxxx.PlainDrive.Dev.Explorer");

        // AppxManifest.xml contains zero CryptDrive references
        var manifestPath = Path.Combine(FindRepoRoot(), "src", "CryptDrive", "StorePackage", "AppxManifest.xml");
        var manifestXml = File.ReadAllText(manifestPath);
        Assert.DoesNotContain("CryptDrive", manifestXml, StringComparison.OrdinalIgnoreCase);
        var doc = XDocument.Parse(manifestXml);
        var identity = Assert.Single(doc.Descendants(), e => e.Name.LocalName == "Identity");
        Assert.Equal("hinatamaxxx.PlainDrive", (string?)identity.Attribute("Name"));
        var startupTask = Assert.Single(doc.Descendants(), e => e.Name.LocalName == "StartupTask");
        Assert.Equal("PlainDriveStartup", (string?)startupTask.Attribute("TaskId"));
        var protocol = Assert.Single(doc.Descendants(), e => e.Name.LocalName == "Protocol");
        Assert.Equal("plaindrive", (string?)protocol.Attribute("Name"));
    }

    // ---------------------------------------------------------------- 2. Sky-Blue Cloud+USB Icons & Store Assets

    [Fact]
    public void Sky_blue_PlainDrive_icons_and_Store_assets_exist_and_load_cleanly()
    {
        var repoRoot = FindRepoRoot();
        var assetsDir = Path.Combine(repoRoot, "src", "CryptDrive", "Assets");
        var expectedIcons = new[]
        {
            "PlainDrive.ico",
            "PlainDrive-sync.ico",
            "PlainDrive-explorer.ico",
            "PlainDrive-dev.ico",
            "PlainDrive-sync-dev.ico",
            "PlainDrive-explorer-dev.ico"
        };
        foreach (var iconName in expectedIcons)
        {
            var path = Path.Combine(assetsDir, iconName);
            Assert.True(File.Exists(path), $"Missing icon: {iconName}");
            Assert.True(new FileInfo(path).Length > 4096, $"Icon appears empty/corrupt: {iconName}");
        }
        // Old CryptDrive*.ico files must be gone.
        Assert.Empty(Directory.GetFiles(assetsDir, "CryptDrive*.ico"));

        // Store Package PNGs exist.
        var storeAssetsDir = Path.Combine(repoRoot, "src", "CryptDrive", "StorePackage", "Assets");
        Assert.NotEmpty(Directory.GetFiles(storeAssetsDir, "StoreLogo*.png"));
        Assert.NotEmpty(Directory.GetFiles(storeAssetsDir, "Square44x44Logo*.png"));
        Assert.NotEmpty(Directory.GetFiles(storeAssetsDir, "ExplorerSquare44x44Logo*.png"));

        // Load through AppIcon and WPF BitmapImage on STA.
        VaultCatalog.IsDevModeForTesting.Value = false;
        using (var icon = AppIcon.Load()) Assert.Equal(32, icon.Width);
        using (var small = AppIcon.LoadSmall()) Assert.True(small.Width > 0);
        using (var sync = AppIcon.LoadSmallSyncing()) Assert.True(sync.Width > 0);

        WindowPagesTests.OnSta(() =>
        {
            Assert.NotNull(CryptDriveWindow.AppIconImage);
            Assert.NotNull(CryptDriveWindow.ExplorerIconImage);
            VaultCatalog.IsDevModeForTesting.Value = true;
            Assert.NotNull(CryptDriveWindow.AppIconImage);
            Assert.NotNull(CryptDriveWindow.ExplorerIconImage);
        });
    }

    // ---------------------------------------------------------------- 3. Always-Connected Mount Policy & Lifecycle Holds

    [Fact]
    public void Always_connected_policy_ignores_legacy_Disconnected_flag_while_preserving_AccountHeld_LicenseHeld_and_Forget()
    {
        var settingsPath = Path.Combine(_root, "connect-settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        StoreLicense.LicensedForTesting.Value = true;
        GoogleAccount.SignedInForTesting.Value = "user@example.com";

        var drive = new VaultProfile
        {
            Id = "drive-1",
            Name = "マイドライブ",
            EncryptedFolder = VaultStorage.GoogleDriveLocation("folder-root-1"),
            DrivePath = "/マイドライブ",
            AccountEmail = "user@example.com",
            IsMyDriveRoot = true,
            Disconnected = true // Legacy persisted flag from older builds must not keep drive disconnected
        };
        new AppSettings { Vaults = [drive] }.Save();

        // Disconnected is excluded from VaultProfile.Equals so TrayApplication can wake bridges cleanly.
        Assert.Equal(drive, drive with { Disconnected = false });
        Assert.Equal(drive.GetHashCode(), (drive with { Disconnected = false }).GetHashCode());
        // IsMyDriveRoot is included in VaultProfile.Equals.
        Assert.NotEqual(drive, drive with { IsMyDriveRoot = false });

        var lockingIds = new List<string>();
        var changedIds = new List<string>();
        Action<string> onLocking = lockingIds.Add;
        Action<string> onChanged = changedIds.Add;
        NativeUnlock.Locking += onLocking;
        NativeUnlock.Changed += onChanged;
        try
        {
            // Legacy Disconnected=true is ignored: licensed & signed-in drive is always connected.
            Assert.True(NativeUnlock.IsConnected(drive));
            Assert.False(NativeUnlock.IsLockedThisSession(drive));

            // Account sign-out hold stops and releases cleanly.
            NativeUnlock.SuspendForAccount([drive]);
            Assert.False(NativeUnlock.IsConnected(drive));
            Assert.True(NativeUnlock.IsAccountHeld(drive));
            Assert.Contains(drive.Id, lockingIds);
            Assert.Contains(drive.Id, changedIds);

            changedIds.Clear();
            NativeUnlock.ReleaseAccountHold([drive]);
            Assert.False(NativeUnlock.IsAccountHeld(drive));
            Assert.True(NativeUnlock.IsConnected(drive));
            Assert.Contains(drive.Id, changedIds);

            // License hold stops and releases cleanly.
            lockingIds.Clear();
            changedIds.Clear();
            NativeUnlock.SuspendForLicense([drive]);
            Assert.False(NativeUnlock.IsConnected(drive));
            Assert.True(NativeUnlock.IsLicenseHeld(drive));
            Assert.Contains(drive.Id, lockingIds);

            NativeUnlock.ReleaseLicenseHold([drive]);
            Assert.False(NativeUnlock.IsLicenseHeld(drive));
            Assert.True(NativeUnlock.IsConnected(drive));

            // Forget (on drive removal) stops the drive in memory.
            lockingIds.Clear();
            NativeUnlock.Forget(drive);
            Assert.False(NativeUnlock.IsConnected(drive));
            Assert.True(NativeUnlock.IsLockedThisSession(drive));
            Assert.Contains(drive.Id, lockingIds);
        }
        finally
        {
            NativeUnlock.Locking -= onLocking;
            NativeUnlock.Changed -= onChanged;
        }
    }

    // ---------------------------------------------------------------- 4. IsMyDriveRoot Protection

    [Fact]
    public async Task MyDriveRoot_is_protected_against_rename_and_trash_in_backend_and_settings_UI()
    {
        var settingsPath = Path.Combine(_root, "mydrive-settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        StoreLicense.LicensedForTesting.Value = true;
        GoogleAccount.SignedInForTesting.Value = "owner@example.com";

        var localDir = Directory.CreateDirectory(Path.Combine(_root, "local-dir")).FullName;
        var rootLoc = VaultStorage.GoogleDriveLocation("root");
        var subLoc = VaultStorage.GoogleDriveLocation("sub-folder-id");
        VaultStorage.Register(new WindowPagesTests.DriveFolder(rootLoc, localDir));
        VaultStorage.Register(new WindowPagesTests.DriveFolder(subLoc, localDir));

        var myDriveProfile = new VaultProfile
        {
            Id = "mydrive-root-1",
            Name = "マイドライブ",
            EncryptedFolder = rootLoc,
            DrivePath = "/マイドライブ",
            AccountEmail = "owner@example.com",
            IsMyDriveRoot = true
        };
        var subProfile = new VaultProfile
        {
            Id = "sub-drive-1",
            Name = "仕事フォルダー",
            EncryptedFolder = subLoc,
            DrivePath = "/マイドライブ/仕事フォルダー",
            AccountEmail = "owner@example.com",
            IsMyDriveRoot = false
        };
        new AppSettings { Vaults = [myDriveProfile, subProfile] }.Save();

        // GoogleDriveVaults refuses Rename and Trash on IsMyDriveRoot immediately before any network call.
        await Assert.ThrowsAsync<InvalidOperationException>(() => GoogleDriveVaults.RenameVaultFolderAsync(myDriveProfile, "Renamed", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => GoogleDriveVaults.TrashVaultFolderAsync(myDriveProfile, CancellationToken.None));

        // UI VaultSettingsSheet never renders DeleteVaultButton (all drives are account-wide My Drive mounts; only RemoveVaultButton is offered),
        // and BuildAddVaultWindow has no subfolder picker radio/button and rejects duplicate My Drive registration on the same account.
        WindowPagesTests.OnSta(() =>
        {
            var win = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
            try
            {
                var rootSettings = win.BuildVaultSettingsWindow(myDriveProfile.Id);
                Assert.NotNull(rootSettings);
                Assert.NotNull(LogicalDescendants(rootSettings!).OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "RemoveVaultButton"));
                Assert.Null(LogicalDescendants(rootSettings!).OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "DeleteVaultButton"));
                win.CloseVaultSettingsForTesting();

                var subSettings = win.BuildVaultSettingsWindow(subProfile.Id);
                Assert.NotNull(subSettings);
                Assert.NotNull(LogicalDescendants(subSettings!).OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "RemoveVaultButton"));
                Assert.Null(LogicalDescendants(subSettings!).OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "DeleteVaultButton"));
                win.CloseVaultSettingsForTesting();

                var addWin = win.BuildAddVaultWindow();
                try
                {
                    Assert.Null(LogicalDescendants(addWin).OfType<RadioButton>()
                        .FirstOrDefault(r => AutomationProperties.GetAutomationId(r) == "AddDriveFolderRadio"));
                    Assert.Null(LogicalDescendants(addWin).OfType<RadioButton>()
                        .FirstOrDefault(r => AutomationProperties.GetAutomationId(r) == "AddDriveMyDriveRootRadio"));
                    Assert.Null(LogicalDescendants(addWin).OfType<Button>()
                        .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "AddDrivePickFolderButton"));

                    var confirmBtn = LogicalDescendants(addWin).OfType<Button>()
                        .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "AddDriveConfirmButton");
                    var errorText = LogicalDescendants(addWin).OfType<TextBlock>()
                        .FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == "AddDriveErrorText");
                    Assert.NotNull(confirmBtn);
                    Assert.NotNull(errorText);
                    confirmBtn!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, errorText!.Visibility);
                    Assert.Equal("この Google アカウントのマイドライブはすでに登録されています。", errorText.Text);
                }
                finally { addWin.Close(); }
            }
            finally { win.Close(); }
        });
    }

    // ---------------------------------------------------------------- 5. Offline In-Memory DemoDrive & Safe .url Launch

    [Fact]
    public async Task DemoVault_opens_offline_in_memory_and_url_shortcut_parser_allows_only_https()
    {
        var settingsPath = Path.Combine(_root, "demo-settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings { ShowGoogleDocsShortcuts = true }.Save();

        Assert.Equal("plaindrive-local-demo", DemoVault.VaultId);
        Assert.True(DemoVault.IsAllowed(DemoVault.Profile));

        await using var backend = DriveBackendFactory.OpenBackend(DemoVault.Profile, session: null);
        Assert.IsType<InMemoryDemoDriveBackend>(backend);
        var items = await backend.ListChildrenAsync("");
        Assert.NotEmpty(items);

        // Read-only enforcement on Demo Drive.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.AddDirectoryAsync("new-dir"));

        // Safe HTTPS Internet Shortcut parser in VaultExplorerWindow.
        var validShortcut = "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/abc123/edit\r\n";
        Assert.Equal("https://docs.google.com/document/d/abc123/edit", VaultExplorerWindow.TryParseInternetShortcutHttpsUrl(validShortcut));
        Assert.Null(VaultExplorerWindow.TryParseInternetShortcutHttpsUrl("[InternetShortcut]\nURL=http://insecure.example.com/a"));
        Assert.Null(VaultExplorerWindow.TryParseInternetShortcutHttpsUrl("[InternetShortcut]\nURL=file:///C:/Windows/System32/cmd.exe"));
        Assert.Null(VaultExplorerWindow.TryParseInternetShortcutHttpsUrl("[InternetShortcut]\nURL=javascript:alert(1)"));
    }

    [Fact]
    public void DemoVault_opens_in_real_VaultExplorerWindow_with_prefetch_states_hidden_items_and_google_docs_toggle()
    {
        var settingsPath = Path.Combine(_root, "demo-explorer-settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        StoreLicense.LicensedForTesting.Value = false;
        GoogleAccount.SignedInForTesting.Value = null;
        new AppSettings { ShowGoogleDocsShortcuts = false, ExplorerHiddenItems = false }.Save();
        DemoVault.ResetDownloads();

        // IsUnsupportedCloud excludes demodrive:* while keeping unknown cloud schemes unsupported.
        Assert.False(VaultStorage.IsUnsupportedCloud(DemoVault.Profile.EncryptedFolder));
        Assert.True(VaultStorage.IsUnsupportedCloud("onedrive:abc"));
        Assert.True(VaultStorage.IsUnsupportedCloud("memory:3"));
        Assert.True(NativeUnlock.IsConnected(DemoVault.Profile));

        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));

            static void PumpUntil(Func<bool> condition, TimeSpan timeout)
            {
                var deadline = DateTime.UtcNow + timeout;
                while (!condition())
                {
                    if (DateTime.UtcNow >= deadline) break;
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        () => frame.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    Thread.Sleep(10);
                }
            }

            var host = new ExplorerHost
            {
                Queue = new TransferQueue(dispatcher),
                ShowTransfer = (_, _) => { },
                ProviderFor = _ => null,
                OpenSettings = _ => { }
            };
            var window = new VaultExplorerWindow(host, DemoVault.VaultId) { ThemeMode = ThemeMode.Light, ShowActivated = false };
            try
            {
                var loadTask = window.LoadForTesting();
                PumpUntil(() => loadTask.IsCompleted, TimeSpan.FromSeconds(5));
                Assert.True(loadTask.IsCompletedSuccessfully);

                // 1. Must NOT fail with NewerVersionNeeded; root displays non-hidden demo folders/files with mixed ✓ and ☁.
                Assert.Null(window.PaneForTesting.Problem);
                var rootRows = window.RowsForTesting.ToList();
                Assert.Contains(rootRows, r => r.Name == "README.txt" && r.LocalState == LocalState.Available);
                Assert.Contains(rootRows, r => r.Name == "デモドライブへようこそ！.txt" && r.LocalState == LocalState.Available);
                Assert.Contains(rootRows, r => r.Name == "サンプル書類" && r.IsDirectory && r.LocalState == LocalState.OnlineOnly);
                Assert.Contains(rootRows, r => r.Name == "PlainDriveよもやま話" && r.IsDirectory && r.LocalState == LocalState.OnlineOnly);
                Assert.DoesNotContain(rootRows, r => r.Name == ".ここを見つけたあなたへ（隠しメモ）.txt");
                Assert.DoesNotContain(rootRows, r => r.Name == ".いにしえの隠し部屋");

                // 2. Enabling "表示 → 隠しファイル" reveals hidden note and .いにしえの隠し部屋 (both initially ☁).
                window.SetViewForTesting(s => s with { ExplorerHiddenItems = true });
                var hiddenRows = window.RowsForTesting.ToList();
                Assert.Contains(hiddenRows, r => r.Name == ".ここを見つけたあなたへ（隠しメモ）.txt" && r.LocalState == LocalState.OnlineOnly);
                Assert.Contains(hiddenRows, r => r.Name == ".いにしえの隠し部屋" && r.IsDirectory && r.LocalState == LocalState.OnlineOnly);

                // 3. Marking all files inside .いにしえの隠し部屋 downloaded transitions files AND parent folder from ☁ → ✓.
                DemoVault.MarkDownloaded(".ここを見つけたあなたへ（隠しメモ）.txt");
                Assert.Equal(LocalState.Available, DemoVault.StateOf(".ここを見つけたあなたへ（隠しメモ）.txt", isDirectory: false));
                DemoVault.MarkDownloaded(".いにしえの隠し部屋/01_キリ番10000人目記念カキコ（踏み逃げ禁止）.txt");
                Assert.Equal(LocalState.OnlineOnly, DemoVault.StateOf(".いにしえの隠し部屋", isDirectory: true));
                DemoVault.MarkDownloaded(".いにしえの隠し部屋/02_「.」から始まる隠しファイルとクラウド整理の小話.txt");
                Assert.Equal(LocalState.OnlineOnly, DemoVault.StateOf(".いにしえの隠し部屋", isDirectory: true));
                DemoVault.MarkDownloaded(".いにしえの隠し部屋/03_ひなたMAX@hinatamaxxxの開発後記.txt");
                Assert.Equal(LocalState.Available, DemoVault.StateOf(".いにしえの隠し部屋", isDirectory: true));

                // 4. Navigating to サンプル書類 with ShowGoogleDocsShortcuts=false hides .url; toggling ON reveals them.
                var navTask = window.NavigateForTesting(new ExplorerLocation(DemoVault.VaultId, "サンプル書類"));
                PumpUntil(() => navTask.IsCompleted, TimeSpan.FromSeconds(5));
                Assert.True(navTask.IsCompletedSuccessfully);
                Assert.Contains(window.RowsForTesting, r => r.Name == "進行表.csv" && r.LocalState == LocalState.OnlineOnly);
                Assert.Contains(window.RowsForTesting, r => r.Name == "進行表 (~7f3a9c12).csv" && r.LocalState == LocalState.OnlineOnly);
                Assert.DoesNotContain(window.RowsForTesting, r => r.Name.EndsWith(".url", StringComparison.OrdinalIgnoreCase));

                // Completing the 2 online files turns サンプル書類 to ✓ when shortcuts are OFF.
                DemoVault.MarkDownloaded("サンプル書類/進行表.csv");
                DemoVault.MarkDownloaded("サンプル書類/進行表 (~7f3a9c12).csv");
                Assert.Equal(LocalState.Available, DemoVault.StateOf("サンプル書類", isDirectory: true));

                // Enabling Google Docs shortcuts reveals both .url items (one ✓, one ☁), turning サンプル書類 back to ☁ until opened.
                AppSettings.Update(s => s with { ShowGoogleDocsShortcuts = true });
                var refreshTask = window.RefreshForTesting();
                PumpUntil(() => refreshTask.IsCompleted, TimeSpan.FromSeconds(5));
                Assert.True(refreshTask.IsCompletedSuccessfully);
                Assert.Contains(window.RowsForTesting, r => r.Name == "プロジェクト企画書（Googleドキュメント例）.url" && r.LocalState == LocalState.Available);
                Assert.Contains(window.RowsForTesting, r => r.Name == "月次収支シート（スプレッドシート例）.url" && r.LocalState == LocalState.OnlineOnly);
                Assert.Equal(LocalState.OnlineOnly, DemoVault.StateOf("サンプル書類", isDirectory: true));

                DemoVault.MarkDownloaded("サンプル書類/月次収支シート（スプレッドシート例）.url");
                Assert.Equal(LocalState.Available, DemoVault.StateOf("サンプル書類", isDirectory: true));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Vault_cards_and_top_bar_omit_frozen_disconnect_controls_and_lead_with_PlainDriveで開く()
    {
        var settingsPath = Path.Combine(_root, "cards-ui-settings.json");
        var localDir = Directory.CreateDirectory(Path.Combine(_root, "cards-ui-local")).FullName;
        var driveLoc = VaultStorage.GoogleDriveLocation("cards-ui-" + Guid.NewGuid().ToString("N"));
        VaultStorage.Register(new WindowPagesTests.DriveFolder(driveLoc, localDir));
        var drive = new VaultProfile
        {
            Id = "cards-ui-1",
            Name = "マイドライブ",
            EncryptedFolder = driveLoc,
            DrivePath = "/My Drive",
            AccountEmail = "user@example.com",
            IsMyDriveRoot = true
        };
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings { Vaults = [drive] }.Save();

        static string ButtonText(Button b) => string.Join("", LogicalDescendants(b).OfType<TextBlock>().Select(t => t.Text));

        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);

            // 1. Unlicensed: DemoVaultCard + VaultTopButtons
            StoreLicense.LicensedForTesting.Value = false;
            GoogleAccount.SignedInForTesting.Value = null;
            var demoWin = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light, AllowClose = true };
            try
            {
                var page = demoWin.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                var allButtons = LogicalDescendants(page).OfType<Button>().ToList();
                var allToggles = LogicalDescendants(page).OfType<ToggleButton>().ToList();

                Assert.DoesNotContain(allButtons, b => AutomationProperties.GetAutomationId(b) is "LockAllVaults" or "DemoLockVaultButton");
                Assert.DoesNotContain(allToggles, t => AutomationProperties.GetAutomationId(t) is "DriveConnectSwitch" or "DemoDriveConnectSwitch");
                var pageText = string.Join(" ", LogicalDescendants(page).OfType<TextBlock>().Select(t => t.Text));
                Assert.DoesNotContain("切断（一時非表示）", pageText);
                Assert.DoesNotContain("すべてのドライブを切断", pageText);
                Assert.DoesNotContain("ドライブを接続（マウント表示）", pageText);
                Assert.DoesNotContain("専用エクスプローラー", pageText);

                var demoCard = LogicalDescendants(page).OfType<Border>()
                    .Single(b => AutomationProperties.GetAutomationId(b) == "DemoVaultCard");
                var demoButtons = LogicalDescendants(demoCard).OfType<Button>().ToList();
                Assert.Equal(3, demoButtons.Count);
                Assert.Contains("PlainDriveで開く", ButtonText(demoButtons[0]));
                Assert.Equal("OpenDemoVaultButton", AutomationProperties.GetAutomationId(demoButtons[0]));
                Assert.Contains("エクスプローラーで開く", ButtonText(demoButtons[1]));
                Assert.Contains("設定", ButtonText(demoButtons[2]));
            }
            finally { demoWin.Close(); }

            // 2. Licensed: VaultRow + VaultTopButtons
            StoreLicense.LicensedForTesting.Value = true;
            GoogleAccount.SignedInForTesting.Value = "user@example.com";
            var licensedWin = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light, AllowClose = true };
            try
            {
                var page = licensedWin.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                var allButtons = LogicalDescendants(page).OfType<Button>().ToList();
                var allToggles = LogicalDescendants(page).OfType<ToggleButton>().ToList();

                Assert.DoesNotContain(allButtons, b => AutomationProperties.GetAutomationId(b) == "LockAllVaults");
                Assert.DoesNotContain(allToggles, t => AutomationProperties.GetAutomationId(t) == "DriveConnectSwitch");
                var pageText = string.Join(" ", LogicalDescendants(page).OfType<TextBlock>().Select(t => t.Text));
                Assert.DoesNotContain("切断（一時非表示）", pageText);
                Assert.DoesNotContain("すべてのドライブを切断", pageText);
                Assert.DoesNotContain("ドライブを接続（マウント表示）", pageText);
                Assert.DoesNotContain("専用エクスプローラー", pageText);

                var vaultCard = LogicalDescendants(page).OfType<Border>()
                    .Single(b => Equals(b.Tag, drive.Id));
                var cardButtons = LogicalDescendants(vaultCard).OfType<Button>().ToList();
                Assert.Equal(3, cardButtons.Count);
                Assert.Contains("PlainDriveで開く", ButtonText(cardButtons[0]));
                Assert.Contains("エクスプローラーで開く", ButtonText(cardButtons[1]));
                Assert.Contains("設定", ButtonText(cardButtons[2]));
            }
            finally { licensedWin.Close(); }
        });
    }

    // ---------------------------------------------------------------- 6. ShowGoogleDocsShortcuts Toggle & Cache Invalidation

    [Fact]
    public async Task ShowGoogleDocsShortcuts_defaults_false_persists_from_General_UI_and_invalidates_backend_caches()
    {
        var settingsPath = Path.Combine(_root, "shortcuts-settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings().Save();

        Assert.False(AppSettings.Load().ShowGoogleDocsShortcuts);

        // Track active PassthroughDriveBackend cache invalidation when toggle fires.
        using var handler = new StubGoogleDocsHandler();
        var api = new DriveApi(_ => Task.FromResult("dummy-token"), handler);
        var showShortcuts = false;
        var loc = VaultStorage.GoogleDriveLocation("docs-cache-root");
        DriveBackendFactory.RegisterForTesting(loc, () => new PassthroughDriveBackend(api, "root", () => showShortcuts));
        var driveProfile = new VaultProfile { Id = "docs-cache-1", Name = "DocsTest", EncryptedFolder = loc };

        await using (var backend = DriveBackendFactory.OpenBackend(driveProfile, session: null))
        {
            // With shortcuts OFF, Google Doc is hidden.
            Assert.Empty(await backend.ListChildrenAsync(""));
            var requestsBeforeInvalidate = handler.ListRequests;
            showShortcuts = true;
            // InvalidateAllActiveListings clears cached listings across all active PassthroughDriveBackend instances.
            DriveBackendFactory.InvalidateAllActiveListings();
            var afterInvalidate = await backend.ListChildrenAsync("");
            Assert.Contains(afterInvalidate, entry => entry.Path == "企画書.url");
            Assert.True(handler.ListRequests > requestsBeforeInvalidate, "Expected a fresh Drive list call after invalidation.");
        }

        // General settings UI toggle binds to AppSettings.ShowGoogleDocsShortcuts and persists on click.
        StoreLicense.LicensedForTesting.Value = true;
        WindowPagesTests.OnSta(() =>
        {
            var win = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light, AllowClose = true };
            try
            {
                var page = win.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                var toggle = LogicalDescendants(page).OfType<ToggleButton>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "ShowGoogleDocsShortcutsToggle");
                Assert.NotNull(toggle);
                Assert.False(toggle!.IsChecked == true);

                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(AppSettings.Load().ShowGoogleDocsShortcuts);
                Assert.True(AppSettings.CachedShowGoogleDocsShortcuts);
            }
            finally { win.Close(); }
        });
    }

    // ---------------------------------------------------------------- 7. Round 1 Audit Regression Tests (A-3, A-4, A-5, C-04, C-05)

    [Fact]
    public void A3_A2_CloudFilesProvider_marks_virtual_doc_shortcuts_readonly_and_detects_non_canonical_segments()
    {
        var docEntry = new VaultEntry("Docs/企画書.url", false, 64, DateTimeOffset.UtcNow, Revision: "doc:12", ObjectId: "doc1");
        var normalEntry = new VaultEntry("Docs/readme.txt", false, 12, DateTimeOffset.UtcNow, Revision: "md5:abc:12", ObjectId: "f1");
        var dirEntry = new VaultEntry("Docs", true, 0, DateTimeOffset.UtcNow, Revision: null, ObjectId: "d1");

        Assert.True(CloudFilesProvider.IsVirtualDocShortcut(docEntry));
        Assert.False(CloudFilesProvider.IsVirtualDocShortcut(normalEntry));
        Assert.False(CloudFilesProvider.IsVirtualDocShortcut(dirEntry));

        var docAttrs = CloudFilesProvider.PlaceholderAttributes(docEntry);
        var normalAttrs = CloudFilesProvider.PlaceholderAttributes(normalEntry);
        Assert.True((docAttrs & Vanara.PInvoke.FileFlagsAndAttributes.FILE_ATTRIBUTE_READONLY) != 0);
        Assert.True((normalAttrs & Vanara.PInvoke.FileFlagsAndAttributes.FILE_ATTRIBUTE_READONLY) == 0);

        Assert.True(CloudFilesProvider.HasNonCanonicalSegment($"dir/{DriveNameCodec.Quote}bad.txt"));
        Assert.False(CloudFilesProvider.HasNonCanonicalSegment($"dir/{DriveNameCodec.Quote}{DriveNameCodec.Quote}ok.txt"));
        Assert.False(CloudFilesProvider.HasNonCanonicalSegment("dir/normal.txt"));
    }

    [Fact]
    public async Task A4_TryReadSafeInternetShortcutUrlAsync_accepts_only_valid_https_and_rejects_unsafe_or_oversized_url_files()
    {
        var localDir = Directory.CreateDirectory(Path.Combine(_root, "url-guard")).FullName;
        File.WriteAllText(Path.Combine(localDir, "safe.url"), "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/123/edit\r\n");
        File.WriteAllText(Path.Combine(localDir, "unc.url"), "[InternetShortcut]\r\nURL=file://\\\\attacker\\share\\evil.exe\r\n");
        File.WriteAllText(Path.Combine(localDir, "searchms.url"), "[InternetShortcut]\r\nURL=search-ms:query=test\r\n");
        File.WriteAllText(Path.Combine(localDir, "huge.url"), "[InternetShortcut]\r\nURL=https://example.com/" + new string('a', 9000) + "\r\n");

        await using var backend = new LocalFolderPassthroughBackend(localDir);
        await using var fs = new BackendVaultFileSystem("fs-url", "UrlTest", backend, ownsBackend: false);

        var safeItem = await fs.FindAsync("safe.url");
        var uncItem = await fs.FindAsync("unc.url");
        var searchMsItem = await fs.FindAsync("searchms.url");
        var hugeItem = await fs.FindAsync("huge.url");

        Assert.Equal("https://docs.google.com/document/d/123/edit",
            await VaultExplorerWindow.TryReadSafeInternetShortcutUrlAsync(fs, "safe.url", safeItem!.Size, safeItem.Version, CancellationToken.None));
        Assert.Null(await VaultExplorerWindow.TryReadSafeInternetShortcutUrlAsync(fs, "unc.url", uncItem!.Size, uncItem.Version, CancellationToken.None));
        Assert.Null(await VaultExplorerWindow.TryReadSafeInternetShortcutUrlAsync(fs, "searchms.url", searchMsItem!.Size, searchMsItem.Version, CancellationToken.None));
        Assert.Null(await VaultExplorerWindow.TryReadSafeInternetShortcutUrlAsync(fs, "huge.url", hugeItem!.Size, hugeItem.Version, CancellationToken.None));
    }

    [Fact]
    public async Task A5_ReplaceItemAsync_stages_copy_first_and_preserves_target_if_CopyAsync_fails()
    {
        var localDir = Directory.CreateDirectory(Path.Combine(_root, "staged-replace")).FullName;
        File.WriteAllText(Path.Combine(localDir, "src.txt"), "NEW-CONTENT");
        File.WriteAllText(Path.Combine(localDir, "dst.txt"), "EXISTING-PRECIOUS-DATA");

        await using var backend = new LocalFolderPassthroughBackend(localDir);
        await using var realFs = new BackendVaultFileSystem("fs-rep", "ReplaceTest", backend, ownsBackend: false);
        var failingFs = new FailingCopyFileSystem(realFs, failCopy: true);

        var existing = await realFs.FindAsync("dst.txt");
        Assert.NotNull(existing);

        // When CopyAsync throws (e.g. storageQuotaExceeded), existing target MUST remain intact!
        await Assert.ThrowsAsync<IOException>(() =>
            VaultExplorerWindow.ReplaceItemAsync(failingFs, move: false, "src.txt", existing!, "dst.txt", into: null, CancellationToken.None));

        Assert.Equal("EXISTING-PRECIOUS-DATA", File.ReadAllText(Path.Combine(localDir, "dst.txt")));
        Assert.DoesNotContain(Directory.GetFiles(localDir), f => Path.GetFileName(f).Contains(DriveNameCodec.AsideMark));

        // When CopyAsync succeeds, target is atomically replaced and no aside file remains.
        failingFs.FailCopy = false;
        await VaultExplorerWindow.ReplaceItemAsync(failingFs, move: false, "src.txt", existing!, "dst.txt", into: null, CancellationToken.None);
        Assert.Equal("NEW-CONTENT", File.ReadAllText(Path.Combine(localDir, "dst.txt")));
        Assert.Equal("NEW-CONTENT", File.ReadAllText(Path.Combine(localDir, "src.txt")));
        Assert.DoesNotContain(Directory.GetFiles(localDir), f => Path.GetFileName(f).Contains(DriveNameCodec.AsideMark));
    }

    [Fact]
    public void C04_DriveFolder_IsMyDriveRoot_detects_both_root_alias_and_opaque_MyDrive_path()
    {
        Assert.True(new DriveFolder("root", "/My Drive").IsMyDriveRoot);
        Assert.True(new DriveFolder("0AOpaqueRootFolderId123", "/My Drive").IsMyDriveRoot);
        Assert.False(new DriveFolder("0ASubFolderId456", "/My Drive/Work").IsMyDriveRoot);
    }

    [Fact]
    public void C05_SuspendForLicense_and_ReleaseLicenseHold_do_not_persist_Disconnected_to_settings()
    {
        var settingsPath = Path.Combine(_root, "license-hold-settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        StoreLicense.LicensedForTesting.Value = true;
        GoogleAccount.SignedInForTesting.Value = "user@example.com";

        var drive = new VaultProfile
        {
            Id = "lic-drive-1",
            Name = "マイドライブ",
            EncryptedFolder = VaultStorage.GoogleDriveLocation("root-1"),
            DrivePath = "/My Drive",
            AccountEmail = "user@example.com",
            Disconnected = false
        };
        new AppSettings { Vaults = [drive] }.Save();

        Assert.True(NativeUnlock.IsConnected(drive));

        // Suspending due to license keeps settings.json Disconnected == false
        NativeUnlock.SuspendForLicense([drive]);
        Assert.False(NativeUnlock.IsConnected(drive));
        Assert.True(NativeUnlock.IsLicenseHeld(drive));
        Assert.False(AppSettings.Load().Vaults.Single().Disconnected);

        // Releasing license hold restores connected state automatically
        NativeUnlock.ReleaseLicenseHold();
        Assert.False(NativeUnlock.IsLicenseHeld(drive));
        Assert.True(NativeUnlock.IsConnected(drive));
    }

    [Fact]
    public void R2_C05_C06_ReleaseLicenseHold_notifies_active_drives_when_empty_and_diagnostic_report_reflects_license()
    {
        var settingsPath = Path.Combine(_root, "r2-license-settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        GoogleAccount.SignedInForTesting.Value = "user@example.com";

        var drive = new VaultProfile
        {
            Id = "late-lic-drive-1",
            Name = "マイドライブ",
            EncryptedFolder = VaultStorage.GoogleDriveLocation("root-late"),
            DrivePath = "/My Drive",
            AccountEmail = "user@example.com",
            Disconnected = false
        };
        new AppSettings { Vaults = [drive] }.Save();

        // Start unlicensed (without ever calling SuspendForLicense -> LicenseHeld is empty).
        StoreLicense.LicensedForTesting.Value = false;
        var trialReport = CryptDriveWindow.BuildDiagnosticReport(Path.Combine(_root, "empty-logs"));
        Assert.Contains("Edition: Trial", trialReport);
        Assert.False(NativeUnlock.IsConnected(drive));

        // Transition to licensed: ReleaseLicenseHold MUST still fire NativeUnlock.Changed for active registered drives.
        var notified = new List<string>();
        void OnChanged(string id) => notified.Add(id);
        NativeUnlock.Changed += OnChanged;
        try
        {
            StoreLicense.LicensedForTesting.Value = true;
            NativeUnlock.ReleaseLicenseHold();
        }
        finally
        {
            NativeUnlock.Changed -= OnChanged;
        }

        Assert.Contains(drive.Id, notified);
        var fullReport = CryptDriveWindow.BuildDiagnosticReport(Path.Combine(_root, "empty-logs"));
        Assert.Contains("Edition: Full", fullReport);
    }

    [Fact]
    public async Task CrossPort_IsInternetShortcutPath_blocks_ADS_and_trailing_dots_and_TryParse_handles_BOM_and_legacy_ANSI()
    {
        Assert.True(DriveNameCodec.IsInternetShortcutPath("evil.url::$DATA"));
        Assert.True(DriveNameCodec.IsInternetShortcutPath("evil.url:stream"));
        Assert.True(DriveNameCodec.IsInternetShortcutPath("evil.url ."));
        Assert.True(DriveNameCodec.IsInternetShortcutPath(@"C:\Users\demo\evil.url .::$DATA"));
        Assert.True(DriveNameCodec.IsInternetShortcutPath("C:evil.url"));
        Assert.True(DriveNameCodec.IsInternetShortcutPath("folder/doc.URL"));
        Assert.False(DriveNameCodec.IsInternetShortcutPath("notes.txt"));
        Assert.False(DriveNameCodec.IsInternetShortcutPath("notes.txt::$DATA"));
        Assert.False(DriveNameCodec.IsInternetShortcutPath(""));
        Assert.False(DriveNameCodec.IsInternetShortcutPath(null));

        Assert.True(DriveNameCodec.HasAlternateDataStream("evil.url::$DATA"));
        Assert.True(DriveNameCodec.HasAlternateDataStream(@"C:\dir\evil.url:Zone.Identifier"));
        Assert.False(DriveNameCodec.HasAlternateDataStream(@"C:\dir\safe.url"));
        Assert.False(DriveNameCodec.HasAlternateDataStream("C:safe.url"));

        // UTF-8 with BOM
        var utf8BomBytes = new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(Encoding.UTF8.GetBytes("[InternetShortcut]\r\nURL=https://docs.google.com/document/d/bom/edit\r\n"))
            .ToArray();
        Assert.Equal("https://docs.google.com/document/d/bom/edit", DriveNameCodec.TryParseInternetShortcutHttpsUrl(utf8BomBytes));

        // Legacy Windows ANSI / Shift-JIS bytes (0x82 0xA0 is Shift-JIS 'あ' and invalid UTF-8)
        var legacyBytes = Encoding.ASCII.GetBytes("[InternetShortcut]\r\nIconFile=C:\\")
            .Concat(new byte[] { 0x82, 0xA0 })
            .Concat(Encoding.ASCII.GetBytes(".ico\r\nURL=https://docs.google.com/document/d/ansi/edit\r\n"))
            .ToArray();
        Assert.Equal("https://docs.google.com/document/d/ansi/edit", DriveNameCodec.TryParseInternetShortcutHttpsUrl(legacyBytes));

        // ADS path is rejected before opening any stream in TryReadSafeInternetShortcutUrlAsync
        var localDir = Directory.CreateDirectory(Path.Combine(_root, "url-ads-guard")).FullName;
        File.WriteAllText(Path.Combine(localDir, "safe.url"), "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/123/edit\r\n");
        await using var backend = new LocalFolderPassthroughBackend(localDir);
        await using var fs = new BackendVaultFileSystem("fs-url-ads", "UrlAdsTest", backend, ownsBackend: false);
        Assert.Null(await VaultExplorerWindow.TryReadSafeInternetShortcutUrlAsync(fs, "safe.url::$DATA", 64, expectedVersion: null, CancellationToken.None));
    }

    [Fact]
    public void CrossPort_SanitizeDiagnosticLine_masks_EntraId_and_Windows_SIDs()
    {
        var line = "SyncRoot PlainDrive!S-1-12-1-111-222-333-444!v1 failed for S-1-5-21-123456-789012-345678-1001";
        var sanitized = CryptDriveWindow.SanitizeDiagnosticLine(line, []);
        Assert.Equal("SyncRoot PlainDrive!<sid>!v1 failed for <sid>", sanitized);
        Assert.DoesNotContain("S-1-12-1-", sanitized);
        Assert.DoesNotContain("S-1-5-21-", sanitized);
    }

    [Fact]
    public void CrossPort_OpenSafeInternetShortcutFileAsync_cancels_when_epoch_changes_or_disconnected()
    {
        var settingsPath = Path.Combine(_root, "epoch-url-settings.json");
        var shortcutDir = Directory.CreateDirectory(Path.Combine(_root, "epoch-url-files")).FullName;
        var safeFile = Path.Combine(shortcutDir, "safe.url");
        var unsafeFile = Path.Combine(shortcutDir, "unsafe.url");
        File.WriteAllText(safeFile, "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/epoch-ok/edit\r\n");
        File.WriteAllText(unsafeFile, "[InternetShortcut]\r\nURL=file://\\\\attacker\\share\\evil.exe\r\n");

        Exception? staError = null;
        var thread = new Thread(() =>
        {
            var prevBrowser = CryptDriveWindow.OpenBrowserForTesting.Value;
            var prevDialog = Dialogs.ShowForTesting;
            try
            {
                AppSettings.PathForTesting.Value = settingsPath;
                StoreLicense.LicensedForTesting.Value = true;
                GoogleAccount.SignedInForTesting.Value = "user@example.com";

                var vault = new VaultProfile
                {
                    Id = "epoch-url-vault",
                    Name = "マイドライブ",
                    EncryptedFolder = VaultStorage.GoogleDriveLocation("root-epoch-url"),
                    DrivePath = "/My Drive",
                    AccountEmail = "user@example.com",
                    Disconnected = false
                };
                new AppSettings { Vaults = [vault] }.Save();
                Assert.True(NativeUnlock.HasKeyInMemory(vault.Id));
                var epoch = NativeUnlock.Epoch(vault.Id);

                var openedUrls = new List<string>();
                var shownDialogs = new List<string>();
                CryptDriveWindow.OpenBrowserForTesting.Value = url => openedUrls.Add(url);
                Dialogs.ShowForTesting = win => shownDialogs.Add(win.Title);

                var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light, AllowClose = true };

                // Stale epoch on valid .url -> neither browser nor dialog fires.
                window.OpenSafeInternetShortcutFileAsync(vault.Id, epoch - 1, safeFile).GetAwaiter().GetResult();
                Assert.Empty(openedUrls);
                Assert.Empty(shownDialogs);

                // Stale epoch on unsafe .url -> dialog does NOT fire for the disconnected/old session.
                window.OpenSafeInternetShortcutFileAsync(vault.Id, epoch - 1, unsafeFile).GetAwaiter().GetResult();
                Assert.Empty(openedUrls);
                Assert.Empty(shownDialogs);

                // Matching epoch on valid .url -> opens validated HTTPS URL.
                window.OpenSafeInternetShortcutFileAsync(vault.Id, epoch, safeFile).GetAwaiter().GetResult();
                Assert.Equal(["https://docs.google.com/document/d/epoch-ok/edit"], openedUrls);
                Assert.Empty(shownDialogs);
                openedUrls.Clear();

                // Matching epoch on ADS suffix -> rejected (blocked dialog, never opens browser).
                window.OpenSafeInternetShortcutFileAsync(vault.Id, epoch, safeFile + "::$DATA").GetAwaiter().GetResult();
                Assert.Empty(openedUrls);
                Assert.Single(shownDialogs);
                shownDialogs.Clear();

                // Disconnected vault -> neither browser nor dialog fires.
                NativeUnlock.Forget(vault);
                Assert.False(NativeUnlock.HasKeyInMemory(vault.Id));
                window.OpenSafeInternetShortcutFileAsync(vault.Id, epoch, safeFile).GetAwaiter().GetResult();
                Assert.Empty(openedUrls);
                Assert.Empty(shownDialogs);
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                CryptDriveWindow.OpenBrowserForTesting.Value = prevBrowser;
                Dialogs.ShowForTesting = prevDialog;
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (staError is not null) throw staError;
    }

    private sealed class FailingCopyFileSystem(IVaultFileSystem inner, bool failCopy) : IVaultFileSystem
    {
        public bool FailCopy { get; set; } = failCopy;
        public string FsId => inner.FsId;
        public string DisplayName => inner.DisplayName;
        public event Action<string>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public event Action? SearchRefreshed { add => inner.SearchRefreshed += value; remove => inner.SearchRefreshed -= value; }
        public Task<DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken cancellationToken = default) => inner.DirectoryKeyAsync(folder, cancellationToken);
        public Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default) => inner.ListAsync(folder, cancellationToken);
        public Task<VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default) => inner.FindAsync(path, cancellationToken);
        public Task CreateFolderAsync(string path, CancellationToken cancellationToken = default) => inner.CreateFolderAsync(path, cancellationToken);
        public Task<DirectoryKey?> CreateFolderInAsync(string path, DirectoryKey? parent, CancellationToken cancellationToken) => inner.CreateFolderInAsync(path, parent, cancellationToken);
        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteAsync(path, cancellationToken);
        public Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => inner.DeleteAsync(path, expectedVersion, cancellationToken);
        public Task<bool> DeleteEmptyDirectoryAsync(string path, DirectoryKey? expectedKey, CancellationToken cancellationToken = default) => inner.DeleteEmptyDirectoryAsync(path, expectedKey, cancellationToken);
        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) => inner.MoveAsync(from, to, cancellationToken);
        public Task MoveAsync(string from, string to, DirectoryKey? into, CancellationToken cancellationToken) => inner.MoveAsync(from, to, into, cancellationToken);
        public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default) =>
            FailCopy ? throw new IOException("storageQuotaExceeded") : inner.CopyAsync(from, to, cancellationToken);
        public Task CopyAsync(string from, string to, DirectoryKey? into, CancellationToken cancellationToken) =>
            FailCopy ? throw new IOException("storageQuotaExceeded") : inner.CopyAsync(from, to, into, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, DirectoryKey? into, CancellationToken cancellationToken = default) =>
            inner.ReplaceAsync(source, target, expectedVersion, into, cancellationToken);
        public Task WriteAsync(string path, ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
            inner.WriteAsync(path, source, cancellationToken, progress);
        public Task<VaultFsItem?> WriteConfirmedAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
            inner.WriteConfirmedAsync(path, source, into, cancellationToken, progress);
        public Task<VaultFsItem?> WriteConfirmedCreateOnlyAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
            inner.WriteConfirmedCreateOnlyAsync(path, source, into, cancellationToken, progress);
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
            inner.OpenReadAsync(path, cancellationToken);
        public Task<Stream> OpenReadAsync(string path, string? expectedVersion, CancellationToken cancellationToken) =>
            inner.OpenReadAsync(path, expectedVersion, cancellationToken);
        public Task WarmTreeAsync(CancellationToken cancellationToken = default) => inner.WarmTreeAsync(cancellationToken);
        public Task<IReadOnlyList<VaultFsItem>> SearchAsync(string folder, string query, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(folder, query, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void CrossPortBatch4_VaultExplorer_Tree_UIA_SelectionItem_navigates_and_RefreshTreeFolder_does_not_bounce()
    {
        var settingsPath = Path.Combine(_root, "batch4-tree-uia-settings.json");
        var localDir = Directory.CreateDirectory(Path.Combine(_root, "batch4-tree-fs")).FullName;
        Directory.CreateDirectory(Path.Combine(localDir, "Alpha"));
        Directory.CreateDirectory(Path.Combine(localDir, "Docs", "Sub"));
        File.WriteAllText(Path.Combine(localDir, "Alpha", "a.txt"), "hello alpha");
        File.WriteAllText(Path.Combine(localDir, "Docs", "readme.txt"), "hello docs");
        File.WriteAllText(Path.Combine(localDir, "Docs", "Sub", "nested.txt"), "hello sub");

        var loc = VaultStorage.GoogleDriveLocation("batch4-tree-uia-" + Guid.NewGuid().ToString("N"));
        DriveBackendFactory.RegisterForTesting(loc, () => new LocalFolderPassthroughBackend(localDir));

        var vault = new VaultProfile
        {
            Id = "batch4-tree-v1",
            Name = "TreeDrive",
            EncryptedFolder = loc,
            DrivePath = "/My Drive/TreeDrive",
            AccountEmail = "tree@example.com",
            Disconnected = false
        };

        AppSettings.PathForTesting.Value = settingsPath;
        GoogleAccount.SignedInForTesting.Value = "tree@example.com";
        StoreLicense.LicensedForTesting.Value = true;
        new AppSettings { Vaults = [vault] }.Save();
        NativeUnlock.Connect(vault);

        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));

            static void PumpUntil(Func<bool> condition, TimeSpan timeout)
            {
                var deadline = DateTime.UtcNow + timeout;
                while (!condition())
                {
                    if (DateTime.UtcNow >= deadline) break;
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        () => frame.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    Thread.Sleep(10);
                }
            }

            static void PumpIdle()
            {
                for (var i = 0; i < 3; i++)
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.ContextIdle,
                        () => frame.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }
            }

            static TreeViewItem? FindTreeNodeByName(ItemsControl parent, string name) =>
                parent.Items.OfType<TreeViewItem>().FirstOrDefault(item => AutomationProperties.GetName(item) == name);

            static System.Windows.Automation.Provider.ISelectionItemProvider GetSelectionProviderViaRealUiaTree(
                VaultExplorerWindow window, TreeView tree, params string[] pathNames)
            {
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight));
                content.Arrange(new Rect(0, 0, VaultExplorerWindow.DefaultWidth, VaultExplorerWindow.DefaultHeight));
                content.UpdateLayout();
                tree.UpdateLayout();

                var treePeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(tree);
                Assert.NotNull(treePeer);
                treePeer!.ResetChildrenCache();

                System.Windows.Automation.Peers.AutomationPeer? current = null;
                var children = treePeer.GetChildren();
                foreach (var name in pathNames)
                {
                    Assert.NotNull(children);
                    current = children!.FirstOrDefault(p => p.GetName() == name);
                    Assert.NotNull(current);
                    Assert.Equal("TreeViewDataItemAutomationPeer", current!.GetType().Name);
                    current.ResetChildrenCache();
                    children = current.GetChildren();
                }

                Assert.NotNull(current);
                return Assert.IsAssignableFrom<System.Windows.Automation.Provider.ISelectionItemProvider>(
                    current!.GetPattern(System.Windows.Automation.Peers.PatternInterface.SelectionItem));
            }

            var host = new ExplorerHost
            {
                Queue = new TransferQueue(dispatcher),
                ShowTransfer = (_, _) => { },
                ProviderFor = _ => null,
                OpenSettings = _ => { }
            };
            var window = new VaultExplorerWindow(host) { ThemeMode = ThemeMode.Light, ShowActivated = false };
            try
            {
                var loadTask = window.LoadForTesting();
                PumpUntil(() => loadTask.IsCompleted, TimeSpan.FromSeconds(5));
                Assert.True(loadTask.IsCompletedSuccessfully);

                var tree = window.TreeForTesting;
                var rootNode = Assert.Single(tree.Items.OfType<TreeViewItem>());
                var rootName = AutomationProperties.GetName(rootNode);
                rootNode.IsExpanded = true;
                PumpUntil(() => FindTreeNodeByName(rootNode, "Docs") is not null, TimeSpan.FromSeconds(5));

                var docsNode = FindTreeNodeByName(rootNode, "Docs");
                Assert.NotNull(docsNode);
                Assert.Equal(new ExplorerLocation(vault.Id, ""), window.LocationForTesting);

                // 1. Real UIA path (TreeViewAutomationPeer -> TreeViewDataItemAutomationPeer -> SelectionItemPattern.Select())
                //    on /Docs navigates the right pane to /Docs.
                GetSelectionProviderViaRealUiaTree(window, tree, rootName, "Docs").Select();
                PumpUntil(() => window.LocationForTesting == new ExplorerLocation(vault.Id, "Docs"), TimeSpan.FromSeconds(5));
                Assert.Equal(new ExplorerLocation(vault.Id, "Docs"), window.LocationForTesting);

                // 2. Expand /Docs and navigate to /Docs/Sub via real UIA TreeViewDataItemAutomationPeer.Select().
                docsNode!.IsExpanded = true;
                PumpUntil(() => FindTreeNodeByName(docsNode, "Sub") is not null, TimeSpan.FromSeconds(5));
                var subNode = FindTreeNodeByName(docsNode, "Sub");
                Assert.NotNull(subNode);

                GetSelectionProviderViaRealUiaTree(window, tree, rootName, "Docs", "Sub").Select();
                PumpUntil(() => window.LocationForTesting == new ExplorerLocation(vault.Id, "Docs/Sub"), TimeSpan.FromSeconds(5));
                Assert.Equal(new ExplorerLocation(vault.Id, "Docs/Sub"), window.LocationForTesting);
                Assert.True(subNode!.IsSelected);

                // 3. Trigger a tree folder refresh on /Docs (clears & rebuilds docsNode.Items while Sub is selected):
                //    _pane.Location MUST stay at /Docs/Sub and NEVER bounce up to /Docs!
                window.RefreshTreeFolderForTesting(vault.Id, "Docs");
                PumpUntil(() =>
                {
                    var rebuiltSub = FindTreeNodeByName(docsNode, "Sub");
                    return rebuiltSub is not null && !ReferenceEquals(rebuiltSub, subNode) && rebuiltSub.IsSelected;
                }, TimeSpan.FromSeconds(5));
                PumpIdle();

                Assert.Equal(new ExplorerLocation(vault.Id, "Docs/Sub"), window.LocationForTesting);
                var currentSubNode = FindTreeNodeByName(docsNode, "Sub");
                Assert.NotNull(currentSubNode);
                Assert.True(currentSubNode!.IsSelected);

                // 4. Holding Key.Down across TreeViewItems emits auto-repeat PreviewKeyDown ticks (including an extra
                //    repeat at the bottom node). Navigation MUST wait until KeyUp and MUST still navigate once on KeyUp
                //    even after a repeat tick at the final node.
                static KeyEventArgs MakeKeyEvent(PresentationSource source, RoutedEvent routedEvent, Key key, bool isRepeat = false)
                {
                    var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = routedEvent };
                    if (isRepeat)
                    {
                        var repeatField = typeof(KeyEventArgs).GetField("_isRepeat", BindingFlags.Instance | BindingFlags.NonPublic);
                        Assert.NotNull(repeatField);
                        repeatField!.SetValue(args, true);
                        Assert.True(args.IsRepeat);
                    }
                    return args;
                }

                var alphaNode = FindTreeNodeByName(rootNode, "Alpha");
                Assert.NotNull(alphaNode);
                docsNode.IsExpanded = false;

                GetSelectionProviderViaRealUiaTree(window, tree, rootName).Select();
                PumpUntil(() => window.LocationForTesting == new ExplorerLocation(vault.Id, ""), TimeSpan.FromSeconds(5));
                Assert.Equal(new ExplorerLocation(vault.Id, ""), window.LocationForTesting);
                Assert.True(rootNode.IsSelected);

                var inputSource = new StubPresentationSource(window);

                // Initial Key.Down on root -> selection moves to Alpha (still held, must not navigate yet).
                rootNode.RaiseEvent(MakeKeyEvent(inputSource, UIElement.PreviewKeyDownEvent, Key.Down, isRepeat: false));
                alphaNode!.IsSelected = true;
                PumpIdle();
                Assert.Equal(new ExplorerLocation(vault.Id, ""), window.LocationForTesting);

                // Auto-repeat Key.Down on Alpha -> selection moves to Docs (still held, must not navigate yet).
                alphaNode.RaiseEvent(MakeKeyEvent(inputSource, UIElement.PreviewKeyDownEvent, Key.Down, isRepeat: true));
                docsNode.IsSelected = true;
                PumpIdle();
                Assert.Equal(new ExplorerLocation(vault.Id, ""), window.LocationForTesting);

                // Extra auto-repeat Key.Down while already at the bottom node (Docs) must NOT overwrite _treeKeySelection.
                docsNode.RaiseEvent(MakeKeyEvent(inputSource, UIElement.PreviewKeyDownEvent, Key.Down, isRepeat: true));
                PumpIdle();
                Assert.Equal(new ExplorerLocation(vault.Id, ""), window.LocationForTesting);

                // Releasing Key.Down navigates once to the final selected node (/Docs).
                docsNode.RaiseEvent(MakeKeyEvent(inputSource, UIElement.KeyUpEvent, Key.Down));
                PumpUntil(() => window.LocationForTesting == new ExplorerLocation(vault.Id, "Docs"), TimeSpan.FromSeconds(5));
                Assert.Equal(new ExplorerLocation(vault.Id, "Docs"), window.LocationForTesting);

                // 5. Real UIA AddToSelection() respects WPF single-select (throws while another node is selected, without navigating)
                //    and navigates cleanly once no other node is selected (via RemoveFromSelection() -> AddToSelection()).
                var alphaSelectionProvider = GetSelectionProviderViaRealUiaTree(window, tree, rootName, "Alpha");
                Assert.Throws<InvalidOperationException>(() => alphaSelectionProvider.AddToSelection());
                PumpIdle();
                Assert.Equal(new ExplorerLocation(vault.Id, "Docs"), window.LocationForTesting);

                GetSelectionProviderViaRealUiaTree(window, tree, rootName, "Docs").RemoveFromSelection();
                Assert.False(docsNode.IsSelected);
                alphaSelectionProvider.AddToSelection();
                PumpUntil(() => window.LocationForTesting == new ExplorerLocation(vault.Id, "Alpha"), TimeSpan.FromSeconds(5));
                Assert.Equal(new ExplorerLocation(vault.Id, "Alpha"), window.LocationForTesting);
                Assert.True(alphaNode.IsSelected);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RemoveAsync_timeout_restores_connected_state_instead_of_stranding_drive_disconnected()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                System.Threading.SynchronizationContext.SetSynchronizationContext(
                    new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));

                var settingsPath = Path.Combine(_root, "remove-timeout-settings.json");
                var syncDir = Path.Combine(_root, "remove-timeout-sync");
                var localBacking = Path.Combine(_root, "remove-timeout-backing");
                Directory.CreateDirectory(syncDir);
                Directory.CreateDirectory(localBacking);

                var location = VaultStorage.GoogleDrivePrefix + "remove-timeout-" + Guid.NewGuid().ToString("N");
                var vault = new VaultProfile
                {
                    Id = "v-remove-timeout",
                    Name = "My Drive",
                    EncryptedFolder = location,
                    DrivePath = "/My Drive",
                    SyncFolder = syncDir,
                    ExplorerSync = true,
                    AccountEmail = "owner@example.com",
                    AccountSub = "sub-remove-timeout",
                    IsMyDriveRoot = true,
                    Disconnected = false
                };

                AppSettings.PathForTesting.Value = settingsPath;
                StoreLicense.LicensedForTesting.Value = true;
                var accounts = new GoogleAccountRegistry(null, null);
                accounts.AddForTesting("owner@example.com", sub: "sub-remove-timeout");
                GoogleAccounts.ForTesting.Value = accounts;
                DriveBackendFactory.RegisterForTesting(location, () => new LocalFolderPassthroughBackend(localBacking));
                new AppSettings { Vaults = [vault] }.Save();
                Assert.True(NativeUnlock.Connect(vault));
                Assert.True(NativeUnlock.IsConnected(vault));

                var shownDialogs = new List<string>();
                Dialogs.ShowForTesting = dlg =>
                {
                    shownDialogs.Add(dlg.Title);
                    if (dlg.Title == Loc.T("一覧から削除しますか？"))
                    {
                        var okButton = LogicalDescendants(dlg.Content as DependencyObject ?? dlg)
                            .OfType<Button>()
                            .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "ConfirmOkButton");
                        Assert.NotNull(okButton);
                        okButton!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        return;
                    }
                    dlg.Close();
                };

                var changedIds = new List<string>();
                void OnChanged(string id) => changedIds.Add(id);
                NativeUnlock.Changed += OnChanged;

                using var heldProvider = new CloudFilesProvider(syncDir, new LocalFolderPassthroughBackend(localBacking))
                {
                    VaultId = vault.Id,
                    BaselineFile = Path.Combine(_root, "remove-timeout.sync"),
                    SyncStateFlushDelay = TimeSpan.Zero
                };

                var window = new CryptDriveWindow(id => id == vault.Id ? heldProvider : null, () => [])
                {
                    AllowClose = true,
                    ShowActivated = false,
                    ShowInTaskbar = false
                };
                try
                {
                    var task = window.RemoveAsync(vault, releaseTimeout: TimeSpan.Zero);
                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                    while (!task.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Background,
                            new Action(() => frame.Continue = false));
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                        Thread.Sleep(10);
                    }
                    Assert.True(task.IsCompleted, "RemoveAsync did not finish in time");
                    task.GetAwaiter().GetResult();

                    Assert.Contains(Loc.T("まだ削除できません"), shownDialogs);
                    Assert.True(NativeUnlock.IsConnected(vault));
                    Assert.False(NativeUnlock.IsLockedThisSession(vault));
                    var saved = Assert.Single(AppSettings.Load().Vaults, v => v.Id == vault.Id);
                    Assert.False(saved.Disconnected);
                    Assert.True(changedIds.Count(id => id == vault.Id) >= 2,
                        "Expected NativeUnlock.Changed on Lock and again on Connect recovery.");
                }
                finally
                {
                    NativeUnlock.Changed -= OnChanged;
                    Dialogs.ShowForTesting = null;
                    GoogleAccounts.ForTesting.Value = null;
                    window.Close();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class StubPresentationSource(Visual root) : PresentationSource
    {
        public override Visual RootVisual { get => root; set { } }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    private sealed class StubGoogleDocsHandler : HttpMessageHandler
    {
        public int ListRequests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri?.AbsoluteUri ?? "";
            string json;
            if (uri.Contains("/files/root", StringComparison.Ordinal))
            {
                json = """{"id":"root-canonical-1","name":"My Drive","mimeType":"application/vnd.google-apps.folder","trashed":false}""";
            }
            else
            {
                Interlocked.Increment(ref ListRequests);
                json = """{"files":[{"id":"doc1","name":"企画書","mimeType":"application/vnd.google-apps.document","webViewLink":"https://docs.google.com/document/d/doc1/edit","modifiedTime":"2026-01-01T00:00:00Z","trashed":false}]}""";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
