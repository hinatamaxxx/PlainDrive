using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using CryptDrive.Upload;

namespace CryptDrive.Windows;

/// <summary>
/// CryptDrive's transfer window, made as Windows 11's File Explorer's own (explorer.exe's OperationStatusWindow) to the
/// DIP: every position, size, font size and colour below was measured at 300 % on the real window (<see cref="TransferLayout"/>,
/// <see cref="TransferPalette"/>). Only its title strip is CryptDrive's own (a headless window: no title bar of Windows'):
/// <list type="bullet">
/// <item>the title "42% 完了" ("コピーの準備中…" while counting, "一時停止中 - 42% 完了" while paused ("移動の準備中…" for a move), "2 件の操作を実行中 -
/// 42% 完了" for several), beside the explorer's icon, with minimize and × (× calls every transfer in it off);</item>
/// <item>one tile per transfer: "n 個の項目をコピー中: 元 から 先" ("…を移動中" for a move; the folders in the link colour, the full paths in its tooltip),
/// the percent, ⏸ / ▶ (<see cref="TransferJob.Pause"/>, <see cref="TransferJob.Resume"/>) and ✕ (<see cref="TransferJob.Cancel"/>);</item>
/// <item>with the details (the default): the speed graph (the speed along the part done, as Windows draws it), then "名前", "残り時間", "残りの項目";</item>
/// <item>without them: Windows' progress bar;</item>
/// <item>under a divider, "詳細情報の非表示" / "詳細情報" (its arrow) at the bottom left, for all the tiles at once.</item>
/// </list>
/// It is never taller than Windows' window with one transfer and its details: more transfers scroll, the newest in view,
/// as Windows' do. It takes the explorer's icon and taskbar button (<see cref="WindowIdentity.Explorer"/>), shows the
/// whole progress on that button (<see cref="TaskbarItemInfo"/>), follows CryptDrive's light or dark look as it changes,
/// and closes by itself once its last transfer is over. It reads the jobs on the UI thread four times a second.
/// </summary>
internal sealed class TransferStatusWindow : Window
{
    /// <summary>The window's width (DIP): Windows' window's (its client area and its 1-DIP frame).</summary>
    internal const double WindowWidth = TransferLayout.WindowWidth;

    /// <summary>Whether the details (the graph and the three lines) are shown: kept for the session, as Explorer keeps it.</summary>
    private static bool _detailedChoice = true;

    private readonly List<TransferSection> _sections = [];
    private readonly StackPanel _list = new();
    private readonly ScrollViewer _scroll;
    private readonly Border _frame = new() { BorderThickness = new Thickness(TransferLayout.Frame), UseLayoutRounding = true };
    private readonly Grid _caption = new();
    private readonly Grid _body = new();
    private readonly Border _footer = new() { BorderThickness = new Thickness(0, TransferLayout.Divider, 0, 0) };
    private readonly TextBlock _title = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _toggleGlyph = new() { FontFamily = CryptDriveWindow.IconFont, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, RenderTransform = new TranslateTransform() };
    /// <summary>The circle around the "fewer details" arrow (Windows draws it in dark mode only).</summary>
    private readonly System.Windows.Shapes.Ellipse _toggleCircle = new() { Width = TransferLayout.ToggleGlyphBox, Height = TransferLayout.ToggleGlyphBox, Fill = Brushes.Transparent };
    private readonly TextBlock _toggleText = new() { FontSize = TransferLayout.BodyFontSize, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(TransferLayout.ToggleTextLeft, 0, 0, 0) };
    private readonly Button _toggle;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _smoothTimer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastSmoothTick;
    private bool _closingByCode;

