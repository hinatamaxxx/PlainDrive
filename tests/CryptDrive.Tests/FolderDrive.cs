using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CryptDrive.Google;

namespace CryptDrive.Tests;

/// <summary>
/// A read-only Google Drive (API v3, what reading a vault asks) over a folder on this PC, for the read path's tests:
/// ids are the paths (so they stay the same after a restart); it counts the file contents it sends and can answer late
/// (Google's time to the first byte). Like Drive it states each file's checksum and a version that changes with its
/// content (its length and time, which a restart keeps), and it answers the requests to one folder one at a time (all
/// handlers over one root share one gate for metadata).
/// </summary>
internal sealed partial class FolderDrive(string folder) : HttpMessageHandler
{
    public const string RootId = "root-of-test";
    public TimeSpan FirstByte = TimeSpan.Zero;
    public long MediaRequests;
    public long MediaBytes;
    public readonly System.Collections.Concurrent.ConcurrentQueue<(string Path, long From, long To)> Ranges = new();

    public void ResetCounts()
    {
        Interlocked.Exchange(ref MediaRequests, 0);
        Interlocked.Exchange(ref MediaBytes, 0);
    }

    public DriveApi Api() => new(_ => Task.FromResult("test-token"), this);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private SemaphoreSlim Gate => Gates.GetOrAdd(Path.GetFullPath(folder), _ => new SemaphoreSlim(1, 1));
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, long), string> Checksums = new();

    private static string IdOf(string relative) => relative.Length == 0 ? RootId : "p" + Convert.ToBase64String(Encoding.UTF8.GetBytes(relative)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string PathOf(string id)
    {
        if (id == RootId) return "";
        var text = id[1..].Replace('-', '+').Replace('_', '/');
        return Encoding.UTF8.GetString(Convert.FromBase64String(text + new string('=', (4 - text.Length % 4) % 4)));
    }

    private string Full(string relative) => relative.Length == 0 ? folder : Path.Combine(folder, relative);

    private JsonObject Item(string relative)
    {
        var full = Full(relative);
        var isFolder = Directory.Exists(full);
        var parent = relative.LastIndexOf('/') is var i and >= 0 ? relative[..i] : "";
        var item = new JsonObject
        {
            ["id"] = IdOf(relative),
            ["name"] = relative.Length == 0 ? "vault" : Path.GetFileName(relative),
            ["mimeType"] = isFolder ? DriveApi.FolderType : "application/octet-stream",
            ["modifiedTime"] = (isFolder ? Directory.GetLastWriteTimeUtc(full) : File.GetLastWriteTimeUtc(full)).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["parents"] = new JsonArray(relative.Length == 0 ? "drive-root" : IdOf(parent)),
            ["trashed"] = false
        };
        if (!isFolder)
        {
            var file = new FileInfo(full);
            item["size"] = file.Length.ToString();
            item["md5Checksum"] = Checksums.GetOrAdd((full, file.Length, file.LastWriteTimeUtc.Ticks),
                _ => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(full))).ToLowerInvariant());
            item["version"] = (file.LastWriteTimeUtc.Ticks ^ file.Length).ToString();
            // (the content's revision: this folder keeps only the file as it is, so a revision of other content is gone)
            item["headRevisionId"] = "r" + (file.LastWriteTimeUtc.Ticks ^ file.Length);
        }
        return item;
    }

    [GeneratedRegex(@"^'([^']*)' in parents and trashed = false(?: and name = '((?:[^'\\]|\\.)*)')?$")]
    private static partial Regex ListQuery();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (FirstByte > TimeSpan.Zero) await Task.Delay(FirstByte, cancellationToken);
        // (metadata of one root answered one at a time, as one consistent folder; file contents side by side, as Google sends them)
        if (System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["alt"] == "media") return await AnswerAsync(request, cancellationToken);
        await Gate.WaitAsync(cancellationToken);
        try { return await AnswerAsync(request, cancellationToken); }
        finally { Gate.Release(); }
    }

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        if (request.Method != HttpMethod.Get) return new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent("{\"error\":{\"message\":\"read-only\"}}") };
        if (path == "/drive/v3/files")
        {
            var match = ListQuery().Match(query["q"] ?? "");
            if (!match.Success) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"query\"}}") };
            var parent = PathOf(match.Groups[1].Value);
            var files = new JsonArray();
            if (Directory.Exists(Full(parent)))
                foreach (var entry in Directory.EnumerateFileSystemEntries(Full(parent)))
                {
                    var name = Path.GetFileName(entry);
                    if (match.Groups[2].Success && name != match.Groups[2].Value.Replace("\\'", "'").Replace("\\\\", "\\")) continue;
                    files.Add(Item(parent.Length == 0 ? name : parent + "/" + name));
                }
            return Json(new JsonObject { ["files"] = files });
        }
        if (!path.StartsWith("/drive/v3/files/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        var rest = path["/drive/v3/files/".Length..];
        string? revision = null;
        if (rest.IndexOf("/revisions/", StringComparison.Ordinal) is var at and > 0) (rest, revision) = (rest[..at], Uri.UnescapeDataString(rest[(at + "/revisions/".Length)..]));
        var relative = PathOf(Uri.UnescapeDataString(rest));
        var full = Full(relative);
        if (!File.Exists(full) && !Directory.Exists(full)) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        if (revision is not null && (string?)Item(relative)["headRevisionId"] != revision) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        if (query["alt"] != "media") return Json(Item(relative));
        Interlocked.Increment(ref MediaRequests);
        var bytes = await File.ReadAllBytesAsync(full, cancellationToken);
        var (from, to) = (0L, bytes.Length - 1L);
        if (request.Headers.Range?.Ranges.FirstOrDefault() is { } range)
        {
            from = range.From ?? 0;
            to = Math.Min(range.To ?? bytes.Length - 1, bytes.Length - 1);
        }
        var length = (int)Math.Max(0, to - from + 1);
        Interlocked.Add(ref MediaBytes, length);
        Ranges.Enqueue((relative, from, to + 1));
        var response = new HttpResponseMessage(request.Headers.Range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes, (int)from, length)
        };
        if (request.Headers.Range is not null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, bytes.Length);
        return response;
    }

    private static HttpResponseMessage Json(JsonNode body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
