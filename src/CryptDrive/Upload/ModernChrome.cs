using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace CryptDrive.Upload;

/// <summary>
/// Windows 11 windows without the OS title bar: the window draws its own top strip (its name on the left, the
/// minimize / maximize / close buttons on the right) while Windows keeps the resize border, Aero Snap (dragging the
/// strip to an edge, Win+arrows), the shadow, the rounded corners and the background of WPF's Fluent theme.
/// </summary>
internal static class ModernChrome
{
    /// <summary>The height of the strip that drags the window (and of the caption buttons).</summary>
    public const double CaptionHeight = 36;

    /// <summary>
    /// Takes away the OS title bar. <paramref name="root"/> (the window's content) gets the width of the hidden frame as
    /// its margin while the window is maximized, since a maximized window reaches past the screen's edges by that much.
    /// </summary>
    /// <param name="keepOnScreen">Whether the window is kept inside the work area of the monitor it is on
    /// (<see cref="KeepOnScreen"/>): every window that can be resized, and the dialogs; null takes <paramref name="resizable"/>.</param>
    public static void Apply(Window window, FrameworkElement root, double captionHeight = CaptionHeight, bool resizable = true, bool? keepOnScreen = null)
    {
        // (the language shown and Windows' own font for it: see UiFonts)
        Localization.UiFonts.Follow(window);
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = captionHeight,
            ResizeBorderThickness = resizable ? new Thickness(6) : new Thickness(0),
            // No glass of WindowChrome's own: with it (-1), DWM also paints its caption buttons under the window's own ones.
            // The Fluent theme's background and Windows' shadow, rounded corners and border stay.
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        // (the window's content as it is now: a window that builds its content again, for another language or look,
        // keeps the margin on what it shows, not on what it showed first)
        void Fit()
        {
            if ((window.Content as FrameworkElement ?? root) is { } shown) shown.Margin = window.WindowState == WindowState.Maximized ? MaximizedPadding(window) : new Thickness(0);
        }
        window.StateChanged += (_, _) => Fit();
        window.DpiChanged += (_, _) => Fit();
        window.SourceInitialized += (_, _) => { RoundCorners(window); UseMica(window); Fit(); };
        if (keepOnScreen ?? resizable) KeepOnScreen(window);
    }

    /// <summary>
    /// Keeps <paramref name="window"/> inside the work area of the monitor it is on, whenever that can have changed: when
    /// its handle is made, each time it is shown again (CryptDrive's windows are hidden, not closed, and the screen may
    /// have changed meanwhile: another resolution, 16:10 to 16:9, another monitor), when it moves to a monitor of another
    /// DPI, and when the display settings change while it is open. Too large, it shrinks (never below what fits); off
    /// the work area or under the taskbar, it moves inside (<see cref="KeepInWorkArea"/>).
    /// </summary>
    public static void KeepOnScreen(Window window)
    {
        void Later() => window.Dispatcher.BeginInvoke(() => KeepInWorkArea(window), System.Windows.Threading.DispatcherPriority.Loaded);
        window.SourceInitialized += (_, _) => KeepInWorkArea(window);
        window.IsVisibleChanged += (_, _) => { if (window.IsVisible) Later(); };
        window.DpiChanged += (_, _) => Later();
        EventHandler displayChanged = (_, _) => window.Dispatcher.BeginInvoke(() => { if (window.IsVisible) KeepInWorkArea(window); }, System.Windows.Threading.DispatcherPriority.Background);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += displayChanged;
        window.Closed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= displayChanged;
    }

    /// <summary>
    /// The work area (the screen less the taskbar) of the monitor <paramref name="window"/> is on, in the window's own
    /// units (DIP, as its Width and Height): before the window has a handle, the monitor under the pointer (where
    /// Windows opens it). <see cref="SystemParameters.WorkArea"/> only knows the primary monitor, at the system's DPI.
    /// </summary>
    public static Rect WorkAreaOf(Window window)
    {
        try
        {
            if (MonitorWorkArea(new WindowInteropHelper(window).Handle) is not { } monitor) return SystemParameters.WorkArea;
            var (work, dpi) = monitor;
            var scale = dpi / 96.0;
            return new Rect(work.Left / scale, work.Top / scale, Math.Max(0, work.Right - work.Left) / scale, Math.Max(0, work.Bottom - work.Top) / scale);
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return SystemParameters.WorkArea; }
    }

