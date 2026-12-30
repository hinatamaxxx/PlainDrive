using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using DokanNet;
using Xunit;
using DokanFileAccess = DokanNet.FileAccess;

namespace CryptDrive.Tests;

public sealed partial class PlainDriveCoreTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(TestIsolation.Root, "pd-core-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    // ---------------------------------------------------------------- Fake Drive HTTP Handler

    private sealed partial class FakePassthroughDrive : HttpMessageHandler
    {
        public const string CanonicalRootId = "opaque-my-drive-root-001";

        public sealed class Node
        {
            public required string Id;
            public required string Name;
            public required string MimeType;
            public string? Parent;
            public byte[] Content = [];
            public DateTime Created = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            public DateTime Modified = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            public string? WebViewLink;
            public bool Trashed;
            public long Version = 1;
            public string? HeadRevision;
            public readonly Dictionary<string, byte[]> Revisions = new(StringComparer.Ordinal);
            public readonly Dictionary<string, DateTime> RevisionModifiedUtc = new(StringComparer.Ordinal);
            public bool IsFolder => string.Equals(MimeType, DriveApi.FolderType, StringComparison.Ordinal);
        }

        private sealed class UploadSession
        {
            public string? ExistingId;
            public string? Parent;
            public string? Name;
            public DateTime? Modified;
            public long? AnnouncedTotal;
            public readonly MemoryStream Received = new();
            public bool Cancelled;
            public Node? Done;
        }

        public readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);
        public readonly List<string> Changes = [];
        public readonly List<string> TrashedIds = [];
        public int MediaRangeRequests;
        public int MultipartUploads;
        public int ResumableStarts;
        public int CancelledSessions;
        public int CopyRequests;
        public bool ForbidRevisionReads;
        public bool OmitHeadRevision;
        public bool CorruptUploadedMd5;
        public bool SortRevisionsByModifiedTimeAscending;
        public long UploadVersionIncrement = 1;
        public Func<HttpRequestMessage, Task>? BeforeRequest;
        public Func<HttpRequestMessage, HttpResponseMessage?>? CustomResponse;
        public Func<HttpRequestMessage, HttpResponseMessage, Task>? AfterRequest;
        public Func<long, byte[], HttpContent?>? CustomRangeContent;
        public Func<string, HttpStatusCode?>? CopyErrorForId;
        public Func<string, (HttpStatusCode Status, string Reason)?>? CopyErrorDetailForId;

        private readonly Dictionary<string, UploadSession> _sessions = new(StringComparer.Ordinal);
        private int _nextId;
        private int _nextRev;
        private int _nextSession;

        public FakePassthroughDrive()
        {
            Nodes[CanonicalRootId] = new Node
            {
                Id = CanonicalRootId,
                Name = "My Drive",
                MimeType = DriveApi.FolderType
            };
        }

        public DriveApi CreateApi(int chunkSize = 256 * 1024) =>
            new(_ => Task.FromResult("test-token"), this)
            {
                RetryDelay = TimeSpan.FromMilliseconds(1),
                ChunkSize = chunkSize
            };

        public Node AddFile(string parentId, string name, byte[] content, DateTime? createdUtc = null, string? id = null, string mimeType = "application/octet-stream", string? webViewLink = null)
        {
            var node = new Node
            {
                Id = id ?? $"f{Interlocked.Increment(ref _nextId):D8}",
                Name = name,
                MimeType = mimeType,
                Parent = parentId,
                Content = content,
                Created = createdUtc ?? DateTime.UtcNow,
                Modified = createdUtc ?? DateTime.UtcNow,
                WebViewLink = webViewLink
            };
            if (!node.IsFolder && !DriveNameCodec.IsGoogleWorkspaceDoc(mimeType) && !DriveNameCodec.IsGoogleShortcut(mimeType))
                PushRevision(node);
            Nodes[node.Id] = node;
            Changes.Add(node.Id);
            return node;
        }

        public Node AddFolder(string parentId, string name, DateTime? createdUtc = null, string? id = null)
        {
            var node = new Node
            {
                Id = id ?? $"d{Interlocked.Increment(ref _nextId):D8}",
                Name = name,
                MimeType = DriveApi.FolderType,
                Parent = parentId,
                Created = createdUtc ?? DateTime.UtcNow,
                Modified = createdUtc ?? DateTime.UtcNow
            };
            Nodes[node.Id] = node;
            Changes.Add(node.Id);
            return node;
        }

        public void OverwriteRemote(string id, byte[] newContent, DateTime? modifiedUtc = null)
        {
            lock (Nodes)
            {
                var node = Nodes[id];
                node.Content = newContent;
                node.Modified = modifiedUtc ?? DateTime.UtcNow;
                node.Version++;
                PushRevision(node);
                Changes.Add(id);
            }
        }

        private void PushRevision(Node node)
        {
            var rev = "rev" + Interlocked.Increment(ref _nextRev);
            node.Revisions[rev] = node.Content.ToArray();
            node.RevisionModifiedUtc[rev] = node.Modified;
            node.HeadRevision = rev;
        }

        private JsonObject ToJson(Node node)
        {
            var isBinary = !node.IsFolder && !DriveNameCodec.IsGoogleWorkspaceDoc(node.MimeType) && !DriveNameCodec.IsGoogleShortcut(node.MimeType);
            return new JsonObject
            {
                ["id"] = node.Id,
                ["name"] = node.Name,
                ["mimeType"] = node.MimeType,
                ["size"] = isBinary ? node.Content.Length.ToString() : null,
                ["createdTime"] = node.Created.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                ["modifiedTime"] = node.Modified.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                ["parents"] = node.Parent is null ? null : new JsonArray(node.Parent),
                ["trashed"] = node.Trashed,
                ["md5Checksum"] = isBinary ? (CorruptUploadedMd5 ? "00000000000000000000000000000000" : Convert.ToHexString(MD5.HashData(node.Content)).ToLowerInvariant()) : null,
                ["version"] = node.Version.ToString(),
                ["headRevisionId"] = isBinary && !OmitHeadRevision ? node.HeadRevision : null,
                ["webViewLink"] = node.WebViewLink
            };
        }

        private static HttpResponseMessage JsonResponse(JsonNode json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Error(HttpStatusCode status, string reason) =>
            JsonResponse(new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["message"] = reason,
                    ["errors"] = new JsonArray(new JsonObject { ["reason"] = reason })
                }
            }, status);

        [GeneratedRegex("'(?<parent>[^']+)' in parents")]
        private static partial Regex ParentRegex();

        [GeneratedRegex(" and name = '(?<name>(?:[^'\\\\]|\\\\.)*)'")]
        private static partial Regex NameRegex();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
            if (AfterRequest is not null) await AfterRequest(request, response).ConfigureAwait(false);
            return response;
        }

        private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (BeforeRequest is not null) await BeforeRequest(request).ConfigureAwait(false);
            if (CustomResponse?.Invoke(request) is { } customResponse) return customResponse;

            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);

            if (path.EndsWith("/changes/startPageToken", StringComparison.Ordinal))
            {
                lock (Nodes)
                    return JsonResponse(new JsonObject { ["startPageToken"] = Changes.Count.ToString() });
            }

            if (path.EndsWith("/changes", StringComparison.Ordinal))
            {
                lock (Nodes)
                {
                    var from = int.Parse(query["pageToken"]!);
                    var arr = new JsonArray(Changes.Skip(from).Select(id => (JsonNode)new JsonObject
                    {
                        ["fileId"] = id,
                        ["removed"] = !Nodes.ContainsKey(id),
                        ["file"] = Nodes.TryGetValue(id, out var n) ? ToJson(n) : null
                    }).ToArray());
                    return JsonResponse(new JsonObject { ["changes"] = arr, ["newStartPageToken"] = Changes.Count.ToString() });
                }
            }

            if (path.StartsWith("/upload/", StringComparison.Ordinal))
                return await HandleUploadAsync(request, path, query, cancellationToken).ConfigureAwait(false);

            if (request.Method == HttpMethod.Delete)
                throw new InvalidOperationException("files.delete must never be called!");

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            lock (Nodes)
            {
                if (path.EndsWith("/files", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                {
                    var q = query["q"]!;
                    var parents = ParentRegex().Matches(q).Select(m => m.Groups["parent"].Value).ToHashSet(StringComparer.Ordinal);
                    var named = NameRegex().Match(q);
                    var filterName = named.Success ? named.Groups["name"].Value.Replace("\\'", "'").Replace("\\\\", "\\") : null;
                    var list = Nodes.Values
                        .Where(n => n.Parent is { } p && parents.Contains(p) && !n.Trashed && (filterName is null || n.Name == filterName))
                        .OrderBy(n => n.Id, StringComparer.Ordinal)
                        .Select(n => (JsonNode)ToJson(n))
                        .ToArray();
                    return JsonResponse(new JsonObject { ["files"] = new JsonArray(list) });
                }

                if (path.EndsWith("/files", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                {
                    var meta = JsonNode.Parse(body!)!;
                    var created = AddFolder((string)meta["parents"]![0]!, (string)meta["name"]!);
                    return JsonResponse(ToJson(created));
                }

                if (path.EndsWith("/copy", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                {
                    var sourceId = Uri.UnescapeDataString(path.Split('/')[^2]);
                    if (CopyErrorDetailForId?.Invoke(sourceId) is { } errDetail)
                        return Error(errDetail.Status, errDetail.Reason);
                    if (CopyErrorForId?.Invoke(sourceId) is { } errStatus)
                        return Error(errStatus, errStatus == HttpStatusCode.Forbidden ? "cannotCopyFile" : "badRequest");
                    if (!Nodes.TryGetValue(sourceId, out var src) || src.IsFolder) return Error(HttpStatusCode.NotFound, "notFound");
                    var meta = JsonNode.Parse(body!)!;
                    Interlocked.Increment(ref CopyRequests);
                    var copied = AddFile((string)meta["parents"]![0]!, (string)meta["name"]!, src.Content.ToArray(), mimeType: src.MimeType, webViewLink: src.WebViewLink);
                    return JsonResponse(ToJson(copied));
                }

                if (path.EndsWith("/revisions", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                {
                    var revFileId = Uri.UnescapeDataString(path.Split('/')[^2]);
                    if (!Nodes.TryGetValue(revFileId, out var revNode))
                        return Error(HttpStatusCode.NotFound, "notFound");
                    if (ForbidRevisionReads)
                        return Error(HttpStatusCode.Forbidden, "forbidden");
                    IEnumerable<KeyValuePair<string, byte[]>> orderedRevs = SortRevisionsByModifiedTimeAscending
                        ? revNode.Revisions.OrderBy(kv => revNode.RevisionModifiedUtc.TryGetValue(kv.Key, out var ts) ? ts : revNode.Modified)
                        : revNode.Revisions;
                    var arr = new JsonArray(orderedRevs.Select(kv => (JsonNode)new JsonObject
                    {
                        ["id"] = kv.Key,
                        ["md5Checksum"] = Convert.ToHexString(MD5.HashData(kv.Value)).ToLowerInvariant(),
                        ["size"] = kv.Value.Length.ToString(),
                        ["modifiedTime"] = (revNode.RevisionModifiedUtc.TryGetValue(kv.Key, out var ts) ? ts : revNode.Modified).ToString("O")
                    }).ToArray());
                    return JsonResponse(new JsonObject { ["revisions"] = arr });
                }

                string? revision = null;
                var effectivePath = path;
                if (effectivePath.IndexOf("/revisions/", StringComparison.Ordinal) is var revIdx and > 0)
                {
                    revision = Uri.UnescapeDataString(effectivePath[(revIdx + "/revisions/".Length)..]);
                    effectivePath = effectivePath[..revIdx];
                }

                var fileId = Uri.UnescapeDataString(effectivePath[(effectivePath.LastIndexOf('/') + 1)..]);
                if (string.Equals(fileId, "root", StringComparison.OrdinalIgnoreCase))
                    fileId = CanonicalRootId;

                if (!Nodes.TryGetValue(fileId, out var node))
                    return Error(HttpStatusCode.NotFound, "notFound");

                if (request.Method == HttpMethod.Get && query["alt"] == "media")
                {
                    Interlocked.Increment(ref MediaRangeRequests);
                    if (revision is not null && ForbidRevisionReads)
                        return Error(HttpStatusCode.Forbidden, "forbidden");
                    var content = node.Content;
                    if (revision is not null && !node.Revisions.TryGetValue(revision, out content))
                        return Error(HttpStatusCode.NotFound, "revisionNotFound");

                    if (request.Headers.Range is null)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content!) };

                    var range = request.Headers.Range.Ranges.Single();
                    var from = (int)range.From!.Value;
                    if (from >= content!.Length)
                    {
                        var r416 = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new StringContent("{}") };
                        r416.Content.Headers.ContentRange = new ContentRangeHeaderValue(content.Length);
                        return r416;
                    }
                    var to = (int)Math.Min(range.To!.Value, content.Length - 1);
                    var slice = content[from..(to + 1)];
                    var partialContent = CustomRangeContent?.Invoke(from, slice) ?? new ByteArrayContent(slice);
                    var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = partialContent };
                    partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, content.Length);
                    return partial;
                }

                if (request.Method == HttpMethod.Get)
                    return JsonResponse(ToJson(node));

                if (request.Method == HttpMethod.Patch)
                {
                    var change = JsonNode.Parse(body!)!;
                    if (change["parents"] is not null) return Error(HttpStatusCode.Forbidden, "fieldNotWritable");
                    if ((bool?)change["trashed"] is { } trashedVal)
                    {
                        node.Trashed = trashedVal;
                        if (trashedVal) TrashedIds.Add(node.Id);
                    }
                    if ((string?)change["name"] is { } newName) node.Name = newName;
                    if ((string?)change["modifiedTime"] is { } modText)
                        node.Modified = DateTime.Parse(modText, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
                    if (query["addParents"] is { } toParent)
                    {
                        if (query["removeParents"] != node.Parent) return Error(HttpStatusCode.BadRequest, "badParent");
                        node.Parent = toParent;
                    }
                    node.Version++;
                    Changes.Add(node.Id);
                    return JsonResponse(ToJson(node));
                }
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {uri}");
        }

        private async Task<HttpResponseMessage> HandleUploadAsync(HttpRequestMessage request, string path, System.Collections.Specialized.NameValueCollection query, CancellationToken cancellationToken)
        {
            if (query["upload_id"] is { } sessionId)
            {
                if (request.Method == HttpMethod.Delete)
                {
                    lock (Nodes)
                    {
                        if (_sessions.TryGetValue(sessionId, out var s)) s.Cancelled = true;
                        Interlocked.Increment(ref CancelledSessions);
                        return new HttpResponseMessage((HttpStatusCode)499) { Content = new StringContent("") };
                    }
                }

                var chunk = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var range = request.Content?.Headers.ContentRange;
                lock (Nodes)
                {
                    if (!_sessions.TryGetValue(sessionId, out var s) || s.Cancelled)
                        return Error(HttpStatusCode.NotFound, "notFound");
                    if (s.Done is { } done) return JsonResponse(ToJson(done));

                    if (range?.From is { } from && chunk.Length > 0)
                    {
                        if (from != s.Received.Length) return Error(HttpStatusCode.BadRequest, "badRange");
                        s.Received.Write(chunk, 0, chunk.Length);
                    }

                    // Complete when Content-Range specifies total length (range.Length != null) and received == total.
                    var finalTotal = range?.Length ?? s.AnnouncedTotal;
                    if (finalTotal is null || s.Received.Length < finalTotal.Value)
                    {
                        var more = new HttpResponseMessage((HttpStatusCode)308) { Content = new StringContent("") };
                        if (s.Received.Length > 0)
                            more.Headers.TryAddWithoutValidation("Range", $"bytes=0-{s.Received.Length - 1}");
                        return more;
                    }

                    var committed = CommitUploadLocked(s.ExistingId, s.Parent, s.Name, s.Modified, s.Received.ToArray());
                    s.Done = committed;
                    return JsonResponse(ToJson(committed));
                }
            }

            var existingId = path.EndsWith("/files", StringComparison.Ordinal) ? null : Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);

            if (query["uploadType"] == "resumable")
            {
                var metaText = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var meta = JsonNode.Parse(metaText)!;
                lock (Nodes)
                {
                    if (request.Method == HttpMethod.Patch && meta["parents"] is not null)
                        return Error(HttpStatusCode.Forbidden, "fieldNotWritable");
                    if (existingId is not null && !Nodes.ContainsKey(existingId))
                        return Error(HttpStatusCode.NotFound, "notFound");

                    Interlocked.Increment(ref ResumableStarts);
                    var sid = "s" + Interlocked.Increment(ref _nextSession);
                    long? announced = request.Headers.TryGetValues("X-Upload-Content-Length", out var vals)
                        ? long.Parse(vals.First())
                        : null;
                    _sessions[sid] = new UploadSession
                    {
                        ExistingId = existingId,
                        Parent = (string?)meta["parents"]?[0],
                        Name = (string?)meta["name"],
                        Modified = (string?)meta["modifiedTime"] is { } mt ? DateTime.Parse(mt, null, System.Globalization.DateTimeStyles.AdjustToUniversal) : null,
                        AnnouncedTotal = announced
                    };
                    var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
                    resp.Headers.Location = new Uri($"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={sid}");
                    return resp;
                }
            }

            // Multipart upload
            var parts = ((MultipartContent)request.Content!).ToList();
            var metaJson = JsonNode.Parse(await parts[0].ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!;
            var bytes = await parts[1].ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            lock (Nodes)
            {
                if (request.Method == HttpMethod.Patch && metaJson["parents"] is not null)
                    return Error(HttpStatusCode.Forbidden, "fieldNotWritable");
                Interlocked.Increment(ref MultipartUploads);
                var modified = (string?)metaJson["modifiedTime"] is { } mt ? DateTime.Parse(mt, null, System.Globalization.DateTimeStyles.AdjustToUniversal) : (DateTime?)null;
                var committed = CommitUploadLocked(
                    request.Method == HttpMethod.Patch ? existingId : null,
                    (string?)metaJson["parents"]?[0],
                    (string?)metaJson["name"],
                    modified,
                    bytes);
                return JsonResponse(ToJson(committed));
            }
        }

        private Node CommitUploadLocked(string? existingId, string? parent, string? name, DateTime? modified, byte[] bytes)
        {
            if (existingId is not null)
            {
                var node = Nodes[existingId];
                node.Content = bytes;
                if (modified is { } m) node.Modified = m;
                node.Version += UploadVersionIncrement;
                PushRevision(node);
                Changes.Add(node.Id);
                return node;
            }
            var created = AddFile(parent!, name!, bytes, modified);
            return created;
        }
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = Math.Min(count, data.Length - _offset);
            if (take <= 0) return 0;
            Buffer.BlockCopy(data, _offset, buffer, offset, take);
            _offset += take;
            return take;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var take = Math.Min(buffer.Length, data.Length - _offset);
            if (take <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_offset, take).CopyTo(buffer.Span);
            _offset += take;
            return ValueTask.FromResult(take);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class MemoryTransferSource(string name, byte[] bytes, DateTime? modifiedUtc = null) : ITransferSource
    {
        public string Name => name;
        public bool IsDirectory => false;
        public long Length => bytes.Length;
        public DateTime? ModifiedUtc => modifiedUtc;
        public string? LocalPath => null;
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
        public Task<IReadOnlyList<ITransferSource>> ChildrenAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ITransferSource>>([]);
    }

    // ---------------------------------------------------------------- 1. DriveNameCodec Bijection & Safety Tests

    [Theory]
    [InlineData("normal.txt")]
    [InlineData(@"a\b/c:d*e?f""g<h>i|j")]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("NUL.tar.gz")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("COM1")]
    [InlineData("COM9")]
    [InlineData("LPT1")]
    [InlineData("LPT9")]
    [InlineData("COM\u00B9")]
    [InlineData("COM\u00B2")]
    [InlineData("COM\u00B3")]
    [InlineData("LPT\u00B9")]
    [InlineData("LPT\u00B2")]
    [InlineData("LPT\u00B3")]
    [InlineData("CON .txt")]
    [InlineData("CON..")]
    [InlineData("CON.")]
    [InlineData("CON ")]
    [InlineData("\u201BCON")]
    [InlineData("\u201B\u201BCON")]
    [InlineData("\u201B\u201B\u201BCON")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData(" ")]
    [InlineData("   ")]
    [InlineData("readme.")]
    [InlineData("readme ")]
    [InlineData("a. ")]
    [InlineData("a .")]
    [InlineData("会議：議事録.txt")]
    [InlineData("進捗／100％.xlsx")]
    [InlineData("文末．")]
    [InlineData("末尾スペース\u2420")]
    [InlineData("途中．ドット.txt")]
    [InlineData("途中\u2420スペース.txt")]
    [InlineData("\u201B.")]
    [InlineData("\u201B．")]
    [InlineData("\u201B ")]
    [InlineData("\u201B\u2420")]
    [InlineData("＼／：＊？＂＜＞｜␡")]
    public void DriveNameCodec_is_strict_bijection_and_produces_safe_windows_names(string driveName)
    {
        var win = DriveNameCodec.ToWindowsName(driveName);
        Assert.True(DriveNameCodec.IsSafeName(win), $"ToWindowsName({driveName}) produced unsafe Windows name: {win}");
        var roundTrip = DriveNameCodec.ToDriveName(win);
        Assert.Equal(driveName, roundTrip);
    }

    [Fact]
    public void DriveNameCodec_bijects_all_control_characters_0x00_to_0x1F_and_0x7F()
    {
        for (var code = 0; code <= 0x1F; code++)
        {
            var raw = $"ctrl_{(char)code}_end";
            var win = DriveNameCodec.ToWindowsName(raw);
            Assert.True(DriveNameCodec.IsSafeName(win));
            Assert.Equal(raw, DriveNameCodec.ToDriveName(win));

            // Also verify literal U+2400..U+241F round-trips without colliding with control chars.
            var literalSymbol = $"sym_{(char)(0x2400 + code)}_end";
            var winSym = DriveNameCodec.ToWindowsName(literalSymbol);
            Assert.NotEqual(win, winSym);
            Assert.Equal(literalSymbol, DriveNameCodec.ToDriveName(winSym));
        }

        var delRaw = "before\u007Fafter";
        var delWin = DriveNameCodec.ToWindowsName(delRaw);
        Assert.True(DriveNameCodec.IsSafeName(delWin));
        Assert.Equal(delRaw, DriveNameCodec.ToDriveName(delWin));

        var litDel = "before\u2421after";
        var litDelWin = DriveNameCodec.ToWindowsName(litDel);
        Assert.NotEqual(delWin, litDelWin);
        Assert.Equal(litDel, DriveNameCodec.ToDriveName(litDelWin));
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("会議：議事録.txt")]
    [InlineData("進捗／100％.xlsx")]
    [InlineData("文末．")]
    [InlineData("CON：.txt")]
    [InlineData("途中．ドット.txt")]
    public void DriveNameCodec_windows_to_drive_to_windows_is_idempotent_for_unescaped_windows_names(string windowsName)
    {
        var drive = DriveNameCodec.ToDriveName(windowsName);
        var back = DriveNameCodec.ToWindowsName(drive);
        Assert.Equal(windowsName, back);
    }

    [Fact]
    public void DriveNameCodec_path_helpers_normalize_and_reject_traversal_and_rooted_paths()
    {
        Assert.Equal("", DriveNameCodec.NormalizePath(""));
        Assert.Equal("", DriveNameCodec.NormalizePath("."));
        Assert.Equal("", DriveNameCodec.NormalizePath("/"));
        Assert.Equal("", DriveNameCodec.NormalizePath("\\"));
        Assert.Equal("a/b/c.txt", DriveNameCodec.NormalizePath(@"\a\b/c.txt/"));
        Assert.Equal("a/b", DriveNameCodec.ParentPath("a/b/c.txt"));
        Assert.Equal("c.txt", DriveNameCodec.LeafName("a/b/c.txt"));
        Assert.True(DriveNameCodec.IsInside("a/b/c.txt", "a/b"));
        Assert.False(DriveNameCodec.IsInside("a/b2/c.txt", "a/b"));

        Assert.Throws<ArgumentException>(() => DriveNameCodec.NormalizePath("../secret.txt"));
        Assert.Throws<ArgumentException>(() => DriveNameCodec.NormalizePath("a/../b"));
        Assert.Throws<ArgumentException>(() => DriveNameCodec.NormalizePath(@"C:\Users\test\file.txt"));
        Assert.Throws<ArgumentException>(() => DriveNameCodec.NormalizePath(@"\\server\share\file.txt"));
    }

    // ---------------------------------------------------------------- 2. Duplicate Disambiguation & Exact FileId Binding

    [Fact]
    public void ResolveDirectoryItems_disambiguates_duplicates_deterministically_by_createdTime_and_fileId()
    {
        var t1 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);

        var items = new List<DriveItem>
        {
            // Case-insensitive collision: Report.pdf (later) vs report.PDF (earlier)
            new("id_later_001", "Report.pdf", false, 10, t2, "root", CreatedUtc: t2),
            new("id_early_001", "report.PDF", false, 20, t1, "root", CreatedUtc: t1),
            // Synthetic >8-char common prefix collision
            new("samepref_2", "dup.txt", false, 1, t2, "root", CreatedUtc: t2),
            new("samepref_1", "dup.txt", false, 1, t2, "root", CreatedUtc: t2),
            new("samepref_0", "dup.txt", false, 1, t1, "root", CreatedUtc: t1),
            // Folder duplicate collision
            new("dir_b_999999", "Photos", true, 0, t2, "root", CreatedUtc: t2),
            new("dir_a_111111", "Photos", true, 0, t1, "root", CreatedUtc: t1)
        };

        var resolved = DriveNameCodec.ResolveDirectoryItems(items, showGoogleDocsShortcuts: false);
        var byId = resolved.ToDictionary(r => r.Item.Id, StringComparer.Ordinal);

        Assert.Equal("report.PDF", byId["id_early_001"].WindowsName);
        Assert.False(byId["id_early_001"].IsDisambiguated);
        Assert.Equal("Report (~id_later).pdf", byId["id_later_001"].WindowsName);
        Assert.True(byId["id_later_001"].IsDisambiguated);

        Assert.Equal("dup.txt", byId["samepref_0"].WindowsName);
        Assert.Equal("dup (~samepref).txt", byId["samepref_1"].WindowsName);
        Assert.Equal("dup (~samepref_).txt", byId["samepref_2"].WindowsName);

        Assert.Equal("Photos", byId["dir_a_111111"].WindowsName);
        Assert.Equal("Photos (~dir_b_99)", byId["dir_b_999999"].WindowsName);
    }

    [Fact]
    public async Task Duplicate_files_read_write_move_and_delete_target_only_exact_bound_fileId()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var first = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "notes.txt", "FIRST"u8.ToArray(), createdUtc: t1, id: "first11111");
        var second = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "notes.txt", "SECOND"u8.ToArray(), createdUtc: t2, id: "second2222");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var list = await backend.ListChildrenAsync("");
        Assert.Equal(2, list.Count);
        var entry1 = Assert.Single(list, e => e.ObjectId == first.Id);
        var entry2 = Assert.Single(list, e => e.ObjectId == second.Id);
        Assert.Equal("notes.txt", entry1.Path);
        Assert.Equal("notes (~second22).txt", entry2.Path);

        // Read second -> gets SECOND without touching first
        using var ms = new MemoryStream();
        await backend.ReadFileAsync(entry2.Path, ms);
        Assert.Equal("SECOND", Encoding.UTF8.GetString(ms.ToArray()));

        // Overwrite second -> updates ONLY second.Id
        var updated2 = await backend.PutVersionEntryAsync(entry2.Path, new MemoryStream("SECOND-V2"u8.ToArray()), entry2, null);
        Assert.NotNull(updated2);
        Assert.Equal(second.Id, updated2!.ObjectId);
        Assert.Equal("FIRST"u8.ToArray(), first.Content);
        Assert.Equal("SECOND-V2"u8.ToArray(), second.Content);

        // Move second -> moves ONLY second.Id
        Assert.True(await backend.MoveAsync(entry2.Path, "renamed.txt"));
        Assert.Equal("notes.txt", first.Name);
        Assert.Equal("renamed.txt", second.Name);

        // Delete renamed second -> trashes ONLY second.Id
        await backend.DeleteAsync("renamed.txt");
        Assert.False(first.Trashed);
        Assert.True(second.Trashed);
    }

    // ---------------------------------------------------------------- 3. Google Docs .url Toggle & Safety

    [Fact]
    public async Task Google_docs_shortcut_toggle_sanitization_and_readonly_protection()
    {
        var drive = new FakePassthroughDrive();
        drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "SubFolder", id: "sub1");
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "ValidDoc", [],
            id: "gdoc1",
            mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/gdoc1/edit");
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "MaliciousDoc", [],
            id: "gdoc2",
            mimeType: "application/vnd.google-apps.spreadsheet",
            webViewLink: "https://evil.example/ok\r\nIconFile=\\\\attacker\\share");
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "HttpDoc", [],
            id: "gdoc3",
            mimeType: "application/vnd.google-apps.presentation",
            webViewLink: "javascript:alert(1)");
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "LinkItem", [],
            id: "shortcut1",
            mimeType: DriveNameCodec.ShortcutMimeType);

        var showDocs = false;
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", () => showDocs);

        // Toggle OFF: only folder visible; Docs and .shortcut excluded
        var hiddenList = await backend.ListChildrenAsync("");
        Assert.Single(hiddenList);
        Assert.Equal("SubFolder", hiddenList[0].Path);

        // Toggle ON: Docs appear as .url; .shortcut still excluded
        showDocs = true;
        backend.InvalidateAllListings();
        var visibleList = await backend.ListChildrenAsync("");
        Assert.Equal(4, visibleList.Count);
        Assert.DoesNotContain(visibleList, e => e.ObjectId == "shortcut1");

        var validDoc = Assert.Single(visibleList, e => e.ObjectId == "gdoc1");
        Assert.Equal("ValidDoc.url", validDoc.Path);

        // Reading .url triggers 0 alt=media requests and matches PlaintextSize
        var mediaBefore = drive.MediaRangeRequests;
        using var handle = await backend.OpenReadAsync("ValidDoc.url", validDoc.PlaintextSize, validDoc.Revision);
        var buf = new byte[validDoc.PlaintextSize];
        var read = await handle.ReadAsync(0, buf, CancellationToken.None);
        Assert.Equal(validDoc.PlaintextSize, read);
        Assert.Equal("[InternetShortcut]\r\nURL=https://docs.google.com/document/d/gdoc1/edit\r\n", Encoding.UTF8.GetString(buf));
        Assert.Equal(mediaBefore, drive.MediaRangeRequests);

        // Unsafe CRLF & non-https webViewLinks fall back to https://drive.google.com/open?id=...
        using var ms2 = new MemoryStream();
        await backend.ReadFileAsync("MaliciousDoc.url", ms2);
        Assert.Equal("[InternetShortcut]\r\nURL=https://drive.google.com/open?id=gdoc2\r\n", Encoding.UTF8.GetString(ms2.ToArray()));

        using var ms3 = new MemoryStream();
        await backend.ReadFileAsync("HttpDoc.url", ms3);
        Assert.Equal("[InternetShortcut]\r\nURL=https://drive.google.com/open?id=gdoc3\r\n", Encoding.UTF8.GetString(ms3.ToArray()));

        // Overwrite & timestamp modification are rejected with UnauthorizedAccessException
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.PutFileAsync("ValidDoc.url", new MemoryStream("x"u8.ToArray())));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.PutVersionEntryAsync("ValidDoc.url", new MemoryStream("x"u8.ToArray()), validDoc, null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.SetModifiedTimeAsync("ValidDoc.url", DateTime.UtcNow));

        // Renaming without .url is rejected; renaming keeping .url strips .url on Drive
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.MoveAsync("ValidDoc.url", "ValidDoc.txt"));
        Assert.True(await backend.MoveAsync("ValidDoc.url", "SubFolder/RenamedDoc.url"));
        Assert.Equal("RenamedDoc", drive.Nodes["gdoc1"].Name);
        Assert.Equal("sub1", drive.Nodes["gdoc1"].Parent);
    }

    // ---------------------------------------------------------------- 4. OpenReadAsync 1 MiB Buffer, Fallback & Change Detection

    [Fact]
    public async Task OpenReadAsync_1MiB_sliding_buffer_viewer_403_fallback_and_remote_size_change()
    {
        var drive = new FakePassthroughDrive();
        var data = new byte[2 * 1024 * 1024 + 4096]; // 2 MiB + 4 KiB
        RandomNumberGenerator.Fill(data);
        var file = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "movie.bin", data, id: "movie1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var list = await backend.ListChildrenAsync("");
        var entry = Assert.Single(list);

        // 16 sequential 64 KiB reads (total 1 MiB) -> ONLY 1 HTTP Range request!
        using (var handle = await backend.OpenReadAsync("movie.bin", data.Length, entry.Revision))
        {
            var chunk = new byte[64 * 1024];
            for (var i = 0; i < 16; i++)
            {
                var offset = (long)i * chunk.Length;
                var n = await handle.ReadAsync(offset, chunk, CancellationToken.None);
                Assert.Equal(chunk.Length, n);
                Assert.True(chunk.AsSpan().SequenceEqual(data.AsSpan((int)offset, chunk.Length)));
            }
            Assert.Equal(1, drive.MediaRangeRequests);

            // Random seek beyond 1 MiB triggers 2nd Range request
            var farOffset = 1_500_000L;
            var farBuf = new byte[4096];
            var n2 = await handle.ReadAsync(farOffset, farBuf, CancellationToken.None);
            Assert.Equal(4096, n2);
            Assert.True(farBuf.AsSpan().SequenceEqual(data.AsSpan((int)farOffset, 4096)));
            Assert.Equal(2, drive.MediaRangeRequests);
        }

        // HeadRevisionId 403 Forbidden (shared viewer) falls back cleanly to revisionId: null
        drive.ForbidRevisionReads = true;
        using (var handle = await backend.OpenReadAsync("movie.bin", data.Length, entry.Revision))
        {
            var buf = new byte[128];
            var n = await handle.ReadAsync(0, buf, CancellationToken.None);
            Assert.Equal(128, n);
            Assert.True(buf.AsSpan().SequenceEqual(data.AsSpan(0, 128)));
        }

        // Remote size change before open throws StorageFileChangedException
        drive.OverwriteRemote(file.Id, new byte[512]);
        await Assert.ThrowsAsync<StorageFileChangedException>(() =>
            backend.OpenReadAsync("movie.bin", data.Length, entry.Revision));

        // Remote size change mid-read (without revision binding) throws StorageFileChangedException
        drive.ForbidRevisionReads = false;
        drive.OmitHeadRevision = true;
        var small2 = new byte[1_500_000];
        RandomNumberGenerator.Fill(small2);
        var file2 = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "growing.bin", small2, id: "grow1");
        using var growHandle = await backend.OpenReadAsync("growing.bin", small2.Length, null);
        var firstPart = new byte[4096];
        Assert.Equal(4096, await growHandle.ReadAsync(0, firstPart, CancellationToken.None));
        drive.OverwriteRemote(file2.Id, new byte[1_600_000]);
        await Assert.ThrowsAsync<StorageFileChangedException>(() =>
            growHandle.ReadAsync(1_200_000, new byte[4096], CancellationToken.None));
    }

    // ---------------------------------------------------------------- 5. Uploads (Seekable/Non-Seekable, 0B, Multipart, Resumable, Optimistic Lock)

    [Fact]
    public async Task PutVersionEntryAsync_supports_0B_small_and_large_seekable_and_non_seekable_streams_and_optimistic_locks()
    {
        var drive = new FakePassthroughDrive();
        var api = drive.CreateApi(chunkSize: 256 * 1024);
        await using var backend = new PassthroughDriveBackend(api, "root");

        // 0-byte non-seekable createOnly
        var emptyEntry = await backend.PutVersionEntryAsync("empty.bin", new NonSeekableStream([]), expected: null, modifiedUtc: null);
        Assert.NotNull(emptyEntry);
        Assert.Equal(0, emptyEntry!.PlaintextSize);
        Assert.Equal(1, drive.MultipartUploads);

        // createOnly conflict when expected == null and file already exists
        await Assert.ThrowsAsync<StorageConflictException>(() =>
            backend.PutVersionEntryAsync("empty.bin", new MemoryStream("abc"u8.ToArray()), expected: null, modifiedUtc: null));

        // Small non-seekable overwrite with matching expected entry
        var smallBytes = RandomNumberGenerator.GetBytes(128 * 1024);
        var updatedSmall = await backend.PutVersionEntryAsync("empty.bin", new NonSeekableStream(smallBytes), expected: emptyEntry, modifiedUtc: null);
        Assert.NotNull(updatedSmall);
        Assert.Equal(smallBytes.Length, updatedSmall!.PlaintextSize);
        Assert.Equal(smallBytes, drive.Nodes[emptyEntry.ObjectId!].Content);
        Assert.Equal(2, drive.MultipartUploads);

        // Optimistic lock conflict when remote changed
        drive.OverwriteRemote(emptyEntry.ObjectId!, "remote-edit"u8.ToArray());
        await Assert.ThrowsAsync<StorageConflictException>(() =>
            backend.PutVersionEntryAsync("empty.bin", new MemoryStream("stale-write"u8.ToArray()), expected: updatedSmall, modifiedUtc: null));

        // Large > 5 MiB non-seekable stream triggers resumable upload (length: -1) with 0 local disk temp files
        var largeBytes = RandomNumberGenerator.GetBytes(DriveApi.SmallUpload + 300_000);
        var largeEntry = await backend.PutVersionEntryAsync("large-nonseek.bin", new NonSeekableStream(largeBytes), expected: null, modifiedUtc: null);
        Assert.NotNull(largeEntry);
        Assert.Equal(largeBytes.Length, largeEntry!.PlaintextSize);
        Assert.Equal(largeBytes, drive.Nodes[largeEntry.ObjectId!].Content);
        Assert.Equal(1, drive.ResumableStarts);

        // Large > 5 MiB seekable overwrite with mid-upload remote edit aborts resumable session before final commit
        var secondLarge = RandomNumberGenerator.GetBytes(DriveApi.SmallUpload + 300_000);
        var remoteEditedDuringUpload = false;
        drive.BeforeRequest = req =>
        {
            if (!remoteEditedDuringUpload && req.Method == HttpMethod.Put && req.RequestUri!.Query.Contains("upload_id="))
            {
                remoteEditedDuringUpload = true;
                drive.OverwriteRemote(largeEntry.ObjectId!, "concurrent-change"u8.ToArray());
            }
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<StorageConflictException>(() =>
            backend.PutVersionEntryAsync("large-nonseek.bin", new MemoryStream(secondLarge), expected: largeEntry, modifiedUtc: null));
        Assert.Equal(1, drive.CancelledSessions);
        Assert.Equal("concurrent-change"u8.ToArray(), drive.Nodes[largeEntry.ObjectId!].Content);
    }

    // ---------------------------------------------------------------- 6. Root Canonical Resolution, Changes Feed, DeleteEmptyDirectoryAsync & CopyAsync

    [Fact]
    public async Task Root_resolution_changes_feed_and_hidden_google_doc_empty_directory_guard()
    {
        var drive = new FakePassthroughDrive();
        var folderWithDoc = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "HasHiddenDoc", id: "dir_hidden");
        drive.AddFile(folderWithDoc.Id, "SecretDoc", [], id: "hidden_doc_1", mimeType: "application/vnd.google-apps.document");
        var trulyEmpty = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "TrulyEmpty", id: "dir_empty");

        var tempChangesDir = Path.Combine(Path.GetTempPath(), "plaindrive-test-changes-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var backend = new PassthroughDriveBackend(
                drive.CreateApi(),
                "root",
                showGoogleDocsShortcuts: () => false,
                cursorAccount: "user@example.com",
                changesFolderOverride: tempChangesDir);

            // Initial list shows both folders; HasHiddenDoc looks empty in UI when ShowGoogleDocsShortcuts == false
            var rootItems = await backend.ListChildrenAsync("");
            Assert.Equal(2, rootItems.Count);
            Assert.Empty(await backend.ListChildrenAsync("HasHiddenDoc"));

            // DeleteEmptyDirectoryAsync MUST refuse to trash HasHiddenDoc because it holds a hidden Google Doc!
            Assert.False(await backend.DeleteEmptyDirectoryAsync("HasHiddenDoc"));
            Assert.False(folderWithDoc.Trashed);

            // TrulyEmpty CAN be trashed
            Assert.True(await backend.DeleteEmptyDirectoryAsync("TrulyEmpty"));
            Assert.True(trulyEmpty.Trashed);

            // Changes feed: first call starts feed and returns null
            Assert.Null(await backend.ChangedDirectoriesAsync());

            // Remote file added directly under canonical root ID -> detected as "" (root)
            drive.AddFile(FakePassthroughDrive.CanonicalRootId, "remote_new.txt", "hello"u8.ToArray(), id: "remote1");
            var changed = await backend.ChangedDirectoriesAsync();
            Assert.NotNull(changed);
            Assert.Contains("", changed!);

            // Verify server-side CopyAsync of folder copies children with 0 media downloads
            var srcFolder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "SrcTree", id: "src_tree");
            drive.AddFile(srcFolder.Id, "a.txt", "AAA"u8.ToArray(), id: "src_a");
            var mediaBefore = drive.MediaRangeRequests;
            Assert.True(await backend.CopyAsync("SrcTree", "DstTree"));
            Assert.Equal(mediaBefore, drive.MediaRangeRequests);
            Assert.Equal(1, drive.CopyRequests);
            await Assert.ThrowsAsync<IOException>(() => backend.CopyAsync("SrcTree", "SrcTree/Sub"));
        }
        finally
        {
            if (Directory.Exists(tempChangesDir))
                Directory.Delete(tempChangesDir, recursive: true);
        }
    }

    // ---------------------------------------------------------------- 7. PassthroughVaultFileSystem & InMemoryDemoDriveBackend

    [Fact]
    public async Task PassthroughVaultFileSystem_contractA_search_and_seekable_stream()
    {
        var drive = new FakePassthroughDrive();
        var sub = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Work", id: "work_id");
        drive.AddFile(sub.Id, "quarterly_report.txt", "0123456789ABCDEF"u8.ToArray(), id: "rep_1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        await using var fs = new PassthroughVaultFileSystem("drive-1", "My Drive", backend);

        var rootKey = await fs.DirectoryKeyAsync("");
        Assert.Equal(new DirectoryKey("drive-1", DirectoryKey.Top), rootKey);

        var workKey = await fs.DirectoryKeyAsync("Work");
        Assert.Equal(new DirectoryKey("drive-1", "work_id"), workKey);

        var (items, verifiedKey) = await fs.ListVerifiedAsync("Work", workKey);
        Assert.NotNull(items);
        Assert.Equal(workKey, verifiedKey);
        Assert.Single(items!);

        // Wrong DirectoryKey rejected by WriteConfirmedAsync
        var wrongKey = new DirectoryKey("drive-1", "another_folder_id");
        await Assert.ThrowsAsync<DirectoryReplacedException>(() =>
            fs.WriteConfirmedAsync("Work/new.txt", new MemoryTransferSource("new.txt", "hi"u8.ToArray()), wrongKey));

        // WriteConfirmedCreateOnlyAsync succeeds with matching key and reports progress
        long reported = 0;
        var written = await fs.WriteConfirmedCreateOnlyAsync(
            "Work/new.txt",
            new MemoryTransferSource("new.txt", "hello world"u8.ToArray()),
            workKey,
            progress: bytes => reported = bytes);
        Assert.NotNull(written);
        Assert.Equal(11, reported);

        // OpenReadAsync returns seekable stream
        await using (var stream = await fs.OpenReadAsync("Work/quarterly_report.txt"))
        {
            Assert.True(stream.CanSeek);
            stream.Seek(10, SeekOrigin.Begin);
            var tail = new byte[6];
            var read = await stream.ReadAsync(tail);
            Assert.Equal(6, read);
            Assert.Equal("ABCDEF", Encoding.UTF8.GetString(tail));
        }

        // WarmTreeAsync + SearchAsync
        await fs.WarmTreeAsync();
        var found = await fs.SearchAsync("", "quarterly");
        Assert.Single(found);
        Assert.Equal("Work/quarterly_report.txt", found[0].Path);
    }

    [Fact]
    public async Task InMemoryDemoDriveBackend_serves_samples_toggles_docs_and_rejects_mutations()
    {
        var showDocs = false;
        await using var demo = new InMemoryDemoDriveBackend(() => showDocs);

        var rootItems = await demo.ListChildrenAsync("");
        Assert.Contains(rootItems, e => e.Path == "README.txt" && !e.IsDirectory);
        Assert.Contains(rootItems, e => e.Path == "デモドライブへようこそ！.txt" && !e.IsDirectory);
        Assert.Contains(rootItems, e => e.Path == ".ここを見つけたあなたへ（隠しメモ）.txt" && !e.IsDirectory);
        Assert.Contains(rootItems, e => e.Path == "サンプル書類" && e.IsDirectory);
        Assert.Contains(rootItems, e => e.Path == "PlainDriveよもやま話" && e.IsDirectory);
        Assert.Contains(rootItems, e => e.Path == ".いにしえの隠し部屋" && e.IsDirectory);

        var expectedMinutesPath = $"サンプル書類/{DriveNameCodec.ToWindowsName("会議:議事録_2026/12(確定版?).txt")}";
        var docsOff = await demo.ListChildrenAsync("サンプル書類");
        Assert.Contains(docsOff, e => e.Path == expectedMinutesPath);
        Assert.Contains(docsOff, e => e.Path == "サンプル書類/進行表.csv");
        Assert.Contains(docsOff, e => e.Path == "サンプル書類/進行表 (~7f3a9c12).csv");
        Assert.DoesNotContain(docsOff, e => e.Path.EndsWith(".url", StringComparison.OrdinalIgnoreCase));

        showDocs = true;
        var docsOn = await demo.ListChildrenAsync("サンプル書類");
        Assert.Contains(docsOn, e => e.Path == "サンプル書類/プロジェクト企画書（Googleドキュメント例）.url");
        Assert.Contains(docsOn, e => e.Path == "サンプル書類/月次収支シート（スプレッドシート例）.url");

        var search = await demo.SearchAsync("", "議事録");
        Assert.Single(search);
        Assert.Equal(expectedMinutesPath, search[0].Path);

        // Read works cleanly (UTF-8 CRLF for .txt, UTF-8 BOM + CRLF for .csv)
        using (var ms = new MemoryStream())
        {
            await demo.ReadFileAsync("README.txt", ms);
            var readme = Encoding.UTF8.GetString(ms.ToArray());
            Assert.Contains("PlainDrive", readme);
            Assert.Contains("ひなたMAX@hinatamaxxx", readme);
            Assert.Contains("\r\n", readme);
            Assert.DoesNotContain("\n", readme.Replace("\r\n", "", StringComparison.Ordinal));
        }

        using (var csvMs = new MemoryStream())
        {
            await demo.ReadFileAsync("サンプル書類/進行表.csv", csvMs);
            var bytes = csvMs.ToArray();
            Assert.True(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "CSV must include UTF-8 BOM");
        }

        // All mutations throw UnauthorizedAccessException
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => demo.PutFileAsync("x.txt", new MemoryStream()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => demo.AddDirectoryAsync("newdir"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => demo.DeleteAsync("README.txt"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => demo.MoveAsync("README.txt", "b.txt"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => demo.CopyAsync("README.txt", "b.txt"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => demo.DeleteEmptyDirectoryAsync("サンプル書類"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ((IVaultFileSystem)demo).CreateFolderAsync("newdir"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ((IVaultFileSystem)demo).WriteAsync("x.txt", new MemoryTransferSource("x.txt", [])));
    }

    // ---------------------------------------------------------------- Round 1 Audit Regression Tests (A-1, A-2, A-7, A-8, A-9)

    [Fact]
    public async Task A1_Nfd_Japanese_files_and_folders_resolve_read_write_delete_and_disambiguate_with_Nfc_siblings()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 2, 2, 10, 0, 0, DateTimeKind.Utc);
        // NFD "が.txt" = か (U+304B) + combining voiced mark (U+3099)
        const string nfdFile = "か\u3099.txt";
        const string nfcFile = "が.txt";
        const string nfdFolder = "フォルタ\u3099";
        const string expectedNfcFolder = "フォルダ";

        var fileNfd = drive.AddFile(FakePassthroughDrive.CanonicalRootId, nfdFile, "NFD-DATA"u8.ToArray(), createdUtc: t1, id: "nfdfile11");
        var folderNfd = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, nfdFolder, createdUtc: t1, id: "nfddir111");
        var innerNfd = drive.AddFile(folderNfd.Id, nfdFile, "INNER-NFD"u8.ToArray(), createdUtc: t1, id: "innernfd1");

        // NFC + NFD sibling twins in same folder must disambiguate cleanly in Windows
        var subTwinDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Twins", createdUtc: t1, id: "twinsdir1");
        var twinNfc = drive.AddFile(subTwinDir.Id, nfcFile, "NFC-TWIN"u8.ToArray(), createdUtc: t1, id: "twinnfc01");
        var twinNfd = drive.AddFile(subTwinDir.Id, nfdFile, "NFD-TWIN"u8.ToArray(), createdUtc: t2, id: "twinnfd02");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");

        // 1. Listing exposes NFC WindowsName while preserving raw NFD Item.Name on Drive
        var rootEntries = await backend.ListChildrenAsync("");
        var listedFile = Assert.Single(rootEntries, e => e.ObjectId == fileNfd.Id);
        Assert.Equal(nfcFile, listedFile.Path);
        Assert.Equal(nfdFile, fileNfd.Name);

        // 2. Reading, overwriting, and deleting using NFC path works on NFD Drive item
        using (var ms = new MemoryStream())
        {
            await backend.ReadFileAsync(nfcFile, ms);
            Assert.Equal("NFD-DATA", Encoding.UTF8.GetString(ms.ToArray()));
        }
        var overwritten = await backend.PutVersionEntryAsync(nfcFile, new MemoryStream("NFD-UPDATED"u8.ToArray()), listedFile, null);
        Assert.NotNull(overwritten);
        Assert.Equal("NFD-UPDATED"u8.ToArray(), fileNfd.Content);

        // 3. Listing inside NFD folder succeeds (does not return empty)
        var innerEntries = await backend.ListChildrenAsync(expectedNfcFolder);
        var listedInner = Assert.Single(innerEntries);
        Assert.Equal(innerNfd.Id, listedInner.ObjectId);
        Assert.Equal($"{expectedNfcFolder}/{nfcFile}", listedInner.Path);

        // 4. NFC + NFD twins disambiguate instead of colliding
        var twinEntries = await backend.ListChildrenAsync("Twins");
        Assert.Equal(2, twinEntries.Count);
        Assert.Contains(twinEntries, e => e.ObjectId == twinNfc.Id && e.Path == $"Twins/{nfcFile}");
        Assert.Contains(twinEntries, e => e.ObjectId == twinNfd.Id && e.Path == $"Twins/が (~twinnfd0).txt");

        // 5. Deleting NFC path trashes NFD Drive item
        await backend.DeleteAsync(nfcFile);
        Assert.True(fileNfd.Trashed);
    }

    [Fact]
    public async Task A2_IsCanonicalWindowsName_and_PassthroughDriveBackend_reject_unescaped_Quote()
    {
        var q = DriveNameCodec.Quote;
        Assert.False(DriveNameCodec.IsCanonicalWindowsName(""));
        Assert.False(DriveNameCodec.IsCanonicalWindowsName($"{q}abc.txt"));
        Assert.False(DriveNameCodec.IsCanonicalWindowsName($"mid{q}name.txt"));
        Assert.False(DriveNameCodec.IsCanonicalWindowsName("bad:name.txt"));
        Assert.True(DriveNameCodec.IsCanonicalWindowsName($"{q}{q}abc.txt"));
        Assert.True(DriveNameCodec.IsCanonicalWindowsName($"{q}CON"));
        Assert.True(DriveNameCodec.IsCanonicalWindowsName("report.pdf"));
        Assert.True(DriveNameCodec.IsCanonicalWindowsName("か\u3099.txt"));

        var drive = new FakePassthroughDrive();
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "ok.txt", "OK"u8.ToArray(), id: "ok1");
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");

        await Assert.ThrowsAsync<ArgumentException>(() => backend.PutFileAsync($"{q}bad.txt", new MemoryStream("x"u8.ToArray())));
        await Assert.ThrowsAsync<ArgumentException>(() => backend.PutVersionAsync($"{q}bad2.txt", new MemoryStream("x"u8.ToArray()), expected: null));
        await Assert.ThrowsAsync<ArgumentException>(() => backend.AddDirectoryAsync($"{q}baddir"));
        await Assert.ThrowsAsync<ArgumentException>(() => backend.MoveAsync("ok.txt", $"{q}moved.txt"));
        await Assert.ThrowsAsync<ArgumentException>(() => backend.CopyAsync("ok.txt", $"{q}copied.txt"));

        // Escaped Quote (canonical) is accepted
        await backend.PutFileAsync($"{q}{q}good.txt", new MemoryStream("GOOD"u8.ToArray()));
        var listed = await backend.ListChildrenNowAsync("");
        Assert.Contains(listed, e => e.Path == $"{q}{q}good.txt");
    }

    [Fact]
    public async Task A7_Move_and_Copy_of_disambiguated_item_without_rename_restores_original_Drive_name()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);
        var srcDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Src", createdUtc: t1, id: "src1");
        var dstDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Dst", createdUtc: t1, id: "dst1");
        var dstCopyDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "DstCopy", createdUtc: t1, id: "dstcopy1");

        drive.AddFile(srcDir.Id, "Report.pdf", "ONE"u8.ToArray(), createdUtc: t1, id: "rep111111");
        var dup = drive.AddFile(srcDir.Id, "Report.pdf", "TWO"u8.ToArray(), createdUtc: t2, id: "rep222222");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var srcItems = await backend.ListChildrenAsync("Src");
        var dupEntry = Assert.Single(srcItems, e => e.ObjectId == dup.Id);
        Assert.Equal("Src/Report (~rep22222).pdf", dupEntry.Path);

        // Copy without rename -> destination Drive item has original name "Report.pdf"
        Assert.True(await backend.CopyAsync(dupEntry.Path, "DstCopy/Report (~rep22222).pdf"));
        var copiedList = await backend.ListChildrenNowAsync("DstCopy");
        var copiedEntry = Assert.Single(copiedList);
        Assert.Equal("DstCopy/Report.pdf", copiedEntry.Path);
        Assert.Equal("Report.pdf", drive.Nodes[copiedEntry.ObjectId!].Name);

        // Move without rename -> moved Drive item keeps original name "Report.pdf"
        Assert.True(await backend.MoveAsync(dupEntry.Path, "Dst/Report (~rep22222).pdf"));
        Assert.Equal("Report.pdf", dup.Name);
        Assert.Equal(dstDir.Id, dup.Parent);
        var movedList = await backend.ListChildrenNowAsync("Dst");
        Assert.Single(movedList, e => e.Path == "Dst/Report.pdf" && e.ObjectId == dup.Id);
    }

    [Fact]
    public async Task A8_Folder_CopyAsync_includes_Google_Docs_even_when_ShowGoogleDocsShortcuts_is_false()
    {
        var drive = new FakePassthroughDrive();
        var srcDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Project", id: "proj1");
        drive.AddFile(srcDir.Id, "readme.txt", "hi"u8.ToArray(), id: "file1");
        drive.AddFile(srcDir.Id, "SpecDoc", [], id: "gdoc1",
            mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/gdoc1/edit");
        drive.AddFile(srcDir.Id, "IgnoredShortcut", [], id: "sc1",
            mimeType: DriveNameCodec.ShortcutMimeType);

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", showGoogleDocsShortcuts: () => false);
        Assert.True(await backend.CopyAsync("Project", "ProjectCopy"));

        var copyFolder = drive.Nodes.Values.Single(n => n.Name == "ProjectCopy" && n.IsFolder);
        var copiedChildren = drive.Nodes.Values.Where(n => n.Parent == copyFolder.Id && !n.Trashed).ToList();
        Assert.Contains(copiedChildren, n => n.Name == "readme.txt");
        Assert.Contains(copiedChildren, n => n.Name == "SpecDoc" && n.MimeType == "application/vnd.google-apps.document");
        Assert.DoesNotContain(copiedChildren, n => n.MimeType == DriveNameCodec.ShortcutMimeType);
    }

    [Fact]
    public async Task A9_Cancelled_caller_does_not_leak_in_flight_listing_entry()
    {
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        using var handler = new DelayedListHandler(async () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                startedFirst.TrySetResult(true);
                await releaseFirst.Task;
            }
        });
        var api = new DriveApi(_ => Task.FromResult("tok"), handler);
        await using var backend = new PassthroughDriveBackend(api, "root-id-fixed");

        using var cts = new CancellationTokenSource();
        var firstCall = backend.ListChildrenNowAsync("", cts.Token);
        await startedFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstCall);

        // Let background fetch complete and verify continuation cleans up _inFlightListings
        releaseFirst.TrySetResult(true);
        await Task.Delay(50);

        var field = typeof(PassthroughDriveBackend).GetField("_inFlightListings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        var dict = (System.Collections.ICollection)field!.GetValue(backend)!;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (dict.Count > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Empty(dict);

        var second = await backend.ListChildrenNowAsync("");
        Assert.Single(second);
    }

    // ---------------------------------------------------------------- 9. Round 2 Audit Regression Tests (R2-A1..A4, R2-A6, R2-A7)

    [Fact]
    public async Task R2_A1_Stale_in_flight_listing_cannot_poison_cache_after_mutation_invalidation()
    {
        var drive = new FakePassthroughDrive();
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "initial.txt", "1"u8.ToArray(), id: "f1");

        var firstListStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstList = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listCalls = 0;

        drive.BeforeRequest = async req =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal)
                && Interlocked.Increment(ref listCalls) == 1)
            {
                firstListStarted.TrySetResult(true);
                await releaseFirstList.Task;
            }
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var staleTask = backend.ListChildrenNowAsync("");
        await firstListStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Mutate Drive and invalidate while the first listing is still in-flight.
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "added.txt", "2"u8.ToArray(), id: "f2");
        backend.InvalidateDirectory("");

        // A fresh listing MUST NOT join the pre-invalidation in-flight listing and MUST see both files.
        var fresh = await backend.ListChildrenNowAsync("");
        Assert.Equal(2, fresh.Count);
        Assert.Contains(fresh, e => e.Path == "added.txt");

        // Now let the stale listing finish; it must NOT overwrite _dirCache or Index.Entries.
        releaseFirstList.TrySetResult(true);
        await staleTask;

        var cached = await backend.ListChildrenAsync("");
        Assert.Equal(2, cached.Count);
        Assert.Contains(cached, e => e.Path == "added.txt");
        Assert.True(backend.Index.Entries.ContainsKey("added.txt"));
    }

    [Fact]
    public async Task R2_A2_Moving_or_copying_disambiguated_item_into_folder_with_base_name_does_not_steal_clean_name()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc); // Newer than t2!

        var srcDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Src", createdUtc: t1, id: "src1");
        var dstMoveDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "DstMove", createdUtc: t1, id: "dstm1");
        var dstCopyDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "DstCopy", createdUtc: t1, id: "dstc1");

        drive.AddFile(srcDir.Id, "Report.pdf", "SRC-1"u8.ToArray(), createdUtc: t1, id: "srcfirst1");
        var dup = drive.AddFile(srcDir.Id, "Report.pdf", "SRC-2"u8.ToArray(), createdUtc: t2, id: "srcdup222");

        var existingMoveDst = drive.AddFile(dstMoveDir.Id, "Report.pdf", "DST-KEEP"u8.ToArray(), createdUtc: t3, id: "dstkeep11");
        var existingCopyDst = drive.AddFile(dstCopyDir.Id, "Report.pdf", "COPY-KEEP"u8.ToArray(), createdUtc: t3, id: "cpykeep11");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var srcList = await backend.ListChildrenAsync("Src");
        var dupEntry = Assert.Single(srcList, e => e.ObjectId == dup.Id);
        Assert.Equal("Src/Report (~srcdup22).pdf", dupEntry.Path);

        // Copy into DstCopy which already has Report.pdf: existing file MUST retain clean "Report.pdf".
        Assert.True(await backend.CopyAsync(dupEntry.Path, "DstCopy/Report (~srcdup22).pdf"));
        var copiedList = await backend.ListChildrenNowAsync("DstCopy");
        Assert.Equal(2, copiedList.Count);
        Assert.Single(copiedList, e => e.Path == "DstCopy/Report.pdf" && e.ObjectId == existingCopyDst.Id);
        Assert.Single(copiedList, e => e.Path == "DstCopy/Report (~srcdup22).pdf" && e.ObjectId != existingCopyDst.Id);

        // Move into DstMove which already has a NEWER Report.pdf: existing file MUST NOT be demoted.
        Assert.True(await backend.MoveAsync(dupEntry.Path, "DstMove/Report (~srcdup22).pdf"));
        var movedList = await backend.ListChildrenNowAsync("DstMove");
        Assert.Equal(2, movedList.Count);
        Assert.Single(movedList, e => e.Path == "DstMove/Report.pdf" && e.ObjectId == existingMoveDst.Id);
        Assert.Single(movedList, e => e.Path == "DstMove/Report (~srcdup22).pdf" && e.ObjectId == dup.Id);
        Assert.Equal("Report (~srcdup22).pdf", dup.Name);
    }

    [Fact]
    public async Task R2_A3_ReplaceAsync_preserves_target_fileId_and_clean_name_when_duplicate_sibling_exists()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 2, 3, 0, 0, 0, DateTimeKind.Utc);

        var folder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", createdUtc: t1, id: "docs1");
        var primary = drive.AddFile(folder.Id, "Report.docx", "OLD-PRIMARY"u8.ToArray(), createdUtc: t1, id: "prim11111");
        var duplicate = drive.AddFile(folder.Id, "Report.docx", "OTHER-DUP"u8.ToArray(), createdUtc: t2, id: "dup222222");
        var staged = drive.AddFile(folder.Id, "Report.docx.tmp", "NEW-CONTENT"u8.ToArray(), createdUtc: t3, id: "tmp333333");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var before = await backend.ListChildrenAsync("Docs");
        var primaryEntry = Assert.Single(before, e => e.ObjectId == primary.Id);
        Assert.Equal("Docs/Report.docx", primaryEntry.Path);

        Assert.True(await backend.ReplaceAsync("Docs/Report.docx.tmp", "Docs/Report.docx", primaryEntry.Revision!));

        // Primary fileId and CreatedUtc are preserved; staged temp file is trashed.
        Assert.False(primary.Trashed);
        Assert.True(staged.Trashed);
        Assert.Equal("NEW-CONTENT"u8.ToArray(), primary.Content);
        Assert.Equal("OTHER-DUP"u8.ToArray(), duplicate.Content);

        // Next fresh listing still maps clean "Report.docx" to primary and disambiguated suffix to duplicate.
        var after = await backend.ListChildrenNowAsync("Docs");
        Assert.Equal(2, after.Count);
        Assert.Single(after, e => e.Path == "Docs/Report.docx" && e.ObjectId == primary.Id);
        Assert.Single(after, e => e.Path == "Docs/Report (~dup22222).docx" && e.ObjectId == duplicate.Id);
    }

    [Fact]
    public async Task R2_A4_Folder_CopyAsync_propagates_forbidden_item_errors_and_trashes_rootCopy_on_failure()
    {
        var drive = new FakePassthroughDrive();
        var srcOk = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "SrcOk", id: "srcok1");
        drive.AddFile(srcOk.Id, "keep.txt", "OK"u8.ToArray(), id: "keep1");
        drive.AddFile(srcOk.Id, "RestrictedSite", [], id: "site403", mimeType: "application/vnd.google-apps.site");

        var srcFail = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "SrcFail", id: "srcfail1");
        drive.AddFile(srcFail.Id, "part.txt", "PART"u8.ToArray(), id: "part1");
        drive.AddFile(srcFail.Id, "boom.bin", "BOOM"u8.ToArray(), id: "boom404");

        drive.CopyErrorForId = id => id switch
        {
            "site403" => HttpStatusCode.Forbidden,
            "boom404" => HttpStatusCode.NotFound,
            _ => null
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");

        // 403 Forbidden on a child item propagates honestly instead of silently returning true, and rolls back rootCopy.
        var forbiddenEx = await Assert.ThrowsAsync<DriveApiException>(() => backend.CopyAsync("SrcOk", "DstOk"));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenEx.StatusCode);
        var okRootList = await backend.ListChildrenNowAsync("");
        Assert.DoesNotContain(okRootList, e => e.Path == "DstOk");
        Assert.Contains(drive.Nodes.Values, n => n.Name == "DstOk" && n.Trashed);

        // Fatal error (404 on child copy) aborts and trashes the partial rootCopy folder.
        await Assert.ThrowsAsync<DriveApiException>(() => backend.CopyAsync("SrcFail", "DstFail"));
        var rootList = await backend.ListChildrenNowAsync("");
        Assert.DoesNotContain(rootList, e => e.Path == "DstFail");
        Assert.Contains(drive.Nodes.Values, n => n.Name == "DstFail" && n.Trashed);
    }

    [Fact]
    public async Task R2_A6_CopyAsync_and_ReplaceItemAsync_refuse_invalid_google_doc_shortcut_operations()
    {
        var drive = new FakePassthroughDrive();
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "Spec", [],
            id: "doccopy1",
            mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/doccopy1/edit");
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "target.txt", "KEEP"u8.ToArray(), id: "tgt1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", showGoogleDocsShortcuts: () => true);
        await using var fs = new PassthroughVaultFileSystem("fs-doc", "DocDrive", backend, ownsBackend: false);

        // CopyAsync rejects non-.url destination for a virtual Google Docs shortcut.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.CopyAsync("Spec.url", "Spec.txt"));

        // ReplaceItemAsync rejects a virtual Google Docs shortcut before staging any aside copy.
        var target = await fs.FindAsync("target.txt");
        Assert.NotNull(target);
        var copiesBefore = drive.CopyRequests;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            VaultExplorerWindow.ReplaceItemAsync(fs, move: false, "Spec.url", target!, "target.txt", into: null, CancellationToken.None));
        Assert.Equal(copiesBefore, drive.CopyRequests);
    }

    [Fact]
    public void R2_A7_Disambiguation_MakeAsideName_and_CopyName_remain_canonical_for_escaped_names()
    {
        var t1 = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 4, 2, 0, 0, 0, DateTimeKind.Utc);

        var items = new List<DriveItem>
        {
            new("con11111", "CON.txt", false, 5, t1, "root", CreatedUtc: t1),
            new("con22222", "CON.txt", false, 5, t2, "root", CreatedUtc: t2),
            new("dot11111", "note\uFF0E", false, 5, t1, "root", CreatedUtc: t1),
            new("dot22222", "note\uFF0E", false, 5, t2, "root", CreatedUtc: t2),
            new("doc11111", "CON", false, 0, t1, "root", MimeType: "application/vnd.google-apps.document", CreatedUtc: t1),
            new("doc22222", "CON", false, 0, t2, "root", MimeType: "application/vnd.google-apps.document", CreatedUtc: t2)
        };

        var resolved = DriveNameCodec.ResolveDirectoryItems(items, showGoogleDocsShortcuts: true);
        foreach (var child in resolved)
        {
            var checkName = child.IsGoogleDocShortcut ? child.WindowsName[..^4] : child.WindowsName;
            Assert.True(DriveNameCodec.IsCanonicalWindowsName(checkName),
                $"Resolved child '{child.WindowsName}' (raw '{child.Item.Name}') is not canonical.");
        }

        var asideCon = DriveNameCodec.MakeAsideName($"{DriveNameCodec.Quote}CON.txt", t1);
        var asideDot = DriveNameCodec.MakeAsideName($"note{DriveNameCodec.Quote}\uFF0E", t1);
        Assert.True(DriveNameCodec.IsCanonicalWindowsName(asideCon), $"Aside name not canonical: {asideCon}");
        Assert.True(DriveNameCodec.IsCanonicalWindowsName(asideDot), $"Aside name not canonical: {asideDot}");

        var copyCon = VaultExplorerWindow.CopyName([], $"{DriveNameCodec.Quote}CON.txt", isDirectory: false);
        var copyDot = VaultExplorerWindow.CopyName([], $"note{DriveNameCodec.Quote}\uFF0E", isDirectory: false);
        Assert.True(DriveNameCodec.IsCanonicalWindowsName(copyCon), $"CopyName not canonical: {copyCon}");
        Assert.True(DriveNameCodec.IsCanonicalWindowsName(copyDot), $"CopyName not canonical: {copyDot}");
    }

    [Fact]
    public async Task R3_A1_Folder_CopyAsync_does_not_swallow_quota_or_rate_limit_403_and_trashes_rootCopy()
    {
        var drive = new FakePassthroughDrive();
        var srcQuota = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "SrcQuota", id: "srcq1");
        drive.AddFile(srcQuota.Id, "ok.txt", "OK"u8.ToArray(), id: "qok1");
        drive.AddFile(srcQuota.Id, "quota.bin", "BIG"u8.ToArray(), id: "quota403");

        var srcRate = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "SrcRate", id: "srcr1");
        drive.AddFile(srcRate.Id, "ok.txt", "OK"u8.ToArray(), id: "rok1");
        drive.AddFile(srcRate.Id, "rate.bin", "FAST"u8.ToArray(), id: "rate403");

        drive.CopyErrorDetailForId = id => id switch
        {
            "quota403" => (HttpStatusCode.Forbidden, "storageQuotaExceeded"),
            "rate403" => (HttpStatusCode.Forbidden, "rateLimitExceeded"),
            _ => null
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");

        // storageQuotaExceeded (DriveLimitException, HTTP 403) must NOT be skipped; rootCopy must be trashed.
        await Assert.ThrowsAsync<DriveLimitException>(() => backend.CopyAsync("SrcQuota", "DstQuota"));
        var rootAfterQuota = await backend.ListChildrenNowAsync("");
        Assert.DoesNotContain(rootAfterQuota, e => e.Path == "DstQuota");
        Assert.Contains(drive.Nodes.Values, n => n.Name == "DstQuota" && n.Trashed);

        // Exhausted rateLimitExceeded (DriveApiException, HTTP 403) must NOT be skipped; rootCopy must be trashed.
        var rateEx = await Assert.ThrowsAsync<DriveApiException>(() => backend.CopyAsync("SrcRate", "DstRate"));
        Assert.Equal(HttpStatusCode.Forbidden, rateEx.StatusCode);
        Assert.Equal("rateLimitExceeded", rateEx.Reason);
        var rootAfterRate = await backend.ListChildrenNowAsync("");
        Assert.DoesNotContain(rootAfterRate, e => e.Path == "DstRate");
        Assert.Contains(drive.Nodes.Values, n => n.Name == "DstRate" && n.Trashed);
    }

    [Fact]
    public async Task R3_A2_A3_Dokan_MoveFile_allows_unchanged_google_doc_shortcut_and_local_backend_allows_literal_quote()
    {
        // 1. R3-A2: Cross-folder Dokan move of existing Google Docs shortcut "foo‛．.url" (raw Drive title "foo．") succeeds when leaf is unchanged,
        // while renaming a regular file to non-canonical "foo‛．.url" is still rejected.
        var drive = new FakePassthroughDrive();
        drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Sub", id: "sub1");
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "foo\uFF0E", [],
            id: "docdot1",
            mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/docdot1/edit");
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "plain.txt", "HI"u8.ToArray(), id: "plain1");

        await using (var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", showGoogleDocsShortcuts: () => true))
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "Drive", cts.Token);

            var shortcutName = $"foo{DriveNameCodec.Quote}\uFF0E.url";
            var moveDocInfo = new TestDokanFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\" + shortcutName, DokanFileAccess.Delete, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, moveDocInfo));
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\" + shortcutName, "\\Sub\\" + shortcutName, replace: false, moveDocInfo));
            ops.Cleanup("\\Sub\\" + shortcutName, moveDocInfo);
            ops.CloseFile("\\Sub\\" + shortcutName, moveDocInfo);

            var subEntries = await backend.ListChildrenNowAsync("Sub");
            Assert.Single(subEntries, e => e.Path == $"Sub/{shortcutName}");

            var renameInfo = new TestDokanFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\plain.txt", DokanFileAccess.Delete, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, renameInfo));
            Assert.Equal(NtStatus.ObjectNameInvalid, ops.MoveFile("\\plain.txt", "\\" + shortcutName, replace: false, renameInfo));
            ops.Cleanup("\\plain.txt", renameInfo);
            ops.CloseFile("\\plain.txt", renameInfo);
        }

        // 2. R3-A3: LocalFolderPassthroughBackend allows literal U+201B in Dokan and Explorer suffix/aside helpers without doubling it.
        var localDir = Path.Combine(TestIsolation.Root, "r3-a3-local-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(localDir);
        try
        {
            await using var localBackend = new LocalFolderPassthroughBackend(localDir);
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(localBackend, "Local", cts.Token);

            var literalQuoteName = $"it{DriveNameCodec.Quote}s.txt";
            var createInfo = new TestDokanFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\" + literalQuoteName, DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, createInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\" + literalQuoteName, "OK"u8.ToArray(), out var written, 0, createInfo));
            Assert.Equal(2, written);
            ops.Cleanup("\\" + literalQuoteName, createInfo);
            ops.CloseFile("\\" + literalQuoteName, createInfo);

            Assert.True(File.Exists(Path.Combine(localDir, literalQuoteName)));

            var t = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
            var localCopy = VaultExplorerWindow.CopyName([], literalQuoteName, isDirectory: false, useDriveCodec: false);
            Assert.StartsWith($"it{DriveNameCodec.Quote}s - ", localCopy, StringComparison.Ordinal);
            Assert.EndsWith(".txt", localCopy, StringComparison.Ordinal);
            Assert.DoesNotContain($"{DriveNameCodec.Quote}{DriveNameCodec.Quote}", localCopy, StringComparison.Ordinal);

            var localAside = VaultExplorerWindow.AsideName(literalQuoteName, t, useDriveCodec: false);
            Assert.StartsWith(literalQuoteName + DriveNameCodec.AsideMark, localAside, StringComparison.Ordinal);
            Assert.DoesNotContain($"{DriveNameCodec.Quote}{DriveNameCodec.Quote}", localAside, StringComparison.Ordinal);
        }
        finally
        {
            try { if (Directory.Exists(localDir)) Directory.Delete(localDir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- 10. Astra Audit Regression Tests (A1..A5)

    [Fact]
    public async Task Astra_A1_Cancelled_refill_after_partial_write_does_not_corrupt_cached_range()
    {
        var drive = new FakePassthroughDrive();
        var data = new byte[2 * 1024 * 1024 + 4096];
        Array.Fill(data, (byte)0x11, 0, 1024 * 1024);
        Array.Fill(data, (byte)0xEE, 2 * 1024 * 1024, 4096);
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "video.bin", data, id: "vid_a1");

        using var cancelRefill = new CancellationTokenSource();
        var injected = false;
        drive.CustomRangeContent = (from, slice) =>
        {
            if (from == 2 * 1024 * 1024 && !injected)
            {
                injected = true;
                return new StreamContent(new PartialThenCancelStream(slice, partialBytes: 128, cancelRefill));
            }
            return null;
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var entry = Assert.Single(await backend.ListChildrenAsync(""));
        using var handle = await backend.OpenReadAsync("video.bin", data.Length, entry.Revision);

        var first64 = new byte[64];
        Assert.Equal(64, await handle.ReadAsync(0, first64, CancellationToken.None));
        Assert.True(first64.AsSpan().SequenceEqual(data.AsSpan(0, 64)));

        // Second range refill writes 128 bytes of 0xEE into _buffer[0..128], then cancels mid-transfer.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handle.ReadAsync(2 * 1024 * 1024, new byte[64], cancelRefill.Token));
        Assert.True(injected);

        // Re-reading [0..64) on the same handle must NOT return the partially overwritten 0xEE bytes.
        var reread64 = new byte[64];
        Assert.Equal(64, await handle.ReadAsync(0, reread64, CancellationToken.None));
        Assert.True(reread64.AsSpan().SequenceEqual(data.AsSpan(0, 64)));
    }

    [Fact]
    public async Task Astra_A2_Unpinned_fallback_detects_same_size_remote_edit_on_subsequent_range_read()
    {
        var drive = new FakePassthroughDrive { ForbidRevisionReads = true };
        var data1 = new byte[2 * 1024 * 1024 + 4096];
        Array.Fill(data1, (byte)0x33);
        var data2 = new byte[data1.Length];
        Array.Fill(data2, (byte)0x77);

        var file = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "shared.bin", data1, id: "shared_a2");
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var entry = Assert.Single(await backend.ListChildrenAsync(""));

        using (var handle = await backend.OpenReadAsync("shared.bin", data1.Length, entry.Revision))
        {
            // First read hits 403 on /revisions/{rev} and falls back cleanly to unpinned read.
            var head = new byte[64];
            Assert.Equal(64, await handle.ReadAsync(0, head, CancellationToken.None));
            Assert.True(head.AsSpan().SequenceEqual(data1.AsSpan(0, 64)));

            // Remote edit replaces content with the EXACT same byte size.
            drive.OverwriteRemote(file.Id, data2);

            // Subsequent unpinned range read MUST detect the version/checksum change and throw.
            await Assert.ThrowsAsync<StorageFileChangedException>(() =>
                handle.ReadAsync(1_500_000, new byte[64], CancellationToken.None));
        }

        // Also verify handles opened with HeadRevisionId == null detect same-size edits.
        drive.ForbidRevisionReads = false;
        drive.OmitHeadRevision = true;
        var entry2 = Assert.Single(await backend.ListChildrenNowAsync(""));
        var data3 = new byte[data2.Length];
        Array.Fill(data3, (byte)0x99);
        using (var unpinnedHandle = await backend.OpenReadAsync("shared.bin", data2.Length, entry2.Revision))
        {
            var head = new byte[64];
            Assert.Equal(64, await unpinnedHandle.ReadAsync(0, head, CancellationToken.None));
            drive.OverwriteRemote(file.Id, data3);
            await Assert.ThrowsAsync<StorageFileChangedException>(() =>
                unpinnedHandle.ReadAsync(1_500_000, new byte[64], CancellationToken.None));
        }
    }

    [Fact]
    public async Task Astra_A3_VersionToken_includes_item_id_preventing_wrong_file_trash_after_duplicate_promotion()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Utc);
        var archive = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Archive", createdUtc: t1, id: "arch_a3");

        var docA = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "Spec", [],
            createdUtc: t1, id: "docA", mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/docA/edit");
        var docB = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "Spec", [],
            createdUtc: t2, id: "docB", mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/docB/edit");

        var binA = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "same.bin", "IDENTICAL"u8.ToArray(), createdUtc: t1, id: "binA");
        var binB = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "same.bin", "IDENTICAL"u8.ToArray(), createdUtc: t2, id: "binB");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", showGoogleDocsShortcuts: () => true);
        var list = await backend.ListChildrenAsync("");
        var docAEntry = Assert.Single(list, e => e.ObjectId == "docA");
        var docBEntry = Assert.Single(list, e => e.ObjectId == "docB");
        Assert.Equal("Spec.url", docAEntry.Path);
        Assert.StartsWith("doc:", docAEntry.Revision, StringComparison.Ordinal);
        Assert.NotEqual(docAEntry.Revision, docBEntry.Revision);

        var binAEntry = Assert.Single(list, e => e.ObjectId == "binA");
        var binBEntry = Assert.Single(list, e => e.ObjectId == "binB");
        Assert.NotEqual(binAEntry.Revision, binBEntry.Revision);

        // Move docA and binA out on another device.
        docA.Parent = archive.Id;
        binA.Parent = archive.Id;

        // Owner A2: Google Docs .url shortcuts are read-only and cannot be deleted from PlainDrive.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.DeleteVersionAsync("Spec.url", docAEntry.Revision!));
        Assert.False(docB.Trashed);
        Assert.False(docA.Trashed);

        // Fresh backend deterministically promotes binB to "same.bin", yet version token includes binA's item id so binB is never trashed.
        await using var freshBackend = new PassthroughDriveBackend(drive.CreateApi(), "root", showGoogleDocsShortcuts: () => true);
        Assert.False(await freshBackend.DeleteVersionAsync("same.bin", binAEntry.Revision!));
        Assert.False(binB.Trashed);
        Assert.False(binA.Trashed);
    }

    [Fact]
    public async Task Astra_A4_Concurrent_WriteConfirmedCreateOnlyAsync_on_same_path_serializes_and_prevents_duplicates()
    {
        var drive = new FakePassthroughDrive();
        var folder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Folder", id: "fld_a4");

        var upload1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadStarts = 0;

        drive.BeforeRequest = async req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal)
                && Interlocked.Increment(ref uploadStarts) == 1)
            {
                upload1Started.TrySetResult(true);
                await releaseUpload1.Task;
            }
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        await using var fs = new PassthroughVaultFileSystem("drive-a4", "My Drive", backend, ownsBackend: false);
        var folderKey = await fs.DirectoryKeyAsync("Folder");
        Assert.NotNull(folderKey);

        var firstWrite = fs.WriteConfirmedCreateOnlyAsync(
            "Folder/new.txt",
            new MemoryTransferSource("new.txt", "FIRST-WRITER"u8.ToArray()),
            folderKey);
        await upload1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second concurrent create-only write on the same path must wait on the per-path gate.
        var secondWrite = fs.WriteConfirmedCreateOnlyAsync(
            "Folder/new.txt",
            new MemoryTransferSource("new.txt", "SECOND-WRITER"u8.ToArray()),
            folderKey);
        await Task.Delay(50);
        Assert.False(secondWrite.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref uploadStarts));

        releaseUpload1.TrySetResult(true);

        var created = await firstWrite;
        Assert.NotNull(created);
        await Assert.ThrowsAsync<StorageConflictException>(() => secondWrite);

        var createdNodes = drive.Nodes.Values.Where(n => n.Parent == folder.Id && n.Name == "new.txt" && !n.Trashed).ToList();
        var sole = Assert.Single(createdNodes);
        Assert.Equal("FIRST-WRITER"u8.ToArray(), sole.Content);
    }

    [Fact]
    public async Task Astra_A5_PassthroughReadStream_Position_and_Seek_follow_standard_Stream_contract()
    {
        var payload = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        using var handle = new VaultReadHandle((offset, dst, _) =>
        {
            if (offset < 0 || offset >= payload.Length || dst.Length == 0)
                return Task.FromResult(0);
            var n = (int)Math.Min(dst.Length, payload.Length - offset);
            payload.AsSpan((int)offset, n).CopyTo(dst.Span);
            return Task.FromResult(n);
        });

        await using var stream = new PassthroughVaultFileSystem.PassthroughReadStream(handle, payload.Length);

        Assert.Equal(110, stream.Seek(10, SeekOrigin.End));
        Assert.Equal(110, stream.Position);
        Assert.Equal(0, await stream.ReadAsync(new byte[16]));

        Assert.Equal(100, stream.Seek(-10, SeekOrigin.Current));
        Assert.Equal(100, stream.Position);

        Assert.Equal(95, stream.Seek(-5, SeekOrigin.Current));
        var tail = new byte[10];
        Assert.Equal(5, await stream.ReadAsync(tail));
        Assert.Equal(100, stream.Position);
        Assert.Equal(payload[95..100], tail[..5]);

        Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
        Assert.Throws<IOException>(() => stream.Seek(-101, SeekOrigin.End));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Position = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Seek(0, (SeekOrigin)99));

        stream.Position = 150;
        Assert.Equal(150, stream.Position);
    }

    // ---------------------------------------------------------------- 11. Convergence Delta Audit Regression Tests (A4-1, A4-2, A3-1, C-2)

    [Fact]
    public async Task Astra_A4_1_PathWriteGate_keyed_by_parentFolderId_serializes_across_duplicate_folder_promotion()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);
        var archive = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Archive", createdUtc: t1, id: "arch_a41");
        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", createdUtc: t1, id: "fld_a41_A");
        var folderB = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", createdUtc: t2, id: "fld_a41_B");

        var upload1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadStarts = 0;

        drive.BeforeRequest = async req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal)
                && Interlocked.Increment(ref uploadStarts) == 1)
            {
                upload1Started.TrySetResult(true);
                await releaseUpload1.Task;
            }
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        await using var fs = new PassthroughVaultFileSystem("drive-a4-1", "My Drive", backend, ownsBackend: false);

        var initialRoot = await backend.ListChildrenAsync("");
        var bEntry = Assert.Single(initialRoot, e => e.ObjectId == folderB.Id);
        Assert.Contains("~", bEntry.Path, StringComparison.Ordinal);

        // First writer starts on B's disambiguated path "Docs (~Bid)/new.txt" and pauses mid-upload while holding (Bid, "new.txt").
        var firstWrite = fs.WriteConfirmedCreateOnlyAsync(
            bEntry.Path + "/new.txt",
            new MemoryTransferSource("new.txt", "FIRST-B"u8.ToArray()),
            into: null);
        await upload1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Move A out and refresh root: HIGH-4 keeps B's session-pinned name "Docs (~fld_a41_)" in this mounted session.
        folderA.Parent = archive.Id;
        var refreshedRoot = await backend.ListChildrenNowAsync("");
        var pinnedB = Assert.Single(refreshedRoot, e => e.ObjectId == folderB.Id);
        Assert.Equal(bEntry.Path, pinnedB.Path);

        // Second writer targets B's pinned path — must serialize on the SAME (Bid, "new.txt") gate.
        var secondWrite = fs.WriteConfirmedCreateOnlyAsync(
            bEntry.Path + "/new.txt",
            new MemoryTransferSource("new.txt", "SECOND-B"u8.ToArray()),
            into: null);
        await Task.Delay(50);
        Assert.False(secondWrite.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref uploadStarts));

        releaseUpload1.TrySetResult(true);

        var created = await firstWrite;
        Assert.NotNull(created);
        Assert.Equal(bEntry.Path + "/new.txt", created.Path);
        Assert.True(backend.Index.Entries.ContainsKey(bEntry.Path + "/new.txt"));
        await Assert.ThrowsAsync<StorageConflictException>(() => secondWrite);

        // Fresh backend deterministically gives sole survivor B the clean base name "Docs".
        await using var freshBackend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var freshRoot = await freshBackend.ListChildrenNowAsync("");
        Assert.Equal("Docs", Assert.Single(freshRoot, e => e.ObjectId == folderB.Id).Path);

        var bFiles = drive.Nodes.Values.Where(n => n.Parent == folderB.Id && n.Name == "new.txt" && !n.Trashed).ToList();
        var sole = Assert.Single(bFiles);
        Assert.Equal("FIRST-B"u8.ToArray(), sole.Content);
    }

    [Fact]
    public async Task Astra_A4_2_ExpectedParentFolderId_reverified_after_PathWriteGate_blocks_write_into_promoted_sibling()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);
        var archive = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Archive", createdUtc: t1, id: "arch_a42");
        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", createdUtc: t1, id: "fld_a42_A");
        var folderB = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", createdUtc: t2, id: "fld_a42_B");

        var upload1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadStarts = 0;

        drive.BeforeRequest = async req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal)
                && Interlocked.Increment(ref uploadStarts) == 1)
            {
                upload1Started.TrySetResult(true);
                await releaseUpload1.Task;
            }
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        await using var fs = new PassthroughVaultFileSystem("drive-a4-2", "My Drive", backend, ownsBackend: false);

        var intoA = await fs.DirectoryKeyAsync("Docs");
        Assert.NotNull(intoA);
        Assert.Equal(folderA.Id, intoA.Value.DirectoryId);

        // First write acquires (Aid, "new.txt") gate and pauses mid-upload.
        var firstWrite = fs.WriteConfirmedAsync(
            "Docs/new.txt",
            new MemoryTransferSource("new.txt", "FIRST-A"u8.ToArray()),
            into: intoA);
        await upload1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second write passes pre-check (A is still "Docs") and queues on (Aid, "new.txt") gate.
        var secondWrite = fs.WriteConfirmedAsync(
            "Docs/new.txt",
            new MemoryTransferSource("new.txt", "SECOND-SHOULD-FAIL"u8.ToArray()),
            into: intoA);
        await Task.Delay(50);
        Assert.False(secondWrite.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref uploadStarts));

        // While second write is queued on the gate, move A out WITHOUT any external ListChildrenNowAsync("")
        // so _dirCache[""] is still cached when writer 1 finishes and writer 2 wakes up.
        folderA.Parent = archive.Id;

        releaseUpload1.TrySetResult(true);

        var firstResult = await firstWrite;
        Assert.NotNull(firstResult);
        Assert.Equal("Archive/Docs/new.txt", firstResult.Path);
        Assert.True(backend.Index.Entries.ContainsKey("Archive/Docs/new.txt"));
        Assert.False(backend.Index.Entries.ContainsKey("Docs/new.txt"));
        await Assert.ThrowsAsync<DirectoryReplacedException>(() => secondWrite);

        Assert.DoesNotContain(drive.Nodes.Values, n => n.Parent == folderB.Id && !n.Trashed);
        Assert.False(backend.Index.Entries.ContainsKey("Docs/new.txt"));
        Assert.Equal(1, Volatile.Read(ref uploadStarts));
    }

    [Fact]
    public async Task Astra_A3_1_Dokan_MoveFile_replace_with_duplicate_siblings_rebinds_handles_to_preserved_target()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);
        var doc1 = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "doc.docx", "OLD-DOC-1"u8.ToArray(), createdUtc: t1, id: "doc1_a31");
        var doc2 = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "doc.docx", "SIBLING-DOC-2"u8.ToArray(), createdUtc: t2, id: "doc2_a31");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "Drive", cts.Token);

        // Part 1: Committed write-session handle writes ~tmp, flushes, replaces doc.docx (with duplicate sibling),
        // then performs SetFileTime and ReadFile on that SAME handle.
        var newBytes = "REPLACED-PAYLOAD-A3-1"u8.ToArray();
        var writeInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\~tmp",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete,
            FileShare.ReadWrite,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            writeInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\~tmp", newBytes, out var written, 0, writeInfo));
        Assert.Equal(newBytes.Length, written);
        Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\~tmp", writeInfo));

        Assert.Equal(DokanResult.Success, ops.MoveFile("\\~tmp", "\\doc.docx", replace: true, writeInfo));
        Assert.False(doc1.Trashed);
        Assert.False(doc2.Trashed);
        Assert.Equal(newBytes, doc1.Content);

        var targetTime = new DateTime(2026, 7, 15, 12, 30, 0, DateTimeKind.Utc);
        Assert.Equal(DokanResult.Success, ops.SetFileTime("\\doc.docx", null, null, targetTime, writeInfo));

        var postBuf = new byte[newBytes.Length];
        Assert.Equal(DokanResult.Success, ops.ReadFile("\\doc.docx", postBuf, out var postRead, 0, writeInfo));
        Assert.Equal(newBytes.Length, postRead);
        Assert.Equal(newBytes, postBuf);

        ops.Cleanup("\\doc.docx", writeInfo);
        ops.CloseFile("\\doc.docx", writeInfo);

        // Part 2: Peer handle with an active VaultReadHandle on ~tmp2 (>1 MiB) must drop the trashed read handle
        // and rebind to doc1_a31 so reading past the initial 1 MiB read-ahead window succeeds after ReplaceAsync.
        var largeBytes = new byte[1_200_000];
        for (var i = 0; i < largeBytes.Length; i++)
            largeBytes[i] = (byte)(i * 17);
        var tmp2 = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "~tmp2", largeBytes, createdUtc: t2, id: "tmp2_a31");
        await backend.ListChildrenNowAsync("");

        var moveInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\~tmp2",
            DokanFileAccess.GenericRead | DokanFileAccess.Delete | DokanFileAccess.WriteAttributes,
            FileShare.ReadWrite | FileShare.Delete,
            FileMode.Open,
            FileOptions.None,
            FileAttributes.Normal,
            moveInfo));

        var peerInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\~tmp2",
            DokanFileAccess.GenericRead,
            FileShare.ReadWrite | FileShare.Delete,
            FileMode.Open,
            FileOptions.None,
            FileAttributes.Normal,
            peerInfo));
        var peerHead = new byte[64];
        Assert.Equal(DokanResult.Success, ops.ReadFile("\\~tmp2", peerHead, out var peerHeadRead, 0, peerInfo));
        Assert.Equal(64, peerHeadRead);

        Assert.Equal(DokanResult.Success, ops.MoveFile("\\~tmp2", "\\doc.docx", replace: true, moveInfo));
        Assert.True(tmp2.Trashed);
        Assert.False(doc1.Trashed);
        Assert.Equal(largeBytes.Length, doc1.Content.Length);

        var targetTime2 = new DateTime(2026, 7, 16, 12, 30, 0, DateTimeKind.Utc);
        Assert.Equal(DokanResult.Success, ops.SetFileTime("\\doc.docx", null, null, targetTime2, moveInfo));

        var peerTail = new byte[64];
        Assert.Equal(DokanResult.Success, ops.ReadFile("\\doc.docx", peerTail, out var peerTailRead, 1_100_000, peerInfo));
        Assert.Equal(64, peerTailRead);
        Assert.True(peerTail.AsSpan().SequenceEqual(largeBytes.AsSpan(1_100_000, 64)));

        ops.Cleanup("\\doc.docx", peerInfo);
        ops.CloseFile("\\doc.docx", peerInfo);
        ops.Cleanup("\\doc.docx", moveInfo);
        ops.CloseFile("\\doc.docx", moveInfo);
    }

    [Fact]
    public async Task Fable_C2_Unpinned_fallback_allows_metadata_only_version_increment_when_md5_and_size_unchanged()
    {
        var drive = new FakePassthroughDrive { ForbidRevisionReads = true };
        var data = new byte[2 * 1024 * 1024 + 4096];
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)(i * 31);

        var file = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "shared-meta.bin", data, id: "shared_c2");
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var entry = Assert.Single(await backend.ListChildrenAsync(""));

        using var handle = await backend.OpenReadAsync("shared-meta.bin", data.Length, entry.Revision);

        var head = new byte[64];
        Assert.Equal(64, await handle.ReadAsync(0, head, CancellationToken.None));
        Assert.True(head.AsSpan().SequenceEqual(data.AsSpan(0, 64)));

        // Simulate a metadata-only remote edit (e.g. rename/star) that increments Version without changing bytes/MD5.
        lock (drive.Nodes)
        {
            file.Name = "shared-meta-renamed.bin";
            file.Version++;
        }

        var later = new byte[64];
        Assert.Equal(64, await handle.ReadAsync(1_500_000, later, CancellationToken.None));
        Assert.True(later.AsSpan().SequenceEqual(data.AsSpan(1_500_000, 64)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fable_Opus_F3_1_Dokan_MoveFile_replace_does_not_rebind_stale_RAM_after_remote_edit_of_source(bool withDuplicateSibling)
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);
        var doc1 = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "doc.docx", "OLD-DOC-1"u8.ToArray(), createdUtc: t1, id: "doc1_f31");
        if (withDuplicateSibling)
            drive.AddFile(FakePassthroughDrive.CanonicalRootId, "doc.docx", "SIBLING-DOC-2"u8.ToArray(), createdUtc: t2, id: "doc2_f31");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "Drive", cts.Token);

        var writeInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\~tmp",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete,
            FileShare.ReadWrite,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            writeInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\~tmp", "AAAA"u8.ToArray(), out var w1, 0, writeInfo));
        Assert.Equal(4, w1);
        Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\~tmp", writeInfo));

        // Remotely modify ~tmp on Drive right before MoveFile(replace: true) while the handle retains "AAAA" in RAM.
        var tmpNode = Assert.Single(drive.Nodes.Values, n => n.Name == "~tmp" && !n.Trashed);
        drive.OverwriteRemote(tmpNode.Id, "BBBB"u8.ToArray());

        Assert.Equal(DokanResult.Success, ops.MoveFile("\\~tmp", "\\doc.docx", replace: true, writeInfo));

        var liveTarget = withDuplicateSibling ? doc1 : tmpNode;
        Assert.False(liveTarget.Trashed);
        Assert.Equal("BBBB"u8.ToArray(), liveTarget.Content);

        // Partial write into retained stale RAM ("AAAA" -> "XAAA") MUST conflict on flush and never overwrite remote "BBBB".
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\doc.docx", "X"u8.ToArray(), out var w2, 0, writeInfo));
        Assert.Equal(1, w2);
        Assert.Equal(DokanResult.SharingViolation, ops.FlushFileBuffers("\\doc.docx", writeInfo));

        ops.Cleanup("\\doc.docx", writeInfo);
        ops.CloseFile("\\doc.docx", writeInfo);

        Assert.Equal("BBBB"u8.ToArray(), liveTarget.Content);
    }

    // ---------------------------------------------------------------- 12. Round 4 Convergence Regression Tests (R4-1..R4-3, C4-1, C4-2)

    [Fact]
    public async Task Astra_R4_1_Ancestor_moved_outside_mount_root_invalidates_root_so_subsequent_write_stays_inside_mount()
    {
        var drive = new FakePassthroughDrive();
        var mountRoot = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "MountedVault", id: "mount_r41");
        var outside = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Outside", id: "outside_r41");
        var folderA = drive.AddFolder(mountRoot.Id, "A", id: "fldA_r41");
        var folderB = drive.AddFolder(folderA.Id, "B", id: "fldB_r41");

        var upload1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadStarts = 0;

        drive.BeforeRequest = async req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal)
                && Interlocked.Increment(ref uploadStarts) == 1)
            {
                upload1Started.TrySetResult(true);
                await releaseUpload1.Task;
            }
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), mountRoot.Id);

        // Warm _dirCache for "", "A", and "A/B".
        Assert.Single(await backend.ListChildrenAsync(""));
        Assert.Single(await backend.ListChildrenAsync("A"));
        Assert.Empty(await backend.ListChildrenAsync("A/B"));

        var firstUpload = backend.PutFileAsync("A/B/file.txt", new MemoryStream("FIRST"u8.ToArray()));
        await upload1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Move ancestor A completely outside the mounted root while upload #1 is in-flight.
        folderA.Parent = outside.Id;
        releaseUpload1.TrySetResult(true);
        await firstUpload;

        // Subsequent write to "A/B/next.txt" (without into) MUST create a new A/B inside mountRoot,
        // NOT reuse cached folderA/folderB under outside.
        await backend.PutFileAsync("A/B/next.txt", new MemoryStream("INSIDE"u8.ToArray()));

        Assert.DoesNotContain(drive.Nodes.Values, n => n.Parent == folderB.Id && n.Name == "next.txt" && !n.Trashed);
        var newA = Assert.Single(drive.Nodes.Values, n => n.Parent == mountRoot.Id && n.Name == "A" && n.IsFolder && !n.Trashed);
        Assert.NotEqual(folderA.Id, newA.Id);
        var newB = Assert.Single(drive.Nodes.Values, n => n.Parent == newA.Id && n.Name == "B" && n.IsFolder && !n.Trashed);
        Assert.NotEqual(folderB.Id, newB.Id);
        var nextFile = Assert.Single(drive.Nodes.Values, n => n.Parent == newB.Id && n.Name == "next.txt" && !n.Trashed);
        Assert.Equal("INSIDE"u8.ToArray(), nextFile.Content);
    }

    [Fact]
    public async Task Astra_R4_2_Older_duplicate_folder_moved_into_root_mid_upload_demotes_committed_parent_path()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);
        var staging = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Staging", createdUtc: t1, id: "stg_r42");
        var olderDocs = drive.AddFolder(staging.Id, "Docs", createdUtc: t1, id: "docs_old_r42");
        var origDocs = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", createdUtc: t2, id: "docs_cur_r42");

        var uploadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadStarts = 0;

        drive.BeforeRequest = async req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal)
                && Interlocked.Increment(ref uploadStarts) == 1)
            {
                uploadStarted.TrySetResult(true);
                await releaseUpload.Task;
            }
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var initialRoot = await backend.ListChildrenAsync("");
        Assert.Contains(initialRoot, e => e.Path == "Docs" && e.ObjectId == origDocs.Id);
        // Cache "Staging" before the upload+move so stale _dirCache["Staging"] would point "Staging/Docs" to olderDocs if not evicted.
        var initialStaging = await backend.ListChildrenAsync("Staging");
        Assert.Contains(initialStaging, e => e.Path == "Staging/Docs" && e.ObjectId == olderDocs.Id);

        var uploadTask = backend.PutVersionEntryAsync("Docs/new.txt", new MemoryStream("DEMOTED"u8.ToArray()), expected: null, modifiedUtc: null);
        await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Move older "Docs" from Staging into root mid-upload: HIGH-4 keeps origDocs pinned to "Docs" in-session
        // while newly arriving olderDocs gets disambiguated and stale Staging/Docs cache is evicted.
        olderDocs.Parent = FakePassthroughDrive.CanonicalRootId;
        releaseUpload.TrySetResult(true);

        var committed = await uploadTask;
        Assert.NotNull(committed);
        Assert.Equal("Docs/new.txt", committed!.Path);
        Assert.True(backend.Index.Entries.TryGetValue("Docs/new.txt", out var indexed));
        Assert.Equal(committed.ObjectId, indexed!.ObjectId);
        Assert.True(backend.Index.Entries.TryGetValue("Docs", out var pinnedOrig));
        Assert.Equal(origDocs.Id, pinnedOrig!.ObjectId);
        Assert.Contains(backend.Index.Entries.Values, e => e.ObjectId == olderDocs.Id && e.Path.StartsWith("Docs (~", StringComparison.Ordinal));
        Assert.False(backend.Index.Entries.ContainsKey("Staging/Docs"));

        // Astra R5 #2: writing "Staging/Docs/next.txt" MUST create a new "Docs" folder inside Staging,
        // NOT hit stale _dirCache["Staging"] and write into olderDocs at root.
        await backend.PutFileAsync("Staging/Docs/next.txt", new MemoryStream("FRESH-STAGING"u8.ToArray()));
        Assert.DoesNotContain(drive.Nodes.Values, n => n.Parent == olderDocs.Id && n.Name == "next.txt" && !n.Trashed);
        var newStagingDocs = Assert.Single(drive.Nodes.Values, n => n.Parent == staging.Id && n.Name == "Docs" && n.IsFolder && !n.Trashed);
        Assert.NotEqual(olderDocs.Id, newStagingDocs.Id);
        Assert.NotEqual(origDocs.Id, newStagingDocs.Id);
        var nextFile = Assert.Single(drive.Nodes.Values, n => n.Parent == newStagingDocs.Id && n.Name == "next.txt" && !n.Trashed);
        Assert.Equal("FRESH-STAGING"u8.ToArray(), nextFile.Content);
    }

    [Fact]
    public async Task Astra_R4_3_Overwrite_of_disambiguated_file_promotes_returned_and_indexed_path_when_primary_moves_out()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);
        var archive = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Archive", createdUtc: t1, id: "arch_r43");
        var folder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", createdUtc: t1, id: "docs_r43");
        var f1 = drive.AddFile(folder.Id, "report.txt", "PRIMARY"u8.ToArray(), createdUtc: t1, id: "rep1_r43");
        var f2 = drive.AddFile(folder.Id, "report.txt", "SECOND"u8.ToArray(), createdUtc: t2, id: "rep2_r431");

        var uploadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadStarts = 0;

        drive.BeforeRequest = async req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal)
                && Interlocked.Increment(ref uploadStarts) == 1)
            {
                uploadStarted.TrySetResult(true);
                await releaseUpload.Task;
            }
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var items = await backend.ListChildrenAsync("Docs");
        var f2Entry = Assert.Single(items, e => e.ObjectId == f2.Id);
        Assert.Equal("Docs/report (~rep2_r43).txt", f2Entry.Path);

        var overwriteTask = backend.PutVersionEntryAsync(f2Entry.Path, new MemoryStream("UPDATED-F2"u8.ToArray()), expected: f2Entry, modifiedUtc: null);
        await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Move primary f1 out mid-upload: HIGH-4 keeps f2 session-pinned at "Docs/report (~rep2_r43).txt" during this session.
        f1.Parent = archive.Id;
        releaseUpload.TrySetResult(true);

        var committed = await overwriteTask;
        Assert.NotNull(committed);
        Assert.Equal("Docs/report (~rep2_r43).txt", committed!.Path);
        Assert.Equal(f2.Id, committed.ObjectId);
        Assert.True(backend.Index.Entries.TryGetValue("Docs/report (~rep2_r43).txt", out var pinned));
        Assert.Equal(f2.Id, pinned!.ObjectId);
        Assert.False(backend.Index.Entries.ContainsKey("Docs/report.txt"));

        // Fresh backend deterministically resolves sole survivor f2 to "Docs/report.txt".
        await using var freshBackend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var freshDocs = await freshBackend.ListChildrenNowAsync("Docs");
        Assert.Equal("Docs/report.txt", Assert.Single(freshDocs, e => e.ObjectId == f2.Id).Path);
    }

    [Fact]
    public async Task Fable_C4_1_C4_2_Post_commit_lookup_error_succeeds_and_VaultFileSystem_notifies_both_parents_on_move()
    {
        // Part 1 (C4-1): Post-commit network failure during GET /files/{DocsId} must NOT fail an already-committed upload
        // in either PutVersionEntryAsync or Dokan FlushFileBuffers (using ConnectionReset / IOException to avoid tripping DriveApi's static offline window for parallel tests).
        var drive = new FakePassthroughDrive();
        var docs = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", id: "docs_c41");
        var postCommitErrorKind = 0;
        drive.BeforeRequest = req =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files/" + docs.Id, StringComparison.Ordinal))
            {
                if (postCommitErrorKind == 0)
                {
                    throw new HttpRequestException(
                        "Connection reset after commit",
                        new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
                }
                throw new IOException("Simulated offline IOException after commit");
            }
            return Task.CompletedTask;
        };

        await using (var backend = new PassthroughDriveBackend(drive.CreateApi(), "root"))
        {
            var entry = await backend.PutVersionEntryAsync("Docs/a.txt", new MemoryStream("COMMITTED"u8.ToArray()), expected: null, modifiedUtc: null);
            Assert.NotNull(entry);
            Assert.Equal("Docs/a.txt", entry!.Path);
            var stored = Assert.Single(drive.Nodes.Values, n => n.Parent == docs.Id && n.Name == "a.txt" && !n.Trashed);
            Assert.Equal("COMMITTED"u8.ToArray(), stored.Content);

            postCommitErrorKind = 1;
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "Drive", cts.Token);
            var writeInfo = new TestDokanFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\Docs\\b.txt", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, writeInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\Docs\\b.txt", "DOKAN-OK"u8.ToArray(), out var written, 0, writeInfo));
            Assert.Equal(8, written);
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\Docs\\b.txt", writeInfo));
            ops.Cleanup("\\Docs\\b.txt", writeInfo);
            ops.CloseFile("\\Docs\\b.txt", writeInfo);
            var dokanStored = Assert.Single(drive.Nodes.Values, n => n.Parent == docs.Id && n.Name == "b.txt" && !n.Trashed);
            Assert.Equal("DOKAN-OK"u8.ToArray(), dokanStored.Content);
        }

        // Part 2 (C4-2): PassthroughVaultFileSystem.WriteConfirmedCoreAsync raises Changed for both original parent and committed parent.
        var drive2 = new FakePassthroughDrive();
        var archive = drive2.AddFolder(FakePassthroughDrive.CanonicalRootId, "Archive", id: "arch_c42");
        var docs2 = drive2.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", id: "docs_c42");

        var uploadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadStarts = 0;

        drive2.BeforeRequest = async req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal)
                && Interlocked.Increment(ref uploadStarts) == 1)
            {
                uploadStarted.TrySetResult(true);
                await releaseUpload.Task;
            }
        };

        await using var backend2 = new PassthroughDriveBackend(drive2.CreateApi(), "root");
        await using var fs = new PassthroughVaultFileSystem("drive-c42", "My Drive", backend2, ownsBackend: false);
        var notified = new List<string>();
        fs.Changed += folder => notified.Add(folder);

        var writeTask = fs.WriteConfirmedAsync("Docs/moved.txt", new MemoryTransferSource("moved.txt", "MOVED"u8.ToArray()), into: null);
        await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        docs2.Parent = archive.Id;
        releaseUpload.TrySetResult(true);

        var writtenItem = await writeTask;
        Assert.NotNull(writtenItem);
        Assert.Equal("Archive/Docs/moved.txt", writtenItem!.Path);
        Assert.Contains("Docs", notified);
        Assert.Contains("Archive/Docs", notified);
    }

    // ---------------------------------------------------------------- 13. Round 5 Convergence Regression Tests (C5-1)

    [Fact]
    public async Task Fable_Astra_C5_1_Dokan_post_commit_remote_overwrite_before_parent_list_is_not_adopted_as_local_revision()
    {
        var drive = new FakePassthroughDrive();
        var docs = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", id: "docs_c51");

        var uploadSeen = 0;
        var overwrittenAfterCommit = 0;
        drive.BeforeRequest = req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref uploadSeen);
            }
            else if (Volatile.Read(ref uploadSeen) >= 1 && req.Method == HttpMethod.Get)
            {
                var committedNode = drive.Nodes.Values.FirstOrDefault(n => n.Parent == docs.Id && n.Name == "a.txt" && !n.Trashed);
                if (committedNode is not null && Interlocked.Exchange(ref overwrittenAfterCommit, 1) == 0)
                    drive.OverwriteRemote(committedNode.Id, "BBBB"u8.ToArray());
            }
            return Task.CompletedTask;
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "Drive", cts.Token);

        var writeInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\Docs\\a.txt",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite,
            FileShare.ReadWrite,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            writeInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Docs\\a.txt", "AAAA"u8.ToArray(), out var w1, 0, writeInfo));
        Assert.Equal(4, w1);
        Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\Docs\\a.txt", writeInfo));

        Assert.Equal(1, Volatile.Read(ref overwrittenAfterCommit));
        var liveNode = Assert.Single(drive.Nodes.Values, n => n.Parent == docs.Id && n.Name == "a.txt" && !n.Trashed);
        Assert.Equal("BBBB"u8.ToArray(), liveNode.Content);

        // Fable C6-1: Index.Entries[finalPath] must record the uploaded receipt (AAAA), NOT adopt remote BBBB.
        var committedRevA = $"md5:{liveNode.Id}:{Convert.ToHexString(MD5.HashData("AAAA"u8.ToArray())).ToLowerInvariant()}:4";
        Assert.True(backend.Index.Entries.TryGetValue("Docs/a.txt", out var indexedAfterCommit));
        Assert.Equal(committedRevA, indexedAfterCommit!.Revision);

        // Partial write on the same handle (RAM still holds "AAAA" -> "XAAA") MUST conflict against remote "BBBB".
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Docs\\a.txt", "X"u8.ToArray(), out var w2, 0, writeInfo));
        Assert.Equal(1, w2);
        Assert.Equal(DokanResult.SharingViolation, ops.FlushFileBuffers("\\Docs\\a.txt", writeInfo));

        ops.Cleanup("\\Docs\\a.txt", writeInfo);
        ops.CloseFile("\\Docs\\a.txt", writeInfo);

        Assert.Equal("BBBB"u8.ToArray(), liveNode.Content);
    }

    // ---------------------------------------------------------------- 14. Round 6 Convergence Regression Tests (R6-1)

    [Fact]
    public async Task Astra_R6_1_WarmTreeAsync_batch_with_multiple_renames_updates_all_sibling_directory_caches()
    {
        var drive = new FakePassthroughDrive();
        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fldA_r61");
        var folderB = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "B", id: "fldB_r61");
        var fileX = drive.AddFile(folderA.Id, "X", "FILE-X"u8.ToArray(), id: "fileX_r61");
        var bDocs = drive.AddFolder(folderB.Id, "Docs", id: "bDocs_r61");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");

        // Pre-cache "", "A", "B", and "B/Docs".
        Assert.Equal(2, (await backend.ListChildrenAsync("")).Count);
        Assert.Contains(await backend.ListChildrenAsync("A"), e => e.Path == "A/X" && e.ObjectId == fileX.Id);
        Assert.Contains(await backend.ListChildrenAsync("B"), e => e.Path == "B/Docs" && e.ObjectId == bDocs.Id);
        Assert.Empty(await backend.ListChildrenAsync("B/Docs"));

        // Remotely rename both A/X -> A/Y and B/Docs -> B/Other before a batched WarmTreeAsync.
        lock (drive.Nodes)
        {
            fileX.Name = "Y";
            bDocs.Name = "Other";
        }

        await backend.WarmTreeAsync();

        Assert.True(backend.Index.Entries.ContainsKey("A/Y"));
        Assert.False(backend.Index.Entries.ContainsKey("A/X"));
        Assert.True(backend.Index.Entries.ContainsKey("B/Other"));
        Assert.False(backend.Index.Entries.ContainsKey("B/Docs"));

        // Writing "B/Docs/next.txt" MUST create a new "Docs" folder under B, NOT write into renamed B/Other.
        await backend.PutFileAsync("B/Docs/next.txt", new MemoryStream("NEW-DOCS"u8.ToArray()));

        Assert.DoesNotContain(drive.Nodes.Values, n => n.Parent == bDocs.Id && n.Name == "next.txt" && !n.Trashed);
        var newDocs = Assert.Single(drive.Nodes.Values, n => n.Parent == folderB.Id && n.Name == "Docs" && n.IsFolder && !n.Trashed);
        Assert.NotEqual(bDocs.Id, newDocs.Id);
        var nextFile = Assert.Single(drive.Nodes.Values, n => n.Parent == newDocs.Id && n.Name == "next.txt" && !n.Trashed);
        Assert.Equal("NEW-DOCS"u8.ToArray(), nextFile.Content);
    }

    [Fact]
    public async Task CrossPort_BumpDirectoryGeneration_bounds_dirGenerations_at_4096_entries()
    {
        var drive = new FakePassthroughDrive();
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");

        for (var i = 0; i < 4200; i++)
            backend.InvalidateDirectory($"dir-{i}");

        Assert.True(backend.DirGenerationCountForTesting <= 4096,
            $"Expected _dirGenerations to roll over at 4096 entries, actual={backend.DirGenerationCountForTesting}");
    }

    // ---------------------------------------------------------------- 15. Round 7 Convergence Regression Tests (R7-1, R7-2)

    [Fact]
    public async Task Astra_R7_1_Atomic_cacheGate_prevents_stale_snapshot_resurrection_across_invalidation()
    {
        // Part 1: Deterministic mid-fetch invalidation after Drive serializes a stale response.
        var drive = new FakePassthroughDrive();
        var stale = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "stale.txt", "OLD"u8.ToArray(), id: "stale_r71");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var invalidatedOnce = 0;
        drive.AfterRequest = (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal)
                && Interlocked.Exchange(ref invalidatedOnce, 1) == 0)
            {
                lock (drive.Nodes)
                {
                    stale.Trashed = true;
                    drive.AddFile(FakePassthroughDrive.CanonicalRootId, "fresh.txt", "NEW"u8.ToArray(), id: "fresh_r71");
                }
                backend.InvalidateDirectory("");
            }
            return Task.CompletedTask;
        };

        // The in-flight call returns the already-fetched response, but StoreSnapshot must NOT resurrect it into _dirCache or Index.Entries.
        var first = await backend.ListChildrenAsync("");
        Assert.Contains(first, e => e.Path == "stale.txt");
        Assert.False(backend.Index.Entries.ContainsKey("stale.txt"));

        // A non-forced ListChildrenAsync must miss _dirCache and fetch the post-invalidation listing.
        var second = await backend.ListChildrenAsync("");
        var only = Assert.Single(second);
        Assert.Equal("fresh.txt", only.Path);
        Assert.False(backend.Index.Entries.ContainsKey("stale.txt"));
        Assert.True(backend.Index.Entries.ContainsKey("fresh.txt"));

        // Part 2: Concurrent InvalidateDirectory vs StoreSnapshot race loop must never leave a pre-invalidation snapshot in _dirCache.
        for (var i = 0; i < 40; i++)
        {
            var iterDrive = new FakePassthroughDrive();
            var oldName = $"old_{i}.txt";
            var newName = $"new_{i}.txt";
            var oldNode = iterDrive.AddFile(FakePassthroughDrive.CanonicalRootId, oldName, "OLD"u8.ToArray(), id: $"old_{i}_r71");

            await using var iterBackend = new PassthroughDriveBackend(iterDrive.CreateApi(), "root");
            var responseBuilt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseResponse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var intercepted = 0;

            iterDrive.AfterRequest = async (req, _) =>
            {
                if (req.Method == HttpMethod.Get
                    && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref intercepted, 1) == 0)
                {
                    responseBuilt.TrySetResult(true);
                    await releaseResponse.Task;
                }
            };

            var listTask = iterBackend.ListChildrenNowAsync("");
            await responseBuilt.Task.WaitAsync(TimeSpan.FromSeconds(5));

            lock (iterDrive.Nodes)
            {
                oldNode.Trashed = true;
                iterDrive.AddFile(FakePassthroughDrive.CanonicalRootId, newName, "NEW"u8.ToArray(), id: $"new_{i}_r71");
            }

            // Race InvalidateDirectory("") directly against releasing the stale HTTP response into StoreSnapshot.
            var invalidateTask = Task.Run(() => iterBackend.InvalidateDirectory(""));
            releaseResponse.TrySetResult(true);
            await Task.WhenAll(listTask, invalidateTask);

            var current = await iterBackend.ListChildrenAsync("");
            var item = Assert.Single(current);
            Assert.Equal(newName, item.Path);
            Assert.False(iterBackend.Index.Entries.ContainsKey(oldName));
        }
    }

    [Fact]
    public async Task Astra_R7_2_WarmTreeAsync_and_SearchEntriesAsync_skip_rejected_stale_batch_children()
    {
        // Part 1: WarmTreeAsync must NOT enqueue children under stale folderPath "A" when root StoreSnapshot is rejected.
        var drive = new FakePassthroughDrive();
        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fldA_r72");
        var child = drive.AddFile(folderA.Id, "child.txt", "HELLO"u8.ToArray(), id: "child_r72");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var triggered = 0;
        drive.AfterRequest = async (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal)
                && Interlocked.Exchange(ref triggered, 1) == 0)
            {
                lock (drive.Nodes)
                    folderA.Name = "B";
                backend.InvalidateDirectory("");
                var refreshedRoot = await backend.ListChildrenNowAsync("");
                Assert.Contains(refreshedRoot, e => e.Path == "B" && e.ObjectId == folderA.Id);
            }
        };

        await backend.WarmTreeAsync();

        Assert.Equal(1, Volatile.Read(ref triggered));
        Assert.False(backend.Index.Entries.ContainsKey("A"));
        Assert.False(backend.Index.Entries.ContainsKey("A/child.txt"));

        var idToPathField = typeof(PassthroughDriveBackend).GetField("_idToPath", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(idToPathField);
        var idToPath = Assert.IsAssignableFrom<System.Collections.Concurrent.ConcurrentDictionary<string, string>>(idToPathField!.GetValue(backend));
        Assert.True(idToPath.TryGetValue(folderA.Id, out var mappedFolderPath));
        Assert.Equal("B", mappedFolderPath);
        Assert.False(idToPath.TryGetValue(child.Id, out var staleChildPath) && staleChildPath.StartsWith("A/", StringComparison.OrdinalIgnoreCase));

        // Listing / warming "B" resolves "B/child.txt" cleanly at "B".
        var bChildren = await backend.ListChildrenAsync("B");
        var resolvedChild = Assert.Single(bChildren);
        Assert.Equal("B/child.txt", resolvedChild.Path);
        Assert.Equal(child.Id, resolvedChild.ObjectId);
        Assert.True(backend.Index.Entries.ContainsKey("B/child.txt"));
        Assert.False(backend.Index.Entries.ContainsKey("A/child.txt"));
        Assert.Equal("B/child.txt", idToPath[child.Id]);

        // Part 2: SearchEntriesAsync must NOT enqueue stale "A" when root StoreSnapshot is rejected, and must find "B/needle.txt".
        var drive2 = new FakePassthroughDrive();
        var folderA2 = drive2.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fldA2_r72");
        var needle = drive2.AddFile(folderA2.Id, "needle.txt", "FINDME"u8.ToArray(), id: "needle_r72");

        await using var backend2 = new PassthroughDriveBackend(drive2.CreateApi(), "root");
        var searchTriggered = 0;
        drive2.AfterRequest = async (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal)
                && Interlocked.Exchange(ref searchTriggered, 1) == 0)
            {
                lock (drive2.Nodes)
                    folderA2.Name = "B";
                backend2.InvalidateDirectory("");
                await backend2.ListChildrenNowAsync("");
            }
        };

        var matches = await backend2.SearchEntriesAsync("", "needle");
        var match = Assert.Single(matches);
        Assert.Equal("B/needle.txt", match.Path);
        Assert.Equal(needle.Id, match.ObjectId);
        Assert.False(backend2.Index.Entries.ContainsKey("A"));
        Assert.False(backend2.Index.Entries.ContainsKey("A/needle.txt"));
        Assert.True(backend2.Index.Entries.ContainsKey("B/needle.txt"));
    }

    // ---------------------------------------------------------------- 16. Round 8 Convergence Regression Tests (R8-1, R8-2)

    [Fact]
    public async Task Astra_R8_1_Replaced_ancestor_folder_evicts_subtree_and_blocks_in_flight_descendant_snapshot()
    {
        var drive = new FakePassthroughDrive();
        var oldA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "oldA_r81");
        var oldB = drive.AddFolder(oldA.Id, "B", id: "oldB_r81");
        var oldFile = drive.AddFile(oldB.Id, "old.txt", "OLD-CONTENT"u8.ToArray(), id: "oldFile_r81");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");

        // Pre-cache "" -> "A" (oldA) -> "A/B" (oldB containing "old.txt").
        Assert.Contains(await backend.ListChildrenAsync(""), e => e.Path == "A" && e.ObjectId == oldA.Id);
        Assert.Contains(await backend.ListChildrenAsync("A"), e => e.Path == "A/B" && e.ObjectId == oldB.Id);
        Assert.Contains(await backend.ListChildrenAsync("A/B"), e => e.Path == "A/B/old.txt" && e.ObjectId == oldFile.Id);

        var dirCacheField = typeof(PassthroughDriveBackend).GetField("_dirCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(dirCacheField);
        var dirCache = Assert.IsAssignableFrom<System.Collections.IDictionary>(dirCacheField!.GetValue(backend));
        Assert.True(dirCache.Contains("A"));
        Assert.True(dirCache.Contains("A/B"));

        var pausedInFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var intercepted = 0;

        drive.AfterRequest = async (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] ?? "";
                if (q.Contains(oldB.Id, StringComparison.Ordinal)
                    && Interlocked.Exchange(ref intercepted, 1) == 0)
                {
                    pausedInFlight.TrySetResult(true);
                    await releaseInFlight.Task;
                }
            }
        };

        var inFlightB = backend.ListChildrenNowAsync("A/B");
        await pausedInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While "A/B" fetch is paused before StoreSnapshot commits, trash oldA, create a new empty folder "A",
        // and refresh ONLY root "" (without touching "A" directly).
        FakePassthroughDrive.Node newA;
        lock (drive.Nodes)
        {
            oldA.Trashed = true;
            newA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "newA_r81");
        }

        var refreshedRoot = await backend.ListChildrenNowAsync("");
        var rootChild = Assert.Single(refreshedRoot);
        Assert.Equal("A", rootChild.Path);
        Assert.Equal(newA.Id, rootChild.ObjectId);
        Assert.False(dirCache.Contains("A"), "_dirCache[\"A\"] must be evicted when root sees newA.Id != oldA.Id.");
        Assert.False(dirCache.Contains("A/B"), "_dirCache[\"A/B\"] must be evicted when ancestor \"A\" is replaced.");

        // Resume paused "A/B" fetch; StoreSnapshot must reject it and never resurrect "A/B" or "A/B/old.txt".
        releaseInFlight.TrySetResult(true);
        await inFlightB;

        Assert.False(backend.Index.Entries.ContainsKey("A/B/old.txt"));
        Assert.False(backend.Index.Entries.ContainsKey("A/B"));
        Assert.True(backend.Index.Entries.TryGetValue("A", out var currentA));
        Assert.Equal(newA.Id, currentA.ObjectId);
        Assert.False(dirCache.Contains("A"));
        Assert.False(dirCache.Contains("A/B"));
        Assert.Empty(await backend.ListChildrenAsync("A"));
    }

    [Fact]
    public async Task Astra_R8_2_SearchEntriesAsync_never_collects_matches_from_rejected_retry_snapshot()
    {
        var drive = new FakePassthroughDrive();
        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fldA_r82");
        var needle = drive.AddFile(folderA.Id, "needle.txt", "FINDME"u8.ToArray(), id: "needle_r82");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var rootListCalls = 0;

        drive.AfterRequest = (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] ?? "";
                if (q.Contains(FakePassthroughDrive.CanonicalRootId, StringComparison.Ordinal))
                {
                    var attempt = Interlocked.Increment(ref rootListCalls);
                    if (attempt == 1)
                    {
                        backend.InvalidateDirectory("");
                    }
                    else if (attempt == 2)
                    {
                        lock (drive.Nodes)
                            folderA.Name = "B";
                        backend.InvalidateDirectory("");
                    }
                }
            }
            return Task.CompletedTask;
        };

        var matches = await backend.SearchEntriesAsync("", "needle");

        Assert.True(Volatile.Read(ref rootListCalls) >= 3, $"Expected at least 3 root listing attempts, actual={rootListCalls}");
        var match = Assert.Single(matches);
        Assert.Equal("B/needle.txt", match.Path);
        Assert.Equal(needle.Id, match.ObjectId);
        Assert.True(backend.Index.Entries.ContainsKey("B/needle.txt"));
        Assert.False(backend.Index.Entries.ContainsKey("A"));
        Assert.False(backend.Index.Entries.ContainsKey("A/needle.txt"));
    }

    // ---------------------------------------------------------------- 17. Round 9 Convergence Regression Tests (R9-1, F9-1)

    [Fact]
    public async Task Astra_R9_1_Queued_descendant_folder_uses_enqueued_stamp_when_ancestor_is_replaced_mid_traversal()
    {
        // Part 1: SearchEntriesAsync — pre-cached "A" (oldA -> oldB -> ghost.txt) plus (ParentsPerQuery + 5) siblings
        // fills Batch 1 with F01..F50 while (oldB.Id, "A/B") sits queued in pending.
        var searchSiblings = DriveApi.ParentsPerQuery + 5;
        var drive = new FakePassthroughDrive();
        var oldA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "oldA_r91");
        var oldB = drive.AddFolder(oldA.Id, "B", id: "oldB_r91");
        drive.AddFile(oldB.Id, "ghost.txt", "GHOST"u8.ToArray(), id: "ghost_r91");
        var siblingIds = new List<string>(searchSiblings);
        for (var i = 1; i <= searchSiblings; i++)
        {
            var f = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, $"F{i:D3}", id: $"f{i:D3}_r91");
            siblingIds.Add(f.Id);
        }

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");

        // Pre-cache "" and "A" (oldB is NOT cached yet).
        Assert.Equal(searchSiblings + 1, (await backend.ListChildrenAsync("")).Count);
        Assert.Contains(await backend.ListChildrenAsync("A"), e => e.Path == "A/B" && e.ObjectId == oldB.Id);

        FakePassthroughDrive.Node? newA = null;
        FakePassthroughDrive.Node? newB = null;
        FakePassthroughDrive.Node? realGhost = null;
        var replacedDuringBatch1 = 0;
        var oldBFetched = 0;

        drive.AfterRequest = async (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] ?? "";
                if (q.Contains(oldB.Id, StringComparison.Ordinal))
                    Interlocked.Increment(ref oldBFetched);

                if (q.Contains(siblingIds[0], StringComparison.Ordinal)
                    && Interlocked.Exchange(ref replacedDuringBatch1, 1) == 0)
                {
                    lock (drive.Nodes)
                    {
                        oldA.Trashed = true;
                        newA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "newA_r91");
                        newB = drive.AddFolder(newA.Id, "B", id: "newB_r91");
                        realGhost = drive.AddFile(newB.Id, "real_ghost.txt", "REAL"u8.ToArray(), id: "real_ghost_r91");
                    }
                    await backend.ListChildrenNowAsync("");
                }
            }
        };

        var matches = await backend.SearchEntriesAsync("", "ghost");

        Assert.Equal(1, Volatile.Read(ref replacedDuringBatch1));
        Assert.Equal(0, Volatile.Read(ref oldBFetched));
        var match = Assert.Single(matches);
        Assert.Equal("A/B/real_ghost.txt", match.Path);
        Assert.Equal(realGhost!.Id, match.ObjectId);
        Assert.DoesNotContain(matches, m => m.Path.Equals("A/B/ghost.txt", StringComparison.OrdinalIgnoreCase));
        Assert.False(backend.Index.Entries.ContainsKey("A/B/ghost.txt"));
        Assert.True(backend.Index.Entries.ContainsKey("A/B/real_ghost.txt"));
        Assert.Equal(newA!.Id, backend.Index.Entries["A"].ObjectId);

        // Part 2: WarmTreeAsync — Batch 1 lists root, Batch 2 lists oldA + first (ParentsPerQuery - 1) siblings
        // (enqueuing oldB behind the remaining ParentsPerQuery + 1 siblings), Batch 3 lists the next ParentsPerQuery
        // siblings while (oldB.Id, "A/B") sits waiting in pending; replacing "A" during Batch 3 must skip oldB.
        var warmSiblings = DriveApi.ParentsPerQuery * 2;
        var drive2 = new FakePassthroughDrive();
        var oldA2 = drive2.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "oldA2_r91");
        var oldB2 = drive2.AddFolder(oldA2.Id, "B", id: "oldB2_r91");
        drive2.AddFile(oldB2.Id, "ghost.txt", "GHOST"u8.ToArray(), id: "ghost2_r91");
        var siblingIds2 = new List<string>(warmSiblings);
        for (var i = 1; i <= warmSiblings; i++)
        {
            var f = drive2.AddFolder(FakePassthroughDrive.CanonicalRootId, $"F{i:D3}", id: $"f{i:D3}_w_r91");
            siblingIds2.Add(f.Id);
        }

        await using var backend2 = new PassthroughDriveBackend(drive2.CreateApi(), "root");
        FakePassthroughDrive.Node? newA2 = null;
        var replacedDuringWarmBatch3 = 0;
        var oldB2Fetched = 0;
        var batch3FirstSiblingId = siblingIds2[DriveApi.ParentsPerQuery - 1];

        drive2.AfterRequest = async (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] ?? "";
                if (q.Contains(oldB2.Id, StringComparison.Ordinal))
                    Interlocked.Increment(ref oldB2Fetched);

                if (q.Contains(batch3FirstSiblingId, StringComparison.Ordinal)
                    && Interlocked.Exchange(ref replacedDuringWarmBatch3, 1) == 0)
                {
                    lock (drive2.Nodes)
                    {
                        oldA2.Trashed = true;
                        newA2 = drive2.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "newA2_r91");
                        var newB2 = drive2.AddFolder(newA2.Id, "B", id: "newB2_r91");
                        drive2.AddFile(newB2.Id, "real_ghost.txt", "REAL"u8.ToArray(), id: "real_ghost2_r91");
                    }
                    await backend2.ListChildrenNowAsync("");
                }
            }
        };

        await backend2.WarmTreeAsync();

        Assert.Equal(1, Volatile.Read(ref replacedDuringWarmBatch3));
        Assert.Equal(0, Volatile.Read(ref oldB2Fetched));
        Assert.False(backend2.Index.Entries.ContainsKey("A/B/ghost.txt"));
        Assert.Equal(newA2!.Id, backend2.Index.Entries["A"].ObjectId);
    }

    [Fact]
    public async Task Fable_R9_1_Root_invalidation_does_not_reject_subfolder_and_exhausted_retries_throw_IOException()
    {
        // Part (a): InvalidateDirectory("") (e.g. concurrent root file upload) must NOT bump subfolder "A"'s lineage
        // stamp or reject an in-flight subfolder batch during SearchEntriesAsync.
        var driveA = new FakePassthroughDrive();
        var folderA = driveA.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fldA_f91");
        var subA = driveA.AddFolder(folderA.Id, "Sub", id: "subA_f91");
        var needle1 = driveA.AddFile(folderA.Id, "needle.txt", "N1"u8.ToArray(), id: "needle1_f91");
        var needle2 = driveA.AddFile(subA.Id, "sub_needle.txt", "N2"u8.ToArray(), id: "needle2_f91");

        await using var backendA = new PassthroughDriveBackend(driveA.CreateApi(), "root");
        var folderAFetches = 0;
        var invalidatedRootOnce = 0;

        driveA.AfterRequest = (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] ?? "";
                if (q.Contains(folderA.Id, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref folderAFetches);
                    if (Interlocked.Exchange(ref invalidatedRootOnce, 1) == 0)
                        backendA.InvalidateDirectory("");
                }
            }
            return Task.CompletedTask;
        };

        var matches = await backendA.SearchEntriesAsync("", "needle");

        Assert.Equal(1, Volatile.Read(ref invalidatedRootOnce));
        Assert.Equal(1, Volatile.Read(ref folderAFetches));
        Assert.Equal(2, matches.Count);
        Assert.Contains(matches, m => m.Path == "A/needle.txt" && m.ObjectId == needle1.Id);
        Assert.Contains(matches, m => m.Path == "A/Sub/sub_needle.txt" && m.ObjectId == needle2.Id);

        // Part (b): Invalidating root "" 5 consecutive times during SearchEntriesAsync("", "needle") must throw IOException
        // instead of silently returning empty [].
        var driveB = new FakePassthroughDrive();
        var folderB = driveB.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fldB_f91");
        driveB.AddFile(folderB.Id, "needle.txt", "FINDME"u8.ToArray(), id: "needleB_f91");

        await using var backendB = new PassthroughDriveBackend(driveB.CreateApi(), "root");
        var rootFetches = 0;

        driveB.AfterRequest = (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] ?? "";
                if (q.Contains(FakePassthroughDrive.CanonicalRootId, StringComparison.Ordinal))
                {
                    var attempt = Interlocked.Increment(ref rootFetches);
                    if (attempt <= 5)
                        backendB.InvalidateDirectory("");
                }
            }
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<IOException>(() => backendB.SearchEntriesAsync("", "needle"));
        Assert.Equal(5, Volatile.Read(ref rootFetches));
    }

    // ---------------------------------------------------------------- 18. Round 10 Convergence Regression Tests (R10-1, F10-1)

    [Fact]
    public async Task Astra_R10_1_SearchEntriesAsync_skips_vanished_subfolder_after_exhausting_retry_budget()
    {
        var drive = new FakePassthroughDrive();
        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fldA_r101");
        drive.AddFile(folderA.Id, "stale_needle.txt", "STALE"u8.ToArray(), id: "stale_r101");
        var folderKeep = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Keep", id: "fldKeep_r101");
        var needle = drive.AddFile(folderKeep.Id, "needle.txt", "KEEP"u8.ToArray(), id: "needle_r101");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var folderAFetches = 0;

        drive.AfterRequest = (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] ?? "";
                if (q.Contains(folderA.Id, StringComparison.Ordinal))
                {
                    var attempt = Interlocked.Increment(ref folderAFetches);
                    if (attempt <= 4)
                    {
                        backend.InvalidateDirectory("A");
                    }
                    else if (attempt == 5)
                    {
                        lock (drive.Nodes)
                            folderA.Trashed = true;
                        backend.InvalidateDirectory("A");
                    }
                }
            }
            return Task.CompletedTask;
        };

        var matches = await backend.SearchEntriesAsync("", "needle");

        Assert.Equal(5, Volatile.Read(ref folderAFetches));
        var match = Assert.Single(matches);
        Assert.Equal("Keep/needle.txt", match.Path);
        Assert.Equal(needle.Id, match.ObjectId);
        Assert.False(backend.Index.Entries.ContainsKey("A"));
        Assert.False(backend.Index.Entries.ContainsKey("A/stale_needle.txt"));
    }

    [Fact]
    public async Task Fable_F10_1_Ancestor_single_directory_invalidation_does_not_invalidate_descendant_search_subfolders()
    {
        var drive = new FakePassthroughDrive();
        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fldA_f101");
        var folderS = drive.AddFolder(folderA.Id, "S", id: "fldS_f101");
        FakePassthroughDrive.Node? sub59 = null;
        for (var i = 0; i < 60; i++)
        {
            var sub = drive.AddFolder(folderS.Id, $"Sub{i:D2}", id: $"sub{i:D2}_f101");
            if (i == 59)
            {
                sub59 = sub;
            }
            else
            {
                // Populate enough child folders across Sub00..Sub58 so the BFS spans 20+ files.list requests,
                // triggering 10+ concurrent InvalidateDirectory("A") calls while descendants are queued/in-flight.
                for (var j = 0; j < 15; j++)
                    drive.AddFolder(sub.Id, $"C{j:D2}", id: $"sub{i:D2}_c{j:D2}_f101");
            }
        }
        var needle = drive.AddFile(sub59!.Id, "needle.txt", "FOUND"u8.ToArray(), id: "needle_f101");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var listRequests = 0;
        var aInvalidations = 0;
        var sub59Fetches = 0;

        drive.AfterRequest = (req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] ?? "";
                if (q.Contains(sub59.Id, StringComparison.Ordinal))
                    Interlocked.Increment(ref sub59Fetches);

                var n = Interlocked.Increment(ref listRequests);
                if (n % 2 == 0)
                {
                    Interlocked.Increment(ref aInvalidations);
                    backend.InvalidateDirectory("A");
                }
            }
            return Task.CompletedTask;
        };

        var matches = await backend.SearchEntriesAsync("A/S", "needle");

        Assert.True(Volatile.Read(ref aInvalidations) >= 10,
            $"Expected at least 10 ancestor InvalidateDirectory(\"A\") calls during search, actual={aInvalidations}");
        Assert.Equal(1, Volatile.Read(ref sub59Fetches));
        var match = Assert.Single(matches);
        Assert.Equal("A/S/Sub59/needle.txt", match.Path);
        Assert.Equal(needle.Id, match.ObjectId);
    }

    [Fact]
    public async Task CrossPortBatch3_C02_Sibling_ChangeFeed_Propagation_And_InvalidateVaultDirectory_Coherence()
    {
        var changesDir = Path.Combine(Path.GetTempPath(), $"PlainDrive-C02-{Guid.NewGuid():N}");
        Directory.CreateDirectory(changesDir);
        try
        {
            var drive = new FakePassthroughDrive();
            var projects = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Projects", id: "proj_c02");
            var deep = drive.AddFolder(projects.Id, "Deep", id: "deep_c02");
            drive.AddFile(projects.Id, "initial.txt", "INIT"u8.ToArray(), id: "init_c02");
            drive.AddFile(deep.Id, "nested.txt", "NEST"u8.ToArray(), id: "nest_c02");

            await using var instance1 = new PassthroughDriveBackend(drive.CreateApi(), "root", cursorAccount: "acct-c02", changesFolderOverride: changesDir);
            await using var instance2 = new PassthroughDriveBackend(drive.CreateApi(), "root", cursorAccount: "acct-c02", changesFolderOverride: changesDir);
            await using var fs2 = new PassthroughVaultFileSystem("drive-c02", "My Drive", instance2, ownsBackend: false);

            var fs2Changed = new List<string>();
            var fs2SearchRefreshes = 0;
            fs2.Changed += folder => fs2Changed.Add(folder);
            fs2.SearchRefreshed += () => fs2SearchRefreshes++;

            // Seed initial change cursor via instance1 (propagates cursor + reset to sibling instance2).
            Assert.Null(await instance1.ChangedDirectoriesAsync());
            Assert.Contains("*", fs2Changed);
            Assert.True(fs2SearchRefreshes > 0);
            fs2Changed.Clear();
            fs2SearchRefreshes = 0;

            // instance1 lists only root "", while instance2 caches Projects and Projects/Deep (unknown to instance1).
            _ = await instance1.ListChildrenAsync("");
            var cachedProjBefore = await instance2.ListChildrenAsync("Projects");
            Assert.Contains(cachedProjBefore, e => e.Path == "Projects/initial.txt");
            var cachedDeepBefore = await instance2.ListChildrenAsync("Projects/Deep");
            Assert.Contains(cachedDeepBefore, e => e.Path == "Projects/Deep/nested.txt");

            // Remote edits land in Projects and Projects/Deep.
            drive.AddFile(projects.Id, "remote_proj.txt", "R1"u8.ToArray(), id: "r_proj_c02");
            drive.AddFile(deep.Id, "remote_deep.txt", "R2"u8.ToArray(), id: "r_deep_c02");

            // instance1 polls changes -> must propagate batch + nextPageToken to sibling instance2!
            _ = await instance1.ChangedDirectoriesAsync();

            Assert.Contains("Projects", fs2Changed);
            Assert.Contains("Projects/Deep", fs2Changed);
            Assert.True(fs2SearchRefreshes > 0);

            // instance2's cached subfolder listings were invalidated and now reflect the remote files.
            var refreshedProj = await instance2.ListChildrenAsync("Projects");
            Assert.Contains(refreshedProj, e => e.Path == "Projects/remote_proj.txt");
            var refreshedDeep = await instance2.ListChildrenAsync("Projects/Deep");
            Assert.Contains(refreshedDeep, e => e.Path == "Projects/Deep/remote_deep.txt");

            // instance2's cursor was already advanced to nextPageToken, so polling instance2 does NOT re-fetch old changes.
            fs2Changed.Clear();
            var instance2Changes = await instance2.ChangedDirectoriesAsync();
            Assert.NotNull(instance2Changes);
            Assert.Empty(instance2Changes!);
            Assert.Empty(fs2Changed);

            // Part 2: DokanUsbDriveProvider.InvalidateVaultDirectory invalidates provider._vault's PassthroughDriveBackend cache
            // while preserving _idToPath for the directory itself.
            var vaultId = $"dokan-c02-{Guid.NewGuid():N}";
            _ = await instance1.ListChildrenAsync("Projects");
            _ = await instance1.ListChildrenAsync("Projects/Deep");

            // Mutate drive out-of-band (simulating VaultExplorerWindow writing via sibling instance).
            drive.AddFile(projects.Id, "from_explorer.txt", "EXP"u8.ToArray(), id: "exp_c02");
            var stillCached = await instance1.ListChildrenAsync("Projects");
            Assert.DoesNotContain(stillCached, e => e.Path == "Projects/from_explorer.txt");

            using var provider = new CryptDrive.Windows.DokanUsbDriveProvider(instance1, vaultId, "C02Drive");
            using (CryptDrive.Windows.DokanUsbDriveProvider.RegisterActiveProviderForTesting(vaultId, provider))
            {
                CryptDrive.Windows.DokanUsbDriveProvider.InvalidateVaultDirectory(vaultId, "Projects");
            }

            var afterInvalidate = await instance1.ListChildrenAsync("Projects");
            Assert.Contains(afterInvalidate, e => e.Path == "Projects/from_explorer.txt");

            // Verify _idToPath for "Projects" itself was preserved: a subsequent change targeting projects.Id still resolves "Projects".
            drive.AddFile(projects.Id, "after_invalidation.txt", "AI"u8.ToArray(), id: "ai_c02");
            var afterChanges = await instance1.ChangedDirectoriesAsync();
            Assert.NotNull(afterChanges);
            Assert.Contains("Projects", afterChanges!);

            // Verify _idToPath for untouched descendants ("Projects/Deep/nested.txt") was also preserved across
            // InvalidateVaultDirectory("Projects") without re-listing "Projects/Deep": a removed:true (Item == null)
            // deletion for "nest_c02" must still resolve to "Projects/Deep".
            lock (drive.Nodes)
            {
                Assert.True(drive.Nodes.Remove("nest_c02"));
                drive.Changes.Add("nest_c02");
            }
            var removedChanges = await instance1.ChangedDirectoriesAsync();
            Assert.NotNull(removedChanges);
            Assert.Contains("Projects/Deep", removedChanges!);

            // Part 3: Local mutation on a third sibling PassthroughVaultFileSystem (e.g. TransferFileSystemAsync /
            // VaultExplorerWindow) immediately invalidates "Projects" in both instance1 and instance2 and raises
            // fs2.Changed without waiting for a change-feed poll and without firing fs2.SearchRefreshed.
            _ = await instance1.ListChildrenAsync("Projects");
            _ = await instance2.ListChildrenAsync("Projects");
            fs2Changed.Clear();
            fs2SearchRefreshes = 0;

            await using var instance3 = new PassthroughDriveBackend(drive.CreateApi(), "root", cursorAccount: "acct-c02", changesFolderOverride: changesDir);
            await using var fs3 = new PassthroughVaultFileSystem("drive-c02", "My Drive", instance3, ownsBackend: false);

            await fs3.CreateFolderAsync("Projects/FromTransfer");

            Assert.Contains("Projects", fs2Changed);
            Assert.Equal(0, fs2SearchRefreshes);
            var instance1AfterTransfer = await instance1.ListChildrenAsync("Projects");
            Assert.Contains(instance1AfterTransfer, e => e.Path == "Projects/FromTransfer" && e.IsDirectory);
            var instance2AfterTransfer = await instance2.ListChildrenAsync("Projects");
            Assert.Contains(instance2AfterTransfer, e => e.Path == "Projects/FromTransfer" && e.IsDirectory);
        }
        finally
        {
            try { if (Directory.Exists(changesDir)) Directory.Delete(changesDir, recursive: true); }
            catch (Exception) { }
        }
    }

    [Fact]
    public async Task MoveFile_with_disambiguated_duplicate_sibling_invalidates_and_promotes_survivor()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "first"u8.ToArray(), createdUtc: t1, id: "id11111111");
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "second"u8.ToArray(), createdUtc: t2, id: "id22222222");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "DupMove", cts.Token);

        // Prime _dirCache: root has "report.txt" (id1) and "report (~id222222).txt" (id2).
        var findBefore = new TestDokanFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var beforeList, findBefore));
        Assert.Contains(beforeList, f => f.FileName == "report.txt");
        Assert.Contains(beforeList, f => f.FileName == "report (~id222222).txt");

        // Rename primary "report.txt" -> "final.txt" via Dokan MoveFile.
        var moveInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\report.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, moveInfo));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\report.txt", "\\final.txt", replace: false, moveInfo));
        ops.Cleanup("\\final.txt", moveInfo);
        ops.CloseFile("\\final.txt", moveInfo);

        // HIGH-4: FindFiles keeps colliding sibling pinned at "report (~id222222).txt" during this mounted session
        // (preventing Vim/Office rename-save clobbering), while a fresh backend deterministically shows "report.txt".
        var findAfter = new TestDokanFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var afterList, findAfter));
        var names = afterList.Select(f => f.FileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(["final.txt", "report (~id222222).txt"], names);

        await using var freshBackend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
        var freshNames = (await freshBackend.ListChildrenNowAsync("")).Select(e => e.Path).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(["final.txt", "report.txt"], freshNames);
    }

    [Fact]
    public async Task RecentConfirmWindow_skips_preflight_on_SetModifiedTime_and_MoveFile_and_verifies_IsTarget_on_conflict()
    {
        var drive = new FakePassthroughDrive();
        var log = new List<(HttpMethod Method, string PathAndQuery)>();
        drive.BeforeRequest = req =>
        {
            log.Add((req.Method, req.RequestUri!.PathAndQuery));
            return Task.CompletedTask;
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "RecentConfirm", cts.Token);

        // 1. CopyFileEx pattern: CreateFile -> SetEndOfFile -> WriteFile (Eager Commit) -> SetFileTime -> Cleanup.
        // SetFileTime within < 2000 ms skips pre-flight files.get and completes in a single PATCH!
        var payload = "copy-file-ex-payload"u8.ToArray();
        var copyInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\copied.txt", DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.Read, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, copyInfo));
        Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\copied.txt", payload.Length, copyInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\copied.txt", payload, out var written, 0, copyInfo));
        Assert.Equal(payload.Length, written);

        log.Clear();
        var targetTs = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        Assert.Equal(DokanResult.Success, ops.SetFileTime("\\copied.txt", null, null, targetTs, copyInfo));
        ops.Cleanup("\\copied.txt", copyInfo);
        ops.CloseFile("\\copied.txt", copyInfo);

        Assert.Single(log);
        Assert.Equal(HttpMethod.Patch, log[0].Method);
        Assert.DoesNotContain(log, r => r.Method == HttpMethod.Get);

        // 2. Same-folder MoveFile rename within < 2000 ms followed by FindFiles -> total HTTP calls = 1 PATCH!
        log.Clear();
        var listCallsBeforeMove = ops.DirectoryListCalls;
        var renameInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\copied.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, renameInfo));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\copied.txt", "\\renamed.txt", replace: false, renameInfo));
        ops.Cleanup("\\renamed.txt", renameInfo);
        ops.CloseFile("\\renamed.txt", renameInfo);

        var findInfo = new TestDokanFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var afterRename, findInfo));
        Assert.Single(afterRename, f => f.FileName == "renamed.txt");
        Assert.Equal(listCallsBeforeMove, ops.DirectoryListCalls);
        Assert.Single(log);
        Assert.Equal(HttpMethod.Patch, log[0].Method);

        // 3. Concurrent remote overwrite during < 2000 ms window before SetFileTime -> post-PATCH IsTarget check detects MD5/size mismatch -> SharingViolation!
        var conflictHandle = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\renamed.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, conflictHandle));

        var renamedNode = drive.Nodes.Values.Single(n => n.Name == "renamed.txt" && !n.Trashed);
        drive.OverwriteRemote(renamedNode.Id, "remote-overwritten-different-content!"u8.ToArray());

        log.Clear();
        var conflictStatus = ops.SetFileTime("\\renamed.txt", null, null, new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc), conflictHandle);
        Assert.Equal(DokanResult.SharingViolation, conflictStatus);
        // Fast-path skipped pre-flight GET and caught mismatch on PATCH response.
        Assert.Single(log);
        Assert.Equal(HttpMethod.Patch, log[0].Method);
        ops.Cleanup("\\renamed.txt", conflictHandle);
        ops.CloseFile("\\renamed.txt", conflictHandle);

        // 4. RecentConfirmWindowMs = 0 (expired window): SetModifiedTimeAsync performs pre-flight files.get and rejects stale expectedVersion WITHOUT touching remote modifiedTime.
        backend.RecentConfirmWindowMs = 0;
        var freshEntries = await backend.ListChildrenAsync("");
        var currentEntry = Assert.Single(freshEntries, e => e.Path == "renamed.txt");
        var originalRemoteMtime = renamedNode.Modified;

        log.Clear();
        await Assert.ThrowsAsync<StorageConflictException>(() =>
            backend.SetModifiedTimeAsync("renamed.txt", new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc), expectedVersion: "md5:stale:0000:1"));

        Assert.Single(log);
        Assert.Equal(HttpMethod.Get, log[0].Method);
        Assert.DoesNotContain(log, r => r.Method == HttpMethod.Patch);
        Assert.Equal(originalRemoteMtime, renamedNode.Modified);
        Assert.NotNull(currentEntry.Revision);
    }

    [Fact]
    public async Task Round2_ConfirmedByMutation_preflight_guard_and_remote_move_rename_cache_invalidation()
    {
        var drive = new FakePassthroughDrive();
        var log = new List<(HttpMethod Method, string PathAndQuery)>();
        drive.BeforeRequest = req =>
        {
            log.Add((req.Method, req.RequestUri!.PathAndQuery));
            return Task.CompletedTask;
        };

        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fld_r2_a");
        var folderB = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "B", id: "fld_r2_b");
        var passiveNode = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "passive.txt", "V1"u8.ToArray(), id: "file_r2_passive");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);

        // 1. Passive ListChildrenAsync (ConfirmedByMutation == false) + concurrent remote edit within < 2000 ms:
        //    SetModifiedTimeAsync MUST run preflight GET, throw StorageConflictException, send 0 PATCH, and leave remote mtime intact.
        var listed = await backend.ListChildrenAsync("");
        var passiveV1 = Assert.Single(listed, e => e.Path == "passive.txt");
        drive.OverwriteRemote(passiveNode.Id, "V2-REMOTE-EDIT"u8.ToArray());
        var remoteMtimeAfterEdit = passiveNode.Modified;

        log.Clear();
        await Assert.ThrowsAsync<StorageConflictException>(() =>
            backend.SetModifiedTimeAsync("passive.txt", new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), expectedVersion: passiveV1.Revision));
        Assert.Single(log);
        Assert.Equal(HttpMethod.Get, log[0].Method);
        Assert.DoesNotContain(log, r => r.Method == HttpMethod.Patch);
        Assert.Equal(remoteMtimeAfterEdit, passiveNode.Modified);

        // 2. SetModifiedTimeAsync when another device concurrently moved & renamed fileId out of folder A into folder B:
        //    must NOT cache stale "A/alpha.txt" in _dirCache or Index.Entries.
        using (var ms = new MemoryStream("ALPHA"u8.ToArray()))
            await backend.PutFileAsync("A/alpha.txt", ms);
        var alphaNode = Assert.Single(drive.Nodes.Values, n => n.Parent == folderA.Id && n.Name == "alpha.txt" && !n.Trashed);

        // Prime B cache so we also verify B is invalidated.
        Assert.Empty(await backend.ListChildrenAsync("B"));

        lock (drive.Nodes)
        {
            alphaNode.Parent = folderB.Id;
            alphaNode.Name = "moved_remote.txt";
        }

        Assert.Null(await backend.SetModifiedTimeAsync("A/alpha.txt", new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc)));
        Assert.False(backend.Index.Entries.ContainsKey("A/alpha.txt"));
        var aAfterSetTime = await backend.ListChildrenAsync("A");
        Assert.DoesNotContain(aAfterSetTime, e => e.Path == "A/alpha.txt");
        var bAfterSetTime = await backend.ListChildrenAsync("B");
        Assert.Contains(bAfterSetTime, e => e.Path == "B/moved_remote.txt" && e.ObjectId == alphaNode.Id);

        // 3. Same-parent MoveAsync fast-path when another device concurrently moved fileId from folder A to folder B:
        //    must return false and NOT leave a ghost "A/ghost.txt" in Index.Entries or Dokan FindFiles.
        using (var ms = new MemoryStream("STAY"u8.ToArray()))
            await backend.PutFileAsync("A/stay.txt", ms);
        var stayNode = Assert.Single(drive.Nodes.Values, n => n.Parent == folderA.Id && n.Name == "stay.txt" && !n.Trashed);

        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "GhostGuard", cts.Token);
        var findABefore = new TestDokanFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\A", out var aBeforeMove, findABefore));
        Assert.Contains(aBeforeMove, f => f.FileName == "stay.txt");

        // Open handle to A/stay.txt, then remotely move it to B before MoveFile("\\A\\stay.txt" -> "\\A\\ghost.txt").
        var moveInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\A\\stay.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, moveInfo));

        lock (drive.Nodes)
            stayNode.Parent = folderB.Id;

        Assert.Equal(DokanResult.FileNotFound, ops.MoveFile("\\A\\stay.txt", "\\A\\ghost.txt", replace: false, moveInfo));
        ops.Cleanup("\\A\\stay.txt", moveInfo);
        ops.CloseFile("\\A\\stay.txt", moveInfo);

        Assert.False(backend.Index.Entries.ContainsKey("A/ghost.txt"));
        Assert.False(backend.Index.Entries.ContainsKey("A/stay.txt"));
        var aAfterFailedMove = await backend.ListChildrenAsync("A");
        Assert.DoesNotContain(aAfterFailedMove, e => e.Path == "A/ghost.txt" || e.Path == "A/stay.txt");
        var bAfterFailedMove = await backend.ListChildrenAsync("B");
        Assert.Contains(bAfterFailedMove, e => e.ObjectId == stayNode.Id);
    }

    [Fact]
    public async Task Round3_Remote_rename_during_SetFileTime_and_parent_only_MoveAsync_leaves_zero_Dokan_ghosts()
    {
        var drive = new FakePassthroughDrive();
        var folderA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "A", id: "fld_r3_a");
        var folderB = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "B", id: "fld_r3_b");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "Round3GhostGuard", cts.Token);

        // 1. Dokan SetFileTime on a file concurrently renamed & moved remotely:
        //    PassthroughDriveBackend.SetModifiedTimeAsync returns null, ApplyPendingTimestampAsync invalidates Dokan's
        //    parent _dirCache instead of upserting a stale ghost, and FindFiles reflects the real remote state.
        using (var ms = new MemoryStream("TARGET"u8.ToArray()))
            await backend.PutFileAsync("A/target.txt", ms);
        var targetNode = Assert.Single(drive.Nodes.Values, n => n.Parent == folderA.Id && n.Name == "target.txt" && !n.Trashed);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\A", out var aInitial, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Contains(aInitial, f => f.FileName == "target.txt");
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\B", out var bInitial, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Empty(bInitial);

        var tsHandle = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\A\\target.txt", DokanFileAccess.WriteAttributes | DokanFileAccess.ReadAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, tsHandle));

        lock (drive.Nodes)
        {
            targetNode.Parent = folderB.Id;
            targetNode.Name = "remote_renamed.txt";
        }

        Assert.Equal(DokanResult.Success, ops.SetFileTime("\\A\\target.txt", null, null, new DateTime(2025, 8, 9, 10, 11, 12, DateTimeKind.Utc), tsHandle));
        ops.Cleanup("\\A\\target.txt", tsHandle);
        ops.CloseFile("\\A\\target.txt", tsHandle);

        Assert.False(backend.Index.Entries.ContainsKey("A/target.txt"));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\A", out var aAfterTs, new TestDokanFileInfo { IsDirectory = true }));
        Assert.DoesNotContain(aAfterTs, f => f.FileName == "target.txt");
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\B", out var bAfterTs, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Contains(bAfterTs, f => f.FileName == "remote_renamed.txt");
        var bBackendAfterTs = await backend.ListChildrenAsync("B");
        Assert.Contains(bBackendAfterTs, e => e.Path == "B/remote_renamed.txt" && e.ObjectId == targetNode.Id);

        // 2. Cross-folder parent-only MoveAsync("A/stay.txt" -> "B/stay.txt") when another client concurrently
        //    renamed fileId to "other.txt" before PATCH (which sends newName: null):
        //    must return false / DokanResult.FileNotFound, invalidate A & B in both backend and Dokan, and leave 0 ghosts.
        using (var ms = new MemoryStream("STAY-R3"u8.ToArray()))
            await backend.PutFileAsync("A/stay.txt", ms);
        var stayNode = Assert.Single(drive.Nodes.Values, n => n.Parent == folderA.Id && n.Name == "stay.txt" && !n.Trashed);

        ops.InvalidateDirectory("A");
        ops.InvalidateDirectory("B");
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\A", out var aBeforeMove, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Contains(aBeforeMove, f => f.FileName == "stay.txt");
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\B", out _, new TestDokanFileInfo { IsDirectory = true }));

        var moveInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\A\\stay.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, moveInfo));

        lock (drive.Nodes)
            stayNode.Name = "other.txt";

        Assert.Equal(DokanResult.FileNotFound, ops.MoveFile("\\A\\stay.txt", "\\B\\stay.txt", replace: false, moveInfo));
        ops.Cleanup("\\A\\stay.txt", moveInfo);
        ops.CloseFile("\\A\\stay.txt", moveInfo);

        Assert.False(backend.Index.Entries.ContainsKey("A/stay.txt"));
        Assert.False(backend.Index.Entries.ContainsKey("B/stay.txt"));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\A", out var aAfterMove, new TestDokanFileInfo { IsDirectory = true }));
        Assert.DoesNotContain(aAfterMove, f => f.FileName == "stay.txt" || f.FileName == "other.txt");
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\B", out var bAfterMove, new TestDokanFileInfo { IsDirectory = true }));
        Assert.DoesNotContain(bAfterMove, f => f.FileName == "stay.txt");
        Assert.Contains(bAfterMove, f => f.FileName == "other.txt");
    }

    [Fact]
    public async Task Astra_S4_4_PutVersionAsync_blocks_upload_when_cached_parent_folder_was_moved_and_replaced()
    {
        var drive = new FakePassthroughDrive();
        var rootId = FakePassthroughDrive.CanonicalRootId;
        var archive = drive.AddFolder(rootId, "Archive", id: "arch_s44");
        var folderF1 = drive.AddFolder(rootId, "Work", id: "F1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        await backend.ListChildrenAsync("");
        await backend.ListChildrenAsync("Work");

        // Remote client moves Work (F1) into Archive and creates a new Work (F2) under root before the change feed arrives.
        folderF1.Parent = archive.Id;
        var folderF2 = drive.AddFolder(rootId, "Work", id: "F2");

        using var content = new MemoryStream("PRIVATE"u8.ToArray());
        await Assert.ThrowsAsync<DirectoryReplacedException>(() =>
            backend.PutVersionAsync("Work/new.txt", content, expected: null));

        Assert.Equal(0, drive.MultipartUploads);
        Assert.Equal(0, drive.ResumableStarts);
        Assert.DoesNotContain(drive.Nodes.Values, n => (n.Parent == folderF1.Id || n.Parent == folderF2.Id) && n.Name == "new.txt" && !n.Trashed);
    }

    [Fact]
    public async Task Astra_S4_4_Dokan_write_into_moved_and_replaced_folder_rescues_to_root_conflict_copy_without_writing_to_F1_or_F2()
    {
        var drive = new FakePassthroughDrive();
        var rootId = FakePassthroughDrive.CanonicalRootId;
        var archive = drive.AddFolder(rootId, "Archive", id: "arch_s44_dokan");
        var folderF1 = drive.AddFolder(rootId, "Work", id: "F1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "S44DokanGuard", cts.Token);

        // Cache root and Work (F1) through Dokan before the remote move+replace happens.
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));

        lock (drive.Nodes)
        {
            folderF1.Parent = archive.Id;
        }
        var folderF2 = drive.AddFolder(rootId, "Work", id: "F2");

        var payload = "PRIVATE"u8.ToArray();
        var writeInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\Work\\new.txt",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite,
            FileShare.None,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            writeInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Work\\new.txt", payload, out var written, 0, writeInfo));
        Assert.Equal(payload.Length, written);
        ops.Cleanup("\\Work\\new.txt", writeInfo);
        ops.CloseFile("\\Work\\new.txt", writeInfo);

        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        // Must never write into either the moved F1 or the replacement folder F2.
        Assert.DoesNotContain(drive.Nodes.Values, n => (n.Parent == folderF1.Id || n.Parent == folderF2.Id) && !n.Trashed);

        // Must rescue the full payload as a conflict copy directly under My Drive root.
        var rescued = Assert.Single(drive.Nodes.Values, n =>
            !n.IsFolder
            && !n.Trashed
            && n.Parent == rootId
            && n.Name.StartsWith("new (", StringComparison.Ordinal)
            && n.Name.EndsWith(").txt", StringComparison.Ordinal));
        Assert.Equal(payload, rescued.Content);
        Assert.False(ops.HasPendingSaves);
    }


    [Fact]
    public async Task Astra_S4_4_Dokan_transient_error_after_DirectoryReplacedException_still_rescues_to_root()
    {
        var drive = new FakePassthroughDrive();
        var rootId = FakePassthroughDrive.CanonicalRootId;
        var archive = drive.AddFolder(rootId, "Archive", id: "arch_s44_retry");
        var folderF1 = drive.AddFolder(rootId, "Work", id: "F1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "S44DokanRetry", cts.Token);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));

        lock (drive.Nodes)
        {
            folderF1.Parent = archive.Id;
        }
        var folderF2 = drive.AddFolder(rootId, "Work", id: "F2");

        // Let the first root refresh detect F1 -> F2 (throwing DirectoryReplacedException), then fail subsequent
        // listings during Cleanup's immediate flush so the pending item survives to a later FlushPendingSavesAsync.
        var listCalls = 0;
        drive.BeforeRequest = req =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath == "/drive/v3/files"
                && Interlocked.Increment(ref listCalls) >= 2)
            {
                throw new HttpRequestException("transient outage during conflict-copy listing");
            }
            return Task.CompletedTask;
        };

        var payload = "PRIVATE-AFTER-TRANSIENT"u8.ToArray();
        var writeInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\Work\\new.txt",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite,
            FileShare.None,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            writeInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Work\\new.txt", payload, out var written, 0, writeInfo));
        Assert.Equal(payload.Length, written);
        ops.Cleanup("\\Work\\new.txt", writeInfo);
        ops.CloseFile("\\Work\\new.txt", writeInfo);

        Assert.True(ops.HasPendingSaves);
        Assert.DoesNotContain(drive.Nodes.Values, n => !n.IsFolder && !n.Trashed);

        drive.BeforeRequest = null;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        Assert.DoesNotContain(drive.Nodes.Values, n => (n.Parent == folderF1.Id || n.Parent == folderF2.Id) && !n.Trashed);
        var rescued = Assert.Single(drive.Nodes.Values, n =>
            !n.IsFolder
            && !n.Trashed
            && n.Parent == rootId
            && n.Name.StartsWith("new (", StringComparison.Ordinal)
            && n.Name.EndsWith(").txt", StringComparison.Ordinal));
        Assert.Equal(payload, rescued.Content);
        Assert.False(ops.HasPendingSaves);
    }


    [Fact]
    public async Task Astra_A01_Dokan_parent_replaced_then_quota_error_preserves_root_rescue_on_retry()
    {
        var drive = new FakePassthroughDrive();
        var rootId = FakePassthroughDrive.CanonicalRootId;
        var archive = drive.AddFolder(rootId, "Archive", id: "arch_a01_quota");
        var folderF1 = drive.AddFolder(rootId, "Work", id: "F1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "A01DokanQuotaRetry", cts.Token);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));

        lock (drive.Nodes)
        {
            folderF1.Parent = archive.Id;
        }
        var folderF2 = drive.AddFolder(rootId, "Work", id: "F2");

        // Let the first root refresh detect F1 -> F2 (DirectoryReplacedException), then fail the conflict-copy
        // root listing with a retainable non-transient 403 storageQuotaExceeded error before AssignedConflictPath
        // is set, so the pending item stays in RAM until quota recovers.
        var listCalls = 0;
        var quotaErrors = 0;
        drive.CustomResponse = req =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath == "/drive/v3/files"
                && Interlocked.Increment(ref listCalls) >= 2)
            {
                Interlocked.Increment(ref quotaErrors);
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(
                        """{"error":{"message":"storageQuotaExceeded","errors":[{"reason":"storageQuotaExceeded"}]}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return null;
        };

        var payload = "PRIVATE-AFTER-QUOTA"u8.ToArray();
        var writeInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\Work\\new.txt",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite,
            FileShare.None,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            writeInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Work\\new.txt", payload, out var written, 0, writeInfo));
        Assert.Equal(payload.Length, written);
        ops.Cleanup("\\Work\\new.txt", writeInfo);
        ops.CloseFile("\\Work\\new.txt", writeInfo);

        Assert.True(quotaErrors >= 1);
        Assert.True(ops.HasPendingSaves);
        Assert.DoesNotContain(drive.Nodes.Values, n => !n.IsFolder && !n.Trashed);

        // Quota recovers: retrying the flush must still rescue to My Drive root and never write into F1 or F2.
        drive.CustomResponse = null;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        Assert.DoesNotContain(drive.Nodes.Values, n => (n.Parent == folderF1.Id || n.Parent == folderF2.Id) && !n.Trashed);
        var rescued = Assert.Single(drive.Nodes.Values, n =>
            !n.IsFolder
            && !n.Trashed
            && n.Parent == rootId
            && n.Name.StartsWith("new (", StringComparison.Ordinal)
            && n.Name.EndsWith(").txt", StringComparison.Ordinal));
        Assert.Equal(payload, rescued.Content);
        Assert.False(ops.HasPendingSaves);
    }


    [Fact]
    public async Task Astra_A01_Round2_Dokan_transient_offline_then_parent_replaced_and_cache_refreshed_rescues_to_root_never_F2()
    {
        var drive = new FakePassthroughDrive();
        var rootId = FakePassthroughDrive.CanonicalRootId;
        var archive = drive.AddFolder(rootId, "Archive", id: "arch_a01_r2");
        var folderF1 = drive.AddFolder(rootId, "Work", id: "F1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "A01Round2", cts.Token);

        // 1. Browse and cache "\\" and "\\Work" (F1).
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));

        // 2. Start a new file write under "\\Work\\new.txt" while F1 is the parent.
        var payload = "PRIVATE"u8.ToArray();
        var writeInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\Work\\new.txt",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite,
            FileShare.None,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            writeInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Work\\new.txt", payload, out var written, 0, writeInfo));
        Assert.Equal(payload.Length, written);

        // 3. Fail the upload during Cleanup with a transient network error so the edit is rescued into PendingSave.
        var uploadFailed = 0;
        drive.BeforeRequest = req =>
        {
            if (req.Method == HttpMethod.Post
                && req.RequestUri!.AbsolutePath.StartsWith("/upload/drive/v3/files", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref uploadFailed);
                throw new HttpRequestException("simulated transient offline upload failure");
            }
            return Task.CompletedTask;
        };

        ops.Cleanup("\\Work\\new.txt", writeInfo);
        ops.CloseFile("\\Work\\new.txt", writeInfo);

        Assert.True(uploadFailed >= 1);
        Assert.True(ops.HasPendingSaves);
        Assert.DoesNotContain(drive.Nodes.Values, n => !n.IsFolder && !n.Trashed);

        // 4. While offline, move F1 into Archive and create a replacement folder "Work" (F2) under root.
        lock (drive.Nodes)
        {
            folderF1.Parent = archive.Id;
        }
        var folderF2 = drive.AddFolder(rootId, "Work", id: "F2");

        // 5. Network recovers and Explorer refreshes "\\" and "\\Work", updating both caches to F2.
        drive.BeforeRequest = null;
        backend.InvalidateDirectoryAndDescendants("");
        ops.InvalidateAllDirectories();
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(folderF2.Id, backend.Index.Entries["Work"].ObjectId);

        // 6. Flush pending saves: must NEVER upload into F1 or F2; must rescue to My Drive root as "new (...).txt".
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        Assert.DoesNotContain(drive.Nodes.Values, n => (n.Parent == folderF1.Id || n.Parent == folderF2.Id) && !n.Trashed);
        var rescued = Assert.Single(drive.Nodes.Values, n =>
            !n.IsFolder
            && !n.Trashed
            && n.Parent == rootId
            && n.Name.StartsWith("new (", StringComparison.Ordinal)
            && n.Name.EndsWith(").txt", StringComparison.Ordinal));
        Assert.Equal(payload, rescued.Content);
        Assert.False(ops.HasPendingSaves);
    }

    [Fact]
    public async Task Astra_A01_R2_1_Dokan_atomic_tmp_rename_in_replaced_parent_rescues_to_root_never_F2()
    {
        var drive = new FakePassthroughDrive();
        var rootId = FakePassthroughDrive.CanonicalRootId;
        var archive = drive.AddFolder(rootId, "Archive", id: "arch_a01_r21");
        var folderF1 = drive.AddFolder(rootId, "Work", id: "F1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "A01R21", cts.Token);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));

        // 1. App starts atomic save under F1: CreateFile("\\Work\\a.tmp") + WriteFile("PRIVATE").
        var payload = "PRIVATE"u8.ToArray();
        var tmpInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\Work\\a.tmp",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete,
            FileShare.Read | FileShare.Write | FileShare.Delete,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            tmpInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Work\\a.tmp", payload, out var written, 0, tmpInfo));
        Assert.Equal(payload.Length, written);

        // 2. Before rename+cleanup, F1 is moved away and replaced by shared folder F2, and caches refresh to F2.
        lock (drive.Nodes)
        {
            folderF1.Parent = archive.Id;
        }
        var folderF2 = drive.AddFolder(rootId, "Work", id: "F2");
        backend.InvalidateDirectoryAndDescendants("");
        ops.InvalidateAllDirectories();
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));

        // 3. Same-parent atomic rename "\\Work\\a.tmp" -> "\\Work\\a.txt", then Cleanup.
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\Work\\a.tmp", "\\Work\\a.txt", replace: false, tmpInfo));
        ops.Cleanup("\\Work\\a.txt", tmpInfo);
        ops.CloseFile("\\Work\\a.txt", tmpInfo);

        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        // Must NEVER leak "PRIVATE" into F2 (or moved F1); must rescue to My Drive root!
        Assert.DoesNotContain(drive.Nodes.Values, n => (n.Parent == folderF1.Id || n.Parent == folderF2.Id) && !n.Trashed);
        var rescued = Assert.Single(drive.Nodes.Values, n =>
            !n.IsFolder
            && !n.Trashed
            && n.Parent == rootId
            && n.Name.StartsWith("a (", StringComparison.Ordinal)
            && n.Name.EndsWith(").txt", StringComparison.Ordinal));
        Assert.Equal(payload, rescued.Content);
        Assert.False(ops.HasPendingSaves);
    }

    [Fact]
    public async Task Astra_A01_R2_2_Dokan_same_content_save_to_F2_does_not_discard_F1_pending_save()
    {
        var drive = new FakePassthroughDrive();
        var rootId = FakePassthroughDrive.CanonicalRootId;
        var archive = drive.AddFolder(rootId, "Archive", id: "arch_a01_r22");
        var folderF1 = drive.AddFolder(rootId, "Work", id: "F1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "A01R22", cts.Token);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));

        // 1. Write under F1 fails Cleanup transiently -> enqueued in PendingSave with ExpectedParentObjectId == "F1".
        var payload = "SAME-BYTES"u8.ToArray();
        var info1 = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\Work\\doc.txt",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite,
            FileShare.None,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            info1));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Work\\doc.txt", payload, out _, 0, info1));
        drive.BeforeRequest = req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.StartsWith("/upload/drive/v3/files", StringComparison.Ordinal))
                throw new HttpRequestException("offline");
            return Task.CompletedTask;
        };
        ops.Cleanup("\\Work\\doc.txt", info1);
        ops.CloseFile("\\Work\\doc.txt", info1);
        Assert.True(ops.HasPendingSaves);

        // 2. F1 is replaced by F2, network recovers, caches refresh to F2, and a brand-new save of identical bytes is made deliberately into F2.
        drive.BeforeRequest = null;
        lock (drive.Nodes)
        {
            folderF1.Parent = archive.Id;
        }
        var folderF2 = drive.AddFolder(rootId, "Work", id: "F2");
        backend.InvalidateDirectoryAndDescendants("");
        ops.InvalidateAllDirectories();
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new TestDokanFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Work", out _, new TestDokanFileInfo { IsDirectory = true }));

        var info2 = new TestDokanFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(
            "\\Work\\doc.txt",
            DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite,
            FileShare.None,
            FileMode.CreateNew,
            FileOptions.None,
            FileAttributes.Normal,
            info2));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Work\\doc.txt", payload, out _, 0, info2));
        ops.Cleanup("\\Work\\doc.txt", info2);
        ops.CloseFile("\\Work\\doc.txt", info2);

        // F1's pending save must NOT have been silently retired by F2's commit; flushing rescues F1's edit to root!
        Assert.True(ops.HasPendingSaves);
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        Assert.Single(drive.Nodes.Values, n => !n.IsFolder && !n.Trashed && n.Parent == folderF2.Id && n.Name == "doc.txt");
        var rescuedAtRoot = Assert.Single(drive.Nodes.Values, n =>
            !n.IsFolder
            && !n.Trashed
            && n.Parent == rootId
            && n.Name.StartsWith("doc (", StringComparison.Ordinal)
            && n.Name.EndsWith(").txt", StringComparison.Ordinal));
        Assert.Equal(payload, rescuedAtRoot.Content);
        Assert.False(ops.HasPendingSaves);
    }

    [Fact]
    public async Task Astra_S4_7_ReplaceAsync_with_duplicate_sibling_does_not_trash_staged_source_when_response_lost_and_target_trashed()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 2, 3, 0, 0, 0, DateTimeKind.Utc);

        var folder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "Docs", createdUtc: t1, id: "docs_s47");
        var primary = drive.AddFile(folder.Id, "Report.docx", "OLD-PRIMARY"u8.ToArray(), createdUtc: t1, id: "prim_s47");
        var duplicate = drive.AddFile(folder.Id, "Report.docx", "OTHER-DUP"u8.ToArray(), createdUtc: t2, id: "dup_s47");
        var staged = drive.AddFile(folder.Id, "Report.docx.tmp", "NEW-CONTENT"u8.ToArray(), createdUtc: t3, id: "tmp_s47");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        var before = await backend.ListChildrenAsync("Docs");
        var primaryEntry = Assert.Single(before, e => e.ObjectId == primary.Id);
        Assert.Equal("Docs/Report.docx", primaryEntry.Path);

        drive.AfterRequest = (req, _) =>
        {
            if (req.Method == HttpMethod.Patch
                && req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                drive.AfterRequest = null;
                primary.Trashed = true;
                throw new IOException("Response lost after commit");
            }
            return Task.CompletedTask;
        };

        Assert.False(await backend.ReplaceAsync("Docs/Report.docx.tmp", "Docs/Report.docx", primaryEntry.Revision!));
        Assert.False(staged.Trashed);
        Assert.DoesNotContain(staged.Id, drive.TrashedIds);
        Assert.Equal("NEW-CONTENT"u8.ToArray(), staged.Content);
        Assert.Equal("OTHER-DUP"u8.ToArray(), duplicate.Content);
    }

    [Fact]
    public async Task PausingStream_from_LocalTransferSource_uses_seekable_fast_path_with_exact_upload_length()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "plaindrive-seek-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var localFile = Path.Combine(tempDir, "movie.mp4");
            var payload = RandomNumberGenerator.GetBytes(DriveApi.SmallUpload + 64 * 1024);
            await File.WriteAllBytesAsync(localFile, payload);

            var drive = new FakePassthroughDrive();
            long? seenUploadContentLength = null;
            string? seenUploadContentType = null;
            drive.BeforeRequest = req =>
            {
                if (req.RequestUri!.Query.Contains("uploadType=resumable", StringComparison.Ordinal)
                    && req.Method == HttpMethod.Post)
                {
                    seenUploadContentLength = req.Headers.TryGetValues("X-Upload-Content-Length", out var lenVals)
                        ? long.Parse(lenVals.First())
                        : null;
                    seenUploadContentType = req.Headers.TryGetValues("X-Upload-Content-Type", out var ctVals)
                        ? ctVals.First()
                        : null;
                }
                return Task.CompletedTask;
            };

            var job = new CryptDrive.Upload.TransferJob("upload", "", (_, _) => Task.CompletedTask)
            {
                State = CryptDrive.Upload.TransferState.Running
            };
            var source = new CryptDrive.Upload.TransferQueue.PausableSource(new LocalTransferSource(localFile), job, job.Token);
            await using var stream = await source.OpenReadAsync(CancellationToken.None);
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
            await backend.PutFileAsync("movie.mp4", stream, CancellationToken.None);

            Assert.Equal(payload.Length, seenUploadContentLength);
            Assert.Equal("video/mp4", seenUploadContentType);
            var uploaded = Assert.Single(drive.Nodes.Values, n => !n.IsFolder && n.Name == "movie.mp4");
            Assert.Equal(payload, uploaded.Content);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SmallUpload_same_plaintext_overwrite_retries_after_pre_commit_drop_instead_of_accepting_stale_revision()
    {
        var drive = new FakePassthroughDrive();
        var oldTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newTime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var sameBytes = "IDENTICAL-PLAINTEXT"u8.ToArray();
        var existing = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "note.txt", sameBytes, createdUtc: oldTime, id: "same-pt-1");
        var initialVersion = existing.Version;
        var initialRev = existing.HeadRevision;

        var patchAttempts = 0;
        drive.BeforeRequest = req =>
        {
            if (req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                patchAttempts++;
                if (patchAttempts == 1)
                    throw new HttpRequestException("simulated drop before reaching Drive");
            }
            return Task.CompletedTask;
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root");
        using var ms = new MemoryStream(sameBytes);
        var entry = await backend.PutEntryInternalAsync("note.txt", ms, expected: null, createOnly: false, modifiedUtc: newTime, CancellationToken.None);

        Assert.Equal(2, patchAttempts);
        Assert.NotEqual(initialVersion, existing.Version);
        Assert.NotEqual(initialRev, existing.HeadRevision);
        Assert.Equal(newTime, existing.Modified);
        Assert.Equal(new DateTimeOffset(newTime), entry.ModifiedUtc);
    }

    private sealed class PartialThenCancelStream(byte[] data, int partialBytes, CancellationTokenSource cts) : Stream
    {
        private int _calls;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _calls == 0 ? 0 : partialBytes; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                var n = Math.Min(Math.Min(partialBytes, data.Length), buffer.Length);
                data.AsSpan(0, n).CopyTo(buffer.Span);
                return ValueTask.FromResult(n);
            }
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cts.Token);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TestDokanFileInfo : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache { get; set; }
        public bool PagingIo { get; set; }
        public int ProcessId { get; set; } = Environment.ProcessId;
        public bool SynchronousIo { get; set; } = true;
        public bool WriteToEndOfFile { get; set; }
        public System.Security.Principal.WindowsIdentity GetRequestor() => System.Security.Principal.WindowsIdentity.GetCurrent();
        public bool TryResetTimeout(int milliseconds) => true;
    }

    // ---------------------------------------------------------------- Regression Suite: HIGH-1..HIGH-5, Owner A1 & Owner A2

    [Fact]
    public async Task High1_CloudFiles_OutOfRoot_Rename_Defers_Cloud_Delete_Until_Completion_And_Protects_Url_Shortcut()
    {
        var drive = new FakePassthroughDrive();
        var normal = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "movie.mp4", "VIDEO-BYTES"u8.ToArray(), id: "mov1");
        var doc = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "Budget", [], id: "doc1",
            mimeType: "application/vnd.google-apps.document", webViewLink: "https://docs.google.com/document/d/doc1/edit");

        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "high1-root")).FullName;
        var outsideDir = Directory.CreateDirectory(Path.Combine(_root, "high1-outside")).FullName;
        var localNormal = Path.Combine(syncRoot, "movie.mp4");
        var localDoc = Path.Combine(syncRoot, "Budget.url");
        File.WriteAllText(localNormal, "placeholder");
        File.WriteAllText(localDoc, "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/doc1/edit\r\n");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", showGoogleDocsShortcuts: () => true,
            changesFolderOverride: Path.Combine(_root, "changes-h1"));
        var listed = await backend.ListChildrenNowAsync("");
        var normalEntry = Assert.Single(listed, e => e.ObjectId == normal.Id);
        var docEntry = Assert.Single(listed, e => e.ObjectId == doc.Id);

        using var provider = new CloudFilesProvider(syncRoot, backend)
        {
            VaultId = "v-h1",
            BaselineFile = Path.Combine(_root, "h1.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };
        provider.SyncState.SetBaseline("movie.mp4", new SyncBaseline("v-h1", normal.Id, normalEntry.Revision!, null, normal.Content.Length, null), flushNow: true);
        provider.SyncState.SetBaseline("Budget.url", new SyncBaseline("v-h1", doc.Id, docEntry.Revision!, null, docEntry.PlaintextSize, null), flushNow: true);

        // If source still exists locally (hydration/move aborted), CompleteOutOfRootRenameAsync MUST NOT delete from Drive.
        await provider.CompleteOutOfRootRenameAsync(localNormal, Path.Combine(outsideDir, "movie.mp4"), isDirectory: false);
        Assert.False(normal.Trashed);

        // Once Windows hydrates and moves source out (source gone locally), CompleteOutOfRootRenameAsync deletes from Drive.
        File.Move(localNormal, Path.Combine(outsideDir, "movie.mp4"));
        await provider.CompleteOutOfRootRenameAsync(localNormal, Path.Combine(outsideDir, "movie.mp4"), isDirectory: false);
        Assert.True(normal.Trashed);

        // Owner A2: even if local .url were removed, CompleteOutOfRootRenameAsync MUST NEVER trash the Google Doc.
        File.Delete(localDoc);
        await provider.CompleteOutOfRootRenameAsync(localDoc, Path.Combine(outsideDir, "Budget.url"), isDirectory: false);
        Assert.False(doc.Trashed);

        // Opus F-2 + Owner A2: moving a non-empty folder containing a Google Workspace Doc out of sync root MUST NOT trash
        // the folder or the Google Doc even when ShowGoogleDocsShortcuts is ON; a normal non-empty folder IS trashed.
        var docFolder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "DocFolder", id: "dfld1");
        var nestedDoc = drive.AddFile(docFolder.Id, "Plan", [], id: "ndoc1",
            mimeType: "application/vnd.google-apps.document", webViewLink: "https://docs.google.com/document/d/ndoc1/edit");
        var normalFolder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "NormalFolder", id: "nfld1");
        var normalChild = drive.AddFile(normalFolder.Id, "a.txt", "AAA"u8.ToArray(), id: "nf1");
        var normalChildren = await backend.ListChildrenNowAsync("NormalFolder");
        var normalChildEntry = Assert.Single(normalChildren, e => e.ObjectId == normalChild.Id);
        provider.SyncState.SetBaseline("NormalFolder/a.txt", new SyncBaseline("v-h1", normalChild.Id, normalChildEntry.Revision!, null, normalChild.Content.Length, null), flushNow: true);

        // Folder with unseen remote child must NOT be trashed when moved out of sync root.
        var unseenFolder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "UnseenFolder", id: "ufld1");
        var unseenFile = drive.AddFile(unseenFolder.Id, "remote-new.txt", "NEW"u8.ToArray(), id: "uf1");
        var localUnseenFolder = Path.Combine(syncRoot, "UnseenFolder");
        await provider.CompleteOutOfRootRenameAsync(localUnseenFolder, Path.Combine(outsideDir, "UnseenFolder"), isDirectory: true);
        Assert.False(unseenFolder.Trashed);
        Assert.False(unseenFile.Trashed);

        var localDocFolder = Path.Combine(syncRoot, "DocFolder");
        var localNormalFolder = Path.Combine(syncRoot, "NormalFolder");
        await provider.CompleteOutOfRootRenameAsync(localDocFolder, Path.Combine(outsideDir, "DocFolder"), isDirectory: true);
        Assert.False(docFolder.Trashed);
        Assert.False(nestedDoc.Trashed);

        await provider.CompleteOutOfRootRenameAsync(localNormalFolder, Path.Combine(outsideDir, "NormalFolder"), isDirectory: true);
        Assert.True(normalFolder.Trashed);
    }

    [Fact]
    public async Task High2_CloudFiles_Delete_Prevalidates_And_Defers_To_Completion_Rejecting_NonEmpty_And_ReadOnly()
    {
        var drive = new FakePassthroughDrive();
        var roFile = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "ro.txt", "RO"u8.ToArray(), id: "ro1");
        var okFile = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "ok.txt", "OK"u8.ToArray(), id: "ok1");
        var dir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "NonEmpty", id: "dir1");
        drive.AddFile(dir.Id, "child.txt", "C"u8.ToArray(), id: "ch1");
        var remoteOnlyDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "RemoteNonEmpty", id: "dir2");
        drive.AddFile(remoteOnlyDir.Id, "remote.txt", "R"u8.ToArray(), id: "ch2");

        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "high2-root")).FullName;
        var roLocal = Path.Combine(syncRoot, "ro.txt");
        var okLocal = Path.Combine(syncRoot, "ok.txt");
        var dirLocal = Directory.CreateDirectory(Path.Combine(syncRoot, "NonEmpty")).FullName;
        File.WriteAllText(Path.Combine(dirLocal, "child.txt"), "C");
        var remoteOnlyDirLocal = Directory.CreateDirectory(Path.Combine(syncRoot, "RemoteNonEmpty")).FullName;
        File.WriteAllText(roLocal, "RO");
        File.SetAttributes(roLocal, FileAttributes.ReadOnly);
        File.WriteAllText(okLocal, "OK");

        try
        {
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", changesFolderOverride: Path.Combine(_root, "changes-h2"));
            var listed = await backend.ListChildrenNowAsync("");
            var roEntry = Assert.Single(listed, e => e.ObjectId == roFile.Id);
            var okEntry = Assert.Single(listed, e => e.ObjectId == okFile.Id);

            using var provider = new CloudFilesProvider(syncRoot, backend)
            {
                VaultId = "v-h2",
                BaselineFile = Path.Combine(_root, "h2.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };
            provider.SyncState.SetBaseline("ro.txt", new SyncBaseline("v-h2", roFile.Id, roEntry.Revision!, null, 2, null), flushNow: true);
            provider.SyncState.SetBaseline("ok.txt", new SyncBaseline("v-h2", okFile.Id, okEntry.Revision!, null, 2, null), flushNow: true);

            // ReadOnly file rejected with STATUS_CANNOT_DELETE (0xC0000121).
            Assert.Equal(0xC0000121u, (uint)await provider.DeleteDecisionAsync(roLocal, undelete: false, isDirectoryFromCallback: false));
            Assert.False(roFile.Trashed);

            // Locally non-empty directory rejected with STATUS_DIRECTORY_NOT_EMPTY (0xC0000101).
            Assert.Equal(0xC0000101u, (uint)await provider.DeleteDecisionAsync(dirLocal, undelete: false, isDirectoryFromCallback: true));
            Assert.False(dir.Trashed);

            // Locally empty directory with unseen remote child: NOTIFY_DELETE allows rd /s to proceed,
            // while CompleteDeleteAsync -> DeleteEmptyDirectoryAsync refuses to trash the non-empty remote folder!
            Assert.Equal(0u, (uint)await provider.DeleteDecisionAsync(remoteOnlyDirLocal, undelete: false, isDirectoryFromCallback: true));
            Directory.Delete(remoteOnlyDirLocal);
            Assert.False(await provider.CompleteDeleteAsync(remoteOnlyDirLocal, isDirectory: true));
            Assert.False(remoteOnlyDir.Trashed);

            // Normal file: NOTIFY_DELETE returns STATUS_SUCCESS without deleting yet; if NTFS rejects delete (still exists), CompleteDeleteAsync skips cloud delete.
            Assert.Equal(0u, (uint)await provider.DeleteDecisionAsync(okLocal, undelete: false, isDirectoryFromCallback: false));
            Assert.False(okFile.Trashed);
            Assert.False(await provider.CompleteDeleteAsync(okLocal, isDirectory: false));
            Assert.False(okFile.Trashed);

            // After NTFS actually removes okLocal, CompleteDeleteAsync deletes in Drive.
            File.Delete(okLocal);
            Assert.True(await provider.CompleteDeleteAsync(okLocal, isDirectory: false));
            Assert.True(okFile.Trashed);
        }
        finally
        {
            if (File.Exists(roLocal)) File.SetAttributes(roLocal, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task High3_A1_Dokan_PendingSave_Static_Api_Immediate_Notify_And_NeedsReauth_Hold()
    {
        var drive = new FakePassthroughDrive();
        drive.AddFile(FakePassthroughDrive.CanonicalRootId, "memo.txt", "v0"u8.ToArray(), id: "memo1");
        var failUploads = true;
        drive.BeforeRequest = req =>
        {
            if (failUploads && req.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
                throw new HttpRequestException("Simulated offline drop");
            return Task.CompletedTask;
        };

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", changesFolderOverride: Path.Combine(_root, "changes-h3"));
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "PlainDriveH3", cts.Token, vaultId: "v-h3");

        var notifications = new List<(string Title, string Message)>();
        DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = (t, m) => notifications.Add((t, m));
        DokanUsbDriveProvider.OperationsForTesting.Value = new Dictionary<string, VaultDokanOperations> { ["v-h3"] = ops };
        try
        {
            var info = new TestDokanFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\memo.txt", DokanFileAccess.GenericWrite | DokanFileAccess.ReadAttributes, FileShare.Read, FileMode.Truncate, FileOptions.None, FileAttributes.Normal, info));
            var payload = "unsent-offline-edit"u8.ToArray();
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\memo.txt", payload, out var written, 0, info));
            Assert.Equal(payload.Length, written);
            ops.Cleanup("\\memo.txt", info);
            ops.CloseFile("\\memo.txt", info);

            // HIGH-3: immediate notification + static pending save inspection API
            Assert.Single(notifications);
            Assert.Equal(1, DokanUsbDriveProvider.PendingSaveCountFor("v-h3"));
            Assert.Equal(1, DokanUsbDriveProvider.TotalPendingSaveCount);

            // Owner A1: on NeedsReauth, TrayApplication.SuspendLostAccount MUST NOT hold/suspend a vault with pending RAM saves,
            // whereas explicit account Removed DOES hold it.
            var vault = new VaultProfile { Id = "v-h3", Name = "DriveH3", EncryptedFolder = "googledrive:root", AccountEmail = "a1@example.com", AccountSub = "sub-a1" };
            NativeUnlock.Forget(vault);
            try
            {
                var identity = new GoogleAccountIdentity("sub-a1", "a1@example.com");
                var key = new GoogleAccountKey("sub-a1");
                TrayApplication.SuspendLostAccount(
                    new GoogleAccountChange(key, identity.Email, GoogleAccountChangeKind.NeedsReauth, GoogleAccountState.NeedsReauth, identity),
                    [vault], []);
                Assert.False(NativeUnlock.IsAccountHeld(vault));

                TrayApplication.SuspendLostAccount(
                    new GoogleAccountChange(key, identity.Email, GoogleAccountChangeKind.Removed, GoogleAccountState.Removed, identity),
                    [vault], []);
                Assert.True(NativeUnlock.IsAccountHeld(vault));
            }
            finally { NativeUnlock.Forget(vault); }

            // Reconnect and flush via static API
            failUploads = false;
            await DokanUsbDriveProvider.FlushPendingSavesForAsync("v-h3");
            Assert.Equal(0, DokanUsbDriveProvider.PendingSaveCountFor("v-h3"));
            Assert.Equal("unsent-offline-edit"u8.ToArray(), drive.Nodes["memo1"].Content);
        }
        finally
        {
            DokanUsbDriveProvider.OperationsForTesting.Value = null;
            DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = null;
        }
    }

    [Fact]
    public async Task High4_Vim_RenameSave_Does_Not_Promote_Colliding_Sibling_In_Session_And_Fresh_Backend_Orders_Deterministically()
    {
        var drive = new FakePassthroughDrive();
        var t1 = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc);
        var fileA = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "foo.txt", "ORIGINAL-A"u8.ToArray(), createdUtc: t1, id: "idA00001");
        var fileB = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "foo.txt", "SIBLING-B-PROTECTED"u8.ToArray(), createdUtc: t2, id: "idB00002");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", changesFolderOverride: Path.Combine(_root, "changes-h4"));
        var initial = await backend.ListChildrenNowAsync("");
        Assert.Equal("foo.txt", Assert.Single(initial, e => e.ObjectId == fileA.Id).Path);
        Assert.Equal("foo (~idB00002).txt", Assert.Single(initial, e => e.ObjectId == fileB.Id).Path);

        // Step 1 (Vim backup): rename A ("foo.txt" -> "foo.txt~")
        Assert.True(await backend.MoveAsync("foo.txt", "foo.txt~"));

        // B MUST stay pinned as "foo (~idB00002).txt" and NOT promote into "foo.txt".
        var afterBackup = await backend.ListChildrenNowAsync("");
        Assert.Equal("foo.txt~", Assert.Single(afterBackup, e => e.ObjectId == fileA.Id).Path);
        Assert.Equal("foo (~idB00002).txt", Assert.Single(afterBackup, e => e.ObjectId == fileB.Id).Path);

        // Step 2 (Vim writes new "foo.txt"): creates brand-new file C, NEVER overwrites B!
        await backend.PutFileAsync("foo.txt", new MemoryStream("NEW-VIM-SAVE-C"u8.ToArray()));
        Assert.Equal("SIBLING-B-PROTECTED"u8.ToArray(), fileB.Content);
        var afterSave = await backend.ListChildrenNowAsync("");
        var savedC = Assert.Single(afterSave, e => e.Path == "foo.txt");
        Assert.NotEqual(fileB.Id, savedC.ObjectId);
        Assert.Equal("NEW-VIM-SAVE-C"u8.ToArray(), drive.Nodes[savedC.ObjectId!].Content);

        // Fresh backend without C deterministically orders remaining B to clean "foo.txt".
        drive.Nodes[savedC.ObjectId!].Trashed = true;
        await using var fresh = new PassthroughDriveBackend(drive.CreateApi(), "root", changesFolderOverride: Path.Combine(_root, "changes-h4-fresh"));
        var freshList = await fresh.ListChildrenNowAsync("");
        Assert.Equal("foo.txt", Assert.Single(freshList, e => e.ObjectId == fileB.Id).Path);
    }

    [Fact]
    public async Task High5_PostUpload_Md5_Mismatch_Fails_And_TransferQueue_MoveUpload_Preserves_Local_Source()
    {
        var drive = new FakePassthroughDrive();
        drive.CorruptUploadedMd5 = true;

        var localDir = Directory.CreateDirectory(Path.Combine(_root, "high5-local")).FullName;
        var sourceFile = Path.Combine(localDir, "important.bin");
        File.WriteAllBytes(sourceFile, "PRECIOUS-LOCAL-DATA"u8.ToArray());

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", changesFolderOverride: Path.Combine(_root, "changes-h5"));
        await using var fs = new PassthroughVaultFileSystem("drive-h5", "My Drive", backend, ownsBackend: false);

        TransferState finalState = TransferState.Waiting;
        WindowPagesTests.OnSta(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            var queue = new TransferQueue(dispatcher);
            var source = new LocalTransferSource(sourceFile);
            var job = queue.Upload(fs, [source], "", ExistingFilePolicy.Overwrite, null, deleteSources: true);
            var frame = new System.Windows.Threading.DispatcherFrame();
            _ = job.Finished.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            finalState = job.State;
        });

        // Post-upload MD5 mismatch MUST fail upload and leave local cut source intact!
        Assert.Equal(TransferState.Failed, finalState);
        Assert.True(File.Exists(sourceFile));
        Assert.Equal("PRECIOUS-LOCAL-DATA"u8.ToArray(), File.ReadAllBytes(sourceFile));
    }

    [Fact]
    public async Task OwnerA2_GoogleDocs_Url_Shortcut_Protected_Across_Backend_Dokan_And_CloudFiles()
    {
        var drive = new FakePassthroughDrive();
        var doc = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "Roadmap", [], id: "doc_a2_01",
            mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/doc_a2_01/edit");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", showGoogleDocsShortcuts: () => true,
            changesFolderOverride: Path.Combine(_root, "changes-a2"));
        var items = await backend.ListChildrenNowAsync("");
        var docEntry = Assert.Single(items, e => e.ObjectId == doc.Id);
        Assert.Equal("Roadmap.url", docEntry.Path);

        // 1) PassthroughDriveBackend.DeleteAsync & DeleteVersionAsync throw UnauthorizedAccessException
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.DeleteAsync("Roadmap.url"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.DeleteVersionAsync("Roadmap.url", docEntry.Revision!));
        Assert.False(doc.Trashed);

        // 2) DokanUsbDriveProvider DeleteFile returns AccessDenied
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "A2Dokan", cts.Token);
        var delInfo = new TestDokanFileInfo();
        Assert.Equal(DokanResult.AccessDenied, ops.DeleteFile("\\Roadmap.url", delInfo));
        Assert.False(doc.Trashed);

        // 3) CloudFilesProvider DeleteDecisionAsync returns STATUS_ACCESS_DENIED (0xC0000022)
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "a2-sync")).FullName;
        var localUrl = Path.Combine(syncRoot, "Roadmap.url");
        File.WriteAllText(localUrl, "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/doc_a2_01/edit\r\n");
        using var provider = new CloudFilesProvider(syncRoot, backend)
        {
            VaultId = "v-a2",
            BaselineFile = Path.Combine(_root, "a2.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };
        provider.SyncState.SetBaseline("Roadmap.url", new SyncBaseline("v-a2", doc.Id, docEntry.Revision!, null, docEntry.PlaintextSize, null), flushNow: true);
        Assert.Equal(0xC0000022u, (uint)await provider.DeleteDecisionAsync(localUrl, undelete: false, isDirectoryFromCallback: false));
        Assert.False(doc.Trashed);
    }

    /// <summary>
    /// Opus A2: When replacing a file that has a duplicate-named sibling (forcing content upload onto <c>liveDst.Id</c>
    /// before trashing <c>liveSrc.Id</c>), a corrupted/mismatched upload receipt (MD5 or size mismatch) must abort with
    /// <see cref="IOException"/> BEFORE trashing the original source file.
    /// </summary>
    [Fact]
    public async Task OpusA2_DuplicateSiblingReplace_AbortsBeforeTrashingSourceWhenUploadReceiptCorrupt()
    {
        var drive = new FakePassthroughDrive();
        var dst1 = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "old-version-1"u8.ToArray(), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), id: "f-dst-1");
        _ = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "sibling-dup-2"u8.ToArray(), new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), id: "f-dst-2");
        var src = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "draft.tmp", "new-precious-payload"u8.ToArray(), new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc), id: "f-src-1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
        var entries = await backend.ListChildrenAsync("");
        var dstEntry = Assert.Single(entries, e => e.ObjectId == dst1.Id);
        Assert.Contains(entries, e => e.ObjectId == src.Id);

        var corruptUploads = true;
        drive.BeforeRequest = req =>
        {
            drive.CorruptUploadedMd5 = corruptUploads && req.RequestUri!.AbsolutePath.Contains("/upload/", StringComparison.Ordinal);
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<IOException>(() =>
            backend.ReplaceAsync("draft.tmp", dstEntry.Path, dstEntry.Revision!));

        // Original source file MUST remain untrashed when upload receipt verification fails!
        Assert.False(src.Trashed);
        Assert.DoesNotContain(src.Id, drive.TrashedIds);

        // Once receipt is valid, replacement succeeds and trashes source cleanly.
        corruptUploads = false;
        drive.CorruptUploadedMd5 = false;
        var refreshedDst = await backend.CurrentFileAsync(dstEntry.Path);
        Assert.NotNull(refreshedDst);
        var ok = await backend.ReplaceAsync("draft.tmp", refreshedDst!.Path, refreshedDst.Revision!);
        Assert.True(ok);
        Assert.True(src.Trashed);
        Assert.Equal("new-precious-payload", Encoding.UTF8.GetString(dst1.Content));
    }

    [Fact]
    public async Task DeepAudit_Passthrough_DuplicateReplace_PreservesConcurrentlyUpdatedSource_And_LostMkdirDoesNotTrashPreExistingFolder()
    {
        // 1) Duplicate-sibling ReplaceAsync must NOT trash liveSrc if liveSrc was updated concurrently during upload.
        var drive = new FakePassthroughDrive();
        var dst1 = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "old-v1"u8.ToArray(), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), id: "f-dst-1");
        _ = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "dup-v2"u8.ToArray(), new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), id: "f-dst-2");
        var src = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "draft.tmp", "v1-payload"u8.ToArray(), new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc), id: "f-src-1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
        var entries = await backend.ListChildrenNowAsync("");
        var dstEntry = Assert.Single(entries, e => e.ObjectId == dst1.Id);

        var mutatedSourceDuringUpload = false;
        drive.BeforeRequest = req =>
        {
            if (!mutatedSourceDuringUpload && req.RequestUri!.AbsolutePath.Contains("/upload/", StringComparison.Ordinal))
            {
                mutatedSourceDuringUpload = true;
                src.Content = "v2-concurrent-edit"u8.ToArray();
                src.Version++;
            }
            return Task.CompletedTask;
        };

        var ok = await backend.ReplaceAsync("draft.tmp", dstEntry.Path, dstEntry.Revision!);
        Assert.True(ok);
        Assert.Equal("v1-payload", Encoding.UTF8.GetString(dst1.Content));
        Assert.False(src.Trashed);
        Assert.DoesNotContain(src.Id, drive.TrashedIds);
        Assert.Equal("v2-concurrent-edit", Encoding.UTF8.GetString(src.Content));

        // 2) CreateFolderAsync with preExistingIds never adopts a pre-existing same-name folder on lost response,
        // and CopyAsync cleanup never trashes a pre-existing folder.
        var drive2 = new FakePassthroughDrive();
        var preExisting = drive2.AddFolder(FakePassthroughDrive.CanonicalRootId, "TargetDir", id: "pre-existing-dir");
        var api2 = drive2.CreateApi();
        var droppedFirstPost = false;
        drive2.BeforeRequest = req =>
        {
            if (!droppedFirstPost && req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                droppedFirstPost = true;
                throw new HttpRequestException("simulated lost mkdir response before creation");
            }
            return Task.CompletedTask;
        };
        var preIds = new HashSet<string>(StringComparer.Ordinal) { preExisting.Id };
        var created = await api2.CreateFolderAsync(FakePassthroughDrive.CanonicalRootId, "TargetDir", CancellationToken.None, preIds);
        Assert.NotEqual(preExisting.Id, created.Id);
        Assert.False(preExisting.Trashed);
    }

    [Fact]
    public void DeepAudit_SafeLaunchTarget_And_SisterSecretRotation_Invariants()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "safe-launch")).FullName;
        var evilUserInfoUrl = Path.Combine(dir, "phish.url");
        File.WriteAllText(evilUserInfoUrl, "[InternetShortcut]\r\nURL=https://drive.google.com@evil.example/steal\r\n");
        var dupUrl = Path.Combine(dir, "dup.url");
        File.WriteAllText(dupUrl, "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/1\r\nURL=https://evil.example/\r\n");
        var goodDocUrl = Path.Combine(dir, "Spec.url");
        File.WriteAllText(goodDocUrl, "[InternetShortcut]\r\nURL=https://docs.google.com/document/d/abc123/edit\r\n");

        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget(evilUserInfoUrl, out _));
        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget(dupUrl, out _));
        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget(goodDocUrl + "::$DATA", out _));
        Assert.False(SystemPrograms.TryResolveSafeLaunchTarget(Path.Combine(dir, "normal.txt:ads"), out _));
        Assert.True(SystemPrograms.TryResolveSafeLaunchTarget(goodDocUrl, out var resolved));
        Assert.Equal("https://docs.google.com/document/d/abc123/edit", resolved);

        // TrayFlyoutWindow opens valid https:// Google Docs .url directly via browser target, and falls back to /select, for unsafe .url.
        var validStart = TrayFlyoutWindow.ResolveOpenOnPcStartInfo(goodDocUrl, select: false);
        Assert.NotNull(validStart);
        Assert.Equal("https://docs.google.com/document/d/abc123/edit", validStart!.FileName);
        var unsafeStart = TrayFlyoutWindow.ResolveOpenOnPcStartInfo(evilUserInfoUrl, select: false);
        Assert.NotNull(unsafeStart);
        Assert.Equal(SystemPrograms.ExplorerPath, unsafeStart!.FileName);

        // GoogleAuth.TryFindSisterClient detects OAuth client_secret rotation even when client_id is unchanged.
        var prevClient = GoogleAuth.ClientFileForTesting.Value;
        var prevSister = GoogleAuth.SisterClientCandidatesForTesting.Value;
        try
        {
            var ownFile = Path.Combine(dir, "own-client.json");
            var sisterFile = Path.Combine(dir, "sister-client.json");
            File.WriteAllText(ownFile, """{"installed":{"client_id":"cid-1.apps.googleusercontent.com","client_secret":"secret-v1","project_id":"proj-1"}}""");
            File.WriteAllText(sisterFile, """{"installed":{"client_id":"cid-1.apps.googleusercontent.com","client_secret":"secret-v1","project_id":"proj-1"}}""");
            GoogleAuth.ClientFileForTesting.Value = ownFile;
            GoogleAuth.SisterClientCandidatesForTesting.Value = [sisterFile];
            Assert.Null(GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true));

            File.WriteAllText(sisterFile, """{"installed":{"client_id":"cid-1.apps.googleusercontent.com","client_secret":"secret-v2-rotated","project_id":"proj-1"}}""");
            var rotated = GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true);
            Assert.NotNull(rotated);
            Assert.Equal("secret-v2-rotated", rotated!.Secret);
        }
        finally
        {
            GoogleAuth.ClientFileForTesting.Value = prevClient;
            GoogleAuth.SisterClientCandidatesForTesting.Value = prevSister;
        }
    }

    [Fact]
    public async Task DeepAudit_C1_NullBaselineDelete_FolderTypeFlip_LiveParentDelete_And_ReplaceRace_Invariants()
    {
        // 1) C-1 #3: Null baseline + unindexed remote file B MUST NOT self-match via CurrentFileAsync writing Index.Entries.
        {
            var drive = new FakePassthroughDrive();
            var remoteB = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "target.txt", "remote-B-precious"u8.ToArray(), id: "file-B");
            var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "c1-3-root")).FullName;
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            using var provider = new CloudFilesProvider(syncRoot, backend)
            {
                VaultId = "v-c1-3",
                BaselineFile = Path.Combine(_root, "c1-3.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };
            // Seed an unrelated baseline so SyncState is loaded (Known), while "target.txt" has null baseline and is NOT in backend.Index.Entries.
            provider.SyncState.SetBaseline("other.txt", new SyncBaseline("v-c1-3", "id-other", "rev-other", null, 1, null), flushNow: true);
            Assert.False(backend.Index.Entries.ContainsKey("target.txt"));

            Assert.False(await provider.DeleteFromVaultAsync("target.txt", isDirectory: false));
            Assert.False(remoteB.Trashed);
            Assert.DoesNotContain(remoteB.Id, drive.TrashedIds);
        }

        // 2) C-1 #4: Folder move-out / DeleteDirectoryFromSyncRootAsync MUST NEVER trash a regular file when remote type flipped.
        {
            var drive = new FakePassthroughDrive();
            var flippedFile = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "MovedFolder", "replaced-with-file"u8.ToArray(), id: "file-flipped");
            var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "c1-4-root")).FullName;
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            using var provider = new CloudFilesProvider(syncRoot, backend)
            {
                VaultId = "v-c1-4",
                BaselineFile = Path.Combine(_root, "c1-4.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };
            provider.SyncState.SetBaseline("seed.txt", new SyncBaseline("v-c1-4", "seed-id", "seed-rev", null, 1, null), flushNow: true);

            Assert.False(await backend.DeleteDirectoryFromSyncRootAsync("MovedFolder"));
            Assert.False(flippedFile.Trashed);

            await provider.CompleteOutOfRootRenameAsync(
                Path.Combine(syncRoot, "MovedFolder"),
                Path.Combine(_root, "outside", "MovedFolder"),
                isDirectory: true);
            Assert.False(flippedFile.Trashed);
            Assert.DoesNotContain(flippedFile.Id, drive.TrashedIds);
        }

        // 3) C-1 #5: DeleteVersionAsync normal branch MUST verify live ParentId so a file moved between LIST and GET is never trashed.
        {
            var drive = new FakePassthroughDrive();
            var dirA = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "DirA", id: "dir-A");
            var dirB = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "DirB", id: "dir-B");
            var doc = drive.AddFile(dirA.Id, "doc.txt", "same-bytes"u8.ToArray(), id: "file-doc");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            var entriesA = await backend.ListChildrenNowAsync("DirA");
            var docEntry = Assert.Single(entriesA, e => e.ObjectId == doc.Id);

            var movedBetweenListAndGet = false;
            drive.BeforeRequest = req =>
            {
                if (!movedBetweenListAndGet
                    && req.Method == HttpMethod.Get
                    && req.RequestUri!.AbsolutePath.EndsWith($"/files/{doc.Id}", StringComparison.Ordinal))
                {
                    movedBetweenListAndGet = true;
                    doc.Parent = dirB.Id; // Moved to DirB with identical content & version token!
                }
                return Task.CompletedTask;
            };

            Assert.False(await backend.DeleteVersionAsync("DirA/doc.txt", docEntry.Revision!));
            Assert.True(movedBetweenListAndGet);
            Assert.False(doc.Trashed);
            Assert.Equal(dirB.Id, doc.Parent);
            Assert.DoesNotContain(doc.Id, drive.TrashedIds);
        }

        // 4) C-1 #6 & #7: ReplaceAsync rejects folder source, and never trashes a concurrently moved/updated destination (normal & duplicate branches).
        {
            // (4a) Source is a folder -> rejected without trashing destination file.
            var drive = new FakePassthroughDrive();
            _ = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "SrcFolder", id: "src-folder");
            var dstFile = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "dst.txt", "dst-data"u8.ToArray(), id: "dst-file");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            var rootEntries = await backend.ListChildrenNowAsync("");
            var dstEntry = Assert.Single(rootEntries, e => e.ObjectId == dstFile.Id);

            Assert.False(await backend.ReplaceAsync("SrcFolder", "dst.txt", dstEntry.Revision!));
            Assert.False(dstFile.Trashed);
        }

        {
            // (4b) Normal (no duplicate sibling) replace: destination moved to OtherDir during UpdateAsync -> MUST NOT trash moved destination!
            var drive = new FakePassthroughDrive();
            var otherDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "OtherDir", id: "other-dir");
            var src = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "draft.tmp", "new-content"u8.ToArray(), id: "src-normal");
            var dst = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "old-content"u8.ToArray(), id: "dst-normal");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            var rootEntries = await backend.ListChildrenNowAsync("");
            var dstEntry = Assert.Single(rootEntries, e => e.ObjectId == dst.Id);

            var movedDuringUpdate = false;
            drive.AfterRequest = (req, _) =>
            {
                if (!movedDuringUpdate
                    && req.Method == HttpMethod.Patch
                    && req.RequestUri!.AbsolutePath.EndsWith($"/files/{src.Id}", StringComparison.Ordinal))
                {
                    movedDuringUpdate = true;
                    dst.Parent = otherDir.Id;
                }
                return Task.CompletedTask;
            };

            Assert.False(await backend.ReplaceAsync("draft.tmp", "report.txt", dstEntry.Revision!));
            Assert.True(movedDuringUpdate);
            Assert.False(dst.Trashed);
            Assert.Equal(otherDir.Id, dst.Parent);
            Assert.DoesNotContain(dst.Id, drive.TrashedIds);
        }

        {
            // (4c) Duplicate-sibling replace: destination moved to OtherDir before final chunk check -> MUST abort without overwriting!
            var drive = new FakePassthroughDrive();
            var otherDir = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "OtherDir", id: "other-dir-dup");
            var dst1 = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "dup.txt", "orig-v1"u8.ToArray(), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), id: "dup-dst-1");
            _ = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "dup.txt", "orig-v2"u8.ToArray(), new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), id: "dup-dst-2");
            var src = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "src.tmp", "replacement-bytes"u8.ToArray(), new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc), id: "dup-src-1");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            var rootEntries = await backend.ListChildrenNowAsync("");
            var dst1Entry = Assert.Single(rootEntries, e => e.ObjectId == dst1.Id);

            var movedBeforeUpload = false;
            drive.BeforeRequest = req =>
            {
                if (!movedBeforeUpload && req.RequestUri!.Query.Contains("alt=media", StringComparison.Ordinal))
                {
                    movedBeforeUpload = true;
                    dst1.Parent = otherDir.Id;
                }
                return Task.CompletedTask;
            };

            Assert.False(await backend.ReplaceAsync("src.tmp", dst1Entry.Path, dst1Entry.Revision!));
            Assert.True(movedBeforeUpload);
            Assert.False(dst1.Trashed);
            Assert.False(src.Trashed);
            Assert.Equal("orig-v1", Encoding.UTF8.GetString(dst1.Content));
        }
    }

    [Fact]
    public async Task AuditRemediation_High1_High2_High4_NullBaselineUrl_FolderMoveOutToctou_And_FolderCopy503Rollback()
    {
        // 1) HIGH-1: Ordinary .url file on Drive with null SyncState baseline MUST NOT be trashed even though
        //    IsProtectedDocShortcutAsync("target.url") populates backend.Index.Entries before the baseline check.
        {
            var drive = new FakePassthroughDrive();
            var urlFile = drive.AddFile(
                FakePassthroughDrive.CanonicalRootId,
                "target.url",
                "[InternetShortcut]\r\nURL=https://example.com\r\n"u8.ToArray(),
                id: "ordinary-url-file",
                mimeType: "text/plain");
            var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "high1-url-root")).FullName;
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            using var provider = new CloudFilesProvider(syncRoot, backend)
            {
                VaultId = "v-high1-url",
                BaselineFile = Path.Combine(_root, "high1-url.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };
            provider.SyncState.SetBaseline("other.txt", new SyncBaseline("v-high1-url", "id-other", "rev-other", null, 1, null), flushNow: true);

            // Cold listing: IsProtectedDocShortcutAsync("target.url") runs first and populates Index.Entries.
            Assert.False(await provider.DeleteFromVaultAsync("target.url", isDirectory: false));
            Assert.False(urlFile.Trashed);
            Assert.DoesNotContain(urlFile.Id, drive.TrashedIds);

            // Warm listing: Index.Entries already contains target.url -> STILL must refuse without SyncState baseline.
            _ = await backend.ListChildrenNowAsync("");
            Assert.True(backend.Index.Entries.ContainsKey("target.url"));
            Assert.False(await provider.DeleteFromVaultAsync("target.url", isDirectory: false));
            Assert.False(urlFile.Trashed);
            Assert.DoesNotContain(urlFile.Id, drive.TrashedIds);
        }

        // 2) HIGH-2: Folder move-out TOCTOU: ordinary file injected into subfolder right during out-of-root move completion
        //    MUST survive along with its containing subfolder & parent, AND DeleteDirectoryFromSyncRootAsync must refuse non-empty folders.
        {
            var drive = new FakePassthroughDrive();
            var topFolder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "MovedTree", id: "tree-top");
            var subFolder = drive.AddFolder(topFolder.Id, "Sub", id: "tree-sub");
            var syncedFile = drive.AddFile(subFolder.Id, "known.txt", "known-bytes"u8.ToArray(), id: "tree-known");
            var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "high2-tree-root")).FullName;
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            using var provider = new CloudFilesProvider(syncRoot, backend)
            {
                VaultId = "v-high2-tree",
                BaselineFile = Path.Combine(_root, "high2-tree.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };

            // Direct DeleteDirectoryFromSyncRootAsync on a folder containing an ordinary file MUST refuse.
            Assert.False(await backend.DeleteDirectoryFromSyncRootAsync("MovedTree/Sub"));
            Assert.False(subFolder.Trashed);
            Assert.False(syncedFile.Trashed);

            var subEntries = await backend.ListChildrenNowAsync("MovedTree/Sub");
            var knownEntry = Assert.Single(subEntries, e => e.ObjectId == syncedFile.Id);
            provider.SyncState.SetBaseline("MovedTree/Sub/known.txt", new SyncBaseline("v-high2-tree", syncedFile.Id, knownEntry.Revision!, null, syncedFile.Content.Length, null), flushNow: true);

            FakePassthroughDrive.Node? injectedFile = null;
            drive.AfterRequest = (req, _) =>
            {
                if (injectedFile is null
                    && req.Method == HttpMethod.Patch
                    && req.RequestUri!.AbsolutePath.EndsWith($"/files/{syncedFile.Id}", StringComparison.Ordinal))
                {
                    injectedFile = drive.AddFile(subFolder.Id, "arrived-mid-move.txt", "precious-unseen"u8.ToArray(), id: "tree-unseen");
                }
                return Task.CompletedTask;
            };

            await provider.CompleteOutOfRootRenameAsync(
                Path.Combine(syncRoot, "MovedTree"),
                Path.Combine(_root, "outside", "MovedTree"),
                isDirectory: true);

            Assert.NotNull(injectedFile);
            Assert.False(injectedFile!.Trashed);
            Assert.False(subFolder.Trashed);
            Assert.False(topFolder.Trashed);
            Assert.DoesNotContain(injectedFile.Id, drive.TrashedIds);
            Assert.DoesNotContain(subFolder.Id, drive.TrashedIds);
            Assert.DoesNotContain(topFolder.Id, drive.TrashedIds);
        }

        // 3) HIGH-4: Folder copy rollback MUST NOT trash a third-party folder adopted via retry name-lookup after 503.
        {
            var drive = new FakePassthroughDrive();
            var srcFolder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "SrcFolder", id: "copy-src");
            var srcChild = drive.AddFile(srcFolder.Id, "big.bin", "payload"u8.ToArray(), id: "copy-src-child");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);

            FakePassthroughDrive.Node? thirdPartyFolder = null;
            var failedPostOnce = false;
            drive.CustomResponse = req =>
            {
                if (!failedPostOnce
                    && req.Method == HttpMethod.Post
                    && req.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
                {
                    failedPostOnce = true;
                    // Simulate another client creating a same-named folder during retry backoff after HTTP 503.
                    thirdPartyFolder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "DestFolder", id: "third-party-dest");
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
                }
                return null;
            };
            drive.CopyErrorDetailForId = id => id == srcChild.Id ? (HttpStatusCode.Forbidden, "storageQuotaExceeded") : null;

            await Assert.ThrowsAsync<DriveLimitException>(() => backend.CopyAsync("SrcFolder", "DestFolder"));
            Assert.True(failedPostOnce);
            Assert.NotNull(thirdPartyFolder);
            Assert.False(thirdPartyFolder!.Trashed);
            Assert.DoesNotContain(thirdPartyFolder.Id, drive.TrashedIds);

            // Positive control: when POST /files succeeds directly (CreatedDirectly == true) and child copy fails,
            // rollback DOES trash the directly-created copy folder.
            drive.CustomResponse = null;
            await Assert.ThrowsAsync<DriveLimitException>(() => backend.CopyAsync("SrcFolder", "DirectDestFolder"));
            var directDest = Assert.Single(drive.Nodes.Values, n => n.Name == "DirectDestFolder");
            Assert.True(directDest.Trashed);
            Assert.Contains(directDest.Id, drive.TrashedIds);
        }

        // 4) HIGH-3 & MED-1 on real PassthroughDriveBackend: DirectoryObjectIdAsync, version-bound MoveAsync/ReplaceAsync,
        //    and object-id-bound DeleteEmptyDirectoryAsync reject swapped/mutated remote sources.
        {
            var drive = new FakePassthroughDrive();
            var draftA = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "draft.tmp", "draft-A"u8.ToArray(), id: "pt-draft-A");
            var report = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "report-orig"u8.ToArray(), id: "pt-report");
            var f1 = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "F1", id: "pt-f1");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            var rootEntries = await backend.ListChildrenNowAsync("");
            var draftEntry = Assert.Single(rootEntries, e => e.ObjectId == draftA.Id);
            var reportEntry = Assert.Single(rootEntries, e => e.ObjectId == report.Id);
            Assert.Equal(f1.Id, await backend.DirectoryObjectIdAsync("F1"));

            // Mutate draft.tmp in-place (same ID, new revision): version-bound MoveAsync & ReplaceAsync MUST reject!
            drive.OverwriteRemote(draftA.Id, "draft-A-modified-remotely"u8.ToArray());
            IVaultBackend vaultBackend = backend;
            Assert.False(await vaultBackend.MoveAsync("draft.tmp", "draft-renamed.tmp", draftEntry.ObjectId, draftEntry.Revision));
            Assert.False(await vaultBackend.ReplaceAsync("draft.tmp", "report.txt", reportEntry.Revision!, draftEntry.ObjectId, draftEntry.Revision));
            Assert.Equal("report-orig", Encoding.UTF8.GetString(report.Content));
            Assert.False(report.Trashed);

            // Replace F1 with F2: object-id-bound DeleteEmptyDirectoryAsync MUST NOT trash F2!
            f1.Trashed = true;
            var f2 = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "F1", id: "pt-f2");
            Assert.False(await backend.DeleteEmptyDirectoryAsync("F1", f1.Id));
            Assert.False(f2.Trashed);
            Assert.Equal(f2.Id, await backend.DirectoryObjectIdAsync("F1"));
        }
    }

    [Fact]
    public async Task V1_1_12_CE01_through_CE06_and_rescue_invariants_hold()
    {
        // CE01: Bijective ToWindowsName stays exact, while ResolveDirectoryItems routes single >255-char items
        // (e.g. 43x U+0080 -> 258 encoded chars) into pinned <=255-char (~id) alias path.
        var ce01Raw = new string('\u0080', 43);
        var ce01Encoded = DriveNameCodec.ToWindowsName(ce01Raw);
        Assert.Equal(258, ce01Encoded.Length);
        Assert.Equal(ce01Raw, DriveNameCodec.ToDriveName(ce01Encoded));
        Assert.False(DriveNameCodec.IsSafeName(ce01Encoded));
        Assert.False(CloudFilesProvider.IsShowableName(ce01Encoded));

        var ce01Item = new DriveItem("ce01-item-id-99", ce01Raw, false, 10, DateTime.UtcNow, "root", Md5Checksum: "abc");
        var ce01Resolved = Assert.Single(DriveNameCodec.ResolveDirectoryItems([ce01Item], showGoogleDocsShortcuts: true));
        Assert.True(ce01Resolved.IsDisambiguated);
        Assert.InRange(ce01Resolved.WindowsName.Length, 1, DriveNameCodec.MaxWindowsNameLength);
        Assert.True(DriveNameCodec.IsSafeName(ce01Resolved.WindowsName));
        Assert.True(CloudFilesProvider.IsShowableName(ce01Resolved.WindowsName));

        // CE02: Two duplicate 255-char items (including surrogate-pair emojis) produce 2 distinct <=255-char safe names with no split surrogates.
        var emojiBase = string.Concat(Enumerable.Repeat("😀", 125)) + "a.txt"; // 255 UTF-16 code units
        Assert.Equal(255, emojiBase.Length);
        var dup1 = new DriveItem("dup-id-11111111", emojiBase, false, 5, DateTime.UtcNow, "root", CreatedUtc: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var dup2 = new DriveItem("dup-id-22222222", emojiBase, false, 5, DateTime.UtcNow, "root", CreatedUtc: new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var ce02Resolved = DriveNameCodec.ResolveDirectoryItems([dup1, dup2], showGoogleDocsShortcuts: true);
        Assert.Equal(2, ce02Resolved.Count);
        Assert.Equal(2, ce02Resolved.Select(r => r.WindowsName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var child in ce02Resolved)
        {
            Assert.InRange(child.WindowsName.Length, 1, DriveNameCodec.MaxWindowsNameLength);
            Assert.True(DriveNameCodec.IsSafeName(child.WindowsName));
            Assert.True(Rune.TryGetRuneAt(child.WindowsName, 0, out _));
            Assert.Equal(child.WindowsName, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(child.WindowsName)));
        }

        // CE03: ConflictNames.Free, AppendSuffixBeforeExtension, TransferQueue.UniqueName, FreeLocalName clamp to <=255 on scalar boundaries.
        var conflict = ConflictNames.Free(emojiBase, " (このPCで変更 2026-12-30 0102)", _ => false);
        Assert.InRange(conflict.Length, 1, DriveNameCodec.MaxWindowsNameLength);
        Assert.True(DriveNameCodec.IsSafeName(conflict));
        Assert.Equal(conflict, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(conflict)));
        var unique = TransferQueue.UniqueName(emojiBase, isDirectory: false, taken: n => string.Equals(n, emojiBase, StringComparison.OrdinalIgnoreCase));
        Assert.InRange(unique.Length, 1, DriveNameCodec.MaxWindowsNameLength);
        Assert.True(DriveNameCodec.IsSafeName(unique));
        var freeLocal = Path.GetFileName(TransferQueue.FreeLocalName(_root, emojiBase, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(_root, emojiBase) }));
        Assert.InRange(freeLocal.Length, 1, DriveNameCodec.MaxWindowsNameLength);
        Assert.True(DriveNameCodec.IsSafeName(freeLocal));

        // CE04: DeleteVersionAsync aborts retry after HTTP 429 when Device B updates v1 -> v2 during retry backoff.
        {
            var drive = new FakePassthroughDrive();
            var target = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "shared.txt", "v1"u8.ToArray(), id: "ce04-file");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            var listed = Assert.Single(await backend.ListChildrenNowAsync(""));
            var patchAttempts = 0;
            drive.CustomResponse = req =>
            {
                if (req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath.EndsWith($"/files/{target.Id}", StringComparison.Ordinal))
                {
                    patchAttempts++;
                    if (patchAttempts == 1)
                    {
                        drive.OverwriteRemote(target.Id, "v2-from-device-B"u8.ToArray());
                        return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                        {
                            Content = new StringContent("""{"error":{"message":"rate","errors":[{"reason":"rateLimitExceeded"}]}}""", Encoding.UTF8, "application/json")
                        };
                    }
                }
                return null;
            };

            Assert.False(await backend.DeleteVersionAsync("shared.txt", listed.Revision!));
            Assert.Equal(1, patchAttempts);
            Assert.False(target.Trashed);
            Assert.Equal("v2-from-device-B", Encoding.UTF8.GetString(target.Content));
        }

        // CE05: Three-valued ':?' / '?' unreadable version tokens fail closed on LocalVaultStorage.
        {
            var storageDir = Path.Combine(_root, "ce05-storage");
            Directory.CreateDirectory(storageDir);
            using var storage = new LocalVaultStorage(storageDir);
            storage.WriteAllBytes("secret.bin", "payload"u8.ToArray());
            var entry = storage.Find("secret.bin");
            Assert.NotNull(entry);
            var unreadableVersion = $"{entry!.ObjectId}:7:123:?";
            await Assert.ThrowsAsync<StorageFileChangedException>(() => storage.OpenReadSessionAsync("secret.bin", unreadableVersion, CancellationToken.None));
            await Assert.ThrowsAsync<StorageFileChangedException>(() => storage.OpenReadSessionAsync("secret.bin", "?", CancellationToken.None));
            var delResult = await storage.MutateAsync(new StorageTarget("secret.bin", entry.ObjectId, entry.ParentId, "secret.bin", unreadableVersion), new StorageMutation.Delete(), CancellationToken.None);
            Assert.Equal(MutationOutcome.Conflict, delResult.Outcome);
            Assert.True(storage.FileExists("secret.bin"));
        }

        // CE06: ReplaceAsync rolls back src back to a.txt and NEVER trashes dst when dst changes concurrently after UpdateAsync(src).
        {
            var drive = new FakePassthroughDrive();
            var srcNode = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "a.txt", "v1-src"u8.ToArray(), id: "ce06-src");
            var dstNode = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "b.txt", "v1-dst"u8.ToArray(), id: "ce06-dst");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            var entries = await backend.ListChildrenNowAsync("");
            var dstEntry = Assert.Single(entries, e => e.ObjectId == dstNode.Id);

            var mutatedDst = false;
            drive.AfterRequest = (req, _) =>
            {
                if (!mutatedDst && req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath.EndsWith($"/files/{srcNode.Id}", StringComparison.Ordinal))
                {
                    mutatedDst = true;
                    drive.OverwriteRemote(dstNode.Id, "v2-dst-concurrent"u8.ToArray());
                }
                return Task.CompletedTask;
            };

            Assert.False(await backend.ReplaceAsync("a.txt", "b.txt", dstEntry.Revision!));
            Assert.True(mutatedDst);
            Assert.False(srcNode.Trashed);
            Assert.Equal("a.txt", srcNode.Name);
            Assert.False(dstNode.Trashed);
            Assert.Equal("b.txt", dstNode.Name);
            Assert.Equal("v2-dst-concurrent", Encoding.UTF8.GetString(dstNode.Content));
        }

        // Collaborator in-folder rename protection + Empty-folder post-trash untrash rescue + Post-upload predecessor revision rescue.
        {
            var drive = new FakePassthroughDrive();
            var collabFile = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "draft.txt", "orig"u8.ToArray(), id: "collab-1");
            var emptyFolder = drive.AddFolder(FakePassthroughDrive.CanonicalRootId, "RaceEmpty", id: "race-empty");
            var revFile = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "doc.txt", "v1"u8.ToArray(), id: "rev-1");
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
            var initial = await backend.ListChildrenNowAsync("");
            var collabEntry = Assert.Single(initial, e => e.ObjectId == collabFile.Id);
            var revEntry = Assert.Single(initial, e => e.ObjectId == revFile.Id);

            // Collaborator renames draft.txt -> FINAL_SPEC.txt in same folder: PutVersionAsync & DeleteVersionAsync reject!
            collabFile.Name = "FINAL_SPEC.txt";
            await Assert.ThrowsAsync<StorageConflictException>(() => backend.PutVersionAsync("draft.txt", new MemoryStream("stale-write"u8.ToArray()), collabEntry));
            Assert.False(await backend.DeleteVersionAsync("draft.txt", collabEntry.Revision!));
            Assert.False(collabFile.Trashed);
            Assert.Equal("orig", Encoding.UTF8.GetString(collabFile.Content));

            // Empty-folder post-trash untrash rescue: concurrent device adds a child during TrashAsync -> folder is untrashed and returns false!
            var addedMidTrash = false;
            drive.AfterRequest = (req, _) =>
            {
                if (!addedMidTrash && req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath.EndsWith($"/files/{emptyFolder.Id}", StringComparison.Ordinal))
                {
                    addedMidTrash = true;
                    drive.AddFile(emptyFolder.Id, "late-child.txt", "precious"u8.ToArray(), id: "late-1");
                }
                return Task.CompletedTask;
            };
            Assert.False(await backend.DeleteEmptyDirectoryAsync("RaceEmpty", emptyFolder.Id));
            Assert.True(addedMidTrash);
            Assert.False(emptyFolder.Trashed);

            // Post-upload concurrent overwrite rescue via revisions.list: collaborator writes v2 in the upload race window -> rescued as conflict copy!
            var injectedIntervening = false;
            drive.AfterRequest = null;
            drive.BeforeRequest = req =>
            {
                if (!injectedIntervening && req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath.Contains($"/upload/drive/v3/files/{revFile.Id}", StringComparison.Ordinal))
                {
                    injectedIntervening = true;
                    drive.OverwriteRemote(revFile.Id, "v2-collaborator"u8.ToArray());
                }
                return Task.CompletedTask;
            };
            await backend.PutFileAsync("doc.txt", new MemoryStream("v3-local"u8.ToArray()));
            Assert.True(injectedIntervening);
            var afterRescue = await backend.ListChildrenNowAsync("");
            Assert.Contains(afterRescue, e => e.Path != "doc.txt" && e.Path.StartsWith("doc (", StringComparison.Ordinal) && e.Path.EndsWith(".txt", StringComparison.Ordinal));
            var rescuedNode = Assert.Single(drive.Nodes.Values, n => !n.Trashed && n.Id != revFile.Id && n.Name.StartsWith("doc (", StringComparison.Ordinal));
            Assert.Equal("v2-collaborator", Encoding.UTF8.GetString(rescuedNode.Content));
        }
    }

    [Fact]
    public async Task PostUploadRevisionRescue_ModifiedTimeAscendingHeadAtIndexZero_RescuesOverwrittenDeviceBRevision()
    {
        // LIVE-GDRIVE-01 regression: Google Drive v3 revisions.list sorts by client-supplied modifiedTime ascending,
        // NOT server commit order. When Device A commits an older modifiedTime than Device B's concurrent edit,
        // Drive places Device A's headRevisionId at index 0 and Device B's overwritten revision at index 2.
        var drive = new FakePassthroughDrive { SortRevisionsByModifiedTimeAscending = true };
        var tBase = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var tDeviceBNewer = tBase.AddMinutes(10);
        var tDeviceAOlder = tBase.AddMinutes(-10);

        var revFile = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "report.txt", "v1-baseline"u8.ToArray(), createdUtc: tBase, id: "rev-mtime-1");
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
        var listed = await backend.ListChildrenNowAsync("");
        var revEntry = Assert.Single(listed, e => e.ObjectId == revFile.Id);

        var injected = false;
        drive.BeforeRequest = req =>
        {
            if (!injected && req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath.Contains($"/upload/drive/v3/files/{revFile.Id}", StringComparison.Ordinal))
            {
                injected = true;
                drive.OverwriteRemote(revFile.Id, "v2-device-b-newer-mtime"u8.ToArray(), modifiedUtc: tDeviceBNewer);
            }
            return Task.CompletedTask;
        };

        await backend.PutVersionAsync("report.txt", new MemoryStream("v3-device-a-older-mtime"u8.ToArray()), expected: revEntry, modifiedUtc: tDeviceAOlder);

        Assert.True(injected);
        // Verify headRevisionId truly landed at index 0 (oldest modifiedTime) and Device B sits at index 2 (newest).
        var revisions = await drive.CreateApi().ListRevisionsAsync(revFile.Id, CancellationToken.None);
        Assert.Equal(3, revisions.Count);
        Assert.Equal(revFile.HeadRevision, revisions[0].Id);
        Assert.Equal(Convert.ToHexString(MD5.HashData("v2-device-b-newer-mtime"u8.ToArray())).ToLowerInvariant(), revisions[2].Md5Checksum);

        // Verify Device B's overwritten revision was 100% rescued as a conflict copy with zero data loss.
        Assert.Equal("v3-device-a-older-mtime", Encoding.UTF8.GetString(revFile.Content));
        var rescuedNode = Assert.Single(drive.Nodes.Values, n => !n.Trashed && n.Id != revFile.Id && n.Name.StartsWith("report (", StringComparison.Ordinal) && n.Name.EndsWith(".txt", StringComparison.Ordinal));
        Assert.Equal("v2-device-b-newer-mtime", Encoding.UTF8.GetString(rescuedNode.Content));
    }

    [Fact]
    public async Task PostUploadRevisionRescue_SequentialThreeSavesWithVersionJumpAndOlderMtime_CreatesZeroConflictCopies()
    {
        // Opus's repro: on real Google Drive v3, a single upload can advance file.version by >= 2.
        // Normal 1-device sequential saves r1 -> r2 -> r3 (even with r3.ModifiedUtc < r1.ModifiedUtc) must create ZERO conflict copies.
        var drive = new FakePassthroughDrive
        {
            SortRevisionsByModifiedTimeAscending = true,
            UploadVersionIncrement = 2
        };
        var tBase = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);

        var e1 = await backend.PutVersionEntryAsync("seq.txt", new MemoryStream("r1-first"u8.ToArray()), expected: null, modifiedUtc: tBase);
        Assert.NotNull(e1);
        var e2 = await backend.PutVersionEntryAsync("seq.txt", new MemoryStream("r2-second"u8.ToArray()), expected: e1, modifiedUtc: tBase.AddMinutes(5));
        Assert.NotNull(e2);
        var e3 = await backend.PutVersionEntryAsync("seq.txt", new MemoryStream("r3-third-older-mtime"u8.ToArray()), expected: e2, modifiedUtc: tBase.AddMinutes(-15));
        Assert.NotNull(e3);

        var live = drive.Nodes.Values.Where(n => !n.Trashed && !n.IsFolder).ToList();
        var only = Assert.Single(live);
        Assert.Equal("seq.txt", only.Name);
        Assert.Equal("r3-third-older-mtime", Encoding.UTF8.GetString(only.Content));
        Assert.Equal(e3!.ObjectId, only.Id);
    }

    [Theory]
    [InlineData(-30, 0, 10, -10)]   // ascending order: [old, A, base, B]
    [InlineData(-10, 0, -30, 10)]   // ascending order: [B, old, base, A]
    public async Task PostUploadRevisionRescue_SetSubtraction_RescuesOnlyConcurrentB_NeverHistoricalOld(
        int oldMinOffset, int baseMinOffset, int bMinOffset, int aMinOffset)
    {
        // Astra's repros: old -> base -> B -> A with arbitrary modifiedTime orderings ([old, A, base, B] and [B, old, base, A]).
        // Exact set subtraction R_post \ (R_pre U {r_own}) must rescue ONLY B and NEVER historical old.
        var drive = new FakePassthroughDrive { SortRevisionsByModifiedTimeAscending = true };
        var t0 = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var file = drive.AddFile(FakePassthroughDrive.CanonicalRootId, "doc.txt", "v0-old-history"u8.ToArray(), createdUtc: t0.AddMinutes(oldMinOffset), id: "rev-set-1");
        drive.OverwriteRemote(file.Id, "v1-base"u8.ToArray(), modifiedUtc: t0.AddMinutes(baseMinOffset));

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FakePassthroughDrive.CanonicalRootId);
        var baseEntry = Assert.Single(await backend.ListChildrenNowAsync(""), e => e.ObjectId == file.Id);

        var injected = false;
        drive.BeforeRequest = req =>
        {
            if (!injected && req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath.Contains($"/upload/drive/v3/files/{file.Id}", StringComparison.Ordinal))
            {
                injected = true;
                drive.OverwriteRemote(file.Id, "v2-concurrent-b"u8.ToArray(), modifiedUtc: t0.AddMinutes(bMinOffset));
            }
            return Task.CompletedTask;
        };

        await backend.PutVersionAsync("doc.txt", new MemoryStream("v3-local-a"u8.ToArray()), expected: baseEntry, modifiedUtc: t0.AddMinutes(aMinOffset));

        Assert.True(injected);
        Assert.Equal("v3-local-a", Encoding.UTF8.GetString(file.Content));
        var conflictCopies = drive.Nodes.Values
            .Where(n => !n.Trashed && !n.IsFolder && n.Id != file.Id)
            .ToList();
        var rescued = Assert.Single(conflictCopies);
        Assert.Equal("v2-concurrent-b", Encoding.UTF8.GetString(rescued.Content));
        Assert.DoesNotContain(conflictCopies, n => Encoding.UTF8.GetString(n.Content) == "v0-old-history");
    }

    private sealed class DelayedListHandler(Func<Task> onList) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await onList();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"files":[{"id":"f1","name":"a.txt","mimeType":"text/plain","size":"2","modifiedTime":"2026-01-01T00:00:00Z","trashed":false}]}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
