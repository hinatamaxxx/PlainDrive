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
                    // Choice view starts in trial mode with "WizardTryDemoButton".
                    Assert.NotNull(ById<Button>(dialog, "WizardTryDemoButton"));
                    StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                    Pump(dialog.Dispatcher);
                    Assert.DoesNotContain(All<Button>(dialog), b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "WizardTryDemoButton");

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
                //    pending rebuild flushes immediately on picker return so trial-only button disappears.
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                Dialogs.ShowForTesting = dialog =>
                {
                    Assert.NotNull(ById<Button>(dialog, "WizardTryDemoButton"));
                    CryptDriveWindow.PickClientJsonForTesting = _ =>
                    {
                        StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                        Pump(dialog.Dispatcher);
                        return null;
                    };
                    Press(ById<Button>(dialog, "WizardChoiceSelectJson"));
                    Pump(dialog.Dispatcher);
                    Assert.DoesNotContain(All<Button>(dialog), b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "WizardTryDemoButton");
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
                        // Licensed error dialog was shown (not trial verify view) and choice view rebuilt without trial button.
                        Assert.Contains(Loc.T("登録できませんでした"), dialogsShown);
                        Assert.DoesNotContain(All<Button>(dialog), b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "WizardTryDemoButton");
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
}
