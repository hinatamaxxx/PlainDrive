using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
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

    internal enum StoreUpdatePhase { Idle, Checking, VerifyingSafety, Downloading, Restarting }

    internal enum StoreUpdateNoticeKind
    {
        None,
        UpToDate,
        JustUpdated,
        BlockedByTransfers,
        BlockedByFilesInUse,
        CheckUnavailable,
        CheckFailed,
        InstallUnavailable,
        InstallFailed
    }

    internal readonly record struct StoreUpdateUiState(
        StoreUpdatePhase Phase = StoreUpdatePhase.Idle,
        StoreUpdateNoticeKind NoticeKind = StoreUpdateNoticeKind.None,
        string NoticeDetail = "");

    private StoreUpdateStage _storeUpdateStage;
    private StoreUpdateUiState _updateUiState;
    private TextBlock? _updateBannerHeadline;
    private ProgressBar? _updateBannerProgressBar;

#if !STORE_BUILD
    internal enum UpdatePreviewMode { Off, UpToDate, FullFlow }

    private UpdatePreviewMode _updatePreviewMode;
    private string? _previewPendingVersion;
    private int _previewRunId;

    private bool IsUpdatePreviewEnabled => _updatePreviewMode != UpdatePreviewMode.Off && !MsixPackage.HasStoreIdentity && !AppUpdater.IsStoreBuild;
    private bool HasPendingUpdateForUi => IsUpdatePreviewEnabled ? _previewPendingVersion is not null : StorePackageUpdater.HasPendingUpdate;
    private string? PendingVersionForUi => IsUpdatePreviewEnabled ? _previewPendingVersion : StorePackageUpdater.PendingVersion;

    private void CancelStoreUpdatePreview()
    {
        _previewRunId++;
        StorePackageUpdater.SetDownloadProgress(null);
    }
#else
    private bool IsUpdatePreviewEnabled => false;
    private bool HasPendingUpdateForUi => StorePackageUpdater.HasPendingUpdate;
    private string? PendingVersionForUi => StorePackageUpdater.PendingVersion;
    private static void CancelStoreUpdatePreview() { }
