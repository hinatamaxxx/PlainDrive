using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace CryptDrive.Google;

/// <summary>
/// A file or folder in Google Drive. <see cref="Trashed"/> is Drive's own word for "in the trash, itself or through a
/// folder above it" (an answer to a change can say so: what was written landed where no vault shows it).
/// <see cref="Md5Checksum"/> is Drive's checksum of a file's bytes (none for a folder): two items of one name whose
/// checksums differ are two different files, and a file whose checksum changed is another revision of it.
/// <see cref="OwnedByMe"/> is whether the signed-in account owns the item (null when Drive did not say): a vault folder
/// someone else shared is not taken for one's own (sec-opus N6).
/// <para>
/// <see cref="Version"/> is Drive's <c>version</c>: it goes up with every change of the item on Google's side (its
/// content, name, folder, trash). <see cref="HeadRevisionId"/> is Drive's <c>headRevisionId</c>: the revision of a
/// binary file's content, which never changes once made (each <c>PATCH</c> upload creates a new revision and preserves
/// prior revisions on Drive). A read bound to it (<see cref="DriveApi.ReadAsync"/> with a revision) reads that content
/// to its end, whatever is written meanwhile (contract C). Null for a folder, and where Drive does not give one.
/// </para>
/// </summary>
public sealed record DriveItem(string Id, string Name, bool IsFolder, long Size, DateTime ModifiedUtc, string? ParentId, bool Trashed = false, string? Md5Checksum = null, bool? OwnedByMe = null,
    long? Version = null, string? HeadRevisionId = null, string? MimeType = null, DateTime? CreatedUtc = null, string? WebViewLink = null);

/// <summary>
/// The file read is no longer the one its reader began with (its whole size, as Google states it with the bytes, is
/// another): the reader starts again from the file as it is now, never going on with bytes of two revisions.
/// </summary>
public sealed class DriveItemChangedException(string id, long expectedSize, long actualSize)
    : IOException($"The Drive file {id} changed while it was read ({expectedSize} bytes expected, {actualSize} there).")
{
    public long ActualSize { get; } = actualSize;
}

/// <summary>One of Drive's limits was reached (uploads a day, storage): trying again before <see cref="WaitBeforeRetry"/> is pointless.</summary>
public sealed class DriveLimitException(string message, TimeSpan waitBeforeRetry, HttpStatusCode status = HttpStatusCode.Forbidden, string? reason = null)
    : DriveApiException(message, status, reason)
{
    public TimeSpan WaitBeforeRetry { get; } = waitBeforeRetry;
}

/// <summary>Google Drive answered with an error: its HTTP status and Google's reason ("rateLimitExceeded", …) are kept for the caller.</summary>
public class DriveApiException(string message, HttpStatusCode status, string? reason) : IOException(message)
{
    public HttpStatusCode StatusCode { get; } = status;
    public string? Reason { get; } = reason;
}

/// <summary>
/// A request that makes something new got no answer, though Google may have carried it out (the connection dropped
/// after it was sent, no answer in time, a 5xx). Such a request is never simply sent again (that made two folders, two
/// files of one name): whoever sent it first looks whether what it asked for is there (<see cref="DriveApi"/>'s
/// CreateOnceAsync), and sends it again only when it is not.
/// </summary>
public sealed class DriveOutcomeUnknownException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>A change Google Drive reports (see <see cref="DriveApi.ChangesAsync"/>).</summary>
public sealed record DriveChange(string FileId, bool Removed, DriveItem? Item);

/// <summary>A stored binary content revision reported by Google Drive <c>revisions.list</c>.</summary>
public sealed record DriveRevision(string Id, string? Md5Checksum, long Size, DateTime ModifiedUtc);

/// <summary>
/// The parts of the Google Drive API (v3) CryptDrive uses, signed in with <see cref="GoogleAuth"/>. Busy answers (429,
/// 403 rate limits, 5xx) are retried with growing waits, as Google asks. An access token Google refuses (401) before it
/// was due to expire is reported to <paramref name="rejectAccessToken"/> (which drops it) and the request is sent once
/// more with a fresh one.
/// </summary>
public sealed class DriveApi(Func<CancellationToken, Task<string>> accessToken, HttpMessageHandler? handler = null, Action<string>? rejectAccessToken = null)
{
    public const string FolderType = "application/vnd.google-apps.folder";
    private const string Base = "https://www.googleapis.com/drive/v3";
    private const string UploadBase = "https://www.googleapis.com/upload/drive/v3";
    private const string ItemFields = "id,name,mimeType,size,createdTime,modifiedTime,parents,trashed,md5Checksum,ownedByMe,version,headRevisionId,webViewLink";

