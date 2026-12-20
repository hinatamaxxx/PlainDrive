namespace CryptDrive.Upload;

/// <summary>
/// How far a transfer is, in numbers: the file being sent, the bytes done and in all, the speed and the time left as
/// estimated, and the files done and in all. The queue sets it (<see cref="TransferJob.Progress"/>); the windows make
/// their texts from it and keep no count of their own.
/// </summary>
public sealed record TransferProgress(string? CurrentFile, long BytesDone, long BytesTotal, double BytesPerSecond, TimeSpan? Remaining, int ItemsDone, int ItemsTotal)
{
    public double Percent => BytesTotal > 0 ? Math.Clamp(BytesDone * 100.0 / BytesTotal, 0, 100)
        : ItemsTotal > 0 ? Math.Clamp(ItemsDone * 100.0 / ItemsTotal, 0, 100) : 0;
    public long BytesLeft => Math.Max(0, BytesTotal - BytesDone);
    public int ItemsLeft => Math.Max(0, ItemsTotal - ItemsDone);
}

/// <summary>
/// The speed and the time left, as Explorer's copy dialog estimates them: the speed is measured over the last few
/// seconds (not since the start, which would hide a slowdown for minutes) and smoothed, so that it and the time left
/// do not jump at every sample. The time is given with each sample (not read from a clock), so the estimate can be tested.
/// </summary>
public sealed class TransferEstimate
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(5);
    /// <summary>Less than this between the oldest kept sample and the newest: too short to measure a speed from.</summary>
    private static readonly TimeSpan MinimumSpan = TimeSpan.FromMilliseconds(500);
    private readonly TimeSpan _window;
    private readonly Queue<(TimeSpan At, long Bytes)> _samples = new();
    private TimeSpan _lastAt;
    private double _speed;
    private bool _measured;

    public TransferEstimate(TimeSpan? window = null)
    {
        _window = window ?? DefaultWindow;
        _samples.Enqueue((TimeSpan.Zero, 0));
    }

    /// <summary>Bytes per second over the measuring window, smoothed; 0 until half a second was measured.</summary>
    public double BytesPerSecond => _speed;

    /// <summary>
    /// Starts a fresh measuring window from (<paramref name="elapsed"/>, <paramref name="bytesDone"/>) while keeping
    /// the smoothed speed already measured (so resuming after a pause neither drops to 0 nor spikes on buffered bytes).
    /// </summary>
    public void ResetWindow(TimeSpan elapsed, long bytesDone)
    {
        if (elapsed < _lastAt) elapsed = _lastAt;
        _samples.Clear();
        _samples.Enqueue((elapsed, bytesDone));
        _lastAt = elapsed;
    }

    /// <summary>Records that <paramref name="bytesDone"/> bytes were done <paramref name="elapsed"/> after the start.</summary>
    public void Sample(TimeSpan elapsed, long bytesDone)
    {
        if (elapsed < _lastAt) elapsed = _lastAt;
        _lastAt = elapsed;
        _samples.Enqueue((elapsed, bytesDone));
        // The oldest sample kept is the one just outside the window, so the span measured is at least the window once that long.
        while (_samples.Count > 2 && elapsed - _samples.ElementAt(1).At >= _window) _samples.Dequeue();
        var (firstAt, firstBytes) = _samples.Peek();
        var span = elapsed - firstAt;
        if (span < MinimumSpan) return;
        var current = Math.Max(0, bytesDone - firstBytes) / span.TotalSeconds;
        _speed = _measured ? _speed * 0.7 + current * 0.3 : current;
        _measured = true;
    }

    /// <summary>The time left for <paramref name="bytesLeft"/> bytes at the speed measured; null while there is none to go by.</summary>
    public TimeSpan? Remaining(long bytesLeft)
    {
        if (!_measured || _speed <= 0) return null;
        var seconds = Math.Max(0, bytesLeft) / _speed;
        return seconds >= TimeSpan.FromDays(100).TotalSeconds ? TimeSpan.FromDays(100) : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// The time left as Explorer words it, in steps of 5 seconds: "計算しています…" while unknown, "約 15 秒", "約 2 分 30 秒",
    /// "約 1 時間 5 分", "1 日以上".
    /// </summary>
    public static string FormatRemaining(TimeSpan? remaining)
    {
        if (remaining is not { } left) return Loc.T("計算しています…");
        var seconds = (long)Math.Ceiling(left.TotalSeconds / 5) * 5;
        if (seconds >= 86400) return Loc.T("1 日以上");
        var hours = seconds / 3600;
        var minutes = seconds % 3600 / 60;
        seconds %= 60;
        if (hours > 0) return minutes == 0 ? Loc.F("約 {0} 時間", hours) : Loc.F("約 {0} 時間 {1} 分", hours, minutes);
        if (minutes > 0) return seconds == 0 ? Loc.F("約 {0} 分", minutes) : Loc.F("約 {0} 分 {1} 秒", minutes, seconds);
        return Loc.F("約 {0} 秒", Math.Max(5, seconds));
    }
}
