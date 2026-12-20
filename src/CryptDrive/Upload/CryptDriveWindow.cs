using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CryptDrive.Windows;

namespace CryptDrive.Upload;

/// <summary>
/// A folder for Explorer to open: a vault's Explorer folder (its sync root, <see cref="Folder"/>) and a folder inside
/// it (<see cref="RelativePath"/>, '\' separated, "" for the root); or, when <see cref="IsLocalFolder"/>, a plain
/// folder of this PC (a save's destination).
/// </summary>
public sealed record ExplorerTarget(string Folder, string RelativePath, bool IsLocalFolder);

/// <summary>
/// CryptDrive's settings window, laid out like Windows 11 OneDrive's settings: the pages on the left ("保管庫"
/// with the vaults grouped by the cloud account they are in, "アカウント" with the accounts themselves, "全般", "更新",
/// "このアプリについて"), the chosen page on the right, and no OS
/// title bar (the window draws its own caption buttons, <see cref="ModernChrome"/>). A vault's card holds what is done
/// with it (unlocking, opening in Explorer) and, opened in place, its settings. Browsing a vault is Explorer's job.
/// What is moving (direct uploads, a vault moving to Google Drive, Explorer's downloads, the mirrors) shows in the
/// notification-area flyout (<see cref="CryptDrive.Windows.TrayFlyoutWindow"/>), and the uploads and saves to this PC in
/// CryptDrive's own transfer window, laid out as Windows 11 File Explorer's (<see cref="CryptDrive.Windows.TransferStatusWindow"/>,
/// shown by <see cref="CryptDrive.Windows.NativeTransferProgress"/>, with the explorer's icon and taskbar button), which does
/// not need this window to be open. The window opens at <see cref="DefaultWidth"/> × <see cref="DefaultHeight"/>, fitted to
/// the work area of its monitor (<see cref="FitToScreen"/>), on a plain background (no Mica).
/// Changes apply at once; the window is never modal, so Explorer can be used while it is open, and closing it only
/// hides it (CryptDrive stays in the notification area).
/// </summary>
public sealed partial class CryptDriveWindow : Window
{
    /// <summary>
    /// The pages. <see cref="Vaults"/> is "保管庫" (the vaults, grouped by the cloud account they are in, each group
    /// folding away); <see cref="Account"/> is "アカウント" (the cloud accounts: connecting Google Drive, its space, the
    /// Google API client, signing out). Bringing in a vault that exists and the form for a new one sit below "保管庫".
    /// <see cref="Updates"/> is "更新", <see cref="About"/> "このアプリについて" (the version, the guides, the license
    /// and the open-source software, readable in the app).
    /// </summary>
    public enum Page { Vaults, AddVault, CreateVault, Account, General, Updates, About }

    public static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    /// <summary>
    /// CryptDrive's icon, loaded once per UI thread: an icon's frames keep their decoder, which belongs to the thread that
    /// decoded them (WPF's Window.Icon reads the decoder's other sizes), so a window on another STA thread gets that
    /// thread's own copy and never touches a decoder of another thread.
    /// </summary>
    public static ImageSource? AppIconImage => CachedIcon(VaultCatalog.IsDevMode ? $"{AppBrand.Name}-dev.ico" : $"{AppBrand.Name}.ico");
    /// <summary>PlainDrive's explorer's own icon (a folder with USB badge): its window and taskbar button. One per UI thread, as <see cref="AppIconImage"/>.</summary>
    public static ImageSource? ExplorerIconImage => CachedIcon(VaultCatalog.IsDevMode ? $"{AppBrand.Name}-explorer-dev.ico" : $"{AppBrand.Name}-explorer.ico");
    [ThreadStatic] private static Dictionary<string, ImageSource?>? _icons;

    private static ImageSource? CachedIcon(string file)
    {
        var icons = _icons ??= new Dictionary<string, ImageSource?>(StringComparer.Ordinal);
        if (!icons.TryGetValue(file, out var icon)) icons[file] = icon = LoadAppIcon(file);
        return icon;
    }

    /// <summary>
    /// The size a window opens with: the given one, smaller on a small screen (the work area of the monitor it opens on
    /// less <see cref="ScreenMargin"/> on each side, so the window never starts larger than the screen nor under the
    /// taskbar), and its smallest size no larger than the work area either. See <see cref="FittedSize"/>. Each time the
    /// window is shown again, moved to another monitor or the display changes, <see cref="ModernChrome.KeepOnScreen"/>
    /// fits it again, its place too.
    /// </summary>
    public static void FitToScreen(Window window, double width, double height)
    {
        var area = ModernChrome.WorkAreaOf(window);
        var (fittedWidth, fittedHeight, minWidth, minHeight) = FittedSize(width, height, window.MinWidth, window.MinHeight, area.Width, area.Height);
        window.MinWidth = minWidth;
        window.MinHeight = minHeight;
        window.Width = fittedWidth;
        window.Height = fittedHeight;
    }

    /// <summary>
    /// The room kept free between a window and the edges of the work area (DIP, each side), so it never touches the
    /// screen's edges or the taskbar; on a screen with no room for it, down to <see cref="SmallScreenMargin"/>.
    /// </summary>
    internal const double ScreenMargin = 16;

    /// <summary>The least room kept between a window that is opened smaller and the edges of a small work area (DIP, each side).</summary>
    internal const double SmallScreenMargin = 8;

    /// <summary>
    /// The size a window of <paramref name="width"/> × <paramref name="height"/> opens with on a work area of
    /// <paramref name="areaWidth"/> × <paramref name="areaHeight"/> (DIP), and the smallest size it then keeps. A screen
    /// with room for it and <see cref="ScreenMargin"/> on each side gets the given size (a 1920 × 1080 screen at 150 %
    /// or 3840 × 2160 at 300 % — 1280 × 720, 672 under the taskbar — gives CryptDrive's window its full 612 px with 30 px
    /// free above and below); a smaller one gets the work area less a margin of at least <see cref="SmallScreenMargin"/>;
    /// and on a very small one (a work area under the smallest size, e.g. 1280 × 720 at 150 %), the smallest size shrinks
    /// to the work area, so that the window never reaches under the taskbar or off the screen.
    /// </summary>
    internal static (double Width, double Height, double MinWidth, double MinHeight) FittedSize(double width, double height, double minWidth, double minHeight, double areaWidth, double areaHeight)
    {
        static double Margin(double wanted, double area) => Math.Clamp((area - wanted) / 2, SmallScreenMargin, ScreenMargin);
        minWidth = Math.Min(minWidth, Math.Max(0, areaWidth));
        minHeight = Math.Min(minHeight, Math.Max(0, areaHeight));
        var fittedWidth = Math.Max(minWidth, Math.Min(width, areaWidth - 2 * Margin(width, areaWidth)));
        var fittedHeight = Math.Max(minHeight, Math.Min(height, areaHeight - 2 * Margin(height, areaHeight)));
        return (fittedWidth, fittedHeight, minWidth, minHeight);
    }

    /// <summary>
    /// The size the window opens with (on a screen large enough), which every page fits in without scrolling: low
    /// enough for 16:9 screens with room to spare (1920 × 1080 at 150 % / 3840 × 2160 at 300 %: a 672 px work area;
    /// 1920 × 1080 at 125 %: 816 px; 1366 × 768: 720 px).
    /// </summary>
    public const double DefaultWidth = 924, DefaultHeight = 612;
    /// <summary>The width of the pages' menu on the left, and the height of the strip above the page.</summary>
    internal const double NavigationWidth = 214, HeaderHeight = 44;

    private readonly TransferQueue _queue;
    private readonly Func<string, CloudFilesProvider?> _providerFor;
    private readonly Func<IReadOnlyCollection<CloudFilesProvider>> _providers;
    private readonly StackPanel _navigation = new() { Margin = new Thickness(10, 6, 10, 10) };
    private readonly StackPanel _content = new() { Margin = new Thickness(20, 12, 6, 12), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, CanContentScroll = false };
    private readonly DispatcherTimer _activityTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TransferPowerGuard _powerGuard;
    private AppSettings _settings = AppSettings.Load();
    private Page _page = Page.Vaults;
    private long _lastDownloadedBytes = -1;
    private double _downloadSpeed;
    /// <summary>Explorer's copy-like window for the uploads started from Explorer (one for all of them while it is open); null when none is open.</summary>

    public bool AllowClose { get; set; }
    /// <summary>Uploads and downloads in progress, for the notification-area icon.</summary>
    public event Action<TransferActivity>? ActivityChanged;
    /// <summary>Something finished that is worth a notification when the window is not in front.</summary>
    public event Action<string, string>? Notify;
    /// <summary>Raised after the settings were changed here (or by a command), so the tray can start or stop vault bridges.</summary>
    public event Action? SettingsChanged;
    /// <summary>Raised when CryptDrive should quit (for example to install an update); the tray stops everything cleanly.</summary>
    public event Action? ExitRequested;
    /// <summary>
    /// Whether files are moving: a transfer of the queue, or files of a vault's Explorer folder being sent (an update
    /// waits, and switching accounts or signing out is refused, until they are done).
    /// </summary>
    public bool Busy => _queue.Jobs.Any(job => job.IsActive) || ExplorerUploads() > 0
        || DokanUsbDriveProvider.AnyTransferring;

    /// <summary>Whether any non-paused transfer is currently moving bytes (keeps the PC awake while bytes are moving).</summary>
    public bool HasRunningUnpausedTransfers => _queue.Jobs.Any(job => job.IsActive && !job.IsPaused) || AnyProviderActivelyMovingData()
        || DokanUsbDriveProvider.AnyActivelyMovingData;

    /// <summary>Whether any unfinished transfer exists, including paused jobs (warns before OS shutdown/restart).</summary>
    public bool HasUnfinishedTransfers => _queue.Jobs.Any(job => job.IsActive) || AnyProviderActivelyMovingData()
        || DokanUsbDriveProvider.AnyTransferring;