    /// <summary>
    /// The work area of the window's monitor in pixels, and the DPI that turns them into the window's units; with no
    /// handle yet, the monitor under the pointer. Null when Windows says nothing.
    /// </summary>
    private static (RECT Work, uint Dpi)? MonitorWorkArea(IntPtr handle)
    {
        IntPtr monitor;
        uint dpi;
        if (handle != IntPtr.Zero)
        {
            monitor = MonitorFromWindow(handle, MONITOR_DEFAULTTONEAREST);
            dpi = GetDpiForWindow(handle);
        }
        else
        {
            if (!GetCursorPos(out var pointer)) pointer = default;
            monitor = MonitorFromPoint(pointer, MONITOR_DEFAULTTOPRIMARY);
            dpi = MonitorDpi(monitor);
        }
        if (monitor == IntPtr.Zero) return null;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info)) return null;
        return (info.rcWork, dpi == 0 ? 96 : dpi);
    }

    /// <summary>
    /// The DPI a window opened on <paramref name="monitor"/> gets: the monitor's own when CryptDrive follows each
    /// monitor's DPI, otherwise the system's (Windows then gives every window that one).
    /// </summary>
    private static uint MonitorDpi(IntPtr monitor)
    {
        try
        {
            if (GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()) == 2
                && GetDpiForMonitor(monitor, 0, out var x, out _) == 0 && x > 0) return x;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
        try { return GetDpiForSystem(); }
        catch (EntryPointNotFoundException) { return 96; }
    }

    /// <summary>
    /// Fits the window into its monitor's work area now: its size no larger than the work area less the margins
    /// (<see cref="CryptDriveWindow.FittedSize"/>; a window sized by its content gets a MaxHeight instead), and its place
    /// inside the work area (<see cref="Placement"/>), or in its middle with <paramref name="center"/>. A maximized or
    /// minimized window is left to Windows.
    /// </summary>
    public static void KeepInWorkArea(Window window, bool center = false)
    {
        if (window.WindowState != WindowState.Normal) return;
        var handle = new WindowInteropHelper(window).Handle;
        try
        {
            if (MonitorWorkArea(handle) is not { } monitor) return;
            var (work, dpi) = monitor;
            var scale = dpi / 96.0;
            var areaWidth = Math.Max(0, work.Right - work.Left) / scale;
            var areaHeight = Math.Max(0, work.Bottom - work.Top) / scale;
            var sizedWidth = window.SizeToContent is SizeToContent.Manual or SizeToContent.Height;
            var sizedHeight = window.SizeToContent is SizeToContent.Manual or SizeToContent.Width;
            var wantedWidth = double.IsNaN(window.Width) ? window.ActualWidth : window.Width;
            var wantedHeight = double.IsNaN(window.Height) ? window.ActualHeight : window.Height;
            var (width, height, minWidth, minHeight) = CryptDriveWindow.FittedSize(wantedWidth, wantedHeight, window.MinWidth, window.MinHeight, areaWidth, areaHeight);
            if (window.MinWidth > minWidth) window.MinWidth = minWidth;
            if (window.MinHeight > minHeight) window.MinHeight = minHeight;
            // (only ever smaller: a size the user chose that fits is kept)
            if (sizedWidth && wantedWidth > 0 && width < wantedWidth) window.Width = width;
            if (sizedHeight && wantedHeight > 0 && height < wantedHeight) window.Height = height;
            // (sized by its content: never taller than the work area, rather than reaching under the taskbar)
            if (!sizedHeight) window.MaxHeight = Math.Max(window.MinHeight, areaHeight - 2 * CryptDriveWindow.SmallScreenMargin);
            if (handle == IntPtr.Zero || !GetWindowRect(handle, out var bounds)) return;
            var now = new Rect(bounds.Left, bounds.Top, Math.Max(0, bounds.Right - bounds.Left), Math.Max(0, bounds.Bottom - bounds.Top));
            var area = new Rect(work.Left, work.Top, Math.Max(0, work.Right - work.Left), Math.Max(0, work.Bottom - work.Top));
            var placed = Placement(now, area, CryptDriveWindow.ScreenMargin * scale, center);
            if (Math.Abs(placed.X - now.X) < 0.5 && Math.Abs(placed.Y - now.Y) < 0.5) return;
            _ = SetWindowPos(handle, IntPtr.Zero, (int)Math.Round(placed.X), (int)Math.Round(placed.Y), 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
    }

    /// <summary>
    /// Centers <paramref name="window"/> on its visible <see cref="Window.Owner"/> using finalized layout bounds,
    /// clamping to the monitor work area so it never clips off-screen or under the taskbar.
    /// </summary>
    internal static void CenterOnOwner(Window window)
    {
        if (window.WindowState != WindowState.Normal) return;
        if (window.Owner is not { IsVisible: true } owner) return;
        var handle = new WindowInteropHelper(window).Handle;
        var ownerHandle = new WindowInteropHelper(owner).Handle;
        if (handle == IntPtr.Zero || ownerHandle == IntPtr.Zero) return;
        try
        {
            window.UpdateLayout();
            if (!GetWindowRect(ownerHandle, out var ownerRect) || !GetWindowRect(handle, out var dlgRect)) return;
            var dlgWidth = Math.Max(0, dlgRect.Right - dlgRect.Left);
            var dlgHeight = Math.Max(0, dlgRect.Bottom - dlgRect.Top);
            var cx = ownerRect.Left + ((ownerRect.Right - ownerRect.Left) - dlgWidth) / 2.0;
            var cy = ownerRect.Top + ((ownerRect.Bottom - ownerRect.Top) - dlgHeight) / 2.0;
            var placed = new Rect(cx, cy, dlgWidth, dlgHeight);
            if (MonitorWorkArea(handle) is { } monitor)
            {
                var (work, dpi) = monitor;
                var scale = dpi / 96.0;
                var area = new Rect(work.Left, work.Top, Math.Max(0, work.Right - work.Left), Math.Max(0, work.Bottom - work.Top));
                placed = Placement(placed, area, CryptDriveWindow.ScreenMargin * scale, center: false);
            }
            _ = SetWindowPos(handle, IntPtr.Zero, (int)Math.Round(placed.X), (int)Math.Round(placed.Y), 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
    }

    /// <summary>
    /// Where a window of <paramref name="window"/>'s size goes in <paramref name="area"/> (one unit for both): where it
    /// is while it lies inside the area less <paramref name="margin"/> on each side; otherwise moved in just enough (off
    /// the right or the bottom, under the taskbar, on a monitor that is gone); in the middle with <paramref name="center"/>.
    /// The margin shrinks on a screen with no room for it, and a window larger than the area starts at its top left (its
    /// caption strip, which drags it, stays on the screen).
    /// </summary>
    internal static Rect Placement(Rect window, Rect area, double margin, bool center)
    {
        double Along(double position, double size, double start, double length)
        {
            if (center) return start + Math.Max(0, (length - size) / 2);
            var room = Math.Clamp((length - size) / 2, 0, margin);
            var lowest = start + room;
            var highest = start + length - size - room;
            return highest < lowest ? start : Math.Clamp(position, lowest, highest);
        }
        return new Rect(Along(window.X, window.Width, area.X, area.Width), Along(window.Y, window.Height, area.Y, area.Height), window.Width, window.Height);
    }

    /// <summary>
    /// The window's frame and background: Windows' own light or dark for its frame (DWMWA_USE_IMMERSIVE_DARK_MODE), no
    /// system backdrop (DWMWA_SYSTEMBACKDROP_TYPE: DWMSBT_NONE), and a flat Fluent neutral behind the content
    /// (<see cref="UseSolidBackground"/>). With Mica, the desktop's wallpaper tinted the windows and dialogs (green, blue);
    /// now nothing of it shows through. Windows 10 ignores the frame's attributes. (The name is kept: every window calls
    /// it, and <see cref="AppTheme.RefreshFrames"/> again when the look changes.)
    /// </summary>
    public static void UseMica(Window window)
    {
        UseSolidBackground(window);
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        try
        {
            var dark = IsDark() ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            var backdrop = DWMSBT_NONE;
            _ = DwmSetWindowAttribute(handle, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
    }

    /// <summary>The flat background of CryptDrive's windows: Fluent's base neutral, #202020 when dark and #F3F3F3 when light.</summary>
    internal static Color SolidBackground(bool dark) => dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3);

    /// <summary>
    /// An opaque background of <see cref="SolidBackground"/> for the look of now: the Fluent theme leaves a window
    /// transparent for a backdrop, and this one shows none. Also refreshes accent button hover/pressed resource brushes.
    /// </summary>
    internal static void UseSolidBackground(Window window)
    {
        var dark = window.ThemeMode == ThemeMode.Dark ? true : window.ThemeMode == ThemeMode.Light ? false : IsDark();
        var brush = new SolidColorBrush(SolidBackground(dark));
        brush.Freeze();
        window.Background = brush;
        ApplyAccentButtonHoverResources(window, dark);
    }

    /// <summary>
    /// Replaces WPF Fluent's semi-transparent (Opacity 0.9) accent button hover brush with an opaque lighter highlight,
    /// subtle border highlight, and darker pressed state via standard public resource keys (no custom ControlTemplate).
    /// </summary>
    private static void ApplyAccentButtonHoverResources(Window window, bool dark)
    {
        var accent = (window.TryFindResource("AccentFillColorDefaultBrush") as SolidColorBrush)?.Color
            ?? (Application.Current?.TryFindResource("AccentFillColorDefaultBrush") as SolidColorBrush)?.Color
            ?? (dark ? Color.FromRgb(0x4C, 0xC2, 0xFF) : Color.FromRgb(0x00, 0x67, 0xC0));

        var hoverBrush = new SolidColorBrush(Blend(accent, Colors.White, dark ? 0.28 : 0.15));
        hoverBrush.Freeze();

        var hoverBorder = new LinearGradientBrush(
            dark ? Color.FromArgb(0x58, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF),
            dark ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x24, 0x00, 0x00, 0x00),
            new Point(0, 0),
            new Point(0, 1));
        hoverBorder.Freeze();

        var pressedBrush = new SolidColorBrush(Blend(accent, Colors.Black, 0.16));
        pressedBrush.Freeze();

        window.Resources["AccentButtonBackgroundPointerOver"] = hoverBrush;
        window.Resources["AccentButtonBorderBrushPointerOver"] = hoverBorder;
        window.Resources["AccentButtonBackgroundPressed"] = pressedBrush;
    }

    private static Color Blend(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    /// <summary>Whether CryptDrive is dark now: its own look (<see cref="AppTheme.Current"/>), or Windows' when it follows Windows.</summary>
    public static bool IsDark() => IsDark(AppTheme.Current);

    /// <summary>Whether a look is dark: "Dark" is, "Light" is not, "" (following Windows) is when Windows' apps are dark.</summary>
    public static bool IsDark(string? theme) => AppTheme.Normalize(theme) switch
    {
        AppTheme.Dark => true,
        AppTheme.Light => false,
        _ => WindowsIsDark()
    };

    /// <summary>Whether Windows' apps are dark now (Settings > Personalization > Colors: AppsUseLightTheme is 0).</summary>
    public static bool WindowsIsDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (Exception error) when (error is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The hidden frame's width (resize border and padding), in the window's units: what a maximized window reaches past the screen.</summary>
    private static Thickness MaximizedPadding(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return SystemParameters.WindowResizeBorderThickness;
        try
        {
            var dpi = GetDpiForWindow(handle);
            if (dpi == 0) dpi = 96;
            var x = GetSystemMetricsForDpi(SM_CXFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            var y = GetSystemMetricsForDpi(SM_CYFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            var scale = 96.0 / dpi;
            return new Thickness(x * scale, y * scale, x * scale, y * scale);
        }
        catch (EntryPointNotFoundException) { return SystemParameters.WindowResizeBorderThickness; }
    }

    /// <summary>Windows 11's rounded corners (Windows 10 ignores the request).</summary>
    public static void RoundCorners(Window window, bool small = false)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var preference = small ? DWMWCP_ROUNDSMALL : DWMWCP_ROUND;
        try { _ = DwmSetWindowAttribute(handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int)); }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
    }

    /// <summary>
    /// Windows 11's caption buttons (minimize, maximize / restore, close with its red), for the top-right corner. They
    /// dim while the window is not active, as Windows' own do.
    /// </summary>
    public static StackPanel CaptionButtons(Window window, bool minimize = true, bool maximize = true, bool close = true)
    {
        // A window that builds its content again (another language, another look) asks for its buttons again: what the
        // buttons before hung on the window is taken off first (they would pile up, and Snap Layouts would stay with a
        // button that is gone).
        var hooks = CaptionHooks.GetOrCreateValue(window);
        hooks.Release(window);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        Button Add(string glyph, string tip, Action click, bool close = false)
        {
            var button = new Button
            {
                Content = glyph, Width = 46, Height = CaptionHeight, Focusable = false, ToolTip = tip,
                Template = close ? CloseTemplate : ButtonTemplate
            };
            AutomationName(button, tip);
            WindowChrome.SetIsHitTestVisibleInChrome(button, true);
            button.Click += (_, _) => click();
            panel.Children.Add(button);
            return button;
        }
        if (minimize) Add("", Loc.T("最小化"), () => SystemCommands.MinimizeWindow(window));
        if (maximize)
        {
            var toggle = Add("", Loc.T("最大化"), () =>
            {
                if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                else SystemCommands.MaximizeWindow(window);
            });
            void Follow()
            {
                var maximized = window.WindowState == WindowState.Maximized;
                toggle.Content = maximized ? "" : "";
                toggle.ToolTip = maximized ? Loc.T("元に戻す（縮小）") : Loc.T("最大化");
                AutomationName(toggle, (string)toggle.ToolTip);
            }
            hooks.State = (_, _) => Follow();
            window.StateChanged += hooks.State;
            Follow();
        }
        if (close) Add("", Loc.T("閉じる"), () => SystemCommands.CloseWindow(window), close: true);
        hooks.Activated = (_, _) => panel.Opacity = 1;
        hooks.Deactivated = (_, _) => panel.Opacity = 0.55;
        window.Activated += hooks.Activated;
        window.Deactivated += hooks.Deactivated;
        return panel;
    }

    /// <summary>What a window's caption buttons hung on the window, so the next set of them takes it off again.</summary>
    private sealed class CaptionHookSet
    {
        public EventHandler? State, Activated, Deactivated;

        public void Release(Window window)
        {
            if (State is not null) window.StateChanged -= State;
            if (Activated is not null) window.Activated -= Activated;
            if (Deactivated is not null) window.Deactivated -= Deactivated;
            (State, Activated, Deactivated) = (null, null, null);
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, CaptionHookSet> CaptionHooks = new();

    private static void AutomationName(DependencyObject element, string name) => System.Windows.Automation.AutomationProperties.SetName(element, name);

    private static ControlTemplate? _buttonTemplate;
    private static ControlTemplate? _closeTemplate;
    private static ControlTemplate ButtonTemplate => _buttonTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse(Template(
        hover: "{DynamicResource SubtleFillColorSecondaryBrush}", pressed: "{DynamicResource SubtleFillColorTertiaryBrush}", hoverText: null));
    private static ControlTemplate CloseTemplate => _closeTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse(Template(
        hover: "#C42B1C", pressed: "#E6C42B1C", hoverText: "White"));

    private static string Template(string hover, string pressed, string? hoverText) => $$"""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
          <Border x:Name="Back" Background="Transparent">
            <ContentPresenter x:Name="Glyph" HorizontalAlignment="Center" VerticalAlignment="Center"
                              TextElement.FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" TextElement.FontSize="10"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Back" Property="Background" Value="{{hover}}"/>
              {{(hoverText is null ? "" : $"<Setter TargetName=\"Glyph\" Property=\"TextElement.Foreground\" Value=\"{hoverText}\"/>")}}
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="Back" Property="Background" Value="{{pressed}}"/>
              {{(hoverText is null ? "" : $"<Setter TargetName=\"Glyph\" Property=\"TextElement.Foreground\" Value=\"{hoverText}\"/>")}}
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """;

    /// <summary>An icon-only button for a flyout or a header (a glyph of Segoe Fluent Icons, a tooltip, a subtle hover).</summary>
    public static Button IconButton(string glyph, string tip, Action click, double size = 36)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = glyph, FontFamily = CryptDriveWindow.IconFont, FontSize = 16 },
            Width = size, Height = size, Padding = new Thickness(0), ToolTip = tip,
            Template = _iconTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
                  <Border x:Name="Back" Background="Transparent" CornerRadius="4">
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
        AutomationName(button, tip);
        WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        button.Click += (_, _) => click();
        return button;
    }

    private static ControlTemplate? _iconTemplate;

    private const int SM_CXFRAME = 32;
    private const int SM_CYFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWCP_ROUNDSMALL = 3;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_NONE = 1;
    private const int MONITOR_DEFAULTTOPRIMARY = 1;
    private const int MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
