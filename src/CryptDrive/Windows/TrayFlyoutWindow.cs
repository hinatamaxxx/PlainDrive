using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CryptDrive.Upload;
using ActivityKind = CryptDrive.Upload.ActivityKind;
using Forms = System.Windows.Forms;

namespace CryptDrive.Windows;

/// <summary>
/// What the flyout's buttons and lines do (the notification area's commands): the settings, a page of them, quitting,
/// the first vault, CryptDrive's explorer on a vault's folder (with an item of it selected, or none), and a vault's file
/// opened in Windows' program for it.
/// </summary>
public sealed record TrayFlyoutActions(
    Action OpenSettings,
    Action<CryptDriveWindow.Page> OpenPage,
    Action Exit,
    Action OpenPrimaryVault,
    Action<string?, string, string?> OpenExplorer,
    Action<string, string> OpenVaultFile)
{
    /// <summary>
    /// A file or folder of this PC (a save's): with <c>select</c>, Windows Explorer opens its folder with it selected;
    /// otherwise a file opens in its program and a folder in Windows Explorer. The tests give their own.
    /// </summary>
    public Action<string, bool> OpenOnPc { get; init; } = static (path, select) => _ = TrayFlyoutWindow.OpenOnPcAsync(path, select);

    /// <summary>A failure's whole message (title, text). The tests give their own.</summary>
    public Action<string, string> ShowMessage { get; init; } = (title, text) => Dialogs.Message(null, title, text);
}

/// <summary>
/// How a click on the notification-area icon toggles the flyout. Clicking the icon while the flyout is open first takes
/// the focus away from the flyout (which hides itself), then reports the click: that click closed it and must not open it
/// again at once.
/// </summary>
public static class FlyoutClicks
{
    public static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(350);

    /// <summary>Whether a click opens the flyout: it is hidden, and was not hidden by this very click.</summary>
    public static bool Opens(bool visible, TimeSpan sinceHidden) => !visible && sinceHidden > Grace;
}

/// <summary>
/// The notification-area flyout, as Windows 11 OneDrive's (340 × 480 DIP, upright): CryptDrive and what it is doing at the
/// top (with "フォルダーを開く", ⚙ for the settings and ⋯ for "CryptDrive を終了"), "最近のアクティビティ" in the middle
/// (what is moving now, then what finished: <see cref="ActivityFeed"/>, <see cref="ActivityLog"/>), and the Google Drive
/// space at the bottom. Each finished line shows the item's own Windows icon; a click opens it (a file in its program, a
/// folder in CryptDrive's explorer), and 📁 under the pointer opens where it is with it selected. A click on the icon opens
/// and closes the flyout; it hides itself when something else is clicked.
/// </summary>
public sealed class TrayFlyoutWindow : Window
{
    internal const double FlyoutWidth = 340;
    internal const double FlyoutHeight = 480;

