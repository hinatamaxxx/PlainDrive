using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Regression tests for <see cref="TransferShutdownGuard"/> OS shutdown / Restart Manager
/// (<c>WM_QUERYENDSESSION</c> / <c>WM_ENDSESSION</c> / <c>ENDSESSION_CLOSEAPP</c>) safety coordination.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class TransferSafetyGuardsTests
{
    [Fact]
    public void RuleC_ShutdownGuard_blocks_query_when_active_preserves_on_cancel_and_cleans_up_on_forced_end()
    {
        var mainHwnd = new IntPtr(0x1001);
        var progressHwnd = new IntPtr(0x2002);
        var hasUnfinished = false;
        var exiting = false;
        var endSessionCalls = 0;
        var created = new List<(IntPtr Hwnd, string Reason)>();
        var destroyed = new List<IntPtr>();

        using var guard = new TransferShutdownGuard(
            () => hasUnfinished,
            () => exiting,
            () => [mainHwnd, progressHwnd],
            () => endSessionCalls++,
            (h, r) => { created.Add((h, r)); return true; },
            h => { destroyed.Add(h); return true; });

        // Idle: WM_QUERYENDSESSION is NOT blocked, ShouldCancelSessionEnding is false.
        var handled = false;
        _ = guard.HandleWindowMessage(mainHwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, IntPtr.Zero, ref handled);
        Assert.False(handled);
        Assert.False(guard.ShouldCancelSessionEnding());
        Assert.Empty(created);

        // Active (including paused unfinished transfers): registers ShutdownBlockReasonCreate on both HWNDs.
        hasUnfinished = true;
        guard.Update();
        Assert.True(guard.IsBlocking);
        Assert.Equal(2, created.Count);
        Assert.Equal(TransferShutdownGuard.ReasonText, created[0].Reason);
        Assert.Equal(mainHwnd, created[0].Hwnd);
        Assert.Equal(progressHwnd, created[1].Hwnd);

        // WM_QUERYENDSESSION returns FALSE (IntPtr.Zero) with handled = true, and does NOT end session.
        handled = false;
        var queryResult = guard.HandleWindowMessage(mainHwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, IntPtr.Zero, ref handled);
        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, queryResult);
        Assert.True(guard.ShouldCancelSessionEnding());
        Assert.Equal(0, endSessionCalls);

        // User clicks Cancel on Windows' shutdown screen -> WM_ENDSESSION(wParam == 0) preserves active transfers!
        handled = false;
        _ = guard.HandleWindowMessage(mainHwnd, TransferShutdownGuard.WmEndSession, IntPtr.Zero, IntPtr.Zero, ref handled);
        Assert.Equal(0, endSessionCalls);
        Assert.True(guard.IsBlocking);
        Assert.Empty(destroyed);

        // User clicks Shut down anyway -> WM_ENDSESSION(wParam != 0) releases block reasons and runs EndSession cleanup!
        _ = guard.HandleWindowMessage(mainHwnd, TransferShutdownGuard.WmEndSession, new IntPtr(1), IntPtr.Zero, ref handled);
        Assert.Equal(1, endSessionCalls);
        Assert.False(guard.IsBlocking);
        Assert.Contains(mainHwnd, destroyed);
        Assert.Contains(progressHwnd, destroyed);
    }

    [Fact]
    public void RuleC_ShutdownGuard_does_not_block_on_ENDSESSION_CRITICAL_and_runs_cleanup_immediately()
    {
        var hwnd = new IntPtr(0x4004);
        var endSessionCalls = 0;
        var destroyed = new List<IntPtr>();

        using var guard = new TransferShutdownGuard(
            () => true,
            () => false,
            () => [hwnd],
            () => endSessionCalls++,
            (_, _) => true,
            h => { destroyed.Add(h); return true; });

        guard.Update();
        Assert.True(guard.IsBlocking);

        var handled = false;
        _ = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCritical), ref handled);
        Assert.False(handled);
        Assert.False(guard.IsBlocking);
        Assert.Equal(1, endSessionCalls);
        Assert.Contains(hwnd, destroyed);
    }

    [Fact]
    public void RuleC_ShutdownGuard_handles_ENDSESSION_CLOSEAPP_for_intentional_update_restart_and_blocks_unexpected_transfers()
    {
        var hwnd = new IntPtr(0x5005);
        var hasUnfinished = true;
        var applyingUpdate = false;
        var events = new List<string>();

        using var guard = new TransferShutdownGuard(
            () => hasUnfinished,
            () => false,
            () => [hwnd],
            () => events.Add("EndSession"),
            (_, _) => true,
            _ => true,
            isApplyingUpdate: () => applyingUpdate,
            onCloseAppRestart: () => events.Add("CloseAppRestart"));

        guard.Update();
        Assert.True(guard.IsBlocking);

        // 1. External Restart Manager CLOSEAPP while transfers are active and NOT applying in-app update -> BLOCKED (returns 0).
        var handled = false;
        var blockedResult = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, blockedResult);
        Assert.True(guard.ShouldCancelSessionEnding());
        Assert.Empty(events);

        // 2. Even while ApplyingUpdate is true, unfinished transfers MUST still veto BOTH WM_QUERYENDSESSION and ShouldCancelSessionEnding:
        //    - Unexpected full system shutdown (lParam == 0) is blocked.
        applyingUpdate = true;
        handled = false;
        var sysShutdownResult = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, IntPtr.Zero, ref handled);
        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, sysShutdownResult);
        Assert.True(guard.ShouldCancelSessionEnding());

        //    - ENDSESSION_CLOSEAPP query is ALSO vetoed while unfinished transfers exist (100% agreement with SessionEnding).
        handled = false;
        var closeAppBlocked = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, closeAppBlocked);
        Assert.True(guard.ShouldCancelSessionEnding());
        Assert.True(guard.IsBlocking);
        Assert.Empty(events);

        // 3. Canceled WM_ENDSESSION (wParam == 0) while unfinished transfers exist restores IsBlocking via Update()
        //    and runs neither EndSession nor CloseAppRestart.
        guard.Release();
        Assert.False(guard.IsBlocking);
        handled = false;
        _ = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.True(guard.IsBlocking);
        Assert.Empty(events);

        // 4. Once unfinished transfers finish (hasUnfinished == false) during intentional ApplyingUpdate:
        //    - ShouldCancelSessionEnding is false, and ENDSESSION_CLOSEAPP explicitly returns TRUE (1) and releases block reason.
        hasUnfinished = false;
        Assert.False(guard.ShouldCancelSessionEnding());
        handled = false;
        var closeAppAllowed = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmQueryEndSession, IntPtr.Zero, new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.True(handled);
        Assert.Equal(new IntPtr(1), closeAppAllowed);
        Assert.False(guard.IsBlocking);
        Assert.Empty(events);

        // 5. Confirmed WM_ENDSESSION (wParam != 0) with ENDSESSION_CLOSEAPP runs EndSession first, then CloseAppRestart.
        _ = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmEndSession, new IntPtr(1), new IntPtr(TransferShutdownGuard.EndSessionCloseApp), ref handled);
        Assert.Equal(["EndSession", "CloseAppRestart"], events);

        // 6. Confirmed WM_ENDSESSION (wParam != 0) WITHOUT ENDSESSION_CLOSEAPP runs EndSession only (not CloseAppRestart).
        events.Clear();
        _ = guard.HandleWindowMessage(hwnd, TransferShutdownGuard.WmEndSession, new IntPtr(1), IntPtr.Zero, ref handled);
        Assert.Equal(["EndSession"], events);
    }
}