    private bool AnyProviderActivelyMovingData()
    {
        try { return _providers().Any(provider => provider.IsActivelyMovingData); }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>The files of the vaults' Explorer folders being sent now.</summary>
    private int ExplorerUploads()
    {
        try { return _providers().Sum(provider => provider.ExplorerUploads); }
        catch (InvalidOperationException) { return 0; }
    }
    /// <summary>A file of a vault's Explorer folder being sent now (its path in the vault), or null.</summary>
    private string? CurrentExplorerUpload()
    {
        try { return _providers().Select(provider => provider.CurrentUpload).FirstOrDefault(current => current is not null); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The transfers (moving, and the last ones that finished), for the notification-area flyout.</summary>
    public TransferQueue Queue => _queue;
    /// <summary>What was moving at the last look (once a second).</summary>
    public TransferActivity Activity { get; private set; } = new(0, 0, null, 0, 0, null);

    /// <param name="providerFor">The Explorer folder (bridge) of a vault, by its id, when it is connected.</param>
    /// <param name="providers">All connected Explorer folders (for the downloads shown).</param>
    public CryptDriveWindow(Func<string, CloudFilesProvider?> providerFor, Func<IReadOnlyCollection<CloudFilesProvider>> providers)
    {
        _providerFor = providerFor;
        _providers = providers;
        Title = AppBrand.Name;
        Icon = AppIconImage;
        // A taskbar button of its own, beside CryptDrive's explorer's (not stacked with it).
        WindowIdentity.Use(this, WindowIdentity.Settings);
        MinWidth = 680;
        MinHeight = 480;
        FitToScreen(this, DefaultWidth, DefaultHeight);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _queue = new TransferQueue(Dispatcher);
        _powerGuard = new TransferPowerGuard(Dispatcher);
        _queue.Log += text => Console.Error.Write(text);
        _queue.JobFinished += OnJobFinished;
        _queue.Jobs.CollectionChanged += OnJobsCollectionChanged;
        if (Google.GoogleAccounts.Current.Sessions.Count == 0 && !Google.GoogleAccounts.Current.AnyUnread)
            _ = Task.Run(() => LoadApiGuideImage("muse", 0));
        Content = BuildContent();
        // The first time it is shown: in the middle of the work area of the monitor it opens on (after that, wherever it
        // was left, kept inside the work area by ModernChrome.KeepOnScreen).
        var placed = false;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible || placed) return;
            placed = true;
            Dispatcher.BeginInvoke(() => ModernChrome.KeepInWorkArea(this, center: true), DispatcherPriority.Loaded);
        };
        // (no progress on this window's taskbar button, the settings' cloud with the shield: transfers show theirs on the
        // explorer's, the folder with the shield, VaultExplorerWindow.UpdateTaskbarProgress, and on the transfer window's)
        // Closing hides the window and puts it back to its first page for the next time.
        Closing += (_, e) =>
        {
            if (AllowClose) return;
            e.Cancel = true;
            _scrollTarget = null;
            DetachGlide();
            _deferredBackgroundRefresh = false;
            _setupWizardAutoShown = false;
            Hide();
            _page = Page.Vaults;
            _back.Clear();
            _forward.Clear();
            _returnAfterSignIn = null;
            _toTop = true;
        };
        // Shown again: what changed meanwhile (by commands, on other PCs) is read again.
        IsVisibleChanged += (_, _) => { if (IsVisible) { _accountSpaceAsked.Clear(); Refresh(); ScheduleAutoGoogleSetupWizard(); } };
        Loaded += (_, _) => ScheduleAutoGoogleSetupWizard();
        // A vault was unlocked or locked (here, from the menu, or by a bridge): the pages that show it follow.
        // (not while something is typed on the page: see RefreshInBackground)
        // (a vault opened with the signed-in account is that account's: one added before CryptDrive kept it gets its address)
        Action<string> unlockChanged = _ => Dispatcher.BeginInvoke(() => { ForgetHiddenActivity(); BackfillAccountEmails(); RefreshInBackground(); });
        NativeUnlock.Changed += unlockChanged;
        Closed += (_, _) => NativeUnlock.Changed -= unlockChanged;
        // (a page's scroll still gliding when the window closes: the per-frame handler goes with it, UI spec 19.5)
        Closed += (_, _) => DetachGlide();
        // A vault being locked: the copies of its files opened from CryptDrive's explorer (decrypted into this user's
        // temporary folder) are deleted too (one still open in a program goes at the next start). That vault's only: the
        // other vaults stay unlocked, and their copies open in programs stay (final audit T1-5).
        Action<string> locking = id => Task.Run(() => Explorer.OpenedFiles.CleanUpVault(id));
        NativeUnlock.Locking += locking;
        Closed += (_, _) => NativeUnlock.Locking -= locking;
        // Windows' light or dark changed: the pages are built with the brushes of the look, so they are built again.
        // (Windows says this for many other settings too: a form being filled in is left as it is)
        Microsoft.Win32.UserPreferenceChangedEventHandler themeChanged = (_, _) => Dispatcher.BeginInvoke(() => { if (IsVisible && !IsTyping()) Refresh(); });
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += themeChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= themeChanged;
        // Starting at sign-in may have been switched in Windows' startup apps meanwhile: read again once the window is in
        // front, and "全般" built again only when it changed (never under the click that brought the window forward, which
        // must land on the button, tab or switch it pressed: FollowStartupChangedInWindows).
        Activated += (_, _) => { if (_page == Page.General) FollowStartupChangedInWindows(); };
        // Another language (chosen in "全般"): every page is built again in it.
        Action languageChanged = () => Dispatcher.BeginInvoke(Refresh);
        Loc.Changed += languageChanged;
        Closed += (_, _) => Loc.Changed -= languageChanged;
        // Another look (chosen in "全般"): the pages are built again with its brushes, at once.
        Action appThemeChanged = () => Dispatcher.BeginInvoke(Refresh);
        AppTheme.Changed += appThemeChanged;
        Closed += (_, _) => AppTheme.Changed -= appThemeChanged;
        // Virtual USB drive mounted or unmounted: the vault card and settings sheet update immediately.
        Action mountedDrivesChanged = () => Dispatcher.BeginInvoke(Refresh);
        DokanUsbDriveProvider.MountedDrivesChanged += mountedDrivesChanged;
        Closed += (_, _) => DokanUsbDriveProvider.MountedDrivesChanged -= mountedDrivesChanged;
        // Google Drive folder trashed/deleted/restored: update the vault card immediately.
        Action cloudStatusChanged = () => Dispatcher.BeginInvoke(Refresh);
        VaultCloudStatus.Changed += cloudStatusChanged;
        Closed += (_, _) => VaultCloudStatus.Changed -= cloudStatusChanged;
        // Durable add-on license verified, purchased, or revoked: close demo explorers on unlock, or lock real vaults on revocation.
        Action licenseChanged = () => Dispatcher.BeginInvoke(() =>
        {
            if (StoreLicense.IsLicensed)
            {
                _demoSetupDeferred = false;
                NativeUnlock.ReleaseLicenseHold(AppSettings.Load().Vaults);
                var reopenLicensedExplorer = UpgradeDemoExplorerOnInitialLicense;
                UpgradeDemoExplorerOnInitialLicense = false;
                CloseDemoExplorers();
                DemoVault.LockAndCleanUpOnLicense();
                ApplySettings();
                if (reopenLicensedExplorer)
                    OpenOrActivateExplorer(Windows.TrayApplication.VaultToOpen(AppSettings.Load().Vaults)?.Id);
            }
            else
            {
                NativeUnlock.SuspendForLicense(AppSettings.Load().Vaults);
                if (_page is Page.CreateVault or Page.AddVault) _page = Page.Vaults;
                if (_addVaultWindow is { } addWin) try { addWin.Close(); } catch (InvalidOperationException) { }
            }
            RefreshInBackground();
        });
        StoreLicense.Changed += licenseChanged;
        Closed += (_, _) => StoreLicense.Changed -= licenseChanged;
        Action storeUpdateChanged = () => Dispatcher.BeginInvoke(RefreshInBackground);
        StorePackageUpdater.Changed += storeUpdateChanged;
        Closed += (_, _) => StorePackageUpdater.Changed -= storeUpdateChanged;
        // Back and forward through the pages, as in a browser: the mouse's side buttons, Alt+← and Alt+→.
        PreviewMouseUp += (_, e) =>
        {
            if (e.ChangedButton is not (System.Windows.Input.MouseButton.XButton1 or System.Windows.Input.MouseButton.XButton2)) return;
            e.Handled = true;
            GoBack(forward: e.ChangedButton == System.Windows.Input.MouseButton.XButton2);
        };
        PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
            var alt = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Alt) != 0;
            if (key == System.Windows.Input.Key.BrowserBack || alt && key == System.Windows.Input.Key.Left) { e.Handled = true; GoBack(forward: false); }
            else if (key == System.Windows.Input.Key.BrowserForward || alt && key == System.Windows.Input.Key.Right) { e.Handled = true; GoBack(forward: true); }
            else if (key == System.Windows.Input.Key.Escape && _page == Page.AddVault
                     && OpenDropDown(e.OriginalSource as DependencyObject) is null
                     && OpenDropDown(System.Windows.Input.Keyboard.FocusedElement as DependencyObject) is null)
            {
                e.Handled = true;
                ShowPage(Page.Vaults);
            }
        };
        _activityTimer.Tick += (_, _) => UpdateActivity();
        _activityTimer.Start();
        Closed += (_, _) =>
        {
            _activityTimer.Stop();
            _powerGuard.Dispose();
        };
        Refresh();
        UpdateActivity();
    }

    internal void ReleaseTransferProtections() => _powerGuard.Release();

    internal void CloseSetupWizardForExit()
    {
        if (_activeSetupWizardDialog is { } d)
        {
            try { d.Close(); } catch (InvalidOperationException) { }
        }
        if (_addVaultWindow is { } addVault)
        {
            try { addVault.Close(); } catch (InvalidOperationException) { }
        }
    }

    private void OnJobsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (TransferJob oldJob in e.OldItems) oldJob.PropertyChanged -= OnJobPropertyChanged;
        if (e.NewItems is not null)
            foreach (TransferJob newJob in e.NewItems) newJob.PropertyChanged += OnJobPropertyChanged;
        UpdateActivity();
    }

    private void OnJobPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TransferJob.IsPaused) or nameof(TransferJob.State))
            UpdateActivity();
    }

    public void RequestExit() => ExitRequested?.Invoke();

    public void CancelAll() { foreach (var job in _queue.Jobs) job.Cancel(); }

    /// <summary>Cancels every transfer and ends once they have stopped writing (and closed the vaults they opened).</summary>
    public Task CancelAllAsync() => _queue.CancelAllAsync();

    // ---------------------------------------------------------------- layout

    /// <summary>
    /// The window without the OS title bar: the app's name at the top left (where Windows would put the title), the
    /// caption buttons at the top right, the pages' menu on the left and the page on a layer of its own on the right.
    /// </summary>
    private UIElement BuildContent()
    {
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(NavigationWidth) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeight) });
        root.RowDefinitions.Add(new RowDefinition());

        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 4, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new Image { Source = AppIconImage, Width = 22, Height = 22, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(new TextBlock { Text = AppBrand.Name, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        root.Children.Add(header);

        var captions = ModernChrome.CaptionButtons(this);
        Grid.SetColumn(captions, 1);
        root.Children.Add(captions);

        var navigation = new ScrollViewer { Content = _navigation, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(navigation, 1);
        root.Children.Add(navigation);

        _scroll.Content = _content;
        _scroll.PreviewMouseWheel += SmoothWheel;
        // The page keeps the window's width (up to 860), so going to another page does not change it.
        // (from the scroll viewer's own width: its viewport width is not updated yet when its size changes)
        _scroll.SizeChanged += (_, e) => _content.Width = ContentWidth(e.NewSize.Width);

        // The pages sit on a layer of their own, as Windows 11 Settings' and OneDrive's do.
        var layer = new Border { Child = _scroll, CornerRadius = new CornerRadius(8, 0, 0, 0), BorderThickness = new Thickness(1, 1, 0, 0) };
        layer.SetResourceReference(Border.BackgroundProperty, "LayerFillColorDefaultBrush");
        layer.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        Grid.SetColumn(layer, 1);
        Grid.SetRow(layer, 1);
        root.Children.Add(layer);
        ModernChrome.Apply(this, root);
        return root;
    }

    /// <summary>The page's width in a scroll viewer <paramref name="scrollWidth"/> wide (up to 860).</summary>
    private double ContentWidth(double scrollWidth) =>
        Math.Clamp(scrollWidth - _content.Margin.Left - _content.Margin.Right - SystemParameters.VerticalScrollBarWidth, 200, 860);

    /// <summary>
    /// For the tests: builds <paramref name="page"/> as the window <paramref name="width"/> wide shows it, without
    /// showing the window, and returns the page (to look at what is on it and measure it).
    /// </summary>
    /// <summary>For the tests: the page shown now (after a click that goes to another page).</summary>
    internal Page CurrentPageForTesting => _page;

    /// <summary>For the tests: the pages' menu on the left (each item's page in its Tag).</summary>
    internal StackPanel NavigationForTesting => _navigation;

    internal StackPanel BuildPageForTesting(Page page, double width)
    {
        _page = page;
        _toTop = true;
        Refresh();
        // (the layer's border on the left is 1)
        _content.Width = ContentWidth(width - NavigationWidth - 1);
        return _content;
    }

    // ---------------------------------------------------------------- the pages

    /// <summary>
    /// Shows the window on a page; with <paramref name="vaultId"/>, on "保管庫" with that vault's card brought into sight
    /// and its settings opened over it (in their own small window).
    /// </summary>
    public void Show(Page page, string? vaultId = null)
    {
        var from = _page;
        if (!StoreLicense.IsLicensed && (page is Page.CreateVault or Page.AddVault || vaultId is not null))
        {
            page = Page.Vaults;
            vaultId = null;
        }
        var openPopup = vaultId is null && page is Page.AddVault or Page.CreateVault ? page : (Page?)null;
        var target = vaultId is not null || openPopup is not null ? Page.Vaults : page;
        if (IsVisible && from != target) { _back.Push(from); _forward.Clear(); }
        if (target != Page.Account) _returnAfterSignIn = null;
        if (target == Page.Account && (!IsVisible || from != Page.Account)) _accountSpaceAsked.Clear();
        _page = target;
        _toTop = true;
        _scroll.ScrollToTop();
        if (!IsVisible && vaultId is null && NeedsInitialSetupFirst)
        {
            ShowInitialSetupOrMainWindow();
            return;
        }
        var visible = IsVisible;
        ShowAndActivate();
        // (becoming visible built the page already; otherwise it is built here)
        if (_toTop) Refresh();
        if (visible) Enter(from, _page);
        if (vaultId is not null) RevealVault(vaultId);
        else if (openPopup == Page.AddVault) Dispatcher.BeginInvoke(OpenAddVaultDialog, DispatcherPriority.Loaded);
        else if (openPopup == Page.CreateVault) Dispatcher.BeginInvoke(() => { NewCreateForm(); OpenCreateVaultDialog(); }, DispatcherPriority.Loaded);
    }

    /// <summary>Opens a vault's settings (its small window, over "保管庫").</summary>
    private void OpenVault(string vaultId) => Show(Page.Vaults, vaultId);

    /// <summary>
    /// The vault's card glides into sight once the page is laid out, and its settings open over it (in their own small
    /// window: <see cref="OpenVaultSettings"/>).
    /// </summary>
    private void RevealVault(string vaultId) => Dispatcher.BeginInvoke(() =>
    {
        if (VaultCards(vaultId).FirstOrDefault() is { } card) GlideIntoView(card);
        OpenVaultSettings(vaultId);
    }, DispatcherPriority.Loaded);

    /// <summary>
    /// Where a finished job's line opens Explorer, when it can (null otherwise): a save, the folder of this PC it saved
    /// into; an upload, the vault's Explorer folder (its sync root) and the job's folder inside it, so Explorer opens
    /// it under the vault's own "☁ vault" entry (<see cref="AppIcon.OpenInExplorer"/> takes the root and the path inside
    /// it). The folder inside is left out (the root itself opens) until it is on disk.
    /// </summary>
    public ExplorerTarget? ExplorerFolderOf(TransferJob job) => ExplorerTargetOf(job, AppSettings.Load().Vaults, id => _providerFor(id) is not null);

    /// <inheritdoc cref="ExplorerFolderOf"/>
    internal static ExplorerTarget? ExplorerTargetOf(TransferJob job, IEnumerable<VaultProfile> vaults, Func<string, bool>? hasActiveExplorerProvider = null)
    {
        if (job.Kind == TransferKind.Download && !job.HasOpenWhenDoneOption)
            return job.Destination.Length > 0 && Directory.Exists(job.Destination) ? new ExplorerTarget(job.Destination, "", true) : null;
        var targetVault = vaults.FirstOrDefault(vault => vault.Id == job.VaultId);
        if (targetVault is null) return null;
        var relative = job.Destination.Replace('/', Path.DirectorySeparatorChar).Trim(Path.DirectorySeparatorChar);
        if (CryptDrive.Windows.DokanUsbDriveProvider.MountedLetterFor(targetVault.Id) is { } usbLetter)
        {
            var usbRoot = $"{char.ToUpperInvariant(usbLetter)}:\\";
            if (Directory.Exists(usbRoot))
            {
                return relative.Length > 0 && Directory.Exists(Path.Combine(usbRoot, relative))
                    ? new ExplorerTarget(usbRoot, relative, false)
                    : new ExplorerTarget(usbRoot, "", false);
            }
        }
        if (CryptDrive.Windows.TrayApplication.EffectivelyUsesVirtualUsb(targetVault, hasActiveExplorerProvider?.Invoke(targetVault.Id) == true))
            return null;
        if (!targetVault.ExplorerSync || targetVault.SyncFolder.Length == 0 || !Directory.Exists(targetVault.SyncFolder)) return null;
        return relative.Length > 0 && Directory.Exists(Path.Combine(targetVault.SyncFolder, relative))
            ? new ExplorerTarget(targetVault.SyncFolder, relative, false)
            : new ExplorerTarget(targetVault.SyncFolder, "", false);
    }

    /// <summary>Shows the window as it is (the page it was on) and brings it to the front.</summary>
    public void ShowAndActivate()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (Dialogs.ShowForTesting is null)
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                if (!IsWindowVisible(handle)) ShowWindow(handle, SW_SHOWNORMAL);
                if (IsIconic(handle)) ShowWindow(handle, SW_RESTORE);
                ComeToFront(this);
            }
        }
        Activate();
    }

    /// <summary>
    /// Returns the topmost visible window that belongs to this window (or the standalone setup wizard) via its
    /// <see cref="Window.Owner"/> chain, so independent windows such as <c>VaultExplorerWindow</c> are never lifted
    /// over <see cref="CryptDriveWindow"/> on browser return.
    /// </summary>
    internal Window TopmostBrowserReturnTarget(IEnumerable<Window>? windows = null)
    {
        bool BelongsToMainOrWizard(Window candidate)
        {
            if (_activeSetupWizardDialog is { IsVisible: true } wiz && ReferenceEquals(candidate, wiz)) return true;
            for (var owner = candidate.Owner; owner is not null; owner = owner.Owner)
                if (ReferenceEquals(owner, this) || (_activeSetupWizardDialog is { IsVisible: true } w && ReferenceEquals(owner, w)))
                    return true;
            return false;
        }
        var all = windows ?? Application.Current?.Windows.OfType<Window>();
        return all?.LastOrDefault(w => w.IsVisible && BelongsToMainOrWizard(w))
               ?? DialogOwner ?? this;
    }

    /// <summary>
    /// "CryptDrive を開く" on the Google sign-in's page in the browser (cryptdrive://auth-complete): the window comes to the
    /// front over the browser, as it is (signing in shows "アカウント", or the page it came from: a new vault, bringing one
    /// in); hidden, on "アカウント" (signed in, it says with which account). Only visible modal child windows belonging to
    /// this window (or the standalone setup wizard) are brought forward with it, never independent windows such as
    /// <c>VaultExplorerWindow</c>. The CryptDrive started by the browser let this one take the front
    /// (UriProtocol.LetRunningComeForward), and Windows is asked for it too.
    /// </summary>
    public void BringForwardFromBrowser()
    {
        TrayApplication.SetSandboxOAuthActive(false);
        if (!IsVisible && _activeSetupWizardDialog is not { IsVisible: true }) Show(Page.Account);
        else if (IsVisible) ShowAndActivate();
        if (IsVisible) ComeToFront(this);
        var front = TopmostBrowserReturnTarget();
        if (!ReferenceEquals(front, this) && front.IsVisible) ComeToFront(front);
    }

    /// <summary>Whether the OS foreground window currently belongs to this CryptDrive process.</summary>
    internal static bool IsCurrentProcessInForeground()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            _ = GetWindowThreadProcessId(hwnd, out var pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Puts a window in front of the others (over the browser after a sign-in): restored when minimized, Windows'
    /// foreground given to it, and lifted over the windows that stay on top for a moment, as Windows' own apps do.
    /// </summary>
    internal static void ComeToFront(Window window)
    {
        if (!window.IsVisible) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (Dialogs.ShowForTesting is not null)
        {
            window.Activate();
            return;
        }
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var liftedTopmost = !window.Topmost;
        try
        {
            if (!IsWindowVisible(handle)) ShowWindow(handle, SW_SHOWNORMAL);
            if (IsIconic(handle)) ShowWindow(handle, SW_RESTORE);
            if (liftedTopmost) window.Topmost = true;
            SetForegroundWindow(handle);
            BringWindowToTop(handle);
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
        finally
        {
            window.Activate();
            if (liftedTopmost) window.Topmost = false;
            window.Focus();
        }
    }

    private const int SW_SHOWNORMAL = 1;
    private const int SW_RESTORE = 9;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    private double? _scrollTarget;

    /// <summary>
    /// The mouse wheel glides to its target instead of jumping a few lines at a time. While a drop-down list (the
    /// language's) is open, the page stays where it is: over the list, the wheel scrolls the list; elsewhere it does
    /// nothing (the page would move away under the list, leaving it floating).
    /// </summary>
    private void SmoothWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (OpenDropDown(e.OriginalSource as DependencyObject) is not null)
        {
            if (!InOtherWindow(e.OriginalSource as DependencyObject, this)) e.Handled = true;
            return;
        }
        e.Handled = true;
        _scrollTarget = Math.Clamp((_scrollTarget ?? _scroll.VerticalOffset) - e.Delta, 0, _scroll.ScrollableHeight);
        DetachGlide();
        CompositionTarget.Rendering += GlideScroll;
    }

    private void DetachGlide() => CompositionTarget.Rendering -= GlideScroll;

    private void GlideScroll(object? sender, EventArgs e)
    {
        if (_scrollTarget is not { } rawTarget || !IsVisible)
        {
            _scrollTarget = null;
            DetachGlide();
            return;
        }
        var target = Math.Clamp(rawTarget, 0, _scroll.ScrollableHeight);
        _scrollTarget = target;
        var remaining = target - _scroll.VerticalOffset;
        if (Math.Abs(remaining) < 1)
        {
            _scroll.ScrollToVerticalOffset(target);
            _scrollTarget = null;
            DetachGlide();
            return;
        }
        _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + remaining * 0.22);
    }

    /// <summary>The drop-down list open where the wheel turned (it has the mouse while it is open); null when none is.</summary>
    internal static ComboBox? OpenDropDown(DependencyObject? source)
    {
        if (System.Windows.Input.Mouse.Captured is ComboBox { IsDropDownOpen: true } captured) return captured;
        for (var node = source; node is not null; node = (node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : null) ?? LogicalTreeHelper.GetParent(node))
            if (node is ComboBox { IsDropDownOpen: true } open) return open;
        return null;
    }

    /// <summary>Whether <paramref name="source"/> is drawn in a window of its own (a drop-down list's popup) and not in <paramref name="window"/>.</summary>
    private static bool InOtherWindow(DependencyObject? source, Window window) =>
        source is not null && PresentationSource.FromDependencyObject(source) is { } where && !ReferenceEquals(where, PresentationSource.FromVisual(window));

    /// <summary>
    /// Standard WPF Fluent ComboBox guard: blocks mouse wheel selection changes while closed, closes the popup if
    /// the host window is deactivated, moved, resized, or changes state, and positions <c>PART_Popup</c> via standard
    /// <see cref="System.Windows.Controls.Primitives.PlacementMode.Custom"/> so the currently selected item overlays
    /// the closed ComboBox (Windows 11 Settings style) with zero duplicate display.
    /// </summary>
    internal static ComboBox GuardDropDown(ComboBox box)
    {
        box.MaxDropDownHeight = 360;
        box.PreviewMouseWheel += (_, e) =>
        {
            if (!box.IsDropDownOpen) e.Handled = true;
        };
        Window? window = null;
        void Close(object? sender, EventArgs e) => box.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
        void Reposition()
        {
            AlignDropDownToSelectedItem(box);
            if (box.Template?.FindName("PART_Popup", box) is not System.Windows.Controls.Primitives.Popup popup) return;
            popup.Child?.UpdateLayout();
            if ((box.Template?.FindName("DropDownBorder", box) ?? box.Template?.FindName("dropDownBorder", box)) is FrameworkElement dropBorder)
            {
                dropBorder.BeginAnimation(UIElement.RenderTransformProperty, null);
                dropBorder.RenderTransform = Transform.Identity;
            }
            popup.HorizontalOffset = 0.001;
            popup.HorizontalOffset = 0;
        }
        box.Loaded += (_, _) =>
        {
            AlignDropDownToSelectedItem(box);
            if (window is not null || Window.GetWindow(box) is not { } host) return;
            window = host;
            window.Deactivated += Close;
            window.LocationChanged += Close;
            window.SizeChanged += Close;
            window.StateChanged += Close;
        };
        box.DropDownOpened += (_, _) =>
        {
            Reposition();
            if (!AnimateDropDownOpen(box))
                box.Dispatcher.BeginInvoke(() =>
                {
                    if (!box.IsDropDownOpen) return;
                    Reposition();
                    AnimateDropDownOpen(box);
                }, DispatcherPriority.Loaded);
        };
        box.DropDownClosed += (_, _) =>
        {
            if ((box.Template?.FindName("DropDownBorder", box) ?? box.Template?.FindName("dropDownBorder", box)) is not FrameworkElement dropBorder) return;
            dropBorder.BeginAnimation(UIElement.OpacityProperty, null);
            dropBorder.BeginAnimation(UIElement.RenderTransformProperty, null);
            dropBorder.Opacity = 1.0;
            dropBorder.RenderTransform = Transform.Identity;
        };
        box.Unloaded += (_, _) =>
        {
            if (box.IsDropDownOpen) box.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
            if (window is null) return;
            window.Deactivated -= Close;
            window.LocationChanged -= Close;
            window.SizeChanged -= Close;
            window.StateChanged -= Close;
            window = null;
        };
        return box;
    }

    /// <summary>
    /// Runs a subtle Windows 11 Settings-style vertical expand and fade-in animation on <paramref name="box"/>'s
    /// <c>DropDownBorder</c> anchored at the currently selected item's vertical center, respecting
    /// <see cref="SystemParameters.ClientAreaAnimation"/>.
    /// </summary>
    internal static bool AnimateDropDownOpen(ComboBox box)
    {
        if ((box.Template?.FindName("DropDownBorder", box) ?? box.Template?.FindName("dropDownBorder", box)) is not FrameworkElement dropBorder
            || dropBorder.ActualHeight <= 0)
            return false;
        dropBorder.BeginAnimation(UIElement.OpacityProperty, null);
        dropBorder.Opacity = 1.0;
        if (!SystemParameters.ClientAreaAnimation)
        {
            dropBorder.RenderTransform = Transform.Identity;
            return true;
        }
        var centerY = dropBorder.ActualHeight / 2.0;
        var index = box.SelectedIndex >= 0 ? box.SelectedIndex : 0;
        if (box.Items.Count > 0
            && box.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement item
            && item.IsDescendantOf(dropBorder)
            && item.ActualHeight > 0)
        {
            centerY = Math.Clamp(item.TranslatePoint(new Point(0, item.ActualHeight / 2.0), dropBorder).Y, 0.0, dropBorder.ActualHeight);
        }
        var scale = new ScaleTransform(1.0, 1.0, 0.0, centerY);
        dropBorder.RenderTransform = scale;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.82, 1.0, TimeSpan.FromMilliseconds(165)) { EasingFunction = ease });
        dropBorder.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease });
        return true;
    }

    /// <summary>
    /// Configures the standard template <c>PART_Popup</c> of <paramref name="box"/> with
    /// <see cref="System.Windows.Controls.Primitives.PlacementMode.Custom"/> and neutralizes the downward slide
    /// transform on <c>DropDownBorder</c> so items above the closed ComboBox do not slide or skew layout measurement.
    /// </summary>
    internal static void AlignDropDownToSelectedItem(ComboBox box)
    {
        box.ApplyTemplate();
        if (box.Template?.FindName("PART_Popup", box) is not System.Windows.Controls.Primitives.Popup popup) return;
        if ((box.Template?.FindName("DropDownBorder", box) ?? box.Template?.FindName("dropDownBorder", box)) is FrameworkElement dropBorder)
        {
            dropBorder.BeginAnimation(UIElement.RenderTransformProperty, null);
            dropBorder.RenderTransform = Transform.Identity;
        }
        popup.PlacementTarget = box;
        popup.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        popup.HorizontalOffset = 0;
        popup.VerticalOffset = 0;
        popup.CustomPopupPlacementCallback = (popupSize, targetSize, _) => ComputeComboBoxPlacements(box, popup, popupSize, targetSize);
    }

    /// <summary>
    /// Computes Windows 11 Settings-style overlay popup placements in device pixels, centering the selected
    /// <see cref="ComboBoxItem"/> directly over the closed <see cref="ComboBox"/>, with below/above fallbacks.
    /// </summary>
    internal static System.Windows.Controls.Primitives.CustomPopupPlacement[] ComputeComboBoxPlacements(
        ComboBox box,
        System.Windows.Controls.Primitives.Popup popup,
        Size popupSize,
        Size targetSize)
    {
        var dpi = VisualTreeHelper.GetDpi(box);
        var sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        var xPx = 0.0;
        if (popup.Child is UIElement popupRoot
            && (box.Template?.FindName("DropDownBorder", box) ?? box.Template?.FindName("dropDownBorder", box)) is FrameworkElement border
            && border.IsDescendantOf(popupRoot))
        {
            var borderOrigin = border.TranslatePoint(new Point(0, 0), popupRoot);
            xPx = -borderOrigin.X * sx;
        }
        var index = box.SelectedIndex;
        if (index < 0 && box.Items.Count > 0) index = 0;
        if (index >= 0
            && popup.Child is UIElement root
            && box.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement item
            && item.IsDescendantOf(root)
            && item.ActualHeight > 0)
        {
            var itemCenterInPopupDip = item.TranslatePoint(new Point(0, item.ActualHeight / 2.0), root);
            var yPx = (targetSize.Height / 2.0) - (itemCenterInPopupDip.Y * sy);
            return
            [
                new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(xPx, yPx), System.Windows.Controls.Primitives.PopupPrimaryAxis.Vertical),
                new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(xPx, targetSize.Height + 2 * sy), System.Windows.Controls.Primitives.PopupPrimaryAxis.Vertical),
                new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(xPx, -popupSize.Height - 2 * sy), System.Windows.Controls.Primitives.PopupPrimaryAxis.Vertical)
            ];
        }
        return
        [
            new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(xPx, 0), System.Windows.Controls.Primitives.PopupPrimaryAxis.Vertical),
            new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(xPx, targetSize.Height + 2 * sy), System.Windows.Controls.Primitives.PopupPrimaryAxis.Vertical)
        ];
    }

    private bool _deferredBackgroundRefresh;

    /// <summary>
    /// The page built again because something changed elsewhere (a vault unlocked or locked, a vault's Explorer folder
    /// connected, the space read): not while the window is hidden (it is built when shown), not while a drop-down list
    /// is open (deferred until it closes), and not while something is being typed on the page.
    /// </summary>
    public void RefreshInBackground()
    {
        if (!IsVisible) return;
        if (_page is not (Page.Vaults or Page.Account or Page.AddVault or Page.Updates)) return;
        if (IsTyping()) return;
        if (LogicalDescendants(_content).OfType<ComboBox>().FirstOrDefault(box => box.IsDropDownOpen) is { } openBox)
        {
            if (!_deferredBackgroundRefresh)
            {
                _deferredBackgroundRefresh = true;
                void OnClosed(object? s, EventArgs e)
                {
                    openBox.DropDownClosed -= OnClosed;
                    if (_deferredBackgroundRefresh) { _deferredBackgroundRefresh = false; Dispatcher.BeginInvoke(RefreshInBackground); }
                }
                openBox.DropDownClosed += OnClosed;
            }
            return;
        }
        _deferredBackgroundRefresh = false;
        Refresh();
    }

    /// <summary>Whether the page has something typed (or being typed) that building it again would lose.</summary>
    private bool IsTyping()
    {
        if (_page == Page.CreateVault) return true;
        if (System.Windows.Input.Keyboard.FocusedElement is DependencyObject focused && (focused is TextBox { IsReadOnly: false } or PasswordBox) && IsInside(focused, _content)) return true;
        return Inputs(_content).Any(input => input switch
        {
            TextBox { IsReadOnly: false, Text.Length: > 0 } => true,
            PasswordBox { Password.Length: > 0 } => true,
            _ => false
        });
    }

    private static bool IsInside(DependencyObject node, DependencyObject container)
    {
        for (var current = node; current is not null; current = (current is Visual ? VisualTreeHelper.GetParent(current) : null) ?? LogicalTreeHelper.GetParent(current))
            if (ReferenceEquals(current, container)) return true;
        return false;
    }

    private static IEnumerable<Control> Inputs(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is TextBox or PasswordBox) yield return (Control)child;
            foreach (var inner in Inputs(child)) yield return inner;
        }
    }

    /// <summary>Rebuilds the navigation and the current page from the saved settings, keeping the scroll position.</summary>
    public void Refresh()
    {
        _deferredBackgroundRefresh = false;
        // (a drive's settings or add-drive popup, when open, shows what changed too)
        _refillVaultSettings?.Invoke();
        _refillAddVault?.Invoke();
        // A page just opened starts at its top; the same page built again keeps where it was scrolled to.
        var scrollToAccount = _page == Page.Vaults ? _scrollToAccountKey : null;
        _scrollToAccountKey = null;
        var offset = _toTop ? 0 : _scroll.VerticalOffset;
        _toTop = false;
        _scrollTarget = null;
        _navigation.Children.Clear();
        _content.Children.Clear();
        _still.Clear();
        _settings = AppSettings.Load();
        // Five pages, each with one job: the vaults, the cloud accounts holding them, the app's settings, its
        // updates, and what it is (its license and the software it builds on).
        NavigationItem(Page.Vaults, "\uE8B7", Loc.T("ドライブ"));
        NavigationItem(Page.Account, "\uE77B", Loc.T("アカウント"));
        NavigationItem(Page.General, "\uE713", Loc.T("全般"));
        NavigationItem(Page.Updates, "\uE895", Loc.T("更新"));
        NavigationItem(Page.About, "\uE946", Loc.T("このアプリについて"));
        if (!StoreLicense.IsLicensed && _page is Page.AddVault or Page.CreateVault) _page = Page.Vaults;
        switch (_page)
        {
            case Page.Vaults: BuildVaults(_settings); break;
            case Page.Account: BuildAccount(); break;
            case Page.AddVault: BuildAddVault(); break;
            case Page.CreateVault: BuildCreateVault(); break;
            case Page.Updates: BuildUpdates(_settings); break;
            case Page.About: BuildAbout(); break;
            default: BuildGeneral(_settings); break;
        }
        // A vault just locked or unlocked: its padlock and state settle in (the card itself stays put).
        SettleChangedState();
        if (scrollToAccount is not null) Dispatcher.BeginInvoke(() => ScrollToAccountGroup(scrollToAccount), DispatcherPriority.Loaded);
        else if (offset > 0) Dispatcher.BeginInvoke(() => _scroll.ScrollToVerticalOffset(offset), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The vaults this PC used before CryptDrive kept their Google account get their account's address (and subject), once
    /// they are reached with it: only a vault whose account is certain (the only account of this PC, or the one a look in
    /// each account's Drive found it in: <see cref="VaultAccounts.Resolve(VaultProfile)"/>), and only once its Explorer
    /// folder is connected (vault.cryptomator was read with that account's sign-in, Program.Reachable). A vault opened
    /// only with the key remembered on this PC was not reached at all (final audit T1-8). With several accounts and none
    /// proven, nothing is written (Fable E-10, 5.5). Saved quietly: an account filled in where none was recorded never
    /// restarts a vault's bridge.
    /// <para>
    /// A vault of an earlier version that recorded an address only (no subject) resolves to the one account of that
    /// address (post-audit P0-1a, the owner's pre-v1.0 profiles); once its folder is connected with that account's
    /// session, whose subject Google proved, the subject is recorded too, and pins the vault to that principal from then
    /// on (a recycled address is another account). Recorded under the settings' lock, only while the profile still
    /// names that address and no subject.
    /// </para>
    /// </summary>
    internal void BackfillAccountEmails()
    {
        bool Reached(VaultProfile vault) => _providerFor(vault.Id) is { IsConnected: true };
        try
        {
            var sessions = Google.GoogleAccounts.Current.Sessions;
            var current = AppSettings.Load();
            var found = new Dictionary<string, Google.GoogleAccountSession>(StringComparer.Ordinal);
            foreach (var vault in current.Vaults.Where(vault => VaultAccounts.Recorded(vault) is not { HasSubject: true } && Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder) && Reached(vault)))
                if (VaultAccounts.Resolve(vault, sessions) is VaultAccount.Bound bound && (VaultAccounts.Recorded(vault) is null || bound.Session.Identity.HasSubject))
                    found[vault.Id] = bound.Session;
            if (found.Count == 0) return;
            _settings = AppSettings.Update(settings => settings with
            {
                Vaults = settings.Vaults.Select(vault =>
                {
                    if (!found.TryGetValue(vault.Id, out var session)) return vault;
                    var identity = session.Identity;
                    return VaultAccounts.Recorded(vault) switch
                    {
                        null => vault with { AccountEmail = session.Email, AccountSub = identity.Sub ?? "" },
                        // (an address only, still this account's: its proven subject pins it from now on)
                        { HasSubject: false } recorded when identity.HasSubject
                            && (recorded.SameEmail(identity) || session.LegacyEmail is { } legacy && legacy == recorded.NormalizedEmail)
                            => vault with { AccountSub = identity.Sub! },
                        _ => vault
                    };
                }).ToList()
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not record the vaults' Google account: {Windows.AppLog.Describe(error)}");
        }
    }

    /// <summary>Settings changed (here or by a command): the pages are built again and the tray starts or stops vault bridges.</summary>
    public void ApplySettings()
    {
        // (a vault taken off the list: what it did leaves "最近のアクティビティ" at once)
        ForgetHiddenActivity();
        Refresh();
        _explorerHost?.RaiseSettingsChanged();
        SettingsChanged?.Invoke();
    }

    /// <summary>
    /// Changes the settings in one step (<see cref="AppSettings.Update"/>: from what the file holds now, never from a
    /// stand-in read while it was held), then the pages and the tray follow. False, with a dialog saying why, when the
    /// file could not be read or written (nothing changed then).
    /// </summary>
    private bool Save(Func<AppSettings, AppSettings> change)
    {
        try { AppSettings.Update(change); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not save settings.json: {Windows.AppLog.Describe(error)}");
            Dialogs.Message(DialogOwner, Loc.T("設定できませんでした"), error.Message);
            return false;
        }
        ApplySettings();
        return true;
    }

    private bool _toTop;
    private string? _scrollToAccountKey;

    private void ShowPage(Page page, bool remember = true)
    {
        if (!StoreLicense.IsLicensed && page is Page.CreateVault or Page.AddVault) page = Page.Vaults;
        var from = _page;
        // ("全般" opened anew: starting at sign-in is asked again, as Windows' settings may have changed it meanwhile)
        if (page == Page.General && from != Page.General) _startupStatus = null;
        if (page == Page.Account && from != Page.Account) _accountSpaceAsked.Clear();
        if (remember && page != from)
        {
            _back.Push(from);
            _forward.Clear();
        }
        if (page != Page.Account) _returnAfterSignIn = null;
        if (page != Page.Vaults) _scrollToAccountKey = null;
        _page = page;
        _toTop = _scrollToAccountKey is null;
        if (_toTop)
        {
            _scrollTarget = null;
            DetachGlide();
            _scroll.ScrollToTop();
        }
        Refresh();
        Enter(from, page);
    }

    /// <summary>Opens "保管庫", unfolds <paramref name="targetKey"/> if collapsed, and scrolls directly to that account's vault group.</summary>
    internal void OpenAccountVaults(string targetKey)
    {
        if ((_settings.CollapsedAccounts ?? []).Contains(targetKey))
            SetAccountCollapsed(targetKey, collapsed: false);
        _scrollToAccountKey = targetKey;
        ShowPage(Page.Vaults);
    }

    /// <summary>The right-hand content ScrollViewer (exposed for scroll-to-account verification tests).</summary>
    internal ScrollViewer ContentScrollViewer => _scroll;

    /// <summary>Scrolls the vaults page vertically to the account group <see cref="Border"/> tagged with <paramref name="accountKey"/>.</summary>
    internal bool ScrollToAccountGroup(string accountKey)
    {
        _scroll.UpdateLayout();
        _content.UpdateLayout();
        var group = LogicalDescendants(_content).OfType<Border>().FirstOrDefault(border => border.Tag is string key && key == accountKey);
        if (group is null) return false;
        try
        {
            var top = group.TranslatePoint(new Point(0, 0), _content).Y;
            _scroll.ScrollToVerticalOffset(Math.Clamp(top, 0, _scroll.ScrollableHeight));
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>How deep a page is: the pages of the menu, then "既存の保管庫を取り込み", then the form for a new vault.</summary>
    private static int Depth(Page page) => page switch { Page.AddVault => 1, Page.CreateVault => 2, _ => 0 };

    /// <summary>The page's title (and the line under it): stays where it is while the page changes.</summary>
    private readonly HashSet<UIElement> _still = [];

    /// <summary>
    /// The new page comes in: the title stays in place and only fades over; going further in, the rest slides in from
    /// the right, and coming back out from the left; another page of the menu only fades in (nothing moves).
    /// </summary>
    private void Enter(Page from, Page to)
    {
        if (from == to || !SystemParameters.ClientAreaAnimation) return;
        var deeper = Depth(to) - Depth(from);
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var fade = new Duration(TimeSpan.FromMilliseconds(deeper == 0 ? 120 : 180));
        var slide = new Duration(TimeSpan.FromMilliseconds(240));
        foreach (UIElement child in _content.Children)
        {
            // From hidden to the element's own opacity (some lines are drawn lighter on purpose).
            child.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation { From = 0, Duration = fade });
            if (deeper == 0 || _still.Contains(child)) continue;
            var transform = new TranslateTransform();
            child.RenderTransform = transform;
            transform.BeginAnimation(TranslateTransform.XProperty, new System.Windows.Media.Animation.DoubleAnimation(deeper > 0 ? 32 : -32, 0, slide) { EasingFunction = ease });
        }
    }

    private readonly Stack<Page> _back = new();
    private readonly Stack<Page> _forward = new();

    /// <summary>Back or forward through the pages seen, as in a browser.</summary>
    private void GoBack(bool forward)
    {
        var (from, to) = forward ? (_back, _forward) : (_forward, _back);
        if (to.Count == 0) return;
        from.Push(_page);
        ShowPage(to.Pop(), remember: false);
    }

    /// <summary>
    /// Starting at sign-in read again after the window came to the front (it may have been switched in Windows' startup
    /// apps meanwhile). Nothing is built again while a mouse button is down (the click that activated the window ends on
    /// the element it pressed: the page built again under it lost that first click before), nor while a list is open or
    /// something is typed; and "全般" is built again only when what Windows says differs from what it shows.
    /// </summary>
    private void FollowStartupChangedInWindows()
    {
        if (_followingStartup) return;
        _followingStartup = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
        {
            try
            {
                while (System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed
                       || System.Windows.Input.Mouse.RightButton == System.Windows.Input.MouseButtonState.Pressed)
                    await Task.Delay(50);
                if (!IsVisible || _page != Page.General) return;
                Windows.StartupRegistration.Status now;
                try { now = Windows.MsixPackage.IsStorePackage ? await Windows.StartupRegistration.ReadAsync() : Windows.StartupRegistration.Read(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    Console.Error.WriteLine($"Could not read starting at sign-in: {AppLog.Describe(error)}");
                    return;
                }
                if (now == _startupShown || !IsVisible || _page != Page.General) return;
                _startupStatus = now;
                if (IsTyping() || OpenDropDown(System.Windows.Input.Mouse.DirectlyOver as DependencyObject) is not null) return;
                Refresh();
            }
            finally { _followingStartup = false; }
        });
    }

    private bool _followingStartup;

    /// <summary>Starting at sign-in as "全般" shows it now (what <see cref="FollowStartupChangedInWindows"/> compares with).</summary>
    private Windows.StartupRegistration.Status? _startupShown;

    /// <summary>
    /// A page of the menu on the left, as Windows 11 Settings': its icon and name, the current page with a filled
    /// background and an accent bar. A real button (flat): a click from a window in the back works at the first press,
    /// as a key (Tab, Space, Enter) and a screen reader do.
    /// </summary>
    private void NavigationItem(Page page, string glyph, string text)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 16, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        // Like Windows 11 Settings: the current page has a filled background and an accent bar on the left.
        // ("保管庫" stays selected on the pages opened from it: a new vault, bringing one in; "アカウント" has its own)
        var selected = page == _page || page == Page.Vaults && _page is Page.AddVault or Page.CreateVault;
        var selectedFill = (Brush?)TryFindResource("SubtleFillColorSecondaryBrush") ?? new SolidColorBrush(Color.FromArgb(0x0F, 0, 0, 0));
        var hoverFill = (Brush?)TryFindResource("SubtleFillColorTertiaryBrush") ?? new SolidColorBrush(Color.FromArgb(0x0A, 0, 0, 0));
        var grid = new Grid();
        grid.Children.Add(new Border
        {
            Width = 3, Height = 16, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-14, 0, 0, 0),
            Background = (Brush?)TryFindResource("AccentFillColorDefaultBrush") ?? SystemColors.HighlightBrush,
            Visibility = selected ? Visibility.Visible : Visibility.Collapsed
        });
        grid.Children.Add(content);
        var locked = StoreLicense.IsLicensed && IsInitialSetupLocked && page != Page.Vaults;
        var button = new Button
        {
            Content = grid, Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(0, 0, 0, 4), Template = FlatTemplate,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = selected ? selectedFill : Brushes.Transparent,
            IsEnabled = !locked, Opacity = locked ? 0.45 : 1.0
        };
        if (locked)
        {
            ToolTipService.SetShowOnDisabled(button, true);
            button.ToolTip = Loc.T("Google ドライブの接続設定が完了すると操作できます");
        }
        button.MouseEnter += (_, _) => { if (!selected && button.IsEnabled) button.Background = hoverFill; };
        button.MouseLeave += (_, _) => { if (!selected && button.IsEnabled) button.Background = Brushes.Transparent; };
        button.Click += (_, _) => ShowPage(page);
        button.Tag = page;
        System.Windows.Automation.AutomationProperties.SetName(button, text);
        _navigation.Children.Add(button);
    }

    // ---------------------------------------------------------------- building blocks

    /// <summary>
    /// A flat button's look (the page menu's items): its background and padding only, rounded as the theme's controls,
    /// with nothing of the theme's button around it. What it shows under the pointer is set by its owner.
    /// </summary>
    [ThreadStatic] private static ControlTemplate? _flatTemplate;

    internal static ControlTemplate FlatTemplate => _flatTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
          <Border Background="{TemplateBinding Background}" CornerRadius="4" Padding="{TemplateBinding Padding}" SnapsToDevicePixels="True">
            <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="Center"/>
          </Border>
        </ControlTemplate>
        """);

    /// <summary>
    /// Makes <paramref name="element"/> answer a click as a button does: pressed (the mouse captured) and released over
    /// it. It works at the first click on a window in the back too (the element stays the same while the window comes
    /// forward), and a press that leaves it before the release does nothing. A button inside it handles its own click.
    /// </summary>
    internal static void ClickLikeAButton(UIElement element, Action click)
    {
        element.MouseLeftButtonDown += (_, e) =>
        {
            if (e.Handled) return;
            if (element.CaptureMouse()) e.Handled = true;
        };
        element.MouseLeftButtonUp += (_, e) =>
        {
            if (!element.IsMouseCaptured) return;
            element.ReleaseMouseCapture();
            e.Handled = true;
            var at = e.GetPosition(element);
            if (element is FrameworkElement framed && (at.X < 0 || at.Y < 0 || at.X > framed.ActualWidth || at.Y > framed.ActualHeight)) return;
            click();
        };
    }

    private void PageTitle(string title)
    {
        var heading = new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        _content.Children.Add(heading);
        _still.Add(heading);
    }

    private static TextBlock SectionTitle(string text) => new() { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) };

    private static TextBlock Caption(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };

    private static TextBlock Strong(string text, double size = 14) => new() { Text = text, FontWeight = FontWeights.SemiBold, FontSize = size, TextWrapping = TextWrapping.Wrap };

    private Border Card(UIElement child, double bottom = 6) => new()
    {
        Child = child,
        Padding = new Thickness(16, 11, 16, 11),
        Margin = new Thickness(0, 0, 0, bottom),
        CornerRadius = (CornerRadius)(TryFindResource("OverlayCornerRadius") ?? new CornerRadius(8)),
        BorderThickness = new Thickness(1),
        BorderBrush = (Brush?)TryFindResource("CardStrokeColorDefaultBrush") ?? Brushes.Gray,
        Background = (Brush?)TryFindResource("CardBackgroundFillColorDefaultBrush") ?? Brushes.Transparent
    };

    /// <summary>A card that reacts to the pointer and opens something when clicked (a Windows 11 Settings row with ›).</summary>
    private Border Clickable(Border card, Action click)
    {
        var normal = card.Background;
        var hover = (Brush?)TryFindResource("SubtleFillColorSecondaryBrush") ?? new SolidColorBrush(Color.FromArgb(0x0F, 0, 0, 0));
        card.Cursor = System.Windows.Input.Cursors.Hand;
        card.MouseEnter += (_, _) => card.Background = hover;
        card.MouseLeave += (_, _) => card.Background = normal;
        // (pressed and released on the card, as a button: the first click on a window in the back too; a button inside
        // the card handles its own click, so it does not reach here)
        ClickLikeAButton(card, click);
        return card;
    }

    /// <summary>
    /// How far the page scrolls so <paramref name="element"/> (at <paramref name="top"/> … <paramref name="bottom"/> in a
    /// viewport <paramref name="viewport"/> high) is seen whole, keeping its top in sight when it is taller than the
    /// viewport; 0 when it is seen already.
    /// </summary>
    internal static double ScrollToShow(double top, double bottom, double viewport, double margin = 16)
    {
        if (bottom + margin <= viewport) return 0;
        return Math.Max(0, Math.Min(bottom + margin - viewport, top - margin));
    }

    /// <summary>
    /// Scrolls the page (gliding, as the mouse wheel does) so a section just opened is seen: what of it is below the
    /// window's edge comes up, its title staying in sight.
    /// </summary>
    private void GlideIntoView(FrameworkElement element)
    {
        if (!element.IsVisible || !IsInside(element, _content) || _scroll.ViewportHeight <= 0) return;
        double top;
        try { top = element.TransformToAncestor(_scroll).Transform(new Point(0, 0)).Y; }
        catch (InvalidOperationException) { return; }
        var shift = ScrollToShow(top, top + element.ActualHeight, _scroll.ViewportHeight);
        if (shift <= 0) return;
        var target = Math.Clamp(_scroll.VerticalOffset + shift, 0, _scroll.ScrollableHeight);
        if (!SystemParameters.ClientAreaAnimation) { _scroll.ScrollToVerticalOffset(target); return; }
        _scrollTarget = target;
        DetachGlide();
        CompositionTarget.Rendering += GlideScroll;
    }

    /// <summary>A settings row: an icon, what it is and a line about it on the left, its switch or button on the right.</summary>
    private Border SettingRow(string glyph, string title, string description, UIElement control, bool selectable = false)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 18, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        // TextBlocks: as plain content, the "_" of node_modules would be taken for an access key.
        text.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (selectable)
            text.Children.Add(new TextBox
            {
                Text = description, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0),
                FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap, MinHeight = 0
            });
        else if (description.Length > 0) text.Children.Add(Caption(description));
        grid.Children.Add(text);
        if (control is FrameworkElement element)
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            element.Margin = new Thickness(16, 0, 0, 0);
        }
        Grid.SetColumn(control, 2);
        grid.Children.Add(control);
        var card = Card(grid, 4);
        card.Padding = new Thickness(16, 8, 16, 8);
        card.MinHeight = 50;
        return card;
    }

    private static ControlTemplate? _toggleTemplate;
    /// <summary>The language <see cref="_toggleTemplate"/> was made for ("オン" / "オフ" are in it).</summary>
    private static string? _toggleLanguage;

    /// <summary>
    /// Windows 11's on/off switch ("オン" / "オフ" and the switch, at the right of a settings row). WPF's Fluent theme
    /// has the switch's colours but no switch, so it is drawn here with them.
    /// </summary>
    internal static System.Windows.Controls.Primitives.ToggleButton ToggleSwitch(bool on, Action<bool> changed)
    {
        if (_toggleTemplate is null || _toggleLanguage != Loc.EffectiveLanguage)
        {
            _toggleTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(ToggleSwitchXaml
                .Replace("__OFF__", System.Security.SecurityElement.Escape(Loc.T("オフ")))
                .Replace("__ON__", System.Security.SecurityElement.Escape(Loc.T("オン"))));
            _toggleLanguage = Loc.EffectiveLanguage;
        }
        var current = on;
        var updating = false;
        var toggle = new System.Windows.Controls.Primitives.ToggleButton { IsChecked = on, Template = _toggleTemplate, Focusable = true };
        RoutedEventHandler handleCheckedChange = (_, _) =>
        {
            if (updating) return;
            updating = true;
            try
            {
                // The button has turned itself over already (via click, keyboard, programmatic IsChecked, or UIA
                // IToggleProvider.Toggle): it is put back, so it does not show "オン" while a confirmation is still
                // being asked (or when that was canceled or failed). Callers that apply immediately (such as
                // UsbDriveMountToggle) assign toggle.IsChecked inside changed(), which updates current without re-entering.
                var wanted = toggle.IsChecked == true;
                toggle.IsChecked = current;
                changed(wanted);
                current = toggle.IsChecked == true;
            }
            finally
            {
                updating = false;
            }
        };
        toggle.Checked += handleCheckedChange;
        toggle.Unchecked += handleCheckedChange;
        return toggle;
    }

    /// <summary>
    /// Windows 11's small progress ring: an arc turning without end, for whatever takes a moment (connecting, looking
    /// for vaults, checking for updates, a password being checked). It turns from the moment it is made, wherever it is
    /// put (in a button too), and with Windows' animations off as well: it says work is going on, so it never looks
    /// stuck. The turning stops when the ring leaves the window, so the pages built again do not leave clocks running
    /// behind them, and starts again when the ring is back.
    /// </summary>
    /// <param name="strokeResource">The ring's colour (a theme brush's key); the accent colour when null. On an accent
    /// button, "TextOnAccentFillColorPrimaryBrush" (the button's own text colour).</param>
    internal static FrameworkElement Spinner(double size = 14, string? strokeResource = null)
    {
        var thickness = Math.Max(1.5, Math.Round(size / 8, 1));
        var radius = (size - thickness) / 2;
        var center = new Point(size / 2, size / 2);
        // A quarter and a bit of the circle, from the top clockwise.
        const double sweep = 100 * Math.PI / 180;
        var start = new Point(center.X, center.Y - radius);
        var end = new Point(center.X + radius * Math.Sin(sweep), center.Y - radius * Math.Cos(sweep));
        var arc = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        arc.Segments.Add(new ArcSegment(end, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true));
        var geometry = new PathGeometry([arc]);
        geometry.Freeze();
        var track = new System.Windows.Shapes.Ellipse { Width = size - thickness, Height = size - thickness, StrokeThickness = thickness, Opacity = 0.2, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        track.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, strokeResource ?? "TextFillColorSecondaryBrush");
        if (strokeResource is not null) track.Opacity = 0.3;
        var path = new System.Windows.Shapes.Path { Data = geometry, StrokeThickness = thickness, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, strokeResource ?? "AccentFillColorDefaultBrush");
        var rotation = new RotateTransform();
        var ring = new Grid { Width = size, Height = size, RenderTransform = rotation, RenderTransformOrigin = new Point(0.5, 0.5), IsHitTestVisible = false, SnapsToDevicePixels = false };
        ring.Children.Add(track);
        ring.Children.Add(path);
        System.Windows.Automation.AutomationProperties.SetName(ring, Loc.T("処理中"));
        void Turn()
        {
            if (rotation.HasAnimatedProperties) return;
            rotation.BeginAnimation(RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(0.9))) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        }
        Turn();
        ring.Loaded += (_, _) => Turn();
        ring.IsVisibleChanged += (_, e) => { if (e.NewValue is true) Turn(); };
        ring.Unloaded += (_, _) => rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        return ring;
    }

    /// <summary>A line about something in progress, with the <see cref="Spinner"/> before it (the words wrap beside it).</summary>
    internal static Grid Working(string text, double size = 14, double fontSize = 12)
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var spinner = Spinner(size);
        spinner.Margin = new Thickness(0, Math.Max(0, (fontSize * 1.33 - size) / 2), 8, 0);
        spinner.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(spinner);
        var words = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = fontSize, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(words, 1);
        row.Children.Add(words);
        return row;
    }

    private const string ToggleSwitchXaml = """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ToggleButton">
          <StackPanel Orientation="Horizontal" Background="Transparent">
            <TextBlock x:Name="Label" Text="__OFF__" VerticalAlignment="Center" Margin="0,0,12,0" MinWidth="28" TextAlignment="Right"/>
            <Grid Width="40" Height="20">
              <Border x:Name="Track" CornerRadius="10" BorderThickness="1"
                      Background="{DynamicResource ToggleSwitchFillOff}" BorderBrush="{DynamicResource ToggleSwitchStrokeOff}"/>
              <Ellipse x:Name="Knob" Width="12" Height="12" HorizontalAlignment="Left" Margin="4,0,0,0"
                       Fill="{DynamicResource ToggleSwitchKnobFillOff}"/>
            </Grid>
          </StackPanel>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Track" Property="Background" Value="{DynamicResource ToggleSwitchFillOffPointerOver}"/>
              <Setter TargetName="Knob" Property="Width" Value="14"/>
              <Setter TargetName="Knob" Property="Height" Value="14"/>
              <Setter TargetName="Knob" Property="Margin" Value="3,0,0,0"/>
            </Trigger>
            <Trigger Property="IsChecked" Value="True">
              <Setter TargetName="Label" Property="Text" Value="__ON__"/>
              <Setter TargetName="Track" Property="Background" Value="{DynamicResource ToggleSwitchFillOn}"/>
              <Setter TargetName="Track" Property="BorderBrush" Value="{DynamicResource ToggleSwitchStrokeOn}"/>
              <Setter TargetName="Knob" Property="Fill" Value="{DynamicResource ToggleSwitchKnobFillOn}"/>
              <Setter TargetName="Knob" Property="HorizontalAlignment" Value="Right"/>
              <Setter TargetName="Knob" Property="Margin" Value="0,0,4,0"/>
            </Trigger>
            <MultiTrigger>
              <MultiTrigger.Conditions>
                <Condition Property="IsChecked" Value="True"/>
                <Condition Property="IsMouseOver" Value="True"/>
              </MultiTrigger.Conditions>
              <Setter TargetName="Track" Property="Background" Value="{DynamicResource ToggleSwitchFillOnPointerOver}"/>
              <Setter TargetName="Knob" Property="Margin" Value="0,0,3,0"/>
            </MultiTrigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter Property="Opacity" Value="0.5"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """;

    private static readonly Geometry GitHubMarkGeometry = ParseFrozenGeometry(
        "M8 0c4.42 0 8 3.58 8 8a8.013 8.013 0 0 1-5.45 7.59c-.4.08-.55-.17-.55-.38 0-.27.01-1.13.01-2.2 0-.75-.25-1.23-.54-1.48 1.78-.2 3.65-.88 3.65-3.95 0-.88-.31-1.59-.82-2.15.08-.2.36-1.02-.08-2.12 0 0-.67-.22-2.2.82-.64-.18-1.32-.27-2-.27-.68 0-1.36.09-2 .27-1.53-1.03-2.2-.82-2.2-.82-.44 1.1-.16 1.92-.08 2.12-.51.56-.82 1.28-.82 2.15 0 3.06 1.86 3.75 3.64 3.95-.23.2-.44.55-.51 1.07-.46.21-1.61.55-2.33-.66-.15-.24-.6-.83-1.23-.82-.67.01-.27.38.01.53.34.19.73.9.82 1.13.16.45.68 1.31 2.69.94 0 .67.01 1.3.01 1.49 0 .21-.15.45-.55.38A8.013 8.013 0 0 1 0 8c0-4.42 3.58-8 8-8Z");

    private static Geometry ParseFrozenGeometry(string data)
    {
        var geometry = Geometry.Parse(data);
        if (geometry.CanFreeze) geometry.Freeze();
        return geometry;
    }

    /// <summary>Official GitHub Invertocat mark (Primer Octicons mark-github-16) following the button's foreground color.</summary>
    internal static System.Windows.Shapes.Path GitHubMarkIcon()
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = GitHubMarkGeometry,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        BindingOperations.SetBinding(path, System.Windows.Shapes.Shape.FillProperty, new Binding
        {
            Path = new PropertyPath(TextElement.ForegroundProperty),
            RelativeSource = RelativeSource.Self
        });
        return path;
    }

    private Button ActionButton(string text, Action click, bool accent = false, string? glyph = null, UIElement? icon = null)
    {
        object content = text;
        if (icon is not null || glyph is not null)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(icon ?? new TextBlock { Text = glyph, FontFamily = IconFont, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            content = panel;
        }
        var button = new Button { Content = content, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        if (accent && TryFindResource("AccentButtonStyle") is Style style) button.Style = style;
        if (icon is not null || glyph is not null) System.Windows.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>
    /// A button whose work takes a while (it waits for Google, or for a key to be derived): it is greyed out until that
    /// is over, so a double-click or an impatient second click does not start it twice.
    /// </summary>
    private Button ActionButton(string text, Func<Task> click, bool accent = false, string? glyph = null, UIElement? icon = null)
    {
        Button? button = null;
        var running = false;
        button = ActionButton(text, (Action)(async () =>
        {
            if (running) return;
            running = true;
            button!.IsEnabled = false;
            try { await click(); }
            catch (Exception error) { TellUnexpected(error); }
            finally
            {
                running = false;
                button.IsEnabled = true;
            }
        }), accent, glyph, icon);
        return button;
    }

    /// <summary>
    /// What an error the work of a button or menu item did not expect does (its handler is an async void, neon H-12):
    /// written to the log by its kind (never its message, which may quote a name of a vault's file) and told in a
    /// dialog, instead of reaching WPF's handler for unhandled errors with the page half done. A cancellation is only
    /// written down. The page is built again after.
    /// </summary>
    internal void TellUnexpected(Exception error)
    {
        Console.Error.WriteLine($"A button's work failed: {AppLog.Describe(error)}");
        if (error is OperationCanceledException) return;
        try { Dialogs.Message(DialogOwner, Loc.T("PlainDrive でエラーが発生しました"), error.Message); }
        catch (InvalidOperationException) { }
        if (IsVisible) Refresh();
    }

    /// <summary>
    /// How light a control that cannot be used now is drawn: once, and only this (clearly greyed out, yet its outline and
    /// its words read easily in the light and the dark look).
    /// </summary>
    internal const double DisabledOpacity = 0.6;

    /// <summary>
    /// Whether a button, switch or menu item can be used now. One that cannot is drawn greyed out and, when the pointer
    /// rests on it, says why (<paramref name="disabledReason"/>): WPF shows no tooltip on a disabled control unless asked
    /// to, so a greyed-out control never leaves the user guessing. <paramref name="enabledTooltip"/> is the tooltip while
    /// it can be used (none when null). The message opens centred above the control (<see cref="HoverTips"/>).
    /// <para>
    /// It is dimmed once: the Fluent theme's own disabled text (already faint) gives way to the normal text colour, and
    /// the whole control is drawn at <see cref="DisabledOpacity"/>. (Dimmed twice, a button's words nearly vanished in the
    /// dark look. A <see cref="ComboBox"/> already dims its own foreground and border in the Fluent template, so it stays
    /// at full opacity to avoid double-dimming.)
    /// </para>
    /// </summary>
    internal static T ConfigureEnabled<T>(T element, bool enabled, string? disabledReason, string? enabledTooltip = null) where T : FrameworkElement
    {
        element.IsEnabled = enabled;
        // (a local value: Fluent's ComboBox template natively dims disabled foreground/border, so keep its opacity at 1.0)
        element.Opacity = enabled || element is ComboBox ? 1.0 : DisabledOpacity;
        if (element is Control control and (Button or MenuItem))
        {
            if (enabled) control.ClearValue(Control.ForegroundProperty);
            else control.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        }
        ToolTipService.SetShowOnDisabled(element, true);
        ToolTipService.SetInitialShowDelay(element, 250);
        if (element is not MenuItem) ToolTipService.SetPlacement(element, System.Windows.Controls.Primitives.PlacementMode.Top);
        element.ToolTip = enabled ? enabledTooltip : disabledReason;
        return element;
    }

    private bool _locking;

    /// <summary>
    /// "すべての保管庫をロックする" (at the top of "保管庫", for every account's vaults, and in the notification area's menu):
    /// blocks if any unlocked vault has active transfers or open files in another app; otherwise locks all unlocked vaults
    /// immediately in 1 click without a confirmation popup (keeping auto-unlock keys intact).
    /// </summary>
    public async Task<bool> ConfirmAndLockAllAsync(Window? owner)
    {
        if (_locking) return false;
        _locking = true;
        try
        {
            if (!StoreLicense.IsLicensed)
            {
                PromptLicenseUpgradeDialog(owner, demoReadOnly: true);
                return false;
            }
            var unlocked = AppSettings.Load().Vaults.Where(NativeUnlock.IsConnected).ToList();
            if (unlocked.Count == 0) return false;
            if (unlocked.FirstOrDefault(vault => IsVaultBusyWithTransfers(vault.Id, includePendingVirtualUsbSaves: false)) is { } busy)
            {
                Dialogs.Message(owner, Loc.T("転送中のため切断できません"),
                    Loc.F("「{0}」でファイルの転送を実行中です。すべての転送が完了または中止されてから切断してください。", busy.Name));
                return false;
            }
            if (await Task.Run(() => Windows.VaultFilesInUse.FindInAnyVault(unlocked)) is var (blockedVault, open))
            {
                Dialogs.Message(owner, Loc.T("ファイルが使用中のため切断できません"), Windows.VaultFilesInUse.LockBlockedMessage(open, blockedVault.Name));
                return false;
            }
            var currentUnlocked = AppSettings.Load().Vaults.Where(NativeUnlock.IsConnected).ToList();
            if (currentUnlocked.FirstOrDefault(vault => IsVaultBusyWithTransfers(vault.Id, includePendingVirtualUsbSaves: false)) is { } busyNow)
            {
                Dialogs.Message(owner, Loc.T("転送中のため切断できません"),
                    Loc.F("「{0}」でファイルの転送を実行中です。すべての転送が完了または中止されてから切断してください。", busyNow.Name));
                return false;
            }
            AnimateLockChange(null, () => NativeUnlock.DisconnectAll(AppSettings.Load().Vaults));
            return true;
        }
        finally
        {
            _locking = false;
        }
    }

    /// <summary>Fire-and-forget entry point for UI buttons and tray menu items.</summary>
    public void ConfirmAndLockAll(Window? owner) => _ = ConfirmAndLockAllAsync(owner);

    /// <summary>Whether "すべての保管庫をロックする" is enabled: strictly when at least one vault is unlocked.</summary>
    public static bool AnyToLock(IEnumerable<VaultProfile> vaults) => vaults.Any(NativeUnlock.IsUnlocked);

    // ---------------------------------------------------------------- locking and unlocking, seen

    /// <summary>How long the padlock and the state's line of a vault just locked or unlocked take to settle in (the card itself does not move).</summary>
    internal static readonly TimeSpan SettleIn = TimeSpan.FromMilliseconds(120);

    /// <summary>The vaults whose state just changed (null: every vault), and when, for <see cref="SettleChangedState"/>.</summary>
    private (string? Vault, DateTime Started)? _stateChanged;

    /// <summary>The vaults' cards on the page (their Tag is the vault's id), of one vault or of all (<paramref name="vaultId"/> null).</summary>
    private IEnumerable<FrameworkElement> VaultCards(string? vaultId) =>
        LogicalDescendants(_content).OfType<Border>().Where(card => card.Tag is string id && (vaultId is null || id == vaultId));

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var inner in LogicalDescendants(child)) yield return inner;
        }
    }

    /// <summary>
    /// Locks (or otherwise changes) a vault (every vault, for <paramref name="vaultId"/> null): <paramref name="change"/>
    /// runs and the page is built again at once. The card stays where it is, as large and as bright (it never sinks or
    /// dims); only its padlock and state's line settle into the new state (<see cref="SettleChangedState"/>).
    /// </summary>
    internal void AnimateLockChange(string? vaultId, Action change)
    {
        change();
        AnimateUnlocked(vaultId);
    }

    /// <summary>A vault was unlocked or locked (<paramref name="vaultId"/>; null: every vault): the page shows its new state.</summary>
    internal void AnimateUnlocked(string? vaultId)
    {
        _stateChanged = SystemParameters.ClientAreaAnimation ? (vaultId, DateTime.UtcNow) : null;
        Refresh();
    }

    /// <summary>
    /// The padlock and the state's line of <see cref="_stateChanged"/>'s cards come in lightly (from faint to full, in
    /// <see cref="SettleIn"/>), so the change is seen; the card around them stays as it is.
    /// </summary>
    private void SettleChangedState()
    {
        if (_stateChanged is not { } changed) return;
        var elapsed = DateTime.UtcNow - changed.Started;
        if (elapsed >= SettleIn || !SystemParameters.ClientAreaAnimation) { _stateChanged = null; return; }
        var remaining = new Duration(SettleIn - elapsed);
        var from = 0.35 + 0.65 * (elapsed / SettleIn);
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        foreach (var card in VaultCards(changed.Vault))
            foreach (var state in LogicalDescendants(card).OfType<FrameworkElement>().Where(element => element.Tag is LockMark))
                state.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(from, 1, remaining) { EasingFunction = ease });
    }

    /// <summary>The Tag of a vault's state line (its padlock and words), which settles in when the vault is locked or unlocked.</summary>
    internal sealed class LockMark;

    /// <summary>Why "すべてのドライブを切断" is greyed out (no drive is currently connected).</summary>
    public static string NothingToLock => Loc.T("現在、接続中のドライブはありません");

    private static StackPanel Row(params UIElement[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    private static UIElement Hyperlink(string text, string url)
    {
        var link = new Hyperlink(new Run(text));
        link.Click += (_, _) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return new TextBlock(link) { Margin = new Thickness(0, 8, 0, 0) };
    }

    private static void OpenFolder(string folder)
    {
        try { Process.Start(Windows.SystemPrograms.Explorer(folder)); }
        catch (Exception error) { Console.Error.WriteLine($"Could not open a folder: {AppLog.Describe(error)}"); }
    }

    private static string Normalize(string folder)
    {
        try { return Path.GetFullPath(folder).TrimEnd('\\'); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException) { return folder; }
    }

    /// <summary>
    /// What a dialog is opened over: the Google setup wizard or a vault's settings window while open,
    /// else this window when it is shown (none when it is hidden: the dialog is centred on the screen).
    /// </summary>
    private Window? DialogOwner =>
        _activeSetupWizardDialog is { IsVisible: true } wizard ? wizard :
        _addVaultWindow is { IsVisible: true } addVault ? addVault :
        _vaultSettingsWindow is { IsVisible: true } settings ? settings :
        IsVisible ? this : null;

    /// <summary>Suppresses the first-open unconnected Google setup wizard popup during automated UI tests.</summary>
    internal static readonly AsyncLocal<bool> SuppressAutoSetupPopupForTesting = new();

    /// <summary>Allows unit tests using Dialogs.ShowForTesting to exercise the standalone setup wizard close prompt.</summary>
    internal static readonly AsyncLocal<bool> EnableStandaloneClosePromptForTesting = new();

    private bool _setupWizardAutoShown;
    private bool _demoSetupDeferred;
    private bool _setupWizardOpen;
    private Window? _activeSetupWizardDialog;

    private bool IsInitialSetupLocked =>
        !Google.GoogleAuth.HasClient &&
        Google.GoogleAccounts.Current.Sessions.Count == 0 &&
        !Google.GoogleAccounts.Current.AnyUnread &&
        _settings.Vaults.Count == 0;

    internal bool NeedsInitialSetupFirst =>
        !SuppressAutoSetupPopupForTesting.Value &&
        Dialogs.ShowForTesting is null &&
        !(_demoSetupDeferred && !StoreLicense.IsLicensed) &&
        IsInitialSetupLocked;

    internal void ShowInitialSetupOrMainWindow()
    {
        if (_setupWizardOpen && _activeSetupWizardDialog is { IsVisible: true } existingWizard)
        {
            ComeToFront(existingWizard);
            return;
        }
        if (!IsVisible && NeedsInitialSetupFirst)
        {
            var triggerPurchase = false;
            ShowGoogleSetupWizardDialog(standaloneFirstWindow: true, onPurchaseRequested: () => triggerPurchase = true);
            if (!IsInitialSetupLocked || (_demoSetupDeferred && !StoreLicense.IsLicensed))
            {
                ShowAndActivate();
                if (triggerPurchase) _ = PurchaseLicenseAsync();
            }
            return;
        }
        ShowAndActivate();
    }

    private bool ShouldAutoShowGoogleSetupWizard()
    {
        if (SuppressAutoSetupPopupForTesting.Value) return false;
        if (_demoSetupDeferred && !StoreLicense.IsLicensed) return false;
        if (_setupWizardAutoShown || _setupWizardOpen || _signingIn || _pickingJson || _verifyingClient) return false;
        if (!IsVisible || !ShowActivated || !ShowInTaskbar) return false;
        if (PresentationSource.FromVisual(this) is null) return false;
        var registry = Google.GoogleAccounts.Current;
        return !Google.GoogleAuth.HasClient && registry.Sessions.Count == 0 && !registry.AnyUnread;
    }

    private void ScheduleAutoGoogleSetupWizard()
    {
        if (!ShouldAutoShowGoogleSetupWizard()) return;
        _setupWizardAutoShown = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (SuppressAutoSetupPopupForTesting.Value
                || (_demoSetupDeferred && !StoreLicense.IsLicensed)
                || !IsVisible || !ShowActivated || !ShowInTaskbar || PresentationSource.FromVisual(this) is null
                || _setupWizardOpen || _signingIn || _pickingJson || _verifyingClient)
            {
                _setupWizardAutoShown = false;
                return;
            }
            var registry = Google.GoogleAccounts.Current;
            if (Google.GoogleAuth.HasClient || registry.Sessions.Count > 0 || registry.AnyUnread)
            {
                _setupWizardAutoShown = false;
                return;
            }
            ShowGoogleSetupWizardDialog();
        });
    }

    // ---------------------------------------------------------------- CryptDrive's explorer and the transfers

    /// <summary>
    /// CryptDrive's explorer windows (each with tabs), in the order they were last active (the last one last); empty while
    /// none is open.
    /// </summary>
    private readonly List<Explorer.VaultExplorerWindow> _explorers = [];
    /// <summary>
    /// What every open explorer gets from this window (shared by all of them: the settings' changes are told to each
    /// through it); null while none is open.
    /// </summary>
    private Explorer.ExplorerHost? _explorerHost;

    /// <summary>The explorer windows open now (the last active one last).</summary>
    internal IReadOnlyList<Explorer.VaultExplorerWindow> ExplorerWindows => _explorers;

    /// <summary>How far a new explorer window is set from the one before it (down and to the right), as File Explorer does.</summary>
    internal const double ExplorerCascade = 24;

    /// <summary>
    /// Opens CryptDrive's explorer on a vault (the first one when none is named). Normally the explorer open already (the
    /// one used last) comes forward with that vault in a tab; with <paramref name="newWindow"/> (the explorer's "新しいウィンドウで開く"),
    /// or when none is open, a window of its own opens, set a little down and to the right of the one before it (inside the
    /// screen's work area). Works whether or not the vault is shown in Windows Explorer.
    /// </summary>
    /// <param name="selectItemPath">An item of <paramref name="path"/> to select and scroll into sight (the notification area's 📁 "ファイルの場所を開く").</param>
    /// <summary>
    /// Set when a plain <c>explore</c> launch opened the Demo Explorer while the initial background online license check
    /// was still pending; cleared if the user closes the Demo Explorer before licensing resolves.
    /// </summary>
    internal bool UpgradeDemoExplorerOnInitialLicense { get; set; }

    private static void CloseOwnedWindows(Window owner)
    {
        foreach (var owned in owner.OwnedWindows.Cast<Window>().ToArray())
        {
            CloseOwnedWindows(owned);
            try { owned.Close(); } catch (InvalidOperationException) { }
        }
    }

    private bool _closingDemoExplorers;

    internal bool CloseDemoExplorers()
    {
        var demos = _explorers.Where(window => window.ShowsVault(DemoVault.VaultId)).ToArray();
        foreach (var explorer in demos)
        {
            var prev = _closingDemoExplorers;
            _closingDemoExplorers = true;
            try { CloseOwnedWindows(explorer); }
            finally { _closingDemoExplorers = prev; }
            try { explorer.Close(); } catch (InvalidOperationException) { }
        }
        return demos.Length > 0;
    }

    /// <summary>
    /// Brings the most recently used PlainDrive Explorer window to the foreground without disturbing its current folder
    /// or tabs; opens a new Explorer window on <paramref name="defaultVaultId"/> when none is open.
    /// </summary>
    internal void OpenOrActivateExplorer(string? defaultVaultId)
    {
        if (_explorers.LastOrDefault() is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            if (ShowExplorerForTesting is null) ComeToFront(existing);
            else ExplorerActivated(existing);
            return;
        }
        OpenExplorer(defaultVaultId);
    }

    public void OpenExplorer(string? vaultId, string path = "", bool newWindow = false, string? selectItemPath = null)
    {
        if (!StoreLicense.IsLicensed && vaultId != DemoVault.VaultId)
        {
            Show(Page.Vaults);
            return;
        }
        _settings = AppSettings.Load();
        var window = newWindow ? null : _explorers.LastOrDefault();
        if (window is null)
        {
            var previous = _explorers.LastOrDefault();
            window = new Explorer.VaultExplorerWindow(ExplorerHostForWindows(), vaultId, path, selectItemPath);
            Track(window);
            if (previous is not null) CascadeFrom(window, previous);
            if (ShowExplorerForTesting is { } show) show(window);
            else window.Show();
        }
        else
        {
            window.OpenLocation(vaultId, path, selectItemPath);
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        }
        if (ShowExplorerForTesting is null) ComeToFront(window);
        else ExplorerActivated(window);
    }

    /// <summary>
    /// Opens a vault's file in Windows' program for it, as CryptDrive's explorer does: from the vault's Windows Explorer
    /// folder (its placeholder made first when Windows Explorer has not shown its folder yet; Windows fetches the data as
    /// the program reads it). When the vault is not shown in Windows Explorer, CryptDrive's explorer opens on its folder
    /// with the file selected (opening it there makes a read-only copy).
    /// </summary>
    public async Task OpenVaultFileAsync(string vaultId, string path)
    {
        if (!StoreLicense.IsLicensed) { Show(Page.Vaults); return; }
        _settings = AppSettings.Load();
        var folder = ActivityLog.ParentOf(path);
        var matchedVault = _settings.Vaults.FirstOrDefault(v => v.Id == vaultId);
        if (matchedVault is not null && NativeUnlock.HasKeyInMemory(matchedVault.Id)
            && Explorer.VaultExplorerWindow.TryResolveMountedUsbFilePath(matchedVault, path) is { } usbFile)
        {
            var epoch = NativeUnlock.Epoch(matchedVault.Id);
            if (await Task.Run(() => File.Exists(usbFile)))
            {
                if (!NativeUnlock.HasKeyInMemory(matchedVault.Id) || NativeUnlock.Epoch(matchedVault.Id) != epoch) return;
                try
                {
                    if (Vault.DriveNameCodec.IsInternetShortcutPath(path) || Vault.DriveNameCodec.IsInternetShortcutPath(usbFile))
                    {
                        await OpenSafeInternetShortcutFileAsync(matchedVault.Id, epoch,
                            Vault.DriveNameCodec.HasAlternateDataStream(path) ? path : usbFile);
                        return;
                    }
                    (StartFileForTesting ?? (place => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(place) { UseShellExecute = true })))(usbFile);
                    return;
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    Dialogs.Message(null, Loc.T("開けませんでした"), error.Message);
                    return;
                }
            }
        }
        if (matchedVault is { ExplorerSync: true, SyncFolder.Length: > 0 } vault
            && _providerFor(vault.Id) is { } provider && Directory.Exists(vault.SyncFolder)
            && NativeUnlock.HasKeyInMemory(vault.Id))
        {
            var epoch = NativeUnlock.Epoch(vault.Id);
            var places = await Explorer.VaultExplorerWindow.ExplorerPlacesAsync(vault.SyncFolder, folder, [path], provider.RefreshDirectoryAsync);
            if (!NativeUnlock.HasKeyInMemory(vault.Id) || NativeUnlock.Epoch(vault.Id) != epoch) return;
            if (places is [var file] && File.Exists(file))
            {
                try
                {
                    // P1-11(e): CryptDrive.exe connects to SyncRoots with CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION,
                    // so calling ShellExecute directly on an unhydrated placeholder fails with ERROR_CLOUD_FILE_ACCESS_DENIED.
                    // Explicitly hydrate online-only placeholders before launching the file.
                    if (Explorer.ExplorerRow.ReadLocalState(file, isDirectory: false) == Explorer.LocalState.OnlineOnly)
                    {
                        var fileName = Path.GetFileName(file);
                        var fileSize = new FileInfo(file).Length;
                        var hydrateJob = new TransferJob(Loc.F("{0} をダウンロード", fileName), folder, async (job, token) =>
                        {
                            var total = Math.Max(1, fileSize);
                            var estimate = new TransferEstimate();
                            var clock = Stopwatch.StartNew();
                            var pausedAtStart = job.PausedTime;
                            var seenResumes = job.ResumeCount;
                            var lastReport = DateTime.MinValue;
                            var doing = Loc.T("ダウンロード中");
                            void ReportProgress(long done, long knownTotal, bool force = false)
                            {
                                var now = DateTime.UtcNow;
                                if (!force && now - lastReport < TimeSpan.FromMilliseconds(200)) return;
                                lastReport = now;
                                var activeElapsed = clock.Elapsed - (job.PausedTime - pausedAtStart);
                                if (job.ResumeCount != seenResumes)
                                {
                                    seenResumes = job.ResumeCount;
                                    estimate.ResetWindow(activeElapsed, done);
                                }
                                else
                                {
                                    estimate.Sample(activeElapsed, done);
                                }
                                var effectiveTotal = Math.Max(1, Math.Max(knownTotal, done));
                                _queue.Report(job, new TransferProgress(fileName, done, effectiveTotal, estimate.BytesPerSecond, estimate.Remaining(effectiveTotal - done), 0, 1), doing);
                            }
                            ReportProgress(0, total, force: true);
                            await provider.HydrateWithProgressAsync(file, job, (done, knownTotal) => ReportProgress(done, knownTotal), token).ConfigureAwait(false);
                            _queue.Report(job, 100, Loc.T("ダウンロードしました"));
                        }, vault.Id)
                        {
                            Kind = TransferKind.Download,
                            Queued = false,
                            HasOpenWhenDoneOption = true,
                            OpenWhenDone = true,
                            NotifiedTitle = Loc.F("{0} をダウンロード", TransferQueue.ItemCount(1)),
                            IconName = fileName,
                            IconIsDirectory = false
                        };
                        _queue.Enqueue(hydrateJob);
                        ShowInTransferWindow(hydrateJob, new TransferPlaces(
                            folder.Length > 0 ? $"{vault.Name} / {folder.Replace('/', '\\')}" : vault.Name,
                            Path.GetDirectoryName(file)!));
                        UpdateActivity();
                        await hydrateJob.Finished;
                        if (hydrateJob.State != TransferState.Completed || !hydrateJob.OpenWhenDone) return;
                    }
                    if (!NativeUnlock.HasKeyInMemory(vault.Id) || NativeUnlock.Epoch(vault.Id) != epoch) return;
                    if (Vault.DriveNameCodec.IsInternetShortcutPath(path) || Vault.DriveNameCodec.IsInternetShortcutPath(file))
                    {
                        await OpenSafeInternetShortcutFileAsync(vault.Id, epoch,
                            Vault.DriveNameCodec.HasAlternateDataStream(path) ? path : file);
                        return;
                    }
                    (StartFileForTesting ?? (place => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(place) { UseShellExecute = true })))(file);
                    return;
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    Dialogs.Message(null, Loc.T("開けませんでした"), error.Message);
                    return;
                }
            }
        }
        OpenExplorer(vaultId, folder, selectItemPath: path);
    }

    internal async Task OpenSafeInternetShortcutFileAsync(string vaultId, long expectedEpoch, string localFilePath)
    {
        string? httpsUrl = null;
        if (!Vault.DriveNameCodec.HasAlternateDataStream(localFilePath))
        {
            httpsUrl = await Task.Run(() =>
            {
                using var stream = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                const int maxBytes = 8192;
                var buffer = new byte[maxBytes + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = stream.Read(buffer, total, buffer.Length - total);
                    if (read == 0) break;
                    total += read;
                }
                if (total is <= 0 or > maxBytes) return null;
                return Vault.DriveNameCodec.TryParseInternetShortcutHttpsUrl(buffer.AsSpan(0, total));
            });
        }

        if (!NativeUnlock.HasKeyInMemory(vaultId) || NativeUnlock.Epoch(vaultId) != expectedEpoch) return;

        if (httpsUrl is not null)
        {
            if (OpenBrowserForTesting.Value is { } testOpen) testOpen(httpsUrl);
            else if (StartFileForTesting is { } testStart) testStart(httpsUrl);
            else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(httpsUrl) { UseShellExecute = true });
        }
        else
        {
            Dialogs.Message(null, Loc.T("ショートカットを開けませんでした"),
                Loc.T("安全のため、https:// 以外のインターネットショートカット（.url）は開けません。"));
        }
    }

    /// <summary>The tests' stand-in for starting a file in its program (null in the app).</summary>
    internal Action<string>? StartFileForTesting { get; set; }

    /// <summary>
    /// The tests' stand-in for showing a new explorer window (nothing is shown on screen; activating it is
    /// <see cref="ExplorerActivated"/>); null in the app.
    /// </summary>
    internal Action<Explorer.VaultExplorerWindow>? ShowExplorerForTesting { get; set; }

    /// <summary>The host the open explorer windows share (null while none is open), for the tests.</summary>
    internal Explorer.ExplorerHost? ExplorerHostForTesting => _explorerHost;

    /// <summary>The host the explorer windows share (made with the first of them, forgotten when the last one closes).</summary>
    private Explorer.ExplorerHost ExplorerHostForWindows() => _explorerHost ??= new Explorer.ExplorerHost
    {
        Queue = _queue,
        ShowTransfer = (job, places) => { ShowInTransferWindow(job, places); UpdateActivity(); },
        ProviderFor = _providerFor,
        OpenSettings = id =>
        {
            if (!StoreLicense.IsLicensed) { Show(Page.Vaults); return; }
            if (id is not null) Show(Page.Vaults, id);
            else Show(Google.GoogleAccount.IsSignedIn ? Page.Vaults : Page.Account);
        },
        // "新しいウィンドウで開く" (Ctrl+N): a window of its own, cascaded from the one before it and tracked like the others.
        OpenNewWindow = location => OpenExplorer(location.FsId.Length > 0 ? location.FsId : null, location.Path, newWindow: true),
        RequestUpgrade = owner => PromptLicenseUpgradeDialog(owner, demoReadOnly: true),
        RenameVault = (owner, id) =>
        {
            if (id == DemoVault.VaultId)
            {
                PromptLicenseUpgradeDialog(owner, demoReadOnly: true);
                return Task.CompletedTask;
            }
            return RenameVaultFromExplorerAsync(owner, id);
        }
    };

    /// <summary>
    /// Keeps an explorer window on the list while it is open: activated, it becomes the one a plain "開く" goes to; closed,
    /// it leaves the list (and the shared host is let go with the last one).
    /// </summary>
    private void Track(Explorer.VaultExplorerWindow window)
    {
        _explorers.Add(window);
        window.Activated += (_, _) => ExplorerActivated(window);
        window.Closed += (_, _) =>
        {
            _explorers.Remove(window);
            if (_explorers.Count == 0) _explorerHost = null;
            if (!StoreLicense.IsLicensed && !_explorers.Any(w => w.ShowsVault(DemoVault.VaultId)))
                UpgradeDemoExplorerOnInitialLicense = false;
        };
    }

    /// <summary>An explorer window was activated: it is the one a plain "開く" goes to now (the last on the list).</summary>
    internal void ExplorerActivated(Explorer.VaultExplorerWindow window)
    {
        if (!_explorers.Remove(window)) return;
        _explorers.Add(window);
    }

    /// <summary>
    /// Places a new explorer window <see cref="ExplorerCascade"/> down and to the right of <paramref name="previous"/>,
    /// kept inside the work area of the screen <paramref name="previous"/> is on (back to its top left corner when it
    /// would go past the bottom or the right).
    /// </summary>
    private static void CascadeFrom(Window window, Window previous)
    {
        var before = previous.WindowState == WindowState.Normal ? new Rect(previous.Left, previous.Top, previous.ActualWidth, previous.ActualHeight) : previous.RestoreBounds;
        if (before.IsEmpty || double.IsNaN(before.Left) || double.IsNaN(before.Top)) return;
        var width = before.Width > 0 ? before.Width : Explorer.VaultExplorerWindow.DefaultWidth;
        var height = before.Height > 0 ? before.Height : Explorer.VaultExplorerWindow.DefaultHeight;
        var area = ModernChrome.WorkAreaOf(previous);
        var place = CascadedPlace(before with { Width = width, Height = height }, area);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = place.Left;
        window.Top = place.Top;
        window.Width = place.Width;
        window.Height = place.Height;
    }

    /// <summary>
    /// Where a window cascaded from one at <paramref name="from"/> goes inside <paramref name="area"/>:
    /// <see cref="ExplorerCascade"/> down and to the right, no larger than the area, and back to the area's edge when it
    /// would go past it.
    /// </summary>
    internal static Rect CascadedPlace(Rect from, Rect area)
    {
        var width = Math.Min(from.Width, area.Width);
        var height = Math.Min(from.Height, area.Height);
        var left = from.Left + ExplorerCascade;
        var top = from.Top + ExplorerCascade;
        if (left + width > area.Right) left = area.Left;
        if (top + height > area.Bottom) top = area.Top;
        left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - width));
        top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - height));
        return new Rect(left, top, width, height);
    }

    /// <summary>
    /// Shows a transfer in CryptDrive's transfer window, laid out as File Explorer's (the speed graph, time and items left,
    /// ⏸ / ▶ to pause and resume, ✕ to stop, the taskbar's progress). It is a view on the queue's job, owned by no window;
    /// a failure is said in a message once its window has closed.
    /// </summary>
    private void ShowInTransferWindow(TransferJob job, CryptDrive.Windows.TransferPlaces places) =>
        CryptDrive.Windows.NativeTransferProgress.Show(job, places, Dispatcher, failed => Dialogs.Message(null, Loc.T("転送できませんでした"), Loc.F("{0}\n\n{1}", failed.Title, failed.Detail)), _queue.Jobs);

    /// <summary>Where a job goes, as shown: "保管庫 / フォルダー" (the vault's name alone for its root), or the folder of this PC a save goes to.</summary>
    public string Where(TransferJob job) => ActivityFeed.Where(job, VaultName);

    /// <summary>A listed vault's name (null for one not on the list).</summary>
    public string? VaultName(string vaultId) => _settings.Vaults.FirstOrDefault(vault => vault.Id == vaultId)?.Name;

    /// <summary>
    /// Whether what a vault did may be shown (the notification area's "最近のアクティビティ"): it is on the list and
    /// unlocked (its key in memory). Nothing of a locked vault is ever shown.
    /// </summary>
    public bool ShowsActivityOf(string vaultId) =>
        vaultId.Length == 0 || NativeUnlock.HasKeyInMemory(vaultId) && _settings.Vaults.Any(vault => vault.Id == vaultId);

    /// <summary>
    /// Forgets at once what the vaults locked or taken off the list did: their lines of "最近のアクティビティ" and their
    /// finished transfers (in memory only; nothing of them is ever written to disk).
    /// </summary>
    internal void ForgetHiddenActivity()
    {
        _settings = AppSettings.Load();
        _queue.Activities.PurgeExcept(ShowsActivityOf);
        _queue.ForgetFinished(job => job.VaultId.Length > 0 && !ShowsActivityOf(job.VaultId));
    }

    internal void RefreshOpenExplorersForShortcutsToggle()
    {
        try
        {
            foreach (var provider in _providers())
                provider.ForceFullRefreshSoon();
        }
        catch (InvalidOperationException) { }

        foreach (var explorer in _explorers.ToArray())
            explorer.ApplySettings();
    }

    private void OnJobFinished(TransferJob job)
    {
        if (job.State == TransferState.Completed && job.KeptSources > 0)
            Notify?.Invoke(AppBrand.Name, Loc.F("{0}：完了しました（{1} 件は元の場所に残しました）", job.NotifiedTitle ?? job.Title, job.KeptSources));
        else if (job.State == TransferState.Completed) Notify?.Invoke(AppBrand.Name, Loc.F("{0}：完了しました", job.NotifiedTitle ?? job.Title));
        else if (job.State == TransferState.Failed) Notify?.Invoke(AppBrand.Name, Loc.F("{0}：できませんでした", job.NotifiedTitle ?? job.Title));
        // The Explorer folder shows what arrived without waiting for the next look at Google Drive.
        if (job.State != TransferState.Waiting && job.Kind == TransferKind.Upload)
        {
            CryptDrive.Windows.DokanUsbDriveProvider.InvalidateVaultCache(job.VaultId);
            if (_providerFor(job.VaultId) is { } provider)
                _ = RefreshDirectorySafelyAsync(provider, job.Destination);
        }
        // A failure shows in the transfer window when the job is there; otherwise here, when this window is open.
        // (one shown in Windows' transfer window says its failure itself)
        if (job.State == TransferState.Failed && IsVisible && !CryptDrive.Windows.NativeTransferProgress.Shows(job)) Dialogs.Message(this, Loc.T("転送できませんでした"), job.Detail);
        UpdateActivity();
    }

    private static async Task RefreshDirectorySafelyAsync(CloudFilesProvider provider, string directory)
    {
        try { await provider.RefreshDirectoryAsync(directory).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or ArgumentException or IOException or UnauthorizedAccessException or ObjectDisposedException or HttpRequestException)
        {
            Console.Error.WriteLine($"Could not refresh Explorer folder: {AppLog.Describe(error)}");
        }
    }

    // ---------------------------------------------------------------- what is moving

    /// <summary>Once a second (and when a job starts or ends): what is moving, for the notification area (its icon and its flyout).</summary>
    private void UpdateActivity()
    {
        // (only uploads count as "↑ アップロード": a move or copy inside a vault is done on the cloud's side, no byte goes up;
        // the vault's settings still follow every active job on it, see RefreshVaultSettingsWhenTransfersChange)
        var uploads = _queue.Jobs.Where(job => job.IsActive && job.Kind == TransferKind.Upload).ToArray();
        var downloads = _providers().Select(provider => provider.Downloads).ToArray();
        var bytes = downloads.Sum(download => download.BytesReceived);
        var active = downloads.Sum(download => download.Active);
        _downloadSpeed = _lastDownloadedBytes < 0 ? 0 : Math.Max(0, bytes - _lastDownloadedBytes) * 0.6 + _downloadSpeed * 0.4;
        if (bytes == _lastDownloadedBytes && active == 0) _downloadSpeed = 0;
        _lastDownloadedBytes = bytes;
        // (files of Explorer's folders being sent count as uploads too: the icon turns while they go)
        var explorerUploads = ExplorerUploads();
        var activity = new TransferActivity(
            uploads.Length + explorerUploads,
            uploads.Length == 0 ? 0 : uploads.Average(job => job.Percent),
            uploads.FirstOrDefault(job => job.State == TransferState.Running)?.Speed,
            Math.Max(downloads.Sum(download => download.Waiting), active),
            _downloadSpeed,
            downloads.Select(download => download.Current).FirstOrDefault(current => current is not null),
            explorerUploads,
            CurrentExplorerUpload());
        Activity = activity;
        _powerGuard.Update(HasRunningUnpausedTransfers);
        ActivityChanged?.Invoke(activity);
        // (a vault's settings window greys out its delete buttons while the vault's files move, and back)
        RefreshVaultSettingsWhenTransfersChange();
    }

    internal static ImageSource? LoadAppIcon(string file = AppBrand.Name + ".ico")
    {
        try
        {
            using var stream = typeof(CryptDriveWindow).Assembly.GetManifestResourceStream(typeof(AppBrand).Namespace + ".Assets." + file);
            if (stream is null) return null;
            var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.OrderByDescending(frame => frame.PixelWidth).First();
            frame.Freeze();
            return frame;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or FileFormatException) { return null; }
    }
}