    private readonly CryptDriveWindow _window;
    private readonly TrayFlyoutActions _actions;
    private readonly Grid _root = new();
    private readonly TextBlock _status = new() { FontSize = 12, Opacity = 0.75, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _feed = new() { Margin = new Thickness(8, 0, 8, 8) };
    private readonly ScrollViewer _feedScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly FrameworkElement _empty;
    /// <summary>The texts built once (the rest is built each time it is shown): set again when the language changes.</summary>
    private readonly TextBlock _activityTitle = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(16, 12, 16, 8) };
    private readonly TextBlock _emptyTitle = new() { FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _emptyText = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 8, 0, 0) };
    private Button? _folderButton;
    private Button? _gearButton;
    private Button? _moreButton;
    private readonly StackPanel _footer = new() { Margin = new Thickness(16, 12, 16, 12) };
    private readonly Dictionary<string, ActivityRow> _rows = new(StringComparer.Ordinal);
    private AppSettings _settings = AppSettings.Load();
    private DateTime _hiddenAt = DateTime.MinValue;
    /// <summary>The accounts whose space was asked since the panel opened (a failure is asked again only when it opens anew, neon C-04).</summary>
    private readonly HashSet<Google.GoogleAccountKey> _spaceAsked = [];

    public TrayFlyoutWindow(CryptDriveWindow window, TrayFlyoutActions actions)
    {
        _window = window;
        _actions = actions;
        Title = AppBrand.Name;
        Icon = CryptDriveWindow.AppIconImage;
        Width = FlyoutWidth;
        Height = FlyoutHeight;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // Off screen until it is placed by the notification area.
        Left = -10000;
        Top = -10000;

        var layout = new DockPanel();
        var top = TopBar();
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);
        var footer = new Border { Child = _footer };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        // The activity, on a layer of its own (as OneDrive's list).
        var middle = new Grid();
        middle.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        middle.RowDefinitions.Add(new RowDefinition());
        middle.Children.Add(_activityTitle);
        _feedScroll.Content = _feed;
        Grid.SetRow(_feedScroll, 1);
        middle.Children.Add(_feedScroll);
        _empty = EmptyState();
        Grid.SetRow(_empty, 1);
        middle.Children.Add(_empty);
        var layer = new Border { Child = middle, BorderThickness = new Thickness(0, 1, 0, 1) };
        layer.SetResourceReference(Border.BackgroundProperty, "LayerFillColorDefaultBrush");
        layer.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        layout.Children.Add(layer);
        _root.Children.Add(layout);
        Content = _root;
        ModernChrome.Apply(this, _root, captionHeight: 0, resizable: false);

        // Clicking anywhere else (or Esc) puts it away, as the notification area's own flyouts.
        Deactivated += (_, _) => HideFlyout();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; HideFlyout(); } };
        // Once a second while it is open: what is moving (the settings window measures it for the tray), and how long ago
        // each finished line happened ("たった今" becomes "1 分前" while it is open).
        // (the settings window outlives this panel's handlers only if they are taken off when it closes)
        Action<TransferActivity> activityChanged = _ => { if (IsVisible) RefreshActivity(); };
        _window.ActivityChanged += activityChanged;
        System.Collections.Specialized.NotifyCollectionChangedEventHandler jobsChanged = (_, _) => { if (IsVisible) RefreshActivity(); };
        _window.Queue.Jobs.CollectionChanged += jobsChanged;
        Closed += (_, _) =>
        {
            _window.ActivityChanged -= activityChanged;
            _window.Queue.Jobs.CollectionChanged -= jobsChanged;
        };
        // Something finished (here or in a vault's Explorer folder, on any thread): its line comes at once.
        var activities = _window.Queue.Activities;
        Action recorded = () => Dispatcher.BeginInvoke(() => { if (IsVisible) RefreshActivity(); });
        activities.Changed += recorded;
        Closed += (_, _) => activities.Changed -= recorded;
        Action settingsChanged = () => { if (IsVisible) RefreshAll(); };
        _window.SettingsChanged += settingsChanged;
        Closed += (_, _) => _window.SettingsChanged -= settingsChanged;
        // A vault locked or unlocked: its lines go (or come back for what it does next) at once. Locked, the lines made
        // so far go at once also while the panel is hidden (they hold the vault's names: nothing of a locked vault stays
        // in memory for the next opening, run-5-neon §7.1); an opening makes them anew.
        Action<string> unlockChanged = vaultId => Dispatcher.BeginInvoke(() =>
        {
            if (!NativeUnlock.HasKeyInMemory(vaultId))
            {
                _feed.Children.Clear();
                _rows.Clear();
                Entries = [];
            }
            if (IsVisible) RefreshAll();
        });
        NativeUnlock.Changed += unlockChanged;
        Closed += (_, _) => NativeUnlock.Changed -= unlockChanged;
        Microsoft.Win32.UserPreferenceChangedEventHandler themeChanged = (_, _) => Dispatcher.BeginInvoke(() => { if (IsVisible) RefreshAll(); });
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += themeChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= themeChanged;
        // Another look chosen in "全般" (the panel builds itself again each time it opens, so only an open one is redone).
        Action appThemeChanged = () => Dispatcher.BeginInvoke(() => { if (IsVisible) RefreshAll(); });
        AppTheme.Changed += appThemeChanged;
        Closed += (_, _) => AppTheme.Changed -= appThemeChanged;
        // Another language: the texts built once are set again, and the activity's lines are made anew.
        Action languageChanged = () => Dispatcher.BeginInvoke(() =>
        {
            ApplyTexts();
            _feed.Children.Clear();
            _rows.Clear();
            if (IsVisible) RefreshAll();
        });
        Loc.Changed += languageChanged;
        Closed += (_, _) => Loc.Changed -= languageChanged;
        ApplyTexts();
    }

    private void ApplyTexts()
    {
        _activityTitle.Text = Loc.T("最近のアクティビティ");
        _emptyTitle.Text = Loc.T("すべて最新の状態です");
        _emptyText.Text = Loc.T("ドライブでのファイル操作や転送の履歴が\nここに表示されます");
        if (_folderButton is not null) _folderButton.ToolTip = Loc.T("フォルダーを開く");
        if (_gearButton is not null) SetTip(_gearButton, Loc.T("設定を開く"));
        if (_moreButton is not null) SetTip(_moreButton, Loc.T("メニュー"));
    }

    private static void SetTip(Button button, string tip)
    {
        button.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(button, tip);
    }

    /// <summary>
    /// Whether a click on the notification-area icon finds the flyout open: it is shown, or was hidden by that very
    /// click (which took the focus from it first). Such a click only closes it.
    /// </summary>
    public bool IsOpenOrJustClosed => IsVisible || !FlyoutClicks.Opens(IsVisible, DateTime.UtcNow - _hiddenAt);

    /// <summary>The flyout's window handle (the owner of the notification area's menu).</summary>
    public IntPtr Handle => new WindowInteropHelper(this).EnsureHandle();

    /// <summary>A click on the notification-area icon: opens the flyout above it, or closes it when it is open.</summary>
    public void Toggle()
    {
        if (IsVisible) { HideFlyout(); return; }
        if (!FlyoutClicks.Opens(IsVisible, DateTime.UtcNow - _hiddenAt)) return;
        ShowFlyout();
    }

    public void HideFlyout()
    {
        if (!IsVisible) return;
        _hiddenAt = DateTime.UtcNow;
        Hide();
    }

    private void ShowFlyout()
    {
        // (opened anew: the space is asked for again, also after a failure)
        _spaceAsked.Clear();
        RefreshAll();
        PlaceNearTray();
        Show();
        Activate();
        if (SystemParameters.ClientAreaAnimation)
        {
            // It rises a little into place, as the notification area's flyouts do.
            var rise = new TranslateTransform();
            _root.RenderTransform = rise;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, new Duration(TimeSpan.FromMilliseconds(220))) { EasingFunction = ease });
            _root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(160))));
        }
    }

    // ---------------------------------------------------------------- the top bar

    private Grid TopBar()
    {
        var bar = new Grid { Margin = new Thickness(16, 12, 12, 12) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(new Image { Source = CryptDriveWindow.AppIconImage, Width = 28, Height = 28, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = AppBrand.Name, FontSize = 14, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(_status);
        Grid.SetColumn(titles, 1);
        bar.Children.Add(titles);
        var folder = ModernChrome.IconButton("", Loc.T("フォルダーを開く"), () => { HideFlyout(); _actions.OpenPrimaryVault(); });
        folder.Margin = new Thickness(8, 0, 0, 0);
        _folderButton = folder;
        Grid.SetColumn(folder, 2);
        bar.Children.Add(folder);
        // ⚙ opens the settings at once; ⋯ beside it holds quitting.
        var gear = ModernChrome.IconButton("", Loc.T("設定を開く"), () => { HideFlyout(); _actions.OpenSettings(); });
        gear.Margin = new Thickness(2, 0, 0, 0);
        _gearButton = gear;
        Grid.SetColumn(gear, 3);
        bar.Children.Add(gear);
        var more = ModernChrome.IconButton("", Loc.T("メニュー"), () => { });
        more.Margin = new Thickness(2, 0, 0, 0);
        _moreButton = more;
        more.Click += (_, _) => ShowMenu(more);
        Grid.SetColumn(more, 4);
        bar.Children.Add(more);
        return bar;
    }

    /// <summary>
    /// "メニュー" (⋯): "CryptDrive を終了" alone, as OneDrive's flyout keeps its few commands. (Locking every vault is on
    /// "保管庫" and "アカウント" and in the icon's right-click menu; the updates are looked for by themselves.)
    /// </summary>
    internal ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        var exit = new MenuItem
        {
            Header = new TextBlock { Text = Loc.T("PlainDrive を終了") },
            Icon = new TextBlock { Text = "", FontFamily = CryptDriveWindow.IconFont, FontSize = 14, VerticalAlignment = VerticalAlignment.Center }
        };
        exit.Click += (_, _) => { HideFlyout(); _actions.Exit(); };
        menu.Items.Add(exit);
        Localization.UiFonts.Apply(menu);
        return menu;
    }

    private void ShowMenu(Button anchor)
    {
        var menu = BuildMenu();
        menu.PlacementTarget = anchor;
        // (its right edge under ⋯'s, as OneDrive's: placed at ⋯'s left, it reached past the panel's right edge)
        menu.Placement = PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = MenuPlacement;
        menu.IsOpen = true;
    }

    /// <summary>"メニュー" (⋯) opens below the button with its right edge under the button's (above it when there is no room below).</summary>
    internal static CustomPopupPlacement[] MenuPlacement(Size popup, Size target, Point offset) =>
    [
        new(new Point(target.Width - popup.Width, target.Height), PopupPrimaryAxis.Horizontal),
        new(new Point(target.Width - popup.Width, -popup.Height), PopupPrimaryAxis.Horizontal)
    ];

    // ---------------------------------------------------------------- the activity

    private FrameworkElement EmptyState()
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(32, 0, 32, 24) };
        var icon = new TextBlock { Text = "", FontFamily = CryptDriveWindow.IconFont, FontSize = 44, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 14) };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        panel.Children.Add(icon);
        panel.Children.Add(_emptyTitle);
        panel.Children.Add(_emptyText);
        return panel;
    }

    internal void RefreshAll()
    {
        _settings = AppSettings.Load();
        RefreshActivity();
        RefreshFooter();
    }

    /// <summary>The lines shown now (what is moving, then what finished), for the tests.</summary>
    internal IReadOnlyList<ActivityEntry> Entries { get; private set; } = [];

    /// <summary>The status line and the activity list, keeping each line (and the pointer over it) where it is.</summary>
    internal void RefreshActivity()
    {
        var now = DateTime.Now;
        var entries = ActivityFeed.Build(_window.Queue.Jobs, _window.Activity, _window.Queue.Activities.Snapshot(), _window.VaultName, _window.ShowsActivityOf, now);
        Entries = entries;
        _status.Text = ActivityFeed.Status(_window.Activity, Google.GoogleAccount.IsSignedIn,
            entries.Count(entry => entry.Kind == ActivityKind.Failed && entry.Record is { } record && now - record.Timestamp < TimeSpan.FromMinutes(10)));
        // (the line is narrow: the speeds are on the moving lines below, and in full under the pointer)
        _status.ToolTip = Google.GoogleAccount.IsSignedIn && _window.Activity.IsBusy ? _window.Activity.Summary : null;
        _empty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _feedScroll.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var keys = entries.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _rows.Keys.Where(key => !keys.Contains(key)).ToList())
        {
            _feed.Children.Remove(_rows[gone].Element);
            _rows.Remove(gone);
        }
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (!_rows.TryGetValue(entry.Key, out var row)) _rows[entry.Key] = row = new ActivityRow(this);
            row.Update(entry);
            if (index < _feed.Children.Count && ReferenceEquals(_feed.Children[index], row.Element)) continue;
            _feed.Children.Remove(row.Element);
            _feed.Children.Insert(Math.Min(index, _feed.Children.Count), row.Element);
        }
    }

    /// <summary>Whether a click on the line does something (the pointer is a hand over it, and it lights up).</summary>
    internal static bool IsClickable(ActivityEntry entry) =>
        entry.IsOpenable || entry.Kind == ActivityKind.Failed;

    /// <summary>
    /// A click on a line: a finished file opens in Windows' program for it (a vault's from its Windows Explorer folder, or
    /// CryptDrive's explorer with it selected when the vault has none; a save's from this PC), a folder (or a batch's
    /// folder) in CryptDrive's explorer (a save's in Windows Explorer); a failure shows its message in full.
    /// Deleted and called-off lines do nothing.
    /// </summary>
    internal void Open(ActivityEntry entry)
    {
        if (!IsClickable(entry)) return;
        HideFlyout();
        if (entry.Record is not { } record)
        {
            _actions.OpenPage(CryptDriveWindow.Page.Vaults);
            return;
        }
        if (record.Kind == ActivityKind.Failed)
        {
            _actions.ShowMessage(record.Title, record.ErrorMessage ?? "");
            return;
        }
        if (record.OnPc)
        {
            _actions.OpenOnPc(record.IsSummary ? record.Folder : record.Path, false);
            return;
        }
        // (a vault moved to Google Drive: it is on "保管庫")
        if (record.VaultId.Length == 0) { _actions.OpenPage(CryptDriveWindow.Page.Vaults); return; }
        if (record.OpensFolder) _actions.OpenExplorer(record.VaultId, record.Path, null);
        else _actions.OpenVaultFile(record.VaultId, record.Path);
    }

    /// <summary>
    /// 📁 "ファイルの場所を開く" (shown under the pointer on a finished line that opens): the folder the item is in, with the
    /// item selected and scrolled into sight: CryptDrive's explorer for a vault's item, Windows Explorer for a save's.
    /// </summary>
    internal void OpenLocation(ActivityEntry entry)
    {
        if (entry.Record is not { IsOpenable: true } record) return;
        HideFlyout();
        if (record.OnPc) { _actions.OpenOnPc(record.Path, !record.IsSummary); return; }
        if (record.VaultId.Length == 0) { _actions.OpenPage(CryptDriveWindow.Page.Vaults); return; }
        if (record.IsSummary) _actions.OpenExplorer(record.VaultId, record.Path, null);
        else _actions.OpenExplorer(record.VaultId, ActivityLog.ParentOf(record.Path), record.Path);
    }

    /// <summary>
    /// Opens a file or folder of this PC (a save's): with <paramref name="select"/>, Windows Explorer on its folder with it
    /// selected; otherwise a file in its program and a folder in Windows Explorer. When it is gone, its folder opens (or a
    /// message says it is not there).
    /// </summary>
    internal static ProcessStartInfo? ResolveOpenOnPcStartInfo(string path, bool select)
    {
        if (SystemPrograms.HasAlternateDataStreamOrSchemeColon(path))
            return null;
        var isFile = File.Exists(path);
        var there = isFile || Directory.Exists(path);
        if (there && select)
            // (by its full path; the path one argument of its own, never put together into a command line)
            return SystemPrograms.Explorer("/select,", path);
        if (there)
        {
            if (isFile && SystemPrograms.IsInternetShortcutPath(path))
                return SystemPrograms.TryReadSafeHttpsShortcut(path, out var httpsUrl)
                    ? new ProcessStartInfo(httpsUrl) { UseShellExecute = true }
                    : SystemPrograms.Explorer("/select,", path);
            return new ProcessStartInfo(path) { UseShellExecute = true };
        }
        if (Path.GetDirectoryName(path) is { } folder && Directory.Exists(folder)
            && !SystemPrograms.HasAlternateDataStreamOrSchemeColon(folder))
            return new ProcessStartInfo(folder) { UseShellExecute = true };
        return null;
    }

    internal static void OpenOnPc(string path, bool select = false)
    {
        if (ExecuteOpenOnPc(path, select) is { } dialog)
            Dialogs.Message(null, dialog.Title, dialog.Message);
    }

    /// <summary>
    /// Non-blocking UI entry point for <see cref="OpenOnPc"/>: performs filesystem checks and <see cref="Process.Start"/>
    /// off the WPF UI thread and marshals any error or missing-path dialog back onto the UI dispatcher.
    /// </summary>
    internal static Task OpenOnPcAsync(string path, bool select)
    {
        var dispatcher = Application.Current?.Dispatcher;
        return Task.Run(() =>
        {
            if (ExecuteOpenOnPc(path, select) is not { } dialog) return;
            if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(() => Dialogs.Message(null, dialog.Title, dialog.Message));
            else if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                Dialogs.Message(null, dialog.Title, dialog.Message);
        });
    }

    private static (string Title, string Message)? ExecuteOpenOnPc(string path, bool select)
    {
        try
        {
            var startInfo = ResolveOpenOnPcStartInfo(path, select);
            if (startInfo is null)
                return (Loc.T("見つかりません"), Loc.F("「{0}」が見つかりません。移動または削除された可能性があります。", path));
            Process.Start(startInfo);
            return null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return (Loc.T("開けませんでした"), error.Message);
        }
    }

    /// <summary>
    /// One line of the activity, as OneDrive's: the item's own Windows icon (a small badge while it moves; a Fluent glyph
    /// for a transfer, a mirror, a failure), the name, what happened and where and when, a bar while it moves, ✕ to stop
    /// a transfer, and 📁 under the pointer on a finished line that opens.
    /// </summary>
    internal sealed class ActivityRow
    {
        private readonly TrayFlyoutWindow _owner;
        private readonly Grid _iconBox = new() { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 12, 0) };
        private readonly Image _image = new() { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _glyph = new() { FontFamily = CryptDriveWindow.IconFont, FontSize = 18, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _badge = new() { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        private readonly TextBlock _badgeGlyph = new() { FontFamily = CryptDriveWindow.IconFont, FontSize = 7, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _title = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _detail = new() { FontSize = 11.5, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        private readonly ProgressBar _bar = new() { Height = 3, Maximum = 100, Margin = new Thickness(0, 6, 0, 2) };
        private readonly Button _cancel;
        private readonly Button _location;
        private readonly Border _element;
        private ActivityEntry? _entry;

        public ActivityRow(TrayFlyoutWindow owner)
        {
            _owner = owner;
            RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
            _badge.Child = _badgeGlyph;
            _badge.Margin = new Thickness(0, 0, -1, -1);
            _iconBox.Children.Add(_image);
            _iconBox.Children.Add(_glyph);
            _iconBox.Children.Add(_badge);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(_iconBox);
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(_title);
            texts.Children.Add(_detail);
            texts.Children.Add(_bar);
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);
            var buttons = new Grid { VerticalAlignment = VerticalAlignment.Center };
            _cancel = ModernChrome.IconButton("", Loc.T("中止"), () => _entry?.Job?.Cancel(), size: 28);
            ((TextBlock)_cancel.Content).FontSize = 12;
            _cancel.Margin = new Thickness(8, 0, 0, 0);
            buttons.Children.Add(_cancel);
            // 📁 "ファイルの場所を開く", shown while the pointer is on a finished line that opens (as OneDrive's).
            _location = ModernChrome.IconButton("", Loc.T("ファイルの場所を開く"), () => { if (_entry is { } entry) _owner.OpenLocation(entry); }, size: 28);
            ((TextBlock)_location.Content).FontSize = 14;
            _location.Margin = new Thickness(8, 0, 0, 0);
            _location.Visibility = Visibility.Collapsed;
            buttons.Children.Add(_location);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);
            _element = new Border { Child = grid, Padding = new Thickness(10, 8, 8, 8), Margin = new Thickness(0, 0, 0, 2), CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, MinHeight = 48 };
            _element.MouseEnter += (_, _) => Hover(true);
            _element.MouseLeave += (_, _) => Hover(false);
            _element.MouseLeftButtonUp += (_, e) =>
            {
                if (_entry is not { } entry || !IsClickable(entry)) return;
                if (e.OriginalSource is DependencyObject source && (IsInside(source, _cancel) || IsInside(source, _location))) return;
                e.Handled = true;
                _owner.Open(entry);
            };
        }

        public UIElement Element => _element;

        /// <summary>The pointer came onto the line or left it: a line that does something lights up, and one that opens shows 📁.</summary>
        private void Hover(bool over)
        {
            if (over && _entry is { } entry && IsClickable(entry)) _element.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            else _element.Background = Brushes.Transparent;
            _location.Visibility = over && _entry is { IsOpenable: true } ? Visibility.Visible : Visibility.Collapsed;
        }

        private static bool IsInside(DependencyObject source, DependencyObject container)
        {
            for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node))
                if (ReferenceEquals(node, container)) return true;
            return false;
        }

        /// <summary>The Fluent glyph of a line without an item's icon, and its colour (a theme brush's name, "#rrggbb", or null).</summary>
        private static (string Glyph, string? Color) GlyphOf(ActivityEntry entry) => entry.Kind switch
        {
            ActivityKind.Uploading => ("", "AccentTextFillColorPrimaryBrush"),
            ActivityKind.SavingToPc => ("", "AccentTextFillColorPrimaryBrush"),
            ActivityKind.Moving => ("", "AccentTextFillColorPrimaryBrush"),
            ActivityKind.Copying => ("", "AccentTextFillColorPrimaryBrush"),
            ActivityKind.Deleting => ("\uE74D", "AccentTextFillColorPrimaryBrush"),
            ActivityKind.Downloading => ("", "AccentTextFillColorPrimaryBrush"),
            ActivityKind.Waiting => ("", null),
            ActivityKind.Paused => ("", null),
            ActivityKind.Failed => ("", "#DC2626"),
            ActivityKind.Canceled => ("", null),
            _ => ("", null)
        };

        /// <summary>
        /// The badge on an item's icon while it is a line moving now, and its colour (as <see cref="Paint"/> takes it): the
        /// way it goes in the accent colour, or ⏸ / 🕒 in grey for a transfer paused or waiting its turn. Null for the rest.
        /// </summary>
        internal static (string Glyph, string Color)? BadgeOf(ActivityEntry entry) => entry.Kind switch
        {
            ActivityKind.Uploading => ("", "AccentFillColorDefaultBrush"),
            ActivityKind.Downloading or ActivityKind.SavingToPc => ("", "AccentFillColorDefaultBrush"),
            ActivityKind.Moving or ActivityKind.Copying => ("", "AccentFillColorDefaultBrush"),
            ActivityKind.Deleting => ("\uE74D", "AccentFillColorDefaultBrush"),
            ActivityKind.Paused => ("", "#6B7280"),
            ActivityKind.Waiting => ("", "#6B7280"),
            _ => null
        };

        private static void Paint(FrameworkElement element, DependencyProperty property, string? color)
        {
            if (color is null) element.ClearValue(property);
            else if (color.StartsWith('#')) element.SetValue(property, (Brush)new BrushConverter().ConvertFromString(color)!);
            else element.SetResourceReference(property, color);
        }

        public void Update(ActivityEntry entry)
        {
            _entry = entry;
            var icon = entry.IconName is { } name ? Explorer.ShellIcons.Icon(name, entry.IconIsDirectory) : null;
            if (icon is not null)
            {
                _image.Source = icon;
                _image.Visibility = Visibility.Visible;
                _glyph.Visibility = Visibility.Collapsed;
            }
            else
            {
                var (glyph, color) = GlyphOf(entry);
                _glyph.Text = glyph;
                Paint(_glyph, TextBlock.ForegroundProperty, color);
                _glyph.Visibility = Visibility.Visible;
                _image.Visibility = Visibility.Collapsed;
            }
            // (a moving item's icon carries the way it goes, in the accent colour; a paused or waiting one ⏸ / 🕒 in grey)
            if (icon is not null && BadgeOf(entry) is { } badge)
            {
                _badgeGlyph.Text = badge.Glyph;
                Paint(_badge, Border.BackgroundProperty, badge.Color);
                _badge.Visibility = Visibility.Visible;
            }
            else _badge.Visibility = Visibility.Collapsed;
            // (what is gone or was called off, and what waits, is drawn faint)
            _iconBox.Opacity = entry.Kind is ActivityKind.Deleted or ActivityKind.Canceled or ActivityKind.Waiting or ActivityKind.Paused ? 0.6 : 1;
            _title.Text = entry.Title;
            _title.ToolTip = entry.Record is { IsSummary: false, Path.Length: > 0 } record ? record.Path : entry.Title;
            _detail.Text = entry.Detail;
            _detail.ToolTip = entry.Detail;
            if (entry.Percent is { } percent)
            {
                _bar.Visibility = Visibility.Visible;
                _bar.IsIndeterminate = percent < 0;
                if (percent >= 0) _bar.Value = percent;
            }
            else _bar.Visibility = Visibility.Collapsed;
            _cancel.Visibility = entry.Job is { IsActive: true } ? Visibility.Visible : Visibility.Collapsed;
            _location.Visibility = _element.IsMouseOver && entry.IsOpenable ? Visibility.Visible : Visibility.Collapsed;
            _element.Cursor = IsClickable(entry) ? Cursors.Hand : null;
        }
    }

    // ---------------------------------------------------------------- the footer

    /// <summary>
    /// The Google Drive space (案A): no account signed in, signing in; one, its line and bar as before; several, a short
    /// block (the number of accounts, then each account's address, what is free and a slim bar; up to three, else two and
    /// "他 {0} アカウント…"), the whole of it opening "アカウント". The vaults as small buttons only when
    /// <see cref="ShowVaultPills"/> (not in 1.0).
    /// </summary>
    private void RefreshFooter()
    {
        _footer.Children.Clear();
        var accounts = StoreLicense.IsLicensed ? Google.GoogleAccounts.Current.ActiveSessions : [];
        if (accounts.Count == 0)
        {
            var line = new DockPanel();
            var registered = Google.GoogleAuth.HasClient;
            var signIn = new Button { Content = registered ? Loc.T("Googleにログイン") : Loc.T("JSON キーを選んでログイン…"), Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left };
            if (TryFindResource("AccentButtonStyle") is Style accent) signIn.Style = accent;
            signIn.Click += (_, _) => { HideFlyout(); _window.QuickSignInFromTray(); };
            line.Children.Add(signIn);
            _footer.Children.Add(line);
        }
        else if (accounts.Count == 1) SingleAccountFooter(accounts[0]);
        else AccountsFooter(accounts);
    }

    /// <summary>One account signed in: "Google ドライブ: …" and a 4 px bar, as before (a click opens "アカウント").</summary>
    private void SingleAccountFooter(Google.GoogleAccountSession account)
    {
        var line = new DockPanel();
        var space = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        line.Children.Add(space);
        // (the account, its space and signing out are on the settings' "アカウント": a click on the line opens it)
        line.Background = Brushes.Transparent;
        line.Cursor = Cursors.Hand;
        line.ToolTip = Loc.T("アカウント設定を開く");
        line.MouseLeftButtonUp += (_, _) => { HideFlyout(); _actions.OpenPage(CryptDriveWindow.Page.Account); };
        _footer.Children.Add(line);
        if (DriveSpace.Last(account.Key) is { } known)
        {
            var (limit, usage) = known;
            space.Text = Loc.F("Google ドライブ: {0}", DriveSpace.Summary(limit, usage));
            var used = DriveSpace.Used(limit, usage);
            if (limit is > 0)
            {
                var bar = new ProgressBar { Height = 4, Maximum = 1, Value = used, Margin = new Thickness(0, 6, 0, 0) };
                if (used >= 0.9) bar.Foreground = Brushes.IndianRed;
                _footer.Children.Add(bar);
            }
        }
        else space.Text = DriveSpace.Error(account.Key) is not null ? Loc.T("Google ドライブ: 空き容量を確認できませんでした") : Loc.T("Google ドライブ: 空き容量を確認しています…");
        AskSpace(account);
    }

    /// <summary>Several accounts signed in: the compact block (see <see cref="RefreshFooter"/>).</summary>
    private void AccountsFooter(IReadOnlyList<Google.GoogleAccountSession> accounts)
    {
        var block = new StackPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = Loc.T("クリックして各アカウントの容量と接続を管理") };
        System.Windows.Automation.AutomationProperties.SetAutomationId(block, "FlyoutAccounts");
        block.MouseLeftButtonUp += (_, _) => { HideFlyout(); _actions.OpenPage(CryptDriveWindow.Page.Account); };
        block.Children.Add(new TextBlock { Text = Loc.F("Google ドライブ（{0} アカウント接続中）", accounts.Count), FontSize = 12, FontWeight = FontWeights.SemiBold });
        var shown = accounts.Count <= 3 ? accounts : accounts.Take(2).ToList();
        foreach (var account in shown)
        {
            var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = account.Email, FontSize = 11.5, Opacity = 0.85, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var free = new TextBlock { FontSize = 11.5, Opacity = 0.85, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(free, 1);
            row.Children.Add(free);
            block.Children.Add(row);
            if (DriveSpace.Last(account.Key) is var (limit, usage))
            {
                free.Text = limit is > 0 ? Loc.F("空き {0}", DriveSpace.Size(Math.Max(0, limit.Value - usage))) : Loc.T("上限なし");
                if (limit is > 0)
                {
                    var used = DriveSpace.Used(limit, usage);
                    var bar = new ProgressBar { Height = 3, Maximum = 1, Value = used, Margin = new Thickness(0, 3, 0, 0) };
                    if (used >= 0.9) bar.Foreground = Brushes.IndianRed;
                    block.Children.Add(bar);
                }
            }
            else free.Text = DriveSpace.Error(account.Key) is not null ? Loc.T("確認不可") : Loc.T("確認中…");
            AskSpace(account);
        }
        if (accounts.Count > 3) block.Children.Add(new TextBlock { Text = Loc.F("他 {0} アカウント…", accounts.Count - shown.Count), FontSize = 11.5, Opacity = 0.7, Margin = new Thickness(0, 6, 0, 0) });
        _footer.Children.Add(block);
    }

    /// <summary>Asks an account's space once per opening of the panel (a failure is asked again only when it opens anew).</summary>
    private void AskSpace(Google.GoogleAccountSession account)
    {
        // (an answer a few minutes old is used as it is: GetAsync asks Google only when it is older)
        if (_spaceAsked.Add(account.Key)) _ = LoadSpaceAsync(account);
    }

    /// <summary>The space, from Google when the last answer is a few minutes old; the footer follows.</summary>
    private async Task LoadSpaceAsync(Google.GoogleAccountSession account)
    {
        var before = DriveSpace.Last(account.Key);
        var errorBefore = DriveSpace.Error(account.Key);
        try { await DriveSpace.GetAsync(account); }
        catch (Exception error) { Console.Error.WriteLine($"The space of a Google account could not be read: {AppLog.Describe(error)}"); }
        // Drawn again only when what it shows changed (the space, or whether it could be read).
        if (IsVisible && (DriveSpace.Last(account.Key) != before || DriveSpace.Error(account.Key) != errorBefore)) RefreshFooter();
    }

    // ---------------------------------------------------------------- where it opens

    /// <summary>
    /// Above the notification area, by the pointer (the icon), within the screen's work area: over a taskbar at the
    /// bottom, under one at the top, beside one at the side.
    /// </summary>
    private void PlaceNearTray()
    {
        var cursor = Forms.Cursor.Position;
        var screen = Forms.Screen.FromPoint(cursor);
        var area = screen.WorkingArea;
        var bounds = screen.Bounds;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        // Onto the screen first, so the window takes that screen's scale; then its size in pixels is known.
        SetWindowPos(handle, HWND_TOPMOST, area.Left, area.Top, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        if (!GetWindowRect(handle, out var rect)) return;
        var (width, height) = (rect.Right - rect.Left, rect.Bottom - rect.Top);
        uint dpi;
        try { dpi = GetDpiForWindow(handle); }
        catch (EntryPointNotFoundException) { dpi = 96; }
        var gap = (int)Math.Round(12 * (dpi == 0 ? 96 : dpi) / 96.0);
        int x, y;
        if (area.Top > bounds.Top) (x, y) = (cursor.X - width / 2, area.Top + gap);
        else if (area.Left > bounds.Left) (x, y) = (area.Left + gap, cursor.Y - height / 2);
        else if (area.Right < bounds.Right) (x, y) = (area.Right - width - gap, cursor.Y - height / 2);
        else (x, y) = (cursor.X - width / 2, area.Bottom - height - gap);
        x = Math.Clamp(x, area.Left + gap, Math.Max(area.Left + gap, area.Right - width - gap));
        y = Math.Clamp(y, area.Top + gap, Math.Max(area.Top + gap, area.Bottom - height - gap));
        SetWindowPos(handle, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
