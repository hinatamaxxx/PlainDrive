using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace CryptDrive.Windows;

/// <summary>
/// Prevents idle Windows PC sleep while active, non-paused transfers are running by calling
/// <c>SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED)</c> on the UI thread (Win32 execution state is
/// per-thread, so setting and clearing must run on the same thread). Never sets <c>ES_DISPLAY_REQUIRED</c> so the
/// monitor can still turn off normally.
/// </summary>
public sealed class TransferPowerGuard : IDisposable
{
    internal const uint EsContinuous = 0x80000000u;
    internal const uint EsSystemRequired = 0x00000001u;

    private readonly Dispatcher _dispatcher;
    private readonly Action<uint>? _sink;
    private bool _preventingSleep;
    private bool _disposed;

    /// <summary>Test seam capturing Win32 execution state flags instead of calling <c>SetThreadExecutionState</c>.</summary>
    internal static Action<uint>? ExecutionStateSinkForTesting { get; set; }

    public TransferPowerGuard(Dispatcher dispatcher, Action<uint>? sink = null)
    {
        _dispatcher = dispatcher;
        _sink = sink;
    }

    public bool IsPreventingSleep => _preventingSleep;

    /// <summary>Transitions system sleep prevention when <paramref name="hasRunningUnpausedTransfers"/> changes.</summary>
    public void Update(bool hasRunningUnpausedTransfers)
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _ = _dispatcher.BeginInvoke(() => Update(hasRunningUnpausedTransfers));
            return;
        }
        if (_disposed || _preventingSleep == hasRunningUnpausedTransfers) return;
        _preventingSleep = hasRunningUnpausedTransfers;
        Apply(hasRunningUnpausedTransfers ? EsContinuous | EsSystemRequired : EsContinuous);
    }

    /// <summary>Unconditionally resets thread execution state to <c>ES_CONTINUOUS</c>.</summary>
    public void Release()
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _ = _dispatcher.BeginInvoke(Release);
            return;
        }
        _preventingSleep = false;
        Apply(EsContinuous);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release();
    }

    private void Apply(uint flags)
    {
        var sink = _sink ?? ExecutionStateSinkForTesting;
        if (sink is not null) sink(flags);
        else _ = SetThreadExecutionState(flags);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
}
