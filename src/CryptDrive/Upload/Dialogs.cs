using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CryptDrive.Upload;

internal enum DialogHarm { None, Destructive }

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
        var button = new Button { Content = content, MinWidth = 112, MinHeight = 32, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(16, 5, 16, 6) };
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
        var footer = new Border { Child = row, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 16, 24, 16) };
        footer.SetResourceReference(Border.BackgroundProperty, "LayerFillColorAltBrush");
        footer.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        return footer;
    }

    /// <summary>
    /// Role-based dialog footer enforcing the UI design constitution:
    /// <paramref name="back"/> (non-blue cancel / back / close-without-action) is ALWAYS at FAR LEFT (<see cref="Dock.Left"/>,
    /// <c>IsCancel = true</c>); <paramref name="middle"/> (auxiliary links or secondary non-blue actions) sit strictly between
    /// <paramref name="back"/> and <paramref name="accept"/>; <paramref name="accept"/> (blue approval / forward / OK) is ALWAYS
    /// at FAR RIGHT. When <paramref name="harm"/> is <see cref="DialogHarm.Destructive"/>, <paramref name="back"/> takes
    /// <c>IsDefault = true</c> and initial focus while <paramref name="accept"/> has <c>IsDefault = false</c>.
    /// </summary>
    internal static Border RoleFooter(Window? dialog, Button? back, Button? accept, DialogHarm harm = DialogHarm.None, params UIElement[] middle)
    {
        if (back is not null)
        {
            back.Margin = new Thickness(0);
            back.IsCancel = true;
        }
        if (harm == DialogHarm.Destructive && back is not null)
        {
            back.IsDefault = true;
            if (accept is not null) accept.IsDefault = false;
            if (dialog is not null) dialog.Loaded += (_, _) => back.Focus();
        }
        else if (accept is not null)
        {
            if (back is not null) back.IsDefault = false;
            accept.IsDefault = true;
        }

        var rightPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var item in middle)
        {
            if (item is null) continue;
            if (item is FrameworkElement fe)
            {
                if (fe.Margin == default) fe.Margin = new Thickness(12, 0, 4, 0);
                else if (fe.Margin.Left < 8) fe.Margin = new Thickness(12, fe.Margin.Top, fe.Margin.Right, fe.Margin.Bottom);
                fe.VerticalAlignment = VerticalAlignment.Center;
            }
            rightPanel.Children.Add(item);
        }
        if (accept is not null)
        {
            if (accept.Margin.Left < 8 && (back is not null || rightPanel.Children.Count > 0))
                accept.Margin = new Thickness(8, 0, 0, 0);
            rightPanel.Children.Add(accept);
        }

        var row = new DockPanel { LastChildFill = true };
        if (back is not null)
        {
            DockPanel.SetDock(back, Dock.Left);
            row.Children.Add(back);
        }
        row.Children.Add(rightPanel);
        var footer = new Border { Child = row, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 16, 24, 16) };
        footer.SetResourceReference(Border.BackgroundProperty, "LayerFillColorAltBrush");
        footer.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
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
        var body = new StackPanel { Margin = new Thickness(24, 8, 24, 20) };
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
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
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
        var body = Content(window, RoleFooter(window, back: cancel, accept: ok));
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
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "ConfirmCancelButton");
        var harm = cancelFirst ? DialogHarm.Destructive : DialogHarm.None;
        Border footer;
        if (cancelAtLeft)
        {
            footer = RoleFooter(window, back: cancel, accept: ok, harm: harm);
        }
        else
        {
            cancel.IsCancel = true;
            if (cancelFirst)
            {
                cancel.IsDefault = true;
                window.Loaded += (_, _) => cancel.Focus();
            }
            else ok.IsDefault = true;
            footer = Footer(cancel, ok);
        }
        var body = Content(window, footer);
        body.Children.Add(Heading(title));
        if (visual is FrameworkElement picture)
        {
            picture.Margin = new Thickness(0, 0, 0, 14);
            body.Children.Add(picture);
        }
        body.Children.Add(Body(message));
        var result = false;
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
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "ConfirmCancelButton");
        var body = Content(window, RoleFooter(window, back: cancel, accept: ok, harm: cancelFirst ? DialogHarm.Destructive : DialogHarm.None));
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
        System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "ConfirmCancelButton");
        var body = Content(window, RoleFooter(window, back: cancel, accept: ok, harm: cancelFirst ? DialogHarm.Destructive : DialogHarm.None));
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
        var footer = RoleFooter(window, back: cancelClose, accept: close);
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
        var body = Content(window, RoleFooter(window, back: null, accept: ok));
        body.Children.Add(Heading(title));
        body.Children.Add(Body(message));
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