    public TransferStatusWindow()
    {
        Title = Loc.T("コピーの準備中…");
        var explorerIcon = ExplorerIcon();
        Icon = explorerIcon;
        Width = WindowWidth;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        UseLayoutRounding = true;
        TaskbarItemInfo = new TaskbarItemInfo();
        // (the explorer's taskbar button: CryptDrive shows two buttons at most, the settings and the explorer)
        WindowIdentity.Use(this, WindowIdentity.Explorer);
        Localization.UiFonts.Follow(this);
        Detailed = _detailedChoice;
        // (read four times a second; stopped when the window closes)
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => Refresh(), Dispatcher);
        // (60fps smooth bar glide only while visible and animating; stopped automatically when settled so idle CPU = 0%)
        _smoothTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => StepSmooth(), Dispatcher);
        _smoothTimer.Stop();
        IsVisibleChanged += (_, _) => UpdateSmoothTimer();

        // The title strip (CryptDrive's own: the window is headless), then Windows' client area: the tiles and the footer.
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ModernChrome.CaptionHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(_caption);
        var strip = new DockPanel { Margin = new Thickness(14, 0, 100, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, LastChildFill = true };
        var icon = new Image { Source = explorerIcon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left);
        strip.Children.Add(icon);
        strip.Children.Add(_title);
        root.Children.Add(strip);
        var captions = ModernChrome.CaptionButtons(this, minimize: true, maximize: false);
        AutomationProperties.SetAutomationId(captions, "TransferCaptionButtons");
        root.Children.Add(captions);

        _body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_body, 1);
        root.Children.Add(_body);
        _scroll = new ScrollViewer
        {
            Content = _list, MaxHeight = TransferLayout.ListMaxHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            // (no tab stop of its own between the tiles' buttons and the toggle, U-2)
            Focusable = false
        };
        AutomationProperties.SetAutomationId(_scroll, "TransferList");
        _body.Children.Add(_scroll);

        // "詳細情報の非表示" / "詳細情報": its arrow in a 19-DIP box (in a circle while the details show, in dark mode), then the words.
        var glyphBox = new Grid { Width = TransferLayout.ToggleGlyphBox, Height = TransferLayout.ToggleGlyphBox, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        glyphBox.Children.Add(_toggleCircle);
        glyphBox.Children.Add(_toggleGlyph);
        var toggleContent = new Grid();
        toggleContent.Children.Add(glyphBox);
        toggleContent.Children.Add(_toggleText);
        _toggle = new Button
        {
            Content = toggleContent, Height = TransferLayout.ToggleHeight, Padding = new Thickness(0, 0, TransferLayout.ToggleRightPadding, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(TransferLayout.Left, TransferLayout.ToggleTop, 0, TransferLayout.ToggleBottom), Template = SubtleTemplate
        };
        AutomationProperties.SetAutomationId(_toggle, "TransferDetailsToggle");
        _toggle.Click += (_, _) => SetDetailed(!Detailed);
        _footer.Child = _toggle;
        Grid.SetRow(_footer, 1);
        _body.Children.Add(_footer);

        _frame.Child = root;
        Content = _frame;
        ModernChrome.Apply(this, _frame, captionHeight: ModernChrome.CaptionHeight, resizable: false);
        ApplyTheme();
        // (raised on whichever thread changed the look or the language: drawn on this window's, and never once it is closed, neon L-08)
        Action themeChanged = () => Dispatcher.BeginInvoke(() =>
        {
            if (!_closed) ApplyTheme();
        });
        AppTheme.Changed += themeChanged;
        Action languageChanged = () => Dispatcher.BeginInvoke(() =>
        {
            if (!_closed) Refresh();
        });
        Loc.Changed += languageChanged;
        Microsoft.Win32.UserPreferenceChangedEventHandler preferences = (_, e) =>
        {
            if (e.Category is Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color)
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_closed) ApplyTheme();
                });
        };
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += preferences;
        SourceInitialized += (_, _) => ApplyTheme();
        // (the hairlines are one pixel of the screen: drawn again on another monitor's scale)
        DpiChanged += (_, _) => ApplyHairlines();
        Closing += (_, _) =>
        {
            // × (or Alt+F4): what is in the window is called off, as Explorer's × does.
            if (_closingByCode) return;
            foreach (var section in _sections) section.Job.Cancel();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _smoothTimer.Stop();
            // (a completed job's section waits a moment before it goes: not after the window is closed, opus L-7)
            AppTheme.Changed -= themeChanged;
            Loc.Changed -= languageChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= preferences;
        };
        Refresh();
    }

    /// <summary>Whether the details (speed graph, name, time and items left) are shown.</summary>
    internal bool Detailed { get; private set; }

    /// <summary>The jobs shown, in their order in the window.</summary>
    internal IReadOnlyList<TransferJob> Jobs => _sections.Select(section => section.Job).ToArray();

    /// <summary>The section of a job (for the tests), null when it is not shown.</summary>
    internal TransferSection? SectionOf(TransferJob job) => _sections.FirstOrDefault(section => section.Job == job);

    /// <summary>The colours in use (light or dark).</summary>
    internal TransferPalette Palette { get; private set; } = TransferPalette.Light;

    /// <summary>The window's parts, for the layout tests: the frame, the title strip, the tiles' list, the footer and its button.</summary>
    internal Border FrameBorder => _frame;
    internal Grid ClientArea => _body;
    internal Grid CaptionStrip => _caption;
    internal ScrollViewer TileList => _scroll;
    internal Border Footer => _footer;
    internal Button DetailsToggle => _toggle;
    internal System.Windows.Shapes.Ellipse DetailsCircle => _toggleCircle;
    internal TextBlock DetailsGlyph => _toggleGlyph;
    internal TextBlock DetailsText => _toggleText;

    /// <summary>Adds a job's section at the bottom (nothing when it is there already), and shows it, as Windows does.</summary>
    internal void Add(TransferJob job, TransferPlaces places)
    {
        if (SectionOf(job) is not null) return;
        var section = new TransferSection(this, job, places);
        _sections.Add(section);
        _list.Children.Add(section.Root);
        section.ApplyTheme(Palette);
        Separate();
        Refresh();
        // (the newest transfer in view: Windows' window scrolls to it)
        Dispatcher.BeginInvoke(() =>
        {
            if (!_closed) _scroll.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// A job is over: its section goes (a completed one shows 100 % for a moment first, as Explorer's does), and the
    /// window closes once none is left.
    /// </summary>
    internal void Ended(TransferJob job)
    {
        if (SectionOf(job) is not { } section) return;
        if (job.State != TransferState.Completed || !IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            Remove(section);
            return;
        }
        section.MarkCompleted();
        section.Refresh(_clock.Elapsed, Detailed);
        UpdateTitleFromSections();
        UpdateSmoothTimer();
    }

    /// <summary>Whether the window was closed (what was waiting for it does nothing then).</summary>
    private bool _closed;

    private void Remove(TransferSection section, bool refresh = true)
    {
        if (_closed || !_sections.Remove(section)) return;
        _list.Children.Remove(section.Root);
        Separate();
        if (_sections.Count == 0)
        {
            _closingByCode = true;
            Close();
            return;
        }
        if (refresh) Refresh();
    }

    /// <summary>Windows' 1-DIP divider between two tiles (none above the first: the footer's own divider is under the last).</summary>
    private void Separate()
    {
        for (var index = 0; index < _sections.Count; index++)
            _sections[index].Root.BorderThickness = index == 0 ? new Thickness(0) : new Thickness(0, TransferLayout.Divider, 0, 0);
    }

    /// <summary>Shows or hides the details of every section ("詳細情報" / "詳細情報の非表示").</summary>
    internal void SetDetailed(bool detailed)
    {
        Detailed = _detailedChoice = detailed;
        Refresh();
    }

    /// <summary>Reads the jobs again: the sections, the title, the taskbar's progress, the toggle.</summary>
    internal void Refresh()
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            foreach (var section in _sections.Where(s => s.CompletedGlide).ToArray()) Remove(section, refresh: false);
            if (_closed) return;
        }
        var now = _clock.Elapsed;
        foreach (var section in _sections) section.Refresh(now, Detailed);
        _scroll.MaxHeight = _sections.Count == 1 && _sections[0].Job.HasOpenWhenDoneOption
            ? TransferLayout.ListMaxHeight + TransferLayout.OptionRowHeight
            : TransferLayout.ListMaxHeight;
        var jobs = Jobs;
        UpdateTitleFromSections();
        ShowToggle();
        if (TaskbarItemInfo is { } taskbar)
        {
            // (the explorer's taskbar button, shared with CryptDrive's explorer windows: the same transfers counted in each, Sol P3-1)
            var (state, value) = TaskbarProgress(TaskbarJobs(SharedJobs ?? [], jobs));
            taskbar.ProgressState = state;
            taskbar.ProgressValue = value;
        }
        UpdateSmoothTimer();
    }

    private void UpdateSmoothTimer()
    {
        if (!_closed && IsVisible && SystemParameters.ClientAreaAnimation && _sections.Any(section => section.NeedsSmoothTick))
        {
            if (!_smoothTimer.IsEnabled)
            {
                _lastSmoothTick = _clock.Elapsed;
                _smoothTimer.Start();
            }
        }
        else if (_smoothTimer.IsEnabled)
        {
            _smoothTimer.Stop();
        }
    }

    private void StepSmooth()
    {
        if (_closed || !IsVisible)
        {
            _smoothTimer.Stop();
            return;
        }
        var now = _clock.Elapsed;
        var dt = Math.Clamp((now - _lastSmoothTick).TotalSeconds, 0.001, 0.05);
        _lastSmoothTick = now;
        foreach (var section in _sections) section.StepAnimation(dt, now);
        UpdateTitleFromSections();
        foreach (var done in _sections.Where(section => section.ReadyToRemove(now)).ToArray())
            Remove(done);
        UpdateSmoothTimer();
    }

    internal static double AnimatedProgress(IReadOnlyList<TransferSection> sections) =>
        sections.All(s => s.Job.Progress is { BytesTotal: > 0 })
            ? sections.Sum(s => s.DisplayProgress * s.Job.Progress!.BytesTotal) / sections.Sum(s => (double)s.Job.Progress!.BytesTotal)
            : sections.Average(s => s.DisplayProgress);

    private void UpdateTitleFromSections()
    {
        if (!IsVisible || !SystemParameters.ClientAreaAnimation || _sections.Count == 0)
        {
            Title = _title.Text = TitleFor(Jobs);
            return;
        }
        if (_sections.Count > 1)
        {
            var avg = Math.Floor(Math.Min(100.0, AnimatedProgress(_sections) * 100.0 + 1e-9));
            Title = _title.Text = Loc.F("{0} 件の操作を実行中 - {1:0}% 完了", _sections.Count, avg);
            return;
        }
        var only = _sections[0];
        var pct = Math.Floor(Math.Min(100.0, only.DisplayProgress * 100.0 + 1e-9));
        if (only.Job.IsPaused) Title = _title.Text = PausedText(pct);
        else if (!only.CompletedGlide && TransferProgressFigures.Of(only.Job).Counting) Title = _title.Text = PreparingText(only.Job);
        else Title = _title.Text = Loc.F("{0:0}% 完了", pct);
    }

    /// <summary>
    /// The details toggle as Windows draws it: while the details show, "⌃" in the secondary grey (in a 19-DIP hairline
    /// circle in dark mode, as Windows' dark one), then "詳細情報の非表示"; while they are hidden, a bare "⌄" in the text's colour,
    /// then "詳細情報" (Windows 11's own word for it while collapsed). The arrow sits as Windows' does: "⌃" 1 DIP above the middle, "⌄" a third of a DIP below.
    /// </summary>
    private void ShowToggle()
    {
        var circled = Detailed && Palette.ToggleCircle;
        _toggleGlyph.Text = ((char)(Detailed ? 0xE70E : 0xE70D)).ToString();
        _toggleGlyph.FontSize = circled ? TransferLayout.ToggleGlyphInCircle : TransferLayout.ToggleGlyphBare;
        _toggleGlyph.Foreground = Detailed ? Palette.Secondary : Palette.Text;
        ((TranslateTransform)_toggleGlyph.RenderTransform).Y = Detailed ? -1 : 1.0 / 3;
        _toggleCircle.Visibility = circled ? Visibility.Visible : Visibility.Collapsed;
        _toggleText.Text = Detailed ? Loc.T("詳細情報の非表示") : Loc.T("詳細情報");
        AutomationProperties.SetName(_toggle, _toggleText.Text);
    }

    /// <summary>
    /// The window's title, as Explorer's: "42% 完了"; "コピーの準備中…" ("移動の準備中…") while the only transfer is still
    /// counting; "一時停止中 - 42% 完了" while it is paused; "2 件の操作を実行中 - 42% 完了" for several.
    /// </summary>
    internal static string TitleFor(IReadOnlyList<TransferJob> jobs)
    {
        if (jobs.Count == 0) return Loc.T("コピーの準備中…");
        var percent = Math.Floor(OverallPercent(jobs));
        if (jobs.Count > 1) return Loc.F("{0} 件の操作を実行中 - {1:0}% 完了", jobs.Count, percent);
        var job = jobs[0];
        if (job.IsPaused) return PausedText(percent);
        if (TransferProgressFigures.Of(job).Counting) return PreparingText(job);
        return Loc.F("{0:0}% 完了", percent);
    }

    /// <summary>"一時停止中 - 42% 完了", as Windows 11's window says it while paused.</summary>
    internal static string PausedText(double percent) => Loc.F("一時停止中 - {0:0}% 完了", percent);

    /// <summary>While the job counts what it does: "移動の準備中…" for a move, "ダウンロードの準備中…" for a download, "削除の準備中…" for a delete, "コピーの準備中…" for the others.</summary>
    internal static string PreparingText(TransferJob job) => job.Kind switch
    {
        TransferKind.Move => Loc.T("移動の準備中…"),
        TransferKind.Download => Loc.T("ダウンロードの準備中…"),
        TransferKind.Delete => Loc.T("削除の準備中…"),
        _ => Loc.T("コピーの準備中…")
    };

    /// <summary>How far the jobs are together: by their bytes when every one has counted its bytes, else the mean of their percents.</summary>
    internal static double OverallPercent(IReadOnlyList<TransferJob> jobs)
    {
        if (jobs.Count == 0) return 0;
        var figures = jobs.Select(TransferProgressFigures.Of).ToArray();
        if (figures.All(figure => !figure.Counting && figure.SizeTotal > 0))
        {
            double done = 0, total = 0;
            foreach (var figure in figures)
            {
                done += figure.Over && !figure.Failed ? figure.SizeTotal : figure.SizeCurrent;
                total += figure.SizeTotal;
            }
            return total <= 0 ? 0 : Math.Clamp(done * 100 / total, 0, 100);
        }
        return figures.Average(figure => figure.Percent);
    }

    /// <summary>
    /// All the transfers of CryptDrive's queue (<see cref="NativeTransferProgress.Show"/> hands it over), for the taskbar's
    /// progress (<see cref="TaskbarJobs"/>); null until a transfer is shown.
    /// </summary>
    internal IReadOnlyCollection<TransferJob>? SharedJobs { get; set; }

    /// <summary>
    /// The transfers the explorer's taskbar button shows the progress of, whichever window of that button shows it (this
    /// one, or one of CryptDrive's explorer windows: Windows groups them as one button and shows one window's progress):
    /// those still going of the queue's and of the window's own, each once. A finished one is not part of the percent, in
    /// any of them (Sol P3-1: this window counted its finished transfers for half a second more, the explorer's did not, and
    /// the button's percent and colour changed with the window Windows took it from). The window's title and its sections
    /// count its own transfers, as Explorer's do.
    /// </summary>
    internal static IReadOnlyList<TransferJob> TaskbarJobs(IEnumerable<TransferJob> queue, IEnumerable<TransferJob> own) =>
        queue.Concat(own).Where(job => job.IsActive).Distinct().ToList();

    /// <summary>
    /// The taskbar button's progress: paused (yellow) while every transfer still going is paused, turning while they are
    /// all still counting, else the whole percent.
    /// </summary>
    internal static (TaskbarItemProgressState State, double Value) TaskbarProgress(IReadOnlyList<TransferJob> jobs)
    {
        var active = jobs.Where(job => job.IsActive).ToArray();
        if (active.Length == 0) return (TaskbarItemProgressState.None, 0);
        var value = OverallPercent(jobs) / 100;
        if (active.All(job => job.IsPaused)) return (TaskbarItemProgressState.Paused, value);
        if (active.All(job => TransferProgressFigures.Of(job).Counting)) return (TaskbarItemProgressState.Indeterminate, 0);
        return (TaskbarItemProgressState.Normal, value);
    }

    /// <summary>The light or dark look of the moment (CryptDrive's setting, or Windows' when it follows Windows).</summary>
    private void ApplyTheme() => ApplyTheme(ModernChrome.IsDark() ? TransferPalette.Dark : TransferPalette.Light);

    /// <summary>Draws the window in <paramref name="palette"/> (the tests draw it in both looks).</summary>
    internal void ApplyTheme(TransferPalette palette)
    {
        Palette = palette;
        // (the window's own background, under the frame, stays CryptDrive's neutral: ModernChrome.UseMica)
        Foreground = Palette.Text;
        _frame.BorderBrush = Palette.Frame;
        _caption.Background = Palette.Caption;
        _body.Background = Palette.Surface;
        _footer.BorderBrush = Palette.Divider;
        _toggle.Foreground = Palette.Text;
        _toggleText.Foreground = Palette.Text;
        _toggleCircle.Stroke = Palette.Secondary;
        foreach (var section in _sections) section.ApplyTheme(Palette);
        ApplyHairlines();
        ShowToggle();
        ModernChrome.UseMica(this);
    }

    /// <summary>The lines Windows draws one pixel wide at every scale (the circle, the graphs' and the bars'), for the scale of now.</summary>
    private void ApplyHairlines()
    {
        _toggleCircle.StrokeThickness = TransferLayout.Hairline(this);
        foreach (var section in _sections)
        {
            section.Graph.InvalidateVisual();
            section.Bar.InvalidateVisual();
        }
    }

    /// <summary>
    /// CryptDrive's explorer's icon (CryptDrive-explorer.ico, never CryptDrive.ico): <see cref="CryptDriveWindow.ExplorerIconImage"/>,
    /// the copy loaded on this window's own UI thread (the icon's decoder belongs to the thread that loaded it).
    /// </summary>
    internal static ImageSource? ExplorerIcon() => CryptDriveWindow.ExplorerIconImage;

    [ThreadStatic] private static ControlTemplate? _subtleTemplate;

    /// <summary>A borderless button with Windows 11's subtle hover (the details toggle).</summary>
    internal static ControlTemplate SubtleTemplate => _subtleTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Border x:Name="Back" Background="Transparent" CornerRadius="4" Padding="{TemplateBinding Padding}">
            <ContentPresenter VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorSecondaryBrush}"/></Trigger>
            <Trigger Property="IsPressed" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorTertiaryBrush}"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    /// <summary>The AppUserModelID Windows has for a window (its taskbar button), null when none was set. For the tests.</summary>
    internal static string? AppUserModelIdOf(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return null;
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(handle, ref iid, out var store) != 0 || store is null) return null;
        try
        {
            var key = new PropertyKey { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
            if (store.GetValue(ref key, out var value) != 0) return null;
            try { return value.vt == 31 ? Marshal.PtrToStringUni(value.pointer) : null; }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr handle, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}

/// <summary>
/// The geometry of Windows 11's copy window (explorer.exe's OperationStatusWindow), measured on the real window on
/// Windows 11 26H2 (build 26300, Japanese, 300 %): its client area and every part of a tile from UI Automation's
/// rectangles, the lines and glyphs from its pixels, divided by the scale (DIP). Positions are from the client area's
/// left and from the tile's top. Thirds of a DIP are Windows' own (whole pixels at 300 %).
/// </summary>
internal static class TransferLayout
{
    /// <summary>Windows' client area's width.</summary>
    public const double ClientWidth = 447;

    /// <summary>The frame around it (its visible border: DWM's extended frame is 449 wide).</summary>
    public const double Frame = 1;

    /// <summary>The window's visible width.</summary>
    public const double WindowWidth = ClientWidth + 2 * Frame;

    /// <summary>The left of everything in a tile and of the footer's button (the graph and the bar end 26 DIP from the right too).</summary>
    public const double Left = 26;

    /// <summary>The width of the heading, the graph's host and the bar (to 421).</summary>
    public const double ContentWidth = 395;

    /// <summary>"n 個の項目をコピー中: 元 から 先": 12 DIP (9 pt), its box 12 DIP down.</summary>
    public const double HeadingTop = 12;

    /// <summary>"42% 完了": 16 DIP (12 pt), its box 30 DIP down (with the details or without them).</summary>
    public const double SummaryTop = 30;

    public const double SummaryFontSize = 16;

    /// <summary>The heading's, the three lines', the speed's and the toggle's size.</summary>
    public const double BodyFontSize = 12;

    /// <summary>⏸ / ▶ and ✕: 18.67 × 18 each, their tops 34.67 down, at 356.67 and 403.33 (28 DIP apart; ✕ ends at 422).</summary>
    public const double ButtonTop = 104.0 / 3;

    public const double ButtonWidth = 56.0 / 3;
    public const double ButtonHeight = 18;
    public const double PauseLeft = 1070.0 / 3;
    public const double CancelLeft = 1210.0 / 3;

    /// <summary>The graph's frame: 394.67 × 83.33, at 57.33 (its host is at 55.67, the frame drawn 1.67 lower).</summary>
    public const double GraphTop = 172.0 / 3;

    public const double GraphWidth = 1184.0 / 3;
    public const double GraphHeight = 250.0 / 3;

    /// <summary>The graph's grid: 10 columns and 6 rows (hairlines).</summary>
    public const int GridColumns = 10;

    public const int GridRows = 6;

    /// <summary>The speed's words: their box's top 18 DIP above the speed's line, their right 5 DIP inside the frame.</summary>
    public const double SpeedTextAboveLine = 18;

    public const double SpeedTextRight = 5;

    /// <summary>Without the details, Windows' progress bar: 395 × 15 at 60.67.</summary>
    public const double BarTop = 182.0 / 3;

    public const double BarHeight = 15;

    /// <summary>"名前:", "残り時間:", "残りの項目:": at 150.67, 167.67 and 184.67; the value 5 DIP after the label.</summary>
    public const double RowTop = 452.0 / 3;

    public const double RowPitch = 17;
    public const double LabelGap = 5;

    /// <summary>A tile's height: 215.67 with the details, 90.67 without them.</summary>
    public const double TileHeightDetailed = 647.0 / 3;

    public const double TileHeightCompact = 272.0 / 3;

    /// <summary>Extra tile height reserved when the job shows the "open with default app when done" check box.</summary>
    public const double OptionRowHeight = 32;

    /// <summary>The 1-DIP divider between two tiles and above the footer.</summary>
    public const double Divider = 1;

    /// <summary>The footer: the divider, 11 DIP, the 21-DIP button, 11 DIP (44 in all).</summary>
    public const double ToggleTop = 11;

    public const double ToggleHeight = 21;
    public const double ToggleBottom = 11;
    public const double FooterHeight = Divider + ToggleTop + ToggleHeight + ToggleBottom;

    /// <summary>The toggle's arrow: a 19-DIP box (the circle's diameter), the words' box 23.67 DIP after the button's left (at 49.67).</summary>
    public const double ToggleGlyphBox = 19;

    public const double ToggleTextLeft = 71.0 / 3;
    public const double ToggleRightPadding = 5;

    /// <summary>The arrow's size in the circle (6.67 DIP wide) and bare (7.33 DIP wide), Segoe Fluent Icons.</summary>
    public const double ToggleGlyphInCircle = 9;

    public const double ToggleGlyphBare = 9.5;

    /// <summary>
    /// The list of tiles is never taller than one tile with its details: Windows' window keeps the height of one transfer
    /// and scrolls the others (the client area is then 259.67 high at most, as Windows').
    /// </summary>
    public const double ListMaxHeight = TileHeightDetailed;

    /// <summary>The client area's height with one tile: 259.67 with the details, 134.67 without them (Windows').</summary>
    public static double ClientHeight(bool detailed) => (detailed ? TileHeightDetailed : TileHeightCompact) + FooterHeight;

    /// <summary>One pixel of the screen, in DIP: Windows draws the graph's and the bar's lines and the circle one pixel wide at every scale.</summary>
    public static double Hairline(Visual visual) => 1 / VisualTreeHelper.GetDpi(visual).DpiScaleX;
}

/// <summary>
/// The transfer window's colours, light or dark, as Windows 11's own window draws them (sampled from its pixels): the
/// dark one in Windows' accent blue (the graph, the bar, the links) and caution yellow while paused; the light one in
/// Windows' classic green (the graph #06B025, the bar #0F7B0F) and brown while paused.
/// </summary>
internal sealed record TransferPalette
{
    public required bool IsDark { get; init; }

    /// <summary>The title strip (CryptDrive's own, as the neutral of its windows), the 1-DIP frame, and Windows' client area.</summary>
    public required Brush Caption { get; init; }

    public required Brush Frame { get; init; }
    public required Brush Surface { get; init; }

    /// <summary>The 1-DIP line between the tiles and above the footer.</summary>
    public required Brush Divider { get; init; }

    public required Brush Text { get; init; }

    /// <summary>The folders' names in the heading.</summary>
    public required Brush Link { get; init; }

    /// <summary>The "fewer details" arrow and its circle.</summary>
    public required Brush Secondary { get; init; }

    /// <summary>The graph's and the bar's frame (one pixel), and the pixel inside it (the bar's track).</summary>
    public required Brush ChartBorder { get; init; }

    public required Brush ChartTrack { get; init; }

    /// <summary>The graph while it runs: the speed's area, the part done behind it, the grid, the grid over the part done.</summary>
    public required Brush Area { get; init; }

    public required Brush Band { get; init; }
    public required Brush Grid { get; init; }
    public required Brush GridInBand { get; init; }

    /// <summary>The same while paused.</summary>
    public required Brush PausedArea { get; init; }

    public required Brush PausedBand { get; init; }
    public required Brush PausedGrid { get; init; }
    public required Brush PausedGridInBand { get; init; }

    /// <summary>The current speed's line across the graph (one pixel), and its words' colour (<see cref="Text"/>).</summary>
    public required Brush SpeedLine { get; init; }

    /// <summary>The bar's part done, and while paused.</summary>
    public required Brush BarFill { get; init; }

    public required Brush BarPaused { get; init; }

    /// <summary>Whether the "fewer details" arrow is in a circle (Windows' dark window draws one, its light one does not).</summary>
    public required bool ToggleCircle { get; init; }

    /// <summary>
    /// Whether ⏸ ▶ ✕ are Windows' classic ones (light: square bars, a sharp triangle, a heavy ✕) rather than Segoe Fluent
    /// Icons' (dark: rounded bars, a rounded triangle, a thin ✕).
    /// </summary>
    public required bool ClassicIcons { get; init; }

    public static readonly TransferPalette Dark = new()
    {
        IsDark = true,
        Caption = Solid(0x20, 0x20, 0x20), Frame = Solid(0x3A, 0x3A, 0x3A), Surface = Solid(0x2C, 0x2C, 0x2C), Divider = Solid(0x4D, 0x4D, 0x4D),
        Text = Solid(0xFF, 0xFF, 0xFF), Link = Solid(0x99, 0xEB, 0xFF), Secondary = Solid(0x90, 0x90, 0x90),
        ChartBorder = Solid(0x57, 0x57, 0x57), ChartTrack = Solid(0x38, 0x38, 0x38),
        Area = Solid(0x60, 0xCD, 0xFF), Band = Solid(0x3C, 0x5C, 0x6B), Grid = Solid(0x30, 0x38, 0x3C), GridInBand = Solid(0x3F, 0x64, 0x76),
        PausedArea = Solid(0xFC, 0xE1, 0x00), PausedBand = Solid(0x4B, 0x47, 0x25), PausedGrid = Solid(0x3C, 0x3A, 0x28), PausedGridInBand = Solid(0x59, 0x53, 0x22),
        SpeedLine = Solid(0xFF, 0xFF, 0xFF), BarFill = Solid(0x60, 0xCD, 0xFF), BarPaused = Solid(0xFC, 0xE1, 0x00),
        ToggleCircle = true, ClassicIcons = false
    };

    public static readonly TransferPalette Light = new()
    {
        IsDark = false,
        Caption = Solid(0xF3, 0xF3, 0xF3), Frame = Solid(0xB2, 0xB2, 0xB2), Surface = Solid(0xFF, 0xFF, 0xFF), Divider = Solid(0xE3, 0xE3, 0xE3),
        Text = Solid(0x00, 0x00, 0x00), Link = Solid(0x00, 0x66, 0xCC), Secondary = Solid(0x6A, 0x6A, 0x6A),
        ChartBorder = Solid(0xBC, 0xBC, 0xBC), ChartTrack = Solid(0xE6, 0xE6, 0xE6),
        Area = Solid(0x06, 0xB0, 0x25), Band = Solid(0xA7, 0xE5, 0x91), Grid = Solid(0xCD, 0xEF, 0xD3), GridInBand = Solid(0x8E, 0xDD, 0x7B),
        PausedArea = Solid(0xB0, 0x98, 0x00), PausedBand = Solid(0xF1, 0xE9, 0x97), PausedGrid = Solid(0xEF, 0xEA, 0xCC), PausedGridInBand = Solid(0xEB, 0xE1, 0x83),
        SpeedLine = Solid(0x00, 0x00, 0x00), BarFill = Solid(0x0F, 0x7B, 0x0F), BarPaused = Solid(0x9D, 0x5D, 0x00),
        ToggleCircle = false, ClassicIcons = true
    };

    private static SolidColorBrush Solid(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// One transfer's tile, laid out as Windows' (<see cref="TransferLayout"/>): its heading, its percent with ⏸ / ▶ and ✕,
/// and either the speed graph with the name, time and items left (details shown) or Windows' progress bar (details hidden).
/// </summary>
internal sealed class TransferSection
{
    private readonly TransferStatusWindow _window;
    private readonly TransferPlaces _places;
    private readonly Grid _tile = new() { ClipToBounds = true };
    private readonly TextBlock _heading = Text(TransferLayout.BodyFontSize, trim: true);
    private readonly TextBlock _percent = Text(TransferLayout.SummaryFontSize, trim: true);
    private readonly Grid _graphHost = new() { Width = TransferLayout.GraphWidth, Height = TransferLayout.GraphHeight };
    private readonly TextBlock _speed = new() { FontSize = TransferLayout.BodyFontSize, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
    private readonly DetailLine _name = new(trim: true), _remaining = new(), _items = new();
    private readonly CheckBox? _openWhenDone;
    private TransferPalette _palette = TransferPalette.Light;
    private double _displayedProgress;
    private double _targetProgress;
    private bool _completedGlide;
    private TimeSpan? _completedHoldUntil;
    private bool _lastPaused;
    private bool _lastCounting;
    private double _lastSpeed;

    internal double DisplayProgress => _displayedProgress;
    internal bool CompletedGlide => _completedGlide;
    internal bool NeedsSmoothTick => _window.IsVisible && SystemParameters.ClientAreaAnimation
        && (Math.Abs(_displayedProgress - _targetProgress) > 0.0005 || _completedGlide);
    internal bool ReadyToRemove(TimeSpan now) => _completedGlide && _completedHoldUntil is { } until && now >= until;

    internal void MarkCompleted()
    {
        _completedGlide = true;
        _targetProgress = 1.0;
        if (!_window.IsVisible || !SystemParameters.ClientAreaAnimation) _displayedProgress = 1.0;
    }

    internal void StepAnimation(double dtSeconds, TimeSpan now)
    {
        if (_displayedProgress < _targetProgress)
        {
            var diff = _targetProgress - _displayedProgress;
            var ease = diff * (1.0 - Math.Exp(-12.0 * dtSeconds));
            var step = Math.Min(diff, Math.Clamp(Math.Max(ease, 0.25 * dtSeconds), 0, 3.2 * dtSeconds));
            _displayedProgress = Math.Min(_targetProgress, _displayedProgress + step);
            if (_targetProgress - _displayedProgress <= 0.0005) _displayedProgress = _targetProgress;
            ApplyVisualProgress();
        }
        if (_completedGlide && _displayedProgress >= 0.999)
        {
            if (_displayedProgress < 1.0)
            {
                _displayedProgress = 1.0;
                ApplyVisualProgress();
            }
            _completedHoldUntil ??= now + TimeSpan.FromMilliseconds(350);
        }
    }

    private void ApplyVisualProgress()
    {
        var shownPercent = Math.Floor(Math.Min(100.0, _displayedProgress * 100.0 + 1e-9));
        if (Job.State != TransferState.Waiting || _lastPaused)
        {
            _percent.Text = _lastPaused ? TransferStatusWindow.PausedText(shownPercent)
                : !_completedGlide && _lastCounting ? TransferStatusWindow.PreparingText(Job)
                : Loc.F("{0:0}% 完了", shownPercent);
        }
        Bar.Value = _displayedProgress;
        Bar.Paused = _lastPaused;
        Bar.InvalidateVisual();
        Graph.Update(History.Values, History.Progresses, _displayedProgress, _lastSpeed, _lastPaused);
    }

    public TransferSection(TransferStatusWindow window, TransferJob job, TransferPlaces places)
    {
        _window = window;
        Job = job;
        _places = places;
        PauseButton = IconButtonFor(TransferIconKind.Pause, Loc.T("操作を一時停止"), TogglePause);
        CancelButton = IconButtonFor(TransferIconKind.Cancel, Loc.T("操作を中止"), () => { Job.Cancel(); CancelButton!.IsEnabled = false; PauseButton.IsEnabled = false; });
        AutomationProperties.SetAutomationId(PauseButton, "TransferPause");
        AutomationProperties.SetAutomationId(CancelButton, "TransferCancel");

        _heading.Width = TransferLayout.ContentWidth;
        Place(_heading, TransferLayout.Left, TransferLayout.HeadingTop);
        _percent.MaxWidth = TransferLayout.PauseLeft - TransferLayout.Left - 8;
        Place(_percent, TransferLayout.Left, TransferLayout.SummaryTop);
        Place(PauseButton, TransferLayout.PauseLeft, TransferLayout.ButtonTop);
        Place(CancelButton, TransferLayout.CancelLeft, TransferLayout.ButtonTop);
        _graphHost.Children.Add(Graph);
        _graphHost.Children.Add(_speed);
        Place(_graphHost, TransferLayout.Left, TransferLayout.GraphTop);
        Bar.Width = TransferLayout.ContentWidth;
        Bar.Height = TransferLayout.BarHeight;
        Place(Bar, TransferLayout.Left, TransferLayout.BarTop);
        var row = 0;
        foreach (var line in new[] { _name, _remaining, _items })
        {
            line.Root.Width = TransferLayout.ContentWidth;
            Place(line.Root, TransferLayout.Left, TransferLayout.RowTop + row++ * TransferLayout.RowPitch);
        }
        if (job.HasOpenWhenDoneOption)
        {
            _openWhenDone = new CheckBox
            {
                Content = Loc.T("ダウンロード完了後に既定のアプリで開く"),
                FontSize = TransferLayout.BodyFontSize,
                MinHeight = 20,
                Height = 22,
                Padding = new Thickness(6, 0, 0, 0),
                IsChecked = job.OpenWhenDone,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_openWhenDone, "TransferOpenWhenDone");
            _openWhenDone.Checked += (_, _) => Job.OpenWhenDone = true;
            _openWhenDone.Unchecked += (_, _) => Job.OpenWhenDone = false;
            Place(_openWhenDone, TransferLayout.Left, TransferLayout.RowTop + 3 * TransferLayout.RowPitch + 6);
        }
        Root = new Border { Child = _tile };
        AutomationProperties.SetAutomationId(Root, "TransferSection");
    }

    public TransferJob Job { get; }
    public Border Root { get; }
    internal Button PauseButton { get; }
    internal Button CancelButton { get; }
    internal CheckBox? OpenWhenDoneCheckBox => _openWhenDone;
    internal SpeedGraph Graph { get; } = new();
    internal SlimBar Bar { get; } = new();
    internal SpeedHistory History { get; } = new();
    internal string Heading => _headingText;
    private string _headingText = "";
    internal string PercentText => _percent.Text;
    internal string SpeedText => _speed.Text;
    internal string NameLine => _name.Text;
    internal string RemainingLine => _remaining.Text;
    internal string ItemsLine => _items.Text;
    /// <summary>Whether the graph and the three lines show (details), or the bar.</summary>
    internal bool ShowsGraph => _graphHost.Visibility == Visibility.Visible;

    /// <summary>The tile's parts, for the layout tests.</summary>
    internal Grid Tile => _tile;
    internal TextBlock HeadingBlock => _heading;
    internal TextBlock PercentBlock => _percent;
    internal TextBlock SpeedBlock => _speed;
    internal FrameworkElement GraphHost => _graphHost;
    internal IReadOnlyList<DetailLine> Lines => [_name, _remaining, _items];

    private static TextBlock Text(double size, bool trim = false) => new()
    {
        FontSize = size, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        TextWrapping = TextWrapping.NoWrap, TextTrimming = trim ? TextTrimming.CharacterEllipsis : TextTrimming.None
    };

    /// <summary>Puts a part at its place in the tile (from the client area's left and the tile's top, as Windows' are).</summary>
    private void Place(FrameworkElement part, double left, double top)
    {
        part.HorizontalAlignment = HorizontalAlignment.Left;
        part.VerticalAlignment = VerticalAlignment.Top;
        part.Margin = new Thickness(left, top, 0, 0);
        _tile.Children.Add(part);
    }

    /// <summary>⏸ / ▶ or ✕: Windows' 18.67 × 18 button, its icon drawn as Windows' (<see cref="TransferIcon"/>).</summary>
    private static Button IconButtonFor(TransferIconKind kind, string tip, Action click)
    {
        var button = ModernChrome.IconButton("", tip, click, size: TransferLayout.ButtonWidth);
        button.Height = TransferLayout.ButtonHeight;
        button.Content = new TransferIcon { Kind = kind, Width = TransferLayout.ButtonWidth, Height = TransferLayout.ButtonHeight };
        return button;
    }

    private void TogglePause()
    {
        if (Job.IsPaused) Job.Resume();
        else Job.Pause();
        _window.Refresh();
    }

    /// <summary>The folder's name as the heading says it ("C:\Users\me\写真" is "写真"; a drive is its letter).</summary>
    internal static string PlaceName(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        if (trimmed.Length == 0) return path;
        var slash = trimmed.LastIndexOfAny(['\\', '/']);
        return slash < 0 ? trimmed : trimmed[(slash + 1)..];
    }

    /// <summary>
    /// The heading, worded as Windows 11's: "n 個の項目をコピー中: 元 から 先" ("移動中" for a move; without the count
    /// until it is known).
    /// </summary>
    internal static string HeadingFor(TransferJob job, TransferPlaces places) => string.Concat(HeadingParts(job, places).Select(part => part.Text));

    /// <summary>
    /// The heading in parts: the words, and the two folders' names (<c>Place</c>), which the window draws in the link
    /// colour as Windows 11's does.
    /// </summary>
    internal static IReadOnlyList<(string Text, bool Place)> HeadingParts(TransferJob job, TransferPlaces places)
    {
        // (the names are put in as markers first, so the words around them follow each language's order)
        const char sourceMark = (char)0xE000, targetMark = (char)0xE001;
        var source = sourceMark.ToString();
        var target = targetMark.ToString();
        var hasCount = job.Progress is { ItemsTotal: > 0 };
        var count = hasCount ? Count(job.Progress!.ItemsTotal) : "";
        var text = job.Kind switch
        {
            TransferKind.Delete => hasCount
                ? Loc.F("{0} 個の項目を削除中: {1}", count, source)
                : Loc.F("削除中: {0}", source),
            TransferKind.Download => hasCount
                ? Loc.F("{0} 個の項目をダウンロード中: {1} から {2}", count, source, target)
                : Loc.F("ダウンロード中: {0} から {1}", source, target),
            TransferKind.Move => hasCount
                ? Loc.F("{0} 個の項目を移動中: {1} から {2}", count, source, target)
                : Loc.F("移動中: {0} から {1}", source, target),
            _ => hasCount
                ? Loc.F("{0} 個の項目をコピー中: {1} から {2}", count, source, target)
                : Loc.F("コピー中: {0} から {1}", source, target)
        };
        var parts = new List<(string, bool)>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is not (sourceMark or targetMark)) continue;
            if (index > start) parts.Add((text[start..index], false));
            parts.Add((PlaceName(text[index] == sourceMark ? places.Source : places.Target), true));
            start = index + 1;
        }
        if (start < text.Length) parts.Add((text[start..], false));
        return parts;
    }

    /// <summary>A number of items as Windows writes it, grouped by the user's locale ("30,031").</summary>
    internal static string Count(long items) => items.ToString("N0", CultureInfo.CurrentCulture);

    public void ApplyTheme(TransferPalette palette)
    {
        _palette = palette;
        Root.BorderBrush = palette.Divider;
        _heading.Foreground = _percent.Foreground = _speed.Foreground = palette.Text;
        foreach (var line in Lines) line.Foreground = palette.Text;
        if (_openWhenDone is not null) _openWhenDone.Foreground = palette.Text;
        _headingText = "";
        SetHeading();
        foreach (var button in new[] { PauseButton, CancelButton })
        {
            button.Foreground = palette.Text;
            var icon = (TransferIcon)button.Content;
            icon.Fill = palette.Text;
            icon.Classic = palette.ClassicIcons;
        }
        Graph.Palette = palette;
        Bar.Palette = palette;
        Graph.InvalidateVisual();
        Bar.InvalidateVisual();
    }

    /// <summary>The heading's words, with the folders' names in the link colour (drawn again only when it changed).</summary>
    private void SetHeading()
    {
        var parts = HeadingParts(Job, _places);
        var text = string.Concat(parts.Select(part => part.Text));
        if (text == _headingText) return;
        _headingText = text;
        _heading.Inlines.Clear();
        foreach (var (words, place) in parts)
        {
            var run = new System.Windows.Documents.Run(words);
            if (place) run.Foreground = _palette.Link;
            _heading.Inlines.Add(run);
        }
        AutomationProperties.SetName(_heading, text);
    }

    /// <summary>Reads the job again (<paramref name="now"/> on the window's clock: a speed is kept a few times a second).</summary>
    public void Refresh(TimeSpan now, bool detailed)
    {
        var figures = TransferProgressFigures.Of(Job);
        var progress = Job.Progress;
        var paused = Job.IsPaused;
        var smooth = _window.IsVisible && SystemParameters.ClientAreaAnimation;
        var target = _completedGlide ? 1.0 : Math.Clamp(figures.Percent / 100.0, 0, 1);
        if (target <= 0 && !_completedGlide)
        {
            _targetProgress = 0;
            _displayedProgress = 0;
        }
        else
        {
            _targetProgress = Math.Max(target, _displayedProgress);
            if (!smooth) _displayedProgress = target;
        }
        var percent = smooth
            ? Math.Floor(Math.Min(100.0, _displayedProgress * 100.0 + 1e-9))
            : Math.Floor(figures.Percent);
        if (!paused && Job.State == TransferState.Running && progress is not null && (progress.BytesPerSecond > 0 || progress.Remaining is not null || History.Values.Count > 0))
            History.Sample(now, progress.BytesPerSecond, figures.Percent / 100);

        SetHeading();
        _heading.ToolTip = Job.Kind == TransferKind.Delete ? _places.Source : $"{_places.Source}\n→ {_places.Target}";
        _percent.Text = Job.State == TransferState.Waiting && !paused ? Job.StateText
            : paused ? TransferStatusWindow.PausedText(percent)
            : !_completedGlide && figures.Counting ? TransferStatusWindow.PreparingText(Job)
            : Loc.F("{0:0}% 完了", percent);

        var icon = (TransferIcon)PauseButton.Content;
        icon.Kind = paused ? TransferIconKind.Resume : TransferIconKind.Pause;
        PauseButton.ToolTip = paused ? Loc.T("操作を再開") : Loc.T("操作を一時停止");
        AutomationProperties.SetName(PauseButton, (string)PauseButton.ToolTip);
        PauseButton.IsEnabled = Job.IsActive && !Job.Token.IsCancellationRequested;
        CancelButton.IsEnabled = Job.IsActive && !Job.Token.IsCancellationRequested;

        // (Windows' tile: the graph and the three lines with the details, the bar in the graph's place without them)
        var extraHeight = _openWhenDone is not null ? TransferLayout.OptionRowHeight : 0;
        _tile.Height = (detailed ? TransferLayout.TileHeightDetailed : TransferLayout.TileHeightCompact) + extraHeight;
        Bar.Visibility = detailed ? Visibility.Collapsed : Visibility.Visible;
        _graphHost.Visibility = detailed ? Visibility.Visible : Visibility.Collapsed;
        foreach (var line in Lines) line.Root.Visibility = _graphHost.Visibility;
        if (_openWhenDone is not null)
        {
            _openWhenDone.Content = Loc.T("ダウンロード完了後に既定のアプリで開く");
            if (_openWhenDone.IsChecked != Job.OpenWhenDone) _openWhenDone.IsChecked = Job.OpenWhenDone;
            _openWhenDone.Margin = new Thickness(TransferLayout.Left,
                detailed ? TransferLayout.RowTop + 3 * TransferLayout.RowPitch + 6 : TransferLayout.BarTop + TransferLayout.BarHeight + 8, 0, 0);
            _openWhenDone.IsEnabled = Job.IsActive && !Job.Token.IsCancellationRequested;
        }

        var speed = !paused && Job.State == TransferState.Running && progress is { BytesPerSecond: > 0 } ? progress.BytesPerSecond : 0;
        _lastPaused = paused;
        _lastCounting = figures.Counting;
        _lastSpeed = speed;
        Bar.Value = _displayedProgress;
        Bar.Paused = paused;
        Bar.InvalidateVisual();
        Graph.Update(History.Values, History.Progresses, _displayedProgress, speed, paused);
        // (the speed's words over its line, as Windows': none while paused or before a speed is known)
        _speed.Text = Graph.SpeedLineY is { } && progress is not null ? Loc.F("速度: {0}", TransferActivity.FormatSpeed(progress.BytesPerSecond)) : "";
        _speed.Visibility = _speed.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Graph.SpeedLineY is { } lineY) _speed.Margin = new Thickness(0, Math.Max(0, lineY - TransferLayout.SpeedTextAboveLine), TransferLayout.SpeedTextRight, 0);

        var (first, second) = (DetailLine.Mark(0), DetailLine.Mark(1));
        _name.Set(Loc.F("名前: {0}", figures.CurrentFile is { Length: > 0 } file ? System.IO.Path.GetFileName(file) : "—"), Loc.F("名前: {0}", first));
        _name.Value.ToolTip = figures.CurrentFile;
        _remaining.Set(Loc.F("残り時間: {0}", TransferEstimate.FormatRemaining(progress?.Remaining)), Loc.F("残り時間: {0}", first));
        if (progress is { BytesTotal: > 0 } || progress is null)
            _items.Set(Loc.F("残りの項目: {0} ({1})", Count(progress?.ItemsLeft ?? 0), FileSizes.Short(progress?.BytesLeft ?? 0)), Loc.F("残りの項目: {0} ({1})", first, second));
        else _items.Set(Loc.F("残りの項目: {0}", Count(progress.ItemsLeft)), Loc.F("残りの項目: {0}", first));
    }
}

/// <summary>
/// One of the three lines under the graph, as Windows lays it: the label ("名前:") and, 5 DIP after it, the value (the
/// name trimmed at the tile's right). <see cref="Text"/> is the whole line as the language words it.
/// </summary>
internal sealed class DetailLine
{
    public DetailLine(bool trim = false)
    {
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Value.Margin = new Thickness(TransferLayout.LabelGap, 0, 0, 0);
        Value.TextTrimming = trim ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        Grid.SetColumn(Value, 1);
        Root.Children.Add(Label);
        Root.Children.Add(Value);
    }

    public Grid Root { get; } = new();
    public TextBlock Label { get; } = new() { FontSize = TransferLayout.BodyFontSize, TextWrapping = TextWrapping.NoWrap };
    public TextBlock Value { get; } = new() { FontSize = TransferLayout.BodyFontSize, TextWrapping = TextWrapping.NoWrap };
    public string Text { get; private set; } = "";

    public Brush Foreground
    {
        set => Label.Foreground = Value.Foreground = value;
    }

    /// <summary>The marker put in a line's <paramref name="index"/>th place, to find where its value starts (<see cref="Set"/>).</summary>
    public static string Mark(int index) => ((char)(0xE000 + index)).ToString();

    /// <summary>
    /// The line <paramref name="text"/>, and the same line with <see cref="Mark"/>s in its places (<paramref name="marked"/>):
    /// the words before its first value are the label; a language that puts the value first keeps the whole line as the label.
    /// </summary>
    public void Set(string text, string marked)
    {
        Text = text;
        var first = marked.IndexOf((char)0xE000);
        var label = first > 0 ? marked[..first] : "";
        if (label.TrimEnd().Length > 0 && Text.StartsWith(label, StringComparison.Ordinal))
        {
            Label.Text = label.TrimEnd();
            Value.Text = Text[label.Length..];
        }
        else
        {
            Label.Text = Text;
            Value.Text = "";
        }
    }
}

/// <summary>
/// The speeds of the whole transfer, each with how far the transfer was then (the graph's points: Windows' graph runs
/// along the part done, not along the time), a few a second at most. Past <see cref="Capacity"/> points every other one
/// is dropped, so a long transfer keeps its whole line.
/// </summary>
internal sealed class SpeedHistory
{
    /// <summary>The most points kept.</summary>
    public const int Capacity = 600;

    /// <summary>The least time between two speeds kept (the window reads the jobs every 250 ms).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

    private readonly List<double> _values = [];
    private readonly List<double> _progresses = [];
    private TimeSpan? _last;

    /// <summary>The speeds kept (bytes a second), oldest first.</summary>
    public IReadOnlyList<double> Values => _values;

    /// <summary>How far the transfer was (0 to 1) at each speed: never going back (NaN for a speed kept without it).</summary>
    public IReadOnlyList<double> Progresses => _progresses;

    /// <summary>The highest speed kept (0 when none).</summary>
    public double Peak => _values.Count == 0 ? 0 : _values.Max();

    /// <summary>
    /// Keeps <paramref name="bytesPerSecond"/> measured at <paramref name="at"/>, the transfer being <paramref name="progress"/>
    /// (0 to 1) done; false (not kept) when the last speed is less than <see cref="Interval"/> old.
    /// </summary>
    public bool Sample(TimeSpan at, double bytesPerSecond, double progress)
    {
        if (_last is { } last && at - last < Interval) return false;
        _last = at;
        var done = double.IsNaN(progress) ? double.NaN : Math.Clamp(double.IsFinite(progress) ? progress : 0, 0, 1);
        // (the progress never goes back: a speed is kept where the last known one was, at least)
        if (!double.IsNaN(done)) done = Math.Max(done, _progresses.LastOrDefault(double.IsFinite, 0));
        _values.Add(double.IsFinite(bytesPerSecond) ? Math.Max(0, bytesPerSecond) : 0);
        _progresses.Add(done);
        if (_values.Count > Capacity)
        {
            // (every other point goes, the first and the last stay)
            for (var index = _values.Count - 2; index >= 1; index -= 2)
            {
                _values.RemoveAt(index);
                _progresses.RemoveAt(index);
            }
        }
        return true;
    }

    /// <summary>
    /// Keeps a speed whose progress is not known (the graph spreads such speeds evenly along the part done: the store's
    /// and the specification's pictures draw a while of speeds this way).
    /// </summary>
    public bool Sample(TimeSpan at, double bytesPerSecond) => Sample(at, bytesPerSecond, double.NaN);
}

/// <summary>
/// The speed graph of Windows 11's copy window, drawn as Windows draws it: a one-pixel frame and the pixel inside it, a
/// 10 × 6 grid of hairlines, the part done as a band from the left (over the grid), the speeds along the part done as a
/// filled area, and the current speed as a one-pixel line across with its words above it (<see cref="SpeedLineY"/>;
/// neither while paused). The speeds' scale is twice the highest, so the line stays in the lower half, as Windows'.
/// </summary>
internal sealed class SpeedGraph : FrameworkElement
{
    private IReadOnlyList<double> _samples = [];
    private IReadOnlyList<double> _progresses = [];

    public TransferPalette Palette { get; set; } = TransferPalette.Light;
    public double Progress { get; private set; }
    public bool Paused { get; private set; }
    public double Speed { get; private set; }
    public IReadOnlyList<double> Samples => _samples;

    /// <summary>Where the current speed's line is (DIP from the graph's top), null when none is drawn.</summary>
    public double? SpeedLineY { get; private set; }

    public void Update(IReadOnlyList<double> samples, IReadOnlyList<double> progresses, double progress, double speed, bool paused)
    {
        _samples = samples.ToArray();
        _progresses = progresses.ToArray();
        Progress = Math.Clamp(progress, 0, 1);
        Paused = paused;
        Speed = double.IsFinite(speed) ? Math.Max(0, speed) : 0;
        var inner = Inner(ActualWidth > 0 ? ActualWidth : TransferLayout.GraphWidth, ActualHeight > 0 ? ActualHeight : TransferLayout.GraphHeight, TransferLayout.Hairline(this));
        SpeedLineY = !paused && Speed > 0 ? LineY(Speed, Top(_samples, Speed), inner) : null;
        InvalidateVisual();
    }

    /// <summary>
    /// The top of the speeds' scale: twice the peak speed (the current one included). Once at least 20 samples are kept,
    /// uses the 95th percentile of history so brief outlier spikes clip at the top edge instead of crushing the curve.
    /// </summary>
    internal static double Top(IReadOnlyList<double> samples, double current = 0)
    {
        double baseline;
        if (samples.Count == 0) baseline = 0;
        else if (samples.Count < 20) baseline = samples.Max();
        else
        {
            var sorted = samples.ToArray();
            Array.Sort(sorted);
            baseline = sorted[(int)Math.Floor((sorted.Length - 1) * 0.95)];
        }
        var peak = Math.Max(current, baseline);
        return !(peak > 0) ? 1 : 2 * peak;
    }

    /// <summary>Inside the frame and the pixel inside it (<paramref name="pixel"/>: one pixel of the screen, in DIP).</summary>
    internal static Rect Inner(double width, double height, double pixel) =>
        new(2 * pixel, 2 * pixel, Math.Max(0, width - 4 * pixel), Math.Max(0, height - 4 * pixel));

    private static double LineY(double speed, double top, Rect inner) => inner.Bottom - Math.Min(1, speed / top) * inner.Height;

    /// <summary>
    /// The points of the speeds' line in <paramref name="inner"/>: each speed at how far the transfer was then (0 at the
    /// left, 1 at the right), on a scale of <see cref="Top"/>. When a speed's progress is not known, the speeds are
    /// spread evenly from the left to <paramref name="progress"/> (the part done).
    /// </summary>
    internal static Point[] Points(IReadOnlyList<double> samples, IReadOnlyList<double> progresses, Rect inner, double progress, double current = 0)
    {
        var count = Math.Min(samples.Count, progresses.Count);
        if (count == 0 || inner.Width <= 0 || inner.Height <= 0) return [];
        var top = Top(samples, current);
        var spread = progresses.Take(count).Any(double.IsNaN);
        var points = new Point[count];
        for (var index = 0; index < count; index++)
        {
            var at = spread ? (count == 1 ? 0 : progress * index / (count - 1)) : progresses[index];
            points[index] = new Point(inner.Left + Math.Clamp(at, 0, 1) * inner.Width, LineY(samples[index], top, inner));
        }
        return points;
    }

    protected override void OnRender(DrawingContext context)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var pixel = TransferLayout.Hairline(this);
        double Snap(double value) => Math.Round(value / pixel) * pixel;
        // The frame: one pixel of the border's colour, one of the track's inside it.
        Outline(context, Palette.ChartBorder, new Rect(0, 0, width, height), pixel);
        // (never a negative size: at less than two pixels across, the outer frame alone, U-1)
        Outline(context, Palette.ChartTrack, new Rect(pixel, pixel, Math.Max(0, width - 2 * pixel), Math.Max(0, height - 2 * pixel)), pixel);
        var inner = Inner(width, height, pixel);
        var grid = Paused ? Palette.PausedGrid : Palette.Grid;
        var gridInBand = Paused ? Palette.PausedGridInBand : Palette.GridInBand;
        var bandRight = Snap(inner.Left + Progress * inner.Width);
        // The grid, then the part done over it (its own grid's colour there), then the speeds' area over both.
        DrawGrid(context, grid, inner, inner.Left, inner.Right, pixel, Snap);
        if (bandRight > inner.Left)
        {
            context.DrawRectangle(Paused ? Palette.PausedBand : Palette.Band, null, new Rect(inner.Left, inner.Top, bandRight - inner.Left, inner.Height));
            DrawGrid(context, gridInBand, inner, inner.Left, bandRight, pixel, Snap);
        }
        var points = Points(_samples, _progresses, inner, Progress, Speed);
        if (points.Length > 0 && bandRight > inner.Left)
        {
            var area = new StreamGeometry();
            using (var draw = area.Open())
            {
                draw.BeginFigure(new Point(inner.Left, inner.Bottom), isFilled: true, isClosed: true);
                draw.LineTo(new Point(inner.Left, points[0].Y), isStroked: false, isSmoothJoin: false);
                foreach (var point in points)
                    draw.LineTo(new Point(Math.Min(point.X, bandRight), point.Y), isStroked: false, isSmoothJoin: false);
                draw.LineTo(new Point(bandRight, points[^1].Y), isStroked: false, isSmoothJoin: false);
                draw.LineTo(new Point(bandRight, inner.Bottom), isStroked: false, isSmoothJoin: false);
            }
            area.Freeze();
            context.PushClip(new RectangleGeometry(inner));
            context.DrawGeometry(Paused ? Palette.PausedArea : Palette.Area, null, area);
            context.Pop();
        }
        if (SpeedLineY is not null)
        {
            var y = Snap(LineY(Speed, Top(_samples, Speed), inner));
            context.DrawRectangle(Palette.SpeedLine, null, new Rect(inner.Left, Math.Min(y, inner.Bottom - pixel), inner.Width, pixel));
        }
    }

    /// <summary>The grid's hairlines between <paramref name="from"/> and <paramref name="to"/> (10 columns, 6 rows across the inside).</summary>
    private static void DrawGrid(DrawingContext context, Brush brush, Rect inner, double from, double to, double pixel, Func<double, double> snap)
    {
        for (var column = 1; column < TransferLayout.GridColumns; column++)
        {
            var x = snap(inner.Left + inner.Width * column / TransferLayout.GridColumns);
            if (x >= from && x < to) context.DrawRectangle(brush, null, new Rect(x, inner.Top, pixel, inner.Height));
        }
        for (var row = 1; row < TransferLayout.GridRows; row++)
        {
            var y = snap(inner.Top + inner.Height * row / TransferLayout.GridRows);
            context.DrawRectangle(brush, null, new Rect(from, y, to - from, pixel));
        }
    }

    /// <summary>A rectangle's outline, <paramref name="pixel"/> thick, inside <paramref name="box"/>.</summary>
    internal static void Outline(DrawingContext context, Brush brush, Rect box, double pixel)
    {
        if (box.Width <= 0 || box.Height <= 0) return;
        context.DrawRectangle(brush, null, new Rect(box.Left, box.Top, box.Width, pixel));
        context.DrawRectangle(brush, null, new Rect(box.Left, box.Bottom - pixel, box.Width, pixel));
        context.DrawRectangle(brush, null, new Rect(box.Left, box.Top, pixel, box.Height));
        context.DrawRectangle(brush, null, new Rect(box.Right - pixel, box.Top, pixel, box.Height));
    }
}

