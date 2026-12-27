#pragma warning disable WPF0001
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Regression tests for live license transitions in the Google API Setup Wizard and modal Demo Explorer cleanup.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class InAppSetupAndLicenseGateTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "iap-wizard", Guid.NewGuid().ToString("N"));

    public InAppSetupAndLicenseGateTests()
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
        GoogleAuth.VerifyClientForTesting.Value = null;
        DriveSpace.SetForTesting(null);
        CryptDriveWindow.OpenBrowserForTesting.Value = null;
        CryptDriveWindow.OpenExplorerFolderForTesting = null;
        CryptDriveWindow.PickClientJsonForTesting = null;
        DemoVault.InstantDownloadForTesting = false;
        DemoVault.LockAndCleanUpOnLicense();
        NativeUnlock.ResetForTesting();
        Loc.SetForTesting(Loc.Source);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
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

    private static string Words(Button button) => button.Content switch
    {
        string text => text,
        StackPanel panel => panel.Children.OfType<TextBlock>().LastOrDefault()?.Text ?? "",
        _ => ""
    };

    private static void Press(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    [Fact]
    public void ShowGoogleSetupWizardDialog_live_refreshes_from_trial_to_licensed_when_StoreLicense_changes()
    {
        GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "missing.json");
        WindowPagesTests.OnSta(() =>
        {
            static void Pump(Dispatcher dispatcher)
            {
                var frame = new DispatcherFrame();
                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }

            var prevShow = Dialogs.ShowForTesting;
            var main = new CryptDriveWindow(_ => null, () => []);
            try
            {
                StoreLicense.LicensedForTesting.Value = null;
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);

                Dialogs.ShowForTesting = dialog =>
                {
                    // Choice view starts in trial mode with "WizardCancelButton" and trial tooltip on WizardChoiceSelectJson.
                    Assert.NotNull(ById<Button>(dialog, "WizardCancelButton"));
                    Assert.Contains("簡易確認", ById<Button>(dialog, "WizardChoiceSelectJson").ToolTip?.ToString() ?? "");
                    StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                    Pump(dialog.Dispatcher);
                    Assert.Contains("ログイン", ById<Button>(dialog, "WizardChoiceSelectJson").ToolTip?.ToString() ?? "");

                    // Direct input view switches from trial verification text to full Google login text when licensed.
                    StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                    Press(ById<Button>(dialog, "WizardDirectInputLink"));
                    Assert.Equal("登録して接続キーを確認", Words(ById<Button>(dialog, "WizardDirectSignInButton")));
                    StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                    Pump(dialog.Dispatcher);
                    Assert.Equal("登録して Google にログイン", Words(ById<Button>(dialog, "WizardDirectSignInButton")));

                    dialog.Close();
                };
                main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: true);
            }
            finally
            {
                StoreLicense.ResetForTesting();
                Dialogs.ShowForTesting = prevShow;
                main.AllowClose = true;
                main.Close();
            }
        });
    }

    [Fact]
    public void CloseDemoExplorers_closes_owned_modal_dialog_without_deadlock_when_license_activates()
    {
        AppSettings.PathForTesting.Value = Path.Combine(_root, "settings-modal.json");
        new AppSettings().Save();

        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var prevShow = Dialogs.ShowForTesting;
            StoreLicense.LicensedForTesting.Value = null;
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            var main = new CryptDriveWindow(_ => null, () => []) { ShowActivated = false, ShowInTaskbar = false };
            main.ShowExplorerForTesting = explorer =>
            {
                explorer.ShowActivated = false;
                explorer.ShowInTaskbar = false;
                explorer.WindowStartupLocation = WindowStartupLocation.Manual;
                explorer.Left = -20000;
                explorer.Top = -20000;
                explorer.Show();
            };

            try
            {
                // 1. Owned modal ShowDialog() on a Demo Explorer closes cleanly before the explorer closes (no deadlock).
                main.OpenOrActivateExplorer(DemoVault.VaultId);
                var demoExplorer = Assert.Single(main.ExplorerWindows);
                var modal = new Window
                {
                    Owner = demoExplorer,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                    Width = 200,
                    Height = 120
                };
                var closedByHelper = false;
                modal.Loaded += (_, _) => modal.Dispatcher.BeginInvoke(() =>
                {
                    closedByHelper = main.CloseDemoExplorers();
                });
                modal.ShowDialog();

                Assert.True(closedByHelper);
                Assert.Empty(main.ExplorerWindows);

                // 2. RefreshLicenseStatusAsync from a Demo Explorer closes the demo explorer BEFORE opening the confirmation modal
                //    so the confirmation modal never attaches to the dying Demo Explorer window.
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                main.OpenOrActivateExplorer(DemoVault.VaultId);
                var demoForRefresh = Assert.Single(main.ExplorerWindows);
                StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);

                Window? confirmationOwner = demoForRefresh;
                var messageShown = false;
                Dialogs.ShowForTesting = dlg =>
                {
                    messageShown = true;
                    confirmationOwner = dlg.Owner;
                    Assert.Empty(main.ExplorerWindows);
                    dlg.Close();
                };

                var refreshTask = main.RefreshLicenseStatusAsync(demoForRefresh);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!refreshTask.IsCompleted && DateTime.UtcNow < deadline)
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.True(refreshTask.IsCompleted);
                refreshTask.GetAwaiter().GetResult();

                Assert.True(messageShown);
                Assert.NotSame(demoForRefresh, confirmationOwner);
                Assert.Empty(main.ExplorerWindows);

                // 3. CloseDemoExplorers cleanly closes a busy Setup Wizard (_verifyingClient == true) owned by a
                //    Demo Explorer without cancelling Closing or hanging ShowDialog().
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "missing-busy-demo.json");
                var verifyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                GoogleAuth.VerifyClientForTesting.Value = async (_, _, _) =>
                {
                    verifyStarted.TrySetResult();
                    await releaseVerify.Task;
                };
                main.OpenOrActivateExplorer(DemoVault.VaultId);
                var demoForBusyWizard = Assert.Single(main.ExplorerWindows);
                var closedBusyWizard = false;
                var normalCloseWasBlocked = false;
                Dialogs.ShowForTesting = dialog =>
                {
                    dialog.ShowActivated = false;
                    dialog.ShowInTaskbar = false;
                    dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                    dialog.Left = -20000;
                    dialog.Top = -20000;
                    dialog.Loaded += async (_, _) =>
                    {
                        Press(ById<Button>(dialog, "WizardDirectInputLink"));
                        ById<TextBox>(dialog, "WizardClientIdBox").Text = "1234567890-test.apps.googleusercontent.com";
                        ById<SecretBox>(dialog, "WizardClientSecretBox").Password = "GOCSPX-test-secret";
                        Press(ById<Button>(dialog, "WizardDirectSignInButton"));
                        await verifyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        dialog.Close();
                        normalCloseWasBlocked = dialog.IsLoaded;
                        closedBusyWizard = main.CloseDemoExplorers();
                    };
                    dialog.ShowDialog();
                };
                main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: false, owner: demoForBusyWizard);
                releaseVerify.TrySetResult();
                GoogleAuth.VerifyClientForTesting.Value = null;
                Assert.True(normalCloseWasBlocked);
                Assert.True(closedBusyWizard);
                Assert.Empty(main.ExplorerWindows);

                // 4. Synchronous CloseDemoExplorers() (as in PurchaseLicenseAsync / RefreshLicenseStatusAsync) before
                //    licenseChanged's BeginInvoke still reopens the licensed Explorer when UpgradeDemoExplorerOnInitialLicense was set.
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                main.OpenOrActivateExplorer(DemoVault.VaultId);
                Assert.Single(main.ExplorerWindows);
                main.UpgradeDemoExplorerOnInitialLicense = true;
                StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                Assert.True(main.CloseDemoExplorers());
                Assert.Empty(main.ExplorerWindows);
                Assert.True(main.UpgradeDemoExplorerOnInitialLicense);

                var pumpFrame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => pumpFrame.Continue = false));
                Dispatcher.PushFrame(pumpFrame);

                var reopenedLicensed = Assert.Single(main.ExplorerWindows);
                Assert.False(reopenedLicensed.ShowsVault(DemoVault.VaultId));
                Assert.False(main.UpgradeDemoExplorerOnInitialLicense);
            }
            finally
            {
                GoogleAuth.VerifyClientForTesting.Value = null;
                GoogleAuth.ClientFileForTesting.Value = null;
                StoreLicense.ResetForTesting();
                foreach (var explorer in main.ExplorerWindows.ToList()) explorer.Close();
                Dialogs.ShowForTesting = prevShow;
                main.AllowClose = true;
                main.Close();
            }
        });
    }

    [Fact]
    public void ShowGoogleSetupWizardDialog_rebuilds_and_omits_trial_purchase_link_when_license_flips_while_busy()
    {
        GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "missing-busy.json");
        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            static void Pump(Dispatcher dispatcher)
            {
                var frame = new DispatcherFrame();
                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }

            static void PumpUntil(Dispatcher dispatcher, Func<bool> done)
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!done() && DateTime.UtcNow < deadline)
                    Pump(dispatcher);
                Assert.True(done(), "wizard state did not settle in time");
            }

            var prevShow = Dialogs.ShowForTesting;
            var main = new CryptDriveWindow(_ => null, () => []);
            try
            {
                StoreLicense.LicensedForTesting.Value = null;

                // 1. StoreLicense flips to licensed while JSON picker is open (_pickingJson == true) and user cancels picker:
                //    pending rebuild flushes immediately on picker return so select-JSON tooltip updates to licensed wording.
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                Dialogs.ShowForTesting = dialog =>
                {
                    Assert.NotNull(ById<Button>(dialog, "WizardCancelButton"));
                    Assert.Contains("簡易確認", ById<Button>(dialog, "WizardChoiceSelectJson").ToolTip?.ToString() ?? "");
                    CryptDriveWindow.PickClientJsonForTesting = _ =>
                    {
                        StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                        Pump(dialog.Dispatcher);
                        return null;
                    };
                    Press(ById<Button>(dialog, "WizardChoiceSelectJson"));
                    Pump(dialog.Dispatcher);
                    Assert.Contains("ログイン", ById<Button>(dialog, "WizardChoiceSelectJson").ToolTip?.ToString() ?? "");
                    dialog.Close();
                };
                main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: true);
                CryptDriveWindow.PickClientJsonForTesting = null;

                // 1b. StoreLicense flips to licensed while JSON picker is open and user returns a non-null file:
                //     skips trial ConfirmPickedJsonFilePopup / showVerifyView and runs licensed RegisterGoogleClientFromJsonAsync(preselectedFile: picked).
                var badJsonPath = Path.Combine(_root, "not-oauth-client.json");
                File.WriteAllText(badJsonPath, "{}");
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                var dialogsShown = new List<string>();
                Dialogs.ShowForTesting = dialog =>
                {
                    if (dialog.Title == Loc.T("Google ドライブの接続設定"))
                    {
                        CryptDriveWindow.PickClientJsonForTesting = _ =>
                        {
                            StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                            Pump(dialog.Dispatcher);
                            return badJsonPath;
                        };
                        Press(ById<Button>(dialog, "WizardChoiceSelectJson"));
                        Pump(dialog.Dispatcher);
                        // Licensed error dialog was shown (not trial verify view) and choice view rebuilt with licensed wording.
                        Assert.Contains(Loc.T("登録できませんでした"), dialogsShown);
                        Assert.Contains("ログイン", ById<Button>(dialog, "WizardChoiceSelectJson").ToolTip?.ToString() ?? "");
                        Assert.DoesNotContain(All<Border>(dialog), b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "ApiSetupVerifyStageCard");
                        dialog.Close();
                    }
                    else
                    {
                        dialogsShown.Add(dialog.Title);
                        dialog.Close();
                    }
                };
                main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: true);
                CryptDriveWindow.PickClientJsonForTesting = null;

                // 2. StoreLicense flips to licensed while OAuth client verification is in flight (_verifyingClient == true):
                //    settled verified view omits WizardDonePurchaseLink and labels WizardDoneOkButton "OK".
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                var verifyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                GoogleAuth.VerifyClientForTesting.Value = async (_, _, _) =>
                {
                    verifyStarted.TrySetResult();
                    await releaseVerify.Task;
                };
                Dialogs.ShowForTesting = dialog =>
                {
                    Press(ById<Button>(dialog, "WizardDirectInputLink"));
                    ById<TextBox>(dialog, "WizardClientIdBox").Text = "1234567890-test.apps.googleusercontent.com";
                    ById<SecretBox>(dialog, "WizardClientSecretBox").Password = "GOCSPX-test-secret";
                    Press(ById<Button>(dialog, "WizardDirectSignInButton"));

                    PumpUntil(dialog.Dispatcher, () => verifyStarted.Task.IsCompleted);
                    StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                    Pump(dialog.Dispatcher);
                    releaseVerify.TrySetResult();

                    PumpUntil(dialog.Dispatcher, () => All<Button>(dialog).Any(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "WizardDoneOkButton"));
                    Assert.DoesNotContain(All<Button>(dialog), b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "WizardDonePurchaseLink");
                    Assert.Equal("OK", Words(ById<Button>(dialog, "WizardDoneOkButton")));
                    dialog.Close();
                };
                main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: true);

                // 3. StoreLicense flips to licensed AFTER verification already settled in trial mode:
                //    RenderSettledVerifyView rebuilds without WizardDonePurchaseLink and updates WizardDoneOkButton to "OK".
                GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "missing-busy-3.json");
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                GoogleAuth.VerifyClientForTesting.Value = (_, _, _) => Task.CompletedTask;
                Dialogs.ShowForTesting = dialog =>
                {
                    Press(ById<Button>(dialog, "WizardDirectInputLink"));
                    ById<TextBox>(dialog, "WizardClientIdBox").Text = "1234567890-test.apps.googleusercontent.com";
                    ById<SecretBox>(dialog, "WizardClientSecretBox").Password = "GOCSPX-test-secret";
                    Press(ById<Button>(dialog, "WizardDirectSignInButton"));

                    PumpUntil(dialog.Dispatcher, () => All<Button>(dialog).Any(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "WizardDoneOkButton"));
                    Assert.NotNull(ById<Button>(dialog, "WizardDonePurchaseLink"));
                    Assert.Equal("完了（アプリを試す）", Words(ById<Button>(dialog, "WizardDoneOkButton")));

                    StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                    Pump(dialog.Dispatcher);

                    Assert.DoesNotContain(All<Button>(dialog), b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "WizardDonePurchaseLink");
                    Assert.Equal("OK", Words(ById<Button>(dialog, "WizardDoneOkButton")));
                    dialog.Close();
                };
                main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: true);
            }
            finally
            {
                CryptDriveWindow.PickClientJsonForTesting = null;
                GoogleAuth.VerifyClientForTesting.Value = null;
                StoreLicense.ResetForTesting();
                Dialogs.ShowForTesting = prevShow;
                main.AllowClose = true;
                main.Close();
            }
        });
    }

    [Fact]
    public void FirstLaunch_opens_main_window_directly_with_all_tabs_unlocked_and_PrePurchaseOAuthConfirmDialog_handles_all_three_choices()
    {
        AppSettings.PathForTesting.Value = Path.Combine(_root, "first-launch-prepurchase.json");
        new AppSettings().Save();
        GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "missing-client.json");
        GoogleAccount.SignedInForTesting.Value = null;
        GoogleAccounts.ForTesting.Value = new GoogleAccountRegistry(null, null);

        var prevMode = Environment.GetEnvironmentVariable(StoreLicense.ModeVariable);
        var prevShow = Dialogs.ShowForTesting;
        try
        {
            Environment.SetEnvironmentVariable(StoreLicense.ModeVariable, "unlicensed");
            StoreLicense.LicensedForTesting.Value = null;
            StoreLicense.ResetForTesting();

            WindowPagesTests.OnSta(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var main = new CryptDriveWindow(_ => null, () => [])
                {
                    ThemeMode = ThemeMode.Light,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000
                };
                try
                {
                    // 1) First launch opens main window directly on Page.Vaults with ZERO modal popups and all 5 nav tabs unlocked.
                    var startupPopups = 0;
                    Dialogs.ShowForTesting = dlg => { startupPopups++; dlg.Close(); };
                    Assert.False(main.NeedsInitialSetupFirst);
                    Assert.False(main.ShouldAutoShowGoogleSetupWizard());
                    main.ShowInitialSetupOrMainWindow();
                    Assert.Equal(0, startupPopups);
                    Assert.True(main.IsVisible);
                    Assert.Equal(CryptDriveWindow.Page.Vaults, main.CurrentPageForTesting);
                    var navButtons = All<Button>(main).Where(b => b.Tag is CryptDriveWindow.Page).ToList();
                    Assert.Equal(5, navButtons.Count);
                    Assert.All(navButtons, b => Assert.True(b.IsEnabled));

                    // Updates page displays simplified unlicensed label.
                    var updatesPage = main.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                    Assert.Equal("製品版ライセンス：未購入", ById<TextBlock>(updatesPage, "StoreUpdateLicenseStatus").Text);

                    // 2) LicenseOnboardingCard fits at both 924 and 680 DIP with PurchaseLicenseButton, RefreshLicenseButton, OnboardingOpenSetupWizardButton.
                    foreach (var width in new[] { CryptDriveWindow.DefaultWidth, 680.0 })
                    {
                        var page = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, width);
                        var card = ById<Border>(page, "LicenseOnboardingCard");
                        Assert.Contains(All<TextBlock>(card), t => t.Text == "体験版（デモドライブをお試しいただけます）");
                        Assert.Contains("無料の OAuth 設定が必要です", ById<TextBlock>(card, "LicenseOnboardingNotice").Text);
                        var host = new Window
                        {
                            Width = width,
                            Height = 620,
                            ThemeMode = ThemeMode.Light,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                            WindowStartupLocation = WindowStartupLocation.Manual,
                            Left = -20000,
                            Top = -20000,
                            Content = page
                        };
                        host.Show();
                        try
                        {
                            host.UpdateLayout();
                            foreach (var id in new[] { "PurchaseLicenseButton", "RefreshLicenseButton", "OnboardingOpenSetupWizardButton" })
                            {
                                var btn = ById<Button>(page, id);
                                Assert.True(btn.ActualWidth > 40, $"{width} DIP: {id} width={btn.ActualWidth}");
                                var rightEdge = btn.TranslatePoint(new Point(btn.ActualWidth, 0), page).X;
                                Assert.True(rightEdge <= page.ActualWidth + 1, $"{width} DIP: {id} overflows ({rightEdge:0.0} > {page.ActualWidth:0.0})");
                            }
                        }
                        finally { host.Close(); }
                    }

                    // 3a) PrePurchaseOAuthConfirmDialog -> Cancel does nothing.
                    var vaults = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                    var sequence = new List<string>();
                    Dialogs.ShowForTesting = dlg =>
                    {
                        var id = System.Windows.Automation.AutomationProperties.GetAutomationId(dlg);
                        sequence.Add(string.IsNullOrEmpty(id) ? dlg.Title : id);
                        if (id == "PrePurchaseOAuthConfirmDialog")
                            Press(ById<Button>(dlg, "PrePurchaseCancelButton"));
                        else
                            dlg.Close();
                    };
                    Press(ById<Button>(vaults, "PurchaseLicenseButton"));
                    Assert.Equal(["PrePurchaseOAuthConfirmDialog"], sequence);
                    Assert.False(StoreLicense.IsLicensed);

                    // 3b) PrePurchaseOAuthConfirmDialog -> Try Setup opens GoogleSetupWizardChoiceView without purchasing.
                    sequence.Clear();
                    Dialogs.ShowForTesting = dlg =>
                    {
                        var id = System.Windows.Automation.AutomationProperties.GetAutomationId(dlg);
                        if (id == "PrePurchaseOAuthConfirmDialog")
                        {
                            sequence.Add(id);
                            Press(ById<Button>(dlg, "PrePurchaseTrySetupButton"));
                        }
                        else
                        {
                            ById<Grid>(dlg, "GoogleSetupWizardChoiceView");
                            sequence.Add("GoogleSetupWizardChoiceView");
                            dlg.Close();
                        }
                    };
                    Press(ById<Button>(vaults, "PurchaseLicenseButton"));
                    Assert.Equal(["PrePurchaseOAuthConfirmDialog", "GoogleSetupWizardChoiceView"], sequence);
                    Assert.False(StoreLicense.IsLicensed);

                    // 3c) PrePurchaseOAuthConfirmDialog -> Proceed completes purchase even while !GoogleAuth.HasClient,
                    //     all 5 left-navigation tabs stay unlocked, and SignedOutPrompt opens setup wizard directly!
                    sequence.Clear();
                    Dialogs.ShowForTesting = dlg =>
                    {
                        var id = System.Windows.Automation.AutomationProperties.GetAutomationId(dlg);
                        if (id == "PrePurchaseOAuthConfirmDialog")
                        {
                            sequence.Add(id);
                            Press(ById<Button>(dlg, "PrePurchaseProceedButton"));
                        }
                        else if (dlg.Title == Loc.T("製品版ライセンスの購入（テストモード）"))
                        {
                            sequence.Add("TestModeConfirm");
                            Press(ById<Button>(dlg, "ConfirmOkButton"));
                        }
                        else
                        {
                            sequence.Add(dlg.Title);
                            dlg.Close();
                        }
                    };
                    Press(ById<Button>(vaults, "PurchaseLicenseButton"));
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!StoreLicense.IsLicensed && DateTime.UtcNow < deadline)
                    {
                        var frame = new DispatcherFrame();
                        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
                        Dispatcher.PushFrame(frame);
                    }
                    Assert.True(StoreLicense.IsLicensed);
                    Assert.False(GoogleAuth.HasClient);
                    Assert.Contains("PrePurchaseOAuthConfirmDialog", sequence);
                    Assert.Contains("TestModeConfirm", sequence);

                    main.Refresh();
                    var licensedNavButtons = All<Button>(main).Where(b => b.Tag is CryptDriveWindow.Page).ToList();
                    Assert.Equal(5, licensedNavButtons.Count);
                    Assert.All(licensedNavButtons, b => Assert.True(b.IsEnabled));

                    // 4) SignedOutPrompt while licensed & !GoogleAuth.HasClient shows setup heading & opens setup wizard directly.
                    var signedOutPage = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                    var signedOutCard = ById<Border>(signedOutPage, "SignedOutPrompt");
                    Assert.Contains(All<TextBlock>(signedOutCard), t => t.Text == "Google ドライブの接続設定が必要です");
                    var openWizardBtn = ById<Button>(signedOutCard, "OpenAccountSettings");
                    Assert.Equal("接続設定ウィザードを開く…", Words(openWizardBtn));
                    var openedWizardFromSignedOut = false;
                    Dialogs.ShowForTesting = dlg =>
                    {
                        ById<Grid>(dlg, "GoogleSetupWizardChoiceView");
                        openedWizardFromSignedOut = true;
                        dlg.Close();
                    };
                    Press(openWizardBtn);
                    Assert.True(openedWizardFromSignedOut);

                    // Once client key exists, SignedOutPrompt switches to direct Google sign-in button.
                    var clientJson = Path.Combine(_root, "signed-out-client.json");
                    File.WriteAllText(clientJson, """{"installed":{"client_id":"123.apps.googleusercontent.com","project_id":"p","client_secret":"s"}}""");
                    GoogleAuth.ClientFileForTesting.Value = clientJson;
                    var signedOutWithKey = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                    var signedOutCardWithKey = ById<Border>(signedOutWithKey, "SignedOutPrompt");
                    Assert.Contains(All<TextBlock>(signedOutCardWithKey), t => t.Text == "クラウド アカウントにログインしていません");
                    Assert.Equal("Google にログイン", Words(ById<Button>(signedOutCardWithKey, "OpenAccountSettings")));
                }
                finally
                {
                    main.AllowClose = true;
                    main.Close();
                }
            });
        }
        finally
        {
            Dialogs.ShowForTesting = prevShow;
            Environment.SetEnvironmentVariable(StoreLicense.ModeVariable, prevMode);
            StoreLicense.LicensedForTesting.Value = null;
            StoreLicense.ResetForTesting();
        }
    }

    [Fact]
    public void PrePurchaseDialog_Wizard_and_OnboardingCard_fit_without_clipping_in_all_12_languages()
    {
        AppSettings.PathForTesting.Value = Path.Combine(_root, "all12-layout.json");
        new AppSettings().Save();
        GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "missing-client.json");
        GoogleAccount.SignedInForTesting.Value = null;
        GoogleAccounts.ForTesting.Value = new GoogleAccountRegistry(null, null);
        StoreLicense.LicensedForTesting.Value = false;

        WindowPagesTests.OnSta(() =>
        {
            var prevShow = Dialogs.ShowForTesting;
            var main = new CryptDriveWindow(_ => null, () => [])
            {
                ThemeMode = ThemeMode.Light,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000
            };
            try
            {
                static Rect BoundsIn(FrameworkElement element, System.Windows.Media.Visual root) =>
                    element.TransformToAncestor(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

                foreach (var (code, _) in Loc.Languages.Where(l => l.Code.Length > 0))
                {
                    Loc.SetForTesting(code);
                    UiFonts.Apply(main);

                    // 1) LicenseOnboardingCard at 924 & 680 DIP
                    foreach (var width in new[] { CryptDriveWindow.DefaultWidth, 680.0 })
                    {
                        var page = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, width);
                        var host = new Window
                        {
                            Width = width,
                            Height = 620,
                            ThemeMode = ThemeMode.Light,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                            WindowStartupLocation = WindowStartupLocation.Manual,
                            Left = -20000,
                            Top = -20000,
                            Content = page
                        };
                        UiFonts.Apply(host);
                        host.Show();
                        try
                        {
                            host.UpdateLayout();
                            foreach (var id in new[] { "PurchaseLicenseButton", "RefreshLicenseButton", "OnboardingOpenSetupWizardButton" })
                            {
                                var btn = ById<Button>(page, id);
                                Assert.True(btn.ActualWidth > 40, $"[{code}] {width} DIP: {id} width={btn.ActualWidth}");
                                var rightEdge = btn.TranslatePoint(new Point(btn.ActualWidth, 0), page).X;
                                Assert.True(rightEdge <= page.ActualWidth + 1, $"[{code}] {width} DIP: {id} overflows ({rightEdge:0.0} > {page.ActualWidth:0.0})");
                            }
                        }
                        finally { host.Close(); }
                    }

                    // 2) PrePurchaseOAuthConfirmDialog footer: all 3 buttons fit on a single row with uniform ~32px height and zero overlap/overflow.
                    Dialogs.ShowForTesting = dlg =>
                    {
                        dlg.ShowActivated = false;
                        dlg.ShowInTaskbar = false;
                        dlg.WindowStartupLocation = WindowStartupLocation.Manual;
                        dlg.Left = -20000;
                        dlg.Top = -20000;
                        dlg.Show();
                        try
                        {
                            dlg.UpdateLayout();
                            var cancel = ById<Button>(dlg, "PrePurchaseCancelButton");
                            var trySetup = ById<Button>(dlg, "PrePurchaseTrySetupButton");
                            var proceed = ById<Button>(dlg, "PrePurchaseProceedButton");
                            var cRect = BoundsIn(cancel, dlg);
                            var tRect = BoundsIn(trySetup, dlg);
                            var pRect = BoundsIn(proceed, dlg);

                            Assert.True(cRect.Left >= 12, $"[{code}] Cancel left={cRect.Left:0.0}");
                            Assert.True(cRect.Right + 6 <= tRect.Left, $"[{code}] Cancel({cRect.Right:0.0}) overlaps TrySetup({tRect.Left:0.0})");
                            Assert.True(tRect.Right + 6 <= pRect.Left, $"[{code}] TrySetup({tRect.Right:0.0}) overlaps Proceed({pRect.Left:0.0})");
                            Assert.True(pRect.Right <= dlg.ActualWidth - 12, $"[{code}] Proceed overflows ({pRect.Right:0.0} > {dlg.ActualWidth - 12:0.0})");
                            Assert.True(Math.Abs(cRect.Top - tRect.Top) <= 1.5 && Math.Abs(tRect.Top - pRect.Top) <= 1.5,
                                $"[{code}] Footer buttons not aligned on one row: cancelY={cRect.Top:0.0}, tryY={tRect.Top:0.0}, proceedY={pRect.Top:0.0}");
                            Assert.True(cRect.Height is >= 30 and <= 36 && tRect.Height is >= 30 and <= 36 && pRect.Height is >= 30 and <= 36,
                                $"[{code}] Footer button heights not uniform ~32px: {cRect.Height:0.0}, {tRect.Height:0.0}, {pRect.Height:0.0}");
                        }
                        finally { dlg.Close(); }
                    };
                    main.PromptUnconfiguredPurchaseChoice();

                    // 3) ShowGoogleSetupWizardDialog at MinWidth (660) & default (780) DIP
                    Dialogs.ShowForTesting = dlg =>
                    {
                        dlg.ShowActivated = false;
                        dlg.ShowInTaskbar = false;
                        dlg.WindowStartupLocation = WindowStartupLocation.Manual;
                        dlg.Left = -20000;
                        dlg.Top = -20000;
                        dlg.Show();
                        try
                        {
                            foreach (var width in new[] { dlg.MinWidth, 780.0 })
                            {
                                dlg.Width = width;
                                dlg.UpdateLayout();
                                var prevRight = BoundsIn(ById<Button>(dlg, "WizardCancelButton"), dlg).Right;
                                foreach (var id in new[] { "WizardDirectInputLink", "WizardChoiceSelectJson", "WizardChoiceCreateApiKey" })
                                {
                                    var bRect = BoundsIn(ById<Button>(dlg, id), dlg);
                                    Assert.True(bRect.Left >= prevRight - 0.5, $"[{code}] w={width}: {id} left({bRect.Left:0.0}) overlaps prev({prevRight:0.0})");
                                    Assert.True(bRect.Right <= dlg.ActualWidth - 12, $"[{code}] w={width}: {id} overflows ({bRect.Right:0.0} > {dlg.ActualWidth - 12:0.0})");
                                    prevRight = bRect.Right;
                                }
                            }
                        }
                        finally { dlg.Close(); }
                    };
                    main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: false);
                }
            }
            finally
            {
                Dialogs.ShowForTesting = prevShow;
                Loc.SetForTesting(Loc.Source);
                main.AllowClose = true;
                main.Close();
            }
        });
    }

    [Fact]
    public void Wizard_top_band_and_footer_layout_are_consistent_and_fit_without_overflow()
    {
        StoreLicense.LicensedForTesting.Value = false;
        GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "missing.json");
        WindowPagesTests.OnSta(() =>
        {
            Loc.SetForTesting(Loc.Source);
            var previous = Dialogs.ShowForTesting;
            var main = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light, ShowActivated = false };
            try
            {
                static Rect BoundsIn(FrameworkElement element, System.Windows.Media.Visual root) =>
                    element.TransformToAncestor(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

                static void AssertFooterOrderAndFit(Window dlg, string leftId, params string[] rightIds)
                {
                    foreach (var width in new[] { dlg.MinWidth, 780.0 })
                    {
                        dlg.Width = width;
                        dlg.UpdateLayout();

                        var leftBtn = ById<Button>(dlg, leftId);
                        Assert.True(leftBtn.ActualWidth > 40, $"width={width}: {leftId} width={leftBtn.ActualWidth}");
                        var leftBounds = BoundsIn(leftBtn, dlg);
                        Assert.True(leftBounds.Left <= 40, $"width={width}: {leftId} not at far left (X={leftBounds.Left:0.0})");

                        var prevRight = leftBounds.Right;
                        foreach (var id in rightIds)
                        {
                            var btn = ById<Button>(dlg, id);
                            Assert.True(btn.ActualWidth > 40, $"width={width}: {id} width={btn.ActualWidth}");
                            var bounds = BoundsIn(btn, dlg);
                            Assert.True(bounds.Left >= prevRight - 0.5, $"width={width}: {id} left ({bounds.Left:0.0}) overlaps previous right ({prevRight:0.0})");
                            Assert.True(bounds.Right <= dlg.ActualWidth - 16, $"width={width}: {id} overflows right edge ({bounds.Right:0.0} > {dlg.ActualWidth - 16:0.0})");
                            prevRight = bounds.Right;
                        }
                    }
                    dlg.Width = 780;
                    dlg.UpdateLayout();
                }

                static void AssertTopActionBandPresentAndFits(Window dlg)
                {
                    foreach (var width in new[] { dlg.MinWidth, 780.0 })
                    {
                        dlg.Width = width;
                        dlg.UpdateLayout();
                        foreach (var id in new[] { "OpenMuseStoreButton", "CopyMusePromptButton" })
                        {
                            var btn = ById<Button>(dlg, id);
                            Assert.True(btn.ActualWidth > 60, $"width={width}: {id} width={btn.ActualWidth}");
                            var bounds = BoundsIn(btn, dlg);
                            Assert.True(bounds.Right <= dlg.ActualWidth - 16, $"width={width}: {id} overflows ({bounds.Right:0.0} > {dlg.ActualWidth - 16:0.0})");
                        }
                    }
                    dlg.Width = 780;
                    dlg.UpdateLayout();
                }

                Dialogs.ShowForTesting = dialog =>
                {
                    dialog.ShowActivated = false;
                    dialog.ShowInTaskbar = false;
                    dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                    dialog.Left = -20000;
                    dialog.Top = -20000;
                    if (Application.Current is null) dialog.FontSize = 14;
                    dialog.Show();
                    try
                    {
                        // Page 1 (Choice view): top Muse buttons + bottom-left "やめる" + bottom-right "ID を直接入力" < "JSON ファイルを選択…" < "次へ".
                        ById<Grid>(dialog, "GoogleSetupWizardChoiceView");
                        var cancelBtn = ById<Button>(dialog, "WizardCancelButton");
                        Assert.Equal("やめる", Words(cancelBtn));
                        Assert.True(cancelBtn.IsCancel);
                        Assert.True(ById<Button>(dialog, "WizardChoiceCreateApiKey").IsDefault);
                        AssertTopActionBandPresentAndFits(dialog);
                        AssertFooterOrderAndFit(dialog, "WizardCancelButton", "WizardDirectInputLink", "WizardChoiceSelectJson", "WizardChoiceCreateApiKey");

                        // Muse steps 1..4: top Muse buttons + bottom-left "戻る" + bottom-right "ID を直接入力" < "JSON ファイルを選択…" < "次へ".
                        Press(ById<Button>(dialog, "WizardChoiceCreateApiKey"));
                        for (var step = 1; step <= 4; step++)
                        {
                            var musePanel = ById<Grid>(dialog, "ApiSetupMusePanel");
                            Assert.Contains($"{step} / 6", ById<TextBlock>(musePanel, "WizardStepIndicator").Text);
                            Assert.Equal("戻る", Words(ById<Button>(dialog, "WizardBackButton")));
                            Assert.True(ById<Button>(dialog, "WizardNextButton").IsDefault);
                            AssertTopActionBandPresentAndFits(dialog);
                            AssertFooterOrderAndFit(dialog, "WizardBackButton", "WizardDirectInputLink", "WizardChoiceSelectJson", "WizardNextButton");

                            if (step == 3)
                            {
                                // Opening Direct Input from Muse step 3 and pressing Back must return to Muse step 3.
                                Press(ById<Button>(dialog, "WizardDirectInputLink"));
                                ById<StackPanel>(dialog, "GoogleSetupWizardDirectInputView");
                                Press(ById<Button>(dialog, "WizardBackButton"));
                                var returnedPanel = ById<Grid>(dialog, "ApiSetupMusePanel");
                                Assert.Contains("3 / 6", ById<TextBlock>(returnedPanel, "WizardStepIndicator").Text);
                            }

                            if (step == 4)
                            {
                                Assert.Contains(All<TextBlock>(musePanel), t => t.Text.Contains("JSON ファイルを選択…", StringComparison.Ordinal));
                            }

                            Press(ById<Button>(dialog, "WizardNextButton"));
                        }

                        // Muse step 5: top Muse buttons + bottom-left "戻る" + bottom-right "ID を直接入力" < "JSON ファイルを選択…" (SelectJsonSignInButton).
                        var musePanel5 = ById<Grid>(dialog, "ApiSetupMusePanel");
                        Assert.Contains("5 / 6", ById<TextBlock>(musePanel5, "WizardStepIndicator").Text);
                        Assert.True(ById<Button>(dialog, "SelectJsonSignInButton").IsDefault);
                        AssertTopActionBandPresentAndFits(dialog);
                        AssertFooterOrderAndFit(dialog, "WizardBackButton", "WizardDirectInputLink", "SelectJsonSignInButton");

                        // Return to Page 1 and verify clicking "やめる" closes the wizard cleanly.
                        for (var i = 0; i < 5; i++)
                            Press(ById<Button>(dialog, "WizardBackButton"));
                        ById<Grid>(dialog, "GoogleSetupWizardChoiceView");
                        Assert.True(dialog.IsVisible);
                        Press(ById<Button>(dialog, "WizardCancelButton"));
                        Assert.False(dialog.IsVisible);
                    }
                    finally
                    {
                        if (dialog.IsVisible) dialog.Close();
                    }
                };
                main.ShowGoogleSetupWizardDialog(standaloneFirstWindow: false);
            }
            finally
            {
                Loc.SetForTesting(Loc.Source);
                Dialogs.ShowForTesting = previous;
                main.AllowClose = true;
                main.Close();
            }
        });
    }

    [Fact]
    public void Licensed_setup_wizard_registers_OAuth_client_immediately_so_SignedOutPrompt_shows_Google_sign_in_even_if_sign_in_dialog_is_cancelled()
    {
        AppSettings.PathForTesting.Value = Path.Combine(_root, "settings-immediate-oauth.json");
        new AppSettings().Save();
        GoogleAccount.SignedInForTesting.Value = null;
        GoogleAccounts.ForTesting.Value = new GoogleAccountRegistry(null, null);
        StoreLicense.LicensedForTesting.Value = true;

        var validJsonPath = Path.Combine(_root, "downloaded-oauth-client.json");
        File.WriteAllText(validJsonPath, """{"installed":{"client_id":"1234567890-immediate.apps.googleusercontent.com","project_id":"test-proj","client_secret":"test-client-secret"}}""");

        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            static void Pump(Dispatcher dispatcher)
            {
                var frame = new DispatcherFrame();
                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }

            var prevShow = Dialogs.ShowForTesting;
            var main = new CryptDriveWindow(_ => null, () => [])
            {
                ThemeMode = ThemeMode.Light,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000
            };

            try
            {
                main.Show();

                // Case 1: Licensed user without OAuth opens wizard from SignedOutPrompt, picks a valid JSON,
                // cancels/closes the OAuth sign-in dialog before launching the browser, and closes the wizard.
                var clientStore1 = Path.Combine(_root, "registered-client-1.json");
                GoogleAuth.ClientFileForTesting.Value = clientStore1;
                Assert.False(GoogleAuth.HasClient);

                var initialPage = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                var initialCard = ById<Border>(initialPage, "SignedOutPrompt");
                Assert.Contains(All<TextBlock>(initialCard), t => t.Text == "Google ドライブの接続設定が必要です");
                var openWizardBtn = ById<Button>(initialCard, "OpenAccountSettings");
                Assert.Equal("接続設定ウィザードを開く…", Words(openWizardBtn));

                CryptDriveWindow.PickClientJsonForTesting = _ => validJsonPath;
                var signInDialogShown = false;
                Dialogs.ShowForTesting = dlg =>
                {
                    if (dlg.Title == Loc.T("Google ドライブの接続設定"))
                    {
                        Press(ById<Button>(dlg, "WizardChoiceSelectJson"));
                        Pump(dlg.Dispatcher);
                        dlg.Close();
                    }
                    else if (dlg.Title == Loc.T("Google アカウントにログイン"))
                    {
                        signInDialogShown = true;
                        // Cancel/close the sign-in guide dialog without clicking browser sign-in.
                        dlg.Close();
                    }
                    else
                    {
                        dlg.Close();
                    }
                };

                Press(openWizardBtn);
                Pump(main.Dispatcher);

                Assert.True(signInDialogShown);
                Assert.True(GoogleAuth.HasClient);
                var afterJsonPage = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                var afterJsonCard = ById<Border>(afterJsonPage, "SignedOutPrompt");
                Assert.Contains(All<TextBlock>(afterJsonCard), t => t.Text == "クラウド アカウントにログインしていません");
                Assert.Equal("Google にログイン", Words(ById<Button>(afterJsonCard, "OpenAccountSettings")));

                // Case 2: Licensed user without OAuth enters Client ID + Secret directly in the wizard,
                // cancels/closes the OAuth sign-in dialog, and closes the wizard.
                var clientStore2 = Path.Combine(_root, "registered-client-2.json");
                GoogleAuth.ClientFileForTesting.Value = clientStore2;
                Assert.False(GoogleAuth.HasClient);

                var beforeDirectPage = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                var openWizardBtn2 = ById<Button>(ById<Border>(beforeDirectPage, "SignedOutPrompt"), "OpenAccountSettings");
                Assert.Equal("接続設定ウィザードを開く…", Words(openWizardBtn2));

                signInDialogShown = false;
                Dialogs.ShowForTesting = dlg =>
                {
                    if (dlg.Title == Loc.T("Google ドライブの接続設定"))
                    {
                        Press(ById<Button>(dlg, "WizardDirectInputLink"));
                        ById<TextBox>(dlg, "WizardClientIdBox").Text = "9876543210-direct.apps.googleusercontent.com";
                        ById<SecretBox>(dlg, "WizardClientSecretBox").Password = "direct-client-secret";
                        Press(ById<Button>(dlg, "WizardDirectSignInButton"));
                        Pump(dlg.Dispatcher);
                        dlg.Close();
                    }
                    else if (dlg.Title == Loc.T("Google アカウントにログイン"))
                    {
                        signInDialogShown = true;
                        dlg.Close();
                    }
                    else
                    {
                        dlg.Close();
                    }
                };

                Press(openWizardBtn2);
                Pump(main.Dispatcher);

                Assert.True(signInDialogShown);
                Assert.True(GoogleAuth.HasClient);
                var afterDirectPage = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                var afterDirectCard = ById<Border>(afterDirectPage, "SignedOutPrompt");
                Assert.Contains(All<TextBlock>(afterDirectCard), t => t.Text == "クラウド アカウントにログインしていません");
                Assert.Equal("Google にログイン", Words(ById<Button>(afterDirectCard, "OpenAccountSettings")));
            }
            finally
            {
                CryptDriveWindow.PickClientJsonForTesting = null;
                Dialogs.ShowForTesting = prevShow;
                main.AllowClose = true;
                main.Close();
            }
        });
    }
}
