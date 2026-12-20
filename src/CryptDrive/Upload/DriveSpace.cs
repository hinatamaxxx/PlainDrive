using CryptDrive.Google;

namespace CryptDrive.Upload;

/// <summary>
/// Each Google account's space, as the settings' account page and the notification-area flyout show it (案A: one entry
/// per account, Fable E-13 / Sol P1-9): asked from Google once and kept for a few minutes (both show the same numbers),
/// in TB and GB like Google's own storage page. An answer is kept only for the very account and request it was asked for
/// (an account signed out or signed in again meanwhile never gets another's numbers), and a question has its own
/// deadline (a connection that silently drops never leaves "確認中…" for minutes).
/// </summary>
public static class DriveSpace
{
    private const long MB = 1L << 20;
    private const long GB = 1L << 30;
    private const long TB = 1L << 40;
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    /// <summary>How long a question waits for Google's answer.</summary>
    internal static TimeSpan Deadline { get; set; } = TimeSpan.FromSeconds(15);

    private sealed class Entry
    {
        public (long? Limit, long Usage)? Value;
        public DateTime At;
        public int Generation;
        public Task<(long? Limit, long Usage)>? Asking;
        public string? Error;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<GoogleAccountKey, Entry> Entries = new();
    /// <summary>For the tests: the space of every account, as if Google had just answered (nothing is asked).</summary>
    private static (long? Limit, long Usage)? _testing;
    private static bool _testingSet;

    /// <summary>The space last read from Google for the account; null before the first answer (or after signing out).</summary>
    public static (long? Limit, long Usage)? Last(GoogleAccountKey account)
    {
        lock (Gate)
        {
            if (_testingSet) return _testing;
            return Entries.TryGetValue(account, out var entry) ? entry.Value : null;
        }
    }

    /// <summary>Why the account's space could not be read the last time it was asked (null when it could, or before asking).</summary>
    public static string? Error(GoogleAccountKey account)
    {
        lock (Gate) return !_testingSet && Entries.TryGetValue(account, out var entry) ? entry.Error : null;
    }

    /// <summary>Whether a question of the account's space is under way.</summary>
    public static bool Asking(GoogleAccountKey account)
    {
        lock (Gate) return !_testingSet && Entries.TryGetValue(account, out var entry) && entry.Asking is not null;
    }

    /// <summary>
    /// The account's space, from Google when the last answer is older than a few minutes (or <paramref name="fresh"/> asks
    /// for it). One question per account at a time; its answer is kept only while the account is the same sign-in.
    /// </summary>
    public static async Task<(long? Limit, long Usage)> GetAsync(GoogleAccountSession account, bool fresh = false)
    {
        Task<(long? Limit, long Usage)> asking;
        int generation;
        lock (Gate)
        {
            if (_testingSet && _testing is { } testing) return testing;
            if (!Entries.TryGetValue(account.Key, out var entry)) Entries[account.Key] = entry = new Entry();
            generation = account.Generation;
            if (entry.Generation != generation) (entry.Value, entry.Asking, entry.Error, entry.Generation) = (null, null, null, generation);
            if (!fresh && entry.Value is { } last && DateTime.UtcNow - entry.At < Fresh) return last;
            asking = entry.Asking ??= AskAsync(account);
        }
        try
        {
            var space = await asking.ConfigureAwait(false);
            lock (Gate)
                // (kept only for the request and the sign-in it was asked for: a late answer of an earlier one is dropped)
                if (Entries.TryGetValue(account.Key, out var entry) && ReferenceEquals(entry.Asking, asking) && entry.Generation == generation)
                    (entry.Value, entry.At, entry.Error, entry.Asking) = (space, DateTime.UtcNow, null, null);
            return space;
        }
        catch (Exception error)
        {
            lock (Gate)
                if (Entries.TryGetValue(account.Key, out var entry) && ReferenceEquals(entry.Asking, asking))
                    (entry.Error, entry.Asking) = (error.Message, null);
            throw;
        }
    }

    // A cached estimate can allow an upload, but only a fresh response can reject it.
    internal static async Task<long?> InsufficientSpaceAsync(GoogleAccountSession account, long required, CancellationToken token = default)
    {
        if (required <= 0) return null;
        var cached = Last(account.Key);
        if (cached is { } space && (space.Limit is not > 0 || required <= Math.Max(0L, space.Limit.Value - space.Usage))) return null;
        try
        {
            var (limit, usage) = await GetAsync(account, fresh: true).WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            if (limit is not > 0) return null;
            var available = Math.Max(0L, limit.Value - usage);
            return required > available ? available : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private static async Task<(long? Limit, long Usage)> AskAsync(GoogleAccountSession account)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        try { return await GoogleDriveVaults.QuotaAsync(account, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            throw new GoogleUnreachableException(error);
        }
    }

    /// <summary>For the tests: the space of every account as if Google had just answered (null: none; nothing is asked).</summary>
    internal static void SetForTesting((long? Limit, long Usage)? space)
    {
        lock (Gate)
        {
            _testing = space;
            _testingSet = space is not null;
            Entries.Clear();
        }
    }

    /// <summary>The account signed out, or signed in again: its numbers are asked again (a question under way is dropped).</summary>
    public static void Forget(GoogleAccountKey account)
    {
        lock (Gate) Entries.Remove(account);
    }

    /// <summary>Every account's numbers are asked again.</summary>
    public static void ForgetAll()
    {
        lock (Gate) Entries.Clear();
    }

    /// <summary>"1.23 TB", "15 GB", "512 MB": TB from 1 TB, GB from 1 GB (1024-based, as Google and Explorer count).</summary>
    public static string Size(long bytes) => bytes switch
    {
        >= TB => $"{bytes / (double)TB:0.##} TB",
        >= GB => $"{bytes / (double)GB:0.#} GB",
        >= MB => $"{bytes / (double)MB:0} MB",
        _ => FileSizes.Format(bytes)
    };

    /// <summary>"1.23 TB 空き / 2 TB", or the space used when the account has no limit.</summary>
    public static string Summary(long? limit, long usage) => limit is { } total and > 0
        ? Loc.F("{0} 空き / {1}", Size(Math.Max(0, total - usage)), Size(total))
        : Loc.F("{0} 使用（容量の上限なし）", Size(usage));

    /// <summary>How full the account is, from 0 to 1 (0 without a limit).</summary>
    public static double Used(long? limit, long usage) => limit is { } total and > 0 ? Math.Clamp(usage / (double)total, 0, 1) : 0;
}
