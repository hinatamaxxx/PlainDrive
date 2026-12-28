using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using DokanNet;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using DokanFileAccess = DokanNet.FileAccess;

namespace CryptDrive.Tests;

/// <summary>
/// Deterministic state-machine fuzzer with shadow oracle + focused regression suite for PlainDrive's
/// virtual USB Cleanup save rescue (A1), read-only WriteProtection (A2), cache/Cloud Files sync fixes
/// (B4, B9, D2, D8, D10), and PlainDrive-specific boundaries (bijective DriveNameCodec forbidden/reserved names,
/// same-name duplicate fileId isolation, and Google Workspace .url shortcut protection).
/// </summary>
[Collection(LanguageCollection.Name)]
[MeaningfulVerification(VerificationTier.Gate, zone: "Z2_VfsAndCrashStorage")]
public sealed partial class DeterministicStateMachineFuzzTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "fuzz-sm-" + Guid.NewGuid().ToString("N")[..8]);

    private void EnsureRoot()
    {
        Directory.CreateDirectory(_root);
        DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value = true;
        Loc.SetForTesting(Loc.Source);
    }

    public void Dispose()
    {
        DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value = false;
        DokanUsbDriveProvider.DirectoryUpdatedNotificationForTesting.Value = null;
        DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = null;
        Loc.SetForTesting(Loc.Source);
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    // ---------------------------------------------------------------- Fault-Injectable In-Memory Google Drive v3

    private enum DriveFaultMode
    {
        None,
        TransientHttpDrop,
        Transient503,
        TransientRateLimit403,
        LostResponseAfterCommit,
        StorageQuotaExceeded,
        PermissionDenied
    }

    private sealed partial class FuzzMemoryDrive : HttpMessageHandler
    {
        public const string RootId = "pd-root-00000001";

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
            public bool CanEdit = true;
            public bool CanAddChildren = true;
            public long Version = 1;
            public string? HeadRevision;
            public readonly Dictionary<string, byte[]> Revisions = new(StringComparer.Ordinal);
            public bool IsFolder => string.Equals(MimeType, DriveApi.FolderType, StringComparison.Ordinal);
        }

        private sealed class UploadSession
        {
            public string? ExistingId;
            public string? Parent;
            public string? Name;
            public DateTime? Modified;
            public long Total;
            public readonly MemoryStream Received = new();
            public bool Cancelled;
            public Node? Done;
        }

        public readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);
        public readonly List<string> Changes = [];
        public readonly List<string> PermanentDeletes = [];
        public DriveFaultMode WriteFault = DriveFaultMode.None;
        public bool FailCapabilitiesProbe;
        public int UploadRequests;
        public int RemainingLostResponseDrops;
        public Func<HttpRequestMessage, CancellationToken, Task>? OnBeforeUploadAsync;

        private readonly Dictionary<string, UploadSession> _sessions = new(StringComparer.Ordinal);
        private int _nextId;
        private int _nextRev;
        private int _nextSession;

        public FuzzMemoryDrive(bool rootCanEdit = true, bool rootCanAddChildren = true)
        {
            Nodes[RootId] = new Node
            {
                Id = RootId,
                Name = "My Drive",
                MimeType = DriveApi.FolderType,
                CanEdit = rootCanEdit,
                CanAddChildren = rootCanAddChildren
            };
        }

        public DriveApi CreateApi() => new(_ => Task.FromResult("fuzz-token"), this)
        {
            RetryDelay = TimeSpan.Zero,
            ChunkSize = 256 * 1024
        };

        public Node AddFolder(string parentId, string name, DateTime? createdUtc = null, string? id = null, bool canEdit = true, bool canAddChildren = true)
        {
            lock (Nodes)
            {
                var node = new Node
                {
                    Id = id ?? $"dir{Interlocked.Increment(ref _nextId):D8}",
                    Name = name,
                    MimeType = DriveApi.FolderType,
                    Parent = parentId,
                    Created = createdUtc ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(_nextId),
                    Modified = createdUtc ?? DateTime.UtcNow,
                    CanEdit = canEdit,
                    CanAddChildren = canAddChildren
                };
                Nodes[node.Id] = node;
                Changes.Add(node.Id);
                return node;
            }
        }

        public Node AddFile(string parentId, string name, byte[] content, DateTime? createdUtc = null, string? id = null, string mimeType = "application/octet-stream", string? webViewLink = null)
        {
            lock (Nodes)
            {
                var seq = Interlocked.Increment(ref _nextId);
                var node = new Node
                {
                    Id = id ?? $"fil{seq:D8}",
                    Name = name,
                    MimeType = mimeType,
                    Parent = parentId,
                    Content = content.ToArray(),
                    Created = createdUtc ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seq),
                    Modified = createdUtc ?? DateTime.UtcNow,
                    WebViewLink = webViewLink
                };
                if (!node.IsFolder && !DriveNameCodec.IsGoogleWorkspaceDoc(mimeType) && !DriveNameCodec.IsGoogleShortcut(mimeType))
                    PushRevision(node);
                Nodes[node.Id] = node;
                Changes.Add(node.Id);
                return node;
            }
        }

        public void OverwriteRemote(string id, byte[] newContent)
        {
            lock (Nodes)
            {
                var node = Nodes[id];
                node.Content = newContent.ToArray();
                node.Modified = DateTime.UtcNow;
                node.Version++;
                PushRevision(node);
                Changes.Add(id);
            }
        }

        public void TrashRemote(string id)
        {
            lock (Nodes)
            {
                if (!Nodes.TryGetValue(id, out var node)) return;
                node.Trashed = true;
                node.Version++;
                Changes.Add(id);
            }
        }

        public void MoveRemote(string id, string newParentId, string? newName = null)
        {
            lock (Nodes)
            {
                if (!Nodes.TryGetValue(id, out var node)) return;
                node.Parent = newParentId;
                if (newName is not null) node.Name = newName;
                node.Version++;
                Changes.Add(id);
            }
        }

        public void DeletePermanentlyRemote(string id)
        {
            lock (Nodes)
            {
                var toRemove = new HashSet<string>(StringComparer.Ordinal) { id };
                bool added;
                do
                {
                    added = false;
                    foreach (var n in Nodes.Values)
                    {
                        if (n.Parent is not null && toRemove.Contains(n.Parent) && toRemove.Add(n.Id))
                            added = true;
                    }
                } while (added);

                foreach (var rid in toRemove)
                {
                    if (Nodes.Remove(rid))
                        Changes.Add(rid);
                }
            }
        }

        private bool IsEffectivelyTrashedLocked(Node node)
        {
            var cur = node;
            var depth = 0;
            while (cur is not null && depth++ < 64)
            {
                if (cur.Trashed) return true;
                if (cur.Parent is null) return false;
                if (!Nodes.TryGetValue(cur.Parent, out cur)) return true;
            }
            return false;
        }

        public List<Node> SnapshotLiveFiles()
        {
            lock (Nodes)
                return Nodes.Values.Where(n => !IsEffectivelyTrashedLocked(n) && !n.IsFolder).ToList();
        }

        private void PushRevision(Node node)
        {
            var rev = "rev" + Interlocked.Increment(ref _nextRev);
            node.Revisions[rev] = node.Content.ToArray();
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
                ["trashed"] = IsEffectivelyTrashedLocked(node),
                ["md5Checksum"] = isBinary ? Convert.ToHexString(MD5.HashData(node.Content)).ToLowerInvariant() : null,
                ["version"] = node.Version.ToString(),
                ["headRevisionId"] = isBinary ? node.HeadRevision : null,
                ["webViewLink"] = node.WebViewLink,
                ["capabilities"] = new JsonObject
                {
                    ["canEdit"] = node.CanEdit,
                    ["canAddChildren"] = node.CanAddChildren
                }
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

        private static DateTime? ParseModified(JsonNode metadata) =>
            (string?)metadata["modifiedTime"] is { } time
                ? DateTime.Parse(time, null, System.Globalization.DateTimeStyles.AdjustToUniversal)
                : null;

        [GeneratedRegex("'(?<parent>[^']+)' in parents")]
        private static partial Regex ParentRegex();

        [GeneratedRegex(" and name = '(?<name>(?:[^'\\\\]|\\\\.)*)'")]
        private static partial Regex NameRegex();

        private HttpResponseMessage? EvaluatePreWriteFault()
        {
            return WriteFault switch
            {
                DriveFaultMode.TransientHttpDrop => throw new HttpRequestException("simulated connection drop"),
                DriveFaultMode.Transient503 => Error(HttpStatusCode.ServiceUnavailable, "backendError"),
                DriveFaultMode.TransientRateLimit403 => Error(HttpStatusCode.Forbidden, "rateLimitExceeded"),
                DriveFaultMode.StorageQuotaExceeded => Error(HttpStatusCode.Forbidden, "storageQuotaExceeded"),
                DriveFaultMode.PermissionDenied => Error(HttpStatusCode.Forbidden, "insufficientFilePermissions"),
                _ => null
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);

            if (request.Method == HttpMethod.Delete && !path.StartsWith("/upload/", StringComparison.Ordinal))
            {
                var deletedId = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
                lock (Nodes) PermanentDeletes.Add(deletedId);
                throw new InvalidOperationException($"Permanent files.delete called on {deletedId}!");
            }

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

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            lock (Nodes)
            {
                if (path.EndsWith("/files", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                {
                    var q = query["q"]!;
                    var parents = ParentRegex().Matches(q)
                        .Select(m => string.Equals(m.Groups["parent"].Value, "root", StringComparison.OrdinalIgnoreCase) ? RootId : m.Groups["parent"].Value)
                        .ToHashSet(StringComparer.Ordinal);
                    if (parents.Count == 1)
                    {
                        var singleParent = parents.First();
                        if (!Nodes.ContainsKey(singleParent))
                            return Error(HttpStatusCode.NotFound, "notFound");
                    }
                    var named = NameRegex().Match(q);
                    var filterName = named.Success ? named.Groups["name"].Value.Replace("\\'", "'").Replace("\\\\", "\\") : null;
                    var list = Nodes.Values
                        .Where(n => n.Parent is { } p && parents.Contains(p) && !IsEffectivelyTrashedLocked(n) && (filterName is null || n.Name == filterName))
                        .OrderBy(n => n.Id, StringComparer.Ordinal)
                        .Select(n => (JsonNode)ToJson(n))
                        .ToArray();
                    return JsonResponse(new JsonObject { ["files"] = new JsonArray(list) });
                }

                if (path.EndsWith("/files", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                {
                    if (EvaluatePreWriteFault() is { } fault) return fault;
                    var meta = JsonNode.Parse(body!)!;
                    var parentId = (string)meta["parents"]![0]!;
                    if (!Nodes.TryGetValue(parentId, out var parentNode) || !parentNode.IsFolder)
                        return Error(HttpStatusCode.NotFound, "notFound");
                    var created = AddFolder(parentId, (string)meta["name"]!);
                    return JsonResponse(ToJson(created));
                }

                if (path.EndsWith("/copy", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                {
                    if (EvaluatePreWriteFault() is { } fault) return fault;
                    var sourceId = Uri.UnescapeDataString(path.Split('/')[^2]);
                    if (!Nodes.TryGetValue(sourceId, out var source) || source.IsFolder)
                        return Error(HttpStatusCode.NotFound, "notFound");
                    var meta = JsonNode.Parse(body!)!;
                    var copied = AddFile((string)meta["parents"]![0]!, (string)meta["name"]!, source.Content, ParseModified(meta), mimeType: source.MimeType, webViewLink: source.WebViewLink);
                    return JsonResponse(ToJson(copied));
                }

                string? revision = null;
                if (path.IndexOf("/revisions/", StringComparison.Ordinal) is var at and > 0)
                {
                    revision = Uri.UnescapeDataString(path[(at + "/revisions/".Length)..]);
                    path = path[..at];
                }

                var id = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
                if (string.Equals(id, "root", StringComparison.OrdinalIgnoreCase))
                    id = RootId;

                if (request.Method == HttpMethod.Get && (query["fields"]?.Contains("capabilities", StringComparison.Ordinal) ?? false) && FailCapabilitiesProbe)
                    return Error(HttpStatusCode.ServiceUnavailable, "backendError");

                if (!Nodes.TryGetValue(id, out var found))
                    return Error(HttpStatusCode.NotFound, "notFound");

                if (request.Method == HttpMethod.Get && query["alt"] == "media")
                {
                    byte[] bytes;
                    if (revision is not null)
                    {
                        if (!found.Revisions.TryGetValue(revision, out bytes!))
                            return Error(HttpStatusCode.NotFound, "notFound");
                    }
                    else
                    {
                        bytes = found.Content;
                    }

                    if (request.Headers.Range?.Ranges.FirstOrDefault() is { } range)
                    {
                        var from = range.From ?? 0;
                        var to = Math.Min(range.To ?? (bytes.Length - 1), bytes.Length - 1);
                        if (from >= bytes.Length || from > to)
                            return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                        var slice = bytes.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                        var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
                        partial.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, bytes.Length);
                        return partial;
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes.ToArray()) };
                }

                if (request.Method == HttpMethod.Get && WriteFault == DriveFaultMode.LostResponseAfterCommit && RemainingLostResponseDrops > 100)
                {
                    RemainingLostResponseDrops--;
                    throw new HttpRequestException("simulated lost response verify drop");
                }

                if (request.Method == HttpMethod.Get)
                    return JsonResponse(ToJson(found));

                if (request.Method == HttpMethod.Patch)
                {
                    var meta = JsonNode.Parse(body!)!;
                    if ((bool?)meta["trashed"] == true)
                    {
                        found.Trashed = true;
                        found.Version++;
                        Changes.Add(found.Id);
                        return JsonResponse(ToJson(found));
                    }
                    if ((string?)meta["name"] is { } newName) found.Name = newName;
                    if (ParseModified(meta) is { } mod) found.Modified = mod;
                    if (query["addParents"] is { Length: > 0 } addParent) found.Parent = addParent;
                    found.Version++;
                    Changes.Add(found.Id);
                    return JsonResponse(ToJson(found));
                }

                return Error(HttpStatusCode.MethodNotAllowed, "unsupported");
            }
        }

        private async Task<HttpResponseMessage> HandleUploadAsync(HttpRequestMessage request, string path, System.Collections.Specialized.NameValueCollection query, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref UploadRequests);
            if (OnBeforeUploadAsync is { } beforeUpload)
                await beforeUpload(request, cancellationToken).ConfigureAwait(false);

            if (WriteFault == DriveFaultMode.LostResponseAfterCommit && RemainingLostResponseDrops > 0)
            {
                // Commit the FIRST attempt on server, then drop response for this and any DriveApi retries!
                if (RemainingLostResponseDrops > 100)
                {
                    // Already committed on attempt 0; drop subsequent retries without re-creating duplicates.
                    RemainingLostResponseDrops--;
                    throw new HttpRequestException("simulated lost response retry drop");
                }
                var committedResp = await HandleUploadCoreAsync(request, path, query, cancellationToken).ConfigureAwait(false);
                if (committedResp.IsSuccessStatusCode)
                {
                    RemainingLostResponseDrops = 110; // Drop this response and all 5 DriveApi retries.
                    throw new HttpRequestException("simulated lost response after server commit");
                }
                return committedResp;
            }

            if (EvaluatePreWriteFault() is { } fault) return fault;
            return await HandleUploadCoreAsync(request, path, query, cancellationToken).ConfigureAwait(false);
        }

        private async Task<HttpResponseMessage> HandleUploadCoreAsync(HttpRequestMessage request, string path, System.Collections.Specialized.NameValueCollection query, CancellationToken cancellationToken)
        {
            if (query["upload_id"] is { } sessionId)
            {
                if (request.Method == HttpMethod.Delete)
                {
                    lock (Nodes)
                    {
                        if (_sessions.TryGetValue(sessionId, out var cancelled)) cancelled.Cancelled = true;
                        return new HttpResponseMessage((HttpStatusCode)499) { Content = new StringContent("") };
                    }
                }
                var chunkBytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var range = request.Content?.Headers.ContentRange;
                lock (Nodes)
                {
                    if (!_sessions.TryGetValue(sessionId, out var session) || session.Cancelled)
                        return Error(HttpStatusCode.NotFound, "notFound");
                    if (session.Done is { } done) return JsonResponse(ToJson(done));
                    if (range?.From is { } from && chunkBytes.Length > 0)
                    {
                        if (from != session.Received.Length) return Error(HttpStatusCode.BadRequest, "badRange");
                        session.Received.Write(chunkBytes, 0, chunkBytes.Length);
                    }
                    if (session.Received.Length < session.Total)
                    {
                        var more = new HttpResponseMessage((HttpStatusCode)308) { Content = new StringContent("") };
                        if (session.Received.Length > 0)
                            more.Headers.TryAddWithoutValidation("Range", $"bytes=0-{session.Received.Length - 1}");
                        return more;
                    }
                    var finalMeta = new JsonObject();
                    if (session.ExistingId is null)
                    {
                        finalMeta["name"] = session.Name;
                        if (session.Parent is not null) finalMeta["parents"] = new JsonArray(session.Parent);
                    }
                    if (session.Modified is { } mod) finalMeta["modifiedTime"] = mod.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                    var resp = CommitUploadLocked(session.ExistingId, finalMeta, session.Received.ToArray());
                    if (resp.IsSuccessStatusCode)
                    {
                        var committedId = (string)JsonNode.Parse(resp.Content.ReadAsStringAsync(CancellationToken.None).Result)!["id"]!;
                        session.Done = Nodes[committedId];
                    }
                    return resp;
                }
            }

            var existingId = path.EndsWith("/files", StringComparison.Ordinal)
                ? null
                : Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);

            if (query["uploadType"] == "resumable")
            {
                var metaText = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var metadata = JsonNode.Parse(metaText)!;
                lock (Nodes)
                {
                    if (request.Method == HttpMethod.Patch && metadata["parents"] is not null)
                        return Error(HttpStatusCode.Forbidden, "fieldNotWritable");
                    if (existingId is not null && !Nodes.ContainsKey(existingId))
                        return Error(HttpStatusCode.NotFound, "notFound");
                    var id = "u" + Interlocked.Increment(ref _nextSession);
                    _sessions[id] = new UploadSession
                    {
                        ExistingId = existingId,
                        Parent = (string?)metadata["parents"]?[0],
                        Name = (string?)metadata["name"],
                        Modified = ParseModified(metadata),
                        Total = long.Parse(request.Headers.GetValues("X-Upload-Content-Length").First())
                    };
                    var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
                    resp.Headers.Location = new Uri($"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={id}");
                    return resp;
                }
            }

            var parts = ((MultipartContent)request.Content!).ToList();
            var metadataText = await parts[0].ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var multipartMeta = JsonNode.Parse(metadataText)!;
            var content = await parts[1].ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            lock (Nodes)
            {
                if (request.Method == HttpMethod.Patch && multipartMeta["parents"] is not null)
                    return Error(HttpStatusCode.Forbidden, "fieldNotWritable");
                return CommitUploadLocked(request.Method == HttpMethod.Patch ? existingId : null, multipartMeta, content);
            }
        }

        private HttpResponseMessage CommitUploadLocked(string? existingId, JsonNode metadata, byte[] content)
        {
            if (existingId is not null)
            {
                if (!Nodes.TryGetValue(existingId, out var existing) || existing.IsFolder)
                    return Error(HttpStatusCode.NotFound, "notFound");
                existing.Content = content.ToArray();
                if (ParseModified(metadata) is { } mod) existing.Modified = mod;
                existing.Version++;
                PushRevision(existing);
                Changes.Add(existing.Id);
                return JsonResponse(ToJson(existing));
            }
            var parentId = (string)metadata["parents"]![0]!;
            if (!Nodes.TryGetValue(parentId, out var parent) || !parent.IsFolder)
                return Error(HttpStatusCode.NotFound, "notFound");
            var added = AddFile(parentId, (string)metadata["name"]!, content, ParseModified(metadata));
            return JsonResponse(ToJson(added));
        }
    }

    private sealed class FakeFileInfo : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache { get; set; }
        public bool PagingIo { get; set; }
        public int ProcessId => 4321;
        public bool SynchronousIo { get; set; } = true;
        public bool WriteToEndOfFile { get; set; }
        public System.Security.Principal.WindowsIdentity GetRequestor() => throw new NotSupportedException();
        public bool TryResetTimeout(int milliseconds) => true;
    }

    private static string WinPath(string vaultRelative) =>
        "\\" + vaultRelative.Replace('/', '\\');

    private static bool IsOpenSuccess(NtStatus status) =>
        status == DokanResult.Success || status == DokanResult.AlreadyExists;

    private static NtStatus WriteAndCloseFile(VaultDokanOperations ops, string vaultRelative, byte[] content, FileMode mode = FileMode.Create)
    {
        var info = new FakeFileInfo();
        var winPath = WinPath(vaultRelative);
        var create = ops.CreateFile(winPath, DokanFileAccess.GenericWrite | DokanFileAccess.GenericRead, FileShare.ReadWrite, mode, FileOptions.None, FileAttributes.Normal, info);
        if (!IsOpenSuccess(create))
            return create;
        try
        {
            var eof = ops.SetEndOfFile(winPath, 0, info);
            if (eof != DokanResult.Success) return eof;
            if (content.Length > 0)
            {
                var wr = ops.WriteFile(winPath, content, out var written, 0, info);
                if (wr != DokanResult.Success) return wr;
                Assert.Equal(content.Length, written);
            }
            return DokanResult.Success;
        }
        finally
        {
            ops.Cleanup(winPath, info);
            ops.CloseFile(winPath, info);
        }
    }

    private static string HexSha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static bool IsAllZero(byte[] buffer)
    {
        foreach (var b in buffer)
            if (b != 0) return false;
        return true;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{4}\)(?: \(\d+\))?$")]
    private static partial Regex ConflictStampSuffixRegex();

    private static bool IsAllowedConflictCopyDriveName(string actualDriveName, string expectedWinLeaf)
    {
        var rawLeaf = DriveNameCodec.ToDriveName(expectedWinLeaf);
        var dot = rawLeaf.LastIndexOf('.');
        var rawStem = dot > 0 ? rawLeaf[..dot] : rawLeaf;
        var rawExt = dot > 0 ? rawLeaf[dot..] : "";
        var prefix = rawStem + " (このPCで変更 ";
        if (!actualDriveName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (rawExt.Length > 0 && !actualDriveName.EndsWith(rawExt, StringComparison.OrdinalIgnoreCase))
            return false;
        var middleLength = actualDriveName.Length - prefix.Length - rawExt.Length;
        if (middleLength <= 0)
            return false;
        var middle = actualDriveName.Substring(prefix.Length, middleLength);
        return ConflictStampSuffixRegex().IsMatch(middle);
    }

    // ---------------------------------------------------------------- 1. Deterministic State-Machine Fuzzer (100 seeds x 30 steps = 3,000 transitions)

    [Fact]
    public async Task StateMachine_Fuzz_PlainDrive_DokanUsb_And_Passthrough_Invariants()
    {
        EnsureRoot();
        var seedCount = int.TryParse(Environment.GetEnvironmentVariable("AIFACTORY_FUZZ_SEEDS"), out var envSeeds) && envSeeds > 0
            ? envSeeds
            : 100;
        const int stepsPerSeed = 30;
        var totalTransitions = 0;
        var totalConcurrentInterleaveHits = 0;

        for (var seed = 1; seed <= seedCount; seed++)
        {
            var trace = new List<string>(stepsPerSeed + 8);
            try
            {
                totalConcurrentInterleaveHits += await RunSingleFuzzSeedAsync(seed, stepsPerSeed, trace);
                totalTransitions += stepsPerSeed;
            }
            catch (Exception ex)
            {
                var dump = string.Join(Environment.NewLine, trace);
                throw new XunitException($"Fuzz failure at Seed={seed} ({ex.GetType().Name}: {ex.Message}){Environment.NewLine}Trace:{Environment.NewLine}{dump}", ex);
            }
        }

        Assert.True(totalConcurrentInterleaveHits > 0, "Expected at least one barrier-synchronized concurrent flush+write interleave across fuzz seeds.");
        output.WriteLine($"PlainDrive deterministic state-machine fuzz passed: {seedCount} seeds x {stepsPerSeed} steps = {totalTransitions} transitions (interleaveHits={totalConcurrentInterleaveHits}, 0 invariant violations).");
    }

    private async Task<int> RunSingleFuzzSeedAsync(int seed, int steps, List<string> trace)
    {
        var rng = new Random(seed * 7919 + 17);
        using var drive = new FuzzMemoryDrive();
        var api = drive.CreateApi();
        var changesDir = Path.Combine(_root, $"ch-{seed}");
        await using var backend = new PassthroughDriveBackend(api, FuzzMemoryDrive.RootId, showGoogleDocsShortcuts: () => true, changesFolderOverride: changesDir);
        using var provider = new DokanUsbDriveProvider(backend, $"fuzz-vault-{seed}", "PlainDriveFuzz");
        var ops = provider.OperationsForTestingInternal;

        var notifications = new List<(string Title, string Message)>();
        DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = (t, m) =>
        {
            lock (notifications) notifications.Add((t, m));
        };

        // Seed PlainDrive-specific corpus:
        // 1) Normal + forbidden-char + reserved-device + trailing-dot/space Drive names
        var normalFile = drive.AddFile(FuzzMemoryDrive.RootId, "notes.txt", Encoding.UTF8.GetBytes($"init-notes-{seed}"));
        var forbiddenFile = drive.AddFile(FuzzMemoryDrive.RootId, "a:b?c*<d>|e.txt", Encoding.UTF8.GetBytes($"init-forbid-{seed}"));
        var reservedFile = drive.AddFile(FuzzMemoryDrive.RootId, "CON", Encoding.UTF8.GetBytes($"init-con-{seed}"));
        var trailingDotFile = drive.AddFile(FuzzMemoryDrive.RootId, "memo.", Encoding.UTF8.GetBytes($"init-dot-{seed}"));
        var literalFullwidthFile = drive.AddFile(FuzzMemoryDrive.RootId, "memo\uFF0E", Encoding.UTF8.GetBytes($"init-fwdot-{seed}"));
        var trailingSpaceFile = drive.AddFile(FuzzMemoryDrive.RootId, "space ", Encoding.UTF8.GetBytes($"init-space-{seed}"));

        // 2) Subfolder with same-name duplicate fileIds + forbidden-char duplicate pair + Google Doc .url shortcut
        var subDir = drive.AddFolder(FuzzMemoryDrive.RootId, "sub");
        var dupPrimary = drive.AddFile(subDir.Id, "report.txt", Encoding.UTF8.GetBytes($"dup1-init-{seed}"),
            createdUtc: new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc), id: $"dupA{seed:D4}");
        var dupSecondary = drive.AddFile(subDir.Id, "report.txt", Encoding.UTF8.GetBytes($"dup2-init-{seed}"),
            createdUtc: new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc), id: $"dupB{seed:D4}");
        var fdupPrimary = drive.AddFile(subDir.Id, "x:y.txt", Encoding.UTF8.GetBytes($"fdup1-init-{seed}"),
            createdUtc: new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc), id: $"fdpA{seed:D4}");
        var fdupSecondary = drive.AddFile(subDir.Id, "x:y.txt", Encoding.UTF8.GetBytes($"fdup2-init-{seed}"),
            createdUtc: new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc), id: $"fdpB{seed:D4}");
        var googleDoc = drive.AddFile(subDir.Id, "SpecDoc", [],
            createdUtc: new DateTime(2026, 1, 1, 3, 0, 0, DateTimeKind.Utc), id: $"gdoc{seed:D4}",
            mimeType: "application/vnd.google-apps.document",
            webViewLink: $"https://docs.google.com/document/d/gdoc{seed:D4}/edit");

        var tempDir = drive.AddFolder(FuzzMemoryDrive.RootId, "ephemeral");
        var tempFile = drive.AddFile(tempDir.Id, "scratch:1.txt", Encoding.UTF8.GetBytes($"tmp-init-{seed}"));
        var tempDirAlive = true;

        var targetPaths = new[]
        {
            "notes.txt",
            DriveNameCodec.ToWindowsName("a:b?c*<d>|e.txt"),
            DriveNameCodec.ToWindowsName("CON"),
            DriveNameCodec.ToWindowsName("memo."),
            DriveNameCodec.ToWindowsName("memo\uFF0E"),
            DriveNameCodec.ToWindowsName("space "),
            "sub/report.txt",
            $"sub/report (~{dupSecondary.Id[..8]}).txt",
            "sub/" + DriveNameCodec.ToWindowsName("x:y.txt"),
            "sub/" + DriveNameCodec.ToWindowsName($"x:y (~{fdupSecondary.Id[..8]}).txt")
        };

        // Shadow Oracle:
        // 1) Tracks every distinct payload SHA-256 currently rescued in PendingSave (verified on every flush & at end-of-seed).
        // 2) Tracks exact allowed SHA-256 set for each duplicate sibling fileId so NO cross-fileId contamination can EVER occur.
        var unverifiedPendingPayloads = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var allowedHashesByFileId = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            [dupPrimary.Id] = [HexSha256(dupPrimary.Content)],
            [dupSecondary.Id] = [HexSha256(dupSecondary.Content)],
            [fdupPrimary.Id] = [HexSha256(fdupPrimary.Content)],
            [fdupSecondary.Id] = [HexSha256(fdupSecondary.Content)]
        };
        var pathToDupFileId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["sub/report.txt"] = dupPrimary.Id,
            [$"sub/report (~{dupSecondary.Id[..8]}).txt"] = dupSecondary.Id,
            ["sub/" + DriveNameCodec.ToWindowsName("x:y.txt")] = fdupPrimary.Id,
            ["sub/" + DriveNameCodec.ToWindowsName($"x:y (~{fdupSecondary.Id[..8]}).txt")] = fdupSecondary.Id
        };
        var trackedRamBuffers = new List<byte[]>();
        var idleHandles = new List<(string Path, FakeFileInfo Info)>();
        var remotelyMutatedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordAllowedTargetPayload(string path, byte[] bytes)
        {
            if (pathToDupFileId.TryGetValue(path, out var fid))
                allowedHashesByFileId[fid].Add(HexSha256(bytes));
        }

        void TrackRescued(string path, byte[] bytes)
        {
            RecordAllowedTargetPayload(path, bytes);
            if (!unverifiedPendingPayloads.TryGetValue(path, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                unverifiedPendingPayloads[path] = set;
            }
            set.Add(HexSha256(bytes));
        }

        var concurrentInterleaveHits = 0;

        bool IsAllowedDestinationForPath(FuzzMemoryDrive.Node node, string expectedPath)
        {
            var slash = expectedPath.LastIndexOf('/');
            var expectedParentDir = slash >= 0 ? expectedPath[..slash] : "";
            var expectedWinLeaf = slash >= 0 ? expectedPath[(slash + 1)..] : expectedPath;

            var (expectedParentId, parentDisappeared) = expectedParentDir switch
            {
                "" => (FuzzMemoryDrive.RootId, false),
                "sub" => (subDir.Id, false),
                "ephemeral" => (tempDir.Id, !tempDirAlive),
                _ => throw new InvalidOperationException($"Unexpected fuzz parent directory '{expectedParentDir}'.")
            };

            // 1) Original path (for duplicate sibling paths, bind strictly to immutable fileId)
            if (pathToDupFileId.TryGetValue(expectedPath, out var expectedDupId))
            {
                if (string.Equals(node.Id, expectedDupId, StringComparison.Ordinal)
                    && string.Equals(node.Parent, expectedParentId, StringComparison.Ordinal))
                    return true;
            }
            else if (string.Equals(node.Parent, expectedParentId, StringComparison.Ordinal)
                     && string.Equals(node.Name, DriveNameCodec.ToDriveName(expectedWinLeaf), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 2) Allowed conflict copy in the same parent folder
            if (string.Equals(node.Parent, expectedParentId, StringComparison.Ordinal)
                && IsAllowedConflictCopyDriveName(node.Name, expectedWinLeaf))
                return true;

            // 3) Allowed conflict copy in vault root ONLY when parent folder disappearance occurred
            if (parentDisappeared
                && string.Equals(node.Parent, FuzzMemoryDrive.RootId, StringComparison.Ordinal)
                && IsAllowedConflictCopyDriveName(node.Name, expectedWinLeaf))
                return true;

            return false;
        }

        void VerifyFlushedPayloads(bool requireAllPresent, bool includeCommittedRevisions = false)
        {
            var liveNodes = drive.SnapshotLiveFiles()
                .Where(static n => !DriveNameCodec.IsGoogleWorkspaceDoc(n.MimeType))
                .ToList();
            foreach (var (path, expectedHashes) in unverifiedPendingPayloads)
            {
                if (expectedHashes.Count == 0) continue;
                var allowedHashes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var node in liveNodes)
                {
                    if (!IsAllowedDestinationForPath(node, path)) continue;
                    allowedHashes.Add(HexSha256(node.Content));
                    if (includeCommittedRevisions)
                    {
                        lock (drive.Nodes)
                        {
                            foreach (var revBytes in node.Revisions.Values)
                                allowedHashes.Add(HexSha256(revBytes));
                        }
                    }
                }
                expectedHashes.RemoveWhere(allowedHashes.Contains);
                if (requireAllPresent)
                {
                    foreach (var h in expectedHashes)
                    {
                        Assert.Fail($"Rescued payload SHA-256 {h[..12]} for '{path}' was LOST or saved outside its allowed destination after recovery!");
                    }
                }
            }
        }

        void SnapshotBuffers()
        {
            foreach (var buf in ops.SnapshotPendingSaveBuffersForTesting())
                if (!trackedRamBuffers.Contains(buf))
                    trackedRamBuffers.Add(buf);
        }

        byte[] MakePayload(int step, string tag) =>
            Encoding.UTF8.GetBytes($"seed={seed};step={step};tag={tag};rnd={rng.Next(100000, 999999)}");

        for (var step = 0; step < steps; step++)
        {
            var action = rng.Next(12);
            var target = targetPaths[rng.Next(targetPaths.Length)];
            var dupPrimaryBefore = (dupPrimary.Version, HexSha256(dupPrimary.Content), dupPrimary.Trashed);
            var dupSecondaryBefore = (dupSecondary.Version, HexSha256(dupSecondary.Content), dupSecondary.Trashed);
            var docBefore = (googleDoc.Version, googleDoc.Name, googleDoc.Trashed);

            switch (action)
            {
                case 0: // Clean write (success)
                {
                    drive.WriteFault = DriveFaultMode.None;
                    var data = MakePayload(step, "clean");
                    TrackRescued(target, data);
                    trace.Add($"[{step}] WriteClean {target} ({data.Length}B)");
                    var st = WriteAndCloseFile(ops, target, data, FileMode.OpenOrCreate);
                    Assert.Equal(DokanResult.Success, st);
                    remotelyMutatedTargets.Remove(target);
                    // Clean write commits 'data' (and on remote conflict triggers an immediate queue flush); prune all payloads now durable on Drive.
                    VerifyFlushedPayloads(requireAllPresent: false);
                    break;
                }
                case 1: // Transient fault on Cleanup -> RAM PendingSave rescue
                {
                    var fault = (rng.Next(3)) switch
                    {
                        0 => DriveFaultMode.TransientHttpDrop,
                        1 => DriveFaultMode.Transient503,
                        _ => DriveFaultMode.TransientRateLimit403
                    };
                    drive.WriteFault = fault;
                    var data = MakePayload(step, "transient");
                    trace.Add($"[{step}] WriteTransient({fault}) {target}");
                    var st = WriteAndCloseFile(ops, target, data, FileMode.OpenOrCreate);
                    Assert.Equal(DokanResult.Success, st);
                    TrackRescued(target, data);
                    SnapshotBuffers();
                    Assert.True(ops.PendingSaveBytes <= ops.MaxPendingSaveBytes, "PendingSaveBytes exceeded cap");
                    if (ops.HasPendingSaves)
                    {
                        Assert.True(provider.IsTransferring);
                        Assert.False(provider.IsActivelyMovingData);
                    }
                    break;
                }
                case 2: // R3-117 lost response after commit -> retry must NOT create duplicate conflict copy
                {
                    drive.WriteFault = DriveFaultMode.LostResponseAfterCommit;
                    drive.RemainingLostResponseDrops = 1;
                    var data = MakePayload(step, "r3117");
                    TrackRescued(target, data);
                    var hadPendingBefore = ops.HasPendingSaves;
                    var filesBefore = drive.SnapshotLiveFiles().Count;
                    trace.Add($"[{step}] WriteLostResponse(R3-117) {target}");
                    var st = WriteAndCloseFile(ops, target, data, FileMode.OpenOrCreate);
                    Assert.Equal(DokanResult.Success, st);
                    var filesAfterWrite = drive.SnapshotLiveFiles().Count;
                    SnapshotBuffers();
                    drive.WriteFault = DriveFaultMode.None;
                    drive.RemainingLostResponseDrops = 0;
                    await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
                    VerifyFlushedPayloads(requireAllPresent: false);
                    var filesAfter = drive.SnapshotLiveFiles().Count;
                    // When no prior pending saves existed, R3-117 retry must NOT spawn any extra file.
                    if (!hadPendingBefore)
                    {
                        Assert.Equal(filesAfterWrite, filesAfter);
                        if (!remotelyMutatedTargets.Contains(target))
                            Assert.Equal(filesBefore, filesAfter);
                    }
                    else
                    {
                        Assert.True(filesAfter >= filesBefore);
                    }
                    remotelyMutatedTargets.Remove(target);
                    break;
                }
                case 3: // A -> B -> A consecutive offline saves on the same target
                {
                    drive.WriteFault = DriveFaultMode.TransientHttpDrop;
                    var payloadA = MakePayload(step, "aba-A");
                    var payloadB = MakePayload(step, "aba-B");
                    trace.Add($"[{step}] ConsecutiveABA {target}");
                    Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, target, payloadA, FileMode.OpenOrCreate));
                    Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, target, payloadB, FileMode.OpenOrCreate));
                    Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, target, payloadA, FileMode.OpenOrCreate));
                    TrackRescued(target, payloadA);
                    TrackRescued(target, payloadB);
                    SnapshotBuffers();
                    break;
                }
                case 4: // Remote overwrite of one duplicate sibling (must NOT touch the other sibling)
                {
                    var pickSecondary = rng.Next(2) == 1;
                    var chosen = pickSecondary ? dupSecondary : dupPrimary;
                    var remoteBytes = MakePayload(step, pickSecondary ? "remote-dup2" : "remote-dup1");
                    allowedHashesByFileId[chosen.Id].Add(HexSha256(remoteBytes));
                    trace.Add($"[{step}] RemoteOverwriteDuplicate {(pickSecondary ? "dup2" : "dup1")} ({chosen.Id})");
                    drive.OverwriteRemote(chosen.Id, remoteBytes);
                    remotelyMutatedTargets.Add(pickSecondary ? $"sub/report (~{dupSecondary.Id[..8]}).txt" : "sub/report.txt");
                    // Verify the OTHER sibling was completely untouched
                    if (pickSecondary)
                        Assert.Equal(dupPrimaryBefore, (dupPrimary.Version, HexSha256(dupPrimary.Content), dupPrimary.Trashed));
                    else
                        Assert.Equal(dupSecondaryBefore, (dupSecondary.Version, HexSha256(dupSecondary.Content), dupSecondary.Trashed));
                    continue; // Skip generic duplicate-unchanged check for the intentionally mutated sibling
                }
                case 5: // Remote overwrite of a non-duplicate file -> conflict copy on next edit/flush
                {
                    var choices = new[] { normalFile, forbiddenFile, reservedFile, trailingDotFile, literalFullwidthFile, trailingSpaceFile };
                    var remoteNode = choices[rng.Next(choices.Length)];
                    var remoteBytes = MakePayload(step, "remote-edit");
                    trace.Add($"[{step}] RemoteOverwrite {remoteNode.Name}");
                    drive.OverwriteRemote(remoteNode.Id, remoteBytes);
                    remotelyMutatedTargets.Add(DriveNameCodec.ToWindowsName(remoteNode.Name));
                    break;
                }
                case 6: // Idle write-open handle before first WriteFile -> IsPendingTargetBusy defers flush
                {
                    if (idleHandles.Count < 2)
                    {
                        drive.WriteFault = DriveFaultMode.Transient503;
                        var data = MakePayload(step, "before-idle");
                        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, target, data, FileMode.OpenOrCreate));
                        TrackRescued(target, data);
                        SnapshotBuffers();

                        var idleInfo = new FakeFileInfo();
                        var winPath = WinPath(target);
                        var open = ops.CreateFile(winPath, DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.OpenOrCreate, FileOptions.None, FileAttributes.Normal, idleInfo);
                        if (IsOpenSuccess(open))
                        {
                            idleHandles.Add((target, idleInfo));
                            trace.Add($"[{step}] OpenIdleWriteHandle {target} + FlushWhileBusy");
                            drive.WriteFault = DriveFaultMode.None;
                            await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
                            VerifyFlushedPayloads(requireAllPresent: false);
                            // Target has an open write handle so its pending save must still be deferred!
                            Assert.True(ops.HasPendingSaves, $"Expected pending save for {target} to be deferred while write handle is open.");
                        }
                    }
                    else
                    {
                        var (heldPath, heldInfo) = idleHandles[0];
                        idleHandles.RemoveAt(0);
                        trace.Add($"[{step}] CloseIdleWriteHandle {heldPath}");
                        ops.Cleanup(WinPath(heldPath), heldInfo);
                        ops.CloseFile(WinPath(heldPath), heldInfo);
                    }
                    break;
                }
                case 7: // FlushPendingSavesAsync (sequential or barrier-synchronized concurrent with a new write to stress Sending zero-delegation race)
                {
                    drive.WriteFault = DriveFaultMode.None;
                    if (ops.HasPendingSaves && rng.Next(2) == 0)
                    {
                        var pendingCandidates = unverifiedPendingPayloads
                            .Where(kv => kv.Value.Count > 0
                                         && targetPaths.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)
                                         && !idleHandles.Any(h => h.Path.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)))
                            .Select(static kv => kv.Key)
                            .ToList();
                        var raceTarget = pendingCandidates.Count > 0 && rng.Next(2) == 0
                            ? pendingCandidates[rng.Next(pendingCandidates.Count)]
                            : target;
                        var racePayload = MakePayload(step, "concurrent-race");
                        TrackRescued(raceTarget, racePayload);
                        trace.Add($"[{step}] ConcurrentFlushAndWrite {raceTarget} (pending={ops.PendingSaveCount})");

                        var barrierTripped = 0;
                        var flushUploadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var releaseFlushUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var writeUploadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        drive.OnBeforeUploadAsync = async (_, ct) =>
                        {
                            if (Interlocked.CompareExchange(ref barrierTripped, 1, 0) == 0)
                            {
                                flushUploadStarted.TrySetResult();
                                await releaseFlushUpload.Task.WaitAsync(ct).ConfigureAwait(false);
                            }
                            else
                            {
                                writeUploadEntered.TrySetResult();
                            }
                        };

                        try
                        {
                            var flushTask = Task.Run(() => ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false));
                            await Task.WhenAny(flushUploadStarted.Task, flushTask).ConfigureAwait(false);
                            var interleaved = flushUploadStarted.Task.IsCompleted;
                            if (interleaved)
                                concurrentInterleaveHits++;

                            var writeTask = Task.Run(() => WriteAndCloseFile(ops, raceTarget, racePayload, FileMode.OpenOrCreate));
                            if (interleaved)
                                await Task.WhenAny(writeTask, writeUploadEntered.Task, Task.Delay(15)).ConfigureAwait(false);

                            releaseFlushUpload.TrySetResult();
                            await Task.WhenAll(flushTask, writeTask).ConfigureAwait(false);
                            Assert.Equal(DokanResult.Success, writeTask.Result);
                        }
                        finally
                        {
                            releaseFlushUpload.TrySetResult();
                            drive.OnBeforeUploadAsync = null;
                        }

                        SnapshotBuffers();
                        VerifyFlushedPayloads(requireAllPresent: false, includeCommittedRevisions: true);
                    }
                    else
                    {
                        trace.Add($"[{step}] FlushPendingSaves (pending={ops.PendingSaveCount})");
                        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: true);
                        VerifyFlushedPayloads(requireAllPresent: false);
                    }
                    break;
                }
                case 8: // Delete parent folder remotely while a file inside it has a pending save
                {
                    if (tempDirAlive)
                    {
                        drive.WriteFault = DriveFaultMode.TransientHttpDrop;
                        var data = MakePayload(step, "orphan-rescue");
                        var tempPath = "ephemeral/" + DriveNameCodec.ToWindowsName("scratch:1.txt");
                        trace.Add($"[{step}] WriteInEphemeralAndDeleteParent {tempPath}");
                        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, tempPath, data, FileMode.OpenOrCreate));
                        TrackRescued(tempPath, data);
                        SnapshotBuffers();
                        if (rng.Next(2) == 0)
                            drive.TrashRemote(tempDir.Id);
                        else
                            drive.DeletePermanentlyRemote(tempDir.Id);
                        tempDirAlive = false;
                        drive.WriteFault = DriveFaultMode.None;
                        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
                        VerifyFlushedPayloads(requireAllPresent: false);
                    }
                    else
                    {
                        drive.WriteFault = DriveFaultMode.None;
                        trace.Add($"[{step}] FlushAfterParentGone");
                        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
                        VerifyFlushedPayloads(requireAllPresent: false);
                    }
                    break;
                }
                case 9: // Quota / permission fault retention
                {
                    var fault = rng.Next(2) == 0 ? DriveFaultMode.StorageQuotaExceeded : DriveFaultMode.PermissionDenied;
                    drive.WriteFault = fault;
                    var data = MakePayload(step, "retain-fault");
                    trace.Add($"[{step}] WriteRetainableFault({fault}) {target}");
                    var st = WriteAndCloseFile(ops, target, data, FileMode.OpenOrCreate);
                    Assert.Equal(DokanResult.Success, st);
                    TrackRescued(target, data);
                    SnapshotBuffers();
                    Assert.True(ops.PendingSaveBytes <= ops.MaxPendingSaveBytes);
                    break;
                }
                case 10: // Attempt to overwrite Google Workspace .url shortcut (must NEVER mutate Google Doc)
                {
                    drive.WriteFault = DriveFaultMode.None;
                    trace.Add($"[{step}] AttemptOverwriteGoogleDoc sub/SpecDoc.url");
                    var attempt = WriteAndCloseFile(ops, "sub/SpecDoc.url", "hacked"u8.ToArray(), FileMode.OpenOrCreate);
                    // Must be rejected immediately with AccessDenied and NEVER enter PendingSave.
                    Assert.Equal(DokanResult.AccessDenied, attempt);
                    SnapshotBuffers();
                    break;
                }
                case 11: // Directory listing bijective canonicality check
                {
                    drive.WriteFault = DriveFaultMode.None;
                    trace.Add($"[{step}] VerifyDirectoryListings");
                    foreach (var dir in new[] { "\\", "\\sub" })
                    {
                        var dirInfo = new FakeFileInfo { IsDirectory = true };
                        Assert.Equal(DokanResult.Success, ops.CreateFile(dir, DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, dirInfo));
                        try
                        {
                            Assert.Equal(DokanResult.Success, ops.FindFiles(dir, out var listed, dirInfo));
                            foreach (var fi in listed)
                            {
                                if (fi.FileName is "." or "..") continue;
                                if (fi.FileName.Equals("SpecDoc.url", StringComparison.OrdinalIgnoreCase)) continue;
                                Assert.True(DriveNameCodec.IsCanonicalWindowsName(fi.FileName),
                                    $"Non-canonical Windows name listed in {dir}: '{fi.FileName}'");
                                var rt = DriveNameCodec.ToWindowsName(DriveNameCodec.ToDriveName(fi.FileName));
                                Assert.Equal(fi.FileName, rt);
                            }
                        }
                        finally
                        {
                            ops.Cleanup(dir, dirInfo);
                            ops.CloseFile(dir, dirInfo);
                        }
                    }
                    break;
                }
            }

            // Per-step hard invariants:
            // 1. Permanent files.delete NEVER called
            Assert.Empty(drive.PermanentDeletes);
            // 2. Google Workspace .url shortcut NEVER overwritten or trashed
            Assert.Equal(docBefore, (googleDoc.Version, googleDoc.Name, googleDoc.Trashed));
            // 3. Duplicate fileId isolation (algebraic shadow oracle across ALL operations & flushes):
            //    Every duplicate sibling's bytes must belong EXCLUSIVELY to its own fileId's history, and never be trashed!
            Assert.False(dupPrimary.Trashed);
            Assert.False(dupSecondary.Trashed);
            Assert.False(fdupPrimary.Trashed);
            Assert.False(fdupSecondary.Trashed);
            Assert.Contains(HexSha256(dupPrimary.Content), allowedHashesByFileId[dupPrimary.Id]);
            Assert.Contains(HexSha256(dupSecondary.Content), allowedHashesByFileId[dupSecondary.Id]);
            Assert.Contains(HexSha256(fdupPrimary.Content), allowedHashesByFileId[fdupPrimary.Id]);
            Assert.Contains(HexSha256(fdupSecondary.Content), allowedHashesByFileId[fdupSecondary.Id]);
            trace[^1] += $" -> pending={ops.PendingSaveCount}, live={drive.SnapshotLiveFiles().Count}";
        }

        // Release all idle handles and recover network
        foreach (var (heldPath, heldInfo) in idleHandles)
        {
            ops.Cleanup(WinPath(heldPath), heldInfo);
            ops.CloseFile(WinPath(heldPath), heldInfo);
        }
        idleHandles.Clear();

        drive.WriteFault = DriveFaultMode.None;
        drive.RemainingLostResponseDrops = 0;
        trace.Add("[END] Final FlushPendingSavesAsync(respectBackoff: false)");
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        // Drain & dispose provider (any leftover rejected .url attempt is wiped & notified)
        await ops.DrainAndDisposeAsync();

        // End-of-seed hard invariants:
        Assert.Equal(0, ops.PendingSaveCount);
        Assert.Equal(0L, ops.PendingSaveBytes);
        Assert.Empty(drive.PermanentDeletes);
        Assert.False(googleDoc.Trashed);
        Assert.Equal(1L, googleDoc.Version);

        // All rescued payloads MUST exist on the drive (zero silent data loss!)
        VerifyFlushedPayloads(requireAllPresent: true);

        // Every tracked RAM buffer released by PendingSave must be completely zeroed!
        foreach (var buf in trackedRamBuffers)
            Assert.True(IsAllZero(buf), "PendingSave plaintext RAM buffer was not zeroed with ZeroMemory!");

        // Every live non-Google-Doc filename in Drive must encode canonically to Windows & round-trip cleanly
        foreach (var node in drive.SnapshotLiveFiles())
        {
            if (DriveNameCodec.IsGoogleWorkspaceDoc(node.MimeType)) continue;
            var win = DriveNameCodec.ToWindowsName(node.Name);
            Assert.True(DriveNameCodec.IsCanonicalWindowsName(win), $"Non-canonical Drive name '{node.Name}' -> '{win}'");
            Assert.Equal(node.Name, DriveNameCodec.ToDriveName(win));
        }

        return concurrentInterleaveHits;
    }

    // ---------------------------------------------------------------- 2. A2: Read-Only WriteProtection (Shared Folder + Demo Drive)

    [Fact]
    public async Task A2_ReadOnlySharedFolder_And_InMemoryDemoDrive_Enable_WriteProtection()
    {
        EnsureRoot();

        // 1) canEdit=false -> IsReadOnlyAsync() == true -> DokanOptions.WriteProtection
        using (var roDrive = new FuzzMemoryDrive(rootCanEdit: false, rootCanAddChildren: true))
        await using (var roBackend = new PassthroughDriveBackend(roDrive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "ro1")))
        using (var roProvider = new DokanUsbDriveProvider(roBackend, "ro-vault-1", "SharedRO"))
        {
            Assert.True(await roBackend.IsReadOnlyAsync());
            roProvider.EnsureWriteProtectionProbed();
            Assert.True(roProvider.EffectiveMountOptions.HasFlag(DokanOptions.WriteProtection));
        }

        // 2) canAddChildren=false -> IsReadOnlyAsync() == true -> DokanOptions.WriteProtection
        using (var noAddDrive = new FuzzMemoryDrive(rootCanEdit: true, rootCanAddChildren: false))
        await using (var noAddBackend = new PassthroughDriveBackend(noAddDrive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "ro2")))
        using (var noAddProvider = new DokanUsbDriveProvider(noAddBackend, "ro-vault-2", "SharedNoAdd"))
        {
            Assert.True(await noAddBackend.IsReadOnlyAsync());
            noAddProvider.EnsureWriteProtectionProbed();
            Assert.True(noAddProvider.EffectiveMountOptions.HasFlag(DokanOptions.WriteProtection));
        }

        // 3) Writable folder -> IsReadOnlyAsync() == false -> no WriteProtection
        using (var rwDrive = new FuzzMemoryDrive(rootCanEdit: true, rootCanAddChildren: true))
        await using (var rwBackend = new PassthroughDriveBackend(rwDrive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "rw1")))
        using (var rwProvider = new DokanUsbDriveProvider(rwBackend, "rw-vault-1", "Writable"))
        {
            Assert.False(await rwBackend.IsReadOnlyAsync());
            rwProvider.EnsureWriteProtectionProbed();
            Assert.False(rwProvider.EffectiveMountOptions.HasFlag(DokanOptions.WriteProtection));
        }

        // 4) Transient error on capabilities probe -> fails open (writable, not falsely locked read-only)
        using (var errDrive = new FuzzMemoryDrive(rootCanEdit: false, rootCanAddChildren: false) { FailCapabilitiesProbe = true })
        await using (var errBackend = new PassthroughDriveBackend(errDrive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "err1")))
        using (var errProvider = new DokanUsbDriveProvider(errBackend, "err-vault-1", "TransientProbe"))
        {
            Assert.False(await errBackend.IsReadOnlyAsync());
            errProvider.EnsureWriteProtectionProbed();
            Assert.False(errProvider.EffectiveMountOptions.HasFlag(DokanOptions.WriteProtection));
        }

        // 5) InMemoryDemoDriveBackend -> ALWAYS read-only -> DokanOptions.WriteProtection
        await using (var demoBackend = new InMemoryDemoDriveBackend())
        using (var demoProvider = new DokanUsbDriveProvider(demoBackend, "demo-1", "Demo"))
        {
            Assert.True(await demoBackend.IsReadOnlyAsync());
            demoProvider.EnsureWriteProtectionProbed();
            Assert.True(demoProvider.EffectiveMountOptions.HasFlag(DokanOptions.WriteProtection));
        }
    }

    // ---------------------------------------------------------------- 3. A1: Disconnect Notification, Zeroing, Sleep Separation, Quota DiskFull & Backoff

    [Fact]
    public async Task A1_Disconnect_FinalFlush_NotifiesAndZeroesLeftoverPendingSaves_And_SeparatesSleepState()
    {
        EnsureRoot();
        DemoVault.EnsureInitializedAndUnlocked();
        ActivityLog.Shared.Purge(DemoVault.VaultId);
        try
        {
            using var drive = new FuzzMemoryDrive();
            drive.AddFile(FuzzMemoryDrive.RootId, "draft.txt", "v0"u8.ToArray());
            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "disc"));
            using var provider = new DokanUsbDriveProvider(backend, DemoVault.VaultId, "PlainDriveDisc");
            var ops = provider.OperationsForTestingInternal;

            var notifications = new List<(string Title, string Message)>();
            DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = (t, m) => notifications.Add((t, m));

            drive.WriteFault = DriveFaultMode.TransientHttpDrop;
            var secret = Encoding.UTF8.GetBytes("top-secret-unsent-edit-payload");
            Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "draft.txt", secret, FileMode.OpenOrCreate));

            Assert.Equal(1, ops.PendingSaveCount);
            Assert.True(provider.IsTransferring);
            Assert.False(provider.IsActivelyMovingData); // Idle pending save does NOT block PC sleep or disconnect!
            Assert.Null(ops.FindFileInUse('Z', null));   // Closed pending save does NOT appear as open file in use!
            Assert.Single(notifications);                // HIGH-3: Transient offline save notifies immediately when queued in RAM.

            var bufs = ops.SnapshotPendingSaveBuffersForTesting();
            Assert.Single(bufs);
            Assert.False(IsAllZero(bufs[0]));

            // StopAsync attempts final flush (still offline), then DrainAndDisposeAsync zeroes RAM without duplicate notification spam.
            await provider.StopAsync();

            Assert.Equal(0, ops.PendingSaveCount);
            Assert.Single(notifications);
            Assert.Equal("PlainDriveDisc", notifications[0].Title);
            Assert.Equal(Loc.T("Google ドライブへのアップロードに失敗しました"), notifications[0].Message);
            Assert.True(IsAllZero(bufs[0]));
            Assert.Contains(ActivityLog.Shared.Snapshot(), r => r.VaultId == DemoVault.VaultId && r.Kind == ActivityKind.Failed && r.Path == "draft.txt");
        }
        finally
        {
            ActivityLog.Shared.Purge(DemoVault.VaultId);
            NativeUnlock.ResetForTesting();
        }
    }

    [Fact]
    public async Task A1_StorageQuotaExceeded_ReturnsDiskFull_And_RespectsWaitBeforeRetryBackoff()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        drive.AddFile(FuzzMemoryDrive.RootId, "big.txt", "v0"u8.ToArray());
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "quota"));
        using var provider = new DokanUsbDriveProvider(backend, "quota-vault", "PlainDriveQuota");
        var ops = provider.OperationsForTestingInternal;

        var notifications = new List<(string Title, string Message)>();
        DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = (t, m) => notifications.Add((t, m));

        drive.WriteFault = DriveFaultMode.StorageQuotaExceeded;

        // 1) Explicit FlushFileBuffers maps storageQuotaExceeded -> DokanResult.DiskFull
        var info = new FakeFileInfo();
        Assert.True(IsOpenSuccess(ops.CreateFile("\\big.txt", DokanFileAccess.GenericWrite | DokanFileAccess.GenericRead, FileShare.ReadWrite, FileMode.OpenOrCreate, FileOptions.None, FileAttributes.Normal, info)));
        Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\big.txt", 0, info));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\big.txt", "new-content"u8.ToArray(), out _, 0, info));
        Assert.Equal(DokanResult.DiskFull, ops.FlushFileBuffers("\\big.txt", info));

        // 2) Cleanup rescues into RAM pending queue and notifies ONCE
        ops.Cleanup("\\big.txt", info);
        ops.CloseFile("\\big.txt", info);
        Assert.Equal(1, ops.PendingSaveCount);
        Assert.Single(notifications);

        // 3) Periodic flush with respectBackoff: true skips while < WaitBeforeRetry (zero extra upload requests!)
        var uploadsBefore = drive.UploadRequests;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: true);
        Assert.Equal(uploadsBefore, drive.UploadRequests);
        Assert.Single(notifications);

        // 4) Recovery + respectBackoff: false succeeds and clears queue
        drive.WriteFault = DriveFaultMode.None;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        Assert.Equal(0, ops.PendingSaveCount);
        Assert.Equal("new-content", Encoding.UTF8.GetString(drive.SnapshotLiveFiles().Single(f => f.Name == "big.txt").Content));
    }

    [Fact]
    public async Task A1_R3_117_LostResponse_PreventsDuplicate_ABA_PreservesOrder_And_D1_ZeroesOldRamBuffer()
    {
        EnsureRoot();

        // D1: EnsureRamCapacityZeroingOld zeroes old backing array on growth
        var small = new MemoryStream(64);
        var payload = Enumerable.Repeat((byte)0x5A, 64).ToArray();
        small.Write(payload, 0, payload.Length);
        Assert.True(small.TryGetBuffer(out var oldSeg));
        var oldBacking = oldSeg.Array!;
        using var grown = VaultDokanOperations.EnsureRamCapacityZeroingOld(small, 8192);
        Assert.True(IsAllZero(oldBacking));
        Assert.Equal(64, grown.Length);

        // R3-117: Lost response after server commit -> retry verifies SHA-256 and does NOT create duplicate conflict copy
        using var drive = new FuzzMemoryDrive();
        var file = drive.AddFile(FuzzMemoryDrive.RootId, "sync.txt", "v0"u8.ToArray());
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "r3117"));
        using var provider = new DokanUsbDriveProvider(backend, "r3117-vault", "PlainDriveR3117");
        var ops = provider.OperationsForTestingInternal;

        drive.WriteFault = DriveFaultMode.LostResponseAfterCommit;
        drive.RemainingLostResponseDrops = 1;
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "sync.txt", "landed-bytes"u8.ToArray(), FileMode.OpenOrCreate));
        Assert.Equal(1, ops.PendingSaveCount);

        drive.WriteFault = DriveFaultMode.None;
        drive.RemainingLostResponseDrops = 0;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        Assert.Equal(0, ops.PendingSaveCount);
        Assert.Single(drive.SnapshotLiveFiles());
        Assert.Equal("landed-bytes", Encoding.UTF8.GetString(file.Content));

        // A -> B -> A consecutive offline saves: latest A takes original path, B saved as conflict copy
        drive.WriteFault = DriveFaultMode.TransientHttpDrop;
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "sync.txt", "edit-A"u8.ToArray(), FileMode.OpenOrCreate));
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "sync.txt", "edit-B"u8.ToArray(), FileMode.OpenOrCreate));
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "sync.txt", "edit-A"u8.ToArray(), FileMode.OpenOrCreate));
        Assert.Equal(2, ops.PendingSaveCount);

        drive.WriteFault = DriveFaultMode.None;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        Assert.Equal(0, ops.PendingSaveCount);
        Assert.Equal("edit-A", Encoding.UTF8.GetString(file.Content));
        var conflict = Assert.Single(drive.SnapshotLiveFiles(), n => n.Id != file.Id);
        Assert.Equal("edit-B", Encoding.UTF8.GetString(conflict.Content));
    }

    // ---------------------------------------------------------------- 4. PlainDrive-Specific: Forbidden/Reserved Names & Duplicate fileId Isolation

    [Fact]
    public async Task PlainDrive_ForbiddenChars_And_ReservedDeviceNames_ConflictCopy_StaysCanonical()
    {
        EnsureRoot();
        var trickyDriveNames = new[]
        {
            "a:b?c*<d>|e.txt",
            "CON",
            "COM1.txt",
            "memo.",
            "memo\uFF0E",
            "trailing ",
            "literal\u2420"
        };

        using var drive = new FuzzMemoryDrive();
        var nodes = trickyDriveNames.Select(name => drive.AddFile(FuzzMemoryDrive.RootId, name, "base"u8.ToArray())).ToList();
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "codec"));
        using var provider = new DokanUsbDriveProvider(backend, "codec-vault", "PlainDriveCodec");
        var ops = provider.OperationsForTestingInternal;

        foreach (var node in nodes)
        {
            var winName = DriveNameCodec.ToWindowsName(node.Name);
            Assert.True(DriveNameCodec.IsCanonicalWindowsName(winName));

            // Offline edit -> remote edits same file -> flush must create a canonical conflict copy without ArgumentException
            drive.WriteFault = DriveFaultMode.TransientHttpDrop;
            var localEdit = Encoding.UTF8.GetBytes("local-" + node.Name);
            Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, winName, localEdit, FileMode.OpenOrCreate));
            drive.OverwriteRemote(node.Id, Encoding.UTF8.GetBytes("remote-" + node.Name));

            drive.WriteFault = DriveFaultMode.None;
            await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
            Assert.Equal(0, ops.PendingSaveCount);
        }

        var live = drive.SnapshotLiveFiles();
        Assert.Equal(trickyDriveNames.Length * 2, live.Count);
        foreach (var item in live)
        {
            var win = DriveNameCodec.ToWindowsName(item.Name);
            Assert.True(DriveNameCodec.IsCanonicalWindowsName(win), $"Non-canonical conflict name: '{item.Name}' -> '{win}'");
            Assert.Equal(item.Name, DriveNameCodec.ToDriveName(win));
        }
    }

    [Fact]
    public async Task PlainDrive_DuplicateFileIds_AreStrictlyIsolated_AcrossPendingRescueAndConflict()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        var dup1 = drive.AddFile(FuzzMemoryDrive.RootId, "report.txt", "dup1-v1"u8.ToArray(),
            createdUtc: new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc), id: "dup100001");
        var dup2 = drive.AddFile(FuzzMemoryDrive.RootId, "report.txt", "dup2-v1"u8.ToArray(),
            createdUtc: new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc), id: "dup200002");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "dups"));
        using var provider = new DokanUsbDriveProvider(backend, "dup-vault", "PlainDriveDup");
        var ops = provider.OperationsForTestingInternal;

        var dup2WinPath = $"report (~{dup2.Id[..8]}).txt";

        // 1) Edit dup2 offline, while dup1 is modified remotely -> flush updates ONLY dup2, leaves dup1 untouched!
        drive.WriteFault = DriveFaultMode.Transient503;
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, dup2WinPath, "dup2-v2-local"u8.ToArray(), FileMode.OpenOrCreate));
        drive.OverwriteRemote(dup1.Id, "dup1-v2-remote"u8.ToArray());

        drive.WriteFault = DriveFaultMode.None;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        Assert.Equal(0, ops.PendingSaveCount);
        Assert.Equal("dup1-v2-remote", Encoding.UTF8.GetString(dup1.Content));
        Assert.Equal("dup2-v2-local", Encoding.UTF8.GetString(dup2.Content));
        Assert.False(dup1.Trashed);
        Assert.False(dup2.Trashed);

        // 2) Edit dup2 offline, while dup1 is trashed remotely (so dup2 promotes to "report.txt") -> flush saves conflict copy and NEVER corrupts dup2!
        drive.WriteFault = DriveFaultMode.TransientHttpDrop;
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, dup2WinPath, "dup2-v3-rescued"u8.ToArray(), FileMode.OpenOrCreate));
        drive.TrashRemote(dup1.Id);

        drive.WriteFault = DriveFaultMode.None;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        Assert.Equal(0, ops.PendingSaveCount);
        Assert.False(dup2.Trashed);
        Assert.Contains(drive.SnapshotLiveFiles(), n => Encoding.UTF8.GetString(n.Content) == "dup2-v3-rescued");
        Assert.Empty(drive.PermanentDeletes);
    }

    [Fact]
    public async Task CachedParentPermanentlyDeleted_404_RescuesPendingNewAndExistingFiles_ToVaultRoot()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        var sub = drive.AddFolder(FuzzMemoryDrive.RootId, "shared-sub");
        var existing = drive.AddFile(sub.Id, "existing.txt", "v0-existing"u8.ToArray());

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "parent404"));
        using var provider = new DokanUsbDriveProvider(backend, "parent404-vault", "PlainDriveParent404");
        var ops = provider.OperationsForTestingInternal;

        // Warm caches for both root and shared-sub so parent folder remains cached when permanently removed.
        foreach (var dir in new[] { "\\", "\\shared-sub" })
        {
            var dirInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile(dir, DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, dirInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles(dir, out _, dirInfo));
            ops.Cleanup(dir, dirInfo);
            ops.CloseFile(dir, dirInfo);
        }

        var existingPayload = Encoding.UTF8.GetBytes("rescued-existing-edit-after-404");
        var brandNewPayload = Encoding.UTF8.GetBytes("rescued-new-file-after-404");

        // Enqueue both an existing-file edit and a brand-new file under the cached subfolder while offline.
        drive.WriteFault = DriveFaultMode.TransientHttpDrop;
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "shared-sub/existing.txt", existingPayload, FileMode.OpenOrCreate));
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "shared-sub/brandnew.txt", brandNewPayload, FileMode.Create));
        Assert.Equal(2, ops.PendingSaveCount);

        // Permanently delete/unshare the parent folder so ListAsync(sub.Id) returns HTTP 404.
        drive.DeletePermanentlyRemote(sub.Id);
        Assert.False(drive.Nodes.ContainsKey(sub.Id));
        Assert.False(drive.Nodes.ContainsKey(existing.Id));

        // Recover network and flush: both files must fall back directly to vault root without losing a single byte.
        drive.WriteFault = DriveFaultMode.None;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        Assert.Equal(0, ops.PendingSaveCount);
        Assert.False(ops.HasPendingSaves);
        var rootFiles = drive.SnapshotLiveFiles().Where(n => n.Parent == FuzzMemoryDrive.RootId).ToList();
        Assert.Equal(2, rootFiles.Count);
        Assert.Contains(rootFiles, n => n.Content.SequenceEqual(existingPayload));
        Assert.Contains(rootFiles, n => n.Content.SequenceEqual(brandNewPayload));
        Assert.Empty(drive.PermanentDeletes);
    }

    [Fact]
    public async Task VirtualGoogleDocShortcut_RejectsModifyingOpensWithAccessDenied_WithoutPendingSave()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        var sub = drive.AddFolder(FuzzMemoryDrive.RootId, "docs");
        var gdoc = drive.AddFile(sub.Id, "Plan", [],
            mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/plan123/edit");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, showGoogleDocsShortcuts: () => true, changesFolderOverride: Path.Combine(_root, "gdoc-ro"));
        using var provider = new DokanUsbDriveProvider(backend, "gdoc-ro-vault", "PlainDriveGdocRo");
        var ops = provider.OperationsForTestingInternal;

        var modifyingAttempts = new (DokanFileAccess Access, FileMode Mode)[]
        {
            (DokanFileAccess.GenericWrite, FileMode.Open),
            (DokanFileAccess.WriteData, FileMode.Open),
            (DokanFileAccess.AppendData, FileMode.Open),
            (DokanFileAccess.GenericAll, FileMode.Open),
            (DokanFileAccess.GenericWrite | DokanFileAccess.GenericRead, FileMode.OpenOrCreate),
            (DokanFileAccess.GenericRead, FileMode.Create),
            (DokanFileAccess.GenericRead, FileMode.Truncate),
            (DokanFileAccess.GenericRead, FileMode.CreateNew),
            (DokanFileAccess.GenericRead, FileMode.Append)
        };

        foreach (var (access, mode) in modifyingAttempts)
        {
            var info = new FakeFileInfo();
            var status = ops.CreateFile("\\docs\\Plan.url", access, FileShare.ReadWrite, mode, FileOptions.None, FileAttributes.Normal, info);
            Assert.Equal(DokanResult.AccessDenied, status);
            Assert.Null(info.Context);
        }

        Assert.False(ops.HasPendingSaves);
        Assert.Equal(0, ops.PendingSaveCount);
        Assert.Equal(1L, gdoc.Version);
        Assert.False(gdoc.Trashed);

        // Read-only open must continue to succeed.
        var readInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\docs\\Plan.url", DokanFileAccess.GenericRead, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readInfo));
        try
        {
            var buf = new byte[512];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\docs\\Plan.url", buf, out var bytesRead, 0, readInfo));
            Assert.True(bytesRead > 0);
            Assert.Contains("https://docs.google.com/document/d/plan123/edit", Encoding.UTF8.GetString(buf, 0, bytesRead));
        }
        finally
        {
            ops.Cleanup("\\docs\\Plan.url", readInfo);
            ops.CloseFile("\\docs\\Plan.url", readInfo);
        }
        Assert.False(ops.HasPendingSaves);
    }

    [Fact]
    public async Task PendingNewFile_WhenRemoteFolderCreatedWithSameName_SavesAsConflictCopy()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "folder-collision"));
        using var provider = new DokanUsbDriveProvider(backend, "folder-collision-vault", "PlainDriveFolderCollision");
        var ops = provider.OperationsForTestingInternal;

        var payload = Encoding.UTF8.GetBytes("brand-new-pending-file-content");

        // Create a new file while offline so it enters PendingSave with ExpectedEntry == null (createOnly).
        drive.WriteFault = DriveFaultMode.TransientHttpDrop;
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "proposal.txt", payload, FileMode.Create));
        Assert.Equal(1, ops.PendingSaveCount);

        // Meanwhile, a folder with the exact same name is created remotely on Google Drive.
        var remoteFolder = drive.AddFolder(FuzzMemoryDrive.RootId, "proposal.txt");

        // Recover network and flush: createOnly folder collision must throw StorageConflictException and save a conflict copy.
        drive.WriteFault = DriveFaultMode.None;
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        Assert.Equal(0, ops.PendingSaveCount);
        Assert.False(ops.HasPendingSaves);
        Assert.True(remoteFolder.IsFolder && !remoteFolder.Trashed);

        var conflictFile = Assert.Single(drive.SnapshotLiveFiles());
        Assert.Equal(FuzzMemoryDrive.RootId, conflictFile.Parent);
        Assert.NotEqual("proposal.txt", conflictFile.Name);
        Assert.StartsWith("proposal", conflictFile.Name, StringComparison.Ordinal);
        Assert.EndsWith(".txt", conflictFile.Name, StringComparison.Ordinal);
        Assert.Equal(payload, conflictFile.Content);
        Assert.Empty(drive.PermanentDeletes);
    }

    [Fact]
    public async Task AssignedConflictPath_WhenRemoteFolderCreatedWithSameName_ReassignsAndSavesConflictCopy()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        var original = drive.AddFile(FuzzMemoryDrive.RootId, "notes.txt", "v0-original"u8.ToArray());
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "assigned-folder-collision"));
        using var provider = new DokanUsbDriveProvider(backend, "assigned-folder-collision-vault", "PlainDriveAssignedCollision");
        var ops = provider.OperationsForTestingInternal;

        var localPayload = Encoding.UTF8.GetBytes("local-edit-must-survive-folder-collision");
        var remotePayload = Encoding.UTF8.GetBytes("remote-edit-at-original");

        // 1) Enqueue offline edit to notes.txt, then mutate notes.txt remotely so flush must save a conflict copy.
        drive.WriteFault = DriveFaultMode.TransientHttpDrop;
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "notes.txt", localPayload, FileMode.OpenOrCreate));
        Assert.Equal(1, ops.PendingSaveCount);
        drive.OverwriteRemote(original.Id, remotePayload);

        // 2) First conflict-copy upload attempt assigns AssignedConflictPath, then drops transiently before committing.
        string? assignedConflictDriveName = null;
        drive.WriteFault = DriveFaultMode.None;
        drive.OnBeforeUploadAsync = async (req, ct) =>
        {
            if (req.Content is MultipartContent mp)
            {
                var metaJson = await mp.First().ReadAsStringAsync(ct).ConfigureAwait(false);
                assignedConflictDriveName ??= (string?)JsonNode.Parse(metaJson)?["name"];
            }
            throw new HttpRequestException("simulated transient drop after AssignedConflictPath assigned");
        };

        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        drive.OnBeforeUploadAsync = null;

        Assert.False(string.IsNullOrEmpty(assignedConflictDriveName));
        Assert.NotEqual("notes.txt", assignedConflictDriveName);
        Assert.Equal(1, ops.PendingSaveCount);

        // 3) Before retry, a remote folder with the exact AssignedConflictPath name is created.
        var collidingFolder = drive.AddFolder(FuzzMemoryDrive.RootId, assignedConflictDriveName!);

        // 4) Retry flush: must clear colliding AssignedConflictPath, pick a fresh ConflictNames.Free name, and save 100%.
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        Assert.Equal(0, ops.PendingSaveCount);
        Assert.False(ops.HasPendingSaves);
        Assert.True(collidingFolder.IsFolder && !collidingFolder.Trashed);
        Assert.Equal(remotePayload, original.Content);

        var rescuedConflict = Assert.Single(drive.SnapshotLiveFiles(), n => n.Id != original.Id);
        Assert.Equal(FuzzMemoryDrive.RootId, rescuedConflict.Parent);
        Assert.NotEqual("notes.txt", rescuedConflict.Name);
        Assert.NotEqual(assignedConflictDriveName, rescuedConflict.Name);
        Assert.StartsWith("notes", rescuedConflict.Name, StringComparison.Ordinal);
        Assert.EndsWith(".txt", rescuedConflict.Name, StringComparison.Ordinal);
        Assert.Equal(localPayload, rescuedConflict.Content);
        Assert.Empty(drive.PermanentDeletes);
    }

    // ---------------------------------------------------------------- 5. B4, D2, D10, D8, B9 Verification

    [Fact]
    public async Task B4_D2_DokanReadConflictInvalidatesParent_And_RefreshNotifiesUpTo16Individually()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        var sub = drive.AddFolder(FuzzMemoryDrive.RootId, "docs");
        var file = drive.AddFile(sub.Id, "a.txt", "hello-world"u8.ToArray());
        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "b4d2"));

        // B4: ReadFile catching StorageFileChangedException invalidates parent directory cache
        var throwingBackend = new B4ThrowingBackend(backend);
        using var ops = new VaultDokanOperations(throwingBackend, "PlainDriveB4", CancellationToken.None, "b4-vault");
        var dirInfo = new FakeFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\docs", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, dirInfo));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\docs", out _, dirInfo));
        ops.Cleanup("\\docs", dirInfo);
        ops.CloseFile("\\docs", dirInfo);
        var listsBefore = ops.DirectoryListCalls;

        var readInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\docs\\a.txt", DokanFileAccess.GenericRead, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readInfo));
        throwingBackend.ThrowOnRead = true;
        Assert.Equal(DokanResult.SharingViolation, ops.ReadFile("\\docs\\a.txt", new byte[16], out _, 0, readInfo));
        ops.Cleanup("\\docs\\a.txt", readInfo);
        ops.CloseFile("\\docs\\a.txt", readInfo);

        // Next FindFiles on \docs must miss cache and call ListChildrenAsync again!
        var dirInfo2 = new FakeFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\docs", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, dirInfo2));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\docs", out _, dirInfo2));
        ops.Cleanup("\\docs", dirInfo2);
        ops.CloseFile("\\docs", dirInfo2);
        Assert.True(ops.DirectoryListCalls > listsBefore);

        // D2: <= 16 changed directories -> individual notifications; >= 17 -> root aggregate notification
        DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value = true;
        var notifiedPaths = new List<string>();
        DokanUsbDriveProvider.DirectoryUpdatedNotificationForTesting.Value = p => notifiedPaths.Add(p);
        using var d2Provider = new DokanUsbDriveProvider(throwingBackend, "d2-vault", "PlainDriveD2");
        // Set _mountedLetter via reflection is not needed if we test via NotifyDirectoryUpdated when mounted,
        // or test directly with ChangedDirectories returning 16 vs 17 directories while verifying mount point guard.
        var mountedField = typeof(DokanUsbDriveProvider).GetField("_mountedLetter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        mountedField.SetValue(d2Provider, 'Z');

        throwingBackend.NextChangedDirs = Enumerable.Range(1, 16).Select(i => $"dir{i}").ToArray();
        await d2Provider.RunRefreshTickAsync(CancellationToken.None);
        Assert.Equal(16, notifiedPaths.Count);
        Assert.Contains(@"Z:\dir1", notifiedPaths);
        Assert.Contains(@"Z:\dir16", notifiedPaths);

        notifiedPaths.Clear();
        throwingBackend.NextChangedDirs = Enumerable.Range(1, 17).Select(i => $"dir{i}").ToArray();
        await d2Provider.RunRefreshTickAsync(CancellationToken.None);
        Assert.Equal([@"Z:\"], notifiedPaths);
    }

    [Fact]
    public async Task D10_D8_B9_CloudFilesProvider_RescanOnAddDirFailure_SuppressError363_And_MidRoundPoll()
    {
        EnsureRoot();

        // D8: IsError363 matches signed unchecked((int)0x8007016B) only
        var err363 = new IOException("cloud file unsuccessful") { HResult = unchecked((int)0x8007016B) };
        var errOther = new IOException("other") { HResult = unchecked((int)0x80070005) };
        Assert.True(CloudFilesProvider.IsError363(err363));
        Assert.False(CloudFilesProvider.IsError363(errOther));

        // D10: AddLocalDirectoryAsync failure sets _rescanChanges = 1
        var syncRoot = Path.Combine(_root, "cf-d10");
        var movedSub = Path.Combine(syncRoot, "moved-folder");
        Directory.CreateDirectory(movedSub);
        var failingBackend = new SimpleStubBackend { FailAddDirectory = true };
        using (var cf = new CloudFilesProvider(syncRoot, failingBackend))
        {
            Assert.False(cf.RescanChangesPendingForTesting);
            await Assert.ThrowsAsync<IOException>(() => cf.AddLocalDirectoryForTestingAsync(movedSub));
            Assert.True(cf.RescanChangesPendingForTesting);
        }

        // D8 + B9: Error 363 does NOT enter _failedDirectories; long round polls change feed and queues unprocessed descendants
        var syncRootB9 = Path.Combine(_root, "cf-b9");
        Directory.CreateDirectory(Path.Combine(syncRootB9, "a"));
        Directory.CreateDirectory(Path.Combine(syncRootB9, "a", "child"));
        Directory.CreateDirectory(Path.Combine(syncRootB9, "b"));
        Directory.CreateDirectory(Path.Combine(syncRootB9, "c"));

        var b9Backend = new SimpleStubBackend { Throw363OnListDir = "b" };
        var feedCalls = 0;
        using (var cf = new CloudFilesProvider(syncRootB9, b9Backend)
        {
            ChangesInterval = TimeSpan.Zero,
            ChangedDirectories = _ =>
            {
                feedCalls++;
                return Task.FromResult<IReadOnlyCollection<string>?>(feedCalls switch
                {
                    1 => null,           // Initial full look
                    2 => ["a"],          // Mid-round poll: "a" changed -> prioritize "a" once & queue "a/child" if outside queue
                    _ => []
                });
            }
        })
        {
            Assert.True(await cf.FirstRefreshAsync());
            Assert.True(feedCalls >= 2);
            // D8: "b" failed with 0x8007016B so it must NOT be queued in _failedDirectories
            Assert.DoesNotContain("b", cf.FailedDirectoriesForTesting, StringComparer.OrdinalIgnoreCase);
        }
    }

    // ---------------------------------------------------------------- 6. PlainDrive HIGH Regressions (H1–H5)

    [Fact]
    public async Task H1_DuplicateNameHandleMoveAndReplace_BindsSourceObjectId_NeverTouchesPromotedSibling()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        var t0 = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var fileA = drive.AddFile(FuzzMemoryDrive.RootId, "report.txt", "from-A"u8.ToArray(), createdUtc: t0);
        var fileB = drive.AddFile(FuzzMemoryDrive.RootId, "report.txt", "from-B"u8.ToArray(), createdUtc: t0.AddMinutes(1));
        var dup2A = drive.AddFile(FuzzMemoryDrive.RootId, "dup2.txt", "dup2-A"u8.ToArray(), createdUtc: t0.AddMinutes(2));
        var dup2B = drive.AddFile(FuzzMemoryDrive.RootId, "dup2.txt", "dup2-B"u8.ToArray(), createdUtc: t0.AddMinutes(3));
        var target = drive.AddFile(FuzzMemoryDrive.RootId, "target.txt", "target-original"u8.ToArray(), createdUtc: t0.AddMinutes(4));

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "h1-dup-move"));
        using var provider = new DokanUsbDriveProvider(backend, "h1-vault", "PlainDriveH1");
        var ops = provider.OperationsForTestingInternal;

        // Open handle bound to fileA ("report.txt").
        var handleA = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\report.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, handleA));

        // Another device deletes fileA; fileB is now promoted to "report.txt".
        drive.TrashRemote(fileA.Id);

        // Renaming via handleA must fail safely and MUST NOT rename promoted fileB!
        var moveStatus = ops.MoveFile(@"\report.txt", @"\renamed.txt", replace: false, handleA);
        Assert.NotEqual(DokanResult.Success, moveStatus);
        ops.Cleanup(@"\report.txt", handleA);
        ops.CloseFile(@"\report.txt", handleA);

        Assert.Equal("report.txt", fileB.Name);
        Assert.False(fileB.Trashed);
        Assert.Equal("from-B"u8.ToArray(), fileB.Content);

        // Same scenario for Replace (replace: true) with dup2A / dup2B -> target.txt.
        var handleDup2A = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\dup2.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, handleDup2A));

        drive.TrashRemote(dup2A.Id);

        var replaceStatus = ops.MoveFile(@"\dup2.txt", @"\target.txt", replace: true, handleDup2A);
        Assert.NotEqual(DokanResult.Success, replaceStatus);
        ops.Cleanup(@"\dup2.txt", handleDup2A);
        ops.CloseFile(@"\dup2.txt", handleDup2A);

        Assert.Equal("dup2.txt", dup2B.Name);
        Assert.False(dup2B.Trashed);
        Assert.Equal("dup2-B"u8.ToArray(), dup2B.Content);
        Assert.False(target.Trashed);
        Assert.Equal("target-original"u8.ToArray(), target.Content);
    }

    [Fact]
    public async Task H2_MovedOutOfMountedScope_CurrentFileAndPendingFlush_NeverOverwriteMovedFile()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        var outsideFolder = drive.AddFolder(null!, "outside-mount");
        var original = drive.AddFile(FuzzMemoryDrive.RootId, "doc.txt", "v0-in-mount"u8.ToArray());

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "h2-moved-out"));
        using var provider = new DokanUsbDriveProvider(backend, "h2-vault", "PlainDriveH2");
        var ops = provider.OperationsForTestingInternal;

        // Prime cache with doc.txt inside mounted root.
        var initialEntry = await backend.CurrentFileAsync("doc.txt");
        Assert.NotNull(initialEntry);
        Assert.Equal(original.Id, initialEntry!.ObjectId);

        // Enqueue offline local edit targeting doc.txt.
        var localEdit = "v1-local-edit-must-not-touch-outside"u8.ToArray();
        drive.WriteFault = DriveFaultMode.TransientHttpDrop;
        Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "doc.txt", localEdit, FileMode.OpenOrCreate));
        Assert.Equal(1, ops.PendingSaveCount);

        // Another device moves original file out of the mounted root folder into an outside folder.
        drive.MoveRemote(original.Id, outsideFolder.Id);

        // Recover network:
        // 1) CurrentFileAsync must detect parent mismatch, invalidate cache, and return null.
        drive.WriteFault = DriveFaultMode.None;
        Assert.Null(await backend.CurrentFileAsync("doc.txt"));

        // 2) Direct expected-overwrite must reject with StorageConflictException rather than patching outside file.
        using (var directMs = new MemoryStream("should-not-overwrite-outside"u8.ToArray(), writable: false))
        {
            await Assert.ThrowsAsync<StorageConflictException>(() =>
                backend.PutVersionEntryAsync("doc.txt", directMs, initialEntry, DateTime.UtcNow));
        }
        Assert.Equal("v0-in-mount"u8.ToArray(), original.Content);
        Assert.Equal(outsideFolder.Id, original.Parent);

        // 3) Pending save flush must rescue localEdit inside RootId and leave outside file untouched.
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        Assert.Equal(0, ops.PendingSaveCount);
        Assert.Equal("v0-in-mount"u8.ToArray(), original.Content);
        Assert.Equal(outsideFolder.Id, original.Parent);

        var inMount = Assert.Single(drive.SnapshotLiveFiles(), n => n.Parent == FuzzMemoryDrive.RootId);
        Assert.Equal(localEdit, inMount.Content);
    }

    [Fact]
    public async Task H3_H4_TrySaveConflictCopy_ParentReplacedByFile_And_AssignedConflictParentGone_RescuesToRoot()
    {
        EnsureRoot();

        // H3: Parent folder P deleted and replaced by a regular file named P.
        {
            using var drive = new FuzzMemoryDrive();
            var folderP = drive.AddFolder(FuzzMemoryDrive.RootId, "P");
            var doc = drive.AddFile(folderP.Id, "doc.txt", "v0"u8.ToArray());

            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "h3-parent-file"));
            using var provider = new DokanUsbDriveProvider(backend, "h3-vault", "PlainDriveH3");
            var ops = provider.OperationsForTestingInternal;

            var localPayload = "h3-local-edit-parent-became-file"u8.ToArray();
            drive.WriteFault = DriveFaultMode.TransientHttpDrop;
            Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "P/doc.txt", localPayload, FileMode.OpenOrCreate));
            Assert.Equal(1, ops.PendingSaveCount);

            // Replace folder P with a regular file named P at root.
            drive.TrashRemote(doc.Id);
            drive.TrashRemote(folderP.Id);
            var regularFileP = drive.AddFile(FuzzMemoryDrive.RootId, "P", "regular-file-named-P"u8.ToArray());

            drive.WriteFault = DriveFaultMode.None;
            await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

            Assert.Equal(0, ops.PendingSaveCount);
            Assert.Equal("regular-file-named-P"u8.ToArray(), regularFileP.Content);
            var rescued = Assert.Single(drive.SnapshotLiveFiles(), n => n.Id != regularFileP.Id);
            Assert.Equal(FuzzMemoryDrive.RootId, rescued.Parent);
            Assert.Equal(localPayload, rescued.Content);
        }

        // H4: AssignedConflictPath already assigned under P2, then P2 is permanently deleted before retry.
        {
            using var drive = new FuzzMemoryDrive();
            var folderP2 = drive.AddFolder(FuzzMemoryDrive.RootId, "P2");
            var note = drive.AddFile(folderP2.Id, "note.txt", "v0-note"u8.ToArray());

            await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "h4-assigned-gone"));
            using var provider = new DokanUsbDriveProvider(backend, "h4-vault", "PlainDriveH4");
            var ops = provider.OperationsForTestingInternal;

            var localPayload = "h4-local-edit-assigned-parent-gone"u8.ToArray();
            drive.WriteFault = DriveFaultMode.TransientHttpDrop;
            Assert.Equal(DokanResult.Success, WriteAndCloseFile(ops, "P2/note.txt", localPayload, FileMode.OpenOrCreate));
            Assert.Equal(1, ops.PendingSaveCount);
            drive.OverwriteRemote(note.Id, "v1-remote-note"u8.ToArray());

            // First flush assigns AssignedConflictPath inside P2, then fails upload transiently.
            drive.WriteFault = DriveFaultMode.None;
            var sawConflictUpload = false;
            drive.OnBeforeUploadAsync = (_, _) =>
            {
                sawConflictUpload = true;
                throw new HttpRequestException("simulated drop after AssignedConflictPath assigned in P2");
            };
            await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
            drive.OnBeforeUploadAsync = null;
            Assert.True(sawConflictUpload);
            Assert.Equal(1, ops.PendingSaveCount);

            // Permanently delete P2 before retry.
            drive.DeletePermanentlyRemote(folderP2.Id);

            // Retry flush must clear AssignedConflictPath and rescue directly to RootId.
            await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
            Assert.Equal(0, ops.PendingSaveCount);
            var rescued = Assert.Single(drive.SnapshotLiveFiles());
            Assert.Equal(FuzzMemoryDrive.RootId, rescued.Parent);
            Assert.Equal(localPayload, rescued.Content);
        }
    }

    [Fact]
    public async Task H5_EnsureDirectoryCreateFolder404_ConvertsToStorageItemGone_AndRescuesToRoot()
    {
        EnsureRoot();
        using var drive = new FuzzMemoryDrive();
        var parentA = drive.AddFolder(FuzzMemoryDrive.RootId, "parentA");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), FuzzMemoryDrive.RootId, changesFolderOverride: Path.Combine(_root, "h5-createfolder-404"));
        using var provider = new DokanUsbDriveProvider(backend, "h5-vault", "PlainDriveH5");
        var ops = provider.OperationsForTestingInternal;

        // Warm caches for root and parentA so EnsureDirectoryCoreAsync resolves parentA and attempts CreateFolderAsync("newsub").
        await backend.ListChildrenNowAsync("");
        await backend.ListChildrenNowAsync("parentA");

        // Permanently delete parentA so POST /files (CreateFolderAsync under parentA.Id) returns HTTP 404.
        drive.DeletePermanentlyRemote(parentA.Id);

        // 1) Backend must convert CreateFolderAsync HTTP 404 into StorageItemGoneException.
        using (var directMs = new MemoryStream("probe"u8.ToArray(), writable: false))
        {
            await Assert.ThrowsAsync<StorageItemGoneException>(() =>
                backend.PutVersionEntryAsync("parentA/newsub/probe.txt", directMs, expected: null, DateTime.UtcNow));
        }

        // 2) Full Dokan cleanup path: re-create parentA, warm cache, enqueue offline write to parentA/sub2/data.txt,
        //    then permanently delete parentA before flush -> must rescue plaintext to RootId without zeroing/losing data!
        var parentB = drive.AddFolder(FuzzMemoryDrive.RootId, "parentB");
        var subB = drive.AddFolder(parentB.Id, "subB");
        await backend.ListChildrenNowAsync("");
        await backend.ListChildrenNowAsync("parentB");
        await backend.ListChildrenNowAsync("parentB/subB");

        var payload = "h5-must-survive-createfolder-404"u8.ToArray();
        var handle = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\parentB\subB\data.txt", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Create, FileOptions.None, FileAttributes.Normal, handle));
        Assert.Equal(DokanResult.Success, ops.WriteFile(@"\parentB\subB\data.txt", payload, out var written, 0, handle));
        Assert.Equal(payload.Length, written);

        // Delete parentB & subB permanently right before Cleanup commits, forcing 404 on parent/folder creation!
        drive.DeletePermanentlyRemote(parentB.Id);
        ops.Cleanup(@"\parentB\subB\data.txt", handle);
        ops.CloseFile(@"\parentB\subB\data.txt", handle);

        // Flush any remaining pending save and verify data was rescued cleanly to RootId.
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        Assert.Equal(0, ops.PendingSaveCount);
        var rescued = Assert.Single(drive.SnapshotLiveFiles());
        Assert.Equal(FuzzMemoryDrive.RootId, rescued.Parent);
        Assert.Equal(payload, rescued.Content);
    }

    private sealed class B4ThrowingBackend(IVaultBackend inner) : IVaultBackend
    {
        public bool ThrowOnRead;
        public IReadOnlyCollection<string>? NextChangedDirs = [];
        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken ct = default) => inner.ListChildrenAsync(directory, ct);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken ct = default) => inner.ListChildrenNowAsync(directory, ct);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken ct = default) => inner.OpenReadAsync(vaultPath, expectedSize, ct);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken ct = default) =>
            ThrowOnRead ? throw new StorageFileChangedException(vaultPath) : inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, ct);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken ct = default) => inner.ReadFileAsync(vaultPath, destination, ct);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken ct = default) =>
            ThrowOnRead ? throw new StorageFileChangedException(vaultPath) : inner.ReadRangeAsync(vaultPath, offset, destination, ct);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken ct = default) => inner.PutFileAsync(vaultPath, plaintext, ct);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken ct = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, ct);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken ct = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, ct);
        public Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken ct = default) => inner.PutVersionEntryAsync(vaultPath, plaintext, expected, modifiedUtc, ct);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken ct = default) => inner.AddDirectoryAsync(vaultPath, ct);
        public Task DeleteAsync(string vaultPath, CancellationToken ct = default) => inner.DeleteAsync(vaultPath, ct);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken ct = default) => inner.MoveAsync(oldPath, newPath, ct);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken ct = default) => inner.CurrentFileAsync(vaultPath, ct);
        public Task<IReadOnlyCollection<string>?> ChangedDirectoriesAsync(CancellationToken ct = default) => Task.FromResult(NextChangedDirs);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SimpleStubBackend : IVaultBackend
    {
        public bool FailAddDirectory;
        public string? Throw363OnListDir;
        public VaultIndex Index { get; } = new();
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken ct = default)
        {
            if (Throw363OnListDir is not null && string.Equals(directory, Throw363OnListDir, StringComparison.OrdinalIgnoreCase))
                throw new IOException("ERROR_CLOUD_FILE_UNSUCCESSFUL") { HResult = unchecked((int)0x8007016B) };
            return Task.FromResult<IReadOnlyList<VaultEntry>>([]);
        }
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken ct = default) => Task.FromResult(0);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken ct = default) => Task.CompletedTask;
        public Task AddDirectoryAsync(string vaultPath, CancellationToken ct = default) =>
            FailAddDirectory ? throw new IOException("simulated add dir failure") : Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken ct = default) => Task.FromResult(true);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken ct = default) => Task.FromResult<VaultEntry?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
