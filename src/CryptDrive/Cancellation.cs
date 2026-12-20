namespace CryptDrive;

/// <summary>
/// Why something stopped with an <see cref="OperationCanceledException"/>. .NET reports two different things with that
/// one exception: a caller that called the work off (its own token is cancelled), and a request that got no answer in
/// time (<see cref="System.Net.Http.HttpClient"/>'s timeout throws a <see cref="TaskCanceledException"/> whose token is
/// nobody's). Treating the second as the first made a sync loop end for good, an upload be dropped without a retry and
/// a transfer say "中止しました" that nobody stopped. So every place that catches a cancellation asks here which one it
/// is, with the token it owns: only <see cref="IsRequested"/> is "the user (or shutdown) stopped this"; a
/// <see cref="IsTimeout"/> is a failure of the connection, to be retried or reported like any other.
/// (ArchitectureInvariantTests refuses a bare <c>catch (OperationCanceledException)</c> in the sync and transfer code.)
/// </summary>
public static class Cancellation
{
    /// <summary>The work was called off by the owner of <paramref name="token"/> (the user, a lock, the app closing).</summary>
    public static bool IsRequested(Exception error, CancellationToken token) =>
        error is OperationCanceledException && token.IsCancellationRequested;

    /// <summary>The work was called off through one of the tokens the catching code answers to.</summary>
    public static bool IsRequested(Exception error, CancellationToken first, CancellationToken second) =>
        error is OperationCanceledException && (first.IsCancellationRequested || second.IsCancellationRequested);

    /// <summary>
    /// A cancellation nobody asked for: a request that got no answer in time (HttpClient's timeout, a token request that
    /// timed out). A failure of the connection, not a stop.
    /// </summary>
    public static bool IsTimeout(Exception error, CancellationToken token) =>
        error is OperationCanceledException && !token.IsCancellationRequested;

    /// <summary>As <see cref="IsTimeout(Exception, CancellationToken)"/>, for code that answers to two tokens.</summary>
    public static bool IsTimeout(Exception error, CancellationToken first, CancellationToken second) =>
        error is OperationCanceledException && !first.IsCancellationRequested && !second.IsCancellationRequested;

    /// <summary>
    /// The error a timeout is reported as where callers tell failures by type (<see cref="IOException"/>: retried, shown
    /// as a failure): "Google ドライブに接続できませんでした。もう一度お試しください。", with the timeout inside.
    /// </summary>
    public static IOException AsFailure(OperationCanceledException timeout) =>
        new(Loc.T("Google ドライブに接続できませんでした。もう一度お試しください。"), timeout);
}
