using System.Windows;

namespace CryptDrive.Upload;

/// <summary>
/// CryptDrive's light or dark ("全般" > "表示と言語" > "外観（テーマ）", <see cref="AppSettings.Theme"/>): "" follows
/// Windows (Settings > Personalization > Colors), "Light" and "Dark" keep one look whatever Windows uses. Changing it
/// switches WPF's Fluent theme of the whole app, the frames Windows draws (dark title bar, Mica) of every open window,
/// and the pages built with the theme's brushes, at once (no restart).
/// </summary>
internal static class AppTheme
{
    /// <summary>Follows Windows' setting for apps.</summary>
    public const string FollowWindows = "";
    public const string Light = "Light";
    public const string Dark = "Dark";

    /// <summary>The choices "全般" lists, in its order.</summary>
    public static readonly string[] Choices = [FollowWindows, Light, Dark];

    private static volatile string _current = FollowWindows;

    /// <summary>The look in use now (one of <see cref="Choices"/>).</summary>
    public static string Current => _current;

    /// <summary>
    /// The look changed (chosen in "全般"): the windows build their pages again with its brushes. Raised only when the
    /// light or dark look in use changes: "ダーク" and "自動" on a dark Windows (or "ライト" and "自動" on a light one) look
    /// the same, and the page stays as it is (the switch's pill slides by itself).
    /// </summary>
    public static event Action? Changed;

    /// <summary>A saved value as one of <see cref="Choices"/>: "System" and anything unknown follow Windows.</summary>
    public static string Normalize(string? theme) =>
        string.Equals(theme, Light, StringComparison.OrdinalIgnoreCase) ? Light
        : string.Equals(theme, Dark, StringComparison.OrdinalIgnoreCase) ? Dark
        : FollowWindows;

    /// <summary>WPF's theme for a saved value.</summary>
    public static ThemeMode ToThemeMode(string? theme) => Normalize(theme) switch
    {
        Light => ThemeMode.Light,
        Dark => ThemeMode.Dark,
        _ => ThemeMode.System
    };

    /// <summary>At start, before any window: the saved look is the one the first window is drawn in (no flash of the other).</summary>
    public static ThemeMode Start(string? theme)
    {
        _current = Normalize(theme);
        return ToThemeMode(_current);
    }

    /// <summary>
    /// Uses another look now: the app's theme, every open window's frame, and the pages (through <see cref="Changed"/>).
    /// Saving it is the caller's (<see cref="AppSettings.Theme"/>).
    /// </summary>
    public static void Use(string? theme)
    {
        var normalized = Normalize(theme);
        var wasDark = ModernChrome.IsDark(_current);
        var changed = normalized != _current && ModernChrome.IsDark(normalized) != wasDark;
        _current = normalized;
        if (Application.Current is { } app && app.Dispatcher.CheckAccess())
        {
            app.ThemeMode = ToThemeMode(normalized);
            RefreshFrames();
            // (once more after WPF has put its own theme on the windows: its frame follows WPF's look, ours this setting)
            app.Dispatcher.BeginInvoke(RefreshFrames, System.Windows.Threading.DispatcherPriority.Background);
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>The frame Windows draws (dark or light title area and Mica) of every open window, as the look is now.</summary>
    public static void RefreshFrames()
    {
        if (Application.Current is not { } app || !app.Dispatcher.CheckAccess()) return;
        foreach (Window window in app.Windows) ModernChrome.UseMica(window);
    }
}
