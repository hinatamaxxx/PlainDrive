using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using CryptDrive.Windows;

namespace CryptDrive.Upload;

/// <summary>
/// The Microsoft Store's side of the window: the slim pre-purchase onboarding InfoBar
/// (<see cref="LicenseOnboardingCard"/>), contextual upgrade prompt (<see cref="PromptLicenseUpgradeDialog"/>),
/// purchase / refresh handlers, and "更新" (<see cref="StoreUpdateCard"/>).
/// </summary>
public sealed partial class CryptDriveWindow
{
    /// <summary>Disabled tooltip shown on vault creation/import/unlock controls while unlicensed.</summary>
    internal static string LicenseRequiredReason => Loc.T("製品版ライセンスを購入すると利用できます");

    /// <summary>The Store's page of CryptDrive (the Store app; the web page when the Store app cannot be opened).</summary>
    internal void OpenStorePage()
    {
        try { Process.Start(new ProcessStartInfo(MsixPackage.StoreProtocolLink) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { OpenInBrowser(MsixPackage.StoreUrl); }
    }

    // ---------------------------------------------------------------- slim pre-purchase InfoBar & contextual upgrade dialog

    /// <summary>
    /// Compact Fluent InfoBar displayed at the top of "ドライブ" and "アカウント" whenever
    /// <see cref="StoreLicense.IsLicensed"/> is false: always offers "製品版を購入…" and "購入を復元"
    /// (with a 1-cushion confirmation when OAuth is not configured yet), alongside free OAuth setup actions.
    /// </summary>
    private Border LicenseOnboardingCard()
    {
        var apiVerified = Google.GoogleAuth.HasClient;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = "\uE719",
            FontFamily = IconFont,
            FontSize = 20,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        text.Children.Add(Strong(
            apiVerified
                ? Loc.T("体験版（OAuth 接続キー確認済み）")
                : Loc.T("体験版（デモドライブをお試しいただけます）"),
            14));
        var notice = Caption(
            apiVerified
                ? Loc.T("製品版（買い切り）を購入すると、Google ログインや Google ドライブの仮想 USB マウント・エクスプローラー統合がすべて解放されます。")
                : Loc.T("製品版（買い切り）を購入すると、Google ドライブの仮想 USB マウント・エクスプローラー統合がすべて解放されます（接続には無料の OAuth 設定が必要です）。"));
        System.Windows.Automation.AutomationProperties.SetAutomationId(notice, "LicenseOnboardingNotice");
        text.Children.Add(notice);

        if (apiVerified)
        {
            grid.Children.Add(text);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 0, 0)
            };
            Grid.SetColumn(actions, 2);

            var restoreLink = Dialogs.Link(Loc.T("購入を復元"), maxWidth: 150, margin: new Thickness(0, 0, 14, 0));
            restoreLink.VerticalAlignment = VerticalAlignment.Center;
            restoreLink.ToolTip = Loc.T("すでに購入済みのライセンス状態を再確認します");
            System.Windows.Automation.AutomationProperties.SetAutomationId(restoreLink, "RefreshLicenseButton");
            restoreLink.Click += (_, _) => _ = RefreshLicenseStatusAsync();
            actions.Children.Add(restoreLink);

            var purchase = ActionButton(Loc.T("製品版を購入…"), () => StartPurchaseFlow(), accent: true, glyph: "\uE7BF");
            purchase.Margin = new Thickness(0);
            System.Windows.Automation.AutomationProperties.SetAutomationId(purchase, "PurchaseLicenseButton");
            actions.Children.Add(purchase);

            grid.Children.Add(actions);
        }
        else
        {
            Grid.SetColumnSpan(text, 2);
            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };

            var purchase = ActionButton(Loc.T("製品版を購入…"), () => StartPurchaseFlow(), accent: true, glyph: "\uE7BF");
            purchase.Margin = new Thickness(0, 0, 8, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(purchase, "PurchaseLicenseButton");
            actions.Children.Add(purchase);

            var sisterClient = Google.GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true);
            if (sisterClient is not null)
            {
                var importSister = ActionButton(
                    Loc.T("CryptDrive のキーを有効にする"),
                    () => ActivateSisterClientAsync(),
                    accent: false,
                    glyph: "\uE73E");
                importSister.Margin = new Thickness(0, 0, 8, 4);
                System.Windows.Automation.AutomationProperties.SetAutomationId(importSister, "OnboardingImportSisterClientButton");
                actions.Children.Add(importSister);
            }

            var openWizard = ActionButton(Loc.T("接続設定ウィザードを開く…"), ShowGoogleSetupWizardDialog, accent: false, glyph: "\uE8E5");
            openWizard.Margin = new Thickness(0, 0, 12, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(openWizard, "OnboardingOpenSetupWizardButton");
            actions.Children.Add(openWizard);

            var restoreLink = Dialogs.Link(Loc.T("購入を復元"), maxWidth: 150, margin: new Thickness(0, 0, 0, 4));
            restoreLink.MinHeight = 32;
            restoreLink.VerticalAlignment = VerticalAlignment.Center;
            restoreLink.ToolTip = Loc.T("すでに購入済みのライセンス状態を再確認します");
            System.Windows.Automation.AutomationProperties.SetAutomationId(restoreLink, "RefreshLicenseButton");
            restoreLink.Click += (_, _) => _ = RefreshLicenseStatusAsync();
            actions.Children.Add(restoreLink);

            text.Children.Add(actions);
            grid.Children.Add(text);
        }

        var card = Card(grid, 12);
        card.Padding = new Thickness(16, 12, 16, 12);
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "LicenseOnboardingCard");
        return card;
    }

    internal enum PrePurchaseOAuthChoice { Cancel, TrySetupFirst, ProceedToPurchase }

    /// <summary>
    /// 1-cushion confirmation shown before starting Microsoft Store purchase while no OAuth client key is configured yet.
    /// Users can cancel, try the free OAuth setup wizard first, or proceed straight to purchase.
    /// </summary>
    internal PrePurchaseOAuthChoice PromptUnconfiguredPurchaseChoice(Window? owner = null)
    {
        var targetOwner = owner is { IsLoaded: true, IsVisible: true } ? owner : DialogOwner;
        var dlg = Dialogs.Create(targetOwner, Loc.T("購入前のご確認"), 600);
        System.Windows.Automation.AutomationProperties.SetAutomationId(dlg, "PrePurchaseOAuthConfirmDialog");

        var choice = PrePurchaseOAuthChoice.Cancel;

        var cancelBtn = Dialogs.Action(Loc.T("キャンセル"), resourceHost: this);
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancelBtn, "PrePurchaseCancelButton");
        cancelBtn.Click += (_, _) =>
        {
            choice = PrePurchaseOAuthChoice.Cancel;
            dlg.Close();
        };

        var setupFirstBtn = Dialogs.Action(Loc.T("先に接続設定を試す（無料）"), resourceHost: this);
        System.Windows.Automation.AutomationProperties.SetAutomationId(setupFirstBtn, "PrePurchaseTrySetupButton");
        setupFirstBtn.Click += (_, _) =>
        {
            choice = PrePurchaseOAuthChoice.TrySetupFirst;
            dlg.Close();
        };

        var proceedBtn = Dialogs.Action(Loc.T("理解して購入へ進む"), accent: true, resourceHost: this);
        System.Windows.Automation.AutomationProperties.SetAutomationId(proceedBtn, "PrePurchaseProceedButton");
        proceedBtn.Click += (_, _) =>
        {
            choice = PrePurchaseOAuthChoice.ProceedToPurchase;
            dlg.Close();
        };

        var body = Dialogs.Content(dlg, Dialogs.RoleFooter(dlg, back: cancelBtn, accept: proceedBtn, harm: DialogHarm.None, middle: setupFirstBtn));
        body.Children.Add(Dialogs.Heading(Loc.T("Google ドライブの接続には OAuth 設定（無料）が必要です")));
        body.Children.Add(Dialogs.Body(Loc.T("PlainDrive は外部サーバーを介さず直接通信するため、Google ドライブとの接続時に Google Cloud（無料）でご自身の OAuth 接続キーを作成していただく必要があります（ガイド付き・約5〜10分）。\n\n設定は購入後でも行えますが、購入前に無料で接続設定を試すこともできます。")));

        dlg.Loaded += (_, _) => proceedBtn.Focus();
        Dialogs.Show(dlg);
        return choice;
    }

    /// <summary>
    /// Shared purchase entry point for <see cref="LicenseOnboardingCard"/> and <see cref="PromptLicenseUpgradeDialog"/>:
    /// starts purchase immediately when OAuth is already configured, or shows <see cref="PromptUnconfiguredPurchaseChoice"/>
    /// once when <see cref="Google.GoogleAuth.HasClient"/> is false.
    /// </summary>
    internal void StartPurchaseFlow(Window? owner = null)
    {
        var targetOwner = owner is { IsLoaded: true, IsVisible: true } ? owner : DialogOwner;
        if (!Google.GoogleAuth.HasClient)
        {
            switch (PromptUnconfiguredPurchaseChoice(targetOwner))
            {
                case PrePurchaseOAuthChoice.Cancel:
                    return;
                case PrePurchaseOAuthChoice.TrySetupFirst:
                {
                    var triggerPurchase = false;
                    ShowGoogleSetupWizardDialog(
                        standaloneFirstWindow: false,
                        owner: targetOwner,
                        onPurchaseRequested: () => triggerPurchase = true);
                    Refresh();
                    if (!Google.GoogleAuth.HasClient || StoreLicense.IsLicensed || !triggerPurchase) return;
                    break;
                }
                case PrePurchaseOAuthChoice.ProceedToPurchase:
                    break;
            }
        }
        _ = PurchaseLicenseAsync(targetOwner);
    }

    /// <summary>
    /// Contextual upgrade prompt opened when an unlicensed user clicks a full-version action (e.g. Create / Import Vault)
    /// or attempts a write / Windows Explorer action on the read-only Demo Vault.
    /// Ensures Google Drive API setup is completed first before offering purchase.
    /// </summary>
    internal void PromptLicenseUpgradeDialog(Window? owner = null, bool demoReadOnly = false)
    {
        var targetOwner = owner is { IsLoaded: true, IsVisible: true } ? owner : DialogOwner;

        var dlg = Dialogs.Create(targetOwner, Loc.T("製品版のご案内"), 460);
        System.Windows.Automation.AutomationProperties.SetAutomationId(dlg, "ContextualUpgradeDialog");

        var wantsBuy = false;
        var restoreLink = Dialogs.Link(Loc.T("購入を復元"), maxWidth: 150, margin: new Thickness(12, 0, 8, 0));
        restoreLink.VerticalAlignment = VerticalAlignment.Center;
        System.Windows.Automation.AutomationProperties.SetAutomationId(restoreLink, "ContextualUpgradeRestoreLink");
        restoreLink.Click += (_, _) =>
        {
            dlg.Close();
            _ = RefreshLicenseStatusAsync(targetOwner);
        };

        var laterBtn = Dialogs.Action(Loc.T("あとで"));
        System.Windows.Automation.AutomationProperties.SetAutomationId(laterBtn, "ContextualUpgradeLaterButton");
        laterBtn.Click += (_, _) => dlg.Close();

        var buyBtn = Dialogs.Action(Loc.T("製品版を購入…"), accent: true);
        System.Windows.Automation.AutomationProperties.SetAutomationId(buyBtn, "ContextualUpgradeBuyButton");
        buyBtn.Click += (_, _) =>
        {
            wantsBuy = true;
            dlg.Close();
        };

        var body = Dialogs.Content(dlg, Dialogs.RoleFooter(dlg, back: laterBtn, accept: buyBtn, harm: DialogHarm.None, middle: restoreLink));
        static TextBlock UpgradeBodyText(string text) => new()
        {
            Text = text,
            FontSize = 13.5,
            Opacity = 0.88,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        };

        var demoHeading = Loc.T("デモドライブは閲覧専用です");
        var demoMessage = Loc.T("デモドライブは設定なしですぐに試せる体験版の閲覧専用サンプルです。製品版ライセンス（買い切り・追加課金なし）を購入すると、Google アカウントへログインしてご自身の Google ドライブを仮想 USB ドライブやエクスプローラー統合で直接マウントできます。");
        var fullHeading = Loc.T("Google ドライブのマウントは製品版で利用できます");
        var fullMessage = Loc.T("製品版ライセンス（買い切り・追加課金なし）を購入すると、Google アカウントへログインして Google ドライブの仮想 USB マウント・エクスプローラー統合をすべて利用できます。");

        static double MeasureUpgradeTextHeight(string heading, string message, FontFamily fontFamily)
        {
            var probe = new StackPanel();
            System.Windows.Documents.TextElement.SetFontFamily(probe, fontFamily);
            probe.Children.Add(Dialogs.Heading(heading));
            probe.Children.Add(UpgradeBodyText(message));
            probe.Measure(new Size(460 - 48, double.PositiveInfinity));
            return probe.DesiredSize.Height;
        }

        body.MinHeight = Math.Ceiling(Math.Max(
            MeasureUpgradeTextHeight(demoHeading, demoMessage, dlg.FontFamily),
            MeasureUpgradeTextHeight(fullHeading, fullMessage, dlg.FontFamily)));
        body.Children.Add(Dialogs.Heading(demoReadOnly ? demoHeading : fullHeading));
        body.Children.Add(UpgradeBodyText(demoReadOnly ? demoMessage : fullMessage));

        dlg.Loaded += (_, _) => buyBtn.Focus();
        Dialogs.Show(dlg);
        if (!wantsBuy) return;
        StartPurchaseFlow(targetOwner);
    }

    private readonly SemaphoreSlim _purchasingLicense = new(1, 1);

    private Task PurchaseLicenseAsync() => PurchaseLicenseAsync(null);

    private async Task PurchaseLicenseAsync(Window? ownerWindow)
    {
        if (StoreLicense.IsLicensed || !_purchasingLicense.Wait(0)) return;
        try
        {
            var targetOwner = ownerWindow is { IsLoaded: true, IsVisible: true } ? ownerWindow : DialogOwner;
            if (!StoreLicense.FromStore && !AppUpdater.IsStoreBuild
                && StoreLicense.Current.Source == LicenseSource.Override && !StoreLicense.IsLicensed)
            {
                if (!Dialogs.Confirm(
                        targetOwner,
                        Loc.T("製品版ライセンスの購入（テストモード）"),
                        Loc.T("ローカル検証モードのため課金は発生しません。購入完了後の状態に切り替えますか？"),
                        Loc.T("購入完了にする"),
                        cancelFirst: true,
                        cancelText: Loc.T("キャンセル")))
                    return;
            }
            var owner = new WindowInteropHelper(targetOwner ?? this).Handle;
            if (owner == 0) owner = new WindowInteropHelper(this).Handle;
            PurchaseOutcome outcome;
            try { outcome = await StoreLicense.RequestPurchaseAsync(owner); }
            catch (OperationCanceledException error) when (!Cancellation.IsRequested(error, CancellationToken.None))
            {
                outcome = PurchaseOutcome.NotPurchased;
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or TimeoutException)
            {
                Console.Error.WriteLine($"Store purchase failed: {AppLog.Describe(error)}");
                outcome = PurchaseOutcome.ServerError;
            }
            Refresh();
            if (StoreLicense.IsLicensed)
            {
                CloseDemoExplorers();
                targetOwner = targetOwner is { IsLoaded: true, IsVisible: true } ? targetOwner : DialogOwner;
            }
            switch (outcome)
            {
                case PurchaseOutcome.Purchased:
                    if (StoreLicense.IsLicensed)
                    {
                        Dialogs.Message(targetOwner, Loc.T("製品版ライセンスが有効になりました"),
                            Loc.T("ご購入ありがとうございます。Google ドライブの仮想 USB マウント・エクスプローラー連携をすべてご利用いただけます。"));
                    }
                    else
                    {
                        Dialogs.Message(targetOwner, Loc.T("ライセンスが確認できませんでした"),
                            Loc.T("すでにライセンスを購入済みの場合は、購入時と同じ Microsoft アカウントで Microsoft Store にサインインしているか確認してください。"));
                    }
                    break;
                case PurchaseOutcome.AlreadyPurchased:
                    if (StoreLicense.IsLicensed)
                    {
                        Dialogs.Message(targetOwner, Loc.T("製品版ライセンスを確認しました"),
                            Loc.T("この Microsoft アカウントではすでに製品版ライセンスを購入済みです。すべての機能をご利用いただけます。"));
                    }
                    else
                    {
                        Dialogs.Message(targetOwner, Loc.T("ライセンスが確認できませんでした"),
                            Loc.T("すでにライセンスを購入済みの場合は、購入時と同じ Microsoft アカウントで Microsoft Store にサインインしているか確認してください。"));
                    }
                    break;
                case PurchaseOutcome.NotPurchased:
                    break;
                case PurchaseOutcome.NetworkError:
                    Dialogs.Message(targetOwner, Loc.T("購入を完了できませんでした"),
                        Loc.T("ネットワーク接続を確認してから、もう一度お試しください。"));
                    break;
                case PurchaseOutcome.NotAvailable:
                    Dialogs.Message(targetOwner, Loc.T("購入画面を開けませんでした"),
                        (StoreLicense.FromStore || AppUpdater.IsStoreBuild) && StoreLicense.EffectiveAddOnStoreId.Length == 0
                            ? Loc.T("製品版ライセンス（買い切りアドオン）は現在 Microsoft Store で準備中です。配信開始後のアップデートでアプリ内から購入できるようになります。")
                            : Loc.T("このビルドでは Microsoft Store のアプリ内購入を利用できません。Microsoft Store 版の PlainDrive からお試しください。"));
                    break;
                default:
                    Dialogs.Message(targetOwner, Loc.T("購入を完了できませんでした"),
                        Loc.T("Microsoft Store で一時的なエラーが発生しました。しばらくしてからもう一度お試しください。"));
                    break;
            }
        }
        finally { _purchasingLicense.Release(); }
    }

    private readonly SemaphoreSlim _refreshingLicense = new(1, 1);

    private Task RefreshLicenseStatusAsync() => RefreshLicenseStatusAsync(null);

    internal async Task RefreshLicenseStatusAsync(Window? ownerWindow)
    {
        if (!_refreshingLicense.Wait(0)) return;
        try
        {
            var targetOwner = ownerWindow is { IsLoaded: true, IsVisible: true } ? ownerWindow : DialogOwner;
            await StoreLicense.RefreshAsync();
            Refresh();
            if (StoreLicense.IsLicensed)
            {
                CloseDemoExplorers();
                targetOwner = targetOwner is { IsLoaded: true, IsVisible: true } ? targetOwner : DialogOwner;
                Dialogs.Message(targetOwner, Loc.T("製品版ライセンスを確認しました"),
                    Loc.T("製品版ライセンスが有効です。Google ドライブのマウント・エクスプローラー連携をご利用いただけます。"));
            }
            else
            {
                Dialogs.Message(targetOwner, Loc.T("ライセンスが確認できませんでした"),
                    Loc.T("すでにライセンスを購入済みの場合は、購入時と同じ Microsoft アカウントで Microsoft Store にサインインしているか確認してください。"));
            }
        }
        finally { _refreshingLicense.Release(); }
    }

    // ---------------------------------------------------------------- updates of the Store's package

    internal enum StoreUpdateStage { Idle, Checking, Installing }

    private StoreUpdateStage _storeUpdateStage;

    /// <summary>For unit tests: overrides open-file detection during pre-update safety checks.</summary>
    internal static Func<IEnumerable<VaultProfile>, (VaultProfile Vault, FileInUseInfo File)?>? FindFilesInUseForUpdateTesting;

    /// <summary>
    /// Checks for Microsoft Store package updates via <c>StoreContext.GetAppAndOptionalStorePackageUpdatesAsync</c>.
    /// When an update is available, immediately enters <see cref="TryInstallStoreUpdateAsync"/>; otherwise notifies the user.
    /// </summary>
    internal Task CheckAndPromptStoreUpdateAsync() => CheckAndPromptStoreUpdateAsync(null);

    internal async Task CheckAndPromptStoreUpdateAsync(Window? ownerWindow)
    {
        if (_storeUpdateStage != StoreUpdateStage.Idle) return;
        _storeUpdateStage = StoreUpdateStage.Checking;
        try
        {
            var result = await StorePackageUpdater.CheckForUpdatesAsync();
            Refresh();
            var targetOwner = ownerWindow is { IsLoaded: true, IsVisible: true } ? ownerWindow : DialogOwner;
            if (result.Available)
            {
                _storeUpdateStage = StoreUpdateStage.Installing;
                await InstallStoreUpdateCoreAsync(targetOwner);
                return;
            }
            if (result.NotAvailable)
            {
                Dialogs.Message(targetOwner, Loc.T("更新を確認できませんでした"),
                    Loc.T("このビルドではアプリ内からの更新を利用できません。Microsoft Store から確認してください。"));
                return;
            }
            if (result.Failed)
            {
                Dialogs.Message(targetOwner, Loc.T("更新を確認できませんでした"),
                    Loc.T("Microsoft Store への接続を確認してから、もう一度お試しください。"));
                return;
            }
            Dialogs.Message(targetOwner, Loc.T("更新"), Loc.T("最新バージョンをお使いです。"));
        }
        finally { _storeUpdateStage = StoreUpdateStage.Idle; }
    }

    /// <summary>
    /// Shared pre-update safety check and Store package update launcher:
    /// refuses while transfers are active or drive files are open in other programs, confirms restart (connected drives
    /// reconnect automatically after restart), downloads updates in Phase 1 while protected, re-verifies transfers and
    /// open files after download, registers <c>"gui"</c> or <c>"tray"</c> with <c>RegisterApplicationRestart</c>, and
    /// invokes <see cref="StorePackageUpdater.DownloadAndInstallUpdatesAsync"/>.
    /// </summary>
    internal Task<bool> TryInstallStoreUpdateAsync() => TryInstallStoreUpdateAsync(null);

    internal async Task<bool> TryInstallStoreUpdateAsync(Window? ownerWindow)
    {
        if (_storeUpdateStage != StoreUpdateStage.Idle) return false;
        _storeUpdateStage = StoreUpdateStage.Installing;
        try
        {
            return await InstallStoreUpdateCoreAsync(ownerWindow);
        }
        finally { _storeUpdateStage = StoreUpdateStage.Idle; }
    }

    private async Task<bool> InstallStoreUpdateCoreAsync(Window? ownerWindow)
    {
            Window? ResolveOwner() => ownerWindow is { IsLoaded: true, IsVisible: true } ? ownerWindow : DialogOwner;
            var targetOwner = ResolveOwner();
            if (Busy || HasUnfinishedTransfers)
            {
                Dialogs.Message(targetOwner, Loc.T("転送中のため更新できません"),
                    Loc.T("現在ファイルの転送を実行中です。転送が完了してから、もう一度更新を実行してください。"));
                return false;
            }

            var findFilesInUse = FindFilesInUseForUpdateTesting ?? VaultFilesInUse.FindInAnyVault;
            var connectedBefore = AppSettings.Load().Vaults.Where(NativeUnlock.IsConnected).ToList();
            if (await Task.Run(() => findFilesInUse(connectedBefore)) is var (_, open))
            {
                Dialogs.Message(targetOwner, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(open));
                return false;
            }

            if (!Dialogs.Confirm(
                    targetOwner,
                    Loc.T("PlainDrive を更新して再起動しますか？"),
                    Loc.T("Microsoft Store の更新を適用するため、PlainDrive を一度終了して自動で再起動します。"),
                    Loc.T("更新して再起動"),
                    cancelFirst: true,
                    cancelText: Loc.T("あとで")))
                return false;

            if (Busy || HasUnfinishedTransfers)
            {
                Dialogs.Message(targetOwner, Loc.T("転送中のため更新できません"),
                    Loc.T("現在ファイルの転送を実行中です。転送が完了してから、もう一度更新を実行してください。"));
                return false;
            }

            nint ResolveOwnerHwnd(Window? owner)
            {
                var hwnd = new WindowInteropHelper(owner ?? this).Handle;
                return hwnd != 0 ? hwnd : new WindowInteropHelper(this).Handle;
            }

            // Phase 1: Download and stage the update package while PlainDrive remains open and protected.
            if (MsixPackage.IsStorePackage)
            {
                var downloadOutcome = await StorePackageUpdater.DownloadUpdatesOnlyAsync(ResolveOwnerHwnd(targetOwner));
                targetOwner = ResolveOwner();
                if (downloadOutcome != StorePackageUpdateOutcome.Completed)
                {
                    Refresh();
                    return HandleStoreUpdateFailureOutcome(targetOwner, downloadOutcome);
                }
            }

            // Phase 2: Post-download safety verification (transfers + open files + re-checking transfers right after scan).
            if (Busy || HasUnfinishedTransfers)
            {
                Dialogs.Message(targetOwner, Loc.T("転送中のため更新できません"),
                    Loc.T("現在ファイルの転送を実行中です。転送が完了してから、もう一度更新を実行してください。"));
                return false;
            }
            var connectedAfter = AppSettings.Load().Vaults.Where(NativeUnlock.IsConnected).ToList();
            if (await Task.Run(() => findFilesInUse(connectedAfter)) is var (_, openAfter))
            {
                Dialogs.Message(targetOwner, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(openAfter));
                return false;
            }
            if (Busy || HasUnfinishedTransfers)
            {
                Dialogs.Message(targetOwner, Loc.T("転送中のため更新できません"),
                    Loc.T("現在ファイルの転送を実行中です。転送が完了してから、もう一度更新を実行してください。"));
                return false;
            }

            // Phase 3: Install staged package and restart cleanly.
            var restartArgs = StorePackageUpdater.ResolveRestartCommandLine(IsVisible, ExplorerWindows.Count);
            var ownerHwnd = ResolveOwnerHwnd(targetOwner);
            var outcome = await StorePackageUpdater.DownloadAndInstallUpdatesAsync(ownerHwnd, restartArgs);
            Refresh();
            if (outcome == StorePackageUpdateOutcome.Completed)
                return true;
            return HandleStoreUpdateFailureOutcome(ResolveOwner(), outcome);
    }

    private static bool HandleStoreUpdateFailureOutcome(Window? targetOwner, StorePackageUpdateOutcome outcome)
    {
        switch (outcome)
        {
            case StorePackageUpdateOutcome.NoUpdates:
                Dialogs.Message(targetOwner, Loc.T("更新"), Loc.T("最新バージョンをお使いです。"));
                return false;
            case StorePackageUpdateOutcome.Canceled:
                return false;
            case StorePackageUpdateOutcome.NotAvailable:
                Dialogs.Message(targetOwner, Loc.T("更新を完了できませんでした"),
                    Loc.T("このビルドではアプリ内からの更新を利用できません。Microsoft Store から確認してください。"));
                return false;
            default:
                Dialogs.Message(targetOwner, Loc.T("更新を完了できませんでした"),
                    Loc.T("Microsoft Store への接続を確認してから、もう一度お試しください。"));
                return false;
        }
    }

    /// <summary>
    /// "更新" for the Store's package: delivered exclusively by the Microsoft Store via official <c>StoreContext</c>
    /// package update APIs (Store Policy 10.2.4), displaying version, pending update status, durable add-on license
    /// status, and safe in-app check/install actions.
    /// </summary>
    private Border StoreUpdateCard()
    {
        var outer = new StackPanel();
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.Children.Add(new Image { Source = AppIconImage, Width = 48, Height = 48, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        text.Children.Add(Strong(Loc.T("Microsoft Store 版"), 17));
        var version = Caption(Loc.F("PlainDrive {0}（Google ドライブ直接マウント）", AppUpdater.CurrentVersion));
        version.Margin = new Thickness(0, 4, 0, 0);
        text.Children.Add(version);
        text.Children.Add(Caption(Loc.T("更新は Microsoft Store から自動で配信されます。")));

        if (MsixPackage.IsStorePackage && StorePackageUpdater.HasPendingUpdate)
        {
            var pendingText = StorePackageUpdater.PendingVersion is { Length: > 0 } pendingVersion
                ? Loc.F("新しいバージョン（{0}）の更新準備ができています。", pendingVersion)
                : Loc.T("新しいバージョンの更新準備ができています。");
            var pendingLine = new TextBlock
            {
                Text = pendingText,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            pendingLine.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
            System.Windows.Automation.AutomationProperties.SetAutomationId(pendingLine, "StoreUpdatePendingStatus");
            text.Children.Add(pendingLine);
        }

        var licenseLine = Caption(StoreLicense.IsLicensed
            ? Loc.T("製品版ライセンス：有効")
            : Loc.T("製品版ライセンス：未購入"));
        licenseLine.Margin = new Thickness(0, 4, 0, 0);
        System.Windows.Automation.AutomationProperties.SetAutomationId(licenseLine, "StoreUpdateLicenseStatus");
        text.Children.Add(licenseLine);
        top.Children.Add(text);
        outer.Children.Add(top);

        var buttons = new WrapPanel { Margin = new Thickness(64, 12, 0, 0) };
        if (MsixPackage.IsStorePackage)
        {
            if (StorePackageUpdater.HasPendingUpdate)
            {
                var install = ActionButton(Loc.T("更新して再起動"), () => TryInstallStoreUpdateAsync(), accent: true, glyph: "\uE777");
                install.Margin = new Thickness(0, 0, 8, 4);
                System.Windows.Automation.AutomationProperties.SetAutomationId(install, "StoreInstallUpdateButton");
                buttons.Children.Add(install);
            }
            else
            {
                var check = ActionButton(Loc.T("更新を確認"), () => CheckAndPromptStoreUpdateAsync(), glyph: "\uE895");
                check.Margin = new Thickness(0, 0, 8, 4);
                System.Windows.Automation.AutomationProperties.SetAutomationId(check, "StoreCheckUpdateButton");
                buttons.Children.Add(check);
            }
        }
        var store = ActionButton(Loc.T("Microsoft Store で確認"), OpenStorePage, glyph: "\uE719");
        store.Margin = new Thickness(0, 0, 8, 4);
        buttons.Children.Add(store);
        if (!StoreLicense.IsLicensed)
        {
            var refresh = ActionButton(Loc.T("購入状態を再確認"), RefreshLicenseStatusAsync, glyph: "\uE72C");
            refresh.Margin = new Thickness(0, 0, 0, 4);
            buttons.Children.Add(refresh);
        }
        outer.Children.Add(buttons);
        return Card(outer, 8);
    }
}
