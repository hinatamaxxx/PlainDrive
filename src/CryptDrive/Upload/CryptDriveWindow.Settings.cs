using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CryptDrive.Upload;

/// <summary>
/// The general page (language, starting at sign-in, the notification-area icon's clicks, Explorer integration), "更新"
/// (Microsoft Store updates) and "このアプリについて" (the version, the guides, the terms of use and the third-party
/// notices, readable inside the app: CryptDriveWindow.Documents.cs).
/// </summary>
public sealed partial class CryptDriveWindow
{
    /// <summary>"全般", as OneDrive's "General": the language, starting at sign-in, and Explorer integration (updates are on "更新").</summary>
    private void BuildGeneral(AppSettings settings)
    {
        PageTitle(Loc.T("全般"));
        // (compact vertical rhythm on "全般" so all sections fit one 612 px window without scrolling)
        static TextBlock GeneralSection(string title, bool first = false)
        {
            var block = SectionTitle(title);
            block.Margin = first ? new Thickness(0, 0, 0, 4) : new Thickness(0, 4, 0, 4);
            return block;
        }
        static Border CompactRow(Border card)
        {
            card.Padding = new Thickness(16, 4, 16, 4);
            card.MinHeight = 40;
            card.Margin = new Thickness(0, 0, 0, 4);
            return card;
        }
        _content.Children.Add(GeneralSection(Loc.T("表示と言語"), first: true));
        _content.Children.Add(AppearanceCard(settings));
        _content.Children.Add(GeneralSection(Loc.T("起動")));
        var startup = StartupStatus();
        _startupShown = startup;
        var turnedOff = startup.TurnedOffInWindows;
        _content.Children.Add(CompactRow(SettingRow("\uE7E8", Loc.T("Windows サインイン時に PlainDrive を自動で開始する"),
            turnedOff
                ? Loc.T("Windows の「設定」>「アプリ」>「スタートアップ」でオフになっています。オンにするには、そちらで切り替えてください。")
                : Loc.T("通知領域に常駐します。Windows の「設定」>「アプリ」>「スタートアップ」でも切り替えられます。"),
            ToggleSwitch(startup.IsEnabled, async on =>
            {
                if (!_settingStartup.Wait(0)) return;
                try
                {
                    Windows.StartupRegistration.Status now;
                    try
                    {
                        await Task.Run(() => Windows.StartupRegistration.Set(on));
                        now = await Windows.StartupRegistration.ReadAsync();
                    }
                    catch (Exception error)
                    {
                        Dialogs.Message(DialogOwner, Loc.T("設定できませんでした"), error.Message);
                        _startupStatus = null;
                        if (IsVisible && _page == Page.General && !IsTyping()) Refresh();
                        return;
                    }
                    _startupStatus = now;
                    if (on && now.TurnedOffInWindows &&
                        Dialogs.Choose(DialogOwner, Loc.T("Windows の設定でオンにしてください"),
                            Loc.T("Windows の「設定」>「アプリ」>「スタートアップ」で PlainDrive の自動起動がオフになっています。そちらからオンにしてください。"),
                            [Loc.T("スタートアップの設定を開く")], cancelText: Loc.T("しない")) == 0)
                    {
                        try { Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true }); }
                        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { Console.Error.WriteLine($"Could not open Windows' startup apps: {error.Message}"); }
                    }
                    if (IsVisible && _page == Page.General && !IsTyping()) Refresh();
                }
                finally { _settingStartup.Release(); }
            }))));
        var showGoogleDocs = ToggleSwitch(settings.ShowGoogleDocsShortcuts, on =>
        {
            try { AppSettings.Update(s => s with { ShowGoogleDocsShortcuts = on }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Dialogs.Message(DialogOwner, Loc.T("設定できませんでした"), error.Message);
                Refresh();
                return;
            }
            Vault.DriveBackendFactory.InvalidateAllActiveListings();
            SettingsChanged?.Invoke();
            RefreshOpenExplorersForShortcutsToggle();
            Refresh();
        });
        System.Windows.Automation.AutomationProperties.SetAutomationId(showGoogleDocs, "ShowGoogleDocsShortcutsToggle");
        _content.Children.Add(CompactRow(SettingRow("\uE71B", Loc.T("Google ドキュメント等のショートカットを表示"),
            Loc.T("Google ドキュメント・スプレッドシート・スライドなどの Web 専用アイテムを .url ショートカットとして表示します（読み取り専用・ダブルクリックで既定のブラウザーから開きます）。"),
            showGoogleDocs)));
        _content.Children.Add(GeneralSection(Loc.T("通知領域アイコンの動作")));
        _content.Children.Add(TrayClickCard(settings));
        _content.Children.Add(GeneralSection(Loc.T("PlainDrive エクスプローラー")));
        var confirmDelete = ToggleSwitch(settings.ConfirmExplorerDelete, on =>
        {
            try { AppSettings.Update(s => s with { ConfirmExplorerDelete = on }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Dialogs.Message(DialogOwner, Loc.T("設定できませんでした"), error.Message);
            }
            Refresh();
        });
        System.Windows.Automation.AutomationProperties.SetAutomationId(confirmDelete, "ConfirmExplorerDeleteToggle");
        _content.Children.Add(CompactRow(SettingRow("\uE74D", Loc.T("削除するときに確認メッセージを表示する"),
            Loc.T("PlainDrive エクスプローラーで項目を削除する前に、オフラインデータと Google ドライブのごみ箱の扱いを確認します。"),
            confirmDelete)));
#if !STORE_BUILD
        if (VaultCatalog.IsDevMode)
        {
            _content.Children.Add(GeneralSection(Loc.T("開発テスト")));
            var simulateMissingDokan = ToggleSwitch(Windows.DokanUsbDriveProvider.SimulateDriverMissing, on =>
            {
                Windows.DokanUsbDriveProvider.SimulateDriverMissing = on;
                SettingsChanged?.Invoke();
                Refresh();
            });
            System.Windows.Automation.AutomationProperties.SetAutomationId(simulateMissingDokan, "SimulateMissingDokanToggle");
            _content.Children.Add(CompactRow(SettingRow("\uEBE8", Loc.T("Dokan 未導入状態をシミュレート（開発テスト）"),
                Loc.T("オンにすると Dokan ドライバーをアンインストールせずに、未導入時の画面と標準同期フォルダーへの切り替え動作を確認できます。"),
                simulateMissingDokan)));
        }
#endif
    }

    /// <summary>Starting at sign-in as last read (the Store's package: from its startup task, asked off the window's thread); null before.</summary>
    private Windows.StartupRegistration.Status? _startupStatus;
    private readonly SemaphoreSlim _readingStartup = new(1, 1);
    private readonly SemaphoreSlim _settingStartup = new(1, 1);

    /// <summary>
    /// Starting at sign-in, for "全般": read at once where that is quick (the Startup folder's shortcut); the Store's
    /// startup task is asked off the window's thread (astra 20) when "全般" is opened, and the page is drawn again once it
    /// answered something other than what is shown.
    /// </summary>
    private Windows.StartupRegistration.Status StartupStatus()
    {
        if (!Windows.MsixPackage.IsStorePackage) return Windows.StartupRegistration.Read();
        // (asked once each time "全般" is opened, ShowPage, and after the switch is used; not at every drawing)
        if (_startupStatus is null && _readingStartup.Wait(0))
            _ = ReadStartupAsync();
        return _startupStatus ?? default;

        async Task ReadStartupAsync()
        {
            Windows.StartupRegistration.Status read;
            try { read = await Windows.StartupRegistration.ReadAsync(); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Could not read starting at sign-in: {Windows.AppLog.Describe(error)}");
                return;
            }
            finally { _readingStartup.Release(); }
            var changed = _startupStatus != read;
            _startupStatus = read;
            if (changed && IsVisible && _page == Page.General && !IsTyping()) Refresh();
        }
    }

    /// <summary>
    /// "表示と言語": CryptDrive's look (light, dark or Windows') and its language, two lists in one card (the page stays
    /// one screen high, with the trial's "ライセンス" above too). Each is saved and used at once.
    /// </summary>
    private Border AppearanceCard(AppSettings settings)
    {
        var rows = new Grid();
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rows.ColumnDefinitions.Add(new ColumnDefinition());
        void Add(string glyph, Grid row, string tip)
        {
            var index = rows.RowDefinitions.Count;
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            // (a little room between the lists, so each reads as a line of its own; what it covers is said on the pointer)
            row.Margin = new Thickness(0, 1, 0, 1);
            row.MinHeight = 0;
            row.ToolTip = tip;
            var icon = new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 18, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(icon, index);
            Grid.SetRow(row, index);
            Grid.SetColumn(row, 1);
            rows.Children.Add(icon);
            rows.Children.Add(row);
        }
        // (the switch of the look keeps its own small width: three icons, not stretched to the list of languages under
        // it; both end at the card's right edge)
        var theme = ThemePicker(settings);
        var language = LanguagePicker(settings);
        Add("\uE790", QuickSetting(Loc.T("外観（テーマ）"), null, theme),
            Loc.T("PlainDrive の画面、PlainDrive エクスプローラー、通知領域パネルのテーマ（ライト／ダーク／自動）です。"));
        Add("\uE774", QuickSetting(Loc.T("表示する言語"), null, language),
            Loc.T("PlainDrive の画面、PlainDrive エクスプローラー、通知領域の表示に使う言語です。"));
        var card = Card(rows, 4);
        card.Padding = new Thickness(16, 4, 16, 4);
        return card;
    }

    /// <summary>The looks in the order the switch of "外観（テーマ）" shows them: light, dark, then Windows'.</summary>
    internal static readonly string[] ThemeOrder = [AppTheme.Light, AppTheme.Dark, AppTheme.FollowWindows];

    /// <summary>The icon (Segoe Fluent Icons) of a look on the switch: the sun, the moon, or a PC's screen for Windows'.</summary>
    internal static string ThemeGlyph(string theme) => AppTheme.Normalize(theme) switch
    {
        AppTheme.Light => "\uE706",
        AppTheme.Dark => "\uE708",
        _ => "\uE7F4"
    };

    /// <summary>The size of one icon's segment on the switch of "外観（テーマ）", and the room between two.</summary>
    internal const double ThemeSegmentWidth = 34, ThemeSegmentHeight = 24, ThemeSegmentGap = 2;

    /// <summary>
    /// The look, switched as websites do: a small rounded bar of three icons (☀ "ライト", ☾ "ダーク", the PC's screen
    /// for "自動（Windows の設定）", each named on the pointer and to screen readers), at the right of its row and only
    /// as wide as they are (34 × 24 each, 114 in all). The one in use stands out as a raised pill on the bar's slightly
    /// darker track (white with a faint outline when light, a step lighter grey when dark), its icon in the accent's
    /// text colour; the others are clear, faintly filled under the pointer. One click saves it, and every open window, its frame and the notification area's panel follow at once
    /// ("自動" follows Windows' light or dark for apps). Radio buttons underneath: Tab reaches the bar, the arrows move
    /// along it, Space chooses, and a screen reader says which one is chosen.
    /// </summary>
    private Border ThemePicker(AppSettings settings)
    {
        var saved = AppTheme.Normalize(settings.Theme);
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        System.Windows.Input.KeyboardNavigation.SetDirectionalNavigation(segments, System.Windows.Input.KeyboardNavigationMode.Cycle);
        // One pill for the chosen segment, behind the three icons: it slides from the one chosen before to the one chosen
        // now (ThemePillSlide), whether the page is built again in the new look or stays as it is.
        var (pill, pillEdge) = ThemePill(ModernChrome.IsDark());
        var selection = new Border
        {
            Width = ThemeSegmentWidth, Height = ThemeSegmentHeight, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Background = pill, BorderBrush = pillEdge, IsHitTestVisible = false,
            RenderTransform = new TranslateTransform(ThemeSegmentX(saved), 0)
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(selection, "ThemeSelectionPill");
        var track = new Grid();
        track.Children.Add(selection);
        track.Children.Add(segments);
        // Built again just after a click (in the new look): the pill starts where the click found it.
        if (_themeSlide is { } slide && slide.From != saved && DateTime.UtcNow - slide.At < ThemeSlideHandOver)
        {
            _themeSlide = null;
            ThemePillSlide(selection, ThemeSegmentX(slide.From), ThemeSegmentX(saved));
        }
        var bar = new Border
        {
            Child = track, Height = 32, Padding = new Thickness(3), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Right, SnapsToDevicePixels = true
        };
        // (the track a shade darker than the card, so the chosen pill stands out on it)
        bar.SetResourceReference(Border.BackgroundProperty, "ControlAltFillColorSecondaryBrush");
        bar.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        System.Windows.Automation.AutomationProperties.SetAutomationId(bar, "ThemePicker");
        System.Windows.Automation.AutomationProperties.SetName(bar, Loc.T("外観（テーマ）"));

        // (a plain template: a rounded face filling the segment and the icon in its middle; its colours are set below, as
        // it is chosen or pointed at)
        var template = new ControlTemplate(typeof(RadioButton));
        var face = new FrameworkElementFactory(typeof(Border));
        face.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        face.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        face.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        face.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        face.AppendChild(presenter);
        template.VisualTree = face;

        // The one chosen: over the raised pill (ThemePill), its icon in the accent's text colour, no face of its own; the
        // others clear, faintly filled under the pointer (never a square over the pill).
        void Paint(RadioButton button)
        {
            if (button.IsChecked == true)
            {
                button.Background = Brushes.Transparent;
                button.BorderBrush = Brushes.Transparent;
                button.SetResourceReference(ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                return;
            }
            if (button.IsMouseOver) button.SetResourceReference(BackgroundProperty, "SubtleFillColorSecondaryBrush");
            else button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            button.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        }
        foreach (var theme in ThemeOrder)
        {
            var name = ThemeName(theme);
            // (no theme style: the Fluent radio button's would shrink it to its icon, a thin sliver of a highlight)
            var button = new RadioButton
            {
                Style = null, Template = template, Tag = theme, Width = ThemeSegmentWidth, Height = ThemeSegmentHeight,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(0), Margin = new Thickness(segments.Children.Count == 0 ? 0 : ThemeSegmentGap, 0, 0, 0),
                BorderThickness = new Thickness(1), Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand,
                Content = new TextBlock { Text = ThemeGlyph(theme), FontFamily = IconFont, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                ToolTip = name, IsChecked = theme == saved
            };
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            System.Windows.Automation.AutomationProperties.SetAutomationId(button, ThemeButtonId(theme));
            button.MouseEnter += (_, _) => Paint(button);
            button.MouseLeave += (_, _) => Paint(button);
            button.Unchecked += (_, _) => Paint(button);
            button.Checked += (_, _) =>
            {
                Paint(button);
                var previous = AppTheme.Normalize(AppSettings.Load().Theme);
                if (theme == previous && theme == AppTheme.Current) return;
                try { AppSettings.Update(settings => settings with { Theme = theme }); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Dialogs.Message(DialogOwner, Loc.T("設定できませんでした"), error.Message);
                    // (the segment of the look still in use is checked again, under the pill, which did not move: neon L-05)
                    if (segments.Children.OfType<RadioButton>().FirstOrDefault(other => (string)other.Tag == previous) is { } kept) kept.IsChecked = true;
                    return;
                }
                // The pill slides here at once (the page stays when the look does not change: "ダーク" and "自動" on a dark
                // Windows); a page built again in the new look takes the slide over from where it started.
                _themeSlide = (previous, DateTime.UtcNow);
                ThemePillSlide(selection, ((TranslateTransform)selection.RenderTransform).X, ThemeSegmentX(theme));
                // The app's theme and every window's frame now; the pages are built again in it.
                AppTheme.Use(theme);
            };
            Paint(button);
            segments.Children.Add(button);
        }
        return bar;
    }

    /// <summary>Where the pill stands for a look on the switch (DIP from its left): 0, 36, 72.</summary>
    internal static double ThemeSegmentX(string theme) => Math.Max(0, ThemeOrder.ToList().IndexOf(AppTheme.Normalize(theme))) * (ThemeSegmentWidth + ThemeSegmentGap);

    /// <summary>How long the pill slides from one look to another, as Windows 11's segmented controls.</summary>
    internal static readonly TimeSpan ThemeSlideDuration = TimeSpan.FromMilliseconds(200);

    /// <summary>How long after a click a page built again still takes the slide over (it is built a moment after the click).</summary>
    private static readonly TimeSpan ThemeSlideHandOver = TimeSpan.FromMilliseconds(600);

    /// <summary>The look the last click left (to slide the pill from) and when; taken by the page built again after it.</summary>
    private (string From, DateTime At)? _themeSlide;

    /// <summary>For the tests: the last slide of the pill (from, to; DIP), animated or not.</summary>
    internal (double From, double To)? LastThemeSlideForTesting { get; private set; }

    /// <summary>
    /// Slides the pill from <paramref name="from"/> to <paramref name="to"/> in <see cref="ThemeSlideDuration"/>, easing out
    /// (CubicEase); placed at once when Windows' animations are off.
    /// </summary>
    private void ThemePillSlide(Border pill, double from, double to)
    {
        LastThemeSlideForTesting = (from, to);
        var transform = (TranslateTransform)pill.RenderTransform;
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.X = to;
        if (from == to || !SystemParameters.ClientAreaAnimation) return;
        transform.BeginAnimation(TranslateTransform.XProperty, new System.Windows.Media.Animation.DoubleAnimation(from, to, new Duration(ThemeSlideDuration))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        });
    }

    /// <summary>
    /// The chosen segment's pill on the switch of "外観（テーマ）": white with a faint dark outline when light, a step lighter
    /// grey (#3B3B3B) with a faint light outline when dark.
    /// </summary>
    internal static (SolidColorBrush Fill, SolidColorBrush Edge) ThemePill(bool dark)
    {
        var fill = new SolidColorBrush(dark ? Color.FromRgb(0x3B, 0x3B, 0x3B) : Colors.White);
        var edge = new SolidColorBrush(dark ? Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1F, 0x00, 0x00, 0x00));
        fill.Freeze();
        edge.Freeze();
        return (fill, edge);
    }

    /// <summary>The AutomationId of a look's button on the switch: "ThemeLight", "ThemeDark", "ThemeAuto".</summary>
    internal static string ThemeButtonId(string theme) => "Theme" + (AppTheme.Normalize(theme) is { Length: > 0 } named ? named : "Auto");

    /// <summary>The name "全般" gives a look.</summary>
    internal static string ThemeName(string theme) => AppTheme.Normalize(theme) switch
    {
        AppTheme.Light => Loc.T("ライト"),
        AppTheme.Dark => Loc.T("ダーク"),
        _ => Loc.T("自動（Windows の設定）")
    };

    /// <summary>
    /// "通知領域アイコンの動作": what the icon's left click, right click and left double-click do, each chosen from a list
    /// (<see cref="Windows.TrayClickSettings"/>). Saved at once; the next click follows it.
    /// </summary>
    private Border TrayClickCard(AppSettings settings)
    {
        var current = Windows.TrayClickSettings.From(settings);
        var rows = new StackPanel();
        var left = TrayClickPicker(Windows.TrayClickSettings.LeftChoices, current.Left, (all, action) => all with { TrayLeftClick = action.ToString() });
        var right = TrayClickPicker(Windows.TrayClickSettings.RightChoices, current.Right, (all, action) => all with { TrayRightClick = action.ToString() });
        var twice = TrayClickPicker(Windows.TrayClickSettings.DoubleChoices, current.Double, (all, action) => all with { TrayDoubleClick = action.ToString() });
        // (each list as wide as its own choices need, and no wider, as Windows 11's Settings: no empty room at their right;
        // owner, 2026-12-05. Their right edges line up at the card's right.)
        rows.Children.Add(QuickSetting(Loc.T("左クリック"), null, left));
        rows.Children.Add(QuickSetting(Loc.T("右クリック"), null, right));
        var doubleRow = QuickSetting(Loc.T("左ダブルクリック"), null, twice);
        // (what a double-click costs the single click, said on the pointer: the page stays one screen high)
        doubleRow.ToolTip = Loc.T("左ダブルクリックに動作を割り当てると、左クリックの反応が Windows のダブルクリック判定時間ぶん少し遅れます。");
        rows.Children.Add(doubleRow);
        // (a little room between the three lists, so each reads as a line of its own)
        foreach (var row in rows.Children.OfType<FrameworkElement>()) { row.Margin = new Thickness(0, 1, 0, 1); row.MinHeight = 0; }
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(new TextBlock { Text = "\uE7C4", FontFamily = IconFont, FontSize = 18, Margin = new Thickness(0, 4, 16, 0), VerticalAlignment = VerticalAlignment.Top });
        Grid.SetColumn(rows, 1);
        grid.Children.Add(rows);
        var card = Card(grid, 4);
        card.Padding = new Thickness(16, 4, 16, 4);
        return card;
    }

    /// <summary>What one click of the notification-area icon does: a list of its choices, saved when one is picked.</summary>
    private ComboBox TrayClickPicker(Windows.TrayClickAction[] choices, Windows.TrayClickAction selected, Func<AppSettings, Windows.TrayClickAction, AppSettings> change)
    {
        // (as wide as its own choices need, and no wider: FittedComboBox)
        var picker = new FittedComboBox();
        System.Windows.Automation.AutomationProperties.SetAutomationId(picker, "TrayClickPicker");
        foreach (var action in choices) picker.Items.Add(new ComboBoxItem { Content = TrayClickName(action), Tag = action });
        picker.SelectedItem = picker.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (Windows.TrayClickAction)item.Tag == selected) ?? picker.Items[0];
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not ComboBoxItem { Tag: Windows.TrayClickAction action }) return;
            // (saved quietly: the page stays as it is, with the list just closed)
            try { AppSettings.Update(settings => change(settings, action)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Dialogs.Message(DialogOwner, Loc.T("設定できませんでした"), error.Message);
                Refresh();
            }
        };
        return GuardDropDown(picker);
    }

    /// <summary>The name "全般" gives a click's action.</summary>
    internal static string TrayClickName(Windows.TrayClickAction action) => action switch
    {
        Windows.TrayClickAction.Flyout => Loc.T("進捗パネルを表示"),
        Windows.TrayClickAction.Explorer => Loc.T("PlainDrive エクスプローラーを開く"),
        Windows.TrayClickAction.Settings => Loc.T("アプリの設定を開く"),
        Windows.TrayClickAction.Menu => Loc.T("メニューを表示"),
        _ => Loc.T("使わない")
    };

    /// <summary>The languages PlainDrive is shown in.</summary>
    private ComboBox LanguagePicker(AppSettings settings)
    {
        var picker = new FittedComboBox();
        System.Windows.Automation.AutomationProperties.SetAutomationId(picker, "LanguagePicker");
        foreach (var (code, name) in Loc.Languages)
            picker.Items.Add(new ComboBoxItem { Content = code.Length == 0 ? Loc.T("自動（Windows の設定）") : name, Tag = code });
        var selected = picker.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == settings.Language);
        picker.SelectedItem = selected ?? picker.Items[0];
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not ComboBoxItem { Tag: string code } || code == AppSettings.Load().Language) return;
            // (after the selection is over: the page with this picker is built again)
            Dispatcher.BeginInvoke(() =>
            {
                try { AppSettings.Update(settings => settings with { Language = code }); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Dialogs.Message(DialogOwner, Loc.T("設定できませんでした"), error.Message);
                    Refresh();
                    return;
                }
                // The windows and the notification area follow Loc.Changed; the tray writes Explorer's entries again.
                Loc.UseLanguage(code);
                SettingsChanged?.Invoke();
            });
        };
        return GuardDropDown(picker);
    }

    // ---------------------------------------------------------------- updates

    /// <summary>
    /// "更新": PlainDrive is distributed through the Microsoft Store, which delivers updates automatically (<see cref="StoreUpdateCard"/>).
    /// </summary>
    private void BuildUpdates(AppSettings settings)
    {
        PageTitle(Loc.T("更新"));
        _content.Children.Add(StoreUpdateCard(settings));
#if !STORE_BUILD
        if (StoreUpdatePreviewCard() is { } previewCard)
            _content.Children.Add(previewCard);
#endif
    }

    // ---------------------------------------------------------------- about

    /// <summary>
    /// "このアプリについて": what CryptDrive is (its version, Cryptomator's format), the guides and the repository,
    /// third-party notices and its own terms of use, each readable here (<see cref="Dialogs.ShowDocument"/>) instead of
    /// a text file on GitHub.
    /// </summary>
    private void BuildAbout()
    {
        PageTitle(Loc.T("このアプリについて"));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(new Image { Source = AppIconImage, Width = 48, Height = 48, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        text.Children.Add(Strong(AppBrand.Name, 17));
        var version = Caption(Loc.F("バージョン {0}（Google ドライブ直接マウント）", Windows.AppUpdater.CurrentVersion));
        version.Margin = new Thickness(0, 2, 0, 2);
        text.Children.Add(version);
        text.Children.Add(Caption("© hinatamaxxx"));
        grid.Children.Add(text);
        var aboutCard = Card(grid, 4);
        aboutCard.Padding = new Thickness(16, 12, 16, 12);
        _content.Children.Add(aboutCard);

        _content.Children.Add(SectionTitle(Loc.T("ガイドとリンク")));
        var guide = ActionButton(Loc.T("ガイドを開く"), ShowGoogleSetupWizardDialog);
        var github = ActionButton(Loc.T("GitHubで開く"), () => OpenInBrowser(Windows.AppUpdater.ReleasesUrl), icon: GitHubMarkIcon());
        ConfigureEnabled(github, enabled: true, disabledReason: null, enabledTooltip: Windows.AppUpdater.ReleasesUrl);
        var support = ActionButton(Loc.T("サポートとログ"), ShowSupport);
        // (the three rows' buttons as wide as each other. The repository has the source only: anyone may read it and build
        //  it for their own use, and no build or release is published there; CryptDrive itself comes from the Microsoft Store.)
        EqualizeWidths(guide, github, support);
        _content.Children.Add(SettingRow("\uE82D", Loc.T("Google API 設定ガイド"), Loc.T("自分専用の Google 接続キー（JSON）の作成・登録ガイドを表示します。"), guide));
        _content.Children.Add(SettingRow("\uE943", Loc.T("GitHub リポジトリ"), Loc.T("PlainDrive のソースコードを公開しています。"), github));
        _content.Children.Add(SettingRow("\uE8F2", Loc.T("トラブル解決・お問い合わせ"), Loc.T("AI を使った自己解決手順、お問い合わせ・要望フォーム、GitHub での不具合報告、診断ログを確認できます。"), support));

        // Notices of third-party components and public references first, then CryptDrive's own terms at the bottom.
        _content.Children.Add(SectionTitle(Loc.T("ライセンスと著作権表示")));
        var notices = DocumentRow("", Loc.T("サードパーティ製ソフトウェアと参考資料の通知"),
            Loc.T("利用している外部ライブラリ（MIT License）、準拠仕様、設計・アイコン制作の参考資料を確認できます。"), ShowOpenSource);
        var license = DocumentRow("", Loc.T("ソフトウェア利用規約（ライセンス）"),
            Loc.T("PlainDrive 本体の利用規約です（商用ライセンス：個人・法人利用可、再配布・転売禁止）。"), ShowLicense);
        // (the two rows' "表示" as wide as each other)
        EqualizeWidths(notices.View, license.View);
        _content.Children.Add(notices.Row);
        _content.Children.Add(license.Row);
    }

    /// <summary>A row of "このアプリについて" that opens a document: the whole row, or its "表示" button (<c>View</c>).</summary>
    private (Border Row, Button View) DocumentRow(string glyph, string title, string description, Action show)
    {
        var view = ActionButton(Loc.T("内容を表示"), show);
        view.MinWidth = 80;
        System.Windows.Automation.AutomationProperties.SetName(view, Loc.F("{0} を表示", title));
        return (Clickable(SettingRow(glyph, title, description, view), show), view);
    }

    // ---------------------------------------------------------------- one width in a group

    /// <summary>
    /// Makes the controls of one group (one card, one sheet, one section) as wide as the widest of them, as Windows 11's
    /// Settings does: the buttons of a vault's settings, the three lists of the notification-area icon, the switch of the
    /// look and the list of languages, the two buttons of a section of "このアプリについて". Not one width for the whole
    /// app: each group its own. Each one's width is its own (a list: as wide as its longest choice, whichever is chosen
    /// now; never below the <see cref="FrameworkElement.MinWidth"/> it had), so it follows the language (the pages are
    /// built again in another); a button's words stay in its middle. Measured at once, and again once they are in their
    /// window (with its theme's fonts and paddings).
    /// </summary>
    internal static void EqualizeWidths(params FrameworkElement[] controls)
    {
        if (controls.Length < 2) return;
        var floors = controls.Select(control => double.IsNaN(control.MinWidth) ? 0 : control.MinWidth).ToArray();
        foreach (var control in controls)
            if (control is Button button) button.HorizontalContentAlignment = HorizontalAlignment.Center;
        void Apply()
        {
            var widest = 0.0;
            for (var index = 0; index < controls.Length; index++) widest = Math.Max(widest, Math.Max(floors[index], NaturalWidth(controls[index])));
            foreach (var control in controls) control.MinWidth = Math.Ceiling(widest);
        }
        Apply();
        var settled = false;
        foreach (var control in controls)
            control.Loaded += (_, _) =>
            {
                if (settled) return;
                settled = true;
                Apply();
            };
    }

    /// <summary>
    /// How wide a control wants to be, without its margin and without the <see cref="FrameworkElement.MinWidth"/> it was
    /// given: a list as wide as its longest choice (not only the one chosen now).
    /// </summary>
    internal static double NaturalWidth(FrameworkElement control)
    {
        var min = control.ReadLocalValue(MinWidthProperty);
        control.MinWidth = 0;
        control.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = Math.Max(0, control.DesiredSize.Width - control.Margin.Left - control.Margin.Right);
        if (control is ComboBox { Items.Count: > 0 } box)
        {
            var shown = TextWidth(box, box.SelectedItem);
            var longest = box.Items.Cast<object?>().Max(item => TextWidth(box, item));
            width += Math.Max(0, longest - shown);
        }
        if (min == DependencyProperty.UnsetValue) control.ClearValue(MinWidthProperty);
        else control.SetValue(MinWidthProperty, min);
        return width;
    }

    /// <summary>The width of a list's choice as its box shows it (its words in the box's font); 0 for one that is not words.</summary>
    internal static double TextWidth(ComboBox box, object? item)
    {
        var text = item switch
        {
            ComboBoxItem { Content: string content } => content,
            ComboBoxItem => null,
            string plain => plain,
            null => null,
            _ => box.ItemTemplate is null ? item.ToString() : null
        };
        if (string.IsNullOrEmpty(text)) return 0;
        var typeface = new Typeface(box.FontFamily, box.FontStyle, box.FontWeight, box.FontStretch);
        var formatted = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, box.FontSize,
            Brushes.Black, VisualTreeHelper.GetDpi(box).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    /// <summary>A text embedded in CryptDrive (LICENSE.txt, THIRD-PARTY-NOTICES.txt), as the repository has it; "" when missing.</summary>
    internal static string EmbeddedText(string name)
    {
        using var stream = typeof(CryptDriveWindow).Assembly.GetManifestResourceStream(typeof(AppBrand).Namespace + "." + name);
        if (stream is null) return "";
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    /// <summary>"ソフトウェア利用規約（ライセンス）": LICENSE.txt laid out as a document in a window of its own (<see cref="LicenseDocument"/>).</summary>
    private void ShowLicense() => Dialogs.ShowDocument(DialogOwner, Loc.T("ソフトウェア利用規約（ライセンス）"), LicenseDocument());

    /// <summary>
    /// "サードパーティ製ソフトウェアと参考資料の通知": the components CryptDrive uses and their license, the public
    /// specifications it follows, and the public references consulted (<see cref="OpenSourceDocument"/>).
    /// </summary>
    private void ShowOpenSource() => Dialogs.ShowDocument(DialogOwner, Loc.T("サードパーティ製ソフトウェアと参考資料の通知"), OpenSourceDocument());

    /// <summary>Opens a web page in the user's browser (said why when it cannot).</summary>
    private void OpenInBrowser(string url)
    {
        if (OpenBrowserForTesting.Value is { } open) { open(url); return; }
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { Dialogs.Message(DialogOwner, Loc.T("開けませんでした"), error.Message); }
    }
}