/// <summary>
/// Windows' progress bar (details hidden): a one-pixel frame, the track inside it, the part done from the left (Windows'
/// accent blue in dark mode, its green in light mode; yellow / brown while paused), square cornered.
/// </summary>
internal sealed class SlimBar : FrameworkElement
{
    public TransferPalette Palette { get; set; } = TransferPalette.Light;
    public double Value { get; set; }
    public bool Paused { get; set; }

    protected override void OnRender(DrawingContext context)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var pixel = TransferLayout.Hairline(this);
        var inside = new Rect(pixel, pixel, Math.Max(0, width - 2 * pixel), Math.Max(0, height - 2 * pixel));
        context.DrawRectangle(Palette.ChartTrack, null, inside);
        SpeedGraph.Outline(context, Palette.ChartBorder, new Rect(0, 0, width, height), pixel);
        var done = Math.Round(inside.Width * Math.Clamp(Value, 0, 1) / pixel) * pixel;
        if (done > 0) context.DrawRectangle(Paused ? Palette.BarPaused : Palette.BarFill, null, new Rect(inside.Left, inside.Top, done, inside.Height));
    }
}

/// <summary>⏸, ▶ or ✕ of a tile.</summary>
internal enum TransferIconKind { Pause, Resume, Cancel }

/// <summary>
/// ⏸ / ▶ / ✕ as Windows 11's window draws them, centred in the button: in dark mode Segoe Fluent Icons' (rounded bars
/// 8 × 8.33 DIP, a rounded triangle, a thin ✕ 6.67 DIP wide); in light mode Windows' classic ones (two square bars 2 × 8
/// DIP 3.33 apart, a sharp triangle 7.67 × 8, a heavy ✕ 8 × 8).
/// </summary>
internal sealed class TransferIcon : FrameworkElement
{
    private TransferIconKind _kind;
    private bool _classic;
    private Brush _fill = Brushes.White;

