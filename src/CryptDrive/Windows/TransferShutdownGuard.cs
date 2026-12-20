using System.Runtime.InteropServices;

namespace CryptDrive.Windows;

/// <summary>
/// Registers Windows' standard shutdown/restart block reason (<c>ShutdownBlockReasonCreate</c>) while unfinished
/// transfers exist and coordinates <c>WM_QUERYENDSESSION</c> / <c>WM_ENDSESSION</c> so Windows displays a warning
/// instead of silently killing in-flight transfers. If the user cancels shutdown, transfers continue uninterrupted;
/// if the user forces shutdown (<c>WM_ENDSESSION</c> with <c>wParam != 0</c>), <paramref name="onEndSession"/> runs.
/// </summary>
internal sealed class TransferShutdownGuard : IDisposable
{
    internal const int WmQueryEndSession = 0x0011;
    internal const int WmEndSession = 0x0016;
    internal const long EndSessionCloseApp = 0x00000001L;
    internal const long EndSessionCritical = 0x40000000L;

    private readonly Func<bool> _hasUnfinishedTransfers;
    private readonly Func<bool> _isExiting;
    private readonly Func<IReadOnlyList<IntPtr>> _targetHandles;
    private readonly Action _onEndSession;
    private readonly Func<bool> _isApplyingUpdate;
    private readonly Action? _onCloseAppRestart;
    private readonly Func<IntPtr, string, bool> _createReason;
    private readonly Func<IntPtr, bool> _destroyReason;
    private readonly Dictionary<IntPtr, string> _registered = [];
    private bool _disposed;

    public TransferShutdownGuard(
        Func<bool> hasUnfinishedTransfers,
        Func<bool> isExiting,
        Func<IReadOnlyList<IntPtr>> targetHandles,
        Action onEndSession,
        Func<IntPtr, string, bool>? createReason = null,
        Func<IntPtr, bool>? destroyReason = null,
        Func<bool>? isApplyingUpdate = null,
        Action? onCloseAppRestart = null)
    {
        _hasUnfinishedTransfers = hasUnfinishedTransfers;
        _isExiting = isExiting;
        _targetHandles = targetHandles;
        _onEndSession = onEndSession;
        _isApplyingUpdate = isApplyingUpdate ?? (() => false);
        _onCloseAppRestart = onCloseAppRestart;
        _createReason = createReason ?? ShutdownBlockReasonCreate;
        _destroyReason = destroyReason ?? ShutdownBlockReasonDestroy;
    }

    internal static string ReasonText => Loc.T("ドライブのファイルを転送中です。中断すると転送途中のファイルが完了しません。");

    public bool IsBlocking => _registered.Count > 0;

    /// <summary>Synchronizes the OS shutdown block reason with current unfinished transfer state.</summary>
    public void Update()
    {
        if (_disposed) return;
        if (_isExiting() || !_hasUnfinishedTransfers())
        {
            Release();
            return;
        }
        var reason = ReasonText;
        var active = new HashSet<IntPtr>();
        foreach (var hwnd in _targetHandles())
        {
            if (hwnd == IntPtr.Zero) continue;
            active.Add(hwnd);
            if (!_registered.TryGetValue(hwnd, out var current) || !string.Equals(current, reason, StringComparison.Ordinal))
            {
                if (_createReason(hwnd, reason))
                    _registered[hwnd] = reason;
            }
        }
        foreach (var stale in _registered.Keys.Where(hwnd => !active.Contains(hwnd)).ToArray())
        {
            _registered.Remove(stale);
            if (stale != IntPtr.Zero) _ = _destroyReason(stale);
        }
    }

    /// <summary>Called from <c>Application.SessionEnding</c>. Returns true when shutdown should be canceled (<c>e.Cancel = true</c>).</summary>
    public bool ShouldCancelSessionEnding()
    {
        if (_disposed || _isExiting() || !_hasUnfinishedTransfers()) return false;
        Update();
        return true;
    }

    /// <summary>Win32 <c>HwndSourceHook</c> handler for <c>WM_QUERYENDSESSION</c> and <c>WM_ENDSESSION</c>.</summary>
    public IntPtr HandleWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed) return IntPtr.Zero;
        if (msg == WmQueryEndSession)
        {
            var flags = lParam.ToInt64();
            if ((flags & EndSessionCritical) != 0)
            {
                Release();
                _onEndSession();
                return IntPtr.Zero;
            }
            if (!_isExiting() && _hasUnfinishedTransfers())
            {
                Update();
                handled = true;
                return IntPtr.Zero;
            }
            // Intentional in-app Store update restart (ENDSESSION_CLOSEAPP while no transfers are active):
            // explicitly answer TRUE (1) so Restart Manager proceeds cleanly without blocking on SessionEnding.
            if ((flags & EndSessionCloseApp) != 0 && _isApplyingUpdate())
            {
                Release();
                handled = true;
                return new IntPtr(1);
            }
            return IntPtr.Zero;
        }
        if (msg == WmEndSession)
        {
            // wParam != 0: Windows is actually ending the session (or Restart Manager is closing only this app).
            // wParam == 0: user clicked Cancel on Windows' shutdown screen -> leave active transfers running!
            if (wParam != IntPtr.Zero)
            {
                Release();
                _onEndSession();
                if ((lParam.ToInt64() & EndSessionCloseApp) != 0)
                    _onCloseAppRestart?.Invoke();
            }
            else if (!_isExiting() && _hasUnfinishedTransfers())
            {
                Update();
            }
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    /// <summary>Destroys all registered OS shutdown block reasons.</summary>
    public void Release()
    {
        if (_registered.Count == 0) return;
        var handles = _registered.Keys.ToArray();
        _registered.Clear();
        foreach (var hwnd in handles)
            if (hwnd != IntPtr.Zero) _ = _destroyReason(hwnd);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, [MarshalAs(UnmanagedType.LPWStr)] string pwszReason);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);
}