#endif

    private bool IsStoreUpdateUiActive => MsixPackage.IsStorePackage || IsUpdatePreviewEnabled;

    /// <summary>Updates the inline banner state directly (used by layout verification and preview transitions).</summary>
    internal void SetUpdateUiState(StoreUpdateUiState state) => _updateUiState = state;

    /// <summary>For unit tests: overrides open-file detection during pre-update safety checks.</summary>
    internal static Func<IEnumerable<VaultProfile>, (VaultProfile Vault, FileInUseInfo File)?>? FindFilesInUseForUpdateTesting;

    /// <summary>
    /// Consumes a one-shot <see cref="AppSettings.InAppUpdateFromVersion"/> marker persisted right before an intentional
    /// in-app "更新して再起動" restart: clears the marker, and when the running version is newer, opens on
    /// <see cref="Page.Updates"/> with the inline completion banner.
    /// </summary>
    private void ConsumeInAppUpdateCompletion()
    {
        var fromVersion = _settings.InAppUpdateFromVersion;
        if (string.IsNullOrWhiteSpace(fromVersion)) return;
        try
        {
            _settings = AppSettings.Update(s => s with { InAppUpdateFromVersion = "" });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not clear InAppUpdateFromVersion: {AppLog.Describe(error)}");
        }
        if (StorePackageUpdater.IsNewerVersion(AppUpdater.CurrentVersion, fromVersion))
        {
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.JustUpdated, AppUpdater.CurrentVersion);
            _page = Page.Updates;
        }
    }

    private void OnStorePackageUpdaterChanged()
    {
        if (_page == Page.Updates
            && _updateUiState.Phase == StoreUpdatePhase.Downloading
            && _updateBannerHeadline is { IsLoaded: true } headline
            && _updateBannerProgressBar is { IsLoaded: true } bar)
        {
            var pct = StorePackageUpdater.DownloadProgressPercent;
            headline.Text = DownloadingHeadlineText(pct);
            headline.ToolTip = headline.Text;
            bar.IsIndeterminate = pct is null;
            bar.Value = pct ?? 0;
            return;
        }
        RefreshInBackground();
    }

    private static string DownloadingHeadlineText(int? percent) =>
        percent is { } value
            ? Loc.F("更新をダウンロードしています…（{0}%）", value)
            : Loc.T("更新をダウンロードしています…");

    private static bool IsErrorOrBlockNotice(StoreUpdateNoticeKind kind) => kind is
        StoreUpdateNoticeKind.BlockedByTransfers or
        StoreUpdateNoticeKind.BlockedByFilesInUse or
        StoreUpdateNoticeKind.CheckUnavailable or
        StoreUpdateNoticeKind.CheckFailed or
        StoreUpdateNoticeKind.InstallUnavailable or
        StoreUpdateNoticeKind.InstallFailed;

    private static string CollapseSingleLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return string.Join(" ", text
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string FormatLastUpdateChecked(string utcIso)
    {
        if (!string.IsNullOrWhiteSpace(utcIso)
            && DateTimeOffset.TryParse(utcIso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return Loc.F("最終確認: {0}", parsed.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture));
        }
        return Loc.T("最終確認: 未確認");
    }

    private void SaveLastUpdateCheckedUtc()
    {
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        try { _settings = AppSettings.Update(s => s with { LastUpdateCheckedUtc = now }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not save LastUpdateCheckedUtc: {AppLog.Describe(error)}");
        }
    }

    private void PersistInAppUpdatePending(string fromVersion)
    {
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        try
        {
            _settings = AppSettings.Update(s => s with
            {
                InAppUpdateFromVersion = fromVersion,
                LastUpdateCheckedUtc = now
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not save InAppUpdateFromVersion: {AppLog.Describe(error)}");
        }
    }

    private void ClearInAppUpdatePending()
    {
        try { _settings = AppSettings.Update(s => s with { InAppUpdateFromVersion = "" }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not clear InAppUpdateFromVersion: {AppLog.Describe(error)}");
        }
    }

    private async Task YieldRenderFrameAsync()
    {
        if (IsLoaded && IsVisible)
            await Dispatcher.Yield(DispatcherPriority.Render);
    }

    private nint ResolveOwnerHwnd(Window? owner)
    {
        var hwnd = new WindowInteropHelper(owner ?? this).Handle;
        return hwnd != 0 ? hwnd : new WindowInteropHelper(this).Handle;
    }

    /// <summary>
    /// Checks for Microsoft Store package updates via <c>StoreContext.GetAppAndOptionalStorePackageUpdatesAsync</c>
    /// using Windows 11 "Windows Update" inline status transitions (zero modal popups).
    /// </summary>
    internal Task CheckAndPromptStoreUpdateAsync() => CheckAndPromptStoreUpdateAsync(null);

    internal async Task CheckAndPromptStoreUpdateAsync(Window? ownerWindow)
    {
        if (_storeUpdateStage != StoreUpdateStage.Idle) return;
#if !STORE_BUILD
        if (IsUpdatePreviewEnabled)
        {
            await RunPreviewCheckAsync();
            return;
        }
#endif
        _storeUpdateStage = StoreUpdateStage.Checking;
        _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Checking);
        Refresh();
        await YieldRenderFrameAsync();
        var started = Stopwatch.StartNew();
        try
        {
            var result = await StorePackageUpdater.CheckForUpdatesAsync();
            if (StorePackageUpdater.CheckUpdatesForTesting is null)
            {
                var remaining = 350 - (int)started.ElapsedMilliseconds;
                if (remaining > 0) await Task.Delay(remaining);
            }
            var targetOwner = ownerWindow is { IsLoaded: true, IsVisible: true } ? ownerWindow : DialogOwner;
            if (result.Available)
            {
                SaveLastUpdateCheckedUtc();
                if (MsixPackage.IsStorePackage)
                {
                    _storeUpdateStage = StoreUpdateStage.Installing;
                    _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Downloading);
                    Refresh();
                    await YieldRenderFrameAsync();
                    var downloadOutcome = await StorePackageUpdater.DownloadUpdatesOnlyAsync(ResolveOwnerHwnd(targetOwner));
                    if (downloadOutcome != StorePackageUpdateOutcome.Completed)
                    {
                        ApplyStoreUpdateFailureOutcome(downloadOutcome);
                        return;
                    }
                }
                _updateUiState = default;
                return;
            }
            if (result.NotAvailable)
            {
                _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.CheckUnavailable);
                return;
            }
            if (result.Failed)
            {
                _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.CheckFailed);
                return;
            }
            SaveLastUpdateCheckedUtc();
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.UpToDate);
        }
        finally
        {
            _storeUpdateStage = StoreUpdateStage.Idle;
            if (_updateUiState.Phase != StoreUpdatePhase.Idle)
                _updateUiState = _updateUiState with { Phase = StoreUpdatePhase.Idle };
            StorePackageUpdater.SetDownloadProgress(null);
            Refresh();
        }
    }

    /// <summary>
    /// Shared pre-update safety check and Store package update launcher (inline Windows Update UX, zero modal popups):
    /// refuses while transfers are active or drive files are open in other programs, downloads/stages updates in Phase 1
    /// while protected, re-verifies transfers and open files after download, persists <see cref="AppSettings.InAppUpdateFromVersion"/>,
    /// registers <c>"gui"</c> or <c>"tray"</c> with <c>RegisterApplicationRestart</c>, and invokes
    /// <see cref="StorePackageUpdater.DownloadAndInstallUpdatesAsync"/>.
    /// </summary>
    internal Task<bool> TryInstallStoreUpdateAsync() => TryInstallStoreUpdateAsync(null);

    internal async Task<bool> TryInstallStoreUpdateAsync(Window? ownerWindow)
    {
        if (_storeUpdateStage != StoreUpdateStage.Idle) return false;
#if !STORE_BUILD
        if (IsUpdatePreviewEnabled)
            return await RunPreviewInstallAsync();
#endif
        _storeUpdateStage = StoreUpdateStage.Installing;
        _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.VerifyingSafety);
        Refresh();
        await YieldRenderFrameAsync();
        try
        {
            return await InstallStoreUpdateCoreAsync(ownerWindow);
        }
        finally
        {
            _storeUpdateStage = StoreUpdateStage.Idle;
            if (_updateUiState.Phase != StoreUpdatePhase.Idle)
                _updateUiState = _updateUiState with { Phase = StoreUpdatePhase.Idle };
            StorePackageUpdater.SetDownloadProgress(null);
            Refresh();
        }
    }

    private async Task<bool> InstallStoreUpdateCoreAsync(Window? ownerWindow)
    {
        Window? ResolveOwner() => ownerWindow is { IsLoaded: true, IsVisible: true } ? ownerWindow : DialogOwner;
        var targetOwner = ResolveOwner();

        if (Busy || HasUnfinishedTransfers)
        {
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.BlockedByTransfers);
            return false;
        }

        var findFilesInUse = FindFilesInUseForUpdateTesting ?? VaultFilesInUse.FindInAnyVault;
        var connectedBefore = AppSettings.Load().Vaults.Where(NativeUnlock.IsConnected).ToList();
        if (await Task.Run(() => findFilesInUse(connectedBefore)) is var (_, open))
        {
            _updateUiState = new StoreUpdateUiState(
                StoreUpdatePhase.Idle,
                StoreUpdateNoticeKind.BlockedByFilesInUse,
                CollapseSingleLine(VaultFilesInUse.OperationBlockedMessage(open)));
            return false;
        }

        if (Busy || HasUnfinishedTransfers)
        {
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.BlockedByTransfers);
            return false;
        }

        // Phase 1: Download and stage the update package while PlainDrive remains open and protected.
        if (MsixPackage.IsStorePackage)
        {
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Downloading);
            Refresh();
            await YieldRenderFrameAsync();
            var downloadOutcome = await StorePackageUpdater.DownloadUpdatesOnlyAsync(ResolveOwnerHwnd(targetOwner));
            targetOwner = ResolveOwner();
            if (downloadOutcome != StorePackageUpdateOutcome.Completed)
            {
                ApplyStoreUpdateFailureOutcome(downloadOutcome);
                return false;
            }
        }

        // Phase 2: Post-download safety verification (transfers + open files + re-checking transfers right after scan).
        _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.VerifyingSafety);
        Refresh();
        if (Busy || HasUnfinishedTransfers)
        {
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.BlockedByTransfers);
            return false;
        }
        var connectedAfter = AppSettings.Load().Vaults.Where(NativeUnlock.IsConnected).ToList();
        if (await Task.Run(() => findFilesInUse(connectedAfter)) is var (_, openAfter))
        {
            _updateUiState = new StoreUpdateUiState(
                StoreUpdatePhase.Idle,
                StoreUpdateNoticeKind.BlockedByFilesInUse,
                CollapseSingleLine(VaultFilesInUse.OperationBlockedMessage(openAfter)));
            return false;
        }
        if (Busy || HasUnfinishedTransfers)
        {
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.BlockedByTransfers);
            return false;
        }

        // Phase 3: Install staged package and restart cleanly.
        _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Restarting);
        Refresh();
        await YieldRenderFrameAsync();

        var restartArgs = StorePackageUpdater.ResolveRestartCommandLine(IsVisible, ExplorerWindows.Count);
        var ownerHwnd = ResolveOwnerHwnd(targetOwner);
        PersistInAppUpdatePending(AppUpdater.CurrentVersion);
        var completed = false;
        try
        {
            var outcome = await StorePackageUpdater.DownloadAndInstallUpdatesAsync(ownerHwnd, restartArgs);
            if (outcome == StorePackageUpdateOutcome.Completed)
            {
                completed = true;
                return true;
            }
            ApplyStoreUpdateFailureOutcome(outcome);
            return false;
        }
        finally
        {
            if (!completed) ClearInAppUpdatePending();
        }
    }

    private void ApplyStoreUpdateFailureOutcome(StorePackageUpdateOutcome outcome)
    {
        _updateUiState = outcome switch
        {
            StorePackageUpdateOutcome.NoUpdates => new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.UpToDate),
            StorePackageUpdateOutcome.Canceled => default,
            StorePackageUpdateOutcome.NotAvailable => new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.InstallUnavailable),
            _ => new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.InstallFailed)
        };
    }

