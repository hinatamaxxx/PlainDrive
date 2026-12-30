#pragma warning disable WPF0001
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Shared STA runner, local-folder test storage helper, and WinUI 3 layout/surface invariants for WPF UI tests.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class WindowPagesTests
{
    /// <summary>A folder on this PC registered under a Google Drive location string for offline UI tests.</summary>
    internal sealed class DriveFolder(string location, string folder) : IVaultStorage
    {
        private readonly LocalVaultStorage _local = new(folder);
        public string Location => location;
        public bool IsRemote => false;
        public StorageEntry? Find(string path) => _local.Find(path);
        public IReadOnlyList<StorageEntry> List(string directory) => _local.List(directory);
        public byte[] ReadAllBytes(string path) => _local.ReadAllBytes(path);
        public Task<IStorageReadSession> OpenReadSessionAsync(string path, string? expectedRevision, CancellationToken cancellationToken) =>
            _local.OpenReadSessionAsync(path, expectedRevision, cancellationToken);
        public void WriteAllBytes(string path, byte[] content) => _local.WriteAllBytes(path, content);
        public Task WriteAsync(string path, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken) =>
            _local.WriteAsync(path, length, modifiedUtc, write, cancellationToken);
        public void CreateDirectory(string path) => _local.CreateDirectory(path);
        public void Delete(string path) => _local.Delete(path);
        public void Move(string oldPath, string newPath) => _local.Move(oldPath, newPath);
        public void Dispose() { }
    }

    internal static void OnSta(Action test)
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the STA test did not finish");
        failure?.Throw();
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var inner in LogicalDescendants(child)) yield return inner;
        }
    }

    /// <summary>
    /// WinUI 3 (Fluent 2) 4 epx grid &amp; surface contracts on the main settings window and dialogs:
    /// symmetric 24 DIP left/right visual gutters (667 DIP card width at 924 DIP default width with NavigationWidth = 208),
    /// NavigationItem MinHeight == 36, and ContentDialog-style Dialogs.Footer top 1px border &amp; (24,16,24,16) padding.
    /// </summary>
    [Fact]
    public void WinUI3_layout_margins_navigation_height_and_dialog_footer_contracts_hold()
    {
        var tempRoot = Path.Combine(TestIsolation.Root, "winui3-contracts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var settingsPath = Path.Combine(tempRoot, "settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        GoogleAccount.SignedInForTesting.Value = null;
        GoogleAccounts.ForTesting.Value = null;
        GoogleAuth.ClientFileForTesting.Value = Path.Combine(tempRoot, "missing-client.json");
        GoogleAuth.SisterClientCandidatesForTesting.Value = [];
        StoreLicense.LicensedForTesting.Value = true;
        VaultCatalog.IsDevModeForTesting.Value = false;
        Loc.SetForTesting(Loc.Source);
        new AppSettings().Save();

        try
        {
            OnSta(() =>
            {
                var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light, AllowClose = true };
                try
                {
                    Assert.Equal(208, CryptDriveWindow.NavigationWidth);
                    Assert.Equal(44, CryptDriveWindow.HeaderHeight);
                    Assert.Equal(924, CryptDriveWindow.DefaultWidth);
                    Assert.Equal(612, CryptDriveWindow.DefaultHeight);

                    var scrollWidth = CryptDriveWindow.DefaultWidth - CryptDriveWindow.NavigationWidth - 1;
                    var content = window.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                    var leftGutter = content.Margin.Left;
                    var rightGutter = scrollWidth - leftGutter - content.Width;
                    Assert.Equal(24, leftGutter);
                    Assert.Equal(leftGutter, rightGutter);
                    Assert.Equal(667, content.Width);

                    var navButtons = LogicalDescendants(window).OfType<Button>().Where(b => b.Tag is CryptDriveWindow.Page).ToList();
                    Assert.Equal(5, navButtons.Count);
                    Assert.All(navButtons, button => Assert.Equal(36, button.MinHeight));

                    var footer = Dialogs.Footer(Dialogs.Action(Loc.T("閉じる"), accent: true));
                    Assert.Equal(new Thickness(0, 1, 0, 0), footer.BorderThickness);
                    Assert.Equal(new Thickness(24, 16, 24, 16), footer.Padding);

                    // Every page fits within one 612 DIP window (viewport height = 612 - 44 - 1 = 567 DIP) without scrolling.
                    var maxPageHeight = CryptDriveWindow.DefaultHeight - CryptDriveWindow.HeaderHeight - 1;
                    foreach (var licensed in new[] { false, true })
                    {
                        StoreLicense.LicensedForTesting.Value = licensed;
                        foreach (var page in new[]
                        {
                            CryptDriveWindow.Page.Vaults,
                            CryptDriveWindow.Page.Account,
                            CryptDriveWindow.Page.General,
                            CryptDriveWindow.Page.Updates,
                            CryptDriveWindow.Page.About
                        })
                        {
                            var built = window.BuildPageForTesting(page, CryptDriveWindow.DefaultWidth);
                            built.Measure(new Size(built.Width + built.Margin.Left + built.Margin.Right, double.PositiveInfinity));
                            // WPF FrameworkElement.DesiredSize already includes Margin.Top and Margin.Bottom.
                            var totalHeight = built.DesiredSize.Height;
                            Assert.True(totalHeight <= maxPageHeight,
                                $"Page {page} (licensed={licensed}) height {totalHeight:F1} DIP exceeds one-screen ceiling {maxPageHeight:F1} DIP");
                        }
                    }
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            AppSettings.PathForTesting.Value = null;
            GoogleAccount.SignedInForTesting.Value = null;
            GoogleAccounts.ForTesting.Value = null;
            GoogleAuth.ClientFileForTesting.Value = null;
            GoogleAuth.SisterClientCandidatesForTesting.Value = null;
            StoreLicense.LicensedForTesting.Value = null;
            VaultCatalog.IsDevModeForTesting.Value = null;
            Loc.SetForTesting(Loc.Source);
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
        }
    }

    private static DependencyObject? FindByAutomationId(DependencyObject root, string id)
    {
        if (System.Windows.Automation.AutomationProperties.GetAutomationId(root) == id)
            return root;
        foreach (var child in LogicalDescendants(root))
        {
            if (System.Windows.Automation.AutomationProperties.GetAutomationId(child) == id)
                return child;
        }
        return null;
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("fr")]
    public void StoreUpdateCard_locks_primary_button_width_with_zero_horizontal_shift(string lang)
    {
        var tempRoot = Path.Combine(TestIsolation.Root, $"store-width-{lang}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        var settingsPath = Path.Combine(tempRoot, "settings.json");
        AppSettings.PathForTesting.Value = settingsPath;
        MsixPackage.KindForTesting.Value = PackageKind.Store;
        StoreLicense.LicensedForTesting.Value = true;
        StorePackageUpdater.ResetForTesting();
        new AppSettings().Save();

        try
        {
            OnSta(() =>
            {
                Loc.SetForTesting(lang);
                var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light, AllowClose = true };
                UiFonts.Apply(window);
                try
                {
                    (double PrimaryWidth, double StoreX) Measure(string expectedPrimaryId)
                    {
                        var page = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        page.Measure(new Size(page.Width, double.PositiveInfinity));
                        page.Arrange(new Rect(0, 0, page.Width, page.DesiredSize.Height));
                        page.UpdateLayout();

                        var card = Assert.IsType<Border>(FindByAutomationId(page, "StoreUpdateCard"));
                        var primary = Assert.IsType<Button>(FindByAutomationId(card, expectedPrimaryId));
                        var storeBtn = Assert.IsType<Button>(FindByAutomationId(card, "OpenMicrosoftStoreButton"));
                        return (primary.ActualWidth, storeBtn.TranslatePoint(new Point(0, 0), card).X);
                    }

                    window.SetUpdateUiState(default);
                    var idle = Measure("StoreCheckUpdateButton");

                    StorePackageUpdater.SimulateExternalUpdateBlockedForTesting("9.9.9");
                    window.SetUpdateUiState(default);
                    var pending = Measure("StoreInstallUpdateButton");

                    Assert.Equal(idle.PrimaryWidth, pending.PrimaryWidth);
                    Assert.Equal(idle.StoreX, pending.StoreX);
                    Assert.True(idle.PrimaryWidth > 0);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            StorePackageUpdater.ResetForTesting();
            MsixPackage.KindForTesting.Value = null;
            StoreLicense.LicensedForTesting.Value = null;
            AppSettings.PathForTesting.Value = null;
            Loc.SetForTesting(Loc.Source);
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
        }
    }

#if !STORE_BUILD
    [Fact]
    public void SisterOAuthPreviewToggle_simulates_sister_detection_and_restores_real_client_on_off()
    {
        var tempRoot = Path.Combine(TestIsolation.Root, "sister-preview-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        var settingsPath = Path.Combine(tempRoot, "settings.json");
        var realClientPath = Path.Combine(tempRoot, "google-client.json");
        const string realClientJson = """{"installed":{"client_id":"real-client.apps.googleusercontent.com","client_secret":"real-secret","project_id":"real-project-id"}}""";
        File.WriteAllText(realClientPath, realClientJson);

        AppSettings.PathForTesting.Value = settingsPath;
        GoogleAuth.ClientFileForTesting.Value = realClientPath;
        GoogleAuth.SisterClientCandidatesForTesting.Value = [];
        GoogleAccount.SignedInForTesting.Value = null;
        GoogleAccounts.ForTesting.Value = null;
        MsixPackage.KindForTesting.Value = PackageKind.None;
        StoreLicense.LicensedForTesting.Value = false;
        Loc.SetForTesting(Loc.Source);
        new AppSettings().Save();

        try
        {
            OnSta(() =>
            {
                var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light, AllowClose = true };
                try
                {
                    // Check StoreUpdatePreviewToggle also has accessible UIA Name.
                    var updatesPage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                    var updateToggle = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(FindByAutomationId(updatesPage, "StoreUpdatePreviewToggle"));
                    Assert.False(string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(updateToggle)));

                    // Default OFF: real client is visible, OnboardingImportSisterClientButton is absent.
                    Assert.True(GoogleAuth.HasClient);
                    Assert.Equal("real-project-id", GoogleAuth.ClientProject);
                    var offPage = window.BuildPageForTesting(CryptDriveWindow.Page.Account, CryptDriveWindow.DefaultWidth);
                    Assert.Null(FindByAutomationId(offPage, "OnboardingImportSisterClientButton"));
                    var sisterToggle = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(FindByAutomationId(offPage, "SisterOAuthPreviewToggle"));
                    Assert.False(sisterToggle.IsChecked == true);
                    Assert.False(string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(sisterToggle)));

                    // Toggle ON -> SisterAvailableUnconfigured: HasClient/CurrentClient report unconfigured, OnboardingImportSisterClientButton visible!
                    sisterToggle.IsChecked = true;
                    Assert.Equal(GoogleAuth.DevSisterPreviewMode.SisterAvailableUnconfigured, GoogleAuth.SisterPreviewMode);
                    Assert.False(GoogleAuth.HasClient);
                    Assert.Null(GoogleAuth.CurrentClient);
                    var detected = GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true);
                    Assert.NotNull(detected);
                    Assert.Equal("cryptdrive-plaindrive-demo", detected!.Project);

                    var onPage = window.BuildPageForTesting(CryptDriveWindow.Page.Account, CryptDriveWindow.DefaultWidth);
                    Assert.NotNull(FindByAutomationId(onPage, "OnboardingImportSisterClientButton"));
                    Assert.NotNull(FindByAutomationId(onPage, "ImportSisterGoogleClientButton"));
                    Assert.NotNull(FindByAutomationId(onPage, "SisterOAuthPreviewStartupDialogButton"));
                    Assert.NotNull(FindByAutomationId(onPage, "SisterOAuthPreviewWizardButton"));

                    // Toggle OFF -> restores real client untouched on disk.
                    var toggleOn = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(FindByAutomationId(onPage, "SisterOAuthPreviewToggle"));
                    Assert.True(toggleOn.IsChecked == true);
                    toggleOn.IsChecked = false;
                    Assert.Equal(GoogleAuth.DevSisterPreviewMode.Off, GoogleAuth.SisterPreviewMode);
                    Assert.True(GoogleAuth.HasClient);
                    Assert.Equal("real-project-id", GoogleAuth.ClientProject);
                    Assert.Equal(realClientJson, File.ReadAllText(realClientPath));

                    var restoredPage = window.BuildPageForTesting(CryptDriveWindow.Page.Account, CryptDriveWindow.DefaultWidth);
                    Assert.Null(FindByAutomationId(restoredPage, "OnboardingImportSisterClientButton"));
                }
                finally
                {
                    GoogleAuth.SisterPreviewMode = GoogleAuth.DevSisterPreviewMode.Off;
                    window.Close();
                }
            });
        }
        finally
        {
            GoogleAuth.SisterPreviewMode = GoogleAuth.DevSisterPreviewMode.Off;
            AppSettings.PathForTesting.Value = null;
            GoogleAuth.ClientFileForTesting.Value = null;
            GoogleAuth.SisterClientCandidatesForTesting.Value = null;
            GoogleAccount.SignedInForTesting.Value = null;
            GoogleAccounts.ForTesting.Value = null;
            MsixPackage.KindForTesting.Value = null;
            StoreLicense.LicensedForTesting.Value = null;
            Loc.SetForTesting(Loc.Source);
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
        }
    }
#endif
}
