using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CryptDrive.Upload;

/// <summary>
/// Small Windows 11 style dialogs used by CryptDrive's windows. The button that acts says what it does, as a verb
/// ("ロックする", "登録を解除する", "削除する"), and the other one answers it shortly: "しない" (or "やめる" where nothing
/// would be done anyway). Never a bare "はい" / "いいえ", "OK" or "キャンセル": what happens is read off the button.
/// </summary>
internal static partial class Dialogs
{
    /// <summary>The button that does not do it, beside the one whose verb says what would be done ("ロックする" / "しない").</summary>
    public static string Back => Loc.T("しない");

    /// <summary>The button that leaves a dialog whose main button is no verb of its own ("次へ", "続ける").</summary>
    public static string Stop => Loc.T("やめる");

    /// <summary>For the tests: candidate top-level windows checked by <see cref="ResolveOwner"/> when <see cref="Application.Current"/> is null.</summary>
    [ThreadStatic] internal static IReadOnlyList<Window>? CandidateOwnersForTesting;

    private static bool IsUsableOwner(Window? candidate) =>
        candidate is { IsVisible: true } && new System.Windows.Interop.WindowInteropHelper(candidate).Handle != IntPtr.Zero;

    /// <summary>
    /// Picks a usable visible owner so a modal dialog is never stranded behind a visible app window in Z-order:
    /// uses <paramref name="requested"/> when visible with a valid handle; otherwise falls back to an active/visible
    /// window on the current thread (preferring unminimized active → <see cref="Windows.TransferStatusWindow"/> →
    /// <see cref="CryptDriveWindow"/> → any visible window). Returns null only when no visible window exists.
    /// </summary>
    internal static Window? ResolveOwner(Window? requested, IEnumerable<Window>? candidates = null)
    {
        if (IsUsableOwner(requested)) return requested;
        var windows = candidates ?? CandidateOwnersForTesting ?? Application.Current?.Windows.OfType<Window>();
        if (windows is null) return null;
        Window? active = null, transfer = null, main = null, unminimized = null, anyVisible = null;
        foreach (var candidate in windows)
        {
            if (candidate is null || !candidate.CheckAccess() || !IsUsableOwner(candidate)) continue;
            anyVisible ??= candidate;
            if (candidate.WindowState == WindowState.Minimized) continue;
            unminimized ??= candidate;
            if (candidate.IsActive) active ??= candidate;
            if (candidate is Windows.TransferStatusWindow) transfer ??= candidate;
            else if (candidate is CryptDriveWindow) main ??= candidate;
        }
        return active ?? transfer ?? main ?? unminimized ?? anyVisible;
    }

