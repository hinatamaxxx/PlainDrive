using System.Runtime.InteropServices;
using CryptDrive.Upload;

namespace CryptDrive.Windows;

/// <summary>What a click on the notification-area icon does (chosen in "全般").</summary>
public enum TrayClickAction
{
    /// <summary>Nothing (the double-click only: a single click then acts at once, without waiting for a second one).</summary>
    None,
    /// <summary>The flyout with the progress (<see cref="TrayFlyoutWindow"/>).</summary>
    Flyout,
    /// <summary>CryptDrive's explorer on the first vault (unlocking it first; with no vault yet, the settings' "保管庫").</summary>
    Explorer,
    /// <summary>CryptDrive's settings window.</summary>
    Settings,
    /// <summary>The notification area's menu (open the settings, lock every vault, quit).</summary>
    Menu
}

/// <summary>The three clicks of the notification-area icon, as chosen in "全般".</summary>
public sealed record TrayClickSettings(TrayClickAction Left, TrayClickAction Right, TrayClickAction Double)
{
    /// <summary>What each click can be set to (in the order "全般" lists them).</summary>
    public static readonly TrayClickAction[] LeftChoices = [TrayClickAction.Flyout, TrayClickAction.Explorer, TrayClickAction.Settings];
    public static readonly TrayClickAction[] RightChoices = [TrayClickAction.Flyout, TrayClickAction.Menu];
    public static readonly TrayClickAction[] DoubleChoices = [TrayClickAction.None, TrayClickAction.Explorer, TrayClickAction.Settings];

    /// <summary>As a new installation has it: left and right open the progress, double-click opens CryptDrive's explorer.</summary>
    public static readonly TrayClickSettings Default = new(TrayClickAction.Flyout, TrayClickAction.Flyout, TrayClickAction.Explorer);

    /// <summary>The settings file's values (an unknown or unsuitable one falls back to the default).</summary>
    public static TrayClickSettings From(AppSettings settings) => new(
        Parse(settings.TrayLeftClick, LeftChoices, Default.Left),
        Parse(settings.TrayRightClick, RightChoices, Default.Right),
        Parse(settings.TrayDoubleClick, DoubleChoices, Default.Double));

    internal static TrayClickAction Parse(string? value, TrayClickAction[] allowed, TrayClickAction fallback) =>
        Enum.TryParse<TrayClickAction>(value, ignoreCase: true, out var action) && allowed.Contains(action) ? action : fallback;
}

/// <summary>What the icon does after a click: an action to run now, and whether to start or stop the double-click wait.</summary>
public readonly record struct TrayClickDecision(TrayClickAction Run, bool CloseFlyout, bool StartWait, bool StopWait)
{
    public static readonly TrayClickDecision Nothing = new(TrayClickAction.None, false, false, false);
}

/// <summary>
/// How the clicks on the notification-area icon turn into actions, with Windows' double-click time honoured. With no
/// double-click action, a left click acts at once. With one, the first left click only starts a wait as long as
/// Windows' double-click time (<see cref="System.Windows.Forms.SystemInformation.DoubleClickTime"/>): a double-click within it
/// runs the double-click action alone (the single click's never shows), and the single click's action runs only once
/// the wait is over. A click while the flyout is open (or just closed by that very click taking the focus from it)
/// closes it at once, as does a right click; neither waits.
/// </summary>
public sealed class TrayClickGate
{
    private readonly Func<TrayClickSettings> _settings;
    private readonly Func<long> _clock;
    private readonly Func<int> _doubleClickMs;
    private bool _waiting;
    private long? _doubleClickedAt;

    public TrayClickGate(Func<TrayClickSettings> settings, Func<long>? clock = null, Func<int>? doubleClickMs = null)
    {
        _settings = settings;
        _clock = clock ?? (() => Environment.TickCount64);
        _doubleClickMs = doubleClickMs ?? (() => Math.Max(1, System.Windows.Forms.SystemInformation.DoubleClickTime));
    }

    /// <summary>Whether a first left click is waiting to see if a second one follows.</summary>
    public bool Waiting => _waiting;