#if !STORE_BUILD
    private static string NextPatchVersion(string current)
    {
        if (Version.TryParse(current, out var v))
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build) + 1}";
        return "1.0.1";
    }

    private async Task RunPreviewCheckAsync()
    {
        var runId = ++_previewRunId;
        var mode = _updatePreviewMode;
        _storeUpdateStage = StoreUpdateStage.Checking;
        _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Checking);
        Refresh();
        await YieldRenderFrameAsync();
        try
        {
            if (mode == UpdatePreviewMode.UpToDate)
            {
                await Task.Delay(900);
                if (runId != _previewRunId || !IsUpdatePreviewEnabled) return;
                SaveLastUpdateCheckedUtc();
                _previewPendingVersion = null;
                _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.UpToDate);
                return;
            }

            await Task.Delay(800);
            if (runId != _previewRunId || !IsUpdatePreviewEnabled) return;
            SaveLastUpdateCheckedUtc();

            _storeUpdateStage = StoreUpdateStage.Installing;
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Downloading);
            StorePackageUpdater.SetDownloadProgress(0);
            Refresh();
            await YieldRenderFrameAsync();

            foreach (var pct in new[] { 25, 55, 85, 100 })
            {
                await Task.Delay(300);
                if (runId != _previewRunId || !IsUpdatePreviewEnabled) return;
                StorePackageUpdater.SetDownloadProgress(pct);
            }

            _previewPendingVersion = NextPatchVersion(AppUpdater.CurrentVersion);
            _updateUiState = default;
        }
        finally
        {
            if (runId == _previewRunId)
            {
                _storeUpdateStage = StoreUpdateStage.Idle;
                if (_updateUiState.Phase != StoreUpdatePhase.Idle)
                    _updateUiState = _updateUiState with { Phase = StoreUpdatePhase.Idle };
                StorePackageUpdater.SetDownloadProgress(null);
                Refresh();
            }
        }
    }

    private async Task<bool> RunPreviewInstallAsync()
    {
        var runId = ++_previewRunId;
        var targetVersion = _previewPendingVersion ?? NextPatchVersion(AppUpdater.CurrentVersion);
        _storeUpdateStage = StoreUpdateStage.Installing;
        _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.VerifyingSafety);
        Refresh();
        await YieldRenderFrameAsync();
        try
        {
            if (Busy || HasUnfinishedTransfers)
            {
                _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.BlockedByTransfers);
                return false;
            }
            await Task.Delay(350);
            if (runId != _previewRunId || !IsUpdatePreviewEnabled) return false;

            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Restarting);
            Refresh();
            await YieldRenderFrameAsync();
            await Task.Delay(800);
            if (runId != _previewRunId || !IsUpdatePreviewEnabled) return false;

            SaveLastUpdateCheckedUtc();
            _previewPendingVersion = null;
            _updateUiState = new StoreUpdateUiState(StoreUpdatePhase.Idle, StoreUpdateNoticeKind.JustUpdated, targetVersion);
            return true;
        }
        finally
        {
            if (runId == _previewRunId)
            {
                _storeUpdateStage = StoreUpdateStage.Idle;
                if (_updateUiState.Phase != StoreUpdatePhase.Idle)
                    _updateUiState = _updateUiState with { Phase = StoreUpdatePhase.Idle };
                StorePackageUpdater.SetDownloadProgress(null);
                Refresh();
            }
        }
    }

    private Border? StoreUpdatePreviewCard()
    {
        if (MsixPackage.HasStoreIdentity || AppUpdater.IsStoreBuild) return null;

        var outer = new StackPanel();
        var headerRow = new Grid();
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition());
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        headerRow.Children.Add(new TextBlock
        {
            Text = "\uEBE8",
            FontFamily = IconFont,
            FontSize = 18,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        text.Children.Add(Strong(Loc.T("更新動作のテストモード（開発・確認用）"), 13.5));
        text.Children.Add(Caption(Loc.T("オンにすると Microsoft Store 版と同じ更新 UI と進行アニメーションをローカルで確認できます（実プロセスは終了しません）。")));
        headerRow.Children.Add(text);

        var toggle = ToggleSwitch(IsUpdatePreviewEnabled, on =>
        {
            CancelStoreUpdatePreview();
            _storeUpdateStage = StoreUpdateStage.Idle;
            _previewPendingVersion = null;
            _updateUiState = default;
            _updatePreviewMode = on ? UpdatePreviewMode.FullFlow : UpdatePreviewMode.Off;
            Refresh();
        });
        toggle.VerticalAlignment = VerticalAlignment.Center;
        toggle.Margin = new Thickness(16, 0, 0, 0);
        System.Windows.Automation.AutomationProperties.SetAutomationId(toggle, "StoreUpdatePreviewToggle");
        System.Windows.Automation.AutomationProperties.SetName(toggle, Loc.T("更新動作のテストモード（開発・確認用）"));
        Grid.SetColumn(toggle, 2);
        headerRow.Children.Add(toggle);
        outer.Children.Add(headerRow);

        if (IsUpdatePreviewEnabled)
        {
            var scenarios = new WrapPanel { Margin = new Thickness(32, 10, 0, 0) };
            var upToDateBtn = ActionButton(
                Loc.T("シナリオ: 最新状態の確認"),
                () =>
                {
                    CancelStoreUpdatePreview();
                    _storeUpdateStage = StoreUpdateStage.Idle;
                    _previewPendingVersion = null;
                    _updateUiState = default;
                    _updatePreviewMode = UpdatePreviewMode.UpToDate;
                    Refresh();
                },
                accent: _updatePreviewMode == UpdatePreviewMode.UpToDate,
                glyph: "\uE73E");
            upToDateBtn.Margin = new Thickness(0, 0, 8, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(upToDateBtn, "StoreUpdatePreviewUpToDateButton");
            scenarios.Children.Add(upToDateBtn);

            var fullFlowBtn = ActionButton(
                Loc.T("シナリオ: 新バージョン検出〜更新完了"),
                () =>
                {
                    CancelStoreUpdatePreview();
                    _storeUpdateStage = StoreUpdateStage.Idle;
                    _previewPendingVersion = null;
                    _updateUiState = default;
                    _updatePreviewMode = UpdatePreviewMode.FullFlow;
                    Refresh();
                },
                accent: _updatePreviewMode == UpdatePreviewMode.FullFlow,
                glyph: "\uE895");
            fullFlowBtn.Margin = new Thickness(0, 0, 0, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(fullFlowBtn, "StoreUpdatePreviewFullFlowButton");
            scenarios.Children.Add(fullFlowBtn);
            outer.Children.Add(scenarios);
        }

        var card = Card(outer, 8);
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "StoreUpdatePreviewCard");
        return card;
    }

    private Border? SisterOAuthPreviewCard()
    {
        if (MsixPackage.HasStoreIdentity || AppUpdater.IsStoreBuild) return null;

        var active = Google.GoogleAuth.IsSisterPreviewActive;
        var mode = Google.GoogleAuth.SisterPreviewMode;

        var outer = new StackPanel();
        var headerRow = new Grid();
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition());
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        headerRow.Children.Add(new TextBlock
        {
            Text = "\uEBE8",
            FontFamily = IconFont,
            FontSize = 18,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        text.Children.Add(Strong(Loc.T("OAuth・姉妹アプリ連携のテストモード（開発・確認用）"), 13.5));
        text.Children.Add(Caption(Loc.T("オンにすると実際の google-client.json を変更せずに、未設定時や姉妹アプリ（CryptDrive）の接続キー検出 UI をローカルで確認できます。")));
        headerRow.Children.Add(text);

        var toggle = ToggleSwitch(active, on =>
        {
            if (on)
            {
                _settings = _settings with { DismissedSisterClientId = "" };
                Google.GoogleAuth.SisterPreviewMode = Google.GoogleAuth.DevSisterPreviewMode.SisterAvailableUnconfigured;
            }
            else
            {
                Google.GoogleAuth.SisterPreviewMode = Google.GoogleAuth.DevSisterPreviewMode.Off;
                _settings = AppSettings.Load();
            }
            Refresh();
        });
        toggle.VerticalAlignment = VerticalAlignment.Center;
        toggle.Margin = new Thickness(16, 0, 0, 0);
        System.Windows.Automation.AutomationProperties.SetAutomationId(toggle, "SisterOAuthPreviewToggle");
        System.Windows.Automation.AutomationProperties.SetName(toggle, Loc.T("OAuth・姉妹アプリ連携のテストモード（開発・確認用）"));
        Grid.SetColumn(toggle, 2);
        headerRow.Children.Add(toggle);
        outer.Children.Add(headerRow);

        if (active)
        {
            var scenarios = new WrapPanel { Margin = new Thickness(32, 10, 0, 0) };
            var detectedBtn = ActionButton(
                Loc.T("シナリオ: 姉妹アプリ（CryptDrive）のキー検出"),
                () =>
                {
                    _settings = _settings with { DismissedSisterClientId = "" };
                    Google.GoogleAuth.SisterPreviewMode = Google.GoogleAuth.DevSisterPreviewMode.SisterAvailableUnconfigured;
                    Refresh();
                },
                accent: mode == Google.GoogleAuth.DevSisterPreviewMode.SisterAvailableUnconfigured,
                glyph: "\uE73E");
            detectedBtn.Margin = new Thickness(0, 0, 8, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(detectedBtn, "SisterOAuthPreviewDetectedButton");
            scenarios.Children.Add(detectedBtn);

            var cleanBtn = ActionButton(
                Loc.T("シナリオ: 完全未設定（姉妹キーなし）"),
                () =>
                {
                    _settings = _settings with { DismissedSisterClientId = "" };
                    Google.GoogleAuth.SisterPreviewMode = Google.GoogleAuth.DevSisterPreviewMode.CleanUnconfigured;
                    Refresh();
                },
                accent: mode == Google.GoogleAuth.DevSisterPreviewMode.CleanUnconfigured,
                glyph: "\uE8E5");
            cleanBtn.Margin = new Thickness(0, 0, 0, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(cleanBtn, "SisterOAuthPreviewCleanButton");
            scenarios.Children.Add(cleanBtn);
            outer.Children.Add(scenarios);

            var quickActions = new WrapPanel { Margin = new Thickness(32, 6, 0, 0) };
            if (mode == Google.GoogleAuth.DevSisterPreviewMode.SisterAvailableUnconfigured)
            {
                var startupDialogBtn = ActionButton(
                    Loc.T("起動時の取り込み案内ダイアログを開く"),
                    () =>
                    {
                        Google.GoogleAuth.ResetSisterPreviewImported();
                        _settings = _settings with { DismissedSisterClientId = "" };
                        if (Google.GoogleAuth.TryFindSisterClient(excludeRegisteredClient: false) is { } previewSister)
                        {
                            var outcome = PromptSisterClientStartupDialog(previewSister);
                            if (outcome == SisterPromptOutcome.ConfigureOtherKey)
                                ShowGoogleSetupWizardDialog();
                        }
                        Refresh();
                    },
                    accent: false,
                    glyph: "\uE8A7");
                startupDialogBtn.Margin = new Thickness(0, 0, 8, 4);
                System.Windows.Automation.AutomationProperties.SetAutomationId(startupDialogBtn, "SisterOAuthPreviewStartupDialogButton");
                quickActions.Children.Add(startupDialogBtn);
            }

            var wizardBtn = ActionButton(
                Loc.T("接続設定ウィザードで確認"),
                ShowGoogleSetupWizardDialog,
                accent: false,
                glyph: "\uE82D");
            wizardBtn.Margin = new Thickness(0, 0, 0, 4);
            System.Windows.Automation.AutomationProperties.SetAutomationId(wizardBtn, "SisterOAuthPreviewWizardButton");
            quickActions.Children.Add(wizardBtn);
            outer.Children.Add(quickActions);
        }

        var card = Card(outer, 8);
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "SisterOAuthPreviewCard");
        return card;
    }
#endif

    /// <summary>
    /// 20×20 circular 270° arc spinner matching Windows 11 Windows Update live animation.
    /// </summary>
    private static FrameworkElement CreateStoreUpdateSpinner()
    {
        const double size = 20.0;
        const double thickness = 2.2;
        const double radius = (size - thickness) / 2.0;
        const double center = size / 2.0;

        var start = new Point(center, center - radius);
        var end = new Point(center - radius, center); // 270° clockwise from top
        var figure = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        figure.Segments.Add(new ArcSegment(end, new Size(radius, radius), 0, isLargeArc: true, SweepDirection.Clockwise, isStroked: true));
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();

        var track = new Ellipse
        {
            Width = size - thickness,
            Height = size - thickness,
            StrokeThickness = thickness,
            Opacity = 0.16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        track.SetResourceReference(Shape.StrokeProperty, "TextFillColorSecondaryBrush");

        var arc = new System.Windows.Shapes.Path
        {
            Data = geometry,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        arc.SetResourceReference(Shape.StrokeProperty, "AccentTextFillColorPrimaryBrush");

        var rotation = new RotateTransform();
        var ring = new Grid
        {
            Width = size,
            Height = size,
            RenderTransform = rotation,
            RenderTransformOrigin = new Point(0.5, 0.5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            SnapsToDevicePixels = false
        };
        ring.Children.Add(track);
        ring.Children.Add(arc);
        System.Windows.Automation.AutomationProperties.SetAutomationId(ring, "StoreUpdateSpinner");
        System.Windows.Automation.AutomationProperties.SetName(ring, Loc.T("処理中"));

        void StartSpin()
        {
            if (rotation.HasAnimatedProperties) return;
            rotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(850)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                });
        }
        StartSpin();
        ring.Loaded += (_, _) => StartSpin();
        ring.IsVisibleChanged += (_, e) => { if (e.NewValue is true) StartSpin(); };
        ring.Unloaded += (_, _) => rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        return ring;
    }

    private (string Headline, string HeadlineId, string SubStatus, string Glyph, string? AccentResource) DescribeUpdateBanner(AppSettings settings)
    {
        var lastChecked = FormatLastUpdateChecked(settings.LastUpdateCheckedUtc);
        switch (_updateUiState.Phase)
        {
            case StoreUpdatePhase.Checking:
                return (Loc.T("更新を確認しています…"), "StoreUpdateStatusHeadline", Loc.T("Microsoft Store の最新バージョンを確認しています。"), "\uE895", "AccentTextFillColorPrimaryBrush");
            case StoreUpdatePhase.VerifyingSafety:
                return (Loc.T("更新の準備を確認しています…"), "StoreUpdateStatusHeadline", Loc.T("転送中のファイルや使用中のファイルがないか確認しています。"), "\uE895", "AccentTextFillColorPrimaryBrush");
            case StoreUpdatePhase.Downloading:
                return (DownloadingHeadlineText(StorePackageUpdater.DownloadProgressPercent), "StoreUpdateStatusHeadline", Loc.T("バックグラウンドで更新パッケージを取得しています。"), "\uE895", "AccentTextFillColorPrimaryBrush");
            case StoreUpdatePhase.Restarting:
                return (Loc.T("更新を適用して再起動しています…"), "StoreUpdateStatusHeadline", Loc.T("まもなく PlainDrive が自動で再起動します。"), "\uE777", "AccentTextFillColorPrimaryBrush");
        }

        if (IsErrorOrBlockNotice(_updateUiState.NoticeKind))
        {
            var warningBrush = TryFindResource("SystemFillColorCautionBrush") is not null
                ? "SystemFillColorCautionBrush"
                : "AccentTextFillColorPrimaryBrush";
            return _updateUiState.NoticeKind switch
            {
                StoreUpdateNoticeKind.BlockedByTransfers => (
                    Loc.T("転送中のため更新できません"),
                    "StoreUpdateStatusHeadline",
                    Loc.T("現在ファイルの転送を実行中です。転送が完了してから、もう一度更新を実行してください。"),
                    "\uE7BA",
                    warningBrush),
                StoreUpdateNoticeKind.BlockedByFilesInUse => (
                    Loc.T("ファイルが使用中です"),
                    "StoreUpdateStatusHeadline",
                    _updateUiState.NoticeDetail,
                    "\uE7BA",
                    warningBrush),
                StoreUpdateNoticeKind.CheckUnavailable => (
                    Loc.T("更新を確認できませんでした"),
                    "StoreUpdateStatusHeadline",
                    Loc.T("このビルドではアプリ内からの更新を利用できません。Microsoft Store から確認してください。"),
                    "\uE7BA",
                    warningBrush),
                StoreUpdateNoticeKind.CheckFailed => (
                    Loc.T("更新を確認できませんでした"),
                    "StoreUpdateStatusHeadline",
                    Loc.T("Microsoft Store への接続を確認してから、もう一度お試しください。"),
                    "\uE7BA",
                    warningBrush),
                StoreUpdateNoticeKind.InstallUnavailable => (
                    Loc.T("更新を完了できませんでした"),
                    "StoreUpdateStatusHeadline",
                    Loc.T("このビルドではアプリ内からの更新を利用できません。Microsoft Store から確認してください。"),
                    "\uE7BA",
                    warningBrush),
                _ => (
                    Loc.T("更新を完了できませんでした"),
                    "StoreUpdateStatusHeadline",
                    Loc.T("Microsoft Store への接続を確認してから、もう一度お試しください。"),
                    "\uE7BA",
                    warningBrush)
            };
        }

        if (IsStoreUpdateUiActive && HasPendingUpdateForUi)
        {
            var pendingText = PendingVersionForUi is { Length: > 0 } pendingVersion
                ? Loc.F("新しいバージョン（{0}）の更新準備ができています。", pendingVersion)
                : Loc.T("新しいバージョンの更新準備ができています。");
            return (pendingText, "StoreUpdatePendingStatus", lastChecked, "\uE895", "AccentTextFillColorPrimaryBrush");
        }

        if (_updateUiState.NoticeKind == StoreUpdateNoticeKind.JustUpdated)
        {
            var ver = string.IsNullOrWhiteSpace(_updateUiState.NoticeDetail) ? AppUpdater.CurrentVersion : _updateUiState.NoticeDetail;
            return (Loc.F("バージョン {0} に更新しました", ver), "StoreUpdateStatusHeadline", lastChecked, "\uE73E", "AccentTextFillColorPrimaryBrush");
        }

        if (_updateUiState.NoticeKind == StoreUpdateNoticeKind.UpToDate)
            return (Loc.T("最新の状態です"), "StoreUpdateStatusHeadline", lastChecked, "\uE73E", "AccentTextFillColorPrimaryBrush");

        return (Loc.T("更新は Microsoft Store から自動で配信されます。"), "StoreUpdateStatusHeadline", lastChecked, "\uE895", null);
    }

    /// <summary>
    /// "更新" for the Store's package: Windows 11 "Windows Update" inline status header with fixed height
    /// (mathematically 0.0 px button shift across all states), live spinning ring + progress bar, and safe in-app
    /// check/install actions delivered exclusively through official <c>StoreContext</c> APIs (Store Policy 10.2.4).
    /// </summary>
    private Border StoreUpdateCard(AppSettings settings)
    {
        var outer = new StackPanel();
        var isBusy = _updateUiState.Phase != StoreUpdatePhase.Idle;
        var (headlineText, headlineId, subStatusText, glyph, accentBrush) = DescribeUpdateBanner(settings);

        // Fixed-height top status banner (Height = 56, Margin = 0,0,0,12): reserves space for 2 lines + 3px ProgressBar
        // using Visibility.Hidden when idle so buttons below NEVER shift vertically by even 0.1 px.
        var banner = new Grid
        {
            Height = 56,
            Margin = new Thickness(0, 0, 0, 12)
        };
        banner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        banner.ColumnDefinitions.Add(new ColumnDefinition());
        System.Windows.Automation.AutomationProperties.SetAutomationId(banner, "StoreUpdateStatusBanner");

        if (isBusy)
        {
            banner.Children.Add(CreateStoreUpdateSpinner());
        }
        else
        {
            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = IconFont,
                FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (accentBrush is not null)
                icon.SetResourceReference(TextBlock.ForegroundProperty, accentBrush);
            banner.Children.Add(icon);
        }

        var bannerBody = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        bannerBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bannerBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bannerBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(bannerBody, 1);

        var headline = new TextBlock
        {
            Text = headlineText,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = headlineText
        };
        if (headlineId == "StoreUpdatePendingStatus")
            headline.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        System.Windows.Automation.AutomationProperties.SetAutomationId(headline, headlineId);
        Grid.SetRow(headline, 0);
        bannerBody.Children.Add(headline);
        _updateBannerHeadline = headline;

        var subStatus = new TextBlock
        {
            Text = subStatusText,
            FontSize = 12,
            Opacity = 0.78,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
            ToolTip = string.IsNullOrEmpty(subStatusText) ? null : subStatusText
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(subStatus, "StoreUpdateSubStatus");
        Grid.SetRow(subStatus, 1);
        bannerBody.Children.Add(subStatus);

        var pct = StorePackageUpdater.DownloadProgressPercent;
        var progressBar = new ProgressBar
        {
            Height = 3,
            Minimum = 0,
            Maximum = 100,
            Margin = new Thickness(0, 5, 0, 0),
            IsIndeterminate = _updateUiState.Phase != StoreUpdatePhase.Downloading || pct is null,
            Value = pct ?? 0,
            Visibility = isBusy ? Visibility.Visible : Visibility.Hidden
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(progressBar, "StoreUpdateProgressBar");
        Grid.SetRow(progressBar, 2);
        bannerBody.Children.Add(progressBar);
        _updateBannerProgressBar = progressBar;

        banner.Children.Add(bannerBody);
        outer.Children.Add(banner);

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

        var licenseLine = Caption(StoreLicense.IsLicensed
            ? Loc.T("製品版ライセンス：有効")
            : Loc.T("製品版ライセンス：未購入"));
        licenseLine.Margin = new Thickness(0, 4, 0, 0);
        System.Windows.Automation.AutomationProperties.SetAutomationId(licenseLine, "StoreUpdateLicenseStatus");
        text.Children.Add(licenseLine);
        top.Children.Add(text);
        outer.Children.Add(top);

        var buttons = new WrapPanel { Margin = new Thickness(64, 12, 0, 0) };
        if (IsStoreUpdateUiActive)
        {
            var probeCheck = ActionButton(Loc.T("更新を確認"), () => { }, glyph: "\uE895");
            var probeInstall = ActionButton(Loc.T("更新して再起動"), () => { }, accent: true, glyph: "\uE777");
            probeCheck.Margin = new Thickness(0);
            probeInstall.Margin = new Thickness(0);
            probeCheck.FontFamily = FontFamily;
            probeInstall.FontFamily = FontFamily;
            probeCheck.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            probeInstall.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var primaryWidth = Math.Ceiling(Math.Max(probeCheck.DesiredSize.Width, probeInstall.DesiredSize.Width));

            if (HasPendingUpdateForUi)
            {
                var install = ActionButton(Loc.T("更新して再起動"), () => TryInstallStoreUpdateAsync(), accent: true, glyph: "\uE777");
                install.Width = primaryWidth;
                install.HorizontalContentAlignment = HorizontalAlignment.Center;
                install.Margin = new Thickness(0, 0, 8, 4);
                System.Windows.Automation.AutomationProperties.SetAutomationId(install, "StoreInstallUpdateButton");
                if (isBusy) ConfigureEnabled(install, enabled: false, disabledReason: Loc.T("更新の処理中です"));
                buttons.Children.Add(install);
            }
            else
            {
                var check = ActionButton(Loc.T("更新を確認"), () => CheckAndPromptStoreUpdateAsync(), glyph: "\uE895");
                check.Width = primaryWidth;
                check.HorizontalContentAlignment = HorizontalAlignment.Center;
                check.Margin = new Thickness(0, 0, 8, 4);
                System.Windows.Automation.AutomationProperties.SetAutomationId(check, "StoreCheckUpdateButton");
                if (isBusy) ConfigureEnabled(check, enabled: false, disabledReason: Loc.T("更新の処理中です"));
                buttons.Children.Add(check);
            }
        }
        var store = ActionButton(Loc.T("Microsoft Store で確認"), OpenStorePage, glyph: "\uE719");
        store.Margin = new Thickness(0, 0, 8, 4);
        System.Windows.Automation.AutomationProperties.SetAutomationId(store, "OpenMicrosoftStoreButton");
        buttons.Children.Add(store);
        if (!StoreLicense.IsLicensed)
        {
            var refresh = ActionButton(Loc.T("購入状態を再確認"), RefreshLicenseStatusAsync, glyph: "\uE72C");
            refresh.Margin = new Thickness(0, 0, 0, 4);
            buttons.Children.Add(refresh);
        }
        outer.Children.Add(buttons);
        var card = Card(outer, 8);
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "StoreUpdateCard");
        return card;
    }
}