    /// <summary>Chunks of a resumable upload: a multiple of 256 KiB, as Google requires (16 MiB balances LOH memory and Google's 308 turn-around overhead).</summary>
    public const int UploadChunk = 16 * 1024 * 1024;
    /// <summary>Resumable upload chunk size for this instance (overridable in simulation tests to keep payloads small).</summary>
    internal int ChunkSize { get; init; } = UploadChunk;
    /// <summary>
    /// One connection pool for every account's DriveApi (案A, Fable M-16): each account has its own instance (its own
    /// bearer, <see cref="GoogleAccountSession.Api"/>), never its own pool; the handler is never disposed with a client.
    /// </summary>
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15),
        EnableMultipleHttp2Connections = true,
        InitialHttp2StreamWindowSize = 8 * 1024 * 1024
    };
    private readonly HttpClient Http = new(handler ?? SharedHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromMinutes(10),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    /// <summary>Idle timeout for response body reads (shortened in tests).</summary>
    internal TimeSpan BodyIdleTimeout { get; init; } = TimeSpan.FromSeconds(45);

    private async Task<string> ReadStringIdleAsync(HttpContent content, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(BodyIdleTimeout);
        try { return await content.ReadAsStringAsync(idle.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && idle.IsCancellationRequested)
        {
            throw new IOException("Google Drive response body timed out.", error);
        }
    }

    private async ValueTask<int> ReadStreamIdleAsync(Stream stream, Memory<byte> destination, CancellationTokenSource idle, CancellationToken token)
    {
        idle.CancelAfter(BodyIdleTimeout);
        try { return await stream.ReadAsync(destination, idle.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && idle.IsCancellationRequested)
        {
            throw new IOException("Google Drive stream read timed out.", error);
        }
    }

    private static long _requests, _retries;

    /// <summary>Requests sent to Google so far, and how many were tries again after a busy answer or a dropped connection (for the log).</summary>
    public static (long Requests, long Retries) Counts => (Interlocked.Read(ref _requests), Interlocked.Read(ref _retries));

    /// <summary>The first wait before trying again; it doubles each time (shortened in tests).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    // ---------------------------------------------------------------- admission (post-audit P0-1a)

    /// <summary>
    /// The account session this API is the Drive of (null: a token-only client, such as a sign-in's check of its new
    /// bearer). With one, every operation keeps the admission it began with (<see cref="InOperationAsync"/>) from its
    /// first request to its last result: the session signed in again, signed out or needing a sign-in meanwhile, nothing
    /// more is sent and nothing it got is used (<see cref="GoogleSessionChangedException"/>).
    /// </summary>
    internal GoogleAccountSession? Session { get; init; }

    private readonly AsyncLocal<(GoogleAccountSession.Admission Admission, CancellationToken Token)?> _operation = new();

    /// <summary>
    /// Runs one Drive operation under one admission of <see cref="Session"/>: a nested operation goes on with its outer
    /// one's; the admission's end cancels the work, and is reported as <see cref="GoogleSessionChangedException"/> (never
    /// retried, never taken for the caller's cancellation).
    /// </summary>
    internal async Task<T> InOperationAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken caller)
    {
        if (Session is not { } owner) return await work(caller).ConfigureAwait(false);
        if (_operation.Value is { } parent)
        {
            if (caller == parent.Token || !caller.CanBeCanceled) return await work(parent.Token).ConfigureAwait(false);
            using var child = CancellationTokenSource.CreateLinkedTokenSource(caller, parent.Token);
            return await work(child.Token).ConfigureAwait(false);
        }
        var admitted = owner.CaptureAdmission();
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(caller, admitted.Ended);
        _operation.Value = (admitted, scope.Token);
        try
        {
            var result = await work(scope.Token).ConfigureAwait(false);
            return Admit(() => result);
        }
        catch (Exception error) when (error is not GoogleSessionChangedException && !caller.IsCancellationRequested && admitted.Ended.IsCancellationRequested)
        {
            // (whatever the work met once its admission ended, it ended for that: the sign-in changed)
            throw new GoogleSessionChangedException();
        }
        finally { _operation.Value = null; }
    }

    /// <summary>Runs <paramref name="action"/> only while the operation's admission is still the session's (else <see cref="GoogleSessionChangedException"/>).</summary>
    private T Admit<T>(Func<T> action)
    {
        if (Session is not { } owner) return action();
        if (_operation.Value is { } current && owner.TryAdmit(current.Admission, action, out var result)) return result;
        throw new GoogleSessionChangedException();
    }

    /// <summary>Whether the operation's admission is still the session's (always, for a token-only client).</summary>
    private bool Admitted() =>
        Session is not { } owner || _operation.Value is { } current && owner.TryAdmit(current.Admission, () => true, out _);

    private static bool IsUploadEndpoint(Uri? uri) =>
        uri is not null && uri.AbsoluteUri.StartsWith(UploadBase, StringComparison.OrdinalIgnoreCase);

    /// <summary>Dispatches a request only while the operation is admitted (the check and the dispatch as one).</summary>
    private Task<HttpResponseMessage> SendAdmittedAsync(HttpRequestMessage request, CancellationToken token, bool forceHttp11 = false)
    {
        var useHttp11 = forceHttp11 || IsUploadEndpoint(request.RequestUri);
        if (useHttp11)
        {
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
        else
        {
            request.Version = Http.DefaultRequestVersion;
            request.VersionPolicy = Http.DefaultVersionPolicy;
        }
        return Admit(() => Count(Http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token));
    }

    private static DriveItem ToItem(JsonNode file) => new(
        (string)file["id"]!, (string?)file["name"] ?? "", (string?)file["mimeType"] == FolderType,
        long.TryParse((string?)file["size"], out var size) ? size : 0,
        // (Drive's RFC 3339 time, read the same whatever this PC's region and calendar are)
        DateTime.TryParse((string?)file["modifiedTime"], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var modified) ? modified : DateTime.MinValue,
        file["parents"]?.AsArray().FirstOrDefault()?.GetValue<string>(),
        (bool?)file["trashed"] == true,
        (string?)file["md5Checksum"] is { Length: > 0 } md5 ? md5 : null,
        (bool?)file["ownedByMe"],
        long.TryParse((string?)file["version"] ?? file["version"]?.ToString(), out var version) ? version : null,
        (string?)file["headRevisionId"] is { Length: > 0 } head ? head : null,
        (string?)file["mimeType"] is { Length: > 0 } mimeType ? mimeType : null,
        DateTime.TryParse((string?)file["createdTime"], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var created) ? created : null,
        (string?)file["webViewLink"] is { Length: > 0 } webViewLink ? webViewLink : null);

    /// <summary>Sends a request made fresh for each try (with the access token), retrying while Google is busy.</summary>
    /// <param name="allow">A status besides success that is an answer of its own to the caller (404 for "no such item", 416 for "past the end").</param>
    /// <param name="once">
    /// The request makes something new (it is not idempotent): when it may have been carried out without its answer
    /// arriving, it is not sent again here; <see cref="DriveOutcomeUnknownException"/> tells the caller to look first.
    /// </param>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, CancellationToken token, HttpStatusCode? allow = null, bool once = false, Func<CancellationToken, Task>? beforeRetry = null)
    {
        var renewedToken = false;
        for (var attempt = 0; ; attempt++)
        {
            ThrowIfRecentlyOffline();
            // (no bearer is asked for an operation whose sign-in changed meanwhile, post-audit P0-1a)
            Admit(() => true);
            using var request = create();
            var bearer = await accessToken(token).ConfigureAwait(false);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            HttpResponseMessage response;
            try { response = await SendAdmittedAsync(request, token).ConfigureAwait(false); }
            catch (HttpRequestException error) when (NoNetwork(error))
            {
                // Only a connection that actually failed counts (a VPN such as Tailscale or WireGuard can make Windows say
                // "no network" while Google is reachable): a short pause, so a burst of reads fails at once.
                Volatile.Write(ref _offlineUntilTick, Environment.TickCount64 + (long)OfflineFor.TotalMilliseconds);
                throw new IOException(OfflineMessage, error);
            }
            catch (Exception error) when (once && Transient(error, token))
            {
                throw new DriveOutcomeUnknownException(Loc.T("Google ドライブに接続できませんでした。もう一度お試しください。"), error);
            }
            // A dropped connection, or no answer in time (not a cancellation): try again.
            catch (Exception error) when (attempt < 5 && Transient(error, token))
            {
                await Backoff(attempt, token).ConfigureAwait(false);
                if (beforeRetry is not null) await beforeRetry(token).ConfigureAwait(false);
                continue;
            }
            catch (OperationCanceledException error) when (Cancellation.IsTimeout(error, token)) { throw Cancellation.AsFailure(error); }
            // (an answer that came after the sign-in changed is not looked at)
            if (!Admitted())
            {
                response.Dispose();
                throw new GoogleSessionChangedException();
            }
            if (response.IsSuccessStatusCode || (int)response.StatusCode == 308 || (allow is { } allowed && response.StatusCode == allowed)) return response;
            string body;
            try { body = await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false); }
            catch { response.Dispose(); throw; }
            var busy = Busy(response.StatusCode, body);
            response.Dispose();
            // The access token was refused before it was due to expire (revoked, or the clock is off): dropped, and the
            // request is sent once more with a fresh one.
            if (response.StatusCode == HttpStatusCode.Unauthorized && !renewedToken && rejectAccessToken is not null)
            {
                renewedToken = true;
                // (the bearer is dropped for the admission it was refused under only)
                Admit(() =>
                {
                    rejectAccessToken(bearer);
                    return true;
                });
                if (beforeRetry is not null) await beforeRetry(token).ConfigureAwait(false);
                continue;
            }
            // (a 5xx to a request that makes something new: Google may have made it all the same)
            if (once && (int)response.StatusCode >= 500) throw new DriveOutcomeUnknownException(Loc.F("{0}（{1}）：{2}", Loc.T("Google ドライブの操作に失敗しました"), (int)response.StatusCode, Message(body)));
            if (busy && attempt < 6)
            {
                await Backoff(attempt, token).ConfigureAwait(false);
                if (beforeRetry is not null) await beforeRetry(token).ConfigureAwait(false);
                continue;
            }
            throw Failure(Loc.T("Google ドライブの操作に失敗しました"), response.StatusCode, body);
        }
    }

    public static string OfflineMessage => Loc.T("インターネットにつながっていないため、Google ドライブを使えません。");

    /// <summary>How long requests fail at once after a connection found no network (unless Windows says it is back sooner).</summary>
    private static readonly TimeSpan OfflineFor = TimeSpan.FromSeconds(5);
    private static long _offlineUntilTick;

    static DriveApi() => System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (_, e) => { if (e.IsAvailable) Volatile.Write(ref _offlineUntilTick, 0); };

    /// <summary>
    /// A connection failed for want of network moments ago: fails at once rather than after the retries, so opening an
    /// online-only file without network says so right away. What Windows thinks of the network is not asked (it is
    /// wrong behind some VPNs): every request is tried.
    /// </summary>
    private static void ThrowIfRecentlyOffline()
    {
        var until = Volatile.Read(ref _offlineUntilTick);
        if (until != 0 && Environment.TickCount64 < until) throw new IOException(OfflineMessage);
    }

    /// <summary>Whether an answer means "busy, try again later" (429, 5xx, a rate limit in a 403).</summary>
    internal static bool Busy(HttpStatusCode status, string body) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout ||
        status == HttpStatusCode.Forbidden && (body.Contains("rateLimitExceeded", StringComparison.Ordinal) || body.Contains("RateLimitExceeded", StringComparison.Ordinal));

    private static bool NoNetwork(HttpRequestException error) =>
        error.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound
            or System.Net.Sockets.SocketError.TryAgain or System.Net.Sockets.SocketError.NetworkUnreachable or System.Net.Sockets.SocketError.NetworkDown };

    /// <summary>
    /// An error Google answered with, said in Japanese when it is one of Drive's limits (it would not pass by trying
    /// again soon).
    /// </summary>
    internal static DriveApiException Failure(string what, HttpStatusCode status, string body) => Reason(body) switch
    {
        "uploadLimitExceeded" => new DriveLimitException(Loc.T("Google ドライブの1日のアップロード上限（750GB）に達しました。24時間ほど待つと再びアップロードできます。送信済みのファイルはそのまま残ります。"), TimeSpan.FromHours(1), status, "uploadLimitExceeded"),
        "storageQuotaExceeded" => new DriveLimitException(Loc.T("Google ドライブの容量がいっぱいです。Google ドライブで空きを作るか容量を増やしてから、もう一度アップロードしてください。"), TimeSpan.FromMinutes(10), status, "storageQuotaExceeded"),
        "dailyLimitExceeded" => new DriveLimitException(Loc.T("Google Cloud プロジェクトの1日の利用上限に達しました。明日になると再び使えます。"), TimeSpan.FromHours(1), status, "dailyLimitExceeded"),
        "downloadQuotaExceeded" => new DriveLimitException(Loc.T("Google ドライブのダウンロード上限（短時間の転送制限）に達しました。しばらく時間を置いてからもう一度お試しください。"), TimeSpan.FromMinutes(30), status, "downloadQuotaExceeded"),
        "cannotDownloadAbusiveFile" => new DriveApiException(Loc.T("Google ドライブのセキュリティ警告によりダウンロードが制限されました。必要な場合はブラウザー版 Google ドライブで警告内容を確認のうえ取得してください。"), status, "cannotDownloadAbusiveFile"),
        var reason => new DriveApiException(Loc.F("{0}（{1}）：{2}", what, (int)status, Message(body)), status, reason)
    };

    /// <summary>The reason Google gives for an error, such as "uploadLimitExceeded".</summary>
    private static string? Reason(string body)
    {
        try { return (string?)JsonNode.Parse(body)?["error"]?["errors"]?[0]?["reason"]; }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    private Task Backoff(int attempt, CancellationToken token)
    {
        Interlocked.Increment(ref _retries);
        return Task.Delay(TimeSpan.FromMilliseconds(Math.Min(32000, RetryDelay.TotalMilliseconds * Math.Pow(2, attempt)) + Random.Shared.Next((int)RetryDelay.TotalMilliseconds + 1)), token);
    }

    private static HttpClient Count(HttpClient http)
    {
        Interlocked.Increment(ref _requests);
        return http;
    }

    /// <summary>
    /// A dropped connection, or no answer in time. HttpClient reports its own timeout as a
    /// <see cref="TaskCanceledException"/>: only one whose caller did not call the request off is a timeout
    /// (<see cref="Cancellation.IsTimeout"/>), and is tried again.
    /// </summary>
    private static bool Transient(Exception error, CancellationToken token) =>
        error is HttpRequestException || Cancellation.IsTimeout(error, token);

    private static string Message(string body)
    {
        try { return (string?)JsonNode.Parse(body)?["error"]?["message"] ?? Short(body); }
        // (an answer that is no JSON, or JSON of another shape — "error" as a string, an array: its first characters)
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException) { return Short(body); }
    }

    private static string Short(string body) => body.Length > 200 ? body[..200] : body;

    private async Task<JsonNode> JsonAsync(Func<HttpRequestMessage> create, CancellationToken token)
    {
        using var response = await SendAsync(create, token).ConfigureAwait(false);
        return JsonNode.Parse(await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false))!;
    }

    /// <summary>How often a request that makes something new is sent again, each time only after a look found it not made.</summary>
    private const int CreateRetries = 5;

    /// <summary>
    /// Sends a request that makes something new (a folder, a file, a copy, a move to another folder) so that it is made
    /// once. When no answer comes although Google may have carried it out, <paramref name="alreadyMade"/> looks whether
    /// the thing is there: found, it is the answer (nothing is made twice); not found, the request goes again.
    /// </summary>
    private async Task<DriveItem> CreateOnceAsync(Func<HttpRequestMessage> create, Func<CancellationToken, Task<DriveItem?>> alreadyMade, CancellationToken token, Func<CancellationToken, Task>? beforeRetry = null) =>
        (await CreateOnceTrackedAsync(create, alreadyMade, token, beforeRetry).ConfigureAwait(false)).Item;

    private Task<(DriveItem Item, bool CreatedDirectly)> CreateOnceTrackedAsync(Func<HttpRequestMessage> create, Func<CancellationToken, Task<DriveItem?>> alreadyMade, CancellationToken token, Func<CancellationToken, Task>? beforeRetry = null) =>
        InOperationAsync(ct => CreateOnceCoreAsync(create, alreadyMade, ct, beforeRetry), token);

    private async Task<(DriveItem Item, bool CreatedDirectly)> CreateOnceCoreAsync(Func<HttpRequestMessage> create, Func<CancellationToken, Task<DriveItem?>> alreadyMade, CancellationToken token, Func<CancellationToken, Task>? beforeRetry)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(create, token, once: true, beforeRetry: beforeRetry).ConfigureAwait(false);
                return (ToItem(JsonNode.Parse(await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false))!), true);
            }
            catch (Exception error) when (attempt < CreateRetries && (error is DriveOutcomeUnknownException || (error is IOException and not DriveApiException and not Vault.StorageConflictException) || Transient(error, token)))
            {
                await Backoff(attempt, token).ConfigureAwait(false);
                // (the look is a read, retried as any read; when it fails too, the caller forgets what it knew of the name)
                if (await alreadyMade(token).ConfigureAwait(false) is { } made) return (made, false);
            }
        }
    }

    private static DriveItem? NewestOf(IEnumerable<DriveItem> items) =>
        items.OrderByDescending(item => item.ModifiedUtc).ThenBy(item => item.Id, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>Drive's checksum of a file holding <paramref name="bytes"/> (MD5 in lowercase hex; an identity of the content, not a protection).</summary>
    internal static string Md5Of(ReadOnlySpan<byte> bytes) => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes)).ToLowerInvariant();

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("'", "\\'");

    private const string AllDrives = "supportsAllDrives=true&includeItemsFromAllDrives=true";

    /// <summary>The children of a folder (not trashed).</summary>
    public Task<IReadOnlyList<DriveItem>> ListAsync(string folderId, CancellationToken token, string? name = null) =>
        QueryAsync($"'{Escape(folderId)}' in parents and trashed = false" + (name is null ? "" : $" and name = '{Escape(name)}'"), token);

    /// <summary>Every item a files.list query finds (all its pages).</summary>
    private Task<IReadOnlyList<DriveItem>> QueryAsync(string query, CancellationToken token) =>
        InOperationAsync(ct => QueryCoreAsync(query, ct), token);

    private async Task<IReadOnlyList<DriveItem>> QueryCoreAsync(string query, CancellationToken token)
    {
        var items = new List<DriveItem>();
        string? page = null;
        do
        {
            var url = $"{Base}/files?q={Uri.EscapeDataString(query)}&fields=nextPageToken,files({ItemFields})&pageSize=1000&{AllDrives}" +
                      (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            var json = await JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, url), token).ConfigureAwait(false);
            items.AddRange(json["files"]!.AsArray().Select(file => ToItem(file!)));
            page = (string?)json["nextPageToken"];
        } while (page is not null);
        return items;
    }

    /// <summary>Folders asked about in one files.list query (<see cref="ListParentsAsync"/>): the query stays well within Google's length.</summary>
    public const int ParentsPerQuery = 50;

    /// <summary>Queries of <see cref="ListParentsAsync"/> sent side by side.</summary>
    private const int ParentQueriesAtOnce = 4;

    /// <summary>
    /// The children (not trashed) of many folders at once: up to <see cref="ParentsPerQuery"/> folders per files.list
    /// query ("trashed = false and ('a' in parents or 'b' in parents …)"), a few queries side by side, each read to its
    /// last page. A vault's thousands of encrypted folders are so listed in a handful of requests instead of one each.
    /// Every folder asked about has its entry in the answer (empty when it holds nothing).
    /// </summary>
    public Task<Dictionary<string, List<DriveItem>>> ListParentsAsync(IReadOnlyList<string> parentIds, CancellationToken token) =>
        InOperationAsync(ct => ListParentsCoreAsync(parentIds, ct), token);

    private async Task<Dictionary<string, List<DriveItem>>> ListParentsCoreAsync(IReadOnlyList<string> parentIds, CancellationToken token)
    {
        var ids = parentIds.Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var children = ids.ToDictionary(id => id, _ => new List<DriveItem>(), StringComparer.Ordinal);
        if (ids.Count == 0) return children;
        var chunks = ids.Chunk(ParentsPerQuery).ToArray();
        var found = new IReadOnlyList<DriveItem>[chunks.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, chunks.Length), new ParallelOptions { MaxDegreeOfParallelism = ParentQueriesAtOnce, CancellationToken = token },
            async (index, cancellation) => found[index] = await QueryAsync(
                "trashed = false and (" + string.Join(" or ", chunks[index].Select(id => $"'{Escape(id)}' in parents")) + ")", cancellation).ConfigureAwait(false)).ConfigureAwait(false);
        foreach (var item in found.SelectMany(items => items))
            if (item.ParentId is { } parent && children.TryGetValue(parent, out var list)) list.Add(item);
        return children;
    }

    public async Task<DriveItem?> GetAsync(string id, CancellationToken token) =>
        await GetIncludingTrashAsync(id, token).ConfigureAwait(false) is { Trashed: false } item ? item : null;

    /// <summary>The item by its id as Drive has it now, also when it is in the trash (<see cref="DriveItem.Trashed"/>); null when there is none.</summary>
    public Task<DriveItem?> GetIncludingTrashAsync(string id, CancellationToken token) =>
        InOperationAsync(ct => GetIncludingTrashCoreAsync(id, ct), token);

    private async Task<DriveItem?> GetIncludingTrashCoreAsync(string id, CancellationToken token)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Base}/files/{Uri.EscapeDataString(id)}?fields={ItemFields}&supportsAllDrives=true"), token, HttpStatusCode.NotFound).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        return ToItem(JsonNode.Parse(await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false))!);
    }

    /// <summary>How often the rest of a range is asked for again after its bytes stopped arriving half way.</summary>
    private const int BodyRetries = 4;

    /// <summary>
    /// Reads up to <paramref name="destination"/>.Length bytes of a file from <paramref name="offset"/>; fewer only at
    /// the end of the file (0 past it). A connection that drops while the bytes arrive is no failure of the whole read:
    /// the rest of the range is asked for again from where it stopped (a few times, with growing waits), and
    /// <paramref name="received"/> hears of every byte once.
    /// </summary>
    /// <param name="received">Told of the bytes as they arrive (so a waiting reader can tell the transfer is moving).</param>
    /// <param name="expectedSize">
    /// The file's whole size as the reader knows it. Google states the whole size with every range ("Content-Range:
    /// bytes a-b/total"): another total means the file was replaced since the reader looked, and
    /// <see cref="DriveItemChangedException"/> is thrown before a byte of it is handed out. And a read that reaches
    /// the end as the reader knows it asks for one byte more: a byte that comes means the file is longer now (also
    /// where no whole size is stated). So a file that grew is never read as "all of it" up to its old end (which
    /// Cryptomator's format could not tell, when the old end fell on a chunk boundary).
    /// </param>
    /// <param name="revisionId">
    /// The revision of the file's content to read (<see cref="DriveItem.HeadRevisionId"/> when it was looked at): every
    /// range of a reading is of that one content, whatever was written since (files/{id}/revisions/{revision}). Gone
    /// from Drive meanwhile: 404 (<see cref="DriveApiException"/>), never another revision's bytes.
    /// </param>
    public Task<int> ReadAsync(string id, long offset, Memory<byte> destination, CancellationToken token, Action<int>? received = null, long? expectedSize = null, string? revisionId = null) =>
        InOperationAsync(ct => ReadCoreAsync(id, offset, destination, ct, received, expectedSize, revisionId), token);

    private async Task<int> ReadCoreAsync(string id, long offset, Memory<byte> destination, CancellationToken token, Action<int>? received, long? expectedSize, string? revisionId)
    {
        if (destination.Length == 0) return 0;
        var total = 0;
        var probe = expectedSize is { } end && offset + destination.Length >= end;
        var last = offset + destination.Length - 1 + (probe ? 1 : 0);
        for (var attempt = 0; ; attempt++)
        {
            var from = offset + total;
            using var response = await SendAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, revisionId is null
                    ? $"{Base}/files/{Uri.EscapeDataString(id)}?alt=media&supportsAllDrives=true"
                    : $"{Base}/files/{Uri.EscapeDataString(id)}/revisions/{Uri.EscapeDataString(revisionId)}?alt=media&supportsAllDrives=true");
                request.Headers.Range = new RangeHeaderValue(from, last);
                return request;
            }, token, HttpStatusCode.RequestedRangeNotSatisfiable).ConfigureAwait(false);
            var whole = response.Content.Headers.ContentRange?.Length;
            if (expectedSize is { } expected && whole is { } actual && actual != expected) throw new DriveItemChangedException(id, expected, actual);
            // Past the end of the file as it is now: nothing more to read.
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) return total;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                // (a whole file sent for a range that does not start at its beginning: the bytes before the range are
                // passed over, never handed out as the range's)
                if (response.StatusCode == HttpStatusCode.OK && from > 0) await SkipAsync(stream, from, idle, token).ConfigureAwait(false);
                int read;
                while (total < destination.Length && (read = await ReadStreamIdleAsync(stream, destination[total..], idle, token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    received?.Invoke(read);
                }
                if (expectedSize is { } exp && offset + total > exp)
                    throw new DriveItemChangedException(id, exp, offset + total);
                // (the one byte past the end the reader knows: there is none, unless the file grew)
                if (probe && total == destination.Length && await ReadStreamIdleAsync(stream, new byte[1], idle, token).ConfigureAwait(false) > 0)
                    throw new DriveItemChangedException(id, expectedSize!.Value, expectedSize.Value + 1);
                return total;
            }
            // The connection dropped while the bytes arrived (not a cancellation): the rest is asked for again.
            catch (Exception error) when (attempt < BodyRetries && total < destination.Length && (error is IOException and not DriveApiException || Transient(error, token)))
            {
                await Backoff(attempt, token).ConfigureAwait(false);
            }
        }
    }

    private async Task SkipAsync(Stream stream, long count, CancellationTokenSource idle, CancellationToken token)
    {
        var buffer = new byte[(int)Math.Min(count, 81920)];
        while (count > 0)
        {
            var read = await ReadStreamIdleAsync(stream, buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), idle, token).ConfigureAwait(false);
            if (read == 0) throw new IOException("The Drive file ended before the range asked for.");
            count -= read;
        }
    }

    /// <summary>
    /// A whole (small) file as it is now, whatever size was remembered for it: at most <paramref name="maxBytes"/>, a
    /// larger file is refused (<see cref="IOException"/>) rather than read into memory.
    /// </summary>
    public Task<byte[]> ReadAllAsync(string id, int maxBytes, CancellationToken token) =>
        InOperationAsync(ct => ReadAllCoreAsync(id, maxBytes, ct), token);

    private async Task<byte[]> ReadAllCoreAsync(string id, int maxBytes, CancellationToken token)
    {
        // (one byte more than allowed is asked for: a file that fills it is too large, also where no whole size is stated)
        var buffer = new byte[Math.Min(maxBytes + 1L, 64 * 1024)];
        var total = 0;
        while (true)
        {
            var read = await ReadAsync(id, total, buffer.AsMemory(total), token).ConfigureAwait(false);
            total += read;
            if (total > maxBytes) throw new IOException($"The Drive file {id} is larger than the {maxBytes:N0} bytes a whole read takes.");
            if (total < buffer.Length) return buffer[..total];
            Array.Resize(ref buffer, (int)Math.Min(maxBytes + 1L, buffer.Length * 2L));
        }
    }

    /// <summary>
    /// Makes a folder. The caller has just asked that nothing has the name (see DriveVaultStorage's Asked): when the
    /// answer to the making is lost, a newly created non-trashed folder of the name found there (excluding any
    /// <paramref name="preExistingIds"/> already present before our create call) is the one made.
    /// </summary>
    public async Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken token, IReadOnlySet<string>? preExistingIds = null) =>
        (await CreateFolderTrackedAsync(parentId, name, token, preExistingIds).ConfigureAwait(false)).Item;

    /// <summary>
    /// Creates a Drive folder and reports whether the returned item was created directly by this call's POST
    /// (<c>CreatedDirectly == true</c>) versus adopted via retry name-lookup (<c>CreatedDirectly == false</c>),
    /// so rollback paths never trash a folder whose creation ownership is unverified.
    /// </summary>
    public Task<(DriveItem Item, bool CreatedDirectly)> CreateFolderTrackedAsync(string parentId, string name, CancellationToken token, IReadOnlySet<string>? preExistingIds = null)
    {
        var body = new JsonObject { ["name"] = name, ["mimeType"] = FolderType, ["parents"] = new JsonArray(parentId) }.ToJsonString();
        return CreateOnceTrackedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{Base}/files?fields={ItemFields}&supportsAllDrives=true")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, async look => NewestOf((await ListAsync(parentId, look, name).ConfigureAwait(false))
            .Where(item => !item.Trashed && item.IsFolder && (preExistingIds is null || !preExistingIds.Contains(item.Id)))), token);
    }

    /// <summary>
    /// Renames and/or moves a file or folder. A rename may be sent twice (the second changes nothing); a move to another
    /// folder may not (Google refuses to take the item out of a folder it has already left), so when its answer is lost
    /// the item is looked at first: already there under the name, the move is done.
    /// </summary>
    public Task<DriveItem> UpdateAsync(string id, string? newName, string? fromParent, string? toParent, CancellationToken token) =>
        InOperationAsync(ct => UpdateCoreAsync(id, newName, fromParent, toParent, ct), token);

    private async Task<DriveItem> UpdateCoreAsync(string id, string? newName, string? fromParent, string? toParent, CancellationToken token)
    {
        var moves = toParent is not null && toParent != fromParent;
        var url = $"{Base}/files/{Uri.EscapeDataString(id)}?fields={ItemFields}&supportsAllDrives=true" +
                  (moves ? $"&addParents={Uri.EscapeDataString(toParent!)}&removeParents={Uri.EscapeDataString(fromParent ?? "")}" : "");
        var change = new JsonObject();
        if (newName is not null) change["name"] = newName;
        var body = change.ToJsonString();
        HttpRequestMessage Request() => new(HttpMethod.Patch, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (!moves) return ToItem(await JsonAsync(Request, token).ConfigureAwait(false));
        return await CreateOnceAsync(Request, async look =>
            await GetAsync(id, look).ConfigureAwait(false) is { } now && now.ParentId == toParent && (newName is null || now.Name == newName) ? now : null, token).ConfigureAwait(false);
    }

    /// <summary>Updates a file's <c>modifiedTime</c> on Google Drive without re-uploading its content.</summary>
    public Task<DriveItem> SetModifiedTimeAsync(string id, DateTime modifiedUtc, CancellationToken token) =>
        InOperationAsync(ct => SetModifiedTimeCoreAsync(id, modifiedUtc, ct), token);

    private async Task<DriveItem> SetModifiedTimeCoreAsync(string id, DateTime modifiedUtc, CancellationToken token)
    {
        var url = $"{Base}/files/{Uri.EscapeDataString(id)}?fields={ItemFields}&supportsAllDrives=true";
        var body = new JsonObject
        {
            ["modifiedTime"] = modifiedUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture)
        }.ToJsonString();
        return ToItem(await JsonAsync(() => new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, token).ConfigureAwait(false));
    }

    /// <summary>
    /// Copies a file inside Google Drive (files.copy): Google makes the copy on its side, so not a byte is downloaded or
    /// uploaded. The copy is named <paramref name="name"/> in <paramref name="parentId"/>, with <paramref name="modifiedUtc"/>
    /// as its modified time when given. The caller has just asked that nothing has the name: when the answer is lost, a
    /// newly created non-trashed file (excluding <paramref name="preExistingIds"/>) of the name found there with strict
    /// MD5 / Google-Doc MIME matching against <paramref name="source"/> is the copy.
    /// </summary>
    public Task<DriveItem> CopyFileAsync(string id, string parentId, string name, DateTime? modifiedUtc, CancellationToken token, DriveItem? source = null, IReadOnlySet<string>? preExistingIds = null)
    {
        var body = new JsonObject { ["name"] = name, ["parents"] = new JsonArray(parentId) };
        if (modifiedUtc is { } modified) body["modifiedTime"] = modified.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        var json = body.ToJsonString();
        static bool MatchesCopySource(DriveItem candidate, DriveItem src)
        {
            if (Vault.DriveNameCodec.IsGoogleWorkspaceDoc(src.MimeType))
                return string.Equals(candidate.MimeType, src.MimeType, StringComparison.OrdinalIgnoreCase);
            if (Vault.DriveNameCodec.IsGoogleWorkspaceDoc(candidate.MimeType))
                return false;
            if (src.Md5Checksum is { Length: > 0 } srcMd5)
                return candidate.Md5Checksum is { Length: > 0 } candMd5
                    && string.Equals(candMd5, srcMd5, StringComparison.OrdinalIgnoreCase)
                    && candidate.Size == src.Size;
            return candidate.Size == src.Size;
        }
        return CreateOnceAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{Base}/files/{Uri.EscapeDataString(id)}/copy?fields={ItemFields}&supportsAllDrives=true")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }, async look => NewestOf((await ListAsync(parentId, look, name).ConfigureAwait(false)).Where(item =>
            !item.Trashed
            && !item.IsFolder
            && item.Id != id
            && (preExistingIds is null || !preExistingIds.Contains(item.Id))
            && (source is null || MatchesCopySource(item, source)))), token);
    }

    /// <summary>Moves a file or folder to Google Drive's trash (restorable there for 30 days). Never uses files.delete. Returns the item's post-trash version when reported by Drive.</summary>
    public Task<long?> TrashAsync(string id, CancellationToken token, Func<CancellationToken, Task<bool>>? beforeRetry = null) =>
        InOperationAsync(ct => TrashCoreAsync(id, ct, beforeRetry), token);

    private async Task<long?> TrashCoreAsync(string id, CancellationToken token, Func<CancellationToken, Task<bool>>? beforeRetry)
    {
        Func<CancellationToken, Task>? retryGuard = beforeRetry is null
            ? null
            : async ct =>
            {
                if (!await beforeRetry(ct).ConfigureAwait(false))
                    throw new Vault.StorageConflictException(id, "target changed before trash retry");
            };
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{Base}/files/{Uri.EscapeDataString(id)}?fields=version&supportsAllDrives=true")
        {
            Content = new StringContent("{\"trashed\":true}", Encoding.UTF8, "application/json")
        }, token, beforeRetry: retryGuard).ConfigureAwait(false);
        var body = await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            var node = JsonNode.Parse(body)?["version"];
            return node is not null && long.TryParse(node.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var version) ? version : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Restores a trashed file or folder (<c>PATCH {"trashed":false}</c>).</summary>
    public Task<DriveItem> UntrashAsync(string id, CancellationToken token) =>
        InOperationAsync(ct => UntrashCoreAsync(id, ct), token);

    private async Task<DriveItem> UntrashCoreAsync(string id, CancellationToken token)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{Base}/files/{Uri.EscapeDataString(id)}?fields={ItemFields}&supportsAllDrives=true")
        {
            Content = new StringContent("{\"trashed\":false}", Encoding.UTF8, "application/json")
        }, token).ConfigureAwait(false);
        return ToItem(JsonNode.Parse(await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false))!);
    }

    /// <summary>Lists content revisions of a binary file (<c>revisions.list</c>), ordered as returned by Google Drive.</summary>
    public Task<IReadOnlyList<DriveRevision>> ListRevisionsAsync(string fileId, CancellationToken token) =>
        InOperationAsync(ct => ListRevisionsCoreAsync(fileId, ct), token);

    private async Task<IReadOnlyList<DriveRevision>> ListRevisionsCoreAsync(string fileId, CancellationToken token)
    {
        var revisions = new List<DriveRevision>();
        string? page = null;
        do
        {
            var url = $"{Base}/files/{Uri.EscapeDataString(fileId)}/revisions?fields=nextPageToken,revisions(id,md5Checksum,size,modifiedTime)&pageSize=1000" +
                      (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            var json = await JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, url), token).ConfigureAwait(false);
            if (json["revisions"] is JsonArray arr)
            {
                foreach (var rev in arr)
                {
                    if (rev is null) continue;
                    var revId = (string?)rev["id"];
                    if (string.IsNullOrEmpty(revId)) continue;
                    var md5 = (string?)rev["md5Checksum"] is { Length: > 0 } m ? m : null;
                    var size = long.TryParse((string?)rev["size"], out var s) ? s : 0L;
                    var modified = DateTime.TryParse((string?)rev["modifiedTime"], System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var dt)
                        ? dt : DateTime.MinValue;
                    revisions.Add(new DriveRevision(revId, md5, size, modified));
                }
            }
            page = (string?)json["nextPageToken"];
        } while (page is not null);
        return revisions;
    }

    /// <summary>Downloads a specific revision's bytes (<c>revisions.get?alt=media</c>) into <paramref name="destination"/>.</summary>
    public Task DownloadRevisionAsync(string fileId, string revisionId, Stream destination, CancellationToken token) =>
        InOperationAsync(async ct =>
        {
            await DownloadRevisionCoreAsync(fileId, revisionId, destination, ct).ConfigureAwait(false);
            return true;
        }, token);

    private async Task DownloadRevisionCoreAsync(string fileId, string revisionId, Stream destination, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get,
            $"{Base}/files/{Uri.EscapeDataString(fileId)}/revisions/{Uri.EscapeDataString(revisionId)}?alt=media&supportsAllDrives=true"), token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await ReadStreamIdleAsync(stream, buffer, idle, token).ConfigureAwait(false);
            if (read == 0) break;
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }

    /// <summary>Resolves a standard IANA MIME type from a filename extension for plain-file uploads (never triggers Google Docs conversion).</summary>
    private static string ContentTypeForName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "application/octet-stream";
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".bmp" => "image/bmp",
            ".ico" => "image/x-icon",
            ".heic" => "image/heic",
            ".avif" => "image/avif",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".flac" => "audio/flac",
            ".ogg" => "audio/ogg",
            ".m4a" => "audio/mp4",
            ".txt" or ".log" or ".ini" or ".cfg" => "text/plain",
            ".md" => "text/markdown",
            ".csv" => "text/csv",
            ".tsv" => "text/tab-separated-values",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".html" or ".htm" => "text/html",
            ".css" => "text/css",
            ".js" or ".mjs" => "text/javascript",
            ".zip" => "application/zip",
            ".7z" => "application/x-7z-compressed",
            ".gz" => "application/gzip",
            ".tar" => "application/x-tar",
            ".rar" => "application/vnd.rar",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".doc" => "application/msword",
            ".xls" => "application/vnd.ms-excel",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".rtf" => "application/rtf",
            ".epub" => "application/epub+zip",
            _ => "application/octet-stream"
        };
    }

    /// <summary>
    /// Uploads <paramref name="length"/> bytes that <paramref name="write"/> produces: as a new file in
    /// <paramref name="parentId"/> (<c>POST</c>) when <paramref name="existingFileId"/> is null, or as a new revision
    /// of <paramref name="existingFileId"/> (<c>PATCH</c>, Google Drive API v3 standard <c>files.update</c>) when given.
    /// Small files go up in one multipart request; larger files use resumable chunks (atomic commit on Drive: cancelling
    /// leaves prior content untouched). <c>PATCH</c> metadata never includes <c>parents</c> (Drive v3 rejects it with 403).
    /// </summary>
    public Task<DriveItem> UploadAsync(string parentId, string name, long length, DateTime? modifiedUtc,
        Func<Stream, Task> write, CancellationToken token, string? existingFileId = null,
        Action<DriveItem?>? verifyBeforeRetry = null, Func<Task>? beforeFinalChunk = null,
        DriveItem? priorItem = null, IReadOnlySet<string>? preExistingIds = null) =>
        InOperationAsync(ct => UploadCoreAsync(parentId, name, length, modifiedUtc, write, ct, existingFileId, verifyBeforeRetry, beforeFinalChunk, priorItem, preExistingIds), token);

    private static JsonObject UploadMetadata(string parentId, string name, DateTime? modifiedUtc, string? existingFileId)
    {
        var metadata = existingFileId is null
            ? new JsonObject { ["name"] = name, ["parents"] = new JsonArray(parentId) }
            : new JsonObject();
        if (modifiedUtc is { } modified) metadata["modifiedTime"] = modified.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        return metadata;
    }

    private async Task<DriveItem> UploadCoreAsync(string parentId, string name, long length, DateTime? modifiedUtc,
        Func<Stream, Task> write, CancellationToken token, string? existingFileId, Action<DriveItem?>? verifyBeforeRetry, Func<Task>? beforeFinalChunk,
        DriveItem? priorItem, IReadOnlySet<string>? preExistingIds)
    {
        var metadata = UploadMetadata(parentId, name, modifiedUtc, existingFileId);
        if (length >= 0 && length <= SmallUpload) return await UploadSmallAsync(parentId, name, metadata, length, write, token, existingFileId, verifyBeforeRetry, beforeFinalChunk, priorItem, preExistingIds).ConfigureAwait(false);
        var contentType = ContentTypeForName(name);
        var method = existingFileId is null ? HttpMethod.Post : HttpMethod.Patch;
        var start = existingFileId is null
            ? $"{UploadBase}/files?uploadType=resumable&fields={ItemFields}&supportsAllDrives=true"
            : $"{UploadBase}/files/{Uri.EscapeDataString(existingFileId)}?uploadType=resumable&fields={ItemFields}&supportsAllDrives=true";
        Uri session;
        using (var response = await SendAsync(() =>
               {
                   var request = new HttpRequestMessage(method, start)
                   {
                       Content = new StringContent(metadata.ToJsonString(), Encoding.UTF8, "application/json")
                   };
                   request.Headers.Add("X-Upload-Content-Type", contentType);
                   if (length >= 0) request.Headers.Add("X-Upload-Content-Length", length.ToString());
                   return request;
               }, token).ConfigureAwait(false))
            session = response.Headers.Location ?? throw new IOException(Loc.T("Google ドライブがアップロードを受け付けませんでした。"));

        try
        {
            await using var upload = new ChunkedUploadStream(this, session, length, token,
                existingFileId is not null && verifyBeforeRetry is not null
                    ? async ct => verifyBeforeRetry(await GetIncludingTrashAsync(existingFileId, ct).ConfigureAwait(false))
                    : null,
                beforeFinalChunk);
            await write(upload).ConfigureAwait(false);
            return await upload.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or Vault.StorageConflictException || token.IsCancellationRequested)
        {
            // Called off, timed out, or pre-commit conflict detected: abandon the unfinished upload at Google (best effort).
            await CancelUploadAsync(session).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Ends an unfinished resumable upload (DELETE on its session; Google answers 499). Failures are only logged. Sent
    /// under the upload's own admission only (post-audit P0-1a): an upload whose sign-in changed sends nothing more,
    /// not even this.
    /// </summary>
    internal async Task CancelUploadAsync(Uri session)
    {
        if (!Admitted()) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _operation.Value?.Admission.Ended ?? CancellationToken.None);
            using var request = new HttpRequestMessage(HttpMethod.Delete, session);
            using var response = await SendAdmittedAsync(request, linked.Token, forceHttp11: true).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or GoogleSessionChangedException)
        {
            Console.Error.WriteLine($"Could not cancel the unfinished upload at Google: {error.Message}");
        }
    }

    /// <summary>Files up to this size go up in one request (with their metadata), the rest in resumable chunks.</summary>
    public const int SmallUpload = 5 * 1024 * 1024;

    private async Task<DriveItem> UploadSmallAsync(string parentId, string name, JsonObject metadata, long length, Func<Stream, Task> write, CancellationToken token, string? existingFileId, Action<DriveItem?>? verifyBeforeRetry, Func<Task>? beforeFinalChunk, DriveItem? priorItem, IReadOnlySet<string>? preExistingIds)
    {
        using var content = new MemoryStream((int)length);
        await write(content).ConfigureAwait(false);
        if (content.Length != length) throw new IOException(Loc.F("アップロードするデータ量が予定サイズと一致しません（{0:N0} / {1:N0} バイト）。", content.Length, length));
        if (beforeFinalChunk is not null) await beforeFinalChunk().ConfigureAwait(false);
        var bytes = content.ToArray();
        var contentType = ContentTypeForName(name);
        var method = existingFileId is null ? HttpMethod.Post : HttpMethod.Patch;
        var url = existingFileId is null
            ? $"{UploadBase}/files?uploadType=multipart&fields={ItemFields}&supportsAllDrives=true"
            : $"{UploadBase}/files/{Uri.EscapeDataString(existingFileId)}?uploadType=multipart&fields={ItemFields}&supportsAllDrives=true";
        var metadataJson = metadata.ToJsonString();
        HttpRequestMessage Request()
        {
            var body = new MultipartContent("related")
            {
                new StringContent(metadataJson, Encoding.UTF8, "application/json"),
                new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } }
            };
            return new HttpRequestMessage(method, url) { Content = body };
        }
        var md5 = Md5Of(bytes);
        static bool MatchesUploaded(DriveItem item, string expectedMd5, long expectedLength) =>
            !item.IsFolder && item.Size == expectedLength && item.Md5Checksum is not null &&
            string.Equals(item.Md5Checksum, expectedMd5, StringComparison.OrdinalIgnoreCase);
        return await CreateOnceAsync(Request, existingFileId is not null
            ? async look =>
            {
                var current = await GetIncludingTrashAsync(existingFileId, look).ConfigureAwait(false);
                if (current is not null && !current.Trashed && MatchesUploaded(current, md5, bytes.Length))
                {
                    var unchangedPlaintext = priorItem is not null
                        && priorItem.Md5Checksum is not null
                        && string.Equals(priorItem.Md5Checksum, md5, StringComparison.OrdinalIgnoreCase);
                    if (!unchangedPlaintext
                        || current.Version != priorItem!.Version
                        || !string.Equals(current.HeadRevisionId, priorItem.HeadRevisionId, StringComparison.Ordinal)
                        || current.ModifiedUtc != priorItem.ModifiedUtc)
                    {
                        return current;
                    }
                }
                // Attempt 0 did not land: verify existing file was not modified/trashed elsewhere during backoff before retrying PATCH (P1-7a).
                verifyBeforeRetry?.Invoke(current);
                return null;
            }
            : async look => NewestOf((await ListAsync(parentId, look, name).ConfigureAwait(false))
                .Where(item => !item.Trashed
                    && (preExistingIds is null || !preExistingIds.Contains(item.Id))
                    && MatchesUploaded(item, md5, bytes.Length))),
            token,
            beforeRetry: existingFileId is not null && verifyBeforeRetry is not null
                ? async ct => verifyBeforeRetry(await GetIncludingTrashAsync(existingFileId, ct).ConfigureAwait(false))
                : null).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one chunk of a resumable upload; returns the file when it was the last. Google may keep only part of a
    /// chunk (it says how much in its answer): the rest is sent again, as after a dropped connection.
    /// </summary>
    internal async Task<DriveItem?> PutChunkAsync(Uri session, ReadOnlyMemory<byte> chunk, long offset, long total, CancellationToken token, Func<CancellationToken, Task>? beforeRetry = null)
    {
        var end = offset + chunk.Length;
        var isFinal = total >= 0 && end == total;
        var retry = false;
        for (var attempt = 0; ; )
        {
            if (retry && isFinal && beforeRetry is not null) await beforeRetry(token).ConfigureAwait(false);
            retry = true;
            HttpResponseMessage response;
            try
            {
                var content = new ReadOnlyMemoryContent(chunk);
                content.Headers.ContentRange = total < 0
                    ? new ContentRangeHeaderValue(offset, offset + chunk.Length - 1)
                    : chunk.Length == 0 ? new ContentRangeHeaderValue(total) : new ContentRangeHeaderValue(offset, offset + chunk.Length - 1, total);
                using var request = new HttpRequestMessage(HttpMethod.Put, session) { Content = content };
                response = await SendAdmittedAsync(request, token, forceHttp11: true).ConfigureAwait(false);
            }
            catch (Exception error) when (attempt < 6 && Transient(error, token))
            {
                await Backoff(attempt++, token).ConfigureAwait(false);
                var (done, received) = await ResumeAsync(session, total, token).ConfigureAwait(false);
                if (done is not null) return done;
                if (!isFinal && received >= end) return null;
                if (received < offset) throw new IOException(Loc.T("Google ドライブ側で受信した位置が一致しません。"));
                (chunk, offset) = received >= end ? (ReadOnlyMemory<byte>.Empty, end) : (chunk[(int)(received - offset)..], received);
                continue;
            }
            catch (OperationCanceledException error) when (Cancellation.IsTimeout(error, token)) { throw Cancellation.AsFailure(error); }
            using (response)
            {
                // (a chunk's answer that came after the sign-in changed is not looked at)
                if (!Admitted()) throw new GoogleSessionChangedException();
                if ((int)response.StatusCode == 308)
                {
                    var received = Received(response);
                    if (!isFinal && received >= end) return null;
                    // Only part of the chunk was kept: the rest goes again (not counted as a failure).
                    if (received < offset) throw new IOException(Loc.T("Google ドライブ側で受信した位置が一致しません。"));
                    if (received >= end || received == offset)
                    {
                        // Final chunk not yet finalized, or nothing of the chunk was kept: retry after a wait.
                        if (attempt >= 6) throw new IOException(Loc.T("Google ドライブがアップロードを受け付けませんでした。"));
                        await Backoff(attempt++, token).ConfigureAwait(false);
                        if (received >= end && chunk.Length > 0) (chunk, offset) = (ReadOnlyMemory<byte>.Empty, end);
                        continue;
                    }
                    (chunk, offset) = (chunk[(int)(received - offset)..], received);
                    continue;
                }
                string body;
                try { body = await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false); }
                catch (Exception error) when (attempt < 6 && (error is IOException and not DriveApiException || Transient(error, token)))
                {
                    await Backoff(attempt++, token).ConfigureAwait(false);
                    var (done, received) = await ResumeAsync(session, total, token).ConfigureAwait(false);
                    if (done is not null) return done;
                    if (!isFinal && received >= end) return null;
                    if (received < offset) throw new IOException(Loc.T("Google ドライブ側で受信した位置が一致しません。"));
                    (chunk, offset) = received >= end ? (ReadOnlyMemory<byte>.Empty, end) : (chunk[(int)(received - offset)..], received);
                    continue;
                }
                if (response.IsSuccessStatusCode) return ParseUploadedItem(body);
                // Busy (429, 5xx, a rate limit in a 403): wait, ask Google how much it has, and go on from there.
                if (Busy(response.StatusCode, body) && attempt < 6)
                {
                    await Backoff(attempt++, token).ConfigureAwait(false);
                    var (done, received) = await ResumeAsync(session, total, token).ConfigureAwait(false);
                    if (done is not null) return done;
                    if (!isFinal && received >= end) return null;
                    if (received < offset) throw new IOException(Loc.T("Google ドライブ側で受信した位置が一致しません。"));
                    (chunk, offset) = received >= end ? (ReadOnlyMemory<byte>.Empty, end) : (chunk[(int)(received - offset)..], received);
                    continue;
                }
                throw Failure(Loc.T("Google ドライブへのアップロードに失敗しました"), response.StatusCode, body);
            }
        }
    }

    /// <summary>
    /// After a failed send, what Google has: the file when the upload is complete after all, else how many bytes it
    /// received. A dropped connection or a busy answer here is tried again too, with growing waits.
    /// </summary>
    private async Task<(DriveItem? Done, long Received)> ResumeAsync(Uri session, long total, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent([]) };
                request.Content.Headers.ContentRange = total < 0 ? ContentRangeHeaderValue.Parse("bytes */*") : new ContentRangeHeaderValue(total);
                response = await SendAdmittedAsync(request, token, forceHttp11: true).ConfigureAwait(false);
            }
            catch (Exception error) when (attempt < 6 && Transient(error, token)) { await Backoff(attempt, token).ConfigureAwait(false); continue; }
            catch (OperationCanceledException error) when (Cancellation.IsTimeout(error, token)) { throw Cancellation.AsFailure(error); }
            using (response)
            {
                if (!Admitted()) throw new GoogleSessionChangedException();
                if ((int)response.StatusCode == 308) return (null, Received(response));
                string body;
                try { body = await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false); }
                catch (Exception error) when (attempt < 6 && (error is IOException and not DriveApiException || Transient(error, token))) { await Backoff(attempt, token).ConfigureAwait(false); continue; }
                if (response.IsSuccessStatusCode) return (ParseUploadedItem(body), total);
                if (Busy(response.StatusCode, body) && attempt < 6) { await Backoff(attempt, token).ConfigureAwait(false); continue; }
                throw new DriveApiException(Loc.F("Google ドライブへのアップロードを続けられませんでした（{0}）。", (int)response.StatusCode), response.StatusCode, Reason(body));
            }
        }
    }

    private static DriveItem ParseUploadedItem(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) throw new IOException(Loc.T("Google ドライブからアップロード完了の応答がありませんでした。"));
        try
        {
            return JsonNode.Parse(body) is { } node && node["id"] is not null
                ? ToItem(node)
                : throw new IOException(Loc.T("Google ドライブからアップロード完了の応答がありませんでした。"));
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException)
        {
            throw new IOException(Loc.T("Google ドライブからアップロード完了の応答がありませんでした。"), error);
        }
    }

    /// <summary>The bytes Google has of an upload, from the Range header of its answer ("bytes=0-1234"; none: 0).</summary>
    private static long Received(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Range", out var ranges)
        && ranges.FirstOrDefault() is { } range
        && range.IndexOf('-') is >= 0 and var dash
        && long.TryParse(range[(dash + 1)..], out var last)
        && last >= 0 && last < long.MaxValue
            ? last + 1 : 0;

    /// <summary>Where the change feed starts now (see <see cref="ChangesAsync"/>).</summary>
    public Task<string> StartPageTokenAsync(CancellationToken token) => InOperationAsync(StartPageTokenCoreAsync, token);

    private async Task<string> StartPageTokenCoreAsync(CancellationToken token) =>
        (string)(await JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Base}/changes/startPageToken?supportsAllDrives=true"), token).ConfigureAwait(false))["startPageToken"]!;

    /// <summary>The changes since <paramref name="pageToken"/>, and the token to ask from next time.</summary>
    public Task<(IReadOnlyList<DriveChange> Changes, string Next)> ChangesAsync(string pageToken, CancellationToken token) =>
        InOperationAsync(ct => ChangesCoreAsync(pageToken, ct), token);

    private async Task<(IReadOnlyList<DriveChange> Changes, string Next)> ChangesCoreAsync(string pageToken, CancellationToken token)
    {
        var changes = new List<DriveChange>();
        while (true)
        {
            var json = await JsonAsync(() => new HttpRequestMessage(HttpMethod.Get,
                $"{Base}/changes?pageToken={Uri.EscapeDataString(pageToken)}&pageSize=1000&{AllDrives}&fields=nextPageToken,newStartPageToken,changes(fileId,removed,file({ItemFields}))"), token).ConfigureAwait(false);
            foreach (var change in json["changes"]!.AsArray())
            {
                if ((string?)change?["fileId"] is not { Length: > 0 } fileId) continue;
                var file = change!["file"];
                var removed = (bool?)change["removed"] == true || (bool?)file?["trashed"] == true;
                changes.Add(new DriveChange(fileId, removed, file is null ? null : ToItem(file)));
            }
            if ((string?)json["newStartPageToken"] is { } next) return (changes, next);
            pageToken = (string)json["nextPageToken"]!;
        }
    }

    /// <summary>The account's email, storage limit (null when unlimited) and use.</summary>
    public Task<(string Email, long? Limit, long Usage)> AboutAsync(CancellationToken token) => InOperationAsync(AboutCoreAsync, token);

    private async Task<(string Email, long? Limit, long Usage)> AboutCoreAsync(CancellationToken token)
    {
        var json = await JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Base}/about?fields=user(emailAddress),storageQuota(limit,usage)"), token).ConfigureAwait(false);
        var quota = json["storageQuota"];
        return ((string)json["user"]!["emailAddress"]!,
            long.TryParse((string?)quota?["limit"], out var limit) ? limit : null,
            long.TryParse((string?)quota?["usage"], out var usage) ? usage : 0);
    }

    /// <summary>
    /// Checks whether the signed-in account can edit and add children inside <paramref name="folderId"/> via Drive's
    /// <c>capabilities(canEdit,canAddChildren)</c>. Returns <see langword="false"/> only when Drive explicitly reports
    /// read-only access; returns <see langword="true"/> when unknown or on transient errors.
    /// </summary>
    public Task<bool> CanEditFolderAsync(string folderId, CancellationToken token) =>
        InOperationAsync(ct => CanEditFolderCoreAsync(folderId, ct), token);

    private async Task<bool> CanEditFolderCoreAsync(string folderId, CancellationToken token)
    {
        try
        {
            using var response = await SendAsync(
                () => new HttpRequestMessage(HttpMethod.Get, $"{Base}/files/{Uri.EscapeDataString(folderId)}?fields=capabilities(canEdit,canAddChildren)&supportsAllDrives=true"),
                token,
                HttpStatusCode.NotFound).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return true;
            var json = JsonNode.Parse(await ReadStringIdleAsync(response.Content, token).ConfigureAwait(false));
            var capabilities = json?["capabilities"];
            if (capabilities is null) return true;
            if (capabilities["canEdit"] is { } canEditNode && !canEditNode.GetValue<bool>()) return false;
            if (capabilities["canAddChildren"] is { } canAddNode && !canAddNode.GetValue<bool>()) return false;
            return true;
        }
        catch (Exception error) when (!Cancellation.IsRequested(error, token))
        {
            return true;
        }
    }

    /// <summary>The files and folders (not trashed) a Drive query finds, such as "name = 'vault.cryptomator'".</summary>
    public Task<IReadOnlyList<DriveItem>> SearchAsync(string query, CancellationToken token) =>
        InOperationAsync(ct => SearchCoreAsync(query, ct), token);

    private async Task<IReadOnlyList<DriveItem>> SearchCoreAsync(string query, CancellationToken token)
    {
        var items = new List<DriveItem>();
        string? page = null;
        do
        {
            var url = $"{Base}/files?q={Uri.EscapeDataString(query + " and trashed = false")}&fields=nextPageToken,files({ItemFields})&pageSize=1000&{AllDrives}&corpora=allDrives" +
                      (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            var json = await JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, url), token).ConfigureAwait(false);
            items.AddRange(json["files"]!.AsArray().Select(file => ToItem(file!)));
            page = (string?)json["nextPageToken"];
        } while (page is not null);
        return items;
    }
}