    /// <param name="flyoutOpen">The flyout is open, or was closed by this very click (the click only closes it).</param>
    public TrayClickDecision LeftClick(bool flyoutOpen)
    {
        var now = _clock();
        var windowMs = Math.Max(1, _doubleClickMs());
        var stop = _waiting;
        _waiting = false;
        if (!stop && _doubleClickedAt is { } dblAt && now - dblAt >= 0 && now - dblAt < windowMs)
            return TrayClickDecision.Nothing;
        if (stop)
        {
            _doubleClickedAt = now;
            var s = _settings();
            return s.Double == TrayClickAction.None
                ? new(TrayClickAction.None, CloseFlyout: flyoutOpen, StartWait: false, StopWait: true)
                : new(s.Double, CloseFlyout: flyoutOpen, StartWait: false, StopWait: true);
        }
        _doubleClickedAt = null;
        if (flyoutOpen) return new(TrayClickAction.None, CloseFlyout: true, StartWait: false, StopWait: stop);
        var settings = _settings();
        if (settings.Double == TrayClickAction.None) return new(settings.Left, false, false, stop);
        _waiting = true;
        return new(TrayClickAction.None, false, StartWait: true, StopWait: stop);
    }

    /// <summary>The second click of a double-click (Windows reports it instead of a second click).</summary>
    public TrayClickDecision LeftDoubleClick(bool flyoutOpen)
    {
        var now = _clock();
        var windowMs = Math.Max(1, _doubleClickMs());
        var stop = _waiting;
        _waiting = false;
        if (!stop && _doubleClickedAt is { } dblAt && now - dblAt >= 0 && now - dblAt < windowMs)
            return TrayClickDecision.Nothing;
        _doubleClickedAt = now;
        var settings = _settings();
        // (no double-click action: the second click of a quick double-click is let go, so the first one's action is
        // not undone by it)
        if (settings.Double == TrayClickAction.None) return new(TrayClickAction.None, false, false, stop);
        return new(settings.Double, CloseFlyout: flyoutOpen, StartWait: false, StopWait: stop);
    }

    /// <summary>Windows' double-click time is over with no second click: the single click acts now.</summary>
    public TrayClickDecision WaitOver()
    {
        _doubleClickedAt = null;
        if (!_waiting) return TrayClickDecision.Nothing;
        _waiting = false;
        return new(_settings().Left, false, false, StopWait: true);
    }

    public TrayClickDecision RightClick(bool flyoutOpen)
    {
        var stop = _waiting;
        _waiting = false;
        _doubleClickedAt = null;
        if (flyoutOpen) return new(TrayClickAction.None, CloseFlyout: true, StartWait: false, StopWait: stop);
        return new(_settings().Right, false, false, stop);
    }
}

/// <summary>
/// The notification area's menu as Windows' own (Win32) popup menu: its look, its margins and dark mode are the
/// system's (as the other icons of the notification area).
/// </summary>
internal static class TrayMenu
{
    /// <summary>An item of the menu (null: a separator).</summary>
    public sealed record Item(string Text, Action Click, bool Enabled = true, bool Default = false);

    /// <summary>Shows the menu at the pointer, owned by <paramref name="owner"/>, and runs the item chosen.</summary>
    public static void Show(IntPtr owner, IReadOnlyList<Item?> items)
    {
        UseSystemTheme();
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        Action? chosen = null;
        try
        {
            for (var index = 0; index < items.Count; index++)
            {
                if (items[index] is not { } item) { AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null); continue; }
                AppendMenu(menu, MF_STRING | (item.Enabled ? 0 : MF_GRAYED), (UIntPtr)(uint)(index + 1), item.Text);
                if (item.Default) SetMenuDefaultItem(menu, (uint)(index + 1), 0);
            }
            GetCursorPos(out var point);
            // (the owner comes to the front first, or the menu would not close when something else is clicked)
            SetForegroundWindow(owner);
            var align = GetSystemMetrics(SM_MENUDROPALIGNMENT) != 0 ? TPM_RIGHTALIGN : TPM_LEFTALIGN;
            var command = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN | align, point.X, point.Y, owner, IntPtr.Zero);
            PostMessage(owner, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            if (command > 0 && command <= items.Count) chosen = items[command - 1]?.Click;
        }
        finally { DestroyMenu(menu); }
        chosen?.Invoke();
    }

    private static bool _themed;

    /// <summary>Lets Windows draw the menu dark when apps are dark (as Explorer does); nothing happens where it cannot.</summary>
    private static void UseSystemTheme()
    {
        try
        {
            if (!_themed) { SetPreferredAppMode(1); _themed = true; }
            FlushMenuThemes();
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
    }

    private const uint MF_STRING = 0x0000, MF_GRAYED = 0x0001, MF_SEPARATOR = 0x0800;
    private const uint TPM_LEFTALIGN = 0x0000, TPM_RIGHTALIGN = 0x0008, TPM_BOTTOMALIGN = 0x0020, TPM_RIGHTBUTTON = 0x0002, TPM_RETURNCMD = 0x0100;
    private const int SM_MENUDROPALIGNMENT = 40;
    private const uint WM_NULL = 0x0000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();
}
