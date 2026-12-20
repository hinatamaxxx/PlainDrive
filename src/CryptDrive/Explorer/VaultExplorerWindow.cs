using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using CryptDrive.Upload;
using CryptDrive.Windows;
using Path = System.IO.Path;

namespace CryptDrive.Explorer;

/// <summary>What CryptDrive's explorer needs from the rest of the app.</summary>
public sealed class ExplorerHost
{
    public required TransferQueue Queue { get; init; }
    /// <summary>Shows a transfer in CryptDrive's transfer window (as File Explorer's), with the folders it goes from and to.</summary>
    public required Action<TransferJob, TransferPlaces> ShowTransfer { get; init; }
    /// <summary>The vault's Windows Explorer folder (bridge), when it is shown and connected.</summary>
    public required Func<string, CloudFilesProvider?> ProviderFor { get; init; }
    /// <summary>Opens CryptDrive's window on "保管庫" (with a vault's settings opened over it, in their own small window).</summary>
    public required Action<string?> OpenSettings { get; init; }
    /// <summary>
    /// "新しいウィンドウで開く" (Ctrl+N): opens another explorer window on a folder. Null: the explorer opens one itself,
    /// with the same host (<see cref="VaultExplorerWindow.OpenInNewWindow"/>).
    /// </summary>
    public Action<ExplorerLocation>? OpenNewWindow { get; init; }
    /// <summary>"名前を変更する…" on a vault root in the navigation tree (1:1 Drive folder &amp; display name sync).</summary>
    public Func<Window, string, Task>? RenameVault { get; init; }
    /// <summary>Opens the contextual full-version upgrade dialog when an unlicensed user tries to edit the read-only Demo Vault.</summary>
    public Action<Window>? RequestUpgrade { get; init; }

    /// <summary>
    /// Raised after CryptDrive's settings changed (a vault added, taken off the list, renamed, moved to another account):
    /// an open explorer reads them again (<see cref="VaultExplorerWindow.ApplySettings"/>).
    /// </summary>
    public event Action? SettingsChanged;

    /// <summary>Tells the open explorer that the settings changed (<see cref="SettingsChanged"/>).</summary>
    public void RaiseSettingsChanged() => SettingsChanged?.Invoke();
}

/// <summary>
/// CryptDrive's own explorer, laid out as Windows 11's File Explorer: tabs in the title bar, the address bar (the folder's
/// path as buttons, or typed), the command bar, the folders on the left and the details list. It works straight on the
/// vaults in the cloud (<see cref="IVaultFileSystem"/>): listing, uploading (drops, "ファイルを追加", pastes from Windows
/// Explorer: encrypted as they are read, nothing copied on this PC), moving inside a vault on the cloud's side (nothing
/// downloaded or sent), renaming, deleting, saving to this PC, and opening files. Nothing here needs the vault's Windows
/// Explorer folder, which can be off. Each tab is an <see cref="ExplorerPane"/> of its own.
/// </summary>
public sealed partial class VaultExplorerWindow : Window
{
    public const double DefaultWidth = 1120, DefaultHeight = 720;
    /// <summary>The title bar with the tabs (DIP): 36, as Windows 11's File Explorer (its tabs 30 high at the bottom).</summary>
    internal const double TabStripHeight = 36;
    /// <summary>
    /// The size of the explorer's text (DIP), as Windows 11's File Explorer: 9 pt Segoe UI (12 DIP) in the tabs, the
    /// address bar, the search box, the command bar, the folders' pane, the headers, the rows, the menus and the status
    /// bar (WPF's Fluent theme gives a window 14 DIP, which made everything look a size too large beside Explorer).
    /// </summary>
    internal const double ExplorerFontSize = 12;
    /// <summary>
    /// The address row's buttons (← → ↑ ↻), as Windows 11 24H2's File Explorer (measured on the owner's side-by-side
    /// screenshot, 2026-12-05): 40 DIP wide and 32 high, 4 DIP apart (one every 44 DIP), with a 12 DIP glyph.
    /// </summary>
    internal const double NavigationButtonSize = 40, NavigationButtonHeight = 32, NavigationButtonGap = 4, NavigationGlyphSize = 12;
    /// <summary>
    /// The address row (the layer's surface, 44 DIP high) and its two boxes (the address and the search, 32 DIP high with
    /// Windows 11's 4 DIP rounded corners, 12 DIP apart), as Windows 11 24H2's File Explorer.
    /// </summary>
    internal const double AddressRowHeight = 44, AddressBoxHeight = 32, AddressSearchGap = 12;
    /// <summary>A tab's height, its close button and "+" (DIP), as Windows 11's File Explorer.</summary>
    internal const double TabHeight = 30, TabCloseSize = 22, NewTabButtonSize = 28;
    /// <summary>
    /// The command bar (DIP), as Windows 11 24H2's: 44 high on the content's surface between two faint lines, its buttons
    /// 32 high and 40 wide at least (one every 44 DIP), a 14 DIP glyph.
    /// </summary>
    internal const double CommandBarHeight = 44, CommandButtonHeight = 32, CommandButtonMinWidth = 40, CommandButtonGap = 4, CommandGlyphSize = 14;
    /// <summary>The smallest the explorer can be made (DIP), as Windows 11's File Explorer can be narrowed and shortened.</summary>
    internal const double ExplorerMinWidth = 500, ExplorerMinHeight = 340;
    /// <summary>The column headers' row and the status bar (DIP), as Windows 11's.</summary>
    internal const double ColumnHeaderHeight = 28, StatusBarHeight = 26;
    private const string ItemsFormat = AppBrand.ClipboardItemsFormat;

    private readonly ExplorerHost _host;
    private readonly Dictionary<string, IVaultFileSystem> _fileSystems = new(StringComparer.Ordinal);
    /// <summary>How often each vault was locked while this window is open: a vault opened for a look that began before a lock is not kept.</summary>
    private readonly Dictionary<string, int> _lockCounts = new(StringComparer.Ordinal);
    /// <summary>Names this window among the explorer's windows (its read-only copies of opened files are kept under it).</summary>
    private readonly string _windowId = Guid.NewGuid().ToString("N");
    private readonly DispatcherTimer _feedTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private DateTime _feedRead = DateTime.MinValue;
    private bool _readingFeed;

    /// <summary>
    /// A folder of a vault was renamed or moved in an explorer window (its vault, where it was, where it is now): every
    /// window follows, so a tab that was in the folder, or below it, is in it still (its path, its "戻る" and "進む").
    /// </summary>
    private static event Action<string, string, string>? FolderMoved;
    private readonly Dictionary<(string FsId, int Locks, long Epoch), Task<IVaultFileSystem?>> _opening = [];
    private readonly List<ExplorerPane> _tabs = [];
    private ExplorerPane _pane;
    private static AppSettings EffectiveSettings(AppSettings loaded) =>
        !Windows.StoreLicense.IsLicensed
            ? loaded with { Vaults = [DemoVault.Profile] }
            : loaded;

    private static AppSettings LoadEffectiveSettings() => EffectiveSettings(AppSettings.Load());

    private static bool IsDemoVault(string? fsId) => fsId == DemoVault.VaultId;

    private void RequestDemoUpgrade()
    {
        if (_host.RequestUpgrade is { } upgrade) upgrade(this);
        else _host.OpenSettings(null);
    }

    internal bool ShowsVault(string vaultId) => _tabs.Any(tab => tab.FsId == vaultId);