/// <summary>Collects written bytes into upload chunks and sends each when full, overlapping encryption/hashing of chunk N+1 with the network PUT of chunk N (see <see cref="DriveApi.UploadAsync"/>).</summary>
internal sealed class ChunkedUploadStream(DriveApi api, Uri session, long total, CancellationToken token, Func<CancellationToken, Task>? beforeRetry = null, Func<Task>? beforeFinalChunk = null) : Stream
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _uploadCts = CancellationTokenSource.CreateLinkedTokenSource(token);
    private byte[] _chunk = new byte[total >= 0 && total < api.ChunkSize ? (int)Math.Max(1, total) : api.ChunkSize];
    private byte[]? _inFlightChunk;
    private Task<DriveItem?>? _inFlightTask;
    private int _filled;
    private long _sent;
    private DriveItem? _result;
    private int _disposed;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => total;
    public override long Position
    {
        get { lock (_sync) return _sent + _filled; }
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Task.Run(() => WriteAsync(buffer.AsMemory(offset, count)).AsTask()).GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        while (buffer.Length > 0)
        {
            var flushNow = false;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                if (total >= 0 && _sent + _filled + buffer.Length > total) throw new IOException(Loc.T("アップロードするデータ量が予定サイズを超えました。"));
                // When total length is unknown, flush a full chunk only when more bytes arrive so CompleteAsync always carries the final range.
                if (total < 0 && _filled == _chunk.Length)
                {
                    flushNow = true;
                }
                else
                {
                    var take = Math.Min(buffer.Length, _chunk.Length - _filled);
                    buffer[..take].CopyTo(_chunk.AsMemory(_filled));
                    _filled += take;
                    buffer = buffer[take..];
                    // The last chunk is sent by CompleteAsync, so the final request always carries the end of the file.
                    if (total >= 0 && _filled == _chunk.Length && _sent + _filled < total)
                        flushNow = true;
                }
            }
            if (flushNow) await StartNonFinalChunkAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StartNonFinalChunkAsync(CancellationToken cancellationToken)
    {
        Task<DriveItem?>? previous;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            previous = _inFlightTask;
        }
        if (previous is not null)
        {
            _result = cancellationToken.CanBeCanceled && cancellationToken != token
                ? await previous.WaitAsync(cancellationToken).ConfigureAwait(false)
                : await previous.ConfigureAwait(false);
            lock (_sync)
            {
                if (ReferenceEquals(_inFlightTask, previous))
                    _inFlightTask = null;
            }
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var toSend = _chunk;
            var sendLen = _filled;
            var sendOffset = _sent;
            _chunk = _inFlightChunk ?? new byte[toSend.Length];
            _inFlightChunk = toSend;
            _sent += sendLen;
            _filled = 0;
            _inFlightTask = api.PutChunkAsync(session, toSend.AsMemory(0, sendLen), sendOffset, total, _uploadCts.Token, beforeRetry);
        }
    }

    public async Task<DriveItem> CompleteAsync()
    {
        Task<DriveItem?>? previous;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            previous = _inFlightTask;
        }
        if (previous is not null)
        {
            _result = await previous.ConfigureAwait(false);
            lock (_sync)
            {
                if (ReferenceEquals(_inFlightTask, previous))
                    _inFlightTask = null;
            }
        }

        long finalTotal;
        int pendingBytes;
        lock (_sync)
        {
            finalTotal = total >= 0 ? total : _sent + _filled;
            if (total >= 0 && _sent + _filled != total) throw new IOException(Loc.F("アップロードするデータ量が予定サイズと一致しません（{0:N0} / {1:N0} バイト）。", _sent + _filled, total));
            pendingBytes = _filled;
        }
        if (pendingBytes > 0 || _result is null)
        {
            if (beforeFinalChunk is not null) await beforeFinalChunk().ConfigureAwait(false);
            Task<DriveItem?> finalTask;
            int finalLen;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                finalLen = _filled;
                finalTask = api.PutChunkAsync(session, _chunk.AsMemory(0, finalLen), _sent, finalTotal, _uploadCts.Token, beforeRetry);
                _inFlightTask = finalTask;
            }
            try
            {
                _result = await finalTask.ConfigureAwait(false);
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_inFlightTask, finalTask))
                        _inFlightTask = null;
                }
            }
            lock (_sync)
            {
                _sent += finalLen;
                _filled = 0;
            }
        }
        return _result ?? throw new IOException(Loc.T("Google ドライブからアップロード完了の応答がありませんでした。"));
    }

    public override async ValueTask DisposeAsync()
    {
        Task<DriveItem?>? pending = null;
        var shouldDispose = false;
        lock (_sync)
        {
            if (_disposed == 0)
            {
                _disposed = 1;
                shouldDispose = true;
                pending = _inFlightTask;
                _inFlightTask = null;
            }
        }
        if (shouldDispose)
        {
            if (pending is not null)
            {
                try { await _uploadCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
                try { await pending.ConfigureAwait(false); } catch (Exception) { }
            }
            lock (_sync)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(_chunk);
                if (_inFlightChunk is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(_inFlightChunk);
            }
            _uploadCts.Dispose();
        }
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Task<DriveItem?>? pending = null;
            var shouldDispose = false;
            lock (_sync)
            {
                if (_disposed == 0)
                {
                    _disposed = 1;
                    shouldDispose = true;
                    pending = _inFlightTask;
                    _inFlightTask = null;
                }
            }
            if (shouldDispose)
            {
                if (pending is not null)
                {
                    try { _uploadCts.Cancel(); } catch (ObjectDisposedException) { }
                    try { pending.GetAwaiter().GetResult(); } catch (Exception) { }
                }
                lock (_sync)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(_chunk);
                    if (_inFlightChunk is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(_inFlightChunk);
                }
                _uploadCts.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