    internal static Window Create(Window? owner, string title, double width)
    {
        var explorer = IsExplorerWindow(owner);
        var ownerTheme = owner?.ThemeMode ?? ThemeMode.None;
        // (a window not shown yet, hidden, or closed meanwhile cannot own a modal dialog: fall back to a visible app
        // window so the dialog never opens behind CryptDriveWindow in Z-order; if all windows are hidden, show a taskbar
        // button so an ownerless modal dialog is always reachable)
        owner = ResolveOwner(owner);
        var centerOnOwner = owner is not null && owner.WindowState != WindowState.Minimized;
        var window = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = !centerOnOwner,
            WindowStartupLocation = centerOnOwner ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            // (asked from CryptDrive's explorer: the explorer's icon, as its window has; otherwise CryptDrive's settings'.
            // Only these two icons are ever shown)
            Icon = explorer ? CryptDriveWindow.ExplorerIconImage : CryptDriveWindow.AppIconImage
        };
        if (ShowForTesting is null && Application.Current is not null
            && owner is { IsVisible: true } && !CryptDriveWindow.IsCurrentProcessInForeground())
            window.ShowActivated = false;
        if (Application.Current is null && ownerTheme != ThemeMode.None) window.ThemeMode = ownerTheme;
        if (explorer) WindowIdentity.Use(window, WindowIdentity.Explorer);
        if (centerOnOwner)
        {
            var centering = false;
            var userMoved = false;
            void Center()
            {
                centering = true;
                try { ModernChrome.CenterOnOwner(window); }
                finally { centering = false; }
            }
            window.SourceInitialized += (_, _) => Center();
            RoutedEventHandler? onLoaded = null;
            onLoaded = (_, _) =>
            {
                window.Loaded -= onLoaded;
                Center();
            };
            window.Loaded += onLoaded;
            window.LocationChanged += (_, _) =>
            {
                if (!centering && window.IsLoaded) userMoved = true;
            };
            window.SizeChanged += (_, e) =>
            {
                if (e.HeightChanged && window.IsLoaded && !userMoved) Center();
            };
        }
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        return window;
    }

    /// <summary>
    /// Whether <paramref name="owner"/> is CryptDrive's explorer (or a window of its own, with its icon): a dialog it
    /// opens takes the explorer's icon, as Windows' own dialogs take their program's.
    /// </summary>
    internal static bool IsExplorerWindow(Window? owner) => owner is not null
        && (owner.GetType().Name == "VaultExplorerWindow"
            || CryptDriveWindow.ExplorerIconImage is { } icon && ReferenceEquals(owner.Icon, icon));

    /// <summary>The icon of the strip at the top of <paramref name="window"/>: the explorer's for a window of the explorer's, otherwise CryptDrive's.</summary>
    internal static ImageSource? StripIcon(Window window) =>
        CryptDriveWindow.ExplorerIconImage is { } explorer && (ReferenceEquals(window.Icon, explorer) || IsExplorerWindow(window.Owner))
            ? explorer
            : CryptDriveWindow.AppIconImage;

    internal static TextBlock Heading(string text) => new() { Text = text, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap };

    internal static TextBlock Body(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16), Opacity = 0.85 };

    internal static Button Action(string text, bool accent = false, string? glyph = null, FrameworkElement? resourceHost = null)
    {
        object content = text;
        if (glyph is not null)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = glyph, FontFamily = CryptDriveWindow.IconFont, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            content = panel;
        }
        var button = new Button { Content = content, MinWidth = 110, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
        if (glyph is not null) System.Windows.Automation.AutomationProperties.SetName(button, text);
        if (accent && (resourceHost?.TryFindResource("AccentButtonStyle") ?? Application.Current?.TryFindResource("AccentButtonStyle")) is Style style)
            button.Style = style;
        return button;
    }

    internal static Border Footer(params Button[] buttons) => Footer(null, buttons);

    /// <summary>The buttons at the bottom right, with <paramref name="aside"/> (a link) at the bottom left.</summary>
    internal static Border Footer(UIElement? aside, params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var button in buttons) panel.Children.Add(button);
        var row = new DockPanel { LastChildFill = true };
        if (aside is not null)
        {
            DockPanel.SetDock(aside, Dock.Left);
            row.Children.Add(aside);
        }
        row.Children.Add(panel);
        var footer = new Border { Child = row, Padding = new Thickness(24, 16, 24, 20) };
        footer.SetResourceReference(Border.BackgroundProperty, "LayerFillColorAltBrush");
        return footer;
    }

    /// <summary>A link-like button (accent text, no box) for a way off the dialog's main road ("回復キーを使う").</summary>
    internal static Button Link(string text, double? maxWidth = 220, Thickness? margin = null)
    {
        // (one short line: "回復キーを使う"; a longer translation that does not fit beside the buttons goes on to a
        // second line instead of losing its end: German's "Wiederherstellungsschlüssel verwenden" read "…verw…")
        var label = new TextBlock
        {
            Text = text,
            TextWrapping = maxWidth.HasValue ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = text
        };
        if (maxWidth.HasValue) label.MaxWidth = maxWidth.Value;
        label.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        var template = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        template.VisualTree = presenter;
        var link = new Button { Content = label, Template = template, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, Margin = margin ?? new Thickness(0, 0, 16, 0) };
        link.MouseEnter += (_, _) => label.TextDecorations = TextDecorations.Underline;
        link.MouseLeave += (_, _) => label.TextDecorations = null;
        return link;
    }

    internal static StackPanel Content(Window window, UIElement footer)
    {
        var body = new StackPanel { Margin = new Thickness(24, 8, 24, 8) };
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);
        window.Content = Frame(window, root);
        return body;
    }

    /// <summary>
    /// Every window of CryptDrive's own is headless, as CryptDriveWindow and its explorer are (<see cref="ModernChrome"/>):
    /// no OS title bar, Windows 11's rounded corners and its dark or light frame, and a slim strip of its own at the top
    /// that drags the window (CryptDrive's icon and name, quietly, so it never repeats the dialog's heading) with the
    /// caption buttons on the right: × only for a dialog (omitted when <paramref name="closeButton"/> is false, e.g. a
    /// non-cancelable progress dialog), minimize and maximize too for a window that can be resized.
    /// × closes as Esc does, so a dialog that refuses to close while its work runs (Closing canceled) refuses × too.
    /// </summary>
    internal static Grid Frame(Window window, UIElement content, bool closeButton = true)
    {
        var resizable = window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ModernChrome.CaptionHeight) });
        root.RowDefinitions.Add(new RowDefinition());
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var explorer = IsExplorerWindow(window.Owner);
        if (explorer && CryptDriveWindow.ExplorerIconImage is { } explorerIcon && !ReferenceEquals(window.Icon, explorerIcon))
        {
            window.Icon = explorerIcon;
            WindowIdentity.Use(window, WindowIdentity.Explorer);
        }
        strip.Children.Add(new Image { Source = StripIcon(window), Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        strip.Children.Add(new TextBlock { Text = AppBrand.Name, FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
        root.Children.Add(strip);
        var captions = ModernChrome.CaptionButtons(window, minimize: resizable, maximize: resizable, close: closeButton);
        System.Windows.Automation.AutomationProperties.SetAutomationId(captions, "DialogCaptionButtons");
        root.Children.Add(captions);
        if (content is FrameworkElement element) element.Margin = new Thickness(0);
        Grid.SetRow(content, 1);
        root.Children.Add(content);
        // (every dialog stays inside the work area of its monitor, also one opened over a window half off the screen)
        ModernChrome.Apply(window, root, resizable: resizable, keepOnScreen: true);
        return root;
    }

    internal const double ProgressDialogWidth = 480;

    /// <summary>
    /// Runs <paramref name="work"/> while showing a unified CryptDrive modal progress dialog (width 480 DIP,
    /// standard <see cref="Heading"/>, elevated Fluent status card with spinner, and no close caption button).
    /// Closing via Esc or Alt+F4 is canceled until <paramref name="work"/> completes.
    /// </summary>
    internal static async Task<T> RunProgressAsync<T>(
        Window? owner,
        string heading,
        string detail,
        string subtext,
        string automationId,
        Func<Task<T>> work)
    {
        var window = Create(owner, heading, ProgressDialogWidth);
        System.Windows.Automation.AutomationProperties.SetAutomationId(window, automationId);
        var done = false;
        window.Closing += (_, e) => { if (!done) e.Cancel = true; };

        var body = new StackPanel { Margin = new Thickness(24, 4, 24, 22) };
        body.Children.Add(Heading(heading));

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 14)
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        System.Windows.Automation.AutomationProperties.SetAutomationId(card, "ProgressStatusCard");

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var spinner = CryptDriveWindow.Spinner(20);
        spinner.Margin = new Thickness(0, 0, 14, 0);
        spinner.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(spinner);

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrEmpty(subtext))
        {
            texts.Children.Add(new TextBlock
            {
                Text = subtext,
                FontSize = 12,
                Opacity = 0.75,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
        }
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);
        card.Child = row;
        body.Children.Add(card);

        var host = new Grid();
        host.Children.Add(body);
        window.Content = Frame(window, host, closeButton: false);

        if (ShowForTesting is { } testShow)
        {
            testShow(window);
            try { return await work(); }
            finally { done = true; window.Close(); }
        }

        T? result = default;
        Exception? error = null;
        var started = false;
        window.Loaded += async (_, _) =>
        {
            if (started) return;
            started = true;
            try { result = await work(); }
            catch (Exception ex) { error = ex; }
            finally { done = true; window.Close(); }
        };
        window.ShowDialog();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return result!;
    }

    /// <summary>
    /// The main button of <see cref="AskName"/> that waits for a valid name to be typed: hidden (and unable to take Enter)
    /// until it can be pressed, then shown at once. A blue button that cannot be pressed reads as one to press. It turns on
    /// as the first valid character is typed, in the same keystroke.
    /// </summary>
    internal static void ShowWhenReady(Button button, bool ready)
    {
        button.IsEnabled = ready;
        button.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Whether a secret dialog's inputs are filled in enough for its button: the first one (a recovery key without the
    /// spaces around it), and the second as well when it asks twice (<paramref name="again"/> not null). Whether the two
    /// match is said when the button is pressed.
    /// </summary>
    internal static bool SecretTyped(string first, string? again, bool trim) =>
        (trim ? first.Trim() : first).Length > 0 && (again is null || again.Length > 0);

    /// <summary>Returns the entered name, or null when canceled. <paramref name="action"/> says what the button does ("変更する").</summary>
    /// <param name="validate">Says what is wrong with a name as typed (in red, the dialog staying open), or null when it can be used.</param>
    /// <param name="apply">Does the work with the name while the dialog stays open (its button turning, <paramref name="applying"/>):
    /// the error it returns is said in the dialog, null closes it.</param>
    public static string? AskName(Window? owner, string title, string label, string initial, bool selectStem, string? action = null, string? cancelText = null,
        Func<string, string?>? validate = null, Func<string, Task<string?>>? apply = null, string? applying = null)
    {
        var window = Create(owner, title, 440);
        var ok = Action(action ?? Loc.T("決定する"), accent: true, resourceHost: window);
        var cancel = Action(cancelText ?? Back, resourceHost: window);
        cancel.Margin = new Thickness(0);
        cancel.IsCancel = true;
        var body = Content(window, Footer(aside: cancel, ok));
        body.Children.Add(Heading(title));
        body.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 0, 0, 8) };
        body.Children.Add(box);
        var problem = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        body.Children.Add(problem);
        // The button shows only for a name that can be used (what is wrong with one being typed is said under it at once).
        string? Wrong(string typed) => typed.Length == 0 ? null : validate?.Invoke(typed);
        void Follow()
        {
            var typed = box.Text.Trim();
            var wrong = Wrong(typed);
            ShowWhenReady(ok, typed.Length > 0 && wrong is null);
            problem.Text = wrong ?? "";
            problem.Visibility = wrong is null ? Visibility.Collapsed : Visibility.Visible;
        }
        ShowWhenReady(ok, box.Text.Trim().Length > 0 && Wrong(box.Text.Trim()) is null);
        box.TextChanged += (_, _) => Follow();
        string? result = null;
        ok.IsDefault = true;
        var actionContent = ok.Content;
        var working = false;
        void Say(string error)
        {
            problem.Text = error;
            problem.Visibility = Visibility.Visible;
            box.Focus();
            box.SelectAll();
        }
        ok.Click += async (_, _) =>
        {
            if (working) return;
            var typed = box.Text.Trim();
            if (validate?.Invoke(typed) is { } wrong) { Say(wrong); return; }
            if (apply is not null)
            {
                working = true;
                box.IsEnabled = cancel.IsEnabled = false;
                ok.IsHitTestVisible = ok.Focusable = false;
                ok.Content = BusyContent(applying ?? Loc.T("変更中…"));
                string? error;
                try { error = await apply(typed); }
                catch (Exception failure) { error = failure.Message; }
                working = false;
                box.IsEnabled = cancel.IsEnabled = true;
                ok.IsHitTestVisible = ok.Focusable = true;
                ok.Content = actionContent;
                if (error is not null) { Say(error); return; }
            }
            result = typed;
            window.Close();
        };
        window.Closing += (_, e) => { if (working) e.Cancel = true; };
        cancel.Click += (_, _) => window.Close();
        window.Loaded += (_, _) =>
        {
            box.Focus();
            var stem = selectStem ? System.IO.Path.GetFileNameWithoutExtension(initial).Length : initial.Length;
            box.Select(0, stem);
        };
        Show(window);
        return result;
    }

    /// <summary>Explorer-like "Replace or skip files" choice; null when canceled. <paramref name="copy"/>: items copied inside a vault.</summary>
    public static ExistingFilePolicy? AskConflict(Window? owner, IReadOnlyList<string> names, string destinationName, bool upload, bool copy = false, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return null;
        var window = Create(owner, upload ? Loc.T("ファイルのアップロード") : copy ? Loc.T("ファイルのコピー") : Loc.T("ファイルの移動"), 520);
        var cancel = Action(Stop, resourceHost: window);
        cancel.Margin = new Thickness(0);
        cancel.IsCancel = true;
        var body = Content(window, Footer(aside: cancel));
        body.Children.Add(Heading(names.Count == 1
            ? Loc.F("「{0}」にはすでに「{1}」という名前の項目があります", destinationName, names[0])
            : Loc.F("「{0}」にはすでに同じ名前の項目が {1} 個あります", destinationName, names.Count)));
        if (names.Count > 1) body.Children.Add(Body(string.Join(Loc.T("、"), names.Take(5)) + (names.Count > 5 ? Loc.T(" ほか") : "")));
        ExistingFilePolicy? result = null;
        void Choice(string glyph, string text, string detail, ExistingFilePolicy policy)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock { Text = glyph, FontFamily = CryptDriveWindow.IconFont, FontSize = 18, Margin = new Thickness(0, 2, 14, 0), VerticalAlignment = VerticalAlignment.Top });
            var texts = new StackPanel();
            texts.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold });
            texts.Children.Add(new TextBlock { Text = detail, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, MaxWidth = 390 });
            content.Children.Add(texts);
            var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8) };
            button.Click += (_, _) => { result = policy; window.Close(); };
            body.Children.Add(button);
        }
        Choice("", Loc.T("ファイルを置き換える"), upload ? Loc.T("同じ名前のファイルを新しい内容で上書きします。フォルダーは中身を統合します。") : Loc.T("同じ名前のファイルを置き換えます。"), ExistingFilePolicy.Overwrite);
        Choice("", Loc.T("ファイルをスキップする"), Loc.F("同じ名前のファイルはそのままにします。{0}", (upload ? Loc.T("切り取った元ファイルは削除しません。") : "")), ExistingFilePolicy.Skip);
        Choice("", Loc.T("両方のファイルを残す"), upload ? Loc.T("新しいファイル名に番号を付けて保存します。") : copy ? Loc.T("コピーするファイル名に番号を付けます。") : Loc.T("移動するファイル名に番号を付けます。"), ExistingFilePolicy.KeepBoth);
        cancel.Click += (_, _) => window.Close();
        using var cancelReg = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(() =>
            {
                if (window.Dispatcher.HasShutdownStarted) return;
                window.Dispatcher.BeginInvoke(() =>
                {
                    try { window.Close(); }
                    catch (InvalidOperationException) { }
                });
            })
            : default;
        if (cancellationToken.IsCancellationRequested) return null;
        Show(window);
        return cancellationToken.IsCancellationRequested ? null : result;
    }

    /// <param name="action">What the main button does, as a verb ("ロックする").</param>
    /// <param name="cancelText">What the other button says; "しない" when null.</param>
    /// <param name="cancelFirst">For an action that is hard to undo (removing, quitting): the other button has the focus and Enter.</param>
    /// <param name="visual">A picture of what happens (shown under the message), read before the words.</param>
    /// <param name="width">The dialog's width, when its picture needs more room than the usual one.</param>
    public static bool Confirm(Window? owner, string title, string message, string action, bool cancelFirst = false, string? cancelText = null, UIElement? visual = null, double? width = null, string? actionGlyph = null, bool cancelAtLeft = true)
    {
        var window = Create(owner, title, width ?? (visual is null ? 460 : 560));
        var ok = Action(action, accent: true, glyph: actionGlyph, resourceHost: window);
        System.Windows.Automation.AutomationProperties.SetAutomationId(ok, "ConfirmOkButton");
        var cancel = Action(cancelText ?? Back, resourceHost: window);
        cancel.IsCancel = true;
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "ConfirmCancelButton");
        if (cancelAtLeft) cancel.Margin = new Thickness(0);
        var body = Content(window, cancelAtLeft ? Footer(aside: cancel, ok) : Footer(cancel, ok));
        body.Children.Add(Heading(title));
        if (visual is FrameworkElement picture)
        {
            picture.Margin = new Thickness(0, 0, 0, 14);
            body.Children.Add(picture);
        }
        body.Children.Add(Body(message));
        var result = false;
        if (cancelFirst)
        {
            cancel.IsDefault = true;
            window.Loaded += (_, _) => cancel.Focus();
        }
        else ok.IsDefault = true;
        ok.Click += (_, _) => { result = true; window.Close(); };
        cancel.Click += (_, _) => window.Close();
        Show(window);
        return result;
    }

    /// <summary>
    /// <see cref="Confirm"/> with a "次回から表示しない" check box (unchecked initially). Returns whether the user confirmed
    /// and whether the skip box was checked (always false when canceled).
    /// </summary>
    public static (bool Confirmed, bool SkipNextTime) ConfirmSkippable(Window? owner, string title, string message, string skipLabel, string action, bool cancelFirst = true, string? cancelText = null)
    {
        var window = Create(owner, title, 480);
        var ok = Action(action, accent: true, resourceHost: window);
        System.Windows.Automation.AutomationProperties.SetAutomationId(ok, "ConfirmOkButton");
        var cancel = Action(cancelText ?? Back, resourceHost: window);
        cancel.Margin = new Thickness(0);
        cancel.IsCancel = true;
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "ConfirmCancelButton");
        var body = Content(window, Footer(aside: cancel, ok));
        body.Children.Add(Heading(title));
        var text = Body(message);
        text.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(text);
        var skip = new CheckBox
        {
            Content = new TextBlock { Text = skipLabel, TextWrapping = TextWrapping.Wrap },
            IsChecked = false,
            Margin = new Thickness(0, 0, 0, 16)
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(skip, "DontShowAgainCheckBox");
        body.Children.Add(skip);
        var confirmed = false;
        if (cancelFirst)
        {
            cancel.IsDefault = true;
            window.Loaded += (_, _) => cancel.Focus();
        }
        else ok.IsDefault = true;
        ok.Click += (_, _) => { confirmed = true; window.Close(); };
        cancel.Click += (_, _) => window.Close();
        Show(window);
        return (confirmed, confirmed && skip.IsChecked == true);
    }

    /// <summary>
    /// <see cref="Confirm"/> with a check box under the message, unchecked at first (a further step the user may add,
    /// such as also deleting the key of automatic unlocking). Under the box, <paramref name="note"/> says what happens
    /// with the box as it is now, and follows it when it is ticked. Null when canceled, otherwise whether it was checked.
    /// </summary>
    public static bool? ConfirmWithCheck(Window? owner, string title, string message, string option, Func<bool, string> note, string action, string? cancelText = null, bool cancelFirst = false)
    {
        var window = Create(owner, title, 520);
        var ok = Action(action, accent: true, resourceHost: window);
        System.Windows.Automation.AutomationProperties.SetAutomationId(ok, "ConfirmOkButton");
        var cancel = Action(cancelText ?? Back, resourceHost: window);
        cancel.Margin = new Thickness(0);
        cancel.IsCancel = true;
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "ConfirmCancelButton");
        var body = Content(window, Footer(aside: cancel, ok));
        body.Children.Add(Heading(title));
        var text = Body(message);
        text.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(text);
        var check = new CheckBox { Content = new TextBlock { Text = option, TextWrapping = TextWrapping.Wrap }, IsChecked = false, Margin = new Thickness(0, 0, 0, 6) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(check, "ConfirmOption");
        body.Children.Add(check);
        var (area, said) = SteadyNote([note(false), note(true)], () => new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Opacity = 0.8 });
        said.Text = note(false);
        area.Margin = new Thickness(28, 0, 0, 16);
        System.Windows.Automation.AutomationProperties.SetAutomationId(said, "ConfirmOptionNote");
        body.Children.Add(area);
        check.Checked += (_, _) => said.Text = note(true);
        check.Unchecked += (_, _) => said.Text = note(false);
        bool? result = null;
        if (cancelFirst)
        {
            cancel.IsDefault = true;
            window.Loaded += (_, _) => cancel.Focus();
        }
        else ok.IsDefault = true;
        ok.Click += (_, _) => { result = check.IsChecked == true; window.Close(); };
        cancel.Click += (_, _) => window.Close();
        Show(window);
        return result;
    }

    /// <summary>
    /// Words that change with a check box or a switch, in room kept for the longest of them: every text is laid out once,
    /// hidden (<see cref="Visibility.Hidden"/>, so it takes its room; not hit, not focused), in the same cell as the one
    /// shown (<c>Said</c>). The dialog opens as tall as the longest needs, in every language and scale, and checking
    /// or unchecking never changes its size.
    /// </summary>
    internal static (Grid Area, TextBlock Said) SteadyNote(IReadOnlyList<string> texts, Func<TextBlock> make)
    {
        var area = new Grid();
        foreach (var text in texts)
        {
            var sizer = make();
            sizer.Text = text;
            sizer.Visibility = Visibility.Hidden;
            sizer.IsHitTestVisible = false;
            sizer.Focusable = false;
            area.Children.Add(sizer);
        }
        var said = make();
        area.Children.Add(said);
        return (area, said);
    }

    /// <summary>The tests' stand-in for showing a dialog modally (null in the app: <see cref="Window.ShowDialog"/>); the dialog's thread's own.</summary>
    [ThreadStatic] internal static Action<Window>? ShowForTesting;

    internal static void Show(Window window)
    {
        if (ShowForTesting is { } show) show(window);
        else window.ShowDialog();
    }

    /// <summary>
    /// The last guard before something that cannot be undone here (deleting a vault), as GitHub asks before deleting a
    /// repository: <paramref name="phrase"/> has to be typed by hand (pasting, by keys, menu or dropping, is refused), and
    /// <paramref name="action"/> stays visible as a disabled standard gray button until what is typed is exactly the phrase,
    /// turning enabled and accented only on an exact match. The work (<paramref name="apply"/>) runs with the dialog open
    /// (showing a unified progress popup when <paramref name="progressHeading"/> is provided, otherwise turning the button
    /// with <paramref name="applying"/>); an error it returns or throws is said in red inside the dialog. True when it was done.
    /// </summary>
    public static bool ConfirmTyped(
        Window? owner,
        string title,
        string message,
        string phrase,
        string action,
        Func<Task<string?>> apply,
        string applying,
        string? progressHeading = null,
        string? progressDetail = null,
        string? progressSubtext = null,
        string? progressAutomationId = null)
    {
        var window = Create(owner, title, 520);
        var ok = Action(action, accent: true, resourceHost: window);
        System.Windows.Automation.AutomationProperties.SetAutomationId(ok, "ConfirmOkButton");
        var cancel = Action(Back, resourceHost: window);
        cancel.Margin = new Thickness(0);
        cancel.IsCancel = true;
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "ConfirmCancelButton");
        var body = Content(window, Footer(aside: cancel, ok));
        body.Children.Add(Heading(title));
        body.Children.Add(Body(message));
        var ask = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        ask.Inlines.Add(new System.Windows.Documents.Run(Loc.T("確認のため、次の文字を入力してください：")));
        ask.Inlines.Add(new System.Windows.Documents.Run(" " + phrase) { FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.SemiBold });
        body.Children.Add(ask);
        var box = TypedOnlyBox();
        box.Margin = new Thickness(0, 0, 0, 4);
        System.Windows.Automation.AutomationProperties.SetName(box, phrase);
        System.Windows.Automation.AutomationProperties.SetAutomationId(box, "ConfirmPhrase");
        body.Children.Add(box);
        body.Children.Add(new TextBlock { Text = Loc.T("コピー＆ペーストはできません。直接入力してください。"), TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 8) });
        var problem = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        body.Children.Add(problem);
        var done = false;
        var working = false;
        void UpdateOk()
        {
            var ready = !working && box.Text == phrase;
            CryptDriveWindow.ConfigureEnabled(ok, ready, null);
            CryptDriveWindow.AccentWhenReady(ok, ready);
        }
        // Always visible: disabled gray until the exact words are typed (no spaces around them, exact case), then enabled accent.
        UpdateOk();
        box.TextChanged += (_, _) =>
        {
            UpdateOk();
            problem.Visibility = Visibility.Collapsed;
        };
        ok.IsDefault = true;
        var actionContent = ok.Content;
        ok.Click += async (_, _) =>
        {
            if (working || box.Text != phrase) return;
            working = true;
            box.IsEnabled = cancel.IsEnabled = false;
            if (progressHeading is not null)
            {
                UpdateOk();
            }
            else
            {
                ok.IsHitTestVisible = ok.Focusable = false;
                ok.Content = BusyContent(applying);
            }
            string? error;
            try
            {
                error = progressHeading is not null
                    ? await RunProgressAsync(
                        window,
                        progressHeading,
                        progressDetail ?? applying,
                        progressSubtext ?? "",
                        progressAutomationId ?? "ProgressDialog",
                        apply)
                    : await apply();
            }
            catch (Exception failure) { error = failure.Message; }
            working = false;
            box.IsEnabled = cancel.IsEnabled = true;
            ok.IsHitTestVisible = ok.Focusable = true;
            ok.Content = actionContent;
            UpdateOk();
            if (error is not null)
            {
                problem.Text = error;
                problem.Visibility = Visibility.Visible;
                return;
            }
            done = true;
            window.Close();
        };
        window.Closing += (_, e) => { if (working) e.Cancel = true; };
        cancel.Click += (_, _) => window.Close();
        window.Loaded += (_, _) => box.Focus();
        Show(window);
        return done;
    }

    /// <summary>
    /// A text box that takes only what is typed on the keyboard: pasting (Ctrl+V, Shift+Insert, the right-click menu,
    /// the Paste command) and dropping text are refused.
    /// </summary>
    internal static TextBox TypedOnlyBox()
    {
        var box = new TextBox { AllowDrop = false, ContextMenu = null };
        DataObject.AddPastingHandler(box, (_, e) => e.CancelCommand());
        box.PreviewKeyDown += (_, e) =>
        {
            var modifiers = Keyboard.Modifiers;
            if (e.Key == Key.V && (modifiers & ModifierKeys.Control) != 0 || e.Key == Key.Insert && (modifiers & ModifierKeys.Shift) != 0) e.Handled = true;
        };
        box.CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (_, e) => e.Handled = true, (_, e) => { e.CanExecute = false; e.Handled = true; }));
        // (no menu with "Paste" on a right click)
        box.ContextMenuOpening += (_, e) => e.Handled = true;
        box.PreviewDragOver += (_, e) => { e.Effects = DragDropEffects.None; e.Handled = true; };
        box.PreviewDrop += (_, e) => e.Handled = true;
        return box;
    }

    /// <summary>
    /// A small window of settings (a vault's): its heading and <paramref name="body"/> to fill (again whenever what it
    /// shows changes), and a confirm/close button at the bottom right. Not shown yet: the caller shows it (ShowDialog).
    /// </summary>
    internal static Window Panel(Window? owner, string title, double width, out Grid body, out TextBlock heading,
        string? buttonText = null, Func<Task<bool>>? onConfirmAsync = null, string? buttonAutomationId = null)
    {
        var window = Create(owner, title, width);
        var close = Action(buttonText ?? Loc.T("閉じる"), accent: true);
        if (buttonAutomationId is not null)
            System.Windows.Automation.AutomationProperties.SetAutomationId(close, buttonAutomationId);
        close.IsDefault = true;
        Button? cancelClose = null;
        if (onConfirmAsync is null)
        {
            close.Click += (_, _) => window.Close();
        }
        else
        {
            var confirming = false;
            cancelClose = Action(Loc.T("閉じる"), accent: false);
            cancelClose.Margin = new Thickness(0);
            System.Windows.Automation.AutomationProperties.SetAutomationId(cancelClose, "PanelCloseButton");
            cancelClose.Click += (_, _) => { if (!confirming) window.Close(); };
            window.Closing += (_, e) => { if (confirming) e.Cancel = true; };
            close.Click += async (_, _) =>
            {
                if (confirming) return;
                confirming = true;
                close.IsEnabled = false;
                cancelClose.IsEnabled = false;
                var shouldClose = false;
                try
                {
                    shouldClose = await onConfirmAsync();
                }
                catch (Exception error)
                {
                    Message(window, Loc.T("設定できませんでした"), error.Message);
                }
                finally
                {
                    if (window.Dispatcher.CheckAccess())
                    {
                        confirming = false;
                        close.IsEnabled = true;
                        cancelClose.IsEnabled = true;
                        if (shouldClose) window.Close();
                    }
                    else
                    {
                        await window.Dispatcher.InvokeAsync(() =>
                        {
                            confirming = false;
                            close.IsEnabled = true;
                            cancelClose.IsEnabled = true;
                            if (shouldClose) window.Close();
                        });
                    }
                }
            };
        }
        var footer = cancelClose is not null ? Footer((UIElement)cancelClose, close) : Footer(close);
        footer.Padding = new Thickness(24, 12, 24, 14);
        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var content = new Grid { Margin = new Thickness(24, 4, 24, 14) };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        heading = Heading(title);
        content.Children.Add(heading);
        body = new Grid();
        Grid.SetRow(body, 1);
        content.Children.Add(body);
        root.Children.Add(content);
        window.Content = Frame(window, root);
        return window;
    }

    public static void Message(Window? owner, string title, string message, string? buttonText = null)
    {
        var window = Create(owner, title, 460);
        var ok = Action(buttonText ?? Loc.T("閉じる"), accent: true);
        System.Windows.Automation.AutomationProperties.SetAutomationId(ok, "MessageDialogOkButton");
        var body = Content(window, Footer(ok));
        body.Children.Add(Heading(title));
        body.Children.Add(Body(message));
        ok.IsDefault = true;
        ok.Click += (_, _) => window.Close();
        Show(window);
    }

    /// <summary>
    /// Whether <see cref="Choose"/> stacks its choices as full-width buttons in the dialog instead of a row in the footer:
    /// three or more of them, or labels too long to sit side by side (another language's, or a vault's name), never clip.
    /// </summary>
    internal static bool StacksChoices(IReadOnlyList<string> options) =>
        options.Count >= 3 || options.Sum(option => option.Length) > 24 || options.Any(option => option.Length > 14);

    /// <summary>Asks the user to pick one of <paramref name="options"/>; returns its index, or -1 when canceled (<paramref name="cancelText"/>, "しない" when null).</summary>
    public static int Choose(Window? owner, string title, string message, IReadOnlyList<string> options, string? cancelText = null)
    {
        var window = Create(owner, title, 500);
        var stacked = StacksChoices(options);
        var buttons = options.Select((text, index) => Action(text, accent: index == 0, resourceHost: window)).ToList();
        var cancel = Action(cancelText ?? Back, resourceHost: window);
        cancel.Margin = new Thickness(0);
        cancel.IsCancel = true;
        var body = Content(window, stacked ? Footer(aside: cancel) : Footer(aside: cancel, [.. buttons.AsEnumerable().Reverse()]));
        body.Children.Add(Heading(title));
        body.Children.Add(Body(message));
        if (stacked)
            foreach (var button in buttons)
            {
                // One under another, as wide as the dialog, the label wrapping when it is long.
                button.Content = new TextBlock { Text = (string)button.Content, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.MinWidth = 0;
                button.Margin = new Thickness(0, 0, 0, 8);
                body.Children.Add(button);
            }
        var result = -1;
        for (var index = 0; index < buttons.Count; index++)
        {
            var chosen = index;
            buttons[index].Click += (_, _) => { result = chosen; window.Close(); };
        }
        cancel.Click += (_, _) => window.Close();
        Show(window);
        return result;
    }

    /// <summary>
    /// Asks for a password (hidden) or a recovery key (visible); null when canceled. <paramref name="confirm"/> asks twice.
    /// <paramref name="advice"/> gives a hint shown under the input while it is typed (it never stops the input).
    /// </summary>
    public static string? AskSecret(Window? owner, string title, string text, string label, string action, bool hidden = true, bool confirm = false,
        Func<string, string?>? advice = null, Func<string, Task<string?>>? verify = null, string? verifying = null, string? windowTitle = null, string? automationId = null,
        string? cancelText = null) =>
        AskSecretWithOption(owner, title, text, label, action, null, hidden: hidden, confirm: confirm, advice: advice,
            verify: verify is null ? null : (secret, _) => verify(secret), verifying: verifying, windowTitle: windowTitle, automationId: automationId, cancelText: cancelText)?.Secret;

    /// <summary>
    /// What an accent button says while its work is under way: the turning ring in the button's own text colour, and a
    /// short word ("解錠中…") that fits in the button with room to spare.
    /// </summary>
    internal static StackPanel BusyContent(string text)
    {
        var busy = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var ring = CryptDriveWindow.Spinner(14, "TextOnAccentFillColorPrimaryBrush");
        ring.Margin = new Thickness(0, 0, 8, 0);
        ring.VerticalAlignment = VerticalAlignment.Center;
        busy.Children.Add(ring);
        busy.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return busy;
    }

    /// <summary>
    /// <see cref="AskSecret"/> with a check box under the input (<paramref name="optionLabel"/>, checked as
    /// <paramref name="optionDefault"/>; none when null), and a quieter line under it (<paramref name="optionCaption"/>):
    /// the secret and whether the box was checked, or null when canceled.
    /// With <paramref name="verify"/>, the dialog stays open while what was typed is checked (and used: unlocking the vault,
    /// changing its password): the inputs are greyed out and the button turns (<paramref name="verifying"/>); the error it
    /// returns is said in the dialog in red, what was typed kept and selected so a typo is fixed at once; null closes the
    /// dialog, the work done already, so the window behind shows the result the moment it closes.
    /// <paramref name="windowTitle"/> is the window's own title ("CryptDrive - vault", which password managers match);
    /// <paramref name="automationId"/> names the input for them and screen readers.
    /// </summary>
    /// <param name="alternative">A link at the bottom left ("回復キーを使う"): pressing it closes the dialog
    /// (the result is null) and runs its action.</param>
    public static (string Secret, bool OptionChecked)? AskSecretWithOption(Window? owner, string title, string text, string label, string action,
        string? optionLabel, bool optionDefault = false, bool hidden = true, bool confirm = false, Func<string, string?>? advice = null, string? optionCaption = null,
        Func<string, bool, Task<string?>>? verify = null, string? verifying = null, string? windowTitle = null, string? automationId = null,
        (string Text, Action Click)? alternative = null, string? cancelText = null)
    {
        var window = Create(owner, windowTitle ?? title, 520);
        var ok = Action(action, accent: true, resourceHost: window);
        var cancel = Action(cancelText ?? Back, resourceHost: window);
        cancel.IsCancel = true;
        var other = alternative is { } alt ? Link(alt.Text) : null;
        if (other is null) cancel.Margin = new Thickness(0);
        var body = Content(window, other is null ? Footer(aside: cancel, ok) : Footer((UIElement)other, cancel, ok));
        body.Children.Add(Heading(title));
        body.Children.Add(Body(text));
        static TextBlock Label(string text) => new() { Text = text, Margin = new Thickness(0, 0, 0, 4), FontWeight = FontWeights.SemiBold };
        // A password with the eye button that shows what was typed; a recovery key in plain sight.
        FrameworkElement NewInput(string name, string id)
        {
            if (hidden)
            {
                var box = new SecretBox { Margin = new Thickness(0, 0, 0, confirm ? 4 : 12) };
                box.SetAutomationName(name, id);
                return box;
            }
            // (a recovery key: its groups of four wrap over a few lines; undo disabled so secret is not kept in WPF undo stack, C-08)
            var plain = new TextBox { Margin = new Thickness(0, 0, 0, 12), FontFamily = new FontFamily("Consolas"), CharacterCasing = CharacterCasing.Upper, TextWrapping = TextWrapping.Wrap, AcceptsReturn = false, MinHeight = 64, VerticalContentAlignment = VerticalAlignment.Top, IsUndoEnabled = false };
            System.Windows.Automation.AutomationProperties.SetName(plain, name);
            System.Windows.Automation.AutomationProperties.SetAutomationId(plain, id);
            // (what is typed here opens the vault: copied out only with the marks of a secret, never dragged out, run-5-neon #3)
            ProtectSecretText(plain);
            return plain;
        }
        static string Value(FrameworkElement input) => input is SecretBox box ? box.Password : ((TextBox)input).Text;
        // (the caret at the end of what was typed: typing goes on where it left off)
        static void Focus(FrameworkElement input)
        {
            if (input is SecretBox box) { box.FocusInput(); return; }
            input.Focus();
            if (input is TextBox text) text.CaretIndex = text.Text.Length;
        }
        static void SelectAll(FrameworkElement input) { if (input is SecretBox box) box.SelectAll(); else ((TextBox)input).SelectAll(); }
        var matchGreenBrush = (Brush)new BrushConverter().ConvertFromString("#16A34A")!;
        matchGreenBrush.Freeze();
        var enforceNewPasswordPolicy = confirm && hidden;
        StackPanel? lengthStatusRow = null;
        TextBlock? lengthStatusText = null;
        StackPanel? matchStatusRow = null;
        TextBlock? matchStatusIcon = null;
        TextBlock? matchStatusText = null;

        body.Children.Add(Label(label));
        var id = automationId ?? (hidden ? "VaultPassword" : "VaultRecoveryKey");
        var input = NewInput(label, id);
        body.Children.Add(input);
        if (enforceNewPasswordPolicy)
        {
            lengthStatusRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Hidden
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(lengthStatusRow, "SecretLengthStatus");
            lengthStatusRow.Children.Add(new TextBlock
            {
                Text = "\u200B",
                FontSize = 12,
                Width = 0,
                VerticalAlignment = VerticalAlignment.Center
            });
            lengthStatusRow.Children.Add(new TextBlock
            {
                Text = "\uE711",
                FontFamily = CryptDriveWindow.IconFont,
                FontSize = 11,
                Foreground = Brushes.IndianRed,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            lengthStatusText = new TextBlock
            {
                FontSize = 12,
                Foreground = Brushes.IndianRed,
                VerticalAlignment = VerticalAlignment.Center
            };
            lengthStatusRow.Children.Add(lengthStatusText);
            body.Children.Add(lengthStatusRow);
        }
        FrameworkElement? again = null;
        if (confirm)
        {
            body.Children.Add(Label(Loc.T("もう一度入力")));
            body.Children.Add(again = NewInput(Loc.T("もう一度入力"), id + "Confirm"));
            if (enforceNewPasswordPolicy)
            {
                matchStatusRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 0, 0, 6),
                    Visibility = Visibility.Hidden
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(matchStatusRow, "SecretMatchStatus");
                matchStatusRow.Children.Add(new TextBlock
                {
                    Text = "\u200B",
                    FontSize = 12,
                    Width = 0,
                    VerticalAlignment = VerticalAlignment.Center
                });
                matchStatusIcon = new TextBlock
                {
                    FontFamily = CryptDriveWindow.IconFont,
                    FontSize = 11,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                matchStatusText = new TextBlock
                {
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                matchStatusRow.Children.Add(matchStatusIcon);
                matchStatusRow.Children.Add(matchStatusText);
                body.Children.Add(matchStatusRow);
            }
        }
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        if (!enforceNewPasswordPolicy)
        {
            body.Children.Add(hint);
            if (advice is not null && input is SecretBox typed)
                typed.PasswordChanged += () =>
                {
                    var said = advice(typed.Password);
                    hint.Text = said ?? "";
                    hint.Visibility = said is null ? Visibility.Collapsed : Visibility.Visible;
                };
        }
        var problem = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        body.Children.Add(problem);
        // (what was said wrong goes once something else is typed; the primary button stays visible at the far right so
        // adjacent buttons never shift sideways when typing starts)
        void Typed()
        {
            problem.Visibility = Visibility.Collapsed;
            var first = Value(input);
            var second = again is null ? null : Value(again);
            if (enforceNewPasswordPolicy)
            {
                var lengthMsg = CryptDriveWindow.PasswordAdvice(first);
                lengthStatusText!.Text = lengthMsg ?? "";
                lengthStatusRow!.Visibility = lengthMsg is null ? Visibility.Hidden : Visibility.Visible;
                if (string.IsNullOrEmpty(second))
                {
                    matchStatusRow!.Visibility = Visibility.Hidden;
                }
                else
                {
                    var matched = second == first;
                    var brush = matched ? matchGreenBrush : Brushes.IndianRed;
                    matchStatusIcon!.Text = matched ? "\uE73E" : "\uE711";
                    matchStatusIcon.Foreground = brush;
                    matchStatusText!.Text = matched ? Loc.T("パスワードが一致しました！") : Loc.T("パスワードが一致しません");
                    matchStatusText.Foreground = brush;
                    matchStatusRow!.Visibility = Visibility.Visible;
                }
            }
            var ready = enforceNewPasswordPolicy
                ? first.Length >= 12 && second == first
                : SecretTyped(first, second, trim: !hidden);
            ok.Visibility = Visibility.Visible;
            ok.IsEnabled = ready;
            CryptDriveWindow.AccentWhenReady(ok, ready);
        }
        ok.Visibility = Visibility.Visible;
        ok.IsEnabled = false;
        CryptDriveWindow.AccentWhenReady(ok, false);
        foreach (var box in new[] { input, again })
        {
            if (box is SecretBox secretBox) secretBox.PasswordChanged += Typed;
            else if (box is TextBox textBox) textBox.TextChanged += (_, _) => Typed();
        }
        CheckBox? option = null;
        if (optionLabel is not null)
        {
            option = new CheckBox { Content = new TextBlock { Text = optionLabel, TextWrapping = TextWrapping.Wrap }, IsChecked = optionDefault, Margin = new Thickness(0, 4, 0, optionCaption is null ? 8 : 2) };
            body.Children.Add(option);
            // Checked or unchecked with the mouse, the keyboard's focus goes straight back to the password, so it is typed
            // on (or Enter pressed) without reaching for the mouse again. With the keyboard (Tab, then Space) it stays on
            // the box, where the keyboard put it.
            option.Click += (_, _) =>
            {
                if (InputManager.Current.MostRecentInputDevice is MouseDevice or StylusDevice or TouchDevice) Focus(input);
            };
            // (under the box's words, where its check mark leaves off)
            if (optionCaption is not null)
                body.Children.Add(new TextBlock { Text = optionCaption, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7, Margin = new Thickness(28, 0, 0, 8) });
        }
        (string, bool)? result = null;
        ok.IsDefault = true;
        var actionContent = ok.Content;
        var checking = false;
        void SetChecking(bool on)
        {
            checking = on;
            foreach (var control in new UIElement?[] { input, again, option, cancel }) if (control is not null) control.IsEnabled = !on;
            // The button itself is not greyed out: it keeps its accent colour with the ring turning on it in its words'
            // colour, clearly at work (a second click goes nowhere meanwhile).
            ok.IsHitTestVisible = !on;
            ok.Focusable = !on;
            if (!on) { ok.Content = actionContent; return; }
            ok.Content = BusyContent(verifying ?? Loc.T("確認中…"));
        }
        void ClearInputs()
        {
            foreach (var control in new[] { input, again })
            {
                if (control is SecretBox box) box.Clear();
                else if (control is TextBox textBox) textBox.Clear();
            }
        }
        ok.Click += async (_, _) =>
        {
            if (checking) return;
            // A password is taken as typed (spaces too, as in Cryptomator); a recovery key without the spaces around it.
            if ((hidden ? Value(input) : Value(input).Trim()).Length == 0) { Focus(input); return; }
            if (enforceNewPasswordPolicy && Value(input).Length < 12)
            {
                problem.Text = Loc.F("最低 {0} 文字にしてください", 12);
                problem.Visibility = Visibility.Visible;
                Focus(input);
                return;
            }
            if (again is not null && Value(again) != Value(input))
            {
                problem.Text = Loc.T("パスワードが一致しません");
                problem.Visibility = Visibility.Visible;
                Focus(again);
                return;
            }
            var secret = Value(input);
            var isChecked = option?.IsChecked == true;
            if (verify is not null)
            {
                SetChecking(true);
                string? error;
                try { error = await verify(secret, isChecked); }
                catch (Exception failure) { error = failure.Message; }
                SetChecking(false);
                if (error is not null)
                {
                    // Said here, the dialog still open: what was typed is selected, to be typed over at once.
                    problem.Text = error;
                    problem.Visibility = Visibility.Visible;
                    Focus(input);
                    SelectAll(input);
                    return;
                }
            }
            result = (secret, isChecked);
            ClearInputs();
            window.Close();
        };
        // (not closed while it is being checked: the work would go on unseen)
        window.Closing += (_, e) => { if (checking) e.Cancel = true; };
        // (closed without "OK": what was typed goes too)
        window.Closed += (_, _) => ClearInputs();
        cancel.Click += (_, _) => window.Close();
        var alternativeChosen = false;
        if (other is not null) other.Click += (_, _) => { if (checking) return; alternativeChosen = true; window.Close(); };
        window.Loaded += (_, _) => Focus(input);
        Show(window);
        if (alternativeChosen) alternative!.Value.Click();
        return result;
    }

    /// <summary>
    /// A text box that shows a secret: every copy or cut out of it (Ctrl+C, Ctrl+X, Ctrl+Insert, the context menu: WPF's
    /// own commands) carries the marks of <see cref="MarkSecret"/>, so it never lands in clipboard history or the cloud
    /// clipboard; dragging its text out (through OLE, where no such mark is read) is refused.
    /// </summary>
    internal static void ProtectSecretText(TextBox box) =>
        DataObject.AddCopyingHandler(box, (_, e) =>
        {
            if (e.IsDragDrop) e.CancelCommand();
            else MarkSecret(e.DataObject);
        });

    /// <summary>
    /// A document to read inside CryptDrive (the license, the open-source software it uses): a larger window that can be
    /// resized, with the content scrolling under its title.
    /// </summary>
    public static void ShowDocument(Window? owner, string title, UIElement content)
    {
        var window = Create(owner, title, 760);
        window.SizeToContent = SizeToContent.Manual;
        window.ResizeMode = ResizeMode.CanResize;
        window.Height = Math.Min(720, SystemParameters.WorkArea.Height * 0.85);
        window.MinWidth = 480;
        window.MinHeight = 360;
        var close = Action(Loc.T("閉じる"), accent: true);
        close.IsDefault = true;
        close.Click += (_, _) => window.Close();
        var footer = Footer(close);
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var page = new StackPanel { Margin = new Thickness(28, 20, 28, 20) };
        page.Children.Add(Heading(title));
        page.Children.Add(content);
        root.Children.Add(new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        window.Content = Frame(window, root);
        window.ShowDialog();
    }

    /// <summary>
    /// Puts a secret (the recovery key) on the clipboard, marked as Windows 10/11 asks of password managers: kept out of
    /// clipboard history (Win+V), out of the cloud clipboard (synced to the user's other devices), and out of clipboard
    /// monitors. A paste still works as usual.
    /// </summary>
    internal static void CopySecret(string secret) => Clipboard.SetDataObject(SecretDataObject(secret), copy: true);

    /// <summary>The data object of <see cref="CopySecret"/>: the text, and the formats that keep it out of history and sync.</summary>
    internal static DataObject SecretDataObject(string secret)
    {
        var data = new DataObject();
        data.SetText(secret, TextDataFormat.UnicodeText);
        MarkSecret(data);
        return data;
    }

    /// <summary>The formats that keep a secret on the clipboard out of clipboard history, the cloud clipboard and monitors.</summary>
    internal static void MarkSecret(IDataObject data)
    {
        // (the formats' presence is what counts; history and the cloud read a DWORD 0 as "no")
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
    }
}