    private AppSettings _settings = LoadEffectiveSettings();
    private VaultCut? _cut;
    private VaultCopy? _copy;

    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
    /// <summary>The tabs, scrolled sideways (no scroll bar: the wheel, or the small arrows at its ends) when they do not fit.</summary>
    private readonly ScrollViewer _tabScroller = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, VerticalAlignment = VerticalAlignment.Bottom };
    private Button? _tabsBack, _tabsForward;
    /// <summary>The header drawn for each tab now (what a tab's width animates from when the strip is built again).</summary>
    private readonly Dictionary<ExplorerPane, Border> _tabHeaders = [];
    /// <summary>The headers of closed tabs still sliding shut (not tabs any more: never clicked, nor counted as tabs).</summary>
    private readonly HashSet<FrameworkElement> _closingHeaders = [];
    /// <summary>What the next <see cref="BuildTabs"/> animates: the tab just opened, or the one just closed and where it was.</summary>
    private (ExplorerPane? Opened, ExplorerPane? Closed, int Index) _tabChange;
    private ColumnDefinition? _treeColumn;
    private ItemsPanelTemplate? _detailsPanel;
    private CheckBox? _selectAll;
    private readonly Dictionary<string, string> _columnTitles = new(StringComparer.Ordinal);
    private readonly List<(Border Back, string Mode)> _viewToggles = [];
    /// <summary>The nodes of the tree the user opened (their "›"): kept when the tree is built again, and only those are open.</summary>
    private readonly HashSet<ExplorerLocation> _treeExpanded = [];
    /// <summary>Whether items are on this PC (the "状態" icons), as last read, by their place in Windows Explorer.</summary>
    private readonly Dictionary<string, LocalState> _localStates = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// The listings of the folders seen (the list's, the tree's), by vault and folder: a folder gone back to, or opened
    /// again, is drawn from here at once (no "読み込んでいます…"), and listed again behind it (drawn again only when it
    /// changed). A folder changed here (made, renamed, deleted, moved or copied in) is forgotten at once.
    /// </summary>
    private readonly Dictionary<ExplorerLocation, IReadOnlyList<VaultFsItem>> _listings = [];
    /// <summary>Which directory each listing in <see cref="_listings"/> was of (contract A): drawn for a tab only when it is the tab's.</summary>
    private readonly Dictionary<ExplorerLocation, DirectoryKey> _listingKeys = [];
    /// <summary>Items currently being deleted in the cloud (guarded against duplicate delete/rename while deletion runs).</summary>
    private readonly HashSet<(string FsId, string Path)> _deleting = [];
    /// <summary>Items currently being renamed in the cloud ((FsId, OldPath) → NewPath, shown optimistically until confirmed or rolled back).</summary>
    private readonly Dictionary<(string FsId, string OldPath), string> _renamingPaths = [];
    /// <summary>The moves and copies started here: they go on after this window closes, and its vaults are closed once they are over.</summary>
    private readonly HashSet<TransferJob> _ownJobs = [];
    /// <summary>Ends when the listing of the folder the user went to is in: the tree's looking around waits for it.</summary>
    private TaskCompletionSource _paneLoaded = CompletedSource();
    private Border? _treeHost;
    private FrameworkElement? _treeDivider;
    private GridSplitter? _treeSplitter;
    private GridLength _treeWidthShown = new(230);
    private int _stateReads;
    private readonly StackPanel _breadcrumb = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _address = new() { Visibility = Visibility.Collapsed, VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(0) };
    private readonly Border _addressBar = new() { CornerRadius = new CornerRadius(4), Height = AddressBoxHeight, Margin = new Thickness(8, 0, AddressSearchGap, 0), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
    /// <summary>
    /// The search box (its width is its container's, <see cref="SearchBoxWidthFor"/>: a long folder name never widens it),
    /// drawn by a template of its own (<see cref="SearchBoxTemplate"/>): its words and its caret start exactly where the
    /// placeholder's words do, in the middle of its height.
    /// </summary>
    private readonly TextBox _search = new() { Height = AddressBoxHeight, VerticalContentAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch };
    /// <summary>The search box with its words and magnifier, at its fixed width.</summary>
    private Grid? _searchBox;
    /// <summary>Calls off the search under way (a key typed, another tab, another folder).</summary>
    private CancellationTokenSource? _searchCancel;
    /// <summary>The search under way (or the last one): the tests wait for it.</summary>
    /// <remarks>(states beyond the first of many search results are not read: typing never queues large disk scans)</remarks>
    private Task _searchTask = Task.CompletedTask;
    /// <summary>What a menu item started last ("ファイルの場所を開く"): the tests wait for it.</summary>
    private Task _menuAction = Task.CompletedTask;
    private readonly TreeView _tree = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(4, 4, 0, 4) };
    private readonly ListView _list = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, SelectionMode = SelectionMode.Extended, AllowDrop = true };
    private readonly Canvas _band = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly Rectangle _bandRectangle = new() { Visibility = Visibility.Collapsed, StrokeThickness = 1, RadiusX = 1, RadiusY = 1 };
    private readonly Border _notice = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24) };
    /// <summary>
    /// What holds <see cref="_notice"/> over the list: it scrolls when the window is made so short that the notice (a
    /// locked vault's card with "解錠する") is taller than the list's room, so it is never cut off at the top or the bottom.
    /// It is there only while the notice is (and lets the list be clicked while the notice is not clickable).
    /// </summary>
    private readonly ScrollViewer _noticeScroller = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    private ContextMenu? _openCommandMenu;
    private Button? _openCommandAnchor;
    private long _commandMenuClosedAt;
    private readonly Border _dropHighlight = new() { Visibility = Visibility.Collapsed, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(6), IsHitTestVisible = false };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(14, 0, 0, 0) };
    private readonly Button _backButton, _forwardButton, _upButton;
    private readonly List<FrameworkElement> _needsSelection = [];
    private readonly List<FrameworkElement> _needsWritableFolder = [];
    private readonly DispatcherTimer _ghostTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    /// <summary>Reads the transfers' progress for the taskbar button four times a second, while any transfer is going (<see cref="UpdateTaskbarProgress"/>).</summary>
    private readonly DispatcherTimer _taskbarTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Dictionary<string, DispatcherTimer> _reloads = new(StringComparer.Ordinal);
    private TextBlock? _searchPlaceholder;
    private TextBlock? _searchMagnifier;
    private Button? _searchClearButton;
    private Button? _createButton;
    private Button? _settingsButton;

    public VaultExplorerWindow(ExplorerHost host, string? vaultId = null, string path = "", string? selectItemPath = null)
    {
        _host = host;
        StartFile = Start;
        Title = Loc.T("PlainDrive エクスプローラー");
        // (an icon of its own: a window's icon is read on the thread that shows it)
        Icon = CryptDriveWindow.ExplorerIconImage;
        // A taskbar button of its own (the folder with CryptDrive's badge), beside the settings' (not stacked with it).
        WindowIdentity.Use(this, WindowIdentity.Explorer);
        // (the transfers' progress shows on this button, also while the transfer window is closed: UpdateTaskbarProgress)
        TaskbarItemInfo = new TaskbarItemInfo();
        // (as small as Windows 11's File Explorer can be made: the command bar's commands go to "⋯", the search box
        // narrows, and the folders and the list scroll; see FitHeaderToWidth)
        MinWidth = ExplorerMinWidth;
        MinHeight = ExplorerMinHeight;
        // The notice over the list scrolls when it is taller than the list's room; its visibility and hit-testing are
        // updated explicitly in SetNotice (never bound to child _notice.IsHitTestVisible, which deadlocks WPF coercion).
        _noticeScroller.Content = _notice;
        // (Windows 11's File Explorer's 9 pt text, not the Fluent theme's 14 DIP: see ExplorerFontSize)
        FontSize = ExplorerFontSize;
        CryptDriveWindow.FitToScreen(this, DefaultWidth, DefaultHeight);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _pane = new ExplorerPane(new ExplorerLocation(vaultId ?? FirstVaultId() ?? "", path)) { PendingSelect = selectItemPath };
        _tabs.Add(_pane);
        _backButton = NavigationButton("", Loc.T("戻る (Alt+←)"), () => _ = GoBackAsync(forward: false));
        _forwardButton = NavigationButton("", Loc.T("進む (Alt+→)"), () => _ = GoBackAsync(forward: true));
        _upButton = NavigationButton("", Loc.T("上へ (Alt+↑)"), () => _ = GoUpAsync());
        _detailsPanel = _list.ItemsPanel;
        _tabScroller.PreviewMouseWheel += (_, e) =>
        {
            if (_tabScroller.ScrollableWidth <= 0) return;
            _tabScroller.ScrollToHorizontalOffset(_tabScroller.HorizontalOffset - e.Delta / 2.0);
            e.Handled = true;
        };
        _tabScroller.ScrollChanged += (_, _) => UpdateTabArrows();
        // The folders' pane never scrolls sideways, as Windows 11's: a long name ends in "…" (the splitter widens the pane).
        ScrollViewer.SetHorizontalScrollBarVisibility(_tree, ScrollBarVisibility.Disabled);
        Content = BuildLayout();
        WireList();
        WireTree();
        WireAddress();
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseUp += (_, e) =>
        {
            if (e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
            e.Handled = true;
            _ = GoBackAsync(forward: e.ChangedButton == MouseButton.XButton2);
        };
        Action<string> unlockChanged = id => Dispatcher.BeginInvoke(() => { if (!_closed) OnUnlockChanged(id); });
        NativeUnlock.Changed += unlockChanged;
        Action themeChanged = () => Dispatcher.BeginInvoke(() => { if (_closed) return; Content = BuildLayout(); RenderAll(); });
        Action languageChanged = () => Dispatcher.BeginInvoke(async () =>
        {
            if (_closed) return;
            if (!Windows.StoreLicense.IsLicensed && ShowsVault(DemoVault.VaultId))
            {
                _lockCounts[DemoVault.VaultId] = _lockCounts.GetValueOrDefault(DemoVault.VaultId) + 1;
                if (_fileSystems.Remove(DemoVault.VaultId, out var oldFs))
                    await CloseAfterTransfersAsync(DemoVault.VaultId, oldFs);
                ForgetListings(DemoVault.VaultId);
                _treeExpanded.RemoveWhere(location => location.FsId == DemoVault.VaultId);
                foreach (var location in _hasFolders.Keys.Where(location => location.FsId == DemoVault.VaultId).ToArray()) _hasFolders.Remove(location);
                if (_closed) return;
                _settings = LoadEffectiveSettings();
                foreach (var tab in _tabs)
                {
                    if (tab.FsId != DemoVault.VaultId)
                    {
                        tab.ForgetVault(DemoVault.VaultId);
                        continue;
                    }
                    tab.ForgetVault(DemoVault.VaultId);
                    tab.Go(new ExplorerLocation(DemoVault.VaultId, ""), remember: false);
                    tab.ExpectedKey = null;
                    tab.KeyLocation = null;
                    tab.Items.Clear();
                    tab.ListedLocation = null;
                }
                Content = BuildLayout();
                RenderAll();
                await LoadAsync(_pane, fresh: true);
                return;
            }
            Content = BuildLayout();
            RenderAll();
        });
        Loc.Changed += languageChanged;
        Action<string, string, string> folderMoved = (fsId, from, to) => Dispatcher.BeginInvoke(() => { if (!_closed) FollowMove(fsId, from, to); });
        FolderMoved += folderMoved;
        // A vault used through this window alone (no Windows Explorer folder connected) has nobody else to read what
        // changed in it elsewhere: looked at when the window comes to the front, and every minute.
        _feedTimer.Tick += (_, _) => _ = ReadChangesAsync();
        Activated += (_, _) => _ = ReadChangesAsync();
        // Another look (chosen in "全般"): built again as for a language, so the brushes taken from the theme follow too.
        AppTheme.Changed += themeChanged;
        // Windows' own light or dark (the look following Windows): built again only when the look really changed (final
        // audit T1-7). Not through AppTheme.Changed: CryptDrive's window builds its pages again on that without waiting
        // for a form being filled in (final audit, interference 10).
        Microsoft.Win32.UserPreferenceChangedEventHandler windowsThemeChanged = (_, _) => Dispatcher.BeginInvoke(() => FollowWindowsTheme());
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += windowsThemeChanged;
        // The vaults changed in CryptDrive's window (or by a command): the tabs, the tree and the folder shown follow.
        Action settingsChanged = () => Dispatcher.BeginInvoke(() => { if (!_closed) ApplySettings(); });
        _host.SettingsChanged += settingsChanged;
        _host.Queue.Jobs.CollectionChanged += OnJobsChanged;
        _ghostTimer.Tick += (_, _) => UpdateGhosts();
        _taskbarTimer.Tick += (_, _) => UpdateTaskbarProgress();
        UpdateTaskbarProgress();
        // The tabs, the search box, the command bar and the folders' pane follow the window's width (the tabs never reach
        // "+" nor the caption buttons). Light work only, many times a second while a corner is dragged: the tabs' headers
        // that are there get their new width (nothing is built again), and the commands that no longer fit go to "⋯".
        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) FitHeaderToWidth();
        };
        Closed += async (_, _) =>
        {
            // (transfers started here go on: each has the vault opened for it alone, see TransferFileSystemAsync)
            _closed = true;
            if (_openCommandMenu is { IsOpen: true } openMenu) openMenu.IsOpen = false;
            _openCommandMenu = null;
            _openCommandAnchor = null;
            NativeUnlock.Changed -= unlockChanged;
            Loc.Changed -= languageChanged;
            AppTheme.Changed -= themeChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= windowsThemeChanged;
            _host.SettingsChanged -= settingsChanged;
            _host.Queue.Jobs.CollectionChanged -= OnJobsChanged;
            FolderMoved -= folderMoved;
            // (the file systems' handlers too: one a transfer still uses calls this closed window no more)
            StopListening();
            CancelSearch();
            foreach (var tab in _tabs) tab.LoadCancel?.Cancel();
            _addressCancel?.Cancel();
            _ghostTimer.Stop();
            _taskbarTimer.Stop();
            _feedTimer.Stop();
            foreach (var timer in _reloads.Values) timer.Stop();
            _reloads.Clear();
            _deleting.Clear();
            _renamingPaths.Clear();
            // (what this window copied or cut does not stay on the clipboard without it: the items' paths in the vault)
            if (_copy is { } copy && GetClipboardSequenceNumber() == copy.ClipboardSequence) ClearClipboardItems(copy.FsId);
            if (_cut is { } cut && GetClipboardSequenceNumber() == cut.ClipboardSequence) ClearClipboardItems(cut.FsId);
            (_cut, _copy) = (null, null);
            // (only this window's read-only copies of opened files: another window's are its own)
            OpenedFiles.CleanUp(_windowId);
            // The vaults opened here, as they are now: taken out of the window before anything is waited for, so a vault
            // that finishes opening meanwhile finds the window closed (and is closed at once: OpenFileSystemAsync)
            // rather than joining a list that is being gone through.
            var open = _fileSystems.Values.ToArray();
            _fileSystems.Clear();
            try
            {
                // (a move or copy started here goes on in the transfer window, as Windows Explorer's does: the vaults it
                // works through are closed once it is over)
                await Task.WhenAll(_ownJobs.Select(job => job.Finished).ToArray());
            }
            finally
            {
                foreach (var fileSystem in open)
                {
                    try { await fileSystem.DisposeAsync(); }
                    catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { Console.Error.WriteLine($"Could not close a vault of a closed window: {error.GetType().Name}"); }
                }
            }
        };
        Loaded += (_, _) =>
        {
            BuildTabs();
            BuildTree();
            _ = LoadAsync(_pane);
            _feedTimer.Start();
        };
    }

    /// <summary>For the tests: the rows of the tab shown, and how many tabs there are.</summary>
    internal IReadOnlyList<ExplorerRow> RowsForTesting => _pane.Rows;
    internal int TabCountForTesting => _tabs.Count;

    /// <summary>For the tests: the tabs, and the one shown.</summary>
    internal IReadOnlyList<ExplorerPane> PanesForTesting => _tabs;
    internal ExplorerPane PaneForTesting => _pane;

    /// <summary>For the tests: what is in the address bar as it is now, and whether it is being typed in.</summary>
    internal (string Text, bool Editing) AddressTypedForTesting => (_address.Text, _address.Visibility == Visibility.Visible);

    /// <summary>For the tests: the list (its view, columns and items).</summary>
    internal ListView ListForTesting => _list;

    /// <summary>For the tests: refreshes a folder's node in the tree (as F5 / watcher reload does).</summary>
    internal void RefreshTreeFolderForTesting(string fsId, string folder) => RefreshTreeFolder(fsId, folder);

    /// <summary>For the tests: the folders' pane.</summary>
    internal TreeView TreeForTesting => _tree;

    /// <summary>For the tests: the tabs' headers.</summary>
    /// <remarks>(a closed tab's header still sliding shut is not one of them: <see cref="ClosingTabsForTesting"/>)</remarks>
    internal IReadOnlyList<FrameworkElement> TabHeadersForTesting => _tabStrip.Children.OfType<FrameworkElement>().Where(header => !_closingHeaders.Contains(header)).ToList();

    /// <summary>For the tests: the headers of closed tabs still sliding shut in the strip (<see cref="CloseTab"/>).</summary>
    internal IReadOnlyList<FrameworkElement> ClosingTabsForTesting => _tabStrip.Children.OfType<FrameworkElement>().Where(_closingHeaders.Contains).ToList();

    /// <summary>For the tests: the tabs animate even though the window is not on the screen (null: as the window decides).</summary>
    internal bool? AnimateTabsForTesting { get; set; }

    /// <summary>For the tests: shows a tab, as a click on its header does.</summary>
    internal void SetTabForTesting(int index) => SwitchTo(_tabs[index]);

    /// <summary>For the tests: closes a tab, as its "×" (or Ctrl+W) does.</summary>
    internal void CloseTabForTesting(int index) => CloseTab(_tabs[index]);

    /// <summary>For the tests: what the window does once it is shown (the tabs, the tree, and the folder listed).</summary>
    internal Task LoadForTesting()
    {
        BuildTabs();
        BuildTree();
        return LoadAsync(_pane);
    }

    /// <summary>For the tests: refreshes the current folder (F5 / "最新の情報に更新").</summary>
    internal Task RefreshForTesting() => LoadAsync(_pane, fresh: true);

    /// <summary>For the tests: goes to a folder as the address bar, the path's buttons or a double click do.</summary>
    internal Task NavigateForTesting(ExplorerLocation location) => NavigateAsync(location);

    /// <summary>For the tests: a typed address, as Enter in the address bar takes it.</summary>
    internal Task GoToTypedForTesting(string typed) => GoToTypedAsync(typed);

    /// <summary>For the tests: what the address bar shows when it is clicked (the folder's place in Windows).</summary>
    internal string AddressTextForTesting
    {
        get
        {
            BeginAddressEdit();
            var text = _address.Text;
            EndAddressEdit();
            return text;
        }
    }

    /// <summary>For the tests: the folder shown.</summary>
    internal ExplorerLocation LocationForTesting => _pane.Location;

    /// <summary>For the tests: the items of the folder shown, as a listing gives them.</summary>
    internal void ShowItemsForTesting(IEnumerable<VaultFsItem> items)
    {
        SetItems(_pane, _pane.Location, items.ToList());
        _pane.Problem = null;
        _pane.Loading = false;
        Render(_pane);
    }

    /// <summary>For the tests: "表示 ▾", its view (<see cref="AppSettings.ExplorerViewMode"/>) and its toggles.</summary>
    internal void SetViewForTesting(Func<AppSettings, AppSettings> change) => SaveView(change);

    /// <summary>For the tests: the view shown.</summary>
    internal string ViewModeForTesting => ViewMode;

    /// <summary>For the tests: the "すべて選択" box of the details' header (null without item check boxes).</summary>
    internal CheckBox? SelectAllForTesting => _selectAll;

    /// <summary>For the tests: what the paths of the selection are copied as ("パスのコピー").</summary>
    internal string PathsTextForTesting => PathsText();

    /// <summary>
    /// What opens a file in Windows' program for it (its place on this PC). For the tests: replaced, so nothing is
    /// started on the PC that runs them.
    /// </summary>
    internal Action<string> StartFile { get; set; }

    /// <summary>For the tests: a file opened as a double click (or Enter, or "開く") opens it.</summary>
    internal Task OpenForTesting(ExplorerRow row) => OpenAsync(row);

    /// <summary>For the tests: the menu a right click on the folders' pane opens on a node (null: none, as on a locked vault).</summary>
    internal ContextMenu? TreeMenuForTesting(ExplorerLocation location) => FindTreeItem(location, expand: false) is { } item ? TreeMenu(item) : null;

    /// <summary>For the tests: the menu a right click on an item of the list opens.</summary>
    internal ContextMenu ListMenuForTesting(ExplorerRow? row) => ListMenu(row);

    /// <summary>For the tests: what the menu item clicked last started (it ends once its folder is shown).</summary>
    internal Task MenuActionForTesting => _menuAction;

    /// <summary>For the tests: words typed into the search box, and the search they start (it ends once its results are drawn).</summary>
    internal Task SearchForTesting(string query)
    {
        _search.Text = query;
        return _searchTask;
    }

    /// <summary>For the tests: how long the last search took from asking the vault to its results drawn (ms).</summary>
    internal double LastSearchMillisecondsForTesting { get; private set; }

    /// <summary>For the tests: the search box (at its fixed width) and ⚙ above it at the right.</summary>
    internal (FrameworkElement? SearchBox, FrameworkElement? Settings) SearchBoxForTesting => (_searchBox, _settingsButton);

    /// <summary>For the tests: the search box's own text box (its template's parts).</summary>
    internal TextBox SearchTextBoxForTesting => _search;

    /// <summary>For the tests: ⚙ clicked (it shows CryptDrive's window on "保管庫").</summary>
    internal void ClickSettingsForTesting() => _settingsButton?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>For the tests: the commands of the command bar (their words or tooltip) that are in sight, and those in "⋯".</summary>
    internal (IReadOnlyList<string> Shown, IReadOnlyList<string> InMore, bool MoreShown) CommandBarForTesting =>
        (_commands.Where(command => command.Element.Visibility == Visibility.Visible).Select(command => command.Name).ToList(),
         _commands.Where(command => command.Element.Visibility != Visibility.Visible).Select(command => command.Name).ToList(),
         _moreButton?.Visibility == Visibility.Visible);

    /// <summary>For the tests: the items "⋯" opens now (the commands that did not fit).</summary>
    internal IReadOnlyList<Control> MoreMenuItemsForTesting => MoreMenuItems();

    /// <summary>For the tests: how many times the tabs' headers were made (built again, not only made narrower or wider).</summary>
    internal int TabHeadersMadeForTesting { get; private set; }

    /// <summary>For the tests: the window is laid out as at <paramref name="width"/> DIP (what a drag of its edge does).</summary>
    internal void FitToWidthForTesting(double width)
    {
        _widthForTesting = width;
        try { FitHeaderToWidth(); }
        finally { _widthForTesting = null; }
    }

    private double? _widthForTesting;

    /// <summary>The window's width now (the width a test lays it out at, or its own).</summary>
    private double WindowWidthNow => _widthForTesting ?? (ActualWidth > 0 ? ActualWidth : double.IsNaN(Width) ? DefaultWidth : Width);

    /// <summary>For the tests: what the notice over the list and the status bar say now.</summary>
    internal (string? Notice, string Status) NoticeForTesting =>
        (_notice.Visibility == Visibility.Visible ? string.Join(" ", Texts(_notice)) : null, StatusText());

    private static IEnumerable<string> Texts(DependencyObject parent)
    {
        if (parent is TextBlock { Text.Length: > 0 } text) yield return text.Text;
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            foreach (var inner in Texts(child)) yield return inner;
    }

    /// <summary>For the tests: what was listed of a folder and kept (null: nothing).</summary>
    internal IReadOnlyList<VaultFsItem>? ListingForTesting(ExplorerLocation location) => _listings.GetValueOrDefault(location);

    /// <summary>For the tests: the notice overlay's scroll host and inner border.</summary>
    internal ScrollViewer NoticeScrollerForTesting => _noticeScroller;
    internal Border NoticeBorderForTesting => _notice;
    internal void RenderAllForTesting() => RenderAll();

    /// <summary>For the tests: whether the list shows "読み込んでいます…" now.</summary>
    internal bool ShowsLoadingForTesting => _notice.Visibility == Visibility.Visible && _notice.Child is not null && !_notice.IsHitTestVisible && _pane.Loading && _pane.ListedLocation != _pane.Location && _pane.Items.Count == 0;

    /// <summary>
    /// For the tests: a paste (Ctrl+V) into the folder shown; the move or copy it started, if any. With
    /// <paramref name="expectedSequence"/>, the clipboard the test wrote: when another program wrote it since, the paste
    /// throws rather than paste what is there (a real cut of the developer's files, T-1).
    /// </summary>
    internal Task<TransferJob?> PasteForTesting(uint? expectedSequence = null) => PasteAsync(expectedSequence);

    /// <summary>For the tests: Ctrl+X / Ctrl+C on the rows given.</summary>
    internal void SelectForTesting(IEnumerable<ExplorerRow> rows)
    {
        _list.SelectedItems.Clear();
        foreach (var row in rows) _list.SelectedItems.Add(row);
    }

    /// <summary>For the tests: Ctrl+X (the cut is on the clipboard when it returns).</summary>
    internal Task CutForTesting()
    {
        CutSelection();
        return Task.CompletedTask;
    }

    /// <summary>For the tests: Ctrl+C (ends once the items are on the clipboard).</summary>
    internal Task CopyForTesting() => CopySelectionAsync();

    /// <summary>For the tests: the explorer's own clipboard and drag format.</summary>
    internal const string ItemsFormatForTesting = ItemsFormat;

    /// <summary>
    /// For the tests: files (CF_HDROP, from Windows Explorer or the desktop) dropped on the folder <paramref name="where"/>
    /// with the keys <paramref name="keys"/>, as a drop on the list does: the effect Windows would show, and the move or
    /// copy of the vault's own items it started (none when the effect is none).
    /// </summary>
    internal async Task<(DragDropEffects Effect, TransferJob? Job)> DropFilesForTesting(IReadOnlyList<string> files, ExplorerLocation where, DragDropKeyStates keys)
    {
        if (IsDemoVault(where.FsId))
        {
            RequestDemoUpgrade();
            return (DragDropEffects.None, null);
        }
        var full = files.Select(path => Path.GetFullPath(path).TrimEnd('\\')).ToList();
        var unlocked = _fileSystems.ContainsKey(where.FsId) || (VaultOf(where.FsId) is not null && NativeUnlock.HasKeyInMemory(where.FsId));
        var effect = unlocked ? FileDropEffect(full, where, _settings.Vaults, keys) : DragDropEffects.None;
        if (effect == DragDropEffects.None) return (effect, null);
        return (effect, await DropFilesAsync(full, where, effect == DragDropEffects.Move));
    }

    /// <summary>For the tests: the places a drag of <paramref name="rows"/> would carry for Windows Explorer now (null: none).</summary>
    internal IReadOnlyList<string>? DragPlacesForTesting(IReadOnlyList<ExplorerRow> rows) => ExplorerPlacesNow(_pane.FsId, rows)?.Places;

    /// <summary>For the tests: Ctrl + the mouse wheel over the list (up: larger icons).</summary>
    internal void ZoomForTesting(bool larger) => Zoom(larger);

    /// <summary>For the tests: whether a press at a point of the list (in its coordinates) starts the selection rectangle.</summary>
    internal bool BandStartsAtForTesting(Point point) => StartsBand(VisualTreeHelper.HitTest(_list, point)?.VisualHit);

    /// <summary>For the tests: the selection rectangle drawn over a part of the list (in its coordinates), as a drag on its empty space draws it.</summary>
    internal void BandForTesting(Rect rectangle, bool ctrl = false)
    {
        var origin = _list.TranslatePoint(new Point(0, 0), _band);
        var additive = ctrl || _settings.ExplorerItemCheckBoxes;
        var snapshot = additive ? _list.SelectedItems.OfType<ExplorerRow>().Where(r => !r.IsGhost).ToHashSet() : null;
        SelectInBand(new Rect(rectangle.X + origin.X, rectangle.Y + origin.Y, rectangle.Width, rectangle.Height), additive, snapshot);
    }

    /// <summary>For the tests: simulates a marquee drag across <paramref name="steps"/> in list coordinates, or an empty-space click when <paramref name="steps"/> is empty.</summary>
    internal void DragBandForTesting(IReadOnlyList<Rect> steps, bool ctrl = false)
    {
        var origin = _list.TranslatePoint(new Point(0, 0), _band);
        BeginBandState(ctrl);
        try
        {
            foreach (var step in steps)
            {
                var rect = new Rect(step.X + origin.X, step.Y + origin.Y, step.Width, step.Height);
                if (_bandDragged || rect.Width >= 2 || rect.Height >= 2)
                {
                    _bandDragged = true;
                    SelectInBand(rect, _bandAdditive);
                }
            }
            FinishBandSelection(ctrl);
        }
        finally { EndBand(); }
    }

    /// <summary>For the tests: whether the rubber-band layer clips to its bounds.</summary>
    internal bool BandClipToBoundsForTesting => _band.ClipToBounds;

    /// <summary>For the tests: simulates starting a rubber-band drag at <paramref name="start"/> and moving to <paramref name="end"/> (in band coordinates), returning the drawn rectangle's frame.</summary>
    internal Rect DragBandFrameForTesting(Point start, Point end, bool ctrl = false)
    {
        StartBand(start, ctrl);
        try
        {
            MoveBand(end);
            return new Rect(Canvas.GetLeft(_bandRectangle), Canvas.GetTop(_bandRectangle), _bandRectangle.Width, _bandRectangle.Height);
        }
        finally { EndBand(); }
    }

    /// <summary>For the tests: the folders' pane's row height and whether the pane is shown.</summary>
    internal (bool Shown, double RowHeight) NavigationPaneForTesting => (_tree.Visibility == Visibility.Visible, TreeRowHeight);

    /// <summary>For the tests: a node of the tree, opened by its "›" as the user opens it (done once its folders are listed).</summary>
    internal Task ExpandInTreeForTesting(ExplorerLocation location)
    {
        if (FindTreeItem(location, expand: false) is not { Tag: TreeTag tag } item) return Task.CompletedTask;
        item.IsExpanded = true;
        return tag.Loading ?? Task.CompletedTask;
    }

    /// <summary>For the tests: whether the tree's node of a folder is open (null when it is not in the tree).</summary>
    internal bool? TreeExpandedForTesting(ExplorerLocation location) => FindTreeItem(location, expand: false)?.IsExpanded;

    /// <summary>For the tests: the folder the tree marks (null when none is).</summary>
    internal ExplorerLocation? TreeSelectedForTesting => _tree.SelectedItem is TreeViewItem { Tag: TreeTag tag } ? tag.Location : null;

    /// <summary>The vault a new tab (or one whose vault went) shows: the first unlocked one, else the first of the list.</summary>
    private string? FirstVaultId() => (_settings.Vaults.FirstOrDefault(NativeUnlock.IsUnlocked) ?? _settings.Vaults.FirstOrDefault())?.Id;

    private VaultProfile? VaultOf(string fsId) => _settings.Vaults.FirstOrDefault(vault => vault.Id == fsId);

    private string RootName(string fsId) => VaultOf(fsId)?.Name ?? Loc.T("ドライブ");

    // ---------------------------------------------------------------- layout

    /// <summary>Takes an element that is kept across layouts (the language changed) out of where it was.</summary>
    private static T Detach<T>(T element) where T : FrameworkElement
    {
        switch (element.Parent)
        {
            case Panel panel: panel.Children.Remove(element); break;
            case Decorator decorator: decorator.Child = null; break;
            case ContentControl control: control.Content = null; break;
        }
        return element;
    }

    private bool _chromeApplied;

    /// <summary>Whether the layout shown was built dark (its brushes are taken as it is built): <see cref="FollowWindowsTheme"/>.</summary>
    private bool _builtDark;

    /// <summary>For the tests: whether the look is dark now, in place of <see cref="ModernChrome.IsDark()"/>.</summary>
    internal Func<bool>? IsDarkForTesting { get; set; }

    private bool IsDarkNow() => IsDarkForTesting is { } replaced ? replaced() : ModernChrome.IsDark();

    /// <summary>
    /// Windows' light or dark changed while this window is open (the look follows Windows: "自動"): the layout is built again
    /// with the new look's brushes, as for another language (final audit T1-7; it stayed in the old look and could not be
    /// read). Windows says "a setting changed" for many settings and many times over: built again only when the look
    /// really changed, so a name being typed or what is selected stays otherwise. True when it was built again.
    /// </summary>
    internal bool FollowWindowsTheme()
    {
        if (_closed || IsDarkNow() == _builtDark) return false;
        Content = BuildLayout();
        RenderAll();
        return true;
    }

    /// <summary>For the tests: the layout now (another object once it was built again).</summary>
    internal object LayoutForTesting => Content;

    private UIElement BuildLayout()
    {
        var dark = IsDarkNow();
        _builtDark = dark;
        Title = Loc.T("PlainDrive エクスプローラー");
        ApplyThemeResources(dark);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TabStripHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(AddressRowHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(StatusBarHeight) });

        // The title bar: the tabs, "+", the empty strip that drags the window, and the caption buttons.
        var title = new Grid();
        title.SetResourceReference(Panel.BackgroundProperty, TabStripBrushKey);
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.ColumnDefinitions.Add(new ColumnDefinition());
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _tabStrip.Children.Clear();
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom };
        _tabsBack = ModernChrome.IconButton("\uE76B", Loc.T("前のタブを表示"), () => ScrollTabs(-1), 28);
        _tabsForward = ModernChrome.IconButton("\uE76C", Loc.T("次のタブを表示"), () => ScrollTabs(1), 28);
        foreach (var arrow in new[] { _tabsBack, _tabsForward })
        {
            ((TextBlock)arrow.Content).FontSize = 10;
            arrow.VerticalAlignment = VerticalAlignment.Center;
            arrow.Margin = new Thickness(0, 6, 0, 0);
            arrow.Visibility = Visibility.Collapsed;
        }
        Detach(_tabStrip);
        Detach(_tabScroller);
        _tabScroller.Content = _tabStrip;
        tabs.Children.Add(_tabsBack);
        tabs.Children.Add(_tabScroller);
        tabs.Children.Add(_tabsForward);
        title.Children.Add(tabs);
        var add = ModernChrome.IconButton("", Loc.T("新しいタブ (Ctrl+T)"), () => NewTab(), NewTabButtonSize);
        ((TextBlock)add.Content).FontSize = 11;
        add.VerticalAlignment = VerticalAlignment.Center;
        add.Margin = new Thickness(4, 6, 0, 0);
        Grid.SetColumn(add, 1);
        title.Children.Add(add);
        var captions = ModernChrome.CaptionButtons(this);
        Grid.SetColumn(captions, 3);
        title.Children.Add(captions);
        root.Children.Add(title);

        // Layered Fluent 2 surfaces: tab strip base (Row 0), active tab + address layer (Row 1), command bar (Row 2),
        // navigation pane + high-contrast main file list canvas (Row 3), and status bar (Row 4).
        var layer = new Border();
        layer.SetResourceReference(Border.BackgroundProperty, AddressLayerBrushKey);
        Grid.SetRow(layer, 1);
        root.Children.Add(layer);

        var addressRow = BuildAddressRow();
        Grid.SetRow(addressRow, 1);
        root.Children.Add(addressRow);
        var commands = BuildCommandBar();
        Grid.SetRow(commands, 2);
        root.Children.Add(commands);

        var body = new Grid();
        // The folders' pane: 150 DIP at least, and at most half the window, so the list is never squeezed away.
        _treeColumn = new ColumnDefinition { Width = _treeColumn?.Width ?? _treeWidthShown, MinWidth = TreeMinWidth };
        body.ColumnDefinitions.Add(_treeColumn);
        FitTreeWidth();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var treeHost = new Border { Child = Detach(_tree) };
        treeHost.SetResourceReference(Border.BackgroundProperty, NavPaneBrushKey);
        _treeHost = treeHost;
        body.Children.Add(treeHost);
        // The folders and the list are parted by a crisp 1px line from top to bottom, as in Windows 11's File Explorer;
        // the splitter around it (wider than the line, so it is easy to catch) resizes the folders. A 3-column 7 DIP
        // backdrop behind the splitter keeps the tree surface, 1 DIP divider, and file-list surface pixel-flush.
        var dividerBackdrop = new Grid { Width = 7, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch, IsHitTestVisible = false };
        dividerBackdrop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        dividerBackdrop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        dividerBackdrop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        var dividerLeft = new Border { VerticalAlignment = VerticalAlignment.Stretch };
        dividerLeft.SetResourceReference(Border.BackgroundProperty, NavPaneBrushKey);
        dividerBackdrop.Children.Add(dividerLeft);
        var divider = new Border { VerticalAlignment = VerticalAlignment.Stretch };
        divider.SetResourceReference(Border.BackgroundProperty, PaneDividerBrushKey);
        Grid.SetColumn(divider, 1);
        dividerBackdrop.Children.Add(divider);
        var dividerRight = new Border { VerticalAlignment = VerticalAlignment.Stretch };
        dividerRight.SetResourceReference(Border.BackgroundProperty, ContentBrushKey);
        Grid.SetColumn(dividerRight, 2);
        dividerBackdrop.Children.Add(dividerRight);
        Grid.SetColumn(dividerBackdrop, 1);
        body.Children.Add(dividerBackdrop);
        // (never focused nor drawn as selected: a click on it showed a blue frame around the line)
        var splitter = new GridSplitter { Width = 7, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Focusable = false, FocusVisualStyle = null, ShowsPreview = false };
        Grid.SetColumn(splitter, 1);
        body.Children.Add(splitter);
        _treeDivider = dividerBackdrop;
        _treeSplitter = splitter;
        ApplyNavigationPane();
        var listArea = new Grid();
        listArea.Margin = new Thickness(4, 0, 0, 0);
        foreach (var element in new FrameworkElement[] { _list, _noticeScroller, _band, _dropHighlight }) listArea.Children.Add(Detach(element));
        if (_bandRectangle.Parent is null) _band.Children.Add(_bandRectangle);
        // (the selection rectangle and a drop's frame in CryptDrive's indigo-violet, not Windows' blue)
        _bandRectangle.Stroke = new SolidColorBrush(Brand.Indigo(dark));
        _bandRectangle.Fill = new SolidColorBrush(Color.FromArgb(0x30, Brand.Violet.R, Brand.Violet.G, Brand.Violet.B));
        _dropHighlight.BorderBrush = new SolidColorBrush(Brand.Indigo(dark));
        var listSurface = new Border { Child = listArea };
        listSurface.SetResourceReference(Border.BackgroundProperty, ContentBrushKey);
        Grid.SetColumn(listSurface, 2);
        body.Children.Add(listSurface);
        Grid.SetRow(body, 3);
        root.Children.Add(body);

        // The status bar: the counts on the left; "詳細" and "大アイコン" at the right end, as Windows 11's.
        var status = new Grid();
        status.ColumnDefinitions.Add(new ColumnDefinition());
        status.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _status.SetResourceReference(TextBlock.ForegroundProperty, StatusForegroundBrushKey);
        status.Children.Add(Detach(_status));
        var statusRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _viewToggles.Clear();
        statusRight.Children.Add(ViewToggle("\uE8FD", Loc.T("詳細 (Ctrl+Shift+6)"), "Details"));
        statusRight.Children.Add(ViewToggle("\uE8A9", Loc.T("大アイコン (Ctrl+Shift+2)"), "LargeIcons"));
        Grid.SetColumn(statusRight, 1);
        status.Children.Add(statusRight);
        var statusBar = new Border { Child = status, BorderThickness = new Thickness(0, 1, 0, 0) };
        statusBar.SetResourceReference(Border.BackgroundProperty, StatusBarBrushKey);
        statusBar.SetResourceReference(Border.BorderBrushProperty, PaneDividerBrushKey);
        Grid.SetRow(statusBar, 4);
        root.Children.Add(statusBar);

        // (the item check boxes and "すべて選択": Windows 11's small 13 DIP boxes, not the Fluent theme's 20 DIP ones)
        Resources[CheckBoxStyleKey] = ExplorerCheckBoxStyle;
        if (!_chromeApplied) ModernChrome.Apply(this, root, captionHeight: TabStripHeight);
        else
        {
            ModernChrome.UseMica(this);
            if (WindowState == WindowState.Maximized)
                root.Margin = Content is FrameworkElement previous && previous.Margin != default
                    ? previous.Margin
                    : SystemParameters.WindowResizeBorderThickness;
        }
        _chromeApplied = true;
        ApplyView();
        // (the commands that fit the window's width now; the rest in "⋯")
        LayoutCommandBar(Math.Max(0, WindowWidthNow - 16));
        return root;
    }

    /// <summary>
    /// The search box's width (DIP) in a window wide enough, as Windows 11's File Explorer has it: fixed whatever the
    /// folder's name; a narrower window narrows it (<see cref="SearchBoxWidthFor"/>) down to <see cref="SearchBoxMinWidth"/>.
    /// </summary>
    internal const double SearchBoxWidth = 240, SearchBoxMinWidth = 120;

    /// <summary>
    /// Where the search box's typed words and its caret start (DIP from its left edge), as Windows 11's (a WinUI text box:
    /// its 1 DIP border and 10 DIP padding; measured on 26H2 at 300 %: the caret's 3 pixels are its 34th to 36th). The
    /// placeholder's block starts there too, its words one space further in (<see cref="SearchPlaceholderIndent"/>).
    /// </summary>
    internal const double SearchTextLeft = 11;

    /// <summary>The search box's words (DIP): 14, as Windows 11's (a WinUI text box's), not the 12 of the rest of the window.</summary>
    internal const double SearchFontSize = 14;

    /// <summary>
    /// The search box's line (DIP), as Windows 11's: 19 high (WinUI's line for Segoe UI at 14, whose own is 18.62), from 6
    /// DIP under the box's top edge (its border and padding 5) to 7 over its bottom one, the baseline 15.1 DIP down it
    /// (Segoe UI's ascent). The caret is this line: 1 × 19 DIP.
    /// </summary>
    internal const double SearchLineHeight = 19, SearchLineTop = 6;

    /// <summary>
    /// How much further in than the typed words the placeholder's words start (DIP): one space of Segoe UI at
    /// <see cref="SearchFontSize"/> (561/2048 em), as Windows 11's placeholder starts with one (UI Automation reads
    /// " CryptDriveの検索"). So the caret blinks just before its first letter (2.8 DIP clear of it), never in it.
    /// </summary>
    internal const double SearchPlaceholderIndent = SearchFontSize * 561 / 2048;

    /// <summary>
    /// The search box's font: the language's (<paramref name="font"/>, as the rest of the window) on Windows 11's line
    /// (<see cref="SearchLineHeight"/> high, Segoe UI's baseline). WPF's caret is as tall as the font's line: Segoe UI's
    /// own (18.62 DIP) drew it a pixel shorter than Windows 11's, and a line height (TextBlock.LineHeight) moved the words
    /// down instead. The typed words and the placeholder share it, so they sit on the same baseline.
    /// </summary>
    internal static FontFamily SearchFont(FontFamily font)
    {
        var family = new FontFamily { LineSpacing = SearchLineHeight / SearchFontSize, Baseline = 2210.0 / 2048 };
        family.FamilyMaps.Add(new FontFamilyMap { Target = font.Source ?? "Segoe UI" });
        return family;
    }

    /// <summary>
    /// The search box's caret colour: Windows 11's, measured in its dark look (#E4E3E3 on the focused box, not the
    /// words' white); in the light look the words' colour (not measured).
    /// </summary>
    internal static readonly Color SearchCaretDark = Color.FromRgb(0xE4, 0xE3, 0xE3);

    /// <summary>
    /// The placeholder's colour: Windows 11's (TextFillColorSecondary: white at 0xC5 in the dark look, black at 0x9E in
    /// the light one), as an opaque colour at that opacity. (WPF draws words in a see-through colour more opaque than it
    /// is: #C5FFFFFF came out 225 on the focused box's 33, Windows 11's 204 on its 30; the TextBlock's Opacity is blended
    /// as Windows 11 blends.)
    /// </summary>
    internal static (Color Color, double Opacity) SearchPlaceholderInk(bool dark) => dark ? (Colors.White, 0xC5 / 255.0) : (Colors.Black, 0x9E / 255.0);

    /// <summary>
    /// The search box's width in a window <paramref name="windowWidth"/> DIP wide, as Windows 11's File Explorer narrows
    /// it with the window: <see cref="SearchBoxWidth"/> from about 1120 DIP up, about a fifth of the window below that
    /// (150 DIP at 735 DIP, as measured), never below <see cref="SearchBoxMinWidth"/>. Whole DIPs, so it does not shimmer
    /// while an edge is dragged.
    /// </summary>
    internal static double SearchBoxWidthFor(double windowWidth) => Math.Clamp(Math.Floor(windowWidth * 0.215), SearchBoxMinWidth, SearchBoxWidth);

    /// <summary>
    /// The search box's own look (Windows 11's, measured on 26H2 at 300 %): a 4 DIP rounded box on the control fill, a
    /// faint line around it, a lighter fill under the pointer and the input's fill with the accent along its bottom 2 DIP
    /// (the rounded box's own bottom, its corners too) while it is typed in. Its line (<see cref="SearchFont"/>) is 6 DIP
    /// under its top; its words and caret start at <see cref="SearchTextLeft"/>, the placeholder's block too.
    /// (WPF puts what a text box holds where its Padding says twice over, the ScrollViewer taking the box's Padding as
    /// its own, then 2 DIP further in (TextBoxView): the box's Padding of -2 (<see cref="SearchBoxPadding"/>) takes those
    /// 2 back, the content host has a margin of its own. With Margin="{TemplateBinding Padding}" the caret was 27 DIP in,
    /// in the placeholder's second character.) WPF draws its caret across the insertion point (half its width before
    /// it), Windows 11 from it: the caret's layer is moved on by half the caret's width.
    /// </summary>
    [ThreadStatic] private static ControlTemplate? _searchTemplate;

    /// <summary>The search box's own Padding: -2 on either side, where WPF puts the words 2 DIP in from the content host (see <see cref="SearchBoxTemplate"/>).</summary>
    internal static readonly Thickness SearchBoxPadding = new(-2, 0, -2, 0);

    /// <summary>The search box's room on the right (DIP from its right edge): the magnifier's.</summary>
    internal const double SearchTextRight = 34;

    /// <summary>
    /// Where a long placeholder is cut short (DIP from the box's right edge): Windows 11's is cut 45 DIP before it (measured
    /// on 26H2 at 300 % with a long folder name); here with "…".
    /// </summary>
    internal const double SearchPlaceholderRight = 45;

    internal static ControlTemplate SearchBoxTemplate => _searchTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse($$"""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="TextBox">
          <ControlTemplate.Resources>
            <Style TargetType="AdornerLayer">
              <Setter Property="RenderTransform">
                <Setter.Value><TranslateTransform X="{{(SystemParameters.CaretWidth / 2).ToString(System.Globalization.CultureInfo.InvariantCulture)}}"/></Setter.Value>
              </Setter>
            </Style>
          </ControlTemplate.Resources>
          <Border x:Name="Frame" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}"
                  CornerRadius="4" SnapsToDevicePixels="True">
            <Grid>
              <ScrollViewer x:Name="PART_ContentHost" Margin="{{SearchTextLeft - 1}},0,{{SearchTextRight - 1}},1" VerticalAlignment="Center" Focusable="False"
                            HorizontalScrollBarVisibility="Hidden" VerticalScrollBarVisibility="Hidden" Background="Transparent"/>
              <Border x:Name="Underline" Margin="-1" CornerRadius="4" Visibility="Collapsed" Background="{DynamicResource AccentFillColorDefaultBrush}" IsHitTestVisible="False">
                <Border.OpacityMask>
                  <LinearGradientBrush MappingMode="Absolute" StartPoint="0,0" EndPoint="0,2">
                    <LinearGradientBrush.RelativeTransform><ScaleTransform ScaleY="-1" CenterY="0.5"/></LinearGradientBrush.RelativeTransform>
                    <GradientStop Offset="1" Color="Black"/>
                    <GradientStop Offset="1" Color="Transparent"/>
                  </LinearGradientBrush>
                </Border.OpacityMask>
              </Border>
            </Grid>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Frame" Property="Background" Value="{DynamicResource ControlFillColorSecondaryBrush}"/>
              <Setter TargetName="Frame" Property="BorderBrush" Value="{DynamicResource PlainDriveInputBorderHoverBrush}"/>
            </Trigger>
            <Trigger Property="IsKeyboardFocusWithin" Value="True">
              <Setter TargetName="Frame" Property="Background" Value="{DynamicResource ControlFillColorInputActiveBrush}"/>
              <Setter TargetName="Underline" Property="Visibility" Value="Visible"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    /// <summary>
    /// The address row, as Windows 11 24H2's File Explorer: ← → ↑ ↻ (40 × 32 DIP, one every 44), the address bar, and the
    /// search box 12 DIP after it, both 32 DIP high in the middle of the row's 44.
    /// </summary>
    private Grid BuildAddressRow()
    {
        var row = new Grid { Margin = new Thickness(4, 0, 8, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var navigation = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var backTip = Loc.T("戻る (Alt+←)");
        var forwardTip = Loc.T("進む (Alt+→)");
        var upTip = Loc.T("上へ (Alt+↑)");
        _backButton.ToolTip = backTip;
        System.Windows.Automation.AutomationProperties.SetName(_backButton, backTip);
        _forwardButton.ToolTip = forwardTip;
        System.Windows.Automation.AutomationProperties.SetName(_forwardButton, forwardTip);
        _upButton.ToolTip = upTip;
        System.Windows.Automation.AutomationProperties.SetName(_upButton, upTip);
        foreach (var button in new[] { _backButton, _forwardButton, _upButton }) navigation.Children.Add(Detach(button));
        navigation.Children.Add(NavigationButton("", Loc.T("最新の情報に更新 (F5)"), () => _ = LoadAsync(_pane, fresh: true)));
        // (one every 44 DIP, as Windows 11's: 4 DIP between them)
        foreach (var button in navigation.Children.OfType<FrameworkElement>()) button.Margin = new Thickness(0, 0, NavigationButtonGap, 0);
        row.Children.Add(navigation);

        var dark = IsDarkNow();
        _addressBar.ClearValue(Border.BackgroundProperty);
        _addressBar.ClearValue(Border.BorderBrushProperty);
        var addressStyle = new Style(typeof(Border));
        addressStyle.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(InputBackgroundBrushKey)));
        addressStyle.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension(InputBorderBrushKey)));
        var addressHover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        addressHover.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension(InputBorderHoverBrushKey)));
        addressStyle.Triggers.Add(addressHover);
        _addressBar.Style = addressStyle;
        var address = new Grid();
        Detach(_breadcrumb);
        Detach(_address);
        // The empty part of the bar switches to typing (a click on a part of the path goes there instead).
        var typing = new Border { Background = Brushes.Transparent, Cursor = Cursors.IBeam };
        typing.MouseLeftButtonUp += (_, _) => BeginAddressEdit();
        address.Children.Add(typing);
        address.Children.Add(_breadcrumb);
        _address.Background = Brushes.Transparent;
        address.Children.Add(_address);
        _addressBar.Child = address;
        Grid.SetColumn(_addressBar, 1);
        row.Children.Add(Detach(_addressBar));

        Detach(_search);
        _search.ToolTip = Loc.T("このフォルダーとその中のすべてのフォルダーを名前で検索 (Ctrl+F)");
        // As Windows 11's search box: the words on the left ("CryptDrive の検索"), the magnifier at the right end, in a box
        // of its own template (SearchBoxTemplate).
        _search.Template = SearchBoxTemplate;
        _search.Height = AddressBoxHeight;
        _search.MinHeight = 0;
        _search.BorderThickness = new Thickness(1);
        _search.Padding = SearchBoxPadding;
        _search.SetResourceReference(BackgroundProperty, InputBackgroundBrushKey);
        _search.SetResourceReference(BorderBrushProperty, InputBorderBrushKey);
        _search.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        if (dark) _search.CaretBrush = new SolidColorBrush(SearchCaretDark);
        else _search.SetResourceReference(TextBoxBase.CaretBrushProperty, "TextFillColorPrimaryBrush");
        // (the words of Windows 11's search box are 14 DIP on a 19 DIP line, its caret that line: SearchFont)
        var searchFont = SearchFont(Localization.UiFonts.Font);
        _search.FontFamily = searchFont;
        _search.FontSize = SearchFontSize;
        // (the address bar's words: 12 DIP, as the rest of the window)
        _address.FontSize = ExplorerFontSize;
        System.Windows.Automation.AutomationProperties.SetName(_search, Loc.T("このフォルダーとその中のすべてのフォルダーを名前で検索 (Ctrl+F)"));
        // A fixed width for the window's width (as Windows 11's): a long folder name in "… の検索" is cut short with "…",
        // never widens the box; a narrower window narrows it (SearchBoxWidthFor). Its right edge (2 DIP in, as ⚙'s button
        // margin) lines up with ⚙ of the command bar below: 10 DIP from the window's edge.
        var search = new Grid { Width = SearchBoxWidthFor(WindowWidthNow), Height = AddressBoxHeight, Margin = new Thickness(0, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
        search.Children.Add(_search);
        // (as Windows 11's: its block where the typed words start, on their line (the same font, 6 DIP under the top: the
        // middle of the 31 DIP over the bottom one), its words one space further in, so the caret blinks just before its
        // first letter; in the words' secondary colour (SearchPlaceholderInk); shown while nothing is typed, also while the
        // box has the focus)
        var (ink, inkOpacity) = SearchPlaceholderInk(dark);
        var placeholder = new TextBlock
        {
            Text = Loc.F("{0} の検索", TabTitle(_pane)), FontFamily = searchFont, FontSize = SearchFontSize, Foreground = new SolidColorBrush(ink), Opacity = inkOpacity,
            Margin = new Thickness(SearchTextLeft, 0, SearchPlaceholderRight, 1), Padding = new Thickness(SearchPlaceholderIndent, 0, 0, 0),
            IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        search.Children.Add(placeholder);
        var magnifier = new TextBlock { Text = "\uE721", FontFamily = CryptDriveWindow.IconFont, FontSize = 12, Opacity = 0.75, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        search.Children.Add(magnifier);
        var clearButton = new Button
        {
            Content = new TextBlock { Text = "\uE711", FontFamily = CryptDriveWindow.IconFont, FontSize = 10, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center },
            Width = 26,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 3, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Focusable = false,
            Cursor = Cursors.Arrow,
            ToolTip = Loc.T("検索をクリア")
        };
        clearButton.Resources["ButtonBackgroundPointerOver"] = TryFindResource("SubtleFillColorSecondaryBrush") ?? Brushes.Transparent;
        clearButton.Resources["ButtonBackgroundPressed"] = TryFindResource("SubtleFillColorTertiaryBrush") ?? Brushes.Transparent;
        clearButton.Resources["ButtonBorderBrushPointerOver"] = Brushes.Transparent;
        clearButton.Resources["ButtonBorderBrushPressed"] = Brushes.Transparent;
        System.Windows.Automation.AutomationProperties.SetAutomationId(clearButton, "SearchClearButton");
        System.Windows.Automation.AutomationProperties.SetName(clearButton, Loc.T("検索をクリア"));
        clearButton.Click += (_, _) =>
        {
            _search.Text = "";
            _search.Focus();
        };
        search.Children.Add(clearButton);
        // (followed by the one handler of the search box, WireAddress: this row is built again for another language or look)
        _searchPlaceholder = placeholder;
        _searchMagnifier = magnifier;
        _searchClearButton = clearButton;
        _searchBox = search;
        UpdateSearchBoxVisuals();
        Grid.SetColumn(search, 2);
        row.Children.Add(search);
        return row;
    }

    /// <summary>A command of the bar, its place in the order the bar gives them up to "⋯" (0: never), and what "⋯" shows for it.</summary>
    private sealed record BarCommand(FrameworkElement Element, string Name, int GivesUp, Func<Control>? InMore);

    /// <summary>The commands of the bar from left to right (the separators too, as Name ""): <see cref="LayoutCommandBar"/> fits them.</summary>
    private readonly List<BarCommand> _commands = [];
    private Button? _moreButton;
    private Grid? _commandBar;

    /// <summary>
    /// The command bar, as Windows 11 24H2's: "新規作成 ▾", the icons for the selection, "PCへ保存…", "並べ替え ▾", "表示 ▾"
    /// on the left, "エクスプローラーで開く" and ⚙ on the right, 44 DIP high between faint lines above and below. In a window
    /// too narrow for them all, the commands go one by one into "⋯" (<see cref="LayoutCommandBar"/>), so the bar stays one
    /// line with nothing cut or squeezed.
    /// </summary>
    private Border BuildCommandBar()
    {
        _needsSelection.Clear();
        _needsWritableFolder.Clear();
        _commands.Clear();
        var bar = new Grid { Margin = new Thickness(8, 0, 8, 0), Height = CommandBarHeight };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(right, 2);
        Button Add(Panel panel, string glyph, string? text, string tip, Action click, int givesUp, Func<Control>? inMore, bool selection = false, bool writable = false, bool dropDown = false)
        {
            var button = CommandButton(glyph, text, tip, click, dropDown);
            panel.Children.Add(button);
            if (selection) _needsSelection.Add(button);
            if (writable) _needsWritableFolder.Add(button);
            _commands.Add(new BarCommand(button, text ?? tip, givesUp, inMore));
            return button;
        }
        void Separator(Panel panel)
        {
            var line = new Border { Width = 1, Height = 20, Margin = new Thickness(4, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            line.SetResourceReference(Border.BackgroundProperty, CommandSeparatorBrushKey);
            panel.Children.Add(line);
            _commands.Add(new BarCommand(line, "", 0, null));
        }
        // What "⋯" shows for a command that went into it: its words, its icon, its keys (greyed out as its button is: MoreMenuItems).
        Func<Control> More(string text, string glyph, Action click, string? keys = null, IconTone tone = IconTone.Plain) => () => MenuItem(text, click, glyph, enabled: true, keys, tone);

        Button? create = null;
        create = Add(left, "", Loc.T("新規作成"), Loc.T("新しいフォルダーを作成するか、このPCのファイルやフォルダーをここへアップロードします"), () => ShowCreateMenu(create!), 0, null, writable: true, dropDown: true);
        _createButton = create;
        Separator(left);
        // (the order they give up their place, as Windows 11's: the view and the sort first, then saving, Windows
        // Explorer, and the icons for the selection from the right)
        Add(left, "", null, Loc.T("切り取り (Ctrl+X)"), CutSelection, 9, More(Loc.T("切り取り"), "", CutSelection, "Ctrl+X"), selection: true);
        Add(left, "", null, Loc.T("コピー (Ctrl+C)"), () => _ = CopySelectionAsync(), 8, More(Loc.T("コピー"), "", () => _ = CopySelectionAsync(), "Ctrl+C", IconTone.Accent), selection: true);
        Add(left, "", null, Loc.T("貼り付け (Ctrl+V)"), () => _ = PasteAsync(), 7, More(Loc.T("貼り付け"), "", () => _ = PasteAsync(), "Ctrl+V", IconTone.Accent), writable: true);
        Add(left, "", null, Loc.T("名前の変更 (F2)"), () => BeginRename(), 6, More(Loc.T("名前の変更"), "", () => BeginRename(), "F2", IconTone.Accent), selection: true);
        Add(left, "", null, Loc.T("削除 (Delete)"), () => _ = DeleteSelectionAsync(), 5, More(Loc.T("削除"), "", () => _ = DeleteSelectionAsync(), "Delete"), selection: true);
        Separator(left);
        Add(left, "", Loc.T("PCへ保存…"), Loc.T("選択したファイルやフォルダーをこのPCのフォルダーへ保存します"), () => _ = SaveSelectionAsync(), 3, More(Loc.T("PCへ保存…"), "", () => _ = SaveSelectionAsync(), tone: IconTone.Emerald), selection: true);
        Separator(left);
        Button? sort = null;
        sort = Add(left, "", Loc.T("並べ替え"), Loc.T("並べ替え"), () => ShowSortMenu(sort!), 2, () => Submenu(Loc.T("並べ替え"), "", SortMenuItems()), dropDown: true);
        Button? view = null;
        view = Add(left, "", Loc.T("表示"), Loc.T("表示"), () => ShowViewMenu(view!), 1, () => Submenu(Loc.T("表示"), "", ViewMenuItems()), dropDown: true);
        // "⋯" (Windows 11's "もっと見る"): shown only when some command went into it.
        Button? more = null;
        more = CommandButton("", null, Loc.T("もっと見る"), () => ShowMoreMenu(more!));
        more.Visibility = Visibility.Collapsed;
        left.Children.Add(more);
        _moreButton = more;

        Add(right, "", Loc.T("エクスプローラーで開く"), Loc.T("いま開いているフォルダーをエクスプローラーで開く"), () => _ = OpenInWindowsExplorerAsync(), 4,
            More(Loc.T("エクスプローラーで開く"), "", () => _ = OpenInWindowsExplorerAsync()), writable: true);
        // ⚙: CryptDrive's window on "保管庫" (the list of the vaults), brought to the front (not one vault's settings).
        _settingsButton = Add(right, "", null, Loc.T("ドライブの一覧を開く"), () => _host.OpenSettings(null), 0, null);
        // (its right edge 2 DIP in, where the search box's above it ends: 10 DIP from the window's edge)
        _settingsButton.Margin = new Thickness(0, 0, 2, 0);
        bar.Children.Add(left);
        bar.Children.Add(right);
        _commandBar = bar;
        var border = new Border { Child = bar, BorderThickness = new Thickness(0, 1, 0, 1) };
        border.SetResourceReference(Border.BackgroundProperty, CommandBarBrushKey);
        border.SetResourceReference(Border.BorderBrushProperty, CommandBarBorderBrushKey);
        return border;
    }

    /// <summary>
    /// Fits the command bar into <paramref name="width"/> DIP (the window's, less the bar's margins): every command in
    /// sight while they fit; otherwise they go into "⋯" one by one in their order (表示, 並べ替え, PCへ保存…, エクスプローラーで開く,
    /// then the icons for the selection from the right), "⋯" appears, and a separator shows only between two commands in
    /// sight. "新規作成" and ⚙ always stay. Each command keeps its own width (measured each time: cheap, a dozen buttons).
    /// </summary>
    private void LayoutCommandBar(double width)
    {
        if (_commandBar is null || _moreButton is null || _commands.Count == 0) return;
        static double Wide(FrameworkElement element)
        {
            element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return element.DesiredSize.Width + element.Margin.Left + element.Margin.Right;
        }
        // (the widths as shown, the collapsed ones too: Measure of a collapsed element is 0, so it is measured visible)
        var widths = new Dictionary<FrameworkElement, double>();
        foreach (var command in _commands)
        {
            var was = command.Element.Visibility;
            command.Element.Visibility = Visibility.Visible;
            widths[command.Element] = Wide(command.Element);
            command.Element.Visibility = was;
        }
        var moreWas = _moreButton.Visibility;
        _moreButton.Visibility = Visibility.Visible;
        var moreWidth = Wide(_moreButton);
        _moreButton.Visibility = moreWas;
        var right = _commands.Where(command => command.Element.Parent is Panel panel && Grid.GetColumn(panel) == 2).Select(command => command.Element).ToHashSet();
        var hidden = new HashSet<FrameworkElement>();
        // A separator shows between two commands in sight on the left (or before "⋯"), and only one where several meet:
        // the commands between them went into "⋯".
        HashSet<FrameworkElement> ShownSeparators(bool moreShown)
        {
            var shown = new HashSet<FrameworkElement>();
            var seenItem = false;
            FrameworkElement? pending = null;
            foreach (var command in _commands.Where(command => !right.Contains(command.Element)))
            {
                if (command.Name.Length == 0) { if (seenItem) pending ??= command.Element; continue; }
                if (hidden.Contains(command.Element)) continue;
                if (pending is not null) { shown.Add(pending); pending = null; }
                seenItem = true;
            }
            if (pending is not null && moreShown) shown.Add(pending);
            return shown;
        }
        double Needed()
        {
            var moreShown = hidden.Count > 0;
            var separators = ShownSeparators(moreShown);
            var total = moreShown ? moreWidth : 0;
            foreach (var command in _commands)
            {
                if (command.Name.Length == 0) { if (separators.Contains(command.Element)) total += widths[command.Element]; continue; }
                if (!hidden.Contains(command.Element)) total += widths[command.Element];
            }
            // (some room between the two sides)
            return total + 8;
        }
        foreach (var command in _commands.Where(command => command.GivesUp > 0).OrderBy(command => command.GivesUp))
        {
            if (Needed() <= width) break;
            hidden.Add(command.Element);
        }
        var showMore = hidden.Count > 0;
        var shownSeparators = ShownSeparators(showMore);
        foreach (var command in _commands)
        {
            var shown = command.Name.Length == 0 ? shownSeparators.Contains(command.Element) : !hidden.Contains(command.Element);
            command.Element.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }
        _moreButton.Visibility = showMore ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The items of "⋯": the commands that did not fit the bar, in their order, greyed out as their buttons are.</summary>
    private List<Control> MoreMenuItems()
    {
        var items = new List<Control>();
        foreach (var command in _commands.Where(command => command.InMore is not null && command.Element.Visibility != Visibility.Visible))
        {
            var item = command.InMore!();
            item.IsEnabled = command.Element.IsEnabled;
            items.Add(item);
        }
        return items;
    }

    /// <summary>"⋯": a menu under it with the commands that did not fit (<see cref="MoreMenuItems"/>).</summary>
    private void ShowMoreMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var item in MoreMenuItems()) menu.Items.Add(item);
        if (menu.Items.Count == 0) return;
        OpenMenu(anchor, menu);
    }

    /// <summary>
    /// The window's width changed (a drag of an edge or a corner, many times a second): the search box narrows or widens
    /// (<see cref="SearchBoxWidthFor"/>), the command bar gives commands up to "⋯" or takes them back, the tabs' headers
    /// get their new widths in place (<see cref="FitTabsToWidth"/>: nothing is built again) and the folders' pane keeps
    /// to half the window.
    /// </summary>
    private void FitHeaderToWidth()
    {
        var width = WindowWidthNow;
        if (_searchBox is not null) _searchBox.Width = SearchBoxWidthFor(width);
        // (the bar's margins, 8 DIP on each side)
        LayoutCommandBar(Math.Max(0, width - 16));
        FitTabsToWidth();
        FitTreeWidth();
    }

    /// <summary>"新規作成 ▾": a new folder, or files and folders of this PC uploaded here (encrypted as they are read).</summary>
    private void ShowCreateMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var item in CreateMenuItems()) menu.Items.Add(item);
        OpenMenu(anchor, menu);
    }

    /// <summary>The items of "新規作成 ▾" (and of the list's "新規作成 ›"): フォルダー (Ctrl+Shift+N), then ファイルを追加… and フォルダーを追加….</summary>
    internal IReadOnlyList<Control> CreateMenuItems()
    {
        var writable = !_pane.ShowsSearch && _pane.Problem is null && _pane.FsId.Length > 0 && _fileSystems.ContainsKey(_pane.FsId);
        return
        [
            MenuItem(Loc.T("フォルダー"), () => _ = NewFolderAsync(), "\uE8F4", writable, "Ctrl+Shift+N", badge: "\uE710"),
            new Separator(),
            MenuItem(Loc.T("ファイルを追加…"), () => _ = AddFilesAsync(folders: false), "\uE898", writable, tone: IconTone.Accent),
            MenuItem(Loc.T("フォルダーを追加…"), () => _ = AddFilesAsync(folders: true), "\uE8B7", writable, tone: IconTone.Accent)
        ];
    }

    /// <summary>
    /// "並べ替え ▾", as Windows 11's menu with only what is needed: the column (名前 / 更新日時 / 種類 / サイズ) and the
    /// direction (昇順 / 降順), the one in use marked by a small dot.
    /// </summary>
    private void ShowSortMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var item in SortMenuItems()) menu.Items.Add(item);
        OpenMenu(anchor, menu);
    }

    /// <summary>The items of "並べ替え ▾" (and of the list's "並べ替え ›").</summary>
    internal IReadOnlyList<Control> SortMenuItems()
    {
        var items = new List<Control>();
        void Sort(string text, string key) => items.Add(Radio(text, _pane.SortColumn == key, () =>
        {
            if (_pane.SortColumn != key) { _pane.SortColumn = key; _pane.SortDescending = false; }
            Render(_pane);
        }));
        Sort(Loc.T("名前"), "Name");
        Sort(Loc.T("更新日時"), "Modified");
        Sort(Loc.T("種類"), "Type");
        Sort(Loc.T("サイズ"), "Size");
        items.Add(new Separator());
        items.Add(Radio(Loc.T("昇順"), !_pane.SortDescending, () => { _pane.SortDescending = false; Render(_pane); }));
        items.Add(Radio(Loc.T("降順"), _pane.SortDescending, () => { _pane.SortDescending = true; Render(_pane); }));
        return items;
    }

    /// <summary>The views of "表示 ▾" (as Windows 11's, with its keys Ctrl+Shift+1…7): the setting's value, words and glyph.</summary>
    internal static readonly IReadOnlyList<(string Mode, string Glyph)> ViewModes =
    [
        ("ExtraLargeIcons", ""), ("LargeIcons", ""), ("MediumIcons", ""), ("SmallIcons", ""),
        ("List", ""), ("Details", ""), ("Tiles", "")
    ];

    /// <summary>The views from the smallest to the largest, as Ctrl + the mouse wheel goes through them (as Windows 11's).</summary>
    internal static readonly IReadOnlyList<string> ZoomOrder = ["Details", "List", "SmallIcons", "MediumIcons", "LargeIcons", "ExtraLargeIcons"];

    /// <summary>
    /// The view one step larger (<paramref name="larger"/>, the wheel turned up) or smaller than <paramref name="mode"/>:
    /// 詳細 → 一覧 → 小 → 中 → 大 → 特大アイコン and back, stopping at both ends; 並べて表示 goes to 小アイコン (larger) or 詳細 (smaller).
    /// </summary>
    internal static string ZoomView(string mode, bool larger)
    {
        if (mode == "Tiles") return larger ? "SmallIcons" : "Details";
        var index = Math.Max(0, ZoomOrder.ToList().IndexOf(NormalizeView(mode)));
        return ZoomOrder[Math.Clamp(index + (larger ? 1 : -1), 0, ZoomOrder.Count - 1)];
    }

    private void Zoom(bool larger)
    {
        var next = ZoomView(ViewMode, larger);
        if (next != ViewMode) SetViewMode(next);
    }

    private static string ViewName(string mode) => mode switch
    {
        "ExtraLargeIcons" => Loc.T("特大アイコン"),
        "LargeIcons" => Loc.T("大アイコン"),
        "MediumIcons" => Loc.T("中アイコン"),
        "SmallIcons" => Loc.T("小アイコン"),
        "List" => Loc.T("一覧"),
        "Tiles" => Loc.T("並べて表示"),
        _ => Loc.T("詳細")
    };

    /// <summary>A view saved in the settings, or "Details" for one this version does not know.</summary>
    internal static string NormalizeView(string? mode) => ViewModes.Any(view => view.Mode == mode) ? mode! : "Details";

    private string ViewMode => NormalizeView(_settings.ExplorerViewMode);

    /// <summary>
    /// "表示 ▾", as Windows 11's File Explorer with only what is needed: the seven views (特大アイコン … 並べて表示, the one
    /// shown marked by a small dot; their keys Ctrl+Shift+1…7 work without being written there), and "表示 ›" with the
    /// navigation pane, the compact view, the item check boxes, the files' extensions and the hidden items. Each choice is
    /// saved at once and kept for the next start.
    /// </summary>
    private void ShowViewMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var item in ViewMenuItems()) menu.Items.Add(item);
        OpenMenu(anchor, menu);
    }

    /// <summary>The items of "表示 ▾" (<see cref="ShowViewMenu"/>).</summary>
    internal IReadOnlyList<Control> ViewMenuItems()
    {
        var items = new List<Control>();
        var current = ViewMode;
        foreach (var (mode, glyph) in ViewModes)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock { Text = glyph, FontFamily = CryptDriveWindow.IconFont, FontSize = 14, Width = 16, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = ViewName(mode), VerticalAlignment = VerticalAlignment.Center });
            var item = new MenuItem { Header = content, Icon = Dot(mode == current), Tag = mode };
            System.Windows.Automation.AutomationProperties.SetName(item, ViewName(mode));
            item.Click += (_, _) => SetViewMode(mode);
            items.Add(item);
        }
        items.Add(new Separator());
        var show = new MenuItem { Header = Loc.T("表示項目"), Icon = Dot(false) };
        show.Items.Add(Checked(Loc.T("ナビゲーション ウィンドウ"), _settings.ExplorerNavigationPane, () => SaveView(settings => settings with { ExplorerNavigationPane = !settings.ExplorerNavigationPane })));
        show.Items.Add(Checked(Loc.T("コンパクト ビュー"), _settings.ExplorerCompactView, () => SaveView(settings => settings with { ExplorerCompactView = !settings.ExplorerCompactView })));
        show.Items.Add(new Separator());
        show.Items.Add(Checked(Loc.T("項目チェック ボックス"), _settings.ExplorerItemCheckBoxes, () => SaveView(settings => settings with { ExplorerItemCheckBoxes = !settings.ExplorerItemCheckBoxes })));
        show.Items.Add(Checked(Loc.T("ファイル名拡張子"), _settings.ExplorerFileExtensions, () => SaveView(settings => settings with { ExplorerFileExtensions = !settings.ExplorerFileExtensions })));
        show.Items.Add(Checked(Loc.T("隠しファイル"), _settings.ExplorerHiddenItems, () => SaveView(settings => settings with { ExplorerHiddenItems = !settings.ExplorerHiddenItems })));
        items.Add(show);
        return items;
    }

    /// <summary>The small dot before the choice in use (Windows 11's radio mark in a menu); empty room before the others.</summary>
    private static TextBlock Dot(bool on) => new() { Text = on ? "●" : "", FontSize = 7, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>A menu item of a choice among several, marked by a small dot when it is the one in use.</summary>
    private static MenuItem Radio(string text, bool on, Action click)
    {
        var item = new MenuItem { Header = text, Icon = Dot(on), Tag = on };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>"ナビゲーション ウィンドウ": the folders' pane and its splitter are shown, or taken away (the list then has the whole width).</summary>
    private void ApplyNavigationPane()
    {
        if (_treeColumn is null) return;
        var shown = _settings.ExplorerNavigationPane;
        var visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        _tree.Visibility = visibility;
        if (_treeHost is not null) _treeHost.Visibility = visibility;
        if (_treeDivider is not null) _treeDivider.Visibility = visibility;
        if (_treeSplitter is not null) _treeSplitter.Visibility = visibility;
        if (shown)
        {
            _treeColumn.MinWidth = TreeMinWidth;
            if (_treeColumn.Width.Value <= 0) _treeColumn.Width = _treeWidthShown;
        }
        else
        {
            if (_treeColumn.Width.Value > 0) _treeWidthShown = _treeColumn.Width;
            _treeColumn.MinWidth = 0;
            _treeColumn.Width = new GridLength(0);
        }
    }

    /// <summary>
    /// The height of a row of the folders' pane: 28 DIP (22 in the compact view), plus 1 DIP above and below, so a row
    /// every 30 DIP (24), as Windows 11's navigation pane.
    /// </summary>
    private double TreeRowHeight => _settings.ExplorerCompactView ? CompactRowHeight : RowHeight;

    /// <summary>The height of a row of the details: 28 DIP at least (22 in the compact view), as Windows 11's File Explorer.</summary>
    private double ListRowHeight => _settings.ExplorerCompactView ? CompactRowHeight : RowHeight;

    /// <summary>The rows of the folders' pane and of the details (DIP), as Windows 11's: normal and compact.</summary>
    internal const double RowHeight = 28, CompactRowHeight = 22;

    /// <summary>The rows' heights as resources, which the tree's rows and the list's rows follow (the compact view).</summary>
    private void ApplyRowHeights()
    {
        Resources[TreeRowHeightKey] = TreeRowHeight;
        Resources[ListRowHeightKey] = ListRowHeight;
        // (the compact view packs the rows to its height; otherwise they are as tall as their contents need, 28 DIP at least)
        Resources[ListRowFixedHeightKey] = _settings.ExplorerCompactView ? ListRowHeight : double.NaN;
    }

    private const string TreeRowHeightKey = "PlainDriveTreeRowHeight", ListRowHeightKey = "PlainDriveListRowHeight", ListRowFixedHeightKey = "PlainDriveListRowFixedHeight";

    private void SetViewMode(string mode) => SaveView(settings => settings with { ExplorerViewMode = NormalizeView(mode) });

    /// <summary>A choice of "表示 ▾": saved at once (kept for the next start), and the list (and the tree, for hidden items) drawn again.</summary>
    private void SaveView(Func<AppSettings, AppSettings> change)
    {
        var before = _settings;
        AppSettings changed;
        try { changed = AppSettings.Update(change); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // (shown as chosen now; kept for the next start once the file can be written)
            Console.Error.WriteLine($"Could not save the explorer's view: {CryptDrive.Windows.AppLog.Describe(error)}");
            changed = change(AppSettings.Load());
        }
        _settings = EffectiveSettings(changed);
        CommitRename();
        ApplyView();
        ApplyNavigationPane();
        if (before.ExplorerHiddenItems != changed.ExplorerHiddenItems)
        {
            // (what is known of the folders stays, so no "›" goes and comes back: it is only looked at again)
            BuildTree();
            foreach (var location in _hasFolders.Keys.ToArray()) _ = CheckFoldersAsync(location, again: true);
        }
        Render(_pane);
        // (the list keeps the keys after a choice in the menu or the status bar: Ctrl+A, Shift+↓, the selection rectangle)
        if (IsVisible && _list.IsVisible) _list.Focus();
    }

    /// <summary>A small button of the status bar's right end ("詳細", "大アイコン"), lit while its view is shown.</summary>
    private Border ViewToggle(string glyph, string tip, string mode)
    {
        var button = ModernChrome.IconButton(glyph, tip, () => SetViewMode(mode), 26);
        ((TextBlock)button.Content).FontSize = 13;
        button.Height = 22;
        var back = new Border { Child = button, CornerRadius = new CornerRadius(4), Margin = new Thickness(2, 0, 0, 0) };
        _viewToggles.Add((back, mode));
        UpdateViewToggles();
        return back;
    }

    private void UpdateViewToggles()
    {
        foreach (var (back, mode) in _viewToggles)
            if (mode == ViewMode) back.SetResourceReference(Border.BackgroundProperty, RowSelectedBrushKey);
            else back.Background = Brushes.Transparent;
    }

    /// <summary>
    /// Opens a command-bar dropdown menu under <paramref name="anchor"/> using standard WPF Popup placement without
    /// attaching <see cref="FrameworkElement.ContextMenuProperty"/> (which steals right-click context menu behavior and
    /// conflicts with PlacementMode.Bottom). Re-clicking the same anchor toggles it closed; only one command menu is open.
    /// </summary>
    internal ContextMenu? OpenCommandMenuForTesting => _openCommandMenu;

    internal void OpenMenu(Button anchor, ContextMenu menu)
    {
        var sameAnchor = ReferenceEquals(_openCommandAnchor, anchor);
        if (_openCommandMenu is { IsOpen: true } previous)
        {
            previous.IsOpen = false;
            if (sameAnchor) return;
        }
        if (sameAnchor && Environment.TickCount64 - _commandMenuClosedAt < 200) return;

        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.StaysOpen = false;
        Compact(menu);

        _openCommandMenu = menu;
        _openCommandAnchor = anchor;
        RoutedEventHandler? onUnloaded = null;
        onUnloaded = (_, _) => { if (ReferenceEquals(_openCommandMenu, menu) && menu.IsOpen) menu.IsOpen = false; };
        anchor.Unloaded += onUnloaded;
        menu.Closed += (_, _) =>
        {
            anchor.Unloaded -= onUnloaded;
            if (ReferenceEquals(_openCommandMenu, menu))
            {
                _openCommandMenu = null;
                _commandMenuClosedAt = Environment.TickCount64;
            }
        };
        menu.IsOpen = true;
    }

    /// <summary>
    /// A menu item that is on or off ("表示 ›": ナビゲーション ウィンドウ, コンパクト ビュー, 項目チェック ボックス, ファイル名拡張子,
    /// 隠しファイル), marked by a tick when it is on (<see cref="Tick"/>), as Windows 11's menus. The Fluent theme draws
    /// its own check mark only for a checkable item (which would also flip itself on a click before the setting is
    /// saved): the tick is the item's icon instead. IsChecked (and the Tag) still say the state to screen readers and
    /// the tests.
    /// </summary>
    private static MenuItem Checked(string text, bool ticked, Action click)
    {
        var item = new MenuItem { Header = text, IsCheckable = false, IsChecked = ticked, Icon = Tick(ticked), Tag = ticked };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>The tick before an item that is on (Segoe Fluent Icons' check mark, 11 DIP); empty room before one that is off.</summary>
    internal static TextBlock Tick(bool on) => new()
    {
        Text = on ? "\uE73E" : "", FontFamily = CryptDriveWindow.IconFont, FontSize = 11,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center
    };

    /// <summary>A button of the address row (← → ↑ ↻), as Windows 11 24H2's: 40 × 32 DIP, its glyph 12 DIP.</summary>
    private static Button NavigationButton(string glyph, string tip, Action click)
    {
        var button = ModernChrome.IconButton(glyph, tip, click, NavigationButtonSize);
        ((TextBlock)button.Content).FontSize = NavigationGlyphSize;
        button.Height = NavigationButtonHeight;
        return button;
    }

    // (each cache is the UI thread's own: a template made on one thread cannot be used on another)
    [ThreadStatic] private static ControlTemplate? _commandTemplate;

    /// <summary>
    /// A command of the bar: a glyph, its words (when given) and a small chevron for a menu, subtle until pointed at, as
    /// Windows 11's command bar. One without words says what it does in its tooltip (and to screen readers).
    /// </summary>
    private static Button CommandButton(string glyph, string? text, string tip, Action click, bool dropDown = false)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new TextBlock { Text = glyph, FontFamily = CryptDriveWindow.IconFont, FontSize = CommandGlyphSize, VerticalAlignment = VerticalAlignment.Center };
        // (the "new" plus is drawn in the accent colour, as Windows 11's)
        if (glyph == "\uECC8") icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        content.Children.Add(icon);
        if (text is not null) content.Children.Add(new TextBlock { Text = text, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        if (dropDown) content.Children.Add(new TextBlock { Text = "\uE70D", FontFamily = CryptDriveWindow.IconFont, FontSize = 8, Opacity = 0.75, Margin = new Thickness(6, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Content = content, Height = CommandButtonHeight, MinWidth = CommandButtonMinWidth, FontSize = ExplorerFontSize,
            Padding = new Thickness(text is null ? 8 : 12, 0, text is null ? 8 : 12, 0), Margin = new Thickness(0, 0, CommandButtonGap, 0), ToolTip = tip,
            Template = _commandTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
                  <Border x:Name="Back" Background="Transparent" CornerRadius="4" Padding="{TemplateBinding Padding}">
                    <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorSecondaryBrush}"/></Trigger>
                    <Trigger Property="IsPressed" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorTertiaryBrush}"/></Trigger>
                    <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.4"/></Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
                """)
        };
        System.Windows.Automation.AutomationProperties.SetName(button, text ?? tip);
        button.Click += (_, _) => click();
        return button;
    }

    // ---------------------------------------------------------------- tabs

    internal const double MinTabWidth = 100, MaxTabWidth = 240, TabArrowWidth = 28;
    internal const double TreeMinWidth = 150;

    /// <summary>
    /// How wide each tab is in a window <paramref name="windowWidth"/> wide with <paramref name="count"/> tabs, as Windows
    /// 11's File Explorer: shared out between 100 and 240 DIP, and never past the room left of "+", the strip that drags the
    /// window and the caption buttons. More tabs than fit at 100 DIP scroll sideways (<paramref name="windowWidth"/> then
    /// gives the room the strip shows, with the arrows at its ends).
    /// </summary>
    internal static (double TabWidth, bool Overflow, double Viewport) TabLayout(double windowWidth, int count)
    {
        // (the left margin, "+", at least 48 DIP of strip to drag the window, and the three caption buttons)
        var room = Math.Max(MinTabWidth, windowWidth - 8 - 36 - 48 - 46 * 3);
        count = Math.Max(1, count);
        var width = Math.Clamp(room / count - 2, MinTabWidth, MaxTabWidth);
        var overflow = (width + 2) * count > room + 0.5;
        var viewport = overflow ? Math.Max(MinTabWidth + 2, room - 2 * TabArrowWidth) : (width + 2) * count;
        return (width, overflow, viewport);
    }

    /// <summary>How long a tab takes to open or close (Chromium's TabContainer: its BoundsAnimator's 200 ms).</summary>
    internal static readonly TimeSpan TabAnimationDuration = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Whether a tab opened or closed now slides (as Chromium's tabs: only in a window on the screen, and only while
    /// Windows' "animation effects" are on). Otherwise, and for the first tab of a new window, the strip is drawn at
    /// once, with nothing left to wait for.
    /// </summary>
    private bool AnimatesTabs => AnimateTabsForTesting ?? (IsVisible && SystemParameters.ClientAreaAnimation);

    /// <summary>
    /// A tab's width (or opacity) sliding from <paramref name="from"/> to <paramref name="to"/> in 200 ms, quick at first
    /// and slowing down (Chromium's gfx::Tween::EASE_OUT, 1 − (1 − t)²: a quadratic ease-out).
    /// </summary>
    internal static DoubleAnimation TabAnimation(double from, double to, FillBehavior fill = FillBehavior.Stop) => new(from, to, TabAnimationDuration)
    {
        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        FillBehavior = fill
    };

    /// <summary>
    /// The tabs in the title bar, each as wide as <see cref="TabLayout"/> says. A tab just opened grows from nothing to
    /// its width while it fades in (its icon and name uncovered from the left, as a curtain, not squeezed), and a tab
    /// just closed shrinks to nothing and fades where it was (no longer a tab: never clicked, and gone from the strip
    /// once it is shut), while the other tabs slide to their new widths; "+" beside the strip follows them, as in
    /// Chromium's tab strip (StartInsertTabAnimation / StartRemoveTabAnimation). Built again mid-way, the strip stops
    /// what was sliding and takes away the closed headers.
    /// </summary>
    private void BuildTabs()
    {
        var change = _tabChange;
        _tabChange = default;
        var animate = (change.Opened is not null || change.Closed is not null) && AnimatesTabs;
        var before = _tabHeaders.ToDictionary(pair => pair.Key, pair => pair.Value.ActualWidth);
        var closing = change.Closed is not null && _tabHeaders.TryGetValue(change.Closed, out var shut) ? shut : null;
        foreach (var old in _tabStrip.Children.OfType<FrameworkElement>())
        {
            old.BeginAnimation(WidthProperty, null);
            old.BeginAnimation(OpacityProperty, null);
            old.BeginAnimation(MarginProperty, null);
        }
        _tabStrip.Children.Clear();
        _closingHeaders.Clear();
        _tabHeaders.Clear();
        var (width, overflow, viewport) = TabLayout(WindowWidthNow, _tabs.Count);
        Border? selected = null;
        foreach (var tab in _tabs)
        {
            var header = TabHeader(tab, width);
            TabHeadersMadeForTesting++;
            _tabHeaders[tab] = header;
            if (ReferenceEquals(tab, _pane)) selected = header;
            _tabStrip.Children.Add(header);
            if (!animate) continue;
            if (ReferenceEquals(tab, change.Opened))
            {
                // (the contents keep their final width, left-aligned and clipped: uncovered, never squeezed)
                header.ClipToBounds = true;
                if (header.Child is FrameworkElement inside) { inside.Width = width - header.Padding.Left - header.Padding.Right; inside.HorizontalAlignment = HorizontalAlignment.Left; }
                header.BeginAnimation(WidthProperty, TabAnimation(0, width));
                header.BeginAnimation(OpacityProperty, TabAnimation(0, 1));
            }
            else if (before.TryGetValue(tab, out var was) && was > 0 && Math.Abs(was - width) > 0.5)
                header.BeginAnimation(WidthProperty, TabAnimation(was, width));
        }
        if (animate && closing is not null && closing.ActualWidth > 0)
        {
            var was = closing.ActualWidth;
            closing.IsHitTestVisible = false;
            closing.ClipToBounds = true;
            closing.ToolTip = null;
            closing.ContextMenu = null;
            if (closing.Child is FrameworkElement inside) { inside.Width = Math.Max(0, was - closing.Padding.Left - closing.Padding.Right); inside.HorizontalAlignment = HorizontalAlignment.Left; }
            _closingHeaders.Add(closing);
            _tabStrip.Children.Insert(Math.Clamp(change.Index, 0, _tabStrip.Children.Count), closing);
            // (held at nothing until it is taken away, so it never comes back for a frame)
            var shrink = TabAnimation(was, 0, FillBehavior.HoldEnd);
            shrink.Completed += (_, _) =>
            {
                if (!_closingHeaders.Remove(closing)) return;
                _tabStrip.Children.Remove(closing);
                UpdateTabArrows();
            };
            closing.BeginAnimation(WidthProperty, shrink);
            closing.BeginAnimation(OpacityProperty, TabAnimation(closing.Opacity, 0, FillBehavior.HoldEnd));
            closing.BeginAnimation(MarginProperty, new ThicknessAnimation(closing.Margin, new Thickness(0), TabAnimationDuration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd
            });
        }
        _tabScroller.MaxWidth = overflow ? viewport : double.PositiveInfinity;
        if (_tabsBack is not null) _tabsBack.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        if (_tabsForward is not null) _tabsForward.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        // (the tab shown is scrolled into sight)
        if (overflow && selected is not null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { selected.BringIntoView(); UpdateTabArrows(); });
        UpdateTabArrows();
    }

    /// <summary>
    /// The tabs follow the window's width while an edge or a corner is dragged: the headers that are there get their new
    /// width in place, and the strip its room and its arrows. Nothing is made again (no header, no icon decoded), so the
    /// drag stays smooth; only when the headers drawn are not the tabs' (one just opened or closed still sliding), the
    /// strip is built again (<see cref="BuildTabs"/>).
    /// </summary>
    private void FitTabsToWidth()
    {
        if (_closingHeaders.Count > 0 || _tabHeaders.Count != _tabs.Count || _tabs.Any(tab => !_tabHeaders.ContainsKey(tab)))
        {
            BuildTabs();
            return;
        }
        var (width, overflow, viewport) = TabLayout(WindowWidthNow, _tabs.Count);
        foreach (var header in _tabHeaders.Values)
        {
            // (a tab still growing in takes its width now: the animation would end at the old one)
            if (header.HasAnimatedProperties) { header.BeginAnimation(WidthProperty, null); header.BeginAnimation(OpacityProperty, null); }
            if (Math.Abs(header.Width - width) > 0.01) header.Width = width;
            if (header.Child is FrameworkElement inside && !double.IsNaN(inside.Width)) { inside.ClearValue(WidthProperty); inside.HorizontalAlignment = HorizontalAlignment.Stretch; }
        }
        _tabScroller.MaxWidth = overflow ? viewport : double.PositiveInfinity;
        var arrows = overflow ? Visibility.Visible : Visibility.Collapsed;
        if (_tabsBack is not null && _tabsBack.Visibility != arrows) _tabsBack.Visibility = arrows;
        if (_tabsForward is not null && _tabsForward.Visibility != arrows) _tabsForward.Visibility = arrows;
        UpdateTabArrows();
    }

    /// <summary>Scrolls the tabs by about one tab (the arrows at the strip's ends).</summary>
    private void ScrollTabs(int direction)
    {
        _tabScroller.ScrollToHorizontalOffset(_tabScroller.HorizontalOffset + direction * (MinTabWidth + 2) * 1.5);
        UpdateTabArrows();
    }

    private void UpdateTabArrows()
    {
        if (_tabsBack is not null) _tabsBack.IsEnabled = _tabScroller.HorizontalOffset > 0.5;
        if (_tabsForward is not null) _tabsForward.IsEnabled = _tabScroller.HorizontalOffset < _tabScroller.ScrollableWidth - 0.5;
    }

    /// <summary>The folders' pane never takes more than half the window (nor less than 150 DIP).</summary>
    private void FitTreeWidth()
    {
        if (_treeColumn is null) return;
        _treeColumn.MaxWidth = Math.Max(TreeMinWidth, WindowWidthNow * 0.5);
    }

    private string TabTitle(ExplorerPane tab) => tab.FsId.Length == 0 ? Loc.T("ドライブ") : tab.Path.Length == 0 ? RootName(tab.FsId) : Vault.VaultStorage.Name(tab.Path);

    private Border TabHeader(ExplorerPane tab, double width)
    {
        var selected = ReferenceEquals(tab, _pane);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new Image { Source = tab.Path.Length == 0 ? CryptDriveWindow.AppIconImage : ShellIcons.Icon("folder", true), Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        RenderOptions.SetBitmapScalingMode(grid.Children[^1], BitmapScalingMode.HighQuality);
        var text = new TextBlock { Text = TabTitle(tab), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var close = ModernChrome.IconButton("", Loc.T("タブを閉じる (Ctrl+W)"), () => CloseTab(tab), TabCloseSize);
        ((TextBlock)close.Content).FontSize = 9;
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);
        var header = new Border
        {
            Child = grid, Width = width, Height = TabHeight, Padding = new Thickness(10, 0, 4, 0), Margin = new Thickness(0, 0, 2, 0),
            CornerRadius = new CornerRadius(7, 7, 0, 0), BorderThickness = new Thickness(1, 1, 1, 0),
            ToolTip = tab.FsId.Length == 0 ? null : RealPath(tab.Location)
        };
        if (selected)
        {
            header.SetResourceReference(Border.BackgroundProperty, AddressLayerBrushKey);
            header.SetResourceReference(Border.BorderBrushProperty, ActiveTabBorderBrushKey);
        }
        else
        {
            header.Background = Brushes.Transparent;
            header.BorderBrush = Brushes.Transparent;
            header.MouseEnter += (_, _) => header.SetResourceReference(Border.BackgroundProperty, InactiveTabHoverBrushKey);
            header.MouseLeave += (_, _) => header.Background = Brushes.Transparent;
        }
        WindowChrome.SetIsHitTestVisibleInChrome(header, true);
        header.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 1) SwitchTo(tab); };
        header.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) CloseTab(tab); };
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem(Loc.T("新しいタブ"), () => NewTab(), keys: "Ctrl+T"));
        menu.Items.Add(MenuItem(Loc.T("タブを複製"), () => NewTab(tab.Location)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem(Loc.T("タブを閉じる"), () => CloseTab(tab), keys: "Ctrl+W"));
        menu.Items.Add(MenuItem(Loc.T("他のタブを閉じる"), () => { foreach (var other in _tabs.Where(other => !ReferenceEquals(other, tab)).ToArray()) CloseTab(other); }));
        header.ContextMenu = Compact(menu);
        // Items dragged onto a tab go into the folder it shows (bound to that tab's verified directory key, P1-11b).
        AttachDropTarget(header, () => tab.Location, targetTab: tab);
        return header;
    }

    private void NewTab(ExplorerLocation? location = null, string? selectItemPath = null)
    {
        var tab = new ExplorerPane(location ?? new ExplorerLocation(_pane.FsId.Length > 0 ? _pane.FsId : FirstVaultId() ?? "", location?.Path ?? ""))
        {
            PendingSelect = selectItemPath
        };
        _tabs.Insert(_tabs.IndexOf(_pane) + 1, tab);
        // (it grows into its place: see BuildTabs)
        _tabChange = (tab, null, -1);
        SwitchTo(tab);
    }

    /// <summary>
    /// "新しいウィンドウで開く" (Ctrl+N): the folder in another explorer window, as Windows Explorer opens one. The host
    /// opens it (<see cref="ExplorerHost.OpenNewWindow"/>); without one, a window with the same host is opened here.
    /// </summary>
    internal void OpenInNewWindow(ExplorerLocation location)
    {
        if (_host.OpenNewWindow is { } open) { open(location); return; }
        var window = new VaultExplorerWindow(_host, location.FsId.Length > 0 ? location.FsId : null, location.Path);
        if (WindowState == WindowState.Normal)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = Left + 32;
            window.Top = Top + 32;
        }
        window.Show();
    }

    /// <summary>
    /// Opens a vault (or a folder of it) in a new tab, or brings forward the tab that shows it. With
    /// <paramref name="selectItemPath"/> (an item of that folder: the notification area's 📁), the item is selected and
    /// scrolled into sight once the folder is drawn with it (the folder is listed again, so an item that just arrived is there).
    /// </summary>
    public void OpenLocation(string? vaultId, string path = "", string? selectItemPath = null)
    {
        _settings = LoadEffectiveSettings();
        var target = new ExplorerLocation(vaultId ?? FirstVaultId() ?? "", path);
        if (_tabs.FirstOrDefault(tab => tab.Location == target) is { } open)
        {
            if (selectItemPath is not null) { open.ClearSearch(); open.Filter = ""; }
            open.PendingSelect = selectItemPath;
            SwitchTo(open, reload: selectItemPath is not null);
            return;
        }
        // The first start with nothing chosen yet: the tab shows the vault.
        if (_tabs.Count == 1 && _pane.FsId.Length == 0)
        {
            _pane.Go(target, remember: false);
            _pane.PendingSelect = selectItemPath;
            SwitchTo(_pane, reload: true);
            return;
        }
        NewTab(target, selectItemPath);
    }

    private void SwitchTo(ExplorerPane tab, bool reload = false)
    {
        _addressCancel?.Cancel();
        CommitRename();
        var changed = !ReferenceEquals(tab, _pane);
        _pane = tab;
        BuildTabs();
        // (a search of the tab left behind stops; the tab shown searches again if its results are not complete)
        CancelSearch();
        _search.Text = tab.Filter;
        if (changed || reload || tab.Items.Count == 0 && tab.Problem is null) _ = LoadAsync(tab);
        else Render(tab);
        if (tab.ShowsSearch && (tab.Searching || tab.SearchResults is null || tab.SearchLocation != tab.Location || tab.SearchQuery != tab.Query)) StartSearch(tab, keepShown: true);
    }

    /// <summary>
    /// Closes a tab: it is no tab any more at once (the tab next to it shown at once when it was the one shown; the
    /// window closes with its last tab), and its header slides shut where it was (see <see cref="BuildTabs"/>).
    /// </summary>
    private void CloseTab(ExplorerPane tab)
    {
        tab.LoadCancel?.Cancel();
        if (ReferenceEquals(tab, _pane)) CancelSearch();
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;
        _tabs.RemoveAt(index);
        if (_tabs.Count == 0) { Close(); return; }
        _tabChange = (null, tab, index);
        if (ReferenceEquals(tab, _pane)) SwitchTo(_tabs[Math.Min(index, _tabs.Count - 1)]);
        else BuildTabs();
    }

    // ---------------------------------------------------------------- the vaults

    /// <summary>The vault's file system, opened with its key; null when it is locked (or cannot be used now).</summary>
    private async Task<IVaultFileSystem?> FileSystemAsync(string fsId)
    {
        if (_fileSystems.TryGetValue(fsId, out var open)) return open;
        var key = (fsId, _lockCounts.GetValueOrDefault(fsId), NativeUnlock.Epoch(fsId));
        if (_opening.TryGetValue(key, out var pending)) return await pending;
        var task = OpenFileSystemAsync(fsId, key.Item2, key.Item3);
        _opening[key] = task;
        try { return await task; }
        finally
        {
            if (_opening.TryGetValue(key, out var current) && ReferenceEquals(current, task))
                _opening.Remove(key);
        }
    }

    private async Task<IVaultFileSystem?> OpenFileSystemAsync(string fsId, int locks, long epoch)
    {
        if (await NewFileSystemAsync(fsId) is not { } fileSystem) return null;
        // Opened with a copy of the vault's key, which took a moment (the key is checked against the vault). The window
        // may have been closed meanwhile, or the vault locked (or locked and unlocked again): then this copy of the key
        // is nobody's, and is wiped here instead of staying in a window that will never close it.
        if (_closed || _lockCounts.GetValueOrDefault(fsId) != locks || NativeUnlock.Epoch(fsId) != epoch || !NativeUnlock.HasKeyInMemory(fsId))
        {
            StopListening(fileSystem);
            await fileSystem.DisposeAsync();
            return null;
        }
        if (_fileSystems.Remove(fsId, out var before))
        {
            StopListening(before);
            await before.DisposeAsync();
        }
        if (_closed || _lockCounts.GetValueOrDefault(fsId) != locks || NativeUnlock.Epoch(fsId) != epoch || !NativeUnlock.HasKeyInMemory(fsId))
        {
            StopListening(fileSystem);
            await fileSystem.DisposeAsync();
            return null;
        }
        _fileSystems[fsId] = fileSystem;
        return fileSystem;
    }

    /// <summary>Opens the drive file system (null when disconnected or signed out).</summary>
    private async Task<IVaultFileSystem?> NewFileSystemAsync(string fsId, bool listen = true)
    {
        if (IsDemoVault(fsId) && (!DemoVault.IsReadyForCurrentLanguage || !NativeUnlock.IsConnected(DemoVault.Profile)))
        {
            await DemoVault.EnsureInitializedAndUnlockedAsync();
            if (_closed) return null;
            _settings = LoadEffectiveSettings();
        }
        if (VaultOf(fsId) is not { } vault || !Google.GoogleAccount.IsVaultAccountSignedIn(vault)) return null;
        if (!NativeUnlock.IsConnected(vault)) return null;
        IVaultFileSystem? fileSystem = null;
        try
        {
            if (WhileOpeningForTesting is { } opening) await opening();
            fileSystem = Vault.DriveBackendFactory.OpenFileSystem(vault, session: null,
                folder => _host.ProviderFor(vault.Id) is { } provider ? provider.RefreshDirectoryAsync(folder) : Task.CompletedTask);
            if (listen) Listen(fileSystem, vault.Id);
            var ready = fileSystem;
            fileSystem = null;
            return ready;
        }
        finally
        {
            if (fileSystem is not null)
            {
                StopListening(fileSystem);
                await fileSystem.DisposeAsync();
            }
        }
    }

    private async Task<IVaultFileSystem?> TransferFileSystemAsync(string fsId, bool listen = false)
    {
        var locks = _lockCounts.GetValueOrDefault(fsId);
        if (await NewFileSystemAsync(fsId, listen) is not { } fileSystem) return null;
        if (_lockCounts.GetValueOrDefault(fsId) != locks || !NativeUnlock.HasKeyInMemory(fsId))
        {
            if (listen) StopListening(fileSystem);
            await fileSystem.DisposeAsync();
            return null;
        }
        return fileSystem;
    }

    /// <summary>For the tests: runs while a drive is being opened (a disconnect may come meanwhile).</summary>
    internal Func<Task>? WhileOpeningForTesting { get; set; }

    /// <summary>For the tests: the drive opened for one transfer (<see cref="TransferFileSystemAsync"/>), closed by the caller; null when disconnected meanwhile.</summary>
    internal async Task<IVaultFileSystem?> TransferFileSystemForTestingAsync(string fsId) => await TransferFileSystemAsync(fsId);

    private bool _closed;

    private readonly Dictionary<IVaultFileSystem, (Action<string> Changed, Action SearchRefreshed)> _listening = [];

    private void Listen(IVaultFileSystem fileSystem, string vaultId)
    {
        Action<string> changed = folder =>
        {
            Interlocked.Increment(ref _fileSystemCallbacks);
            if (!_closed) Dispatcher.BeginInvoke(() => { if (!_closed) ScheduleReload(vaultId, folder); });
        };
        Action refreshed = () =>
        {
            Interlocked.Increment(ref _fileSystemCallbacks);
            if (!_closed) Dispatcher.BeginInvoke(() => { if (!_closed) SearchAgain(vaultId); });
        };
        fileSystem.Changed += changed;
        fileSystem.SearchRefreshed += refreshed;
        lock (_listening) _listening[fileSystem] = (changed, refreshed);
    }

    /// <summary>Takes this window's handlers off a file system (or off all it opened).</summary>
    private void StopListening(IVaultFileSystem? only = null)
    {
        lock (_listening)
            foreach (var (fileSystem, (changed, refreshed)) in _listening.Where(pair => only is null || ReferenceEquals(pair.Key, only)).ToArray())
            {
                fileSystem.Changed -= changed;
                fileSystem.SearchRefreshed -= refreshed;
                _listening.Remove(fileSystem);
            }
    }

    /// <summary>The handlers this window has on file systems now (for the tests).</summary>
    internal int ListeningForTesting { get { lock (_listening) return _listening.Count; } }

    /// <summary>How often a file system called this window's handlers (for the tests: never once the window is closed, Opus 3).</summary>
    internal int FileSystemCallbacksForTesting => Volatile.Read(ref _fileSystemCallbacks);
    private int _fileSystemCallbacks;

    /// <summary>The file system this window opened for a drive (for the tests).</summary>
    internal IVaultFileSystem? FileSystemForTesting(string vaultId) => _fileSystems.GetValueOrDefault(vaultId);

    /// <summary>For the tests: injects a test file system (e.g. a gated stub) for a vault.</summary>
    internal void SetFileSystemForTesting(string vaultId, IVaultFileSystem fileSystem) => _fileSystems[vaultId] = fileSystem;

    /// <summary>For the tests: triggers DeleteSelectionAsync on the current selection.</summary>
    internal Task DeleteSelectionForTestingAsync() => DeleteSelectionAsync();

    /// <summary>For the tests: triggers RenameAsync on a path in the active pane.</summary>
    internal Task RenameForTestingAsync(string path, string newName) => RenameAsync(new VaultItemsRequest(_pane.FsId, [path], _pane.Path), newName);

    /// <summary>For the tests: triggers OpenInWindowsExplorerAsync on the active pane.</summary>
    internal Task OpenInWindowsExplorerForTestingAsync() => OpenInWindowsExplorerAsync();

    /// <summary>For the tests: triggers SaveSelectionAsync on the current selection.</summary>
    internal Task SaveSelectionForTestingAsync() => SaveSelectionAsync();

    /// <summary>For the tests: the modifier keys a key event is handled with (Windows' keyboard state otherwise), so real key events go through <see cref="OnPreviewKeyDown"/>.</summary>
    internal Func<ModifierKeys>? ModifiersForTesting { get; set; }

    private void OnUnlockChanged(string vaultId)
    {
        if (VaultOf(vaultId) is not { } vault) return;
        // (whether its key is in memory: asked without a request, on the window's thread)
        var locked = !NativeUnlock.HasKeyInMemory(vaultId);
        if (locked)
        {
            _lockCounts[vaultId] = _lockCounts.GetValueOrDefault(vaultId) + 1;
            if (_fileSystems.Remove(vaultId, out var fileSystem)) _ = CloseAfterTransfersAsync(vaultId, fileSystem);
            ForgetClipboardOf(vaultId);
            ClearClipboardItems(vaultId);
            // Nothing of a locked vault is kept in memory or left on the screen: its listings go with its key, and so do
            // the words searched for, what was found, the folder each tab was in and where it had been (all of them
            // names of the vault's files and folders).
            ForgetListings(vaultId);
            ClearOptimisticState(vaultId);
            _treeExpanded.RemoveWhere(location => location.FsId == vaultId);
            CancelSearchIfOf(vaultId);
            foreach (var key in _reloads.Keys.Where(key => key.StartsWith(vaultId + "|", StringComparison.Ordinal)).ToArray())
            {
                _reloads[key].Stop();
                _reloads.Remove(key);
            }
            foreach (var location in _hasFolders.Keys.Where(location => location.FsId == vaultId && location.Path.Length > 0).ToArray()) _hasFolders.Remove(location);
            // (whether items are on this PC, by their place in the vault's Explorer folder: paths of the vault's items too)
            if (vault.SyncFolder.Length > 0)
            {
                var folder = Path.GetFullPath(vault.SyncFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (var place in _localStates.Keys.Where(place => place.StartsWith(folder, StringComparison.OrdinalIgnoreCase)).ToArray()) _localStates.Remove(place);
            }
            // Every tab, whatever vault it shows: "戻る" and "進む" of a tab now in another vault hold the locked vault's
            // folders too (Opus 2). The address typed, the selection, status-bar attention (P1-11a) and a look-up under way go as well.
            if (_attentionAt is { } attentionAt && attentionAt.FsId == vaultId)
                (_attention, _attentionAt) = (null, null);
            foreach (var tab in _tabs) tab.ForgetVault(vaultId);
            _addressCancel?.Cancel();
            if (_pane.FsId == vaultId)
            {
                _search.Text = "";
                _list.SelectedItems.Clear();
                if (_address.Visibility == Visibility.Visible) EndAddressEdit();
                _address.Text = "";
            }
            BuildTabs();
        }
        BuildTree();
        if (!locked && IsDemoVault(vaultId) && _pane.FsId == vaultId && _pane.Loading) return;
        foreach (var tab in _tabs.Where(tab => tab.FsId == vaultId)) { tab.Items.Clear(); tab.ListedLocation = null; }
        if (_pane.FsId == vaultId) _ = LoadAsync(_pane);
    }

    private void CancelSearchIfOf(string vaultId)
    {
        if (_pane.FsId == vaultId) CancelSearch();
    }

    /// <summary>The searches shown of a vault are asked again (what they find may be different now).</summary>
    private void SearchAgain(string vaultId)
    {
        foreach (var tab in _tabs.Where(tab => tab.FsId == vaultId && tab.ShowsSearch))
            if (ReferenceEquals(tab, _pane)) StartSearch(tab, keepShown: true);
            else tab.SearchResults = null;
    }

    /// <summary>
    /// A folder was renamed or moved (in this window or another): the tabs that were in it, or below it, are in it still
    /// under its new path, with their "戻る" and "進む"; what was listed under the old path is forgotten.
    /// </summary>
    private void FollowMove(string fsId, string from, string to)
    {
        foreach (var location in _listings.Keys.Where(location => location.FsId == fsId && (location.Path == from || location.Path.StartsWith(from + "/", StringComparison.Ordinal))).ToArray())
            _listings.Remove(location);
        foreach (var location in _listingKeys.Keys.Where(location => location.FsId == fsId && (location.Path == from || location.Path.StartsWith(from + "/", StringComparison.Ordinal))).ToArray())
            _listingKeys.Remove(location);
        var moved = false;
        foreach (var tab in _tabs)
        {
            if (!tab.Rebase(fsId, from, to)) continue;
            moved = true;
            tab.LoadCancel?.Cancel();
            if (ReferenceEquals(tab, _pane))
            {
                CancelSearch();
                _search.Text = "";
                _ = LoadAsync(tab);
            }
        }
        if (moved) BuildTabs();
    }

    /// <summary>
    /// Reads what changed elsewhere in the drives this window alone uses (another PC, Google Drive's website): the
    /// folders that changed are listed again here. A drive whose Windows Explorer folder or Dokan virtual USB drive
    /// is connected is read by that connection (which propagates change batches to sibling backends); reading it here
    /// too would steal the shared change cursor from it.
    /// </summary>
    private async Task ReadChangesAsync()
    {
        if (_closed || _readingFeed || DateTime.UtcNow - _feedRead < TimeSpan.FromSeconds(30)) return;
        _readingFeed = true;
        try
        {
            foreach (var (fsId, fileSystem) in _fileSystems.ToArray())
            {
                if (fileSystem is not PassthroughVaultFileSystem passthrough || _host.ProviderFor(fsId) is not null || Windows.DokanUsbDriveProvider.MountedLetterFor(fsId) is not null) continue;
                IReadOnlyCollection<string>? changed;
                try { changed = await Task.Run(() => passthrough.Backend.ChangedDirectoriesAsync()); }
                catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException or InvalidOperationException) { continue; }
                if (_closed) return;
                if (changed is null) ScheduleReload(fsId, "*");
                else foreach (var folder in changed) ScheduleReload(fsId, folder);
            }
            _feedRead = DateTime.UtcNow;
        }
        finally { _readingFeed = false; }
    }

    /// <summary>
    /// The vault was locked: its transfers are called off and have stopped writing before the vault this window opened is
    /// closed (its key wiped). Whatever still uses it afterwards fails (ObjectDisposedException), never writing with the
    /// wiped key.
    /// </summary>
    private async Task CloseAfterTransfersAsync(string vaultId, IVaultFileSystem fileSystem)
    {
        StopListening(fileSystem);
        try { await _host.Queue.CancelVaultAsync(vaultId); }
        finally { await fileSystem.DisposeAsync(); }
    }

    /// <summary>
    /// What was cut or copied from a vault that was locked or taken off the list is forgotten: the cut rows show as usual
    /// again, and the clipboard, while it still holds what was copied here, is emptied (pasting it in Windows Explorer would
    /// read a vault that is closed).
    /// </summary>
    private void ForgetClipboardOf(string vaultId)
    {
        if (_cut is { } cut && cut.FsId == vaultId)
        {
            _cut = null;
            foreach (var row in _tabs.SelectMany(tab => tab.Rows)) row.IsCut = false;
            // (on the clipboard as cut, as Windows Explorer's: emptied too while it is still there)
            TakeCutOffClipboard(cut.ClipboardSequence, ours: true);
        }
        if (_copy is { } copy && copy.FsId == vaultId)
        {
            _copy = null;
            if (GetClipboardSequenceNumber() == copy.ClipboardSequence)
            {
                try { Clipboard.Clear(); }
                catch (System.Runtime.InteropServices.ExternalException error) { Console.Error.WriteLine($"Could not empty the clipboard: {error.GetType().Name}"); }
            }
        }
    }

    /// <summary>For the tests: what was cut and copied here (null when nothing is).</summary>
    internal (VaultCut? Cut, VaultCopy? Copy) ClipboardForTesting
    {
        get => (_cut, _copy);
        set => (_cut, _copy) = value;
    }

    /// <summary>For the tests: the vaults this window knows (its tabs and tree are built from them).</summary>
    internal IReadOnlyList<VaultProfile> VaultsForTesting => _settings.Vaults;

    /// <summary>For the tests: the vault each tab shows.</summary>
    internal IReadOnlyList<string> TabVaultsForTesting => _tabs.Select(tab => tab.FsId).ToList();

    /// <summary>
    /// The vaults were changed in CryptDrive's window (added, removed, renamed, another account's): the vaults opened here
    /// that are gone are closed, a tab showing one turns to another vault, what was cut or copied from it is forgotten,
    /// and the tabs, the tree and the folder shown are built again (new names included).
    /// </summary>
    public void ApplySettings()
    {
        var previousVaults = _settings.Vaults;
        _settings = LoadEffectiveSettings();
        ApplyNavigationPane();
        ApplyRowHeights();
        var removed = previousVaults
            .Where(vault => VaultOf(vault.Id) is null)
            .Concat(_fileSystems.Keys.Where(id => VaultOf(id) is null).Select(id => new VaultProfile { Id = id }))
            .Concat(_listings.Keys.Select(location => location.FsId).Where(id => VaultOf(id) is null).Select(id => new VaultProfile { Id = id }))
            .Concat(_listingKeys.Keys.Select(location => location.FsId).Where(id => VaultOf(id) is null).Select(id => new VaultProfile { Id = id }))
            .Concat(_treeExpanded.Select(location => location.FsId).Where(id => VaultOf(id) is null).Select(id => new VaultProfile { Id = id }))
            .GroupBy(vault => vault.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        foreach (var gone in removed)
        {
            var id = gone.Id;
            _lockCounts[id] = _lockCounts.GetValueOrDefault(id) + 1;
            if (_fileSystems.Remove(id, out var fileSystem)) _ = CloseAfterTransfersAsync(id, fileSystem);
            ForgetListings(id);
            ClearOptimisticState(id);
            ForgetClipboardOf(id);
            ClearClipboardItems(id);
            CancelSearchIfOf(id);
            _treeExpanded.RemoveWhere(location => location.FsId == id);
            foreach (var key in _reloads.Keys.Where(key => key.StartsWith(id + "|", StringComparison.Ordinal)).ToArray())
            {
                _reloads[key].Stop();
                _reloads.Remove(key);
            }
            foreach (var location in _hasFolders.Keys.Where(location => location.FsId == id).ToArray()) _hasFolders.Remove(location);
            if (gone.SyncFolder.Length > 0)
            {
                var folder = Path.GetFullPath(gone.SyncFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (var place in _localStates.Keys.Where(place => place.StartsWith(folder, StringComparison.OrdinalIgnoreCase)).ToArray()) _localStates.Remove(place);
            }
            foreach (var tab in _tabs) tab.ForgetVault(id);
        }
        foreach (var id in new[] { _cut?.FsId, _copy?.FsId }.OfType<string>().Where(id => VaultOf(id) is null).Distinct().ToArray())
            ForgetClipboardOf(id);
        foreach (var tab in _tabs.Where(tab => tab.FsId.Length > 0 && VaultOf(tab.FsId) is null).ToArray())
            tab.Go(new ExplorerLocation(FirstVaultId() ?? "", ""), remember: false);
        BuildTabs();
        BuildTree();
        _ = LoadAsync(_pane);
    }

    /// <summary>Forgets what was listed of a vault (it was locked or taken off the list).</summary>
    private void ForgetListings(string vaultId)
    {
        foreach (var location in _listings.Keys.Where(location => location.FsId == vaultId).ToArray()) _listings.Remove(location);
        foreach (var location in _listingKeys.Keys.Where(location => location.FsId == vaultId).ToArray()) _listingKeys.Remove(location);
    }

    private void ClearOptimisticState(string vaultId)
    {
        _deleting.RemoveWhere(entry => entry.FsId == vaultId);
        foreach (var key in _renamingPaths.Keys.Where(entry => entry.FsId == vaultId).ToArray()) _renamingPaths.Remove(key);
    }

    private static bool IsSameOrInside(string path, string target) =>
        path == target || Vault.DriveNameCodec.IsInside(path, target);

    private bool IsDeleting(string fsId, string path)
    {
        if (_deleting.Count == 0) return false;
        foreach (var entry in _deleting)
            if (entry.FsId == fsId && IsSameOrInside(path, entry.Path)) return true;
        return false;
    }

    private bool IsRenaming(string fsId, string path)
    {
        if (_renamingPaths.Count == 0) return false;
        foreach (var ((entryFsId, oldPath), newPath) in _renamingPaths)
            if (entryFsId == fsId && (IsSameOrInside(path, oldPath) || IsSameOrInside(path, newPath))) return true;
        return false;
    }

    private VaultFsItem ApplyOptimisticRename(string fsId, VaultFsItem item)
    {
        if (_renamingPaths.Count == 0) return item;
        if (_renamingPaths.TryGetValue((fsId, item.Path), out var renamed))
            return item with { Path = renamed, Name = Vault.VaultStorage.Name(renamed) };
        foreach (var ((entryFsId, oldPath), newPath) in _renamingPaths)
        {
            if (entryFsId == fsId && Vault.DriveNameCodec.IsInside(item.Path, oldPath))
            {
                var rebased = newPath + item.Path[oldPath.Length..];
                return item with { Path = rebased, Name = Vault.VaultStorage.Name(rebased) };
            }
        }
        return item;
    }

    // ---------------------------------------------------------------- listing

    private Task NavigateAsync(ExplorerLocation location, bool remember = true)
    {
        _addressCancel?.Cancel();
        CommitRename();
        CancelSearch();
        _pane.Go(location, remember);
        _search.Text = "";
        BuildTabs();
        return LoadAsync(_pane);
    }

    private Task NavigateAsync(string path) => NavigateAsync(new ExplorerLocation(_pane.FsId, path));

    private async Task GoBackAsync(bool forward)
    {
        _addressCancel?.Cancel();
        CommitRename();
        if (!(forward ? _pane.GoForward() : _pane.GoBack())) return;
        CancelSearch();
        _search.Text = "";
        BuildTabs();
        await LoadAsync(_pane);
    }

    private async Task GoUpAsync()
    {
        if (_pane.Path.Length == 0) return;
        await NavigateAsync(Vault.VaultStorage.Parent(_pane.Path));
    }

    /// <summary>
    /// Lists the pane's folder (from the cloud: <paramref name="fresh"/> asks again rather than from what was remembered).
    /// A listing called off by another (the user went elsewhere) is dropped.
    /// </summary>
    private async Task LoadAsync(ExplorerPane pane, bool fresh = false)
    {
        pane.LoadCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        pane.LoadCancel = cancel;
        var location = pane.Location;
        // (a listing that ends after its vault was locked, even locked and unlocked again, is not drawn: Opus 2)
        var lockGeneration = _lockCounts.GetValueOrDefault(location.FsId);
        var current = ReferenceEquals(pane, _pane);
        // (the tree's looking around waits until the folder the user went to is listed: it never takes the connections first)
        var loaded = current ? _paneLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var hadProblem = pane.Problem is not null;
        pane.Loading = true;
        pane.Problem = null;
        // A folder seen before is drawn at once from what was listed of it (then listed again behind it); one not seen
        // yet shows "読み込んでいます…" rather than the folder the pane was on.
        var cached = !fresh && _listings.TryGetValue(location, out var known) && SameDirectory(pane, location) ? known : null;
        if (cached is not null) SetItems(pane, location, cached);
        else if (pane.ListedLocation != location) { pane.Items.Clear(); pane.ListedLocation = null; }
        if (current && (hadProblem || cached is not null || pane.ListedLocation != location || !ReferenceEquals(_list.ItemsSource, pane.Rows) || pane.PendingSelect is not null))
            Render(pane);
        var redraw = true;
        try
        {
            if (location.FsId.Length == 0 || VaultOf(location.FsId) is not { } vault)
            {
                pane.Items.Clear();
                pane.ListedLocation = null;
                pane.Problem = Loc.T("ドライブがありません。PlainDrive ウィンドウの「ドライブ」からドライブを追加してください。");
                return;
            }
            if (!Google.GoogleAccount.IsVaultAccountSignedIn(vault))
            {
                pane.Items.Clear();
                pane.ListedLocation = null;
                pane.Problem = Loc.T("Google にログインしていません（PlainDrive ウィンドウの「アカウント」でログインしてください）");
                return;
            }
            if (fresh && IsDemoVault(location.FsId))
            {
                if (await DemoVault.RefreshManifestAsync(cancel.Token))
                {
                    if (_fileSystems.Remove(DemoVault.VaultId, out var oldFs))
                        await CloseAfterTransfersAsync(DemoVault.VaultId, oldFs);
                    ForgetListings(DemoVault.VaultId);
                    pane.ExpectedKey = null;
                    pane.KeyLocation = null;
                }
            }
            var fileSystem = await FileSystemAsync(location.FsId);
            if (cancel.IsCancellationRequested) return;
            if (fileSystem is null)
            {
                pane.Items.Clear();
                pane.ListedLocation = null;
                pane.Problem = Vault.VaultStorage.IsUnsupportedCloud(vault.EncryptedFolder) ? CryptDriveWindow.NewerVersionNeeded
                    : Loc.T("このドライブは現在接続されていません。Google アカウントにログインすると中身を表示します。");
                return;
            }
            if (fresh && !IsDemoVault(location.FsId) && fileSystem is PassthroughVaultFileSystem passthrough) passthrough.Backend.InvalidateAllListings();
            if (fresh) fileSystem.InvalidateSearch(location.Path);
            var (listed, key) = await ListVerifiedAsync(fileSystem, location, pane.KeyFor(location), cancel.Token);
            if (cancel.IsCancellationRequested || pane.Location != location || _lockCounts.GetValueOrDefault(location.FsId) != lockGeneration) return;
            if (listed is null)
            {
                redraw = false;
                LeaveReplacedFolder(pane, location);
                return;
            }
            var items = listed
                .Where(item => Vault.DriveNameCodec.IsSafeName(item.Name))
                .Select(item => ApplyOptimisticRename(location.FsId, item))
                .ToList();
            // (items set aside by a replacing of an earlier version, or of another PC, with no record here: shown as they
            // are and named in the status bar; never renamed or deleted on their name alone, contract F)
            if (current && items.Where(item => !item.IsDirectory && ParseAside(item.Name) is not null).ToList() is { Count: > 0 } aside)
                ShowAttention(location, Loc.F("置き換えの途中で残った項目が {0} 件あります（「{1}」など）。必要なら元の名前に戻してください。", aside.Count, ParseAside(aside[0].Name)!.Value.Name));
            if (key is { } directory)
            {
                pane.ExpectedKey ??= directory;
                pane.KeyLocation ??= location;
                _listingKeys[location] = directory;
            }
            _listings[location] = items;
            // (drawn again only when the listing differs from what is shown: going back to a folder or reloading after delete costs no second drawing)
            redraw = hadProblem || pane.ListedLocation != location || !pane.Items.SequenceEqual(items) || !ReferenceEquals(_list.ItemsSource, pane.Rows);
            if (redraw) SetItems(pane, location, items);
            // (the tree's "›" of this folder follows what was just listed)
            SetHasFolders(location, items.Any(item => item.IsDirectory && ShownInTree(item.Name)));
            if (fresh && current && pane.ShowsSearch && ReferenceEquals(pane, _pane)) StartSearch(pane, keepShown: true);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException or TaskCanceledException)
        {
            if (cancel.IsCancellationRequested) return;
            pane.Items.Clear();
            pane.ListedLocation = null;
            _listings.Remove(location);
            pane.Problem = error is DirectoryNotFoundException ? Loc.T("このフォルダーが見つかりません。移動または削除された可能性があります。") : error.Message;
        }
        finally
        {
            if (ReferenceEquals(pane.LoadCancel, cancel))
            {
                pane.Loading = false;
                if (ReferenceEquals(pane, _pane))
                {
                    if (redraw) Render(pane);
                    else
                    {
                        UpdateNotice(pane);
                        if (fresh) ReadLocalStates(pane);
                    }
                }
                SelectInTree(pane.Location);
            }
            loaded?.TrySetResult();
        }
    }

    /// <summary>
    /// Lists a folder and says which directory the listing is of (contract A, <see cref="IVaultFileSystem.ListVerifiedAsync"/>):
    /// the path is resolved once and the directory found is listed by its id (never by resolving the path again), its
    /// marker read again after. With <paramref name="expected"/> (the key a tab holds for the location), another
    /// directory there, or none that can be resolved, is no listing of the tab's folder: (null, the key found, or null)
    /// is the answer, and nothing of it is kept or drawn.
    /// </summary>
    internal static Task<(IReadOnlyList<VaultFsItem>? Items, DirectoryKey? Key)> ListVerifiedAsync(IVaultFileSystem fileSystem, ExplorerLocation location, DirectoryKey? expected, CancellationToken cancellationToken) =>
        fileSystem.ListVerifiedAsync(location.Path, expected, cancellationToken);

    /// <summary>Whether what was listed of <paramref name="location"/> is of the directory the pane holds for it (or the pane holds none).</summary>
    private bool SameDirectory(ExplorerPane pane, ExplorerLocation location) =>
        pane.KeyFor(location) is not { } expected || _listingKeys.TryGetValue(location, out var listed) && listed == expected;

    /// <summary>
    /// The pane's folder is no longer at its path (another directory has it): what was shown, selected and searched of it
    /// is dropped, and the pane shows the folder above it, which is listed and checked in turn (up to the vault's top).
    /// </summary>
    private void LeaveReplacedFolder(ExplorerPane pane, ExplorerLocation location)
    {
        _listings.Remove(location);
        _listingKeys.Remove(location);
        pane.Items.Clear();
        pane.ListedLocation = null;
        pane.Filter = "";
        pane.ClearSearch();
        pane.PendingSelect = null;
        pane.Rows.ReplaceAll([]);
        var parent = new ExplorerLocation(location.FsId, Vault.VaultStorage.Parent(location.Path));
        pane.Go(parent, remember: false);
        if (ReferenceEquals(pane, _pane))
        {
            _list.SelectedItems.Clear();
            _search.Text = "";
            ShowAttention(parent, Loc.F("フォルダー「{0}」は別のフォルダーに置き換わったため、その上のフォルダーを表示しています。", Vault.VaultStorage.Name(location.Path)));
        }
        BuildTabs();
        _ = LoadAsync(pane);
    }

    /// <summary>
    /// Before a change goes into the folder a pane shows (paste, drop, upload): the folder at its path is still the
    /// directory the pane listed (contract A), and its key is what the change is bound to until it is made
    /// (<see cref="VaultItemsRequest.DestinationKey"/>, <see cref="TransferQueue.Upload"/>). Refused with a message
    /// (null) when it is another one, when the pane holds no key for it yet (not listed and checked: never taken for
    /// "anything goes"), when it cannot be resolved now, or when the vault is not open; a file system that tells no
    /// directories at all has nothing to compare (true, no key).
    /// </summary>
    private async Task<(bool Go, DirectoryKey? Key)> StillTheFolderAsync(ExplorerPane pane, ExplorerLocation destination, string? failureTitle = null)
    {
        var title = failureTitle ?? Loc.T("貼り付けできませんでした");
        var folderName = destination.Path.Length == 0 ? RootName(destination.FsId) : Vault.VaultStorage.Name(destination.Path);
        var expected = pane.KeyFor(destination);
        if (await FileSystemAsync(destination.FsId) is not { } fileSystem)
        {
            Dialogs.Message(this, title, Loc.T("このドライブは切断されています。接続すると中身を表示します。"));
            return (false, null);
        }
        DirectoryKey? now = null;
        try
        {
            now = await fileSystem.DirectoryKeyAsync(destination.Path);
            if (expected is { } held && now == held) return (true, held);
            // (a file system that tells no directory: nothing to compare)
            if (expected is null && now is null && await fileSystem.DirectoryKeyAsync("") is null) return (true, null);
        }
        catch (Exception error) when (IsExpected(error)) { }
        if (expected is null || now is null && !await FolderGoneAsync(fileSystem, destination))
        {
            Dialogs.Message(this, title, Loc.F("フォルダー「{0}」を確認できませんでした。最新の情報に更新してからもう一度お試しください。", folderName));
            return (false, null);
        }
        Dialogs.Message(this, title, Loc.F("フォルダー「{0}」は別のフォルダーに置き換わりました。最新の情報に更新してからもう一度お試しください。", folderName));
        LeaveReplacedFolder(pane, destination);
        return (false, null);
    }

    /// <summary>Whether the folder is surely not there now (its parent lists without it), rather than unknown.</summary>
    private static async Task<bool> FolderGoneAsync(IVaultFileSystem fileSystem, ExplorerLocation location)
    {
        if (location.Path.Length == 0) return false;
        try { return !(await fileSystem.ListAsync(Vault.VaultStorage.Parent(location.Path))).Any(item => item.IsDirectory && item.Path == location.Path); }
        catch (Exception error) when (IsExpected(error)) { return false; }
    }

    /// <summary>
    /// The directory a drop goes into (contract A): when dropped on a tab header (active or inactive), verified against
    /// that tab's directory key; when dropped on the active folder, verified against <see cref="_pane"/>; otherwise a
    /// folder entry resolved now and aborted if it no longer exists (P1-11b).
    /// </summary>
    private async Task<(bool Go, DirectoryKey? Key)> DropTargetAsync(ExplorerLocation where, ExplorerPane? targetTab = null)
    {
        if (targetTab is not null && where == targetTab.Location) return await StillTheFolderAsync(targetTab, where);
        if (targetTab is null && where == _pane.Location) return await StillTheFolderAsync(_pane, where);
        var lockCount = LockCount(where.FsId);
        if (await FileSystemAsync(where.FsId) is not { } fileSystem) return (false, null);
        try
        {
            var key = await fileSystem.DirectoryKeyAsync(where.Path);
            if (!StillUnlocked(where.FsId, lockCount)) return (false, null);
            if (key is null && await fileSystem.DirectoryKeyAsync("") is not null)
            {
                var folderName = where.Path.Length == 0 ? RootName(where.FsId) : Vault.VaultStorage.Name(where.Path);
                Dialogs.Message(this, Loc.T("貼り付けできませんでした"),
                    Loc.F("フォルダー「{0}」を確認できませんでした。最新の情報に更新してからもう一度お試しください。", folderName));
                return (false, null);
            }
            return (true, key);
        }
        catch (Exception error) when (IsExpected(error)) { ShowExpectedError(where.FsId, lockCount, Loc.T("貼り付けできませんでした"), error); return (false, null); }
    }

    /// <summary>The pane's items are the listing of <paramref name="location"/> now.</summary>
    private static void SetItems(ExplorerPane pane, ExplorerLocation location, IReadOnlyList<VaultFsItem> items)
    {
        pane.Items.Clear();
        pane.Items.AddRange(items);
        pane.ListedLocation = location;
    }

    private static TaskCompletionSource CompletedSource()
    {
        var source = new TaskCompletionSource();
        source.SetResult();
        return source;
    }

    /// <summary>Ends once no listing of the folder the user went to is under way (the tree's background checks wait for it).</summary>
    private async Task PaneIdleAsync()
    {
        while (!_paneLoaded.Task.IsCompleted) await _paneLoaded.Task;
    }

    /// <summary>A folder changed through a file system: the panes showing it list it again, once things settle ("*" reloads all folders of the vault).</summary>
    private void ScheduleReload(string fsId, string folder)
    {
        var reloadAll = folder == "*";
        // (what was listed of it is stale now: never drawn again from memory)
        if (reloadAll) ForgetListings(fsId);
        else _listings.Remove(new ExplorerLocation(fsId, folder));
        var key = fsId + "|" + folder;
        if (!_reloads.TryGetValue(key, out var timer))
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _reloads.Remove(key);
                foreach (var tab in _tabs.Where(tab => tab.FsId == fsId && (reloadAll || tab.Path == folder)))
                    if (ReferenceEquals(tab, _pane)) _ = LoadAsync(tab);
                    else { tab.Items.Clear(); tab.ListedLocation = null; }
                // (search results that may hold what changed are searched again; the others are searched again when shown)
                if (_fileSystems.TryGetValue(fsId, out var changedFileSystem)) changedFileSystem.InvalidateSearch(reloadAll ? "" : folder);
                foreach (var tab in _tabs.Where(tab => tab.FsId == fsId && tab.ShowsSearch && (reloadAll || folder == tab.Path || Vault.VaultSearch.IsInside(folder, tab.Path))))
                    if (ReferenceEquals(tab, _pane)) StartSearch(tab, keepShown: true);
                    else tab.SearchResults = null;
                RefreshTreeFolder(fsId, reloadAll ? "" : folder);
            };
            _reloads[key] = timer;
        }
        timer.Stop();
        timer.Start();
    }

    private void RenderAll()
    {
        BuildTabs();
        BuildTree();
        Render(_pane);
    }

    /// <summary>The tab, folder and search mode last rendered into <see cref="_list"/> (selection is preserved only within the same view, P1-11c).</summary>
    private (ExplorerPane? Pane, ExplorerLocation Location, bool ShowsSearch) _renderedView;

    /// <summary>
    /// Draws the pane's rows (the folder's items with the uploads coming into it; or, while words are in the search box,
    /// what was found in the folder and below it), the address bar, the commands and the status. <paramref name="built"/>
    /// are rows made already (off the window's thread, by a search).
    /// </summary>
    private void Render(ExplorerPane pane, List<ExplorerRow>? built = null)
    {
        if (!ReferenceEquals(pane, _pane)) return;
        var sameView = ReferenceEquals(_renderedView.Pane, pane)
            && _renderedView.Location == pane.Location
            && _renderedView.ShowsSearch == pane.ShowsSearch;
        var selected = sameView
            ? _list.SelectedItems.Cast<ExplorerRow>().Select(row => row.Path).ToHashSet(StringComparer.Ordinal)
            : [];
        _renderedView = (pane, pane.Location, pane.ShowsSearch);
        pane.ShowHidden = _settings.ExplorerHiddenItems;
        // (a pane that says why it cannot show its folder, a locked vault's among them, shows no row at all, search or
        // not: nothing of a vault is drawn while it cannot be opened, UI spec 19.3)
        var rows = pane.Problem is not null ? [] : built ?? (pane.ShowsSearch
            ? RowsOf(pane.Sorted(pane.SearchResults ?? [], alreadyFiltered: true), RowMaker(pane))
            : RowsOf(pane.Sorted(pane.Items), RowMaker(pane)).Concat(Ghosts(pane)).ToList());
        // (all the rows at once: one reset of the list, one layout pass, rather than one per row)
        pane.Rows.ReplaceAll(rows);
        if (!ReferenceEquals(_list.ItemsSource, pane.Rows)) _list.ItemsSource = pane.Rows;
        if (sameView)
        {
            if (selected.Count > 0) RestoreSelection(selected);
        }
        else
        {
            _list.SelectedItems.Clear();
        }
        SelectPending(pane);
        ReadLocalStates(pane);
        UpdateBreadcrumb();
        UpdateNotice(pane);
        UpdateCommands();
        UpdateStatus();
        Title = $"{TabTitle(pane)} - {AppBrand.Name}";
        if (_searchPlaceholder is not null) _searchPlaceholder.Text = Loc.F("{0} の検索", TabTitle(pane));
        UpdateSortMarks();
    }

    private static List<ExplorerRow> RowsOf(IEnumerable<VaultFsItem> items, Func<VaultFsItem, ExplorerRow> make) => items.Select(make).ToList();

    /// <summary>The item the pane was opened to show (<see cref="ExplorerPane.PendingSelect"/>), selected and scrolled into sight once its row is drawn.</summary>
    private void SelectPending(ExplorerPane pane)
    {
        if (pane.PendingSelect is not { } path || pane.Rows.FirstOrDefault(row => row.Path == path) is not { } row) return;
        pane.PendingSelect = null;
        _list.SelectedItems.Clear();
        _list.SelectedItem = row;
        _list.ScrollIntoView(row);
    }

    /// <summary>The path of the row selected (one alone), for the tests.</summary>
    internal string? SelectedPathForTesting => _list.SelectedItems.Count == 1 && _list.SelectedItem is ExplorerRow row ? row.Path : null;

    /// <summary>
    /// How the pane's rows are made (safe off the window's thread: everything it needs is read here): the extensions shown
    /// or not, what is cut, and for a search result its folder's place as its tooltip.
    /// </summary>
    private Func<VaultFsItem, ExplorerRow> RowMaker(ExplorerPane pane)
    {
        var extensions = _settings.ExplorerFileExtensions;
        var cutPaths = _cut is { } cut && cut.FsId == pane.FsId ? cut.Paths.ToHashSet(StringComparer.Ordinal) : null;
        var vault = pane.ShowsSearch ? VaultOf(pane.FsId) : null;
        var hasActiveExplorerProvider = vault is not null && _host.ProviderFor(vault.Id) is not null;
        return item => new ExplorerRow(item, showExtension: extensions)
        {
            IsCut = cutPaths?.Contains(item.Path) == true,
            FolderTip = vault is null ? null : RealPath(vault, Vault.VaultStorage.Parent(item.Path), hasActiveExplorerProvider)
        };
    }

    // ---------------------------------------------------------------- searching

    /// <summary>How long typing has to pause before the vault is searched (a search per key would be wasted).</summary>
    internal static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>Search results whose 「状態」 is read from this PC (the first ones: typing never queues scans of thousands of files).</summary>
    private const int MaxSearchStates = 500;

    /// <summary>Calls off the search under way (its results are not drawn).</summary>
    private void CancelSearch()
    {
        _searchCancel?.Cancel();
        _searchCancel = null;
    }

    /// <summary>
    /// Words typed (or changed): the folder shown and everything below it is searched. The box emptied shows the folder
    /// again at once. Otherwise what is found among the folders listed before is shown right away, and after a short
    /// pause (<see cref="SearchDelay"/>, called off by the next key) the vault is searched off the window's thread
    /// (<see cref="IVaultFileSystem.SearchAsync"/>): the results are sorted and made into rows there, and drawn in one pass.
    /// <paramref name="keepShown"/> keeps the results shown while they are searched again.
    /// </summary>
    private void StartSearch(ExplorerPane pane, bool keepShown = false)
    {
        CancelSearch();
        if (pane.FsId.Length > 0 && VaultOf(pane.FsId) is not null && !NativeUnlock.HasKeyInMemory(pane.FsId))
        {
            pane.Filter = "";
            pane.ClearSearch();
            _searchTask = Task.CompletedTask;
            if (ReferenceEquals(pane, _pane) && _search.Text.Length > 0) _search.Text = "";
            return;
        }
        var query = pane.Query;
        if (query.Length == 0)
        {
            pane.ClearSearch();
            _searchTask = Task.CompletedTask;
            Render(pane);
            return;
        }
        var cancel = new CancellationTokenSource();
        _searchCancel = cancel;
        var location = pane.Location;
        if (!keepShown || pane.SearchResults is null || pane.SearchLocation != location)
        {
            pane.SearchResults = KnownMatches(location, query);
            pane.SearchLocation = location;
            pane.SearchQuery = "";
        }
        pane.Searching = true;
        Render(pane);
        _searchTask = SearchAsync(pane, location, query, cancel.Token);
    }

    /// <summary>The matches among the listings kept of the folder and the folders below it (shown while the vault is searched).</summary>
    private List<VaultFsItem> KnownMatches(ExplorerLocation location, string query)
    {
        var tokens = Vault.VaultSearch.Tokens(query);
        var found = new Dictionary<string, VaultFsItem>(StringComparer.Ordinal);
        foreach (var (listed, items) in _listings)
        {
            if (listed.FsId != location.FsId || listed.Path != location.Path && !Vault.VaultSearch.IsInside(listed.Path, location.Path)) continue;
            foreach (var item in items)
                if (Vault.VaultSearch.Matches(item.Name, tokens)) found.TryAdd(item.Path, item);
        }
        return [.. found.Values];
    }

    private async Task SearchAsync(ExplorerPane pane, ExplorerLocation location, string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(SearchDelay, token);
            if (await FileSystemAsync(location.FsId) is not { } fileSystem)
            {
                if (token.IsCancellationRequested) return;
                pane.Searching = false;
                Render(pane);
                return;
            }
            if (token.IsCancellationRequested) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            pane.ShowHidden = _settings.ExplorerHiddenItems;
            var make = RowMaker(pane);
            var (items, rows) = await Task.Run(async () =>
            {
                var found = await fileSystem.SearchAsync(location.Path, query, token).ConfigureAwait(false);
                var sorted = pane.Sorted(found.Where(item => Vault.DriveNameCodec.IsSafeName(item.Name)), alreadyFiltered: true).ToList();
                return (sorted, RowsOf(sorted, make));
            }, token);
            if (token.IsCancellationRequested || pane.Location != location || pane.Query != query) return;
            if (_renamingPaths.Count > 0)
            {
                items = items
                    .Select(item => ApplyOptimisticRename(location.FsId, item))
                    .ToList();
                rows = RowsOf(pane.Sorted(items, alreadyFiltered: true), RowMaker(pane));
            }
            pane.SearchResults = items;
            pane.SearchQuery = query;
            pane.SearchLocation = location;
            pane.Searching = false;
            Render(pane, rows);
            LastSearchMillisecondsForTesting = watch.Elapsed.TotalMilliseconds;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            if (token.IsCancellationRequested || pane.Location != location) return;
            Console.Error.WriteLine($"The search did not finish: {AppLog.Describe(error)}");
            pane.Searching = false;
            Render(pane);
        }
    }

    /// <summary>
    /// "ファイルの場所を開く" on a search result: the search is over, the folder the item is in is shown, and the item is
    /// selected there and scrolled into sight.
    /// </summary>
    private async Task OpenFileLocationAsync(ExplorerRow row)
    {
        var fsId = _pane.FsId;
        var select = row.Path;
        CancelSearch();
        _pane.Filter = "";
        _pane.ClearSearch();
        _search.Text = "";
        await NavigateAsync(new ExplorerLocation(fsId, Vault.VaultStorage.Parent(select)));
        if (_pane.Rows.FirstOrDefault(shown => shown.Path == select) is not { } found) return;
        _list.SelectedItems.Clear();
        _list.SelectedItem = found;
        _list.ScrollIntoView(found);
    }

    /// <summary>The place of a vault's item in its Windows Explorer folder (null when the vault has none).</summary>
    private static string? LocalPlace(VaultProfile vault, string path) =>
        vault.SyncFolder.Length == 0 ? null : path.Length == 0 ? vault.SyncFolder : Path.Combine(vault.SyncFolder, path.Replace('/', '\\'));

    /// <summary>
    /// The "状態" of the rows (on this PC or online only, as Windows 11's File Explorer shows it): what was last read at
    /// once, then read again in the background from the items' places in the vault's Windows Explorer folder (their
    /// attributes only), so a large folder never holds up the window.
    /// </summary>
    private async void ReadLocalStates(ExplorerPane pane)
    {
        var fsId = pane.FsId;
        if (IsDemoVault(fsId))
        {
            foreach (var row in pane.Rows.Where(row => !row.IsGhost))
                row.LocalState = DemoVault.StateOf(row.Path, row.IsDirectory);
            return;
        }
        if (VaultOf(fsId) is not { SyncFolder.Length: > 0 } vault) return;
        var lockGeneration = _lockCounts.GetValueOrDefault(fsId);
        // (many search results: the first ones only; a read made stale by the next one stops where it is)
        var rows = pane.Rows.Where(row => !row.IsGhost).Take(pane.ShowsSearch ? MaxSearchStates : int.MaxValue)
            .Select(row => (Row: row, Place: LocalPlace(vault, row.Path)!)).ToList();
        foreach (var (row, place) in rows)
            if (_localStates.TryGetValue(place, out var known)) row.LocalState = known;
        var read = ++_stateReads;
        try
        {
            var states = await Task.Run(() =>
            {
                var done = new List<LocalState>(rows.Count);
                foreach (var item in rows)
                {
                    if (Volatile.Read(ref _stateReads) != read) break;
                    done.Add(ExplorerRow.ReadLocalState(item.Place, item.Row.IsDirectory));
                }
                return done;
            });
            if (_closed || _lockCounts.GetValueOrDefault(fsId) != lockGeneration || VaultOf(fsId) is null || !NativeUnlock.HasKeyInMemory(fsId)) return;
            for (var index = 0; index < states.Count; index++)
            {
                _localStates[rows[index].Place] = states[index];
                if (read == _stateReads || rows[index].Row.LocalState == LocalState.None) rows[index].Row.LocalState = states[index];
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not read whether the items are on this PC: {CryptDrive.Windows.AppLog.Describe(error)}");
        }
    }

    /// <summary>
    /// An item's place as Windows shows it, as Windows Explorer's address bar and "パスのコピー" give it: in the vault's
    /// Windows Explorer folder (C:\Users\…\CryptDrive\保管庫\…), so it can be pasted into any program; the vault's
    /// name and the path in it for a vault that has no such folder.
    /// </summary>
    internal static string RealPath(VaultProfile vault, string path, bool hasActiveExplorerProvider = false)
    {
        var relative = path.Replace('/', '\\');
        if (CryptDrive.Windows.TrayApplication.EffectivelyUsesVirtualUsb(vault, hasActiveExplorerProvider))
        {
            if (CryptDrive.Windows.DokanUsbDriveProvider.MountedLetterFor(vault.Id) is { } usbLetter)
                return relative.Length == 0 ? $"{usbLetter}:\\" : $"{usbLetter}:\\{relative}";
            return relative.Length == 0 ? vault.Name : vault.Name + "\\" + relative;
        }
        if (vault.SyncFolder.Length > 0) return relative.Length == 0 ? Path.TrimEndingDirectorySeparator(vault.SyncFolder) : Path.Combine(vault.SyncFolder, relative);
        return relative.Length == 0 ? vault.Name : vault.Name + "\\" + relative;
    }

    private string RealPath(ExplorerLocation location) =>
        VaultOf(location.FsId) is { } vault
            ? RealPath(vault, location.Path, _host.ProviderFor(vault.Id) is not null)
            : (RootName(location.FsId) + "\\" + location.Path.Replace('/', '\\')).TrimEnd('\\');

    private void SetNotice(UIElement? body, bool top = false, bool interactive = false)
    {
        _notice.Child = body;
        var visible = body is not null;
        // Parent ScrollViewer MUST become hit-test visible BEFORE child Border so WPF coercion never leaves child false.
        _noticeScroller.IsHitTestVisible = visible && interactive;
        _notice.IsHitTestVisible = visible && interactive;
        if (visible) PlaceNotice(top);
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _noticeScroller.Visibility = visibility;
        _notice.Visibility = visibility;
    }

    private void UpdateNotice(ExplorerPane pane)
    {
        if (pane.Problem is { } problem)
        {
            var panel = new StackPanel { MaxWidth = 460 };
            panel.Children.Add(new TextBlock { Text = "\uE753", FontFamily = CryptDriveWindow.IconFont, FontSize = 32, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 12) });
            panel.Children.Add(new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
            if (VaultOf(pane.FsId) is { } vault && Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder) && Google.GoogleAccount.IsVaultAccountSignedIn(vault) && !NativeUnlock.IsConnected(vault))
            {
                var vaultId = vault.Id;
                var unlock = new Button { Content = Loc.T("接続する"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(20, 6, 20, 6) };
                System.Windows.Automation.AutomationProperties.SetAutomationId(unlock, "ExplorerUnlockButton");
                if (TryFindResource("AccentButtonStyle") is Style accent) unlock.Style = accent;
                unlock.Click += async (_, _) =>
                {
                    try
                    {
                        var liveSettings = LoadEffectiveSettings();
                        if (liveSettings.Unread) return;
                        var live = liveSettings.Vaults.FirstOrDefault(v => v.Id == vaultId);
                        if (live is null || !Vault.VaultStorage.IsGoogleDrive(live.EncryptedFolder) || !Google.GoogleAccount.IsVaultAccountSignedIn(live))
                        {
                            ApplySettings();
                            return;
                        }
                        if (NativeUnlock.Connect(live) && !_closed && _pane.FsId == vaultId && _pane.Problem is not null)
                            await LoadAsync(_pane);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine($"Explorer connect failed: {AppLog.Describe(error)}");
                        Dialogs.Message(this, Loc.T("接続できませんでした"), error.Message);
                    }
                };
                panel.Children.Add(unlock);
            }
            else if (IsDemoVault(pane.FsId))
            {
                var retry = new Button { Content = Loc.T("最新の情報に更新"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(20, 6, 20, 6) };
                retry.Click += (_, _) => _ = LoadAsync(pane, fresh: true);
                panel.Children.Add(retry);
            }
            else if (pane.FsId.Length == 0 || VaultOf(pane.FsId) is not { } shown || !Google.GoogleAccount.IsSignedIn || !Google.GoogleAccount.IsVaultAccountSignedIn(shown))
            {
                var settings = new Button { Content = Loc.T("PlainDrive ウィンドウを開く"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(20, 6, 20, 6) };
                settings.Click += (_, _) => _host.OpenSettings(null);
                panel.Children.Add(settings);
            }
            SetNotice(panel, top: false, interactive: true);
            _list.Visibility = Visibility.Hidden;
            return;
        }
        _list.Visibility = Visibility.Visible;
        if (pane.ShowsSearch && pane.Searching && pane.Rows.Count == 0)
        {
            SetNotice(CryptDriveWindow.Working(Loc.T("検索しています…")), top: true, interactive: false);
            return;
        }
        if (pane.Loading && !pane.ShowsSearch && pane.ListedLocation != pane.Location && pane.Items.Count == 0)
        {
            SetNotice(CryptDriveWindow.Working(Loc.T("読み込んでいます…")), top: false, interactive: false);
            return;
        }
        if (pane.Rows.Count == 0)
        {
            var panel = new StackPanel { MaxWidth = 460, IsHitTestVisible = false };
            panel.Children.Add(new TextBlock { Text = pane.ShowsSearch ? Loc.T("条件に一致する項目はありません。") : Loc.T("このフォルダーは空です。"), HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.85 });
            if (!pane.ShowsSearch && !IsDemoVault(pane.FsId))
                panel.Children.Add(new TextBlock { Text = Loc.T("ファイルやフォルダーをここへドラッグ＆ドロップすると、Google ドライブへ直接アップロードします。"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Opacity = 0.6, FontSize = 12, Margin = new Thickness(0, 6, 0, 0) });
            SetNotice(panel, top: true, interactive: false);
            return;
        }
        SetNotice(null);
    }

    /// <summary>
    /// Where the notice over the list goes: in the middle (a problem, loading), or at the top under the column headers
    /// (an empty folder, as Windows 11's "このフォルダーは空です。").
    /// </summary>
    private void PlaceNotice(bool top)
    {
        _notice.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Center;
        _notice.Margin = top ? new Thickness(24, (ViewMode == "Details" ? ColumnHeaderHeight : 0) + 28, 24, 24) : new Thickness(24);
    }

    /// <summary>
    /// The status bar's words, its parts divided by a thin upright line (12 DIP, 1 px), as Windows 11's File Explorer
    /// divides "4 個の項目 | 1 個の項目を選択 3.5 MB | このデバイス上で使用可能".
    /// </summary>
    private void SetStatus(IReadOnlyList<string> parts)
    {
        _status.Inlines.Clear();
        for (var index = 0; index < parts.Count; index++)
        {
            if (index > 0)
            {
                var bar = new Border { Width = 1, Height = 12, Margin = new Thickness(10, 0, 10, 0), SnapsToDevicePixels = true };
                bar.SetResourceReference(Border.BackgroundProperty, PaneDividerBrushKey);
                _status.Inlines.Add(new System.Windows.Documents.InlineUIContainer(bar) { BaselineAlignment = BaselineAlignment.Center });
            }
            _status.Inlines.Add(new System.Windows.Documents.Run(parts[index]));
        }
    }

    /// <summary>
    /// A notice of the status bar that is kept apart from the counts (final audit T1-3): a folder replaced by another, items
    /// a replacing left behind, replacings that stopped half way. Drawing the list again (which writes the counts) kept
    /// none of them for a single frame before. Shown while <see cref="_attentionAt"/> is the folder shown, and dropped once
    /// another folder or tab is shown.
    /// </summary>
    private string? _attention;
    private ExplorerLocation? _attentionAt;

    private void ShowAttention(ExplorerLocation at, string text)
    {
        (_attention, _attentionAt) = (text, at);
        UpdateStatus();
    }

    /// <summary>The notice for the folder shown now, or null (one for another folder or a locked vault is dropped).</summary>
    private string? AttentionShown()
    {
        if (_attention is null) return null;
        if (!ShowsLockedVault() && _attentionAt == _pane.Location) return _attention;
        (_attention, _attentionAt) = (null, null);
        return null;
    }

    /// <summary>For the tests: the status bar's words as read.</summary>
    internal string StatusTextForTesting => StatusText();

    /// <summary>For the tests: a notice put in the status bar for a folder (as a replaced folder or a stopped replacing puts it).</summary>
    internal void ShowAttentionForTesting(ExplorerLocation at, string text) => ShowAttention(at, text);

    /// <summary>The status bar's words as read (its dividing lines read as "　").</summary>
    private string StatusText() => string.Concat(_status.Inlines.Select(inline => inline switch
    {
        System.Windows.Documents.Run run => run.Text,
        System.Windows.Documents.InlineUIContainer => "　",
        _ => ""
    }));

    private void UpdateCommands()
    {
        var hasSelection = _list.SelectedItems.Cast<ExplorerRow>().Any(row => !row.IsGhost);
        var writable = _pane.Problem is null && _pane.FsId.Length > 0 && _fileSystems.ContainsKey(_pane.FsId);
        foreach (var element in _needsSelection) element.IsEnabled = hasSelection && writable;
        foreach (var element in _needsWritableFolder) element.IsEnabled = writable;
        if (_createButton is not null) _createButton.IsEnabled = writable && !_pane.ShowsSearch;
        _backButton.IsEnabled = _pane.Back.Count > 0;
        _forwardButton.IsEnabled = _pane.Forward.Count > 0;
        _upButton.IsEnabled = _pane.Path.Length > 0;
        _search.IsEnabled = !ShowsLockedVault();
    }

    private void UpdateStatus()
    {
        var rows = _pane.Rows.Count(row => !row.IsGhost);
        var selected = _list.SelectedItems.Cast<ExplorerRow>().Where(row => !row.IsGhost).ToList();
        var parts = new List<string>();
        // (one item is "1 item" in English and "1 Element" in German, as File Explorer says it, not "1 items")
        var count = rows == 1 ? Loc.T("1 個の項目") : Loc.F("{0} 個の項目", rows);
        if (_pane.ShowsSearch && _pane.Searching) count = rows > 0 ? Loc.T("検索しています…") + "　" + count : Loc.T("検索しています…");
        parts.Add(count);
        if (selected.Count > 0)
        {
            var chosen = selected.Count == 1 ? Loc.T("1 個の項目を選択") : Loc.F("{0} 個の項目を選択", selected.Count);
            var bytes = selected.Where(row => !row.IsDirectory).Sum(row => row.Item.Size);
            if (bytes > 0) chosen += "　" + FileSizes.Format(bytes);
            parts.Add(chosen);
            // (one item: where it is kept, as Windows 11 says it: "このデバイス上で使用可能" …)
            if (selected is [{ LocalStateTip: { Length: > 0 } state }]) parts.Add(state);
        }
        var uploading = _pane.Rows.Count(row => row.IsGhost);
        if (uploading > 0) parts.Add(Loc.F("{0} 個をアップロード中", uploading));
        // (a notice of its own, kept while the folder it is about is shown: final audit T1-3)
        if (AttentionShown() is { } attention) parts.Add(attention);
        SetStatus(parts);
    }

    // ---------------------------------------------------------------- the address bar

    private void UpdateBreadcrumb()
    {
        _breadcrumb.Children.Clear();
        if (_pane.FsId.Length == 0) return;
        var parts = _pane.Path.Length == 0 ? [] : _pane.Path.Split('/');
        void Crumb(string text, string path)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 },
                Padding = new Thickness(5, 1, 5, 1), Height = 24, FontSize = ExplorerFontSize, VerticalAlignment = VerticalAlignment.Center,
                Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
                    <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
                      <Border x:Name="Back" Background="Transparent" CornerRadius="4" Padding="{TemplateBinding Padding}"><ContentPresenter VerticalAlignment="Center"/></Border>
                      <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorSecondaryBrush}"/></Trigger>
                        <Trigger Property="IsPressed" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorTertiaryBrush}"/></Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                    """)
            };
            button.Click += (_, _) => _ = NavigateAsync(path);
            // Items dropped on a part of the path go into that folder.
            var fsId = _pane.FsId;
            AttachDropTarget(button, () => new ExplorerLocation(fsId, path));
            _breadcrumb.Children.Add(button);
        }
        // As Windows 11's address bar: the place's icon, then "›" before each part ("[icon] › CryptDrive › フォルダー").
        void Separator() => _breadcrumb.Children.Add(new TextBlock { Text = "", FontFamily = CryptDriveWindow.IconFont, FontSize = 9, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 1, 3, 0) });
        _breadcrumb.Children.Add(new Image { Source = CryptDriveWindow.AppIconImage, Width = 16, Height = 16, Margin = new Thickness(10, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center });
        Separator();
        Crumb(RootName(_pane.FsId), "");
        var path = "";
        foreach (var part in parts)
        {
            path = Vault.VaultStorage.Combine(path, part);
            Separator();
            Crumb(part, path);
        }
    }

    private void UpdateSearchBoxVisuals()
    {
        var empty = _search.Text.Length == 0;
        if (_searchPlaceholder is { } placeholder) placeholder.Visibility = empty ? Visibility.Visible : Visibility.Hidden;
        if (_searchMagnifier is { } magnifier) magnifier.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (_searchClearButton is { } clear) clear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void WireAddress()
    {
        _address.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; EndAddressEdit(); }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                var typed = _address.Text;
                EndAddressEdit();
                // (the async event's boundary: nothing thrown here reaches the dispatcher, Opus 1)
                try { await GoToTypedAsync(typed); }
                catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
                {
                    Console.Error.WriteLine($"Going to a typed place failed: {AppLog.Describe(error)}");
                    if (!_closed) SayAddressFailure(Loc.T("Google ドライブに接続できませんでした。もう一度お試しください。"));
                }
            }
        };
        _address.LostKeyboardFocus += (_, _) => EndAddressEdit();
        _search.TextChanged += (_, _) =>
        {
            if (ShowsLockedVault())
            {
                if (_search.Text.Length > 0) _search.Text = "";
                UpdateSearchBoxVisuals();
                return;
            }
            UpdateSearchBoxVisuals();
            if (_pane.Filter == _search.Text) return;
            var before = _pane.Query;
            _pane.Filter = _search.Text;
            // (spaces typed at an end change no words: the search under way goes on)
            if (_pane.Query != before || _pane.Query.Length == 0) StartSearch(_pane);
        };
        _search.KeyDown += (_, e) => { if (e.Key == Key.Escape) { _search.Text = ""; _list.Focus(); } };
    }

    /// <summary>The address bar in edit with <paramref name="typed"/> (what could not be reached a moment ago), to try again.</summary>
    private void RetypeAddress(string typed)
    {
        BeginAddressEdit();
        _address.Text = typed;
        _address.CaretIndex = typed.Length;
    }

    private void BeginAddressEdit()
    {
        if (_pane.FsId.Length == 0 || ShowsLockedVault()) return;
        // (the folder's real place, as Windows Explorer's address bar shows it: copied from here, it works anywhere in Windows)
        _address.Text = RealPath(_pane.Location);
        _breadcrumb.Visibility = Visibility.Collapsed;
        _address.Visibility = Visibility.Visible;
        _address.Focus();
        _address.SelectAll();
    }

    private void EndAddressEdit()
    {
        _address.Visibility = Visibility.Collapsed;
        _breadcrumb.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Where a typed (or pasted) address goes: a place in Windows, as Windows Explorer's address bar takes it (quotes and
    /// %VARIABLES% allowed: "C:\Users\…\CryptDrive\保管庫\フォルダー" goes to that folder of the vault whose Windows
    /// Explorer folder it is in, null for one in none); or "保管庫名\フォルダー\…" (another vault's name goes there), or a
    /// folder of the vault shown (<paramref name="currentFsId"/>).
    /// </summary>
    /// <summary>Normalizes user-entered / target folder text to Unicode NFC so NFD macOS/browser inputs match vault paths (P1-10a).</summary>
    internal static string NormalizeNfc(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        try { return value.Normalize(System.Text.NormalizationForm.FormC); }
        catch (ArgumentException) { return value; }
    }

    internal static ExplorerLocation? ResolveTypedPath(IEnumerable<VaultProfile> vaults, string typed, string currentFsId, Func<string, bool>? hasActiveExplorerProvider = null)
    {
        var text = NormalizeNfc(typed.Trim().Trim('"').Trim());
        if (text.Contains('%')) text = NormalizeNfc(Environment.ExpandEnvironmentVariables(text));
        if (text.Length == 0) return null;
        var vaultList = vaults as IReadOnlyList<VaultProfile> ?? vaults.ToList();
        if (Path.IsPathFullyQualified(text))
        {
            if (VaultCatalog.ExplorerFolderOf(vaultList, text, hasActiveExplorerProvider) is { } matched)
                return new ExplorerLocation(matched.Vault.Id, matched.Destination);
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
            // (the deepest Windows Explorer folder that holds it: one vault's folder may not be inside another's, but if it were)
            foreach (var (vault, root) in vaultList.Where(vault => vault.SyncFolder.Length > 0).Select(vault => (Vault: vault, Root: FullOrNull(vault.SyncFolder))).Where(pair => pair.Root is not null).OrderByDescending(pair => pair.Root!.Length))
            {
                if (full.Equals(root, StringComparison.OrdinalIgnoreCase)) return new ExplorerLocation(vault.Id, "");
                if (full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    return new ExplorerLocation(vault.Id, string.Join('/', full[(root!.Length + 1)..].Split('\\', StringSplitOptions.RemoveEmptyEntries)));
            }
            return null;
        }
        var parts = text.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return null;
        var named = vaultList.FirstOrDefault(vault => vault.Name.Equals(parts[0], StringComparison.CurrentCultureIgnoreCase));
        return named is not null ? new ExplorerLocation(named.Id, string.Join('/', parts.Skip(1))) : new ExplorerLocation(currentFsId, string.Join('/', parts));

        static string? FullOrNull(string folder)
        {
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }
    }

    /// <summary>
    /// A typed address (<see cref="ResolveTypedPath"/>): its folder is shown; a file's folder is shown with the file selected,
    /// as Windows Explorer does with a file's path.
    /// </summary>
    /// <summary>The look-up of the place typed last (called off by the next one, a lock or the window closing).</summary>
    private CancellationTokenSource? _addressCancel;

    /// <summary>For the tests: run where the place typed is looked up (to throw what Google Drive may throw there).</summary>
    internal Func<CancellationToken, Task>? AddressLookupForTesting;

    /// <summary>For the tests: told what the address bar's look-up says instead of a message box.</summary>
    internal Action<string>? AddressFailureForTesting;

    private void SayAddressFailure(string message)
    {
        if (AddressFailureForTesting is { } told) told(message);
        else Dialogs.Message(this, Loc.T("開けませんでした"), message);
    }

    private async Task GoToTypedAsync(string typed)
    {
        if (ShowsLockedVault()) return;
        var pane = _pane;
        var shown = NormalizeNfc(typed.Trim().Trim('"'));
        if (shown.Length == 0) return;
        if (ResolveTypedPath(_settings.Vaults, typed, pane.FsId, id => _host.ProviderFor(id) is not null) is not { } target || target.FsId.Length == 0)
        {
            Dialogs.Message(this, Loc.T("見つかりません"), Loc.F("「{0}」というフォルダーはドライブにありません。", shown));
            return;
        }
        var (fsId, rawPath) = target;
        var path = NormalizeNfc(rawPath);
        string? select = null;
        _addressCancel?.Cancel();
        var cancel = _addressCancel = new CancellationTokenSource();
        var token = cancel.Token;
        // (opening the vault and looking the path up both ask Google Drive: a failure, a request that timed out among them,
        // is said here, never left to the key handler that started this, neon H-12; a cancellation is this look-up's own
        // only when its token says so, Opus 1)
        try
        {
            if (AddressLookupForTesting is { } lookup) await lookup(token);
            token.ThrowIfCancellationRequested();
            var fileSystem = await FileSystemAsync(fsId);
            token.ThrowIfCancellationRequested();
            if (fileSystem is null)
            {
                SayAddressFailure(Loc.T("このドライブは切断されています。接続してから開いてください。"));
                return;
            }
            if (path.Length > 0)
            {
                var found = await fileSystem.FindAsync(path, token);
                token.ThrowIfCancellationRequested();
                switch (found)
                {
                    case null:
                        Dialogs.Message(this, Loc.T("見つかりません"), Loc.F("「{0}」というフォルダーはドライブにありません。", shown));
                        return;
                    case { IsDirectory: false } file:
                        select = file.Path;
                        path = Vault.VaultStorage.Parent(path);
                        break;
                }
            }
        }
        // Called off by its owner (another place typed, the vault locked, the window closed): nothing to say.
        catch (OperationCanceledException error) when (Cancellation.IsRequested(error, token)) { return; }
        // No answer in time (a request's timeout, TaskCanceledException included): said, and the place typed is in the
        // address bar again, so Enter tries once more.
        catch (Exception error) when (error is TimeoutException || Cancellation.IsTimeout(error, token))
        {
            if (_closed || token.IsCancellationRequested) return;
            SayAddressFailure(Loc.T("Google ドライブに接続できませんでした。もう一度お試しください。"));
            if (!_closed && !token.IsCancellationRequested) RetypeAddress(typed);
            return;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            if (token.IsCancellationRequested) return;
            Dialogs.Message(this, Loc.T("開けませんでした"), error.Message);
            return;
        }
        if (token.IsCancellationRequested || pane != _pane) return;
        await NavigateAsync(new ExplorerLocation(fsId, path));
        if (pane == _pane && select is not null && pane.Rows.FirstOrDefault(row => row.Path == select) is { } row)
        {
            _list.SelectedItems.Clear();
            _list.SelectedItem = row;
            _list.ScrollIntoView(row);
        }
    }

    // ---------------------------------------------------------------- the folders on the left

    /// <summary>
    /// A node of the tree: its folder, whether its folders are listed in it, and the listing under way (so a node opened
    /// while it is listed waits for that listing, rather than taking the node for listed and empty).
    /// </summary>
    private sealed class TreeTag(ExplorerLocation location)
    {
        public ExplorerLocation Location { get; } = location;
        public bool Loaded { get; set; }
        public Task? Loading { get; set; }
    }

    private sealed class FolderTreeViewItem(Action onUiaSelect) : TreeViewItem
    {
        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
            new FolderTreeViewItemAutomationPeer(this, onUiaSelect);
    }

    private sealed class FolderTreeViewItemAutomationPeer(FolderTreeViewItem owner, Action onUiaSelect)
        : System.Windows.Automation.Peers.TreeViewItemAutomationPeer(owner),
          System.Windows.Automation.Provider.ISelectionItemProvider
    {
        private static TreeView? AncestorTreeView(DependencyObject current)
        {
            for (var p = ItemsControl.ItemsControlFromItemContainer(current); p is not null; p = ItemsControl.ItemsControlFromItemContainer(p))
                if (p is TreeView tv) return tv;
            return null;
        }

        void System.Windows.Automation.Provider.ISelectionItemProvider.Select()
        {
            if (!IsEnabled())
                throw new System.Windows.Automation.ElementNotEnabledException();
            owner.IsSelected = true;
            onUiaSelect();
        }

        void System.Windows.Automation.Provider.ISelectionItemProvider.AddToSelection()
        {
            if (!IsEnabled())
                throw new System.Windows.Automation.ElementNotEnabledException();
            if (AncestorTreeView(owner) is { SelectedItem: not null } tree && !owner.IsSelected)
                throw new InvalidOperationException();
            owner.IsSelected = true;
            onUiaSelect();
        }
    }

    /// <summary>
    /// Whether a folder (or a vault's top) has folders in it, as last seen: a node of the tree shows its "›" only when it
    /// has (a vault that is locked, or a folder with files only, has none). Known from every listing of the folder (the
    /// list's, the tree's), and asked in the background, a few at a time, for the nodes shown before they are opened.
    /// </summary>
    private readonly Dictionary<ExplorerLocation, bool> _hasFolders = [];
    /// <summary>Two background checks at a time at most, so the folder the user goes to always finds a connection free.</summary>
    private readonly SemaphoreSlim _folderChecks = new(2, 2);

    /// <summary>For the tests: whether the tree knows the folder to have folders in it (null: not known yet).</summary>
    internal bool? HasFoldersForTesting(ExplorerLocation location) => _hasFolders.TryGetValue(location, out var has) ? has : null;

    /// <summary>For the tests: whether the tree's node of the folder shows its "›" (it has items to open), null when it is not in the tree.</summary>
    internal bool? TreeChevronForTesting(ExplorerLocation location) => FindTreeItem(location, expand: false) is { } item ? item.HasItems : null;

    /// <summary>A folder shown in the tree: hidden ones (".name") only while "隠しファイル" is on, as in Windows Explorer.</summary>
    private bool ShownInTree(string name) => Vault.DriveNameCodec.IsSafeName(name) && (_settings.ExplorerHiddenItems || !ExplorerPane.IsHidden(name));

    /// <summary>A folder was listed: whether it has folders in it is known now, and its node in the tree shows it.</summary>
    private void SetHasFolders(ExplorerLocation location, bool has)
    {
        _hasFolders[location] = has;
        if (FindTreeItem(location, expand: false) is not { Tag: TreeTag tag } item) return;
        if (tag.Loaded)
        {
            // (opened already: its children are the folders listed; one listed now that the node does not have yet comes in)
            if (has && item.Items.Count == 0) _ = FillTreeItemAsync(item, again: true);
            return;
        }
        var placeholder = item.Items.OfType<TreeViewItem>().Any(child => child.Tag is not TreeTag);
        if (has && !placeholder && item.Items.Count == 0) item.Items.Add(LoadingNode());
        else if (!has && placeholder && tag.Loading is not { IsCompleted: false }) item.Items.Clear();
    }

    /// <summary>The one line a node not opened yet has, so the tree shows its "›" (only when it has folders).</summary>
    private TreeViewItem LoadingNode() => new() { Header = Loc.T("読み込んでいます…"), IsEnabled = false, Style = TreeItemStyle, Padding = new Thickness(28, 0, 0, 0) };

    /// <summary>
    /// Asks, in the background, whether a node's folder has folders in it (its "›" follows), unless that is known
    /// (<paramref name="again"/>: asked again, what was known staying shown meanwhile). It waits until the folder the user
    /// went to is listed (it never takes the connections first), and answers from what was listed already when it can.
    /// </summary>
    private async Task CheckFoldersAsync(ExplorerLocation location, bool again = false)
    {
        if (!again && _hasFolders.ContainsKey(location)) return;
        if (_listings.TryGetValue(location, out var listed))
        {
            SetHasFolders(location, listed.Any(child => child.IsDirectory && ShownInTree(child.Name)));
            return;
        }
        await PaneIdleAsync();
        await _folderChecks.WaitAsync();
        try
        {
            await PaneIdleAsync();
            var lockCount = LockCount(location.FsId);
            if (!again && _hasFolders.ContainsKey(location) || _closed || await FileSystemAsync(location.FsId) is not { } fileSystem) return;
            if (!StillUnlocked(location.FsId, lockCount)) return;
            var items = (await fileSystem.ListAsync(location.Path))
                .Where(item => Vault.DriveNameCodec.IsSafeName(item.Name))
                .Select(item => ApplyOptimisticRename(location.FsId, item))
                .ToList();
            if (_closed || !StillUnlocked(location.FsId, lockCount)) return;
            _listings[location] = items;
            SetHasFolders(location, items.Any(child => child.IsDirectory && ShownInTree(child.Name)));
        }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException or ObjectDisposedException)
        {
            Console.Error.WriteLine($"Could not look into {CryptDrive.Windows.AppLog.Redacted(location.Path)} for the folder tree: {CryptDrive.Windows.AppLog.Describe(error)}");
        }
        finally { _folderChecks.Release(); }
    }

    /// <summary>
    /// The folders' pane works as Windows 11's: a click on a node (its name, not its "›") shows that folder, and so do the
    /// arrow keys; the "›" (or a double click) only opens or closes the node, never going anywhere. A node closed with the
    /// folder shown inside it keeps the mark itself (WPF marks it), without going there.
    /// </summary>
    private void WireTree()
    {
        _tree.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source || FindAncestor<ToggleButton>(source) is not null) return;
            if (FindAncestor<TreeViewItem>(source) is not { Tag: TreeTag tag, IsSelected: true }) return;
            if (tag.Location != _pane.Location) _ = NavigateAsync(tag.Location);
        }), handledEventsToo: true);
        // (a key that moved the mark goes there; "←"/"→" that only close or open a node, as "›" does, go nowhere)
        // A right click on a node opens its menu ("新しいタブで開く", "新しいウィンドウで開く") without going there.
        // (an empty menu from the start, as the list's: WPF opens a menu only for an element that has one already)
        _tree.ContextMenu = new ContextMenu();
        _tree.ContextMenuOpening += (_, e) =>
        {
            var menu = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject) is { } node ? TreeMenu(node) : null;
            if (menu is null) { e.Handled = true; return; }
            _tree.ContextMenu = menu;
        };
        // (the press of the right button never marks the node nor goes there: the folder shown stays as it is)
        _tree.PreviewMouseRightButtonDown += (_, e) => e.Handled = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject) is not null;
        _tree.PreviewKeyDown += (_, e) => { if (!e.IsRepeat) _treeKeySelection = _tree.SelectedItem; };
        _tree.KeyUp += (_, e) =>
        {
            if (e.Key != Key.Enter && ReferenceEquals(_tree.SelectedItem, _treeKeySelection)) return;
            if (e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Enter)) return;
            if (_tree.SelectedItem is TreeViewItem { Tag: TreeTag tag } && tag.Location != _pane.Location) _ = NavigateAsync(tag.Location);
        };
    }

    private object? _treeKeySelection;

    /// <summary>
    /// The vaults, as Windows 11's navigation pane shows them: closed, unless the user opened them ("›"); the nodes the user
    /// opened are opened again when the tree is built anew (the vaults changed, one was unlocked, the language changed).
    /// </summary>
    private void BuildTree()
    {
        _tree.Items.Clear();
        foreach (var vault in _settings.Vaults)
        {
            var unlocked = NativeUnlock.IsUnlocked(vault);
            var location = new ExplorerLocation(vault.Id, "");
            // (locked or not, the vault keeps its icon; a locked one has a small padlock after its name)
            var item = TreeItem(location, vault.Name, locked: !unlocked && !IsDemoVault(vault.Id), canExpand: unlocked);
            _tree.Items.Add(item);
            if (unlocked && _treeExpanded.Contains(location)) item.IsExpanded = true;
        }
        SelectInTree(_pane.Location);
    }

    /// <param name="locked">A drive that is disconnected: a quiet cloud indicator after its name.</param>
    private TreeViewItem TreeItem(ExplorerLocation location, string name, bool locked, bool canExpand)
    {
        // (a grid, not a horizontal stack: the name gets the room left, and a long one ends in "…" inside the pane)
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new Image { Source = location.Path.Length == 0 ? CryptDriveWindow.AppIconImage : ShellIcons.Icon("folder", true), Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        RenderOptions.SetBitmapScalingMode(header.Children[^1], BitmapScalingMode.HighQuality);
        var text = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name };
        Grid.SetColumn(text, 1);
        header.Children.Add(text);
        if (locked)
        {
            var indicator = new TextBlock { Text = "\uE753", FontFamily = CryptDriveWindow.IconFont, FontSize = 11, Opacity = 0.65, Margin = new Thickness(6, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = Loc.T("切断中") };
            System.Windows.Automation.AutomationProperties.SetName(indicator, Loc.T("切断中"));
            Grid.SetColumn(indicator, 2);
            header.Children.Add(indicator);
        }
        var tag = new TreeTag(location);
        // (each level further in by 12 DIP, inside its own row: the row's highlight spans the pane, as Windows 11's)
        var depth = location.Path.Length == 0 ? 0 : location.Path.Count(c => c == '/') + 1;
        TreeViewItem item = null!;
        item = new FolderTreeViewItem(() =>
        {
            if (!_closed && item.IsSelected && location != _pane.Location)
                _ = NavigateAsync(location);
        })
        {
            Header = header,
            Tag = tag,
            Style = TreeItemStyle,
            Padding = new Thickness(depth * TreeIndent, 0, 0, 0)
        };
        // (what UI Automation and screen readers name the node: the folder's name, not the header panel's type)
        System.Windows.Automation.AutomationProperties.SetName(item, locked ? $"{name} ({Loc.T("切断中")})" : name);
        // The node shows its "›" only for a folder known to have folders in it; not known yet, that is asked in the
        // background. A locked vault never has one.
        if (canExpand)
        {
            if (_hasFolders.TryGetValue(location, out var has)) { if (has) item.Items.Add(LoadingNode()); }
            else _ = CheckFoldersAsync(location);
        }
        item.Expanded += async (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, item)) return;
            _treeExpanded.Add(location);
            await FillTreeItemAsync(item);
            if (!_closed && IsInside(_pane.Location, location)) SelectInTree(_pane.Location);
        };
        item.Collapsed += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, item)) return;
            _treeExpanded.Remove(location);
            // (the folder shown was inside: the node closed is marked instead, as the deepest one in sight)
            if (IsInside(_pane.Location, location)) SelectInTree(_pane.Location);
        };
        AttachDropTarget(item, () => location);
        return item;
    }

    /// <summary>How much further in each level of the folders' pane is (DIP): 12, as Windows 11's navigation pane.</summary>
    internal const double TreeIndent = 12;

    [ThreadStatic] private static Style? _treeItemStyle;

    /// <summary>
    /// A node of the folders' pane, drawn as Windows 11's navigation pane draws it. Its own row (<c>HeaderRow</c>: the
    /// "›" / "⌄", the icon and the name) is apart from the nodes inside it (<c>ItemsHost</c>, under the row), so only
    /// that row is ever lit: the folder selected (a grey row with the blue pill at its left) and the folder pointed at
    /// (the row under the mouse, never the nodes above it). The "›" has a fixed place at the row's left, hidden only for
    /// a node with nothing to open (an 18 DIP column, its chevron 8.5 DIP). The rows are 28 DIP high (22 in the compact
    /// view: the window's resource), 1 DIP apart above and below: a row every 30 DIP (24), as Windows 11's.
    /// </summary>
    private static Style TreeItemStyle => _treeItemStyle ??= (Style)System.Windows.Markup.XamlReader.Parse($$"""
        <Style {{XamlNamespaces}} TargetType="TreeViewItem">
          <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
          <Setter Property="Background" Value="Transparent"/>
          <Setter Property="Foreground" Value="{DynamicResource TextFillColorPrimaryBrush}"/>
          <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
          <Setter Property="FontSize" Value="{{ExplorerFontSize}}"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="TreeViewItem">
                <Grid>
                  <Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/></Grid.RowDefinitions>
                  <Border x:Name="HeaderRow" Height="{DynamicResource {{TreeRowHeightKey}}}" MinHeight="22" CornerRadius="4" Margin="0,1,4,1" Background="Transparent">
                    <Grid>
                      <Border x:Name="Pill" Width="3" Height="16" CornerRadius="1.5" HorizontalAlignment="Left" VerticalAlignment="Center" Visibility="Collapsed" Background="{DynamicResource AccentFillColorDefaultBrush}"/>
                      <Grid Margin="{TemplateBinding Padding}">
                        <Grid.ColumnDefinitions><ColumnDefinition Width="18"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                        <ToggleButton x:Name="Expander" Width="18" Height="18" Focusable="False" ClickMode="Press" VerticalAlignment="Center"
                                      IsChecked="{Binding IsExpanded, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}">
                          <ToggleButton.Template>
                            <ControlTemplate TargetType="ToggleButton">
                              <Border Background="Transparent">
                                <TextBlock x:Name="Glyph" Text="&#xE76C;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="8.5" Opacity="0.8" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                              </Border>
                              <ControlTemplate.Triggers>
                                <Trigger Property="IsChecked" Value="True"><Setter TargetName="Glyph" Property="Text" Value="&#xE70D;"/></Trigger>
                              </ControlTemplate.Triggers>
                            </ControlTemplate>
                          </ToggleButton.Template>
                        </ToggleButton>
                        <ContentPresenter x:Name="PART_Header" Grid.Column="1" ContentSource="Header" Margin="4,0,6,0" HorizontalAlignment="Stretch" VerticalAlignment="Center"/>
                      </Grid>
                    </Grid>
                  </Border>
                  <ItemsPresenter x:Name="ItemsHost" Grid.Row="1" Visibility="Collapsed"/>
                </Grid>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsExpanded" Value="True"><Setter TargetName="ItemsHost" Property="Visibility" Value="Visible"/></Trigger>
                  <Trigger Property="HasItems" Value="False"><Setter TargetName="Expander" Property="Visibility" Value="Hidden"/></Trigger>
                  <Trigger SourceName="HeaderRow" Property="IsMouseOver" Value="True"><Setter TargetName="HeaderRow" Property="Background" Value="{DynamicResource PlainDriveTreeHoverBrush}"/></Trigger>
                  <Trigger Property="IsSelected" Value="True">
                    <Setter TargetName="HeaderRow" Property="Background" Value="{DynamicResource PlainDriveTreeSelectedBrush}"/>
                    <Setter TargetName="Pill" Property="Visibility" Value="Visible"/>
                  </Trigger>
                  <Trigger Property="IsEnabled" Value="False"><Setter TargetName="PART_Header" Property="Opacity" Value="0.6"/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
          <Setter Property="ItemsPanel">
            <Setter.Value>
              <ItemsPanelTemplate><StackPanel/></ItemsPanelTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """);

    /// <summary>
    /// The menu of a node of the folders' pane (a right click): "新しいタブで開く" and "新しいウィンドウで開く" when
    /// unlocked, plus "名前を変更する…" on a signed-in Google Drive vault root (1:1 Drive folder &amp; display name sync).
    /// </summary>
    private ContextMenu? TreeMenu(TreeViewItem item)
    {
        if (item.Tag is not TreeTag { Location: var location } || VaultOf(location.FsId) is not { } vault) return null;
        var unlocked = NativeUnlock.IsUnlocked(vault);
        var canRenameRoot = location.Path.Length == 0 && _host.RenameVault is not null
            && ((Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder) && Google.GoogleAccount.IsVaultAccountSignedIn(vault)) || vault.Id == DemoVault.VaultId);
        if (!unlocked && !canRenameRoot) return null;
        var menu = new ContextMenu();
        if (unlocked)
        {
            menu.Items.Add(MenuItem(Loc.T("新しいタブで開く"), () => NewTab(location), "\uE8A0", badge: "\uE710"));
            menu.Items.Add(MenuItem(Loc.T("新しいウィンドウで開く"), () => OpenInNewWindow(location), "\uE8A7"));
        }
        if (canRenameRoot)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(MenuItem(Loc.T("名前を変更する…"), () => _ = _host.RenameVault!(this, vault.Id), "\uE8AC"));
        }
        return Compact(menu);
    }

    /// <summary>Whether <paramref name="location"/> is <paramref name="folder"/> or inside it.</summary>
    internal static bool IsInside(ExplorerLocation location, ExplorerLocation folder) =>
        location.FsId == folder.FsId && (folder.Path.Length == 0 || location.Path == folder.Path || location.Path.StartsWith(folder.Path + "/", StringComparison.Ordinal));

    /// <summary>
    /// Lists a node's folders into it, once (again with <paramref name="again"/>). A node already being listed waits for
    /// that listing: the node is taken as listed only once its folders are in it, so marking the folder shown never stops
    /// at a node whose folders have not come in yet.
    /// </summary>
    private Task FillTreeItemAsync(TreeViewItem item, bool again = false)
    {
        if (item.Tag is not TreeTag tag) return Task.CompletedTask;
        if (tag.Loading is { IsCompleted: false } loading)
        {
            if (!again) return loading;
            return tag.Loading = Again(loading);
        }
        if (tag.Loaded && !again) return Task.CompletedTask;
        return tag.Loading = ListTreeFoldersAsync(item, tag);

        async Task Again(Task before)
        {
            try { await before; }
            catch (Exception error) when (IsExpected(error) || error is ObjectDisposedException) { }
            await ListTreeFoldersAsync(item, tag);
        }
    }

    private async Task ListTreeFoldersAsync(TreeViewItem item, TreeTag tag)
    {
        var lockCount = LockCount(tag.Location.FsId);
        try
        {
            if (await FileSystemAsync(tag.Location.FsId) is not { } fileSystem) return;
            if (_closed || !StillUnlocked(tag.Location.FsId, lockCount)) return;
            // (a folder listed already, by the list or a check of the tree, opens at once from that listing)
            if (!_listings.TryGetValue(tag.Location, out var listing))
            {
                listing = (await fileSystem.ListAsync(tag.Location.Path))
                    .Where(child => Vault.DriveNameCodec.IsSafeName(child.Name))
                    .Select(child => ApplyOptimisticRename(tag.Location.FsId, child))
                    .ToList();
                if (_closed || !StillUnlocked(tag.Location.FsId, lockCount)) return;
                _listings[tag.Location] = listing;
            }
            var folders = listing.Where(child => child.IsDirectory && ShownInTree(child.Name)).OrderBy(child => child.Name, NaturalOrder.Instance).ToList();
            _hasFolders[tag.Location] = folders.Count > 0;
            item.Items.Clear();
            foreach (var folder in folders)
            {
                var location = new ExplorerLocation(tag.Location.FsId, folder.Path);
                var child = TreeItem(location, folder.Name, locked: false, canExpand: true);
                item.Items.Add(child);
                // (a node the user had opened is opened again)
                if (_treeExpanded.Contains(location)) child.IsExpanded = true;
            }
            tag.Loaded = true;
        }
        catch (Exception error) when (IsExpected(error) || error is ObjectDisposedException)
        {
            if (_closed || !StillUnlocked(tag.Location.FsId, lockCount)) return;
            item.Items.Clear();
            item.Items.Add(new TreeViewItem { Header = new TextBlock { Text = error.Message, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = error.Message }, IsEnabled = false, Style = TreeItemStyle, Padding = new Thickness(item.Padding.Left + TreeIndent, 0, 0, 0) });
            tag.Loaded = false;
        }
        // The folder shown is in this node: its mark goes down to it, as far as the tree is open.
        if (IsInside(_pane.Location, tag.Location)) SelectInTree(_pane.Location);
    }

    /// <summary>
    /// A folder changed (a folder made, deleted, moved or copied in it, or F5): its node in the tree lists its folders
    /// again when it was opened, and otherwise asks again whether it has any (its "›" follows).
    /// </summary>
    private void RefreshTreeFolder(string fsId, string folder)
    {
        var location = new ExplorerLocation(fsId, folder);
        if (FindTreeItem(location, expand: false) is not { Tag: TreeTag tag } item) return;
        if (tag.Loaded) { _ = FillTreeItemAsync(item, again: true); return; }
        // (what was known stays shown until the answer comes: the "›" never goes and comes back meanwhile)
        _ = CheckFoldersAsync(location, again: true);
    }

    private void RemoveDeletedFoldersFromTree(string fsId, IReadOnlyList<string> deletedDirs)
    {
        if (deletedDirs.Count == 0) return;
        bool IsRemovedDir(string path) => deletedDirs.Any(dir => IsSameOrInside(path, dir));
        _treeExpanded.RemoveWhere(loc => loc.FsId == fsId && loc.Path.Length > 0 && IsRemovedDir(loc.Path));
        foreach (var loc in _hasFolders.Keys.Where(loc => loc.FsId == fsId && loc.Path.Length > 0 && IsRemovedDir(loc.Path)).ToArray())
            _hasFolders.Remove(loc);
        foreach (var parentPath in deletedDirs.Select(Vault.VaultStorage.Parent).Distinct(StringComparer.Ordinal))
        {
            var parentLoc = new ExplorerLocation(fsId, parentPath);
            if (FindTreeItem(parentLoc, expand: false) is { Tag: TreeTag { Loaded: true } } parentNode)
            {
                foreach (var child in parentNode.Items.OfType<TreeViewItem>()
                    .Where(node => node.Tag is TreeTag childTag && IsRemovedDir(childTag.Location.Path)).ToArray())
                    parentNode.Items.Remove(child);
                _hasFolders[parentLoc] = parentNode.Items.Count > 0;
            }
            else if (_listings.TryGetValue(parentLoc, out var listed))
            {
                SetHasFolders(parentLoc, listed.Any(child => child.IsDirectory && ShownInTree(child.Name)));
            }
        }
    }

    private TreeViewItem? FindTreeItem(ExplorerLocation location, bool expand)
    {
        var item = _tree.Items.OfType<TreeViewItem>().FirstOrDefault(node => node.Tag is TreeTag tag && tag.Location.FsId == location.FsId);
        if (item is null || location.Path.Length == 0) return item;
        var path = "";
        foreach (var part in location.Path.Split('/'))
        {
            path = Vault.VaultStorage.Combine(path, part);
            var next = item.Items.OfType<TreeViewItem>().FirstOrDefault(node => node.Tag is TreeTag tag && tag.Location.Path == path);
            if (next is null) return expand ? item : null;
            item = next;
        }
        return item;
    }

    /// <summary>
    /// Marks the pane's folder in the tree, as Windows 11's navigation pane does: nothing is opened for it; the deepest
    /// node in sight on the way to it is marked (the vault, while it is closed; the folder itself once the nodes above it
    /// are open). A node opened later, with the folder shown inside it, moves the mark down once its folders are listed.
    /// </summary>
    private void SelectInTree(ExplorerLocation location)
    {
        var item = _tree.Items.OfType<TreeViewItem>().FirstOrDefault(node => node.Tag is TreeTag tag && tag.Location.FsId == location.FsId);
        if (item is null) return;
        var path = "";
        foreach (var part in location.Path.Length == 0 ? [] : location.Path.Split('/'))
        {
            if (!item.IsExpanded) break;
            path = Vault.VaultStorage.Combine(path, part);
            var next = item.Items.OfType<TreeViewItem>().FirstOrDefault(node => node.Tag is TreeTag tag && tag.Location.Path == path);
            if (next is null) break;
            item = next;
        }
        if (!item.IsSelected) item.IsSelected = true;
        _treeKeySelection = _tree.SelectedItem;
        // (its own row only, up or down: the pane never scrolls sideways, and the nodes inside it are not pulled into sight)
        if (item.Template?.FindName("HeaderRow", item) is FrameworkElement row) row.BringIntoView();
        else item.BringIntoView();
    }

    // ---------------------------------------------------------------- the list

    /// <summary>
    /// The list in the view chosen in "表示 ▾": the details (the columns), or the items as icons of a size, in a list, or as
    /// tiles (the items wrap; the list as Windows' "一覧" wraps into columns and scrolls sideways).
    /// </summary>
    private void ApplyView()
    {
        var mode = ViewMode;
        var checkBoxes = _settings.ExplorerItemCheckBoxes;
        var selected = _list.SelectedItems.Cast<ExplorerRow>().Select(row => row.Path).ToHashSet(StringComparer.Ordinal);
        ApplyRowHeights();
        // (a view changed under the same rows left the list's containers and its selection half of the old view's: the
        // rows are bound again, so their containers are made anew for the view, and the selection is put back)
        _list.ItemsSource = null;
        _list.SelectionMode = SelectionMode.Extended;
        if (mode == "Details")
        {
            _list.ItemTemplate = null;
            _list.ItemsPanel = _detailsPanel ?? _list.ItemsPanel;
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(_list, ScrollBarVisibility.Auto);
            BuildListColumns();
        }
        else
        {
            _list.View = null;
            _selectAll = null;
            _list.ItemsPanel = WrapPanelTemplate(vertical: mode == "List");
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, mode == "List" ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(_list, mode == "List" ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
            _list.ItemTemplate = ItemTemplate(mode, checkBoxes);
            _list.ItemContainerStyle = ItemStyle(this);
        }
        _list.ItemsSource = _pane.Rows;
        RestoreSelection(selected);
        UpdateViewToggles();
    }

    /// <summary>Selects again the rows of these paths (after the rows were drawn anew, or the view changed).</summary>
    private void RestoreSelection(IReadOnlySet<string> paths)
    {
        if (paths.Count == 0) return;
        foreach (var row in _pane.Rows.Where(row => paths.Contains(row.Path))) _list.SelectedItems.Add(row);
    }

    /// <summary>
    /// The columns of the details, as Windows 11's File Explorer has them (名前, 状態, 更新日時, 種類, サイズ), each with
    /// the narrowest it can be dragged to (Windows' own: a column never goes out of sight), and fixed in their order (no
    /// dragging a column elsewhere: GridView's column reordering drew a blue line over the headers' parting lines).
    /// </summary>
    private void BuildListColumns()
    {
        var view = new GridView { AllowsColumnReorder = false };
        var checkBoxes = _settings.ExplorerItemCheckBoxes;
        _columnTitles.Clear();
        ExplorerColumn Column(string header, string key, double width, double minWidth, DataTemplate? template, string? member = null, bool centered = false)
        {
            _columnTitles[key] = header;
            var padding = key == "Name" && checkBoxes ? new Thickness(6, 0, 8, 0) : centered ? new Thickness(4, 0, 4, 0) : new Thickness(12, 0, 8, 0);
            var column = new ExplorerColumn
            {
                Header = new GridViewColumnHeader { Content = header, Tag = key, HorizontalContentAlignment = centered ? HorizontalAlignment.Center : HorizontalAlignment.Left, Padding = padding, Focusable = false, FocusVisualStyle = null },
                MinWidth = minWidth, Width = width
            };
            if (template is not null) column.CellTemplate = template;
            else if (member is not null) column.DisplayMemberBinding = new Binding(member);
            view.Columns.Add(column);
            return column;
        }
        Column(Loc.T("名前"), "Name", 360, NameMinWidth(checkBoxes), NameTemplate(checkBoxes));
        Column(Loc.T("状態"), "Status", 64, 56, StatusTemplate, centered: true);
        Column(Loc.T("更新日時"), "Modified", 160, 100, SecondaryTextTemplate(nameof(ExplorerRow.ModifiedText)));
        Column(Loc.T("種類"), "Type", 160, 80, SecondaryTextTemplate(nameof(ExplorerRow.TypeName)));
        Column(Loc.T("サイズ"), "Size", 100, 75, SizeTemplate);
        var header = new Style(typeof(GridViewColumnHeader));
        header.Setters.Add(new Setter(TemplateProperty, ColumnHeaderTemplate));
        header.Setters.Add(new Setter(HeightProperty, ColumnHeaderHeight));
        header.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension(ColumnHeaderForegroundBrushKey)));
        header.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Left));
        header.Setters.Add(new Setter(FontSizeProperty, ExplorerFontSize));
        // (a header is never focused: no frame around it, nor around its edge)
        header.Setters.Add(new Setter(FocusableProperty, false));
        header.Setters.Add(new Setter(FocusVisualStyleProperty, null));
        view.ColumnHeaderContainerStyle = header;
        _list.View = view;
        _list.ItemContainerStyle = RowStyle(this);
    }

    /// <summary>The narrowest the "名前" column can be (Windows 11's: 140 DIP; 164 with the item check boxes).</summary>
    internal static double NameMinWidth(bool checkBoxes) => checkBoxes ? 164 : 140;

    /// <summary>
    /// The style of the list's rows: the theme's row of a GridView (its template has the GridViewRowPresenter that
    /// draws the columns' cells; the theme's plain ListViewItem style has only a ContentPresenter, and a row based on
    /// it showed the row object's type name instead of its name, date, type and size), with the row's dimming, the
    /// drop target and the height.
    /// </summary>
    internal static Style RowStyle(FrameworkElement owner)
    {
        var basedOn = owner.TryFindResource(GridView.GridViewItemContainerStyleKey) as Style ?? owner.TryFindResource(typeof(ListViewItem)) as Style;
        var style = new Style(typeof(ListViewItem), basedOn);
        // (a rounded grey row when selected, no blue bar at its left: Windows 11 puts that bar only in the folders' pane)
        style.Setters.Add(new Setter(TemplateProperty, RowTemplate));
        style.Setters.Add(new Setter(FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(ToolTipProperty, new Binding(nameof(ExplorerRow.FolderTip))));
        style.Setters.Add(new Setter(OpacityProperty, new Binding(nameof(ExplorerRow.RowOpacity))));
        style.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(AllowDropProperty, true));
        // (28 DIP; 22 in the compact view: the window's resource, so the rows follow when it changes)
        style.Setters.Add(new Setter(MinHeightProperty, new DynamicResourceExtension(ListRowHeightKey)));
        // (Explorer's 12 DIP text: the theme's rows have 14 of their own)
        style.Setters.Add(new Setter(FontSizeProperty, ExplorerFontSize));
        style.Setters.Add(new Setter(HeightProperty, new DynamicResourceExtension(ListRowFixedHeightKey)));
        // (UI Automation and screen readers name a row by the file's name, not the row object's type)
        style.Setters.Add(new Setter(System.Windows.Automation.AutomationProperties.NameProperty, new Binding(nameof(ExplorerRow.Name))));
        return style;
    }

    /// <summary>The style of an item shown as an icon, in a list or as a tile: the theme's item, with the dimming and the drop target.</summary>
    internal static Style ItemStyle(FrameworkElement owner)
    {
        var style = new Style(typeof(ListViewItem), owner.TryFindResource(typeof(ListViewItem)) as Style);
        style.Setters.Add(new Setter(TemplateProperty, ItemTemplateOfIcons));
        style.Setters.Add(new Setter(FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(ToolTipProperty, new Binding(nameof(ExplorerRow.FolderTip))));
        style.Setters.Add(new Setter(OpacityProperty, new Binding(nameof(ExplorerRow.RowOpacity))));
        style.Setters.Add(new Setter(AllowDropProperty, true));
        // (each item is as large as its card, no more: a press beside it is on the list's empty space and starts the
        // selection rectangle, and the rectangle meets the items where they are drawn)
        style.Setters.Add(new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Left));
        style.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Top));
        style.Setters.Add(new Setter(MarginProperty, new Thickness(2)));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(2)));
        style.Setters.Add(new Setter(FontSizeProperty, ExplorerFontSize));
        style.Setters.Add(new Setter(VerticalContentAlignmentProperty, VerticalAlignment.Top));
        style.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Left));
        style.Setters.Add(new Setter(System.Windows.Automation.AutomationProperties.NameProperty, new Binding(nameof(ExplorerRow.Name))));
        return style;
    }

    [ThreadStatic] private static ControlTemplate? _rowTemplate, _iconItemTemplate;

    /// <summary>What lights an item (pointed at, selected, a drop target), the same for the rows and the icons.</summary>
    private const string ItemTriggers = """
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource PlainDriveRowHoverBrush}"/></Trigger>
            <Trigger Property="IsSelected" Value="True">
              <Setter TargetName="Back" Property="Background" Value="{DynamicResource PlainDriveRowSelectedBrush}"/>
              <Setter TargetName="Back" Property="BorderBrush" Value="{DynamicResource PlainDriveRowSelectedBorderBrush}"/>
            </Trigger>
            <MultiTrigger>
              <MultiTrigger.Conditions><Condition Property="IsSelected" Value="True"/><Condition Property="IsMouseOver" Value="True"/></MultiTrigger.Conditions>
              <Setter TargetName="Back" Property="Background" Value="{DynamicResource PlainDriveRowSelectedHoverBrush}"/>
              <Setter TargetName="Back" Property="BorderBrush" Value="{DynamicResource PlainDriveRowSelectedBorderBrush}"/>
            </MultiTrigger>
            <DataTrigger Binding="{Binding IsDropTarget}" Value="True">
              <Setter TargetName="Back" Property="BorderBrush" Value="{DynamicResource AccentFillColorDefaultBrush}"/>
              <Setter TargetName="Back" Property="Background" Value="{DynamicResource PlainDriveRowSelectedBrush}"/>
            </DataTrigger>
          </ControlTemplate.Triggers>
        """;

    /// <summary>
    /// A row of the details, as Windows 11's File Explorer draws it: a rounded grey back when pointed at or selected (a
    /// faint frame when selected), and no blue bar at its left (the theme's row has one; Explorer has it only in the
    /// folders' pane). The cells are the GridView's (GridViewRowPresenter).
    /// </summary>
    private static ControlTemplate RowTemplate => _rowTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse($$"""
        <ControlTemplate {{XamlNamespaces}} TargetType="ListViewItem">
          <Border x:Name="Back" CornerRadius="4" Margin="0,0.5,4,0.5" Background="Transparent" BorderBrush="Transparent" BorderThickness="1" MinHeight="{TemplateBinding MinHeight}">
            <GridViewRowPresenter Content="{TemplateBinding Content}" Columns="{TemplateBinding GridView.ColumnCollection}" VerticalAlignment="Center" SnapsToDevicePixels="{TemplateBinding SnapsToDevicePixels}"/>
          </Border>
        {{ItemTriggers}}
        </ControlTemplate>
        """);

    /// <summary>An item shown as an icon, in a list or as a tile: the same rounded back as a row, no blue bar.</summary>
    private static ControlTemplate ItemTemplateOfIcons => _iconItemTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse($$"""
        <ControlTemplate {{XamlNamespaces}} TargetType="ListViewItem">
          <Border x:Name="Back" CornerRadius="4" Background="Transparent" BorderBrush="Transparent" BorderThickness="1" Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="{TemplateBinding VerticalContentAlignment}" SnapsToDevicePixels="{TemplateBinding SnapsToDevicePixels}"/>
          </Border>
        {{ItemTriggers}}
        </ControlTemplate>
        """);

    [ThreadStatic] private static Dictionary<bool, ItemsPanelTemplate>? _wrapPanels;
    private static Dictionary<bool, ItemsPanelTemplate> WrapPanels => _wrapPanels ??= [];

    private static ItemsPanelTemplate WrapPanelTemplate(bool vertical)
    {
        if (WrapPanels.TryGetValue(vertical, out var known)) return known;
        var template = (ItemsPanelTemplate)System.Windows.Markup.XamlReader.Parse($"""
            <ItemsPanelTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <WrapPanel Orientation="{(vertical ? "Vertical" : "Horizontal")}" Margin="4,4,4,4"/>
            </ItemsPanelTemplate>
            """);
        return WrapPanels[vertical] = template;
    }

    /// <summary>
    /// The headers' contents: the column's name, the small arrow of the column the list is sorted by (up: ascending), as
    /// Explorer's header has it, and with the item check boxes, "すべて選択" before "名前".
    /// </summary>
    private void UpdateSortMarks()
    {
        if (_list.View is not GridView view) { _selectAll = null; return; }
        _selectAll = null;
        foreach (var column in view.Columns)
        {
            if (column.Header is not GridViewColumnHeader { Tag: string key } header) continue;
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            if (key == "Name" && _settings.ExplorerItemCheckBoxes)
            {
                _selectAll = new CheckBox { Style = ExplorerCheckBoxStyle, Focusable = false, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = Loc.T("すべて選択") };
                System.Windows.Automation.AutomationProperties.SetName(_selectAll, Loc.T("すべて選択"));
                _selectAll.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (AllSelected()) _list.UnselectAll();
                    else _list.SelectAll();
                    UpdateSelectAll();
                };
                content.Children.Add(_selectAll);
            }
            content.Children.Add(new TextBlock { Text = _columnTitles.GetValueOrDefault(key, key), VerticalAlignment = VerticalAlignment.Center });
            if (key == _pane.SortColumn)
                content.Children.Add(new TextBlock { Text = _pane.SortDescending ? "" : "", FontFamily = CryptDriveWindow.IconFont, FontSize = 9, Opacity = 0.7, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            header.Content = content;
        }
        UpdateSelectAll();
    }

    private bool AllSelected()
    {
        var items = _pane.Rows.Count(row => !row.IsGhost);
        return items > 0 && SelectedRows.Count >= items;
    }

    /// <summary>"すべて選択" follows the selection: ticked when all is, a dash when some is, empty when nothing is.</summary>
    private void UpdateSelectAll()
    {
        if (_selectAll is null) return;
        _selectAll.IsChecked = AllSelected() ? true : SelectedRows.Count > 0 ? null : false;
    }

    [ThreadStatic] private static ControlTemplate? _columnHeaderTemplate;

    /// <summary>
    /// A column header as Windows 11's: the words at the left on a plain background (lit when pointed at), a short faint
    /// line at its right edge, and the edge itself to drag (PART_HeaderGripper, which GridView resizes the column by:
    /// never focused, so no frame is drawn around it). The header after the last column (Role Padding) has no line.
    /// </summary>
    private static ControlTemplate ColumnHeaderTemplate => _columnHeaderTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="GridViewColumnHeader">
          <Border Background="Transparent" BorderBrush="{DynamicResource PlainDriveColumnHeaderBorderBrush}" BorderThickness="0,0,0,1" SnapsToDevicePixels="True">
            <Grid Background="Transparent">
              <Border x:Name="Back" Background="Transparent" Margin="0,2,1,2" CornerRadius="4" Padding="{TemplateBinding Padding}">
                <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="Center" RecognizesAccessKey="False"/>
              </Border>
              <Rectangle x:Name="Line" Width="1" HorizontalAlignment="Right" Margin="0,6,0,6" Fill="{DynamicResource PlainDriveColumnDividerBrush}" IsHitTestVisible="False"/>
              <Thumb x:Name="PART_HeaderGripper" Width="9" HorizontalAlignment="Right" Margin="0,0,-4,0" Cursor="SizeWE" Focusable="False" FocusVisualStyle="{x:Null}">
                <Thumb.Template>
                  <ControlTemplate TargetType="Thumb"><Border Background="Transparent"/></ControlTemplate>
                </Thumb.Template>
              </Thumb>
            </Grid>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource PlainDriveRowHoverBrush}"/></Trigger>
            <Trigger Property="IsPressed" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorTertiaryBrush}"/></Trigger>
            <Trigger Property="Role" Value="Padding">
              <Setter TargetName="Line" Property="Visibility" Value="Collapsed"/>
              <Setter TargetName="PART_HeaderGripper" Property="Visibility" Value="Collapsed"/>
              <Setter TargetName="Back" Property="Background" Value="Transparent"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    private const string XamlNamespaces = """xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" """;

    /// <summary>A style that shows its element only while the row's <see cref="ExplorerRow.LocalState"/> is <paramref name="state"/>.</summary>
    private static string ShownFor(string type, string state) => $$"""
        <{{type}}.Style><Style TargetType="{{type}}"><Setter Property="Visibility" Value="Collapsed"/><Style.Triggers><DataTrigger Binding="{Binding LocalState}" Value="{{state}}"><Setter Property="Visibility" Value="Visible"/></DataTrigger></Style.Triggers></Style></{{type}}.Style>
        """;

    /// <summary>
    /// The "状態" icon of an item, as Windows 11's File Explorer draws it: the sync arrows while it is uploaded, the blue
    /// cloud outline in CryptDrive's indigo for "オンライン時に使用可能", an emerald tick in an emerald circle for "このデバイス上で
    /// 使用可能", and a white tick on an emerald disc for "このデバイス上に常に保持"; nothing for a vault not shown in Windows Explorer. Its tooltip says which.
    /// </summary>
    private static string StatusBadge(string attributes) => $$"""
        <Grid Width="16" Height="16" Background="Transparent" ToolTip="{Binding LocalStateTip}" AutomationProperties.Name="{Binding LocalStateTip}" {{attributes}}>
          <Grid.Style><Style TargetType="Grid"><Style.Triggers><DataTrigger Binding="{Binding LocalState}" Value="None"><Setter Property="Visibility" Value="Collapsed"/></DataTrigger></Style.Triggers></Style></Grid.Style>
          <TextBlock Text="&#xE895;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="13" HorizontalAlignment="Center" VerticalAlignment="Center" Foreground="{DynamicResource AccentTextFillColorPrimaryBrush}">{{ShownFor("TextBlock", "Uploading")}}</TextBlock>
          <TextBlock Text="&#xE753;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="14" HorizontalAlignment="Center" VerticalAlignment="Center" Foreground="{DynamicResource PlainDriveCloudBrush}">{{ShownFor("TextBlock", "OnlineOnly")}}</TextBlock>
          <Grid>{{ShownFor("Grid", "Available")}}
            <Ellipse Width="14" Height="14" Stroke="{DynamicResource PlainDriveKeptBrush}" StrokeThickness="1.3"/>
            <TextBlock Text="&#xE73E;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="8" FontWeight="Bold" Foreground="{DynamicResource PlainDriveKeptBrush}" HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Grid>
          <Grid>{{ShownFor("Grid", "AlwaysAvailable")}}
            <Ellipse Width="14" Height="14" Fill="{DynamicResource PlainDriveKeptBrush}"/>
            <TextBlock Text="&#xE73E;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="8" FontWeight="Bold" Foreground="White" HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Grid>
        </Grid>
        """;

    /// <summary>
    /// An item's check box (項目チェック ボックス), as Windows 11's: shown while the item is pointed at or selected (and
    /// always there to click). It ticks the item's selection alone: the other selected items stay selected, no Ctrl needed.
    /// </summary>
    private static string CheckBoxXaml(string attributes) => $$$"""
        <Border x:Name="CheckHost" Background="Transparent" {{{attributes}}}>
          <Border.Style><Style TargetType="Border"><Setter Property="Opacity" Value="0"/><Style.Triggers>
            <DataTrigger Binding="{Binding IsMouseOver, RelativeSource={RelativeSource AncestorType=ListViewItem}}" Value="True"><Setter Property="Opacity" Value="1"/></DataTrigger>
            <DataTrigger Binding="{Binding IsSelected, RelativeSource={RelativeSource AncestorType=ListViewItem}}" Value="True"><Setter Property="Opacity" Value="1"/></DataTrigger>
          </Style.Triggers></Style></Border.Style>
          <CheckBox x:Name="Check" Style="{DynamicResource {{{CheckBoxStyleKey}}}}" Focusable="False" VerticalAlignment="Center" AutomationProperties.Name="{Binding Name}"
                    IsChecked="{Binding IsSelected, RelativeSource={RelativeSource AncestorType=ListViewItem}, Mode=TwoWay}"/>
        </Border>
        """;

    /// <summary>The resource keys of the check boxes' style and of the Fluent 2 layered surfaces (see <see cref="BuildLayout"/>).</summary>
    private const string CheckBoxStyleKey = "PlainDriveExplorerCheckBox", ContentBrushKey = "PlainDriveContentBrush";
    private const string TabStripBrushKey = "PlainDriveTabStripBrush", AddressLayerBrushKey = "PlainDriveAddressLayerBrush",
        ActiveTabBorderBrushKey = "PlainDriveActiveTabBorderBrush", InactiveTabHoverBrushKey = "PlainDriveInactiveTabHoverBrush",
        InputBackgroundBrushKey = "PlainDriveInputBackgroundBrush", InputBorderBrushKey = "PlainDriveInputBorderBrush",
        InputBorderHoverBrushKey = "PlainDriveInputBorderHoverBrush", CommandBarBrushKey = "PlainDriveCommandBarBrush",
        CommandBarBorderBrushKey = "PlainDriveCommandBarBorderBrush", CommandSeparatorBrushKey = "PlainDriveCommandSeparatorBrush",
        NavPaneBrushKey = "PlainDriveNavPaneBrush", PaneDividerBrushKey = "PlainDrivePaneDividerBrush",
        TreeHoverBrushKey = "PlainDriveTreeHoverBrush", TreeSelectedBrushKey = "PlainDriveTreeSelectedBrush",
        ColumnHeaderBorderBrushKey = "PlainDriveColumnHeaderBorderBrush", ColumnDividerBrushKey = "PlainDriveColumnDividerBrush",
        ColumnHeaderForegroundBrushKey = "PlainDriveColumnHeaderForegroundBrush", RowHoverBrushKey = "PlainDriveRowHoverBrush",
        RowSelectedBrushKey = "PlainDriveRowSelectedBrush", RowSelectedBorderBrushKey = "PlainDriveRowSelectedBorderBrush",
        RowSelectedHoverBrushKey = "PlainDriveRowSelectedHoverBrush", SecondaryTextBrushKey = "PlainDriveSecondaryTextBrush",
        StatusBarBrushKey = "PlainDriveStatusBarBrush", StatusForegroundBrushKey = "PlainDriveStatusForegroundBrush";

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void ApplyThemeResources(bool dark)
    {
        // Brand status & checkbox accents
        var cloud = new SolidColorBrush(Brand.Indigo(dark)); cloud.Freeze();
        var kept = new SolidColorBrush(Brand.Emerald(dark)); kept.Freeze();
        Resources["PlainDriveCloudBrush"] = cloud;
        Resources["PlainDriveKeptBrush"] = kept;
        Resources["PlainDriveCheckBrush"] = cloud;

        // Windows 11 Fluent 2 dark/light layered hierarchy
        Resources[ContentBrushKey] = ContentBrush(dark);
        Resources[TabStripBrushKey] = dark ? FrozenBrush(0x20, 0x20, 0x22) : FrozenBrush(0xEB, 0xEE, 0xF3);
        Resources[AddressLayerBrushKey] = dark ? FrozenBrush(0x2B, 0x2B, 0x2E) : FrozenBrush(0xFF, 0xFF, 0xFF);
        Resources[ActiveTabBorderBrushKey] = dark ? FrozenBrush(0x3C, 0x3C, 0x42) : FrozenBrush(0xD5, 0xDA, 0xE2);
        Resources[InactiveTabHoverBrushKey] = dark ? FrozenBrush(0x28, 0x28, 0x2C) : FrozenBrush(0xF4, 0xF6, 0xFA);
        Resources[InputBackgroundBrushKey] = dark ? FrozenBrush(0x1E, 0x1E, 0x21) : FrozenBrush(0xF5, 0xF7, 0xFA);
        Resources[InputBorderBrushKey] = dark ? FrozenBrush(0x4A, 0x4A, 0x52) : FrozenBrush(0xC6, 0xCD, 0xD8);
        Resources[InputBorderHoverBrushKey] = dark ? FrozenBrush(0x5E, 0x5E, 0x68) : FrozenBrush(0x94, 0xA3, 0xB8);
        Resources[CommandBarBrushKey] = dark ? FrozenBrush(0x23, 0x23, 0x26) : FrozenBrush(0xF6, 0xF8, 0xFB);
        Resources[CommandBarBorderBrushKey] = dark ? FrozenBrush(0x38, 0x38, 0x3E) : FrozenBrush(0xDC, 0xE1, 0xE8);
        Resources[CommandSeparatorBrushKey] = dark ? FrozenBrush(0x3E, 0x3E, 0x46) : FrozenBrush(0xD4, 0xDA, 0xE3);
        Resources[NavPaneBrushKey] = dark ? FrozenBrush(0x1F, 0x1F, 0x22) : FrozenBrush(0xF3, 0xF5, 0xF9);
        Resources[PaneDividerBrushKey] = dark ? FrozenBrush(0x36, 0x36, 0x3C) : FrozenBrush(0xDC, 0xE1, 0xE8);
        Resources[TreeHoverBrushKey] = dark ? FrozenBrush(0x29, 0x29, 0x2E) : FrozenBrush(0xE8, 0xED, 0xF5);
        Resources[TreeSelectedBrushKey] = dark ? FrozenBrush(0x2C, 0x32, 0x4C) : FrozenBrush(0xE4, 0xEC, 0xFC);
        Resources[ColumnHeaderBorderBrushKey] = dark ? FrozenBrush(0x30, 0x30, 0x36) : FrozenBrush(0xE2, 0xE8, 0xF0);
        Resources[ColumnDividerBrushKey] = dark ? FrozenBrush(0x36, 0x36, 0x3C) : FrozenBrush(0xCB, 0xD5, 0xE1);
        Resources[ColumnHeaderForegroundBrushKey] = dark ? FrozenBrush(0xD4, 0xD8, 0xE0) : FrozenBrush(0x33, 0x41, 0x55);
        Resources[RowHoverBrushKey] = dark ? FrozenBrush(0x26, 0x26, 0x2B) : FrozenBrush(0xF1, 0xF5, 0xF9);
        Resources[RowSelectedBrushKey] = dark ? FrozenBrush(0x2B, 0x32, 0x4D) : FrozenBrush(0xE6, 0xEE, 0xFD);
        Resources[RowSelectedBorderBrushKey] = dark ? FrozenBrush(0x4F, 0x5D, 0x8F) : FrozenBrush(0xAC, 0xC3, 0xF2);
        Resources[RowSelectedHoverBrushKey] = dark ? FrozenBrush(0x33, 0x3B, 0x5C) : FrozenBrush(0xDA, 0xE6, 0xFC);
        Resources[SecondaryTextBrushKey] = dark ? FrozenBrush(0xB6, 0xBA, 0xC4) : FrozenBrush(0x47, 0x55, 0x69);
        Resources[StatusBarBrushKey] = dark ? FrozenBrush(0x21, 0x21, 0x24) : FrozenBrush(0xF3, 0xF5, 0xF9);
        Resources[StatusForegroundBrushKey] = dark ? FrozenBrush(0xD0, 0xD4, 0xDC) : FrozenBrush(0x47, 0x55, 0x69);
    }

    /// <summary>
    /// The surface of the main file list canvas, as Windows 11's File Explorer: #191919 when dark, white
    /// when light.
    /// </summary>
    internal static SolidColorBrush ContentBrush(bool dark)
    {
        var brush = new SolidColorBrush(dark ? Color.FromRgb(0x19, 0x19, 0x19) : Colors.White);
        brush.Freeze();
        return brush;
    }

    /// <summary>The check box's square (DIP) and the room it takes, as Windows 11's File Explorer's item check boxes.</summary>
    internal const double CheckBoxSize = 13, CheckBoxHitSize = 18;

    [ThreadStatic] private static Style? _checkBoxStyle;

    /// <summary>
    /// The item check boxes and "すべて選択", as Windows 11's File Explorer draws them: a 13 DIP square with 2.5 DIP corners
    /// and a 1 DIP edge (ControlStrongStrokeColorDefaultBrush), filled with CryptDrive's indigo (PlainDriveCheckBrush) when ticked (a tick, \uE73E) or
    /// partly (a dash, \uE738) in TextOnAccentFillColorPrimaryBrush at 8.5 DIP, inside an 18 × 18 DIP place to click. The
    /// Fluent theme's own is a 20 DIP box in a 32 DIP high control, which made the rows taller than Explorer's.
    /// </summary>
    internal static Style ExplorerCheckBoxStyle => _checkBoxStyle ??= (Style)System.Windows.Markup.XamlReader.Parse($$"""
        <Style {{XamlNamespaces}} TargetType="CheckBox">
          <Setter Property="MinWidth" Value="0"/>
          <Setter Property="MinHeight" Value="0"/>
          <Setter Property="Width" Value="{{CheckBoxHitSize}}"/>
          <Setter Property="Height" Value="{{CheckBoxHitSize}}"/>
          <Setter Property="Padding" Value="0"/>
          <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="CheckBox">
                <Grid Background="Transparent">
                  <Border x:Name="Box" Width="{{CheckBoxSize}}" Height="{{CheckBoxSize}}" CornerRadius="2.5" BorderThickness="1"
                          HorizontalAlignment="Center" VerticalAlignment="Center"
                          Background="{DynamicResource ControlAltFillColorSecondaryBrush}" BorderBrush="{DynamicResource ControlStrongStrokeColorDefaultBrush}">
                    <TextBlock x:Name="Mark" Text="" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="8.5"
                               HorizontalAlignment="Center" VerticalAlignment="Center" Foreground="{DynamicResource TextOnAccentFillColorPrimaryBrush}"/>
                  </Border>
                </Grid>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Box" Property="Background" Value="{DynamicResource ControlAltFillColorTertiaryBrush}"/></Trigger>
                  <Trigger Property="IsChecked" Value="True">
                    <Setter TargetName="Box" Property="Background" Value="{DynamicResource PlainDriveCheckBrush}"/>
                    <Setter TargetName="Box" Property="BorderBrush" Value="{DynamicResource PlainDriveCheckBrush}"/>
                    <Setter TargetName="Mark" Property="Text" Value="&#xE73E;"/>
                  </Trigger>
                  <Trigger Property="IsChecked" Value="{x:Null}">
                    <Setter TargetName="Box" Property="Background" Value="{DynamicResource PlainDriveCheckBrush}"/>
                    <Setter TargetName="Box" Property="BorderBrush" Value="{DynamicResource PlainDriveCheckBrush}"/>
                    <Setter TargetName="Mark" Property="Text" Value="&#xE738;"/>
                  </Trigger>
                  <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.4"/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """);

    private const string EditorXaml = """
        <TextBox x:Name="Editor" Visibility="{Binding EditorVisibility}" Text="{Binding EditName, UpdateSourceTrigger=PropertyChanged}" MinWidth="80" Padding="4,1,4,1" MinHeight="0" VerticalAlignment="Center"/>
        """;

    [ThreadStatic] private static DataTemplate? _statusTemplate, _sizeTemplate;
    [ThreadStatic] private static Dictionary<string, DataTemplate>? _templates;
    private static Dictionary<string, DataTemplate> Templates => _templates ??= new(StringComparer.Ordinal);

    private static DataTemplate Parse(string xaml) => (DataTemplate)System.Windows.Markup.XamlReader.Parse(xaml);

    /// <summary>The "名前" cell: the item's check box (with the item check boxes), its icon and its name (without the extension when they are hidden).</summary>
    private static DataTemplate NameTemplate(bool checkBoxes)
    {
        var key = "Name" + checkBoxes;
        if (Templates.TryGetValue(key, out var known)) return known;
        return Templates[key] = Parse($$"""
            <DataTemplate {{XamlNamespaces}}>
              <Grid>
                <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition/></Grid.ColumnDefinitions>
                {{(checkBoxes ? CheckBoxXaml("Margin=\"0,0,6,0\" VerticalAlignment=\"Center\"") : "")}}
                <StackPanel Grid.Column="1" Orientation="Horizontal" Visibility="{Binding NameVisibility}">
                  <Image Source="{Binding Icon}" Width="16" Height="16" Margin="0,0,8,0" VerticalAlignment="Center" RenderOptions.BitmapScalingMode="HighQuality"/>
                  <TextBlock Text="{Binding DisplayName}" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
                </StackPanel>
                <Grid Grid.Column="1">{{EditorXaml}}</Grid>
              </Grid>
            </DataTemplate>
            """);
    }

    private static DataTemplate StatusTemplate => _statusTemplate ??= Parse($$"""
        <DataTemplate {{XamlNamespaces}}>
          <Grid HorizontalAlignment="Center">{{StatusBadge("VerticalAlignment=\"Center\"")}}</Grid>
        </DataTemplate>
        """);

    private static DataTemplate SecondaryTextTemplate(string property)
    {
        var key = "Secondary_" + property;
        if (Templates.TryGetValue(key, out var known)) return known;
        return Templates[key] = Parse($$"""
            <DataTemplate {{XamlNamespaces}}>
              <TextBlock Text="{Binding {{property}}}" Foreground="{DynamicResource PlainDriveSecondaryTextBrush}" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
            </DataTemplate>
            """);
    }

    private static DataTemplate SizeTemplate => _sizeTemplate ??= (DataTemplate)System.Windows.Markup.XamlReader.Parse("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <TextBlock Text="{Binding SizeText}" Foreground="{DynamicResource PlainDriveSecondaryTextBrush}" VerticalAlignment="Center" HorizontalAlignment="Right" Margin="0,0,8,0"/>
        </DataTemplate>
        """);

    /// <summary>
    /// An item in a view other than the details, as Windows 11's File Explorer draws it: 特大 / 大 / 中アイコン (Windows' own
    /// large icons, the name under them with its "状態" before it), 小アイコン and 一覧 (a small icon and the name), and
    /// 並べて表示 (a large icon, the name, the type and the size). With the item check boxes, a check box at the top left.
    /// </summary>
    internal static DataTemplate ItemTemplate(string mode, bool checkBoxes)
    {
        var key = mode + checkBoxes;
        if (Templates.TryGetValue(key, out var known)) return known;
        var check = checkBoxes ? CheckBoxXaml("HorizontalAlignment=\"Left\" VerticalAlignment=\"Top\" Margin=\"0,0,0,0\"") : "";
        string xaml;
        if (mode is "ExtraLargeIcons" or "LargeIcons" or "MediumIcons")
        {
            var (size, width, image) = mode switch
            {
                "ExtraLargeIcons" => (96, 150, "JumboIcon"),
                "LargeIcons" => (64, 112, "JumboIcon"),
                _ => (48, 92, "LargeIcon")
            };
            xaml = $$"""
                <DataTemplate {{XamlNamespaces}}>
                  <Grid Width="{{width}}">
                    <StackPanel Margin="4,8,4,6">
                      <Image Source="{Binding {{image}}}" Width="{{size}}" Height="{{size}}" HorizontalAlignment="Center" RenderOptions.BitmapScalingMode="HighQuality"/>
                      <Grid Margin="0,6,0,0">
                        <DockPanel HorizontalAlignment="Center" Visibility="{Binding NameVisibility}">
                          {{StatusBadge("DockPanel.Dock=\"Left\" Margin=\"0,1,4,0\" VerticalAlignment=\"Top\"")}}
                          <TextBlock Text="{Binding DisplayName}" TextWrapping="Wrap" TextTrimming="CharacterEllipsis" TextAlignment="Center" MaxHeight="40" ToolTip="{Binding Name}"/>
                        </DockPanel>
                        {{EditorXaml}}
                      </Grid>
                    </StackPanel>
                    {{check}}
                  </Grid>
                </DataTemplate>
                """;
        }
        else if (mode == "Tiles")
        {
            xaml = $$"""
                <DataTemplate {{XamlNamespaces}}>
                  <Grid Width="272" Margin="0,4,0,4">
                    <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition/></Grid.ColumnDefinitions>
                    <Image Source="{Binding LargeIcon}" Width="48" Height="48" Margin="20,0,10,0" VerticalAlignment="Center" RenderOptions.BitmapScalingMode="HighQuality"/>
                    <StackPanel Grid.Column="1" VerticalAlignment="Center" Visibility="{Binding NameVisibility}">
                      <DockPanel>
                        {{StatusBadge("DockPanel.Dock=\"Left\" Margin=\"0,0,4,0\" VerticalAlignment=\"Center\"")}}
                        <TextBlock Text="{Binding DisplayName}" TextTrimming="CharacterEllipsis" ToolTip="{Binding Name}"/>
                      </DockPanel>
                      <TextBlock Text="{Binding TileDetail}" Foreground="{DynamicResource PlainDriveSecondaryTextBrush}" FontSize="12" TextTrimming="CharacterEllipsis"/>
                    </StackPanel>
                    <Grid Grid.Column="1">{{EditorXaml}}</Grid>
                    {{check}}
                  </Grid>
                </DataTemplate>
                """;
        }
        else
        {
            // 小アイコン and 一覧: a small icon and the name, in rows (小アイコン) or in columns (一覧).
            var width = mode == "List" ? 260 : 230;
            var checkInline = checkBoxes ? CheckBoxXaml("DockPanel.Dock=\"Left\" Margin=\"0,0,4,0\" VerticalAlignment=\"Center\"") : "";
            xaml = $$"""
                <DataTemplate {{XamlNamespaces}}>
                  <Grid Width="{{width}}" Margin="0,1,0,1">
                    <DockPanel Visibility="{Binding NameVisibility}">
                      {{checkInline}}
                      <Image Source="{Binding Icon}" Width="16" Height="16" Margin="2,0,8,0" DockPanel.Dock="Left" VerticalAlignment="Center"/>
                      {{StatusBadge("DockPanel.Dock=\"Left\" Margin=\"0,0,4,0\" VerticalAlignment=\"Center\"")}}
                      <TextBlock Text="{Binding DisplayName}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center" ToolTip="{Binding Name}"/>
                    </DockPanel>
                    {{EditorXaml}}
                  </Grid>
                </DataTemplate>
                """;
        }
        return Templates[key] = Parse(xaml);
    }

    private void WireList()
    {
        _list.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            // (the list is not sorted by "状態")
            if (e.OriginalSource is not GridViewColumnHeader { Tag: string key } || key == "Status") return;
            if (_pane.SortColumn == key) _pane.SortDescending = !_pane.SortDescending;
            else { _pane.SortColumn = key; _pane.SortDescending = false; }
            Render(_pane);
        }));
        _list.SelectionChanged += (_, _) => { UpdateCommands(); UpdateStatus(); UpdateSelectAll(); };
        _list.MouseDoubleClick += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(_list, e.OriginalSource as DependencyObject) is ListViewItem { Content: ExplorerRow row } && !row.IsGhost && !row.IsEditing)
                _ = OpenAsync(row);
        };
        // (WPF opens a menu only for an element that already has one when the right click comes: it picks that element
        // before this handler builds the real menu. An empty one stands there from the start, or the first right click
        // in a new window opened nothing.)
        _list.ContextMenu = new ContextMenu();
        _list.ContextMenuOpening += OnListContextMenu;
        // Ctrl + the mouse wheel: the icons one size larger (up) or smaller (down), as in Windows 11; the list does not scroll.
        _list.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control || e.Delta == 0) return;
            e.Handled = true;
            Zoom(larger: e.Delta > 0);
        };
        WireDragAndDrop();
        WireRubberBand();
    }

    private IReadOnlyList<ExplorerRow> SelectedRows => _list.SelectedItems.Cast<ExplorerRow>().Where(row => !row.IsGhost).ToList();

    // ---------------------------------------------------------------- keys

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = ModifiersForTesting?.Invoke() ?? Keyboard.Modifiers;
        var ctrl = (modifiers & ModifierKeys.Control) != 0 && (modifiers & ModifierKeys.Alt) == 0;
        var alt = (modifiers & ModifierKeys.Alt) != 0 && (modifiers & ModifierKeys.Control) == 0;
        var shift = (modifiers & ModifierKeys.Shift) != 0;
        var focused = FocusedElementForTesting is { } replaced ? replaced() : Keyboard.FocusedElement;
        var typing = focused is TextBox;
        bool Handle(Action action) { action(); e.Handled = true; return true; }

        // Wherever the focus is.
        if (ctrl && key == Key.T && Handle(() => NewTab())) return;
        if (ctrl && key == Key.W && Handle(() => CloseTab(_pane))) return;
        if (ctrl && key == Key.Tab && Handle(() => SwitchTo(_tabs[(_tabs.IndexOf(_pane) + (shift ? _tabs.Count - 1 : 1)) % _tabs.Count]))) return;
        // A locked vault's tab: no key reaches anything of the vault (history, the folder above, the address, search,
        // copying paths or items, the list), Opus 2. The tabs, "最新の情報に更新" and the unlock button stay.
        if (ShowsLockedVault() && IsVaultShortcut(key, ctrl, alt, shift)) { e.Handled = true; return; }
        if (alt && key == Key.Left && Handle(() => _ = GoBackAsync(forward: false))) return;
        if (alt && key == Key.Right && Handle(() => _ = GoBackAsync(forward: true))) return;
        if (alt && key == Key.Up && Handle(() => _ = GoUpAsync())) return;
        if (key == Key.F5 && Handle(Refresh)) return;
        if (ctrl && !shift && key == Key.N && Handle(() => OpenInNewWindow(_pane.Location))) return;
        if ((ctrl && key == Key.L || alt && key == Key.D) && Handle(BeginAddressEdit)) return;
        if ((ctrl && key is Key.F or Key.E) && Handle(() => { _search.Focus(); _search.SelectAll(); })) return;
        // The views of "表示 ▾", as Windows 11's keys: Ctrl+Shift+1 (特大アイコン) … Ctrl+Shift+7 (並べて表示).
        if (ctrl && shift && key is >= Key.D1 and <= Key.D7 && Handle(() => SetViewMode(ViewModes[key - Key.D1].Mode))) return;
        if (typing) return;

        // In the folder (not while a name is typed).
        // "パスのコピー" (Ctrl+Shift+C) before "コピー" (Ctrl+C), which would take it otherwise.
        if (ctrl && shift && key == Key.C && Handle(() => { if (_fileSystems.ContainsKey(_pane.FsId)) CopyPaths(); })) return;
        if (ctrl && shift && key == Key.N && Handle(() => { if (!_pane.ShowsSearch) _ = NewFolderAsync(); })) return;
        // The folder's own keys: they act on the folder shown, never on what the list has selected, so they work
        // wherever the keys are (a folder chosen in the folders' pane, then Ctrl+V: pasted there, as in Windows Explorer).
        if (ctrl && key == Key.V && Handle(() => _ = PasteAsync())) return;
        if (key == Key.Back && Handle(() => _ = GoUpAsync())) return;
        // (Esc lets a cut go, as in File Explorer: its rows show as usual, and it leaves the clipboard while it is still there)
        if (key == Key.Escape && _cut is { } cut && Handle(() => { _cut = null; TakeCutOffClipboard(cut.ClipboardSequence, ours: true); Render(_pane); })) return;
        // The keys that act on what the list has selected: only while the list has the keys (final audit T1-4). Enter on
        // a button of the command bar or in the folders' pane is that button's or that pane's (it never opened, decrypted,
        // the file selected in the list), and F2, Delete and Ctrl+X/C/A there never act on what the list has selected.
        // (No element has the keys, the window just shown: the list's, as before.)
        if (!ListHasKeys(focused)) return;
        if (key == Key.F2 && Handle(() => BeginRename())) return;
        if (key == Key.Delete && Handle(() => _ = DeleteSelectionAsync())) return;
        if (ctrl && key == Key.X && Handle(CutSelection)) return;
        if (ctrl && key == Key.C && Handle(() => _ = CopySelectionAsync())) return;
        if (ctrl && key == Key.A && Handle(() => { if (_fileSystems.ContainsKey(_pane.FsId)) _list.SelectAll(); })) return;
        if (key == Key.Enter && SelectedRows is [var row] && Handle(() => _ = OpenAsync(row))) return;
    }

    /// <summary>Whether the keys are the list's: the list (or a row of it) has them, or no element has (the window itself).</summary>
    private bool ListHasKeys(IInputElement? focused) =>
        focused is null || ReferenceEquals(focused, this) || _list.IsKeyboardFocusWithin ||
        focused is Visual visual && (ReferenceEquals(visual, _list) || _list.IsAncestorOf(visual));

    /// <summary>For the tests: the element that has the keys, in place of Windows' (the window is not shown there).</summary>
    internal Func<IInputElement?>? FocusedElementForTesting { get; set; }

    /// <summary>Whether the tab shown is of a vault that is locked now (asked without a request).</summary>
    private bool ShowsLockedVault() => _pane.FsId.Length > 0 && VaultOf(_pane.FsId) is not null && !NativeUnlock.HasKeyInMemory(_pane.FsId);

    /// <summary>The keys that act on a vault's items, its places or its history (all held back while it is locked).</summary>
    private bool IsVaultShortcut(Key key, bool ctrl, bool alt, bool shift) =>
        alt && key is Key.Left or Key.Right or Key.Up or Key.D ||
        ctrl && key is Key.L or Key.F or Key.E or Key.X or Key.C or Key.V or Key.A ||
        ctrl && shift && key == Key.N ||
        !ctrl && !alt && key is Key.F2 or Key.Delete or Key.Back && Keyboard.FocusedElement is not TextBox ||
        key == Key.Enter && _list.IsKeyboardFocusWithin;

    /// <summary>For the tests: what a key does on this window (as it would be pressed).</summary>
    internal bool KeyIsHeldBackForTesting(Key key, bool ctrl = false, bool alt = false, bool shift = false) => ShowsLockedVault() && IsVaultShortcut(key, ctrl, alt, shift);

    // ---------------------------------------------------------------- uploads coming in

    private bool IsInlineRenameActive() =>
        _renaming is { IsEditing: true } || _pane.Rows.Any(row => row.IsEditing) || Keyboard.FocusedElement is TextBox { Name: "Editor" };

    private void OnJobsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_host.Queue.Jobs.Any(job => job.IsActive && job.Kind == TransferKind.Upload)) _ghostTimer.Start();
        UpdateTaskbarProgress();
        if (!IsInlineRenameActive()) Render(_pane);
    }

    /// <summary>
    /// The transfers' progress on this window's taskbar button (CryptDrive's explorer: the folder with the shield), as the
    /// transfer window shows it on its own (<see cref="TransferStatusWindow.TaskbarProgress"/>: 0–100 %, yellow while
    /// paused, turning while it counts), whether that window is open or not. Every open explorer window shows it; the
    /// settings' window (the cloud with the shield) shows none. Only the transfers going count (a finished one is not
    /// part of the percent). Read four times a second while any is going, and when one starts or ends.
    /// </summary>
    private void UpdateTaskbarProgress()
    {
        if (_closed || TaskbarItemInfo is not { } taskbar) return;
        // (the same transfers as the transfer window counts for this button: Sol P3-1)
        var going = TransferStatusWindow.TaskbarJobs(_host.Queue.Jobs, NativeTransferProgress.Window?.Jobs ?? []);
        var (state, value) = TransferStatusWindow.TaskbarProgress(going);
        if (taskbar.ProgressState != state) taskbar.ProgressState = state;
        if (taskbar.ProgressValue != value) taskbar.ProgressValue = value;
        if (going.Count > 0) _taskbarTimer.Start();
        else _taskbarTimer.Stop();
    }

    /// <summary>For the tests: what the window's taskbar button shows now (read again first).</summary>
    internal (TaskbarItemProgressState State, double Value) TaskbarProgressForTesting
    {
        get
        {
            UpdateTaskbarProgress();
            return TaskbarItemInfo is { } taskbar ? (taskbar.ProgressState, taskbar.ProgressValue) : (TaskbarItemProgressState.None, 0);
        }
    }

    /// <summary>The items uploads are making in the pane's folder that the listing does not have yet, with their progress.</summary>
    private IEnumerable<ExplorerRow> Ghosts(ExplorerPane pane)
    {
        var present = pane.Items.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var job in _host.Queue.Jobs.Where(job => job.IsActive && job.Kind == TransferKind.Upload && job.VaultId == pane.FsId))
        foreach (var target in job.Targets.Where(target => Vault.VaultStorage.Parent(target.Path) == pane.Path))
        {
            var name = Vault.VaultStorage.Name(target.Path);
            if (!present.Add(name)) continue;
            yield return new ExplorerRow(new VaultFsItem(target.Path, name, target.IsDirectory, target.Size, DateTime.MinValue), isGhost: true)
            {
                Status = job.State == TransferState.Waiting ? Loc.T("アップロード待ち") : Loc.F("アップロード中 {0:0}%", job.Percent)
            };
        }
    }

    private void UpdateGhosts()
    {
        var active = _host.Queue.Jobs.Where(job => job.IsActive && job.Kind == TransferKind.Upload).ToList();
        if (active.Count == 0)
        {
            _ghostTimer.Stop();
            if (_pane.Rows.Any(row => row.IsGhost) && Keyboard.FocusedElement is not TextBox { Name: "Editor" }) Render(_pane);
            return;
        }
        foreach (var row in _pane.Rows.Where(row => row.IsGhost))
        {
            var job = active.FirstOrDefault(job => job.VaultId == _pane.FsId && job.Targets.Any(target => target.Path == row.Path));
            if (job is not null) row.Status = job.State == TransferState.Waiting ? Loc.T("アップロード待ち") : Loc.F("アップロード中 {0:0}%", job.Percent);
        }
        var expectedGhosts = _pane.Problem is null && !_pane.ShowsSearch ? Ghosts(_pane).Select(row => row.Item.Path) : Enumerable.Empty<string>();
        if (Keyboard.FocusedElement is not TextBox { Name: "Editor" } &&
            !_pane.Rows.Where(row => row.IsGhost).Select(row => row.Item.Path).SequenceEqual(expectedGhosts, StringComparer.Ordinal))
            Render(_pane);
    }
}