    public TransferIconKind Kind
    {
        get => _kind;
        set { if (_kind != value) { _kind = value; InvalidateVisual(); } }
    }

    public bool Classic
    {
        get => _classic;
        set { if (_classic != value) { _classic = value; InvalidateVisual(); } }
    }

    public Brush Fill
    {
        get => _fill;
        set { _fill = value; InvalidateVisual(); }
    }

    /// <summary>The Segoe Fluent Icons glyph of a kind (the dark look's): PauseSolid, PlaySolid, Cancel.</summary>
    internal static string FluentGlyph(TransferIconKind kind) => kind switch
    {
        TransferIconKind.Pause => "\uE62E",
        TransferIconKind.Resume => "\uF5B0",
        _ => "\uE711"
    };

    /// <summary>The glyph's size in Segoe Fluent Icons (its ink as wide as Windows').</summary>
    private static double FluentSize(TransferIconKind kind) => kind switch { TransferIconKind.Pause => 9, TransferIconKind.Resume => 28.0 / 3, _ => 9.5 };

    protected override void OnRender(DrawingContext context)
    {
        var shape = Shape(_kind, _classic, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (shape.IsEmpty()) return;
        var bounds = shape.Bounds;
        // (▶ sits a third of a DIP right of the middle, as Windows' does: a triangle looks centred so)
        var nudge = _kind == TransferIconKind.Resume ? 1.0 / 3 : 0;
        context.PushTransform(new TranslateTransform(ActualWidth / 2 - (bounds.Left + bounds.Width / 2) + nudge, ActualHeight / 2 - (bounds.Top + bounds.Height / 2)));
        context.DrawGeometry(_fill, null, shape);
        context.Pop();
    }

    /// <summary>
    /// The icon's shape (its ink, which <see cref="OnRender"/> centres). The dark look's glyph comes from the icon font; a
    /// PC whose fonts lack it (no Segoe Fluent Icons nor its fallback) gets the classic shape rather than a blank button (U-4).
    /// </summary>
    internal static Geometry Shape(TransferIconKind kind, bool classic, double pixelsPerDip)
    {
        if (!classic)
        {
            var text = new FormattedText(FluentGlyph(kind), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(CryptDriveWindow.IconFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), FluentSize(kind), Brushes.Black, pixelsPerDip);
            var glyph = text.BuildGeometry(new Point(0, 0));
            if (!glyph.IsEmpty()) return glyph;
        }
        switch (kind)
        {
            case TransferIconKind.Pause:
                return new GeometryGroup { Children = { new RectangleGeometry(new Rect(0, 0, 2, 8)), new RectangleGeometry(new Rect(16.0 / 3, 0, 2, 8)) } };
            case TransferIconKind.Resume:
                var triangle = new StreamGeometry();
                using (var draw = triangle.Open())
                {
                    draw.BeginFigure(new Point(0, 0), isFilled: true, isClosed: true);
                    draw.LineTo(new Point(23.0 / 3, 4), isStroked: false, isSmoothJoin: false);
                    draw.LineTo(new Point(0, 8), isStroked: false, isSmoothJoin: false);
                }
                return triangle;
            default:
                // (two strokes 1.53 DIP thick, cut square, their ink 8 × 8)
                const double thickness = 1.53;
                var pen = new Pen(Brushes.Black, thickness) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat };
                var inset = thickness / (2 * Math.Sqrt(2));
                // (Nonzero: where the strokes cross is filled, not cut out)
                var cross = new GeometryGroup
                {
                    FillRule = FillRule.Nonzero,
                    Children =
                    {
                        new LineGeometry(new Point(inset, inset), new Point(8 - inset, 8 - inset)).GetWidenedPathGeometry(pen),
                        new LineGeometry(new Point(8 - inset, inset), new Point(inset, 8 - inset)).GetWidenedPathGeometry(pen)
                    }
                };
                return cross;
        }
    }
}
