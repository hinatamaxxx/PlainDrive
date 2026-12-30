using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// Red-to-green regression and fast differential conformance suite for PlainDrive Lean Formal Optimization
/// (Part 1: 9 bugs + Part 2/3 state minimization &amp; sister-prompt revival + Part 4 exhaustive BMP &amp; SyncState/SyncDecision checks).
/// </summary>
[MeaningfulVerification(VerificationTier.Gate, zone: "Z1_MathAndCodec")]
public sealed partial class LeanFormalOptimizationRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "lean-opt-reg-" + Guid.NewGuid().ToString("N")[..8]);

    public LeanFormalOptimizationRegressionTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        FileHandles.AttributeTagExForTesting.Value = null;
        StoreLicense.LicensedForTesting.Value = null;
        StoreLicense.ResetForTesting();
        AppSettings.PathForTesting.Value = null;
        GoogleAuth.ClientFileForTesting.Value = null;
        GoogleAuth.SisterClientCandidatesForTesting.Value = null;
        GoogleAuth.VerifyClientForTesting.Value = null;
        CryptDriveWindow.EnableStandaloneClosePromptForTesting.Value = false;
        Dialogs.ShowForTesting = null;
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // ---------------------------------------------------------------- Lightweight STA Dispatcher for TransferQueue tests

    private sealed class StaDispatcherHost : IDisposable
    {
        private readonly Thread _thread;
        public Dispatcher Dispatcher { get; }

        public StaDispatcherHost()
        {
            using var ready = new ManualResetEventSlim();
            Dispatcher? created = null;
            _thread = new Thread(() =>
            {
                created = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            });
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.IsBackground = true;
            _thread.Start();
            ready.Wait();
            Dispatcher = created!;
        }

        public void Dispose()
        {
            Dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    // ---------------------------------------------------------------- Shared Fake Drive Handler

    private sealed partial class MiniFakeDrive : HttpMessageHandler
    {
        public const string RootId = "root-lean-001";

        public sealed class Node
        {
            public required string Id;
            public required string Name;
            public required string MimeType;
            public string? Parent;
            public byte[] Content = [];
            public DateTime Created = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            public DateTime Modified = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            public string? WebViewLink;
            public bool Trashed;
            public long Version = 1;
            public bool IsFolder => string.Equals(MimeType, DriveApi.FolderType, StringComparison.Ordinal);
        }

        public readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);
        public readonly List<string> TrashedIds = [];
        private int _nextId;

        public MiniFakeDrive()
        {
            Nodes[RootId] = new Node { Id = RootId, Name = "My Drive", MimeType = DriveApi.FolderType };
        }

        public DriveApi CreateApi() => new(_ => Task.FromResult("token"), this)
        {
            RetryDelay = TimeSpan.FromMilliseconds(1)
        };

        public Node AddFolder(string parentId, string name, DateTime? createdUtc = null, string? id = null)
        {
            var node = new Node
            {
                Id = id ?? $"d{Interlocked.Increment(ref _nextId):D6}",
                Name = name,
                MimeType = DriveApi.FolderType,
                Parent = parentId,
                Created = createdUtc ?? DateTime.UtcNow,
                Modified = createdUtc ?? DateTime.UtcNow
            };
            Nodes[node.Id] = node;
            return node;
        }

        public Node AddFile(string parentId, string name, byte[] content, DateTime? createdUtc = null, string? id = null, string mimeType = "application/octet-stream", string? webViewLink = null)
        {
            var node = new Node
            {
                Id = id ?? $"f{Interlocked.Increment(ref _nextId):D6}",
                Name = name,
                MimeType = mimeType,
                Parent = parentId,
                Content = content,
                Created = createdUtc ?? DateTime.UtcNow,
                Modified = createdUtc ?? DateTime.UtcNow,
                WebViewLink = webViewLink
            };
            Nodes[node.Id] = node;
            return node;
        }

        private static JsonObject ToJson(Node node)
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
                ["md5Checksum"] = isBinary ? Convert.ToHexString(MD5.HashData(node.Content)).ToLowerInvariant() : null,
                ["version"] = node.Version.ToString(),
                ["webViewLink"] = node.WebViewLink
            };
        }

        private static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

        [GeneratedRegex("'(?<parent>[^']+)' in parents")]
        private static partial Regex ParentRegex();

        [GeneratedRegex(" and name = '(?<name>(?:[^'\\\\]|\\\\.)*)'")]
        private static partial Regex NameRegex();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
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
                    return Json(new JsonObject { ["files"] = new JsonArray(list) });
                }

                var prefix = "/drive/v3/files/";
                var idx = path.IndexOf(prefix, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var rest = path[(idx + prefix.Length)..];
                    var slash = rest.IndexOf('/');
                    var id = Uri.UnescapeDataString(slash < 0 ? rest : rest[..slash]);
                    if (id == "root") id = RootId;
                    if (!Nodes.TryGetValue(id, out var node))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);

                    if (request.Method == HttpMethod.Get)
                    {
                        if (string.Equals(query["alt"], "media", StringComparison.Ordinal))
                        {
                            var range = request.Headers.Range?.Ranges.FirstOrDefault();
                            var from = range?.From ?? 0;
                            if (from >= node.Content.Length)
                                return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                            var to = Math.Min(node.Content.Length - 1, range?.To ?? (node.Content.Length - 1));
                            var slice = node.Content.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
                            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, node.Content.Length);
                            return resp;
                        }
                        return Json(ToJson(node));
                    }

                    if (request.Method == HttpMethod.Patch && body is not null)
                    {
                        var patch = JsonNode.Parse(body)!.AsObject();
                        if (patch["trashed"] is { } t && t.GetValue<bool>())
                        {
                            node.Trashed = true;
                            TrashedIds.Add(node.Id);
                        }
                        node.Version++;
                        return Json(ToJson(node));
                    }
                }
            }

            throw new NotSupportedException($"Unhandled fake drive request: {request.Method} {uri}");
        }
    }

    // ---------------------------------------------------------------- 1. M2-B2: Exhaustive BMP 65,536 + reserved device parity

    [Fact]
    public void M2_B2_DriveNameCodec_bijects_entire_BMP_including_44_invisible_controls_and_reserved_device_parity()
    {
        // Exhaustive BMP check: every non-surrogate code point 0x0001..0xFFFF (63,487 chars) must round-trip, be Windows-safe,
        // and produce strictly collision-free Windows names.
        var encodedSingleChars = new HashSet<string>(65536, StringComparer.Ordinal);
        var failures = new List<string>();
        for (var code = 0x0001; code <= 0xFFFF; code++)
        {
            if (code is >= 0xD800 and <= 0xDFFF) continue;
            var ch = (char)code;
            var single = ch.ToString();
            var win = DriveNameCodec.ToWindowsName(single);
            if (!DriveNameCodec.IsSafeName(win))
            {
                failures.Add($"U+{code:X4} not safe: {win}");
                if (failures.Count >= 10) break;
            }
            if (!string.Equals(DriveNameCodec.ToDriveName(win), single, StringComparison.Ordinal))
            {
                failures.Add($"U+{code:X4} round-trip mismatch");
                if (failures.Count >= 10) break;
            }
            if (!encodedSingleChars.Add(win))
            {
                failures.Add($"U+{code:X4} collided with another BMP char on '{win}'");
                if (failures.Count >= 10) break;
            }

            // For all 44 invisible controls, ASCII controls/forbidden chars, Quote, and edge characters, also verify head/mid/tail positions.
            if (code <= 0x009F || ch == DriveNameCodec.Quote || DriveNameCodec.IsBidiControl(ch) || ch is '\uFF0E' or '\u2420')
            {
                foreach (var sample in new[] { $"{ch}head.xlsx", $"mid{ch}name.xlsx", $"tail{ch}" })
                {
                    var sampleWin = DriveNameCodec.ToWindowsName(sample);
                    if (!DriveNameCodec.IsSafeName(sampleWin) || !string.Equals(DriveNameCodec.ToDriveName(sampleWin), sample, StringComparison.Ordinal))
                    {
                        failures.Add($"Positional U+{code:X4} failed on '{sample}'");
                        if (failures.Count >= 10) break;
                    }
                }
            }
            if (failures.Count >= 10) break;
        }
        Assert.Empty(failures);
        Assert.Equal(65535 - 2048, encodedSingleChars.Count);

        // Reserved device name parity, Quote runs, and invisible-control escape parity: strict bijection + zero collisions.
        var q = DriveNameCodec.Quote;
        string[] parityInputs =
        [
            "CON",
            $"{q}CON",
            $"{q}{q}CON",
            $"{q}{q}{q}CON",
            "CON.txt",
            $"{q}CON.txt",
            "PRN",
            "AUX",
            "NUL",
            "CONIN$",
            "CONOUT$",
            "COM1",
            "COM\u00B9",
            "LPT\u00B9",
            $"{q}LPT\u00B9",
            $"{q}u200E",
            $"{q}{q}u200E",
            "\u200E",
            "\u200E見積.xlsx",
            $"{q}u200E見積.xlsx",
            "\u0085report.txt",
            $"{q}u0085report.txt",
            ".",
            "..",
            "．",
            $"{q}．",
            " ",
            "␠",
            $"{q}␠"
        ];
        var parityEncoded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in parityInputs)
        {
            var win = DriveNameCodec.ToWindowsName(raw);
            Assert.True(DriveNameCodec.IsSafeName(win), $"Not safe: '{raw}' -> '{win}'");
            Assert.Equal(raw, DriveNameCodec.ToDriveName(win));
            Assert.True(parityEncoded.Add(win), $"Collision on '{raw}' -> '{win}'");
        }

        // Lowercase or out-of-set escapes must NOT be decoded as controls (canonical uniqueness).
        Assert.False(DriveNameCodec.IsCanonicalWindowsName($"{q}u200e"));
        Assert.False(DriveNameCodec.IsCanonicalWindowsName($"{q}u0041"));
        Assert.True(DriveNameCodec.IsCanonicalWindowsName($"{q}u200E"));
        Assert.True(DriveNameCodec.IsCanonicalWindowsName($"{q}u0085"));
    }

    [Fact]
    public async Task M2_B2_SaveToPc_does_not_drop_files_with_LRM_or_C1_control_characters()
    {
        var drive = new MiniFakeDrive();
        var folder = drive.AddFolder(MiniFakeDrive.RootId, "案件", id: "fld-b2");
        var payload = "sheet-bytes"u8.ToArray();
        drive.AddFile(folder.Id, "\u200E2024/01/05 見積.xlsx", payload, id: "file-lrm");
        drive.AddFile(folder.Id, "制御\u0085文字.txt", "c1-bytes"u8.ToArray(), id: "file-c1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", changesFolderOverride: Path.Combine(_root, "changes-b2"));
        await using var fs = new PassthroughVaultFileSystem("v-b2", "My Drive", backend, ownsBackend: false);
        var rootItems = await fs.ListAsync("");
        var folderItem = Assert.Single(rootItems, i => i.Name == "案件");

        var dest = Directory.CreateDirectory(Path.Combine(_root, "saved-b2")).FullName;
        using var sta = new StaDispatcherHost();
        var queue = new TransferQueue(sta.Dispatcher);
        var job = sta.Dispatcher.Invoke(() => queue.SaveToPc(fs, [folderItem], dest));
        await job.Finished;

        Assert.Equal(TransferState.Completed, job.State);
        var savedFiles = Directory.GetFiles(Path.Combine(dest, "案件"));
        Assert.Equal(2, savedFiles.Length);
        Assert.Contains(savedFiles, f => File.ReadAllBytes(f).SequenceEqual(payload));
    }

    // ---------------------------------------------------------------- 2. M2-B1: Hidden Google Docs folder protection in CFAPI

    [Fact]
    public async Task M2_B1_CloudFilesProvider_protects_folders_containing_hidden_Google_Docs_or_shortcuts_while_deleting_empty_ones()
    {
        var drive = new MiniFakeDrive();
        var docsOnly = drive.AddFolder(MiniFakeDrive.RootId, "DocsOnly", id: "fld-docs");
        var hiddenDoc = drive.AddFile(docsOnly.Id, "SecretPlan", [], id: "doc-hidden",
            mimeType: "application/vnd.google-apps.document",
            webViewLink: "https://docs.google.com/document/d/doc-hidden/edit");

        var nestedParent = drive.AddFolder(MiniFakeDrive.RootId, "NestedHidden", id: "fld-nested");
        var nestedSub = drive.AddFolder(nestedParent.Id, "Sub", id: "fld-nested-sub");
        var nestedShortcut = drive.AddFile(nestedSub.Id, "Link", [], id: "sc-hidden",
            mimeType: DriveNameCodec.ShortcutMimeType);

        var trulyEmpty = drive.AddFolder(MiniFakeDrive.RootId, "TrulyEmpty", id: "fld-empty");
        var visibleFolder = drive.AddFolder(MiniFakeDrive.RootId, "VisibleOnly", id: "fld-visible");
        var visibleFile = drive.AddFile(visibleFolder.Id, "readme.txt", "ok"u8.ToArray(), id: "file-vis");

        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "sync-b1")).FullName;
        var docsLocal = Directory.CreateDirectory(Path.Combine(syncRoot, "DocsOnly")).FullName;
        var nestedLocal = Directory.CreateDirectory(Path.Combine(syncRoot, "NestedHidden")).FullName;
        var emptyLocal = Directory.CreateDirectory(Path.Combine(syncRoot, "TrulyEmpty")).FullName;
        var visibleLocal = Directory.CreateDirectory(Path.Combine(syncRoot, "VisibleOnly")).FullName;
        File.WriteAllText(Path.Combine(visibleLocal, "readme.txt"), "ok");

        await using var backend = new PassthroughDriveBackend(
            drive.CreateApi(), "root", showGoogleDocsShortcuts: () => false,
            changesFolderOverride: Path.Combine(_root, "changes-b1"));
        using var provider = new CloudFilesProvider(syncRoot, backend)
        {
            VaultId = "v-b1",
            BaselineFile = Path.Combine(_root, "b1.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };

        // Folder with hidden Google Doc: locally empty so NOTIFY_DELETE proceeds without blocking rd /s,
        // then CompleteDeleteAsync -> DeleteEmptyDirectoryAsync inspects live Drive children and MUST NOT trash!
        Assert.Equal(0u, (uint)await provider.DeleteDecisionAsync(docsLocal, undelete: false));
        Directory.Delete(docsLocal);
        Assert.False(await provider.CompleteDeleteAsync(docsLocal, isDirectory: true));
        Assert.False(docsOnly.Trashed);
        Assert.False(hiddenDoc.Trashed);

        // Folder with nested hidden Drive shortcut must NOT be trashed in CompleteDeleteAsync either.
        Assert.Equal(0u, (uint)await provider.DeleteDecisionAsync(nestedLocal, undelete: false));
        Directory.Delete(nestedLocal);
        Assert.False(await provider.CompleteDeleteAsync(nestedLocal, isDirectory: true));
        Assert.False(nestedParent.Trashed);
        Assert.False(nestedSub.Trashed);
        Assert.False(nestedShortcut.Trashed);

        // Non-empty visible folder with local children is rejected immediately in NOTIFY_DELETE with STATUS_DIRECTORY_NOT_EMPTY.
        var visStatus = await provider.DeleteDecisionAsync(visibleLocal, undelete: false);
        Assert.Equal(0xC0000101u, (uint)visStatus);
        Assert.False(visibleFolder.Trashed);
        Assert.False(visibleFile.Trashed);

        // Truly empty folder: NOTIFY_DELETE pre-validates without trashing yet; NOTIFY_DELETE_COMPLETION trashes after NTFS removes it.
        var emptyStatus = await provider.DeleteDecisionAsync(emptyLocal, undelete: false);
        Assert.Equal(0u, (uint)emptyStatus);
        Assert.False(trulyEmpty.Trashed);
        Directory.Delete(emptyLocal);
        Assert.True(await provider.CompleteDeleteAsync(emptyLocal, isDirectory: true));
        Assert.True(trulyEmpty.Trashed);
    }

    // ---------------------------------------------------------------- 3. M2-B3: Duplicate promotion bulk delete bound to fileId

    [Fact]
    public async Task M2_B3_DeleteVersionAsync_deletes_all_promoted_duplicates_and_rejects_moved_or_modified_target()
    {
        var drive = new MiniFakeDrive();
        var t1 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc);

        var a = drive.AddFile(MiniFakeDrive.RootId, "README", "A"u8.ToArray(), createdUtc: t1, id: "idA00001");
        var b = drive.AddFile(MiniFakeDrive.RootId, "README", "B"u8.ToArray(), createdUtc: t2, id: "idB00002");
        var c = drive.AddFile(MiniFakeDrive.RootId, "README", "C"u8.ToArray(), createdUtc: t3, id: "idC00003");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), "root", changesFolderOverride: Path.Combine(_root, "changes-b3"));
        var listed = await backend.ListChildrenAsync("");
        var entryA = Assert.Single(listed, e => e.ObjectId == a.Id);
        var entryB = Assert.Single(listed, e => e.ObjectId == b.Id);
        var entryC = Assert.Single(listed, e => e.ObjectId == c.Id);

        Assert.Equal("README", entryA.Path);
        Assert.Contains(b.Id, entryB.Path, StringComparison.Ordinal);
        Assert.Contains(c.Id, entryC.Path, StringComparison.Ordinal);

        Assert.True(await backend.DeleteVersionAsync(entryA.Path, entryA.Revision!));
        Assert.True(await backend.DeleteVersionAsync(entryB.Path, entryB.Revision!));
        Assert.True(await backend.DeleteVersionAsync(entryC.Path, entryC.Revision!));

        Assert.True(a.Trashed);
        Assert.True(b.Trashed);
        Assert.True(c.Trashed);

        // Negative cases: moved to another folder or modified remotely must return false and NOT trash.
        var archive = drive.AddFolder(MiniFakeDrive.RootId, "Archive", createdUtc: t1, id: "arch-b3");
        var d1 = drive.AddFile(MiniFakeDrive.RootId, "DUP", "1"u8.ToArray(), createdUtc: t1, id: "idD00001");
        var d2 = drive.AddFile(MiniFakeDrive.RootId, "DUP", "2"u8.ToArray(), createdUtc: t2, id: "idD00002");
        var d3 = drive.AddFile(MiniFakeDrive.RootId, "DUP", "3"u8.ToArray(), createdUtc: t3, id: "idD00003");

        var listed2 = await backend.ListChildrenNowAsync("");
        var eD1 = Assert.Single(listed2, e => e.ObjectId == d1.Id);
        var eD2 = Assert.Single(listed2, e => e.ObjectId == d2.Id);
        var eD3 = Assert.Single(listed2, e => e.ObjectId == d3.Id);

        Assert.True(await backend.DeleteVersionAsync(eD1.Path, eD1.Revision!));
        d2.Parent = archive.Id;
        d3.Content = "3-edited"u8.ToArray();
        d3.Version++;

        Assert.False(await backend.DeleteVersionAsync(eD2.Path, eD2.Revision!));
        Assert.False(d2.Trashed);

        Assert.False(await backend.DeleteVersionAsync(eD3.Path, eD3.Revision!));
        Assert.False(d3.Trashed);
    }

    // ---------------------------------------------------------------- 4. M1-1: File deletion never deletes same-named remote folder

    private sealed class RecordingDeleteBackend : IVaultBackend
    {
        public VaultIndex Index { get; } = new();
        public int DeleteAsyncCalls { get; private set; }
        public int DeleteDirectoryCalls { get; private set; }
        public int DeleteVersionCalls { get; private set; }

        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VaultEntry>>([]);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            DeleteAsyncCalls++;
            return Task.CompletedTask;
        }
        public Task<bool> DeleteDirectoryFromSyncRootAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            DeleteDirectoryCalls++;
            return Task.FromResult(true);
        }
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default)
        {
            DeleteVersionCalls++;
            // Simulate remote folder replaced the file: expected file version no longer exists.
            return Task.FromResult(false);
        }
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.FromResult<VaultEntry?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task M1_1_DeleteDecision_for_file_does_not_delete_same_named_remote_folder()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "sync-m11")).FullName;
        var localFile = Path.Combine(syncRoot, "notes");
        File.WriteAllText(localFile, "local-file");

        await using var backend = new RecordingDeleteBackend();
        // Remote Index now says "notes" is a directory (e.g. replaced remotely after listing).
        backend.Index.Entries["notes"] = new VaultEntry("notes", IsDirectory: true, 0, DateTimeOffset.UtcNow, Revision: null, ObjectId: "folder-notes");

        using var provider = new CloudFilesProvider(syncRoot, backend)
        {
            VaultId = "v-m11",
            BaselineFile = Path.Combine(_root, "m11.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };
        provider.SyncState.SetBaseline("notes", new SyncBaseline("v-m11", "old-file-id", "rev-old", "AABB", 10, "fid-1"), flushNow: true);

        // Callback explicitly reports file (isDirectoryFromCallback: false): pre-validation succeeds without deleting yet,
        // and CompleteDeleteAsync after local removal takes the version-checked file path, NOT folder delete.
        var decision = await provider.DeleteDecisionAsync(localFile, undelete: false, isDirectoryFromCallback: false);
        Assert.Equal(0u, (uint)decision);
        Assert.Equal(0, backend.DeleteVersionCalls);
        File.Delete(localFile);
        await provider.CompleteDeleteAsync(localFile, isDirectory: false);

        Assert.Equal(0, backend.DeleteDirectoryCalls);
        Assert.Equal(0, backend.DeleteAsyncCalls);
        Assert.Equal(1, backend.DeleteVersionCalls);
    }

    // ---------------------------------------------------------------- 5. M1-2 + Tombstone + 200-seed SyncState homomorphism

    [Fact]
    public void M1_2_SyncState_duplicate_Move_and_Tombstone_non_overwrite_while_Unread()
    {
        var syncFile = Path.Combine(_root, "tombstone.sync");
        using (var seed = new SyncState(syncFile, "v-m12", flushDelay: TimeSpan.Zero))
        {
            seed.SetBaseline("a.txt", new SyncBaseline("v-m12", "obj-a", "rev-a", "AA", 1, "fid-a"), flushNow: true);
            seed.SetCopy("a.txt", new KeptCopy("a (copy).txt", "AA", 1, "cobj-a", "crev-a"), flushNow: true);
        }

        using var locker = new FileStream(syncFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var state = new SyncState(syncFile, "v-m12", flushDelay: TimeSpan.Zero);
        Assert.Equal(RecordRead.Unread, state.State);

        var bBaseline = new SyncBaseline("v-m12", "obj-b", "rev-b", "BB", 2, "fid-b");
        var bCopy = new KeptCopy("b (copy).txt", "BB", 2, "cobj-b", "crev-b");

        // Tombstone non-overwrite: Forget("a.txt") -> Set("b.txt", vB) -> Move("a.txt", "b.txt") MUST keep vB at "b.txt"!
        state.ForgetBaselines("a.txt");
        state.RemoveCopy("a.txt");
        state.SetBaseline("b.txt", bBaseline);
        state.SetCopy("b.txt", bCopy);
        state.Move("a.txt", "b.txt");

        // Duplicate Move("c.txt", "d.txt") while Unread must be idempotent and preserve pending baseline.
        var cBaseline = new SyncBaseline("v-m12", "obj-c", "rev-c", "CC", 3, "fid-c");
        state.SetBaseline("c.txt", cBaseline);
        state.Move("c.txt", "d.txt");
        state.Move("c.txt", "d.txt");

        // P2-10: Forget("e.txt") -> Move("d.txt", "e.txt") must place cBaseline at "e.txt".
        state.ForgetBaselines("e.txt");
        state.Move("d.txt", "e.txt");

        locker.Dispose();
        state.Flush();

        Assert.Equal(RecordRead.Read, state.State);
        Assert.True(state.TryGetKnownBaseline("a.txt", out var aAfter));
        Assert.Null(aAfter);
        Assert.True(state.TryGetKnownBaseline("b.txt", out var bAfter));
        Assert.Equal(bBaseline, bAfter);
        Assert.True(state.TryGetCopy("b.txt", out var bCopyAfter));
        Assert.Equal(bCopy, bCopyAfter);
        Assert.True(state.TryGetKnownBaseline("e.txt", out var eAfter));
        Assert.Equal(cBaseline, eAfter);
    }

    [Fact]
    public void M1_2_SyncState_Unread_CatchUp_equals_Direct_across_200_random_seeds_times_30_steps()
    {
        string[] paths = ["a", "b", "c", "dir", "dir2", "dir/x", "dir/y", "dir2/x", "dir2/y"];
        var initBaseA = new SyncBaseline("v-fuzz", "init-a", "r0", "00", 10, "fa");
        var initBaseDx = new SyncBaseline("v-fuzz", "init-dx", "r0", "01", 20, "fdx");
        var initCopyA = new KeptCopy("a (c)", "00", 10, "ca", "r0");
        var initCopyDx = new KeptCopy("dir/x (c)", "01", 20, "cdx", "r0");

        // 1. Fast pure-memory homomorphic replay check: 200 seeds x 30 steps through the exact production ApplyOp + RecordOpInto.
        for (var seed = 0; seed < 200; seed++)
        {
            var rng = new Random(seed * 7919 + 17);
            var directBaselines = new Dictionary<string, SyncBaseline>(StringComparer.OrdinalIgnoreCase) { ["a"] = initBaseA, ["dir/x"] = initBaseDx };
            var directCopies = new Dictionary<string, KeptCopy>(StringComparer.OrdinalIgnoreCase) { ["a"] = initCopyA, ["dir/x"] = initCopyDx };
            var unreadDiskBaselines = new Dictionary<string, SyncBaseline>(directBaselines, StringComparer.OrdinalIgnoreCase);
            var unreadDiskCopies = new Dictionary<string, KeptCopy>(directCopies, StringComparer.OrdinalIgnoreCase);
            var pendingLog = new List<SyncState.PendingOp>(32);

            for (var step = 0; step < 30; step++)
            {
                var p1 = paths[rng.Next(paths.Length)];
                SyncState.PendingOp op;
                switch (rng.Next(6))
                {
                    case 0:
                        op = new SyncState.PendingOp(SyncState.PendingOpKind.SetBaseline, p1,
                            Baseline: new SyncBaseline("v-fuzz", $"o-{seed}-{step}", $"r-{step}", $"S{step:D2}", step + 1, $"f-{step}"));
                        break;
                    case 1:
                        op = new SyncState.PendingOp(SyncState.PendingOpKind.RemoveBaseline, p1);
                        break;
                    case 2:
                        op = new SyncState.PendingOp(SyncState.PendingOpKind.ForgetBaselines, p1);
                        break;
                    case 3:
                        op = new SyncState.PendingOp(SyncState.PendingOpKind.SetCopy, p1,
                            Copy: new KeptCopy($"{p1} (copy {step})", $"C{step:D2}", step + 1, $"co-{step}", $"cr-{step}"));
                        break;
                    case 4:
                        op = new SyncState.PendingOp(SyncState.PendingOpKind.RemoveCopy, p1);
                        break;
                    default:
                    {
                        var p2 = paths[rng.Next(paths.Length)];
                        if (string.Equals(p1, p2, StringComparison.Ordinal) || p2.StartsWith(p1 + "/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        op = new SyncState.PendingOp(SyncState.PendingOpKind.Move, p1, TargetPath: p2);
                        break;
                    }
                }
                SyncState.ApplyOp(directBaselines, directCopies, in op);
                SyncState.RecordOpInto(pendingLog, in op);
            }

            foreach (var op in pendingLog)
                SyncState.ApplyOp(unreadDiskBaselines, unreadDiskCopies, in op);

            Assert.Equal(directBaselines.Count, unreadDiskBaselines.Count);
            Assert.Equal(directCopies.Count, unreadDiskCopies.Count);
            foreach (var p in paths)
            {
                Assert.Equal(directBaselines.GetValueOrDefault(p), unreadDiskBaselines.GetValueOrDefault(p));
                Assert.Equal(directCopies.GetValueOrDefault(p), unreadDiskCopies.GetValueOrDefault(p));
            }
        }

        // 2. End-to-end DPAPI on-disk CatchUp verification across 5 seeds x 30 steps.
        var templateFile = Path.Combine(_root, "fuzz-template.sync");
        using (var init = new SyncState(templateFile, "v-fuzz", flushDelay: TimeSpan.Zero))
        {
            init.SetBaseline("a", initBaseA, flushNow: false);
            init.SetBaseline("dir/x", initBaseDx, flushNow: false);
            init.SetCopy("a", initCopyA, flushNow: false);
            init.SetCopy("dir/x", initCopyDx, flushNow: false);
            init.Flush();
        }
        var templateBytes = File.ReadAllBytes(templateFile);
        var directFile = Path.Combine(_root, "fuzz-direct.sync");
        var unreadFile = Path.Combine(_root, "fuzz-unread.sync");

        for (var seed = 0; seed < 5; seed++)
        {
            var rng = new Random(seed * 3571 + 41);
            File.WriteAllBytes(directFile, templateBytes);
            File.WriteAllBytes(unreadFile, templateBytes);

            using var direct = new SyncState(directFile, "v-fuzz", flushDelay: TimeSpan.FromHours(1));
            var locker = new FileStream(unreadFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var unread = new SyncState(unreadFile, "v-fuzz", flushDelay: TimeSpan.FromHours(1));
            Assert.Equal(RecordRead.Unread, unread.State);

            for (var step = 0; step < 30; step++)
            {
                var p1 = paths[rng.Next(paths.Length)];
                switch (rng.Next(5))
                {
                    case 0:
                    {
                        var b = new SyncBaseline("v-fuzz", $"d-{seed}-{step}", $"r-{step}", $"S{step:D2}", step + 1, $"f-{step}");
                        direct.SetBaseline(p1, b);
                        unread.SetBaseline(p1, b);
                        break;
                    }
                    case 1:
                        direct.ForgetBaselines(p1);
                        unread.ForgetBaselines(p1);
                        break;
                    case 2:
                    {
                        var c = new KeptCopy($"{p1} (copy {step})", $"C{step:D2}", step + 1, $"co-{step}", $"cr-{step}");
                        direct.SetCopy(p1, c, flushNow: false);
                        unread.SetCopy(p1, c, flushNow: false);
                        break;
                    }
                    case 3:
                        direct.RemoveCopy(p1);
                        unread.RemoveCopy(p1);
                        break;
                    case 4:
                    {
                        var p2 = paths[rng.Next(paths.Length)];
                        if (!p2.StartsWith(p1 + "/", StringComparison.OrdinalIgnoreCase))
                        {
                            direct.Move(p1, p2);
                            unread.Move(p1, p2);
                        }
                        break;
                    }
                }
            }

            locker.Dispose();
            var prevRetry = SyncState.RetryEvery;
            SyncState.RetryEvery = TimeSpan.Zero;
            try { Assert.True(unread.TryGetKnownBaseline("a", out _)); }
            finally { SyncState.RetryEvery = prevRetry; }
            Assert.Equal(RecordRead.Read, unread.State);

            foreach (var p in paths)
            {
                Assert.True(direct.TryGetKnownBaseline(p, out var db));
                Assert.True(unread.TryGetKnownBaseline(p, out var ub));
                Assert.Equal(db, ub);

                var dcHas = direct.TryGetCopy(p, out var dc);
                var ucHas = unread.TryGetCopy(p, out var uc);
                Assert.Equal(dcHas, ucHas);
                if (dcHas) Assert.Equal(dc, uc);
            }
        }
    }

    // ---------------------------------------------------------------- 6. Differential: SyncDecision.Decide all 128+ combinations

    [Fact]
    public void Differential_SyncDecision_Decide_matches_formal_specification_across_all_128_plus_combinations()
    {
        static SyncAction SpecOracle(
            bool hasBoundAncestor,
            bool sameFile,
            bool remoteMatchesAncestor,
            LocalKind localKind,
            bool ancestorHasPlainSha,
            bool localMatchesAncestorSha,
            int remoteShaState) // 0 = null, 1 = equals local, 2 = differs from local
        {
            if (localKind == LocalKind.Unknown) return SyncAction.Pending;
            if (!hasBoundAncestor)
            {
                if (localKind == LocalKind.NoData) return SyncAction.TakeVault;
                if (localKind == LocalKind.InSync) return SyncAction.Pending;
                if (remoteShaState == 0) return SyncAction.CompareContent;
                return remoteShaState == 1 ? SyncAction.Nothing : SyncAction.Pending;
            }
            if (remoteMatchesAncestor)
            {
                if (localKind is LocalKind.NoData or LocalKind.InSync)
                    return !sameFile ? (localKind == LocalKind.NoData ? SyncAction.TakeVault : SyncAction.Pending) : SyncAction.Nothing;
                return ancestorHasPlainSha && localMatchesAncestorSha ? SyncAction.Nothing : SyncAction.SendLocal;
            }
            if (localKind is LocalKind.NoData or LocalKind.InSync)
                return sameFile ? SyncAction.TakeVault : SyncAction.Pending;
            if (remoteShaState == 1) return SyncAction.Nothing;
            if (ancestorHasPlainSha && localMatchesAncestorSha) return SyncAction.TakeVault;
            return remoteShaState == 0 ? SyncAction.CompareContent : SyncAction.KeepBoth;
        }

        var checkedCount = 0;
        LocalKind[] localKinds = [LocalKind.NoData, LocalKind.InSync, LocalKind.Content, LocalKind.Unknown];
        // remoteMatchMode: 0 = same ObjectId & same Revision, 1 = same ObjectId & different Revision,
        // 2 = different ObjectId ("obj-2") & same Revision ("rev-1") — kills Opus A5 ObjectId-omission mutant.
        foreach (var hasBoundAncestor in new[] { false, true })
        foreach (var sameFile in new[] { false, true })
        foreach (var remoteMatchMode in new[] { 0, 1, 2 })
        foreach (var localKind in localKinds)
        foreach (var ancestorHasPlainSha in new[] { false, true })
        foreach (var localMatchesAncestorSha in new[] { false, true })
        foreach (var remoteShaState in new[] { 0, 1, 2 })
        {
            var remoteMatchesAncestor = remoteMatchMode == 0;
            var ancestor = hasBoundAncestor
                ? new SyncBaseline("v1", "obj-1", "rev-1", ancestorHasPlainSha ? "SHA_ANC" : null, 10, "fid-1")
                : null;
            var localSha = localKind == LocalKind.Content ? (localMatchesAncestorSha ? "SHA_ANC" : "SHA_LOCAL") : null;
            var local = new LocalEvidence(localKind, localSha, sameFile ? "fid-1" : "fid-other");
            var remoteSha = remoteShaState switch
            {
                0 => null,
                1 => localSha ?? "SHA_REMOTE_SAME",
                _ => "SHA_REMOTE_DIFF"
            };
            var remote = remoteMatchMode switch
            {
                0 => new RemoteEvidence("rev-1", remoteSha, "obj-1"),
                1 => new RemoteEvidence("rev-2", remoteSha, "obj-1"),
                _ => new RemoteEvidence("rev-1", remoteSha, "obj-2")
            };

            var actual = SyncDecision.Decide(ancestor, local, remote);
            var expected = SpecOracle(hasBoundAncestor, sameFile, remoteMatchesAncestor, localKind, ancestorHasPlainSha, localMatchesAncestorSha, remoteShaState);
            Assert.Equal(expected, actual);
            checkedCount++;
        }

        Assert.Equal(576, checkedCount); // Covers all 192 core combinations (incl. ObjectId mismatch) x 3 remote SHA states
    }

    // ---------------------------------------------------------------- 7. M1-3: PutVersionEntryAsync return value used for baseline

    private sealed class EvictingUploadBackend : IVaultBackend
    {
        public VaultIndex Index { get; } = new();
        public int PutVersionEntryCalls { get; private set; }
        public VaultEntry? ReturnedEntry { get; set; }

        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VaultEntry>>([]);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) =>
            PutVersionAsync(vaultPath, plaintext, null, null, cancellationToken);
        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            await plaintext.CopyToAsync(Stream.Null, cancellationToken);
        }
        public async Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            PutVersionEntryCalls++;
            await plaintext.CopyToAsync(Stream.Null, cancellationToken);
            return ReturnedEntry ?? new VaultEntry(vaultPath, false, plaintext.CanSeek ? plaintext.Length : 5, DateTimeOffset.UtcNow, "rev-confirmed", "obj-confirmed");
        }
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.FromResult<VaultEntry?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task M1_3_CloudFilesProvider_records_baseline_from_PutVersionEntryAsync_even_if_Index_evicted()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "sync-m13")).FullName;
        var filePath = Path.Combine(syncRoot, "report.txt");
        File.WriteAllText(filePath, "hello");

        await using var backend = new EvictingUploadBackend();
        using var provider = new CloudFilesProvider(syncRoot, backend)
        {
            VaultId = "v-m13",
            BaselineFile = Path.Combine(_root, "m13.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };

        await provider.UploadWhenReadyAsync(filePath);

        Assert.Equal(1, backend.PutVersionEntryCalls);
        Assert.True(provider.SyncState.TryGetKnownBaseline("report.txt", out var baseline));
        Assert.NotNull(baseline);
        Assert.Equal("obj-confirmed", baseline!.RemoteId);
        Assert.Equal("rev-confirmed", baseline.RemoteRevision);
    }

    // ---------------------------------------------------------------- 8. M3-B01: LocalCleanup RequireInSync & TransferQueue.SaveToPc

    [Fact]
    public void M3_B01_LocalCleanup_InSyncPlaceholder_rechecks_IsInSyncState_in_Matches()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "lc-m3b01")).FullName;
        var file = Path.Combine(dir, "cloud.txt");
        File.WriteAllText(file, "abc");

        const uint reparse = FileHandles.AttributeReparsePoint;
        const uint recall = 0x00400000u;
        const uint pinned = 0x00080000u;

        uint inSyncTag = 0, notInSyncTag = 0;
        for (uint nibble = 0; nibble <= 0xFu; nibble++)
        {
            var tag = 0x9000001Au | (nibble << 12);
            if (!FileHandles.IsCloudTag(tag)) continue;
            if (FileHandles.IsInSyncState(reparse | recall, tag) && inSyncTag == 0) inSyncTag = tag;
            if (!FileHandles.IsInSyncState(reparse | recall, tag) && notInSyncTag == 0) notInSyncTag = tag;
        }
        Assert.NotEqual(0u, inSyncTag);
        Assert.NotEqual(0u, notInSyncTag);

        FileHandles.AttributeTagExForTesting.Value = _ => (true, 0, reparse | recall, notInSyncTag);
        Assert.Null(LocalCleanup.Verified.InSyncPlaceholder(file));

        FileHandles.AttributeTagExForTesting.Value = _ => (true, 0, reparse | recall | pinned, inSyncTag);
        var receipt = LocalCleanup.Verified.InSyncPlaceholder(file);
        Assert.NotNull(receipt);
        Assert.True(receipt!.CloudOnly);

        FileHandles.AttributeTagExForTesting.Value = _ => (true, 0, reparse | recall | pinned, notInSyncTag);
        using var handle = FileHandles.Open(file, FileHandles.ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
        Assert.False(receipt.Matches(handle));
    }

    private sealed class VanishingSubfolderFs : IVaultFileSystem
    {
        public string FsId => "vanish-fs";
        public string DisplayName => "Vanish";
        public bool IsReadOnly => true;
        public event Action<string>? Changed { add { } remove { } }
        public Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default)
        {
            if (folder == "Top")
            {
                return Task.FromResult<IReadOnlyList<VaultFsItem>>(
                [
                    new VaultFsItem("Top/GoneSub", "GoneSub", true, 0, DateTime.UtcNow),
                    new VaultFsItem("Top/keep.txt", "keep.txt", false, 4, DateTime.UtcNow, "v1")
                ]);
            }
            if (folder == "Top/GoneSub")
                throw new DirectoryNotFoundException("Subfolder vanished remotely.");
            return Task.FromResult<IReadOnlyList<VaultFsItem>>([]);
        }
        public Task<VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<VaultFsItem?>(null);
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream("KEEP"u8.ToArray()));
        public Task<Stream> OpenReadAsync(string path, string? expectedVersion, CancellationToken cancellationToken) =>
            OpenReadAsync(path, cancellationToken);
        public Task WriteAsync(string path, ITransferSource source, CancellationToken cancellationToken = default, Action<long>? onBytesRead = null) => throw new NotSupportedException();
        public Task CreateFolderAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CopyAsync(string from, string to, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VaultFsItem>> SearchAsync(string folder, string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VaultFsItem>>([]);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task M3_B01_SaveToPc_skips_vanished_subfolder_at_depth_gt_0_without_aborting_siblings()
    {
        await using var fs = new VanishingSubfolderFs();
        var dest = Directory.CreateDirectory(Path.Combine(_root, "save-vanish")).FullName;
        using var sta = new StaDispatcherHost();
        var queue = new TransferQueue(sta.Dispatcher);
        var job = sta.Dispatcher.Invoke(() => queue.SaveToPc(fs, [new VaultFsItem("Top", "Top", true, 0, DateTime.UtcNow)], dest));
        await job.Finished;

        Assert.Equal(TransferState.Completed, job.State);
        Assert.Equal("KEEP", File.ReadAllText(Path.Combine(dest, "Top", "keep.txt")));
    }

    // ---------------------------------------------------------------- 9. M3-B02 & B06: DriveApi PutChunkAsync final 308 & ReadCoreAsync growth

    private sealed class ScriptedHttpHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request, Interlocked.Increment(ref _calls)));
    }

    [Fact]
    public async Task M3_B02_PutChunkAsync_does_not_return_null_when_final_chunk_gets_308_with_full_range()
    {
        var total = 10L;
        var handler = new ScriptedHttpHandler((req, call) =>
        {
            if (call == 1)
            {
                var r308 = new HttpResponseMessage((HttpStatusCode)308);
                r308.Headers.TryAddWithoutValidation("Range", $"bytes=0-{total - 1}");
                return r308;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"final-1","name":"a.bin","mimeType":"application/octet-stream","size":"10"}""", Encoding.UTF8, "application/json")
            };
        });
        var api = new DriveApi(_ => Task.FromResult("tok"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        var result = await api.PutChunkAsync(
            new Uri("https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=abc"),
            new byte[total],
            offset: 0,
            total: total,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("final-1", result!.Id);
    }

    [Fact]
    public async Task M3_B06_ReadCoreAsync_detects_remote_growth_without_ContentRange_when_buffer_exceeds_expectedSize()
    {
        var grown = "0123456789EXTRA"u8.ToArray();
        var handler = new ScriptedHttpHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(grown) });
        var api = new DriveApi(_ => Task.FromResult("tok"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        var buf = new byte[64];
        await Assert.ThrowsAsync<DriveItemChangedException>(() =>
            api.ReadAsync("file-grow", 0, buf, CancellationToken.None, expectedSize: 10));
    }

    // ---------------------------------------------------------------- 10. M3-B03 & B04: GoogleAccounts CancelSignOut + ActivityLog

    [Fact]
    public void M3_B03_CancelSignOut_checks_registered_client_instead_of_restoring_Active_blindly()
    {
        var accDir = Directory.CreateDirectory(Path.Combine(_root, "acc-m3b03")).FullName;
        var clientDir = Directory.CreateDirectory(Path.Combine(_root, "client-m3b03")).FullName;
        var oldAllTests = GoogleAuth.AllTestsFolder;
        GoogleAuth.AllTestsFolder = clientDir;
        try
        {
            GoogleAuth.RegisterClient("client-A", "secret-A", "proj-A");
            var registry = new GoogleAccountRegistry(accDir, null);
            var session = registry.AddForTesting("alice@example.com", sub: "sub-a", clientId: "client-A", refreshToken: "rt-1", accessToken: "at-1");
            Assert.True(registry.BeginSignOut(session));
            Assert.Equal(GoogleAccountState.SigningOut, session.State);

            File.Delete(GoogleAuth.ClientFile);

            registry.CancelSignOut(session);
            Assert.Equal(GoogleAccountState.NeedsReauth, session.State);
            Assert.Equal(NeedsReauthReason.ClientChanged, session.Reason);
        }
        finally
        {
            GoogleAuth.AllTestsFolder = oldAllTests;
        }
    }

    [Fact]
    public void M3_B04_ActivityLog_AddDeleted_respects_Accepts_and_deduplicates_atomically()
    {
        var allow = true;
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var log = new ActivityLog { Clock = () => now, Accepts = _ => allow };

        log.AddDeleted("v1", "dir/child.txt", isDirectory: false);
        log.AddDeleted("v1", "dir", isDirectory: true);
        var snap = log.Snapshot();
        Assert.Single(snap);
        Assert.Equal("dir", snap[0].Path);

        allow = false;
        log.AddDeleted("v1", "other.txt", isDirectory: false);
        Assert.Single(log.Snapshot());
    }

    // ---------------------------------------------------------------- 11. Part 3 Adversarial Audit: Sister client Later -> Hide -> client-B update revives prompt

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Part3_SisterClient_Later_then_window_hide_and_client_update_revives_prompt(bool isLicensed)
    {
        var caseDir = Path.Combine(_root, $"sister-revive-{(isLicensed ? "lic" : "trial")}");
        var ownClient = Path.Combine(caseDir, "google-client.json");
        var settingsPath = Path.Combine(caseDir, "settings.json");
        var sisterPath = Path.Combine(caseDir, "sister", "google-client.json");

        static void WriteClient(string path, string id, string secret, string project)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $$"""
                {
                  "installed": {
                    "client_id": "{{id}}",
                    "client_secret": "{{secret}}",
                    "project_id": "{{project}}",
                    "auth_uri": "https://accounts.google.com/o/oauth2/auth",
                    "token_uri": "https://oauth2.googleapis.com/token",
                    "redirect_uris": ["http://localhost"]
                  }
                }
                """);
        }

        static Button FindButtonById(DependencyObject root, string id)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is Button b && System.Windows.Automation.AutomationProperties.GetAutomationId(b) == id)
                    return b;
                try { return FindButtonById(child, id); }
                catch (InvalidOperationException) { }
            }
            throw new InvalidOperationException($"Button '{id}' not found.");
        }

        WriteClient(sisterPath, "client-A.apps.googleusercontent.com", "secret-A", "proj-A");
        GoogleAuth.ClientFileForTesting.Value = ownClient;
        GoogleAuth.SisterClientCandidatesForTesting.Value = [sisterPath];
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings().Save();

        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            if (isLicensed)
            {
                StoreLicense.LicensedForTesting.Value = true;
            }
            else
            {
                StoreLicense.LicensedForTesting.Value = null;
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            }
            CryptDriveWindow.EnableStandaloneClosePromptForTesting.Value = true;

            var main = new CryptDriveWindow(_ => null, () => []);
            main.ShowActivated = false;
            main.ShowInTaskbar = false;
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.Left = -20000;
            main.Top = -20000;

            var promptCount = 0;
            Dialogs.ShowForTesting = dlg =>
            {
                if (System.Windows.Automation.AutomationProperties.GetAutomationId(dlg) == "SisterClientPromptDialog")
                {
                    promptCount++;
                    var laterBtn = FindButtonById(dlg, "SisterPromptLaterButton");
                    laterBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                else
                {
                    dlg.Close();
                }
            };

            try
            {
                // 1. Initial launch with client-A opens the main window directly without auto-popping the sister prompt.
                Assert.False(main.NeedsInitialSetupFirst);
                Assert.False(main.ShouldAutoShowGoogleSetupWizard());
                Assert.False(main.IsSisterSetupDeferred);
                main.ShowInitialSetupOrMainWindow();
                Assert.Equal(0, promptCount);
                Assert.True(main.IsVisible);

                // Explicit sister prompt -> user presses "あとで" -> deferral recorded for client-A.
                var sisterA = Assert.IsType<Google.SisterClientInfo>(GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true));
                var outcomeA = main.PromptSisterClientStartupDialog(sisterA);
                Assert.Equal(CryptDriveWindow.SisterPromptOutcome.Later, outcomeA);
                Assert.Equal(1, promptCount);
                Assert.Equal("client-A.apps.googleusercontent.com", AppSettings.Load().DismissedSisterClientId);

                // 2. User closes (hides) the window; sister client is still client-A -> deferral remains active.
                main.Close();
                Assert.False(main.IsVisible);
                Assert.True(main.IsSisterSetupDeferred);
                Assert.False(main.NeedsInitialSetupFirst);
                main.ShowInitialSetupOrMainWindow();
                Assert.Equal(1, promptCount);

                // 3. User hides window again, and sister app updates to client-B -> deferral clears automatically!
                main.Close();
                Assert.False(main.IsVisible);
                WriteClient(sisterPath, "client-B.apps.googleusercontent.com", "secret-B", "proj-B");
                Assert.False(main.IsSisterSetupDeferred);
                Assert.False(main.NeedsInitialSetupFirst);

                var sisterB = Assert.IsType<Google.SisterClientInfo>(GoogleAuth.TryFindSisterClient(excludeRegisteredClient: true));
                var outcomeB = main.PromptSisterClientStartupDialog(sisterB);
                Assert.Equal(CryptDriveWindow.SisterPromptOutcome.Later, outcomeB);
                Assert.Equal(2, promptCount);
                Assert.Equal("client-B.apps.googleusercontent.com", AppSettings.Load().DismissedSisterClientId);
            }
            finally
            {
                main.AllowClose = true;
                main.Close();
            }
        });
    }

    // ---------------------------------------------------------------- 12. Live Lean #eval golden-vectors.json Differential Conformance

    private static string FindGoldenVectorsPath()
    {
        if (Environment.GetEnvironmentVariable("AIFACTORY_GOLDEN_VECTORS") is { Length: > 0 } envPath)
            return envPath;

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CryptDrive.slnx")))
            {
                var bundled = Path.Combine(dir.FullName, "formal", "golden-vectors.json");
                if (File.Exists(bundled)) return bundled;
                var sibling = Path.Combine(dir.FullName, "..", "ai-factory", "formal", "golden-vectors.json");
                if (File.Exists(sibling)) return Path.GetFullPath(sibling);
                return bundled;
            }
        }
        throw new InvalidOperationException("Repository root (CryptDrive.slnx) not found.");
    }

    [Fact]
    public void Differential_LeanGoldenVectorsJson_LiveConformance_AllSections()
    {
        var vectorsPath = FindGoldenVectorsPath();
        Assert.True(File.Exists(vectorsPath), $"Lean golden-vectors.json must exist at '{vectorsPath}' (Fail-Closed).");

        var root = JsonNode.Parse(File.ReadAllText(vectorsPath))?.AsObject();
        Assert.NotNull(root);
        Assert.Equal(1, root!["schemaVersion"]!.GetValue<int>());

        // 1) syncDecisions (36 canonical vectors from Lean #eval)
        var syncDecisions = Assert.IsType<JsonArray>(root["syncDecisions"]);
        Assert.Equal(36, syncDecisions.Count);
        foreach (var node in syncDecisions)
        {
            var obj = Assert.IsType<JsonObject>(node);
            var kind = Enum.Parse<LocalKind>(obj["kind"]!.GetValue<string>());
            var bound = obj["hasBoundAnc"]!.GetValue<bool>();
            var sameFile = obj["sameFile"]!.GetValue<bool>();
            var remoteUnchanged = obj["remoteUnchanged"]!.GetValue<bool>();
            var localMatchesAnc = obj["localMatchesAnc"]!.GetValue<bool>();
            var hasRemoteSha = obj["hasRemoteSha"]!.GetValue<bool>();
            var remoteEqLocal = obj["remoteEqLocal"]!.GetValue<bool>();
            var expectedAction = Enum.Parse<SyncAction>(obj["expectedAction"]!.GetValue<string>());

            const string localSha = "SHA_LOCAL";
            var ancestor = bound
                ? new SyncBaseline("v-gold", "obj-1", "rev-1",
                    localMatchesAnc ? localSha : "SHA_ANC_OTHER", 100,
                    sameFile ? "fid-1" : "fid-other")
                : null;
            var local = new LocalEvidence(kind, kind == LocalKind.Content ? localSha : null, "fid-1");
            var remote = new RemoteEvidence(
                remoteUnchanged ? "rev-1" : "rev-2",
                hasRemoteSha ? (remoteEqLocal ? localSha : "SHA_REMOTE_OTHER") : null,
                "obj-1");
            Assert.Equal(expectedAction, SyncDecision.Decide(ancestor, local, remote));
        }

        // 2) syncStateReplay (8 compound unread-catchup replay scenarios from Lean #eval)
        var replayArr = Assert.IsType<JsonArray>(root["syncStateReplay"]);
        Assert.Equal(8, replayArr.Count);
        foreach (var node in replayArr)
        {
            var obj = Assert.IsType<JsonObject>(node);
            var initObj = Assert.IsType<JsonObject>(obj["initialDisk"]);
            var diskBaselines = new Dictionary<string, SyncBaseline>(StringComparer.OrdinalIgnoreCase);
            var diskCopies = new Dictionary<string, KeptCopy>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in initObj)
            {
                var val = kv.Value!.GetValue<int>();
                diskBaselines[kv.Key] = new SyncBaseline("v-gold", $"o-{val}", $"r-{val}", $"H-{val}", val, null);
            }

            var pendingLog = new List<SyncState.PendingOp>();
            foreach (var opNode in Assert.IsType<JsonArray>(obj["unreadOps"]))
            {
                var opObj = Assert.IsType<JsonObject>(opNode);
                SyncState.PendingOp op = opObj["op"]!.GetValue<string>() switch
                {
                    "setBaseline" => new SyncState.PendingOp(
                        SyncState.PendingOpKind.SetBaseline,
                        opObj["path"]!.GetValue<string>(),
                        Baseline: new SyncBaseline("v-gold", $"o-{opObj["val"]!.GetValue<int>()}", $"r-{opObj["val"]!.GetValue<int>()}", $"H-{opObj["val"]!.GetValue<int>()}", opObj["val"]!.GetValue<int>(), null)),
                    "removeBaseline" => new SyncState.PendingOp(SyncState.PendingOpKind.RemoveBaseline, opObj["path"]!.GetValue<string>()),
                    "forgetPrefix" => new SyncState.PendingOp(SyncState.PendingOpKind.ForgetBaselines, opObj["prefix"]!.GetValue<string>()),
                    "movePrefix" => new SyncState.PendingOp(SyncState.PendingOpKind.Move, opObj["from"]!.GetValue<string>(), TargetPath: opObj["to"]!.GetValue<string>()),
                    _ => throw new InvalidOperationException($"Unknown op in golden-vectors.json: {opObj["op"]}")
                };
                SyncState.RecordOpInto(pendingLog, in op);
            }

            foreach (var op in pendingLog)
                SyncState.ApplyOp(diskBaselines, diskCopies, in op);

            var expectedObj = Assert.IsType<JsonObject>(obj["expectedFinalBaselines"]);
            Assert.Equal(expectedObj.Count, diskBaselines.Count);
            foreach (var kv in expectedObj)
            {
                Assert.True(diskBaselines.TryGetValue(kv.Key, out var actual), $"Missing expected key '{kv.Key}'");
                Assert.Equal(kv.Value!.GetValue<long>(), actual!.Length);
            }
        }

        // 3) saveStageTransitions (12 transitions from Lean #eval)
        var saveTransitions = Assert.IsType<JsonArray>(root["saveStageTransitions"]);
        Assert.Equal(12, saveTransitions.Count);
        foreach (var node in saveTransitions)
        {
            var obj = Assert.IsType<JsonObject>(node);
            var start = Enum.Parse<VaultDokanOperations.SaveStage>(obj["stage"]!.GetValue<string>());
            var opName = obj["op"]!.GetValue<string>();
            var expectedNext = Enum.Parse<VaultDokanOperations.SaveStage>(obj["nextStage"]!.GetValue<string>());
            var expectedReturnsBuf = obj["returnsBufferToWipe"]!.GetValue<bool>();

            var buf = new byte[] { 0x42, 0x99 };
            var save = new VaultDokanOperations.PendingSave(1, "gold.txt", buf, new byte[32], null, null);
            switch (start)
            {
                case VaultDokanOperations.SaveStage.Queued: break;
                case VaultDokanOperations.SaveStage.Sending: save.BeginSending(); break;
                case VaultDokanOperations.SaveStage.RetiredWhileSending: save.BeginSending(); save.Retire(); break;
                case VaultDokanOperations.SaveStage.Wiped: save.Retire(); break;
            }
            Assert.Equal(start, save.Stage);

            byte[]? returned = opName switch
            {
                "BeginSending" => InvokeBegin(save),
                "Retire" => save.Retire(),
                "EndSending" => save.EndSending(),
                _ => throw new InvalidOperationException($"Unknown save op: {opName}")
            };
            Assert.Equal(expectedNext, save.Stage);
            if (expectedReturnsBuf) Assert.Same(buf, returned);
            else Assert.Null(returned);
        }

        static byte[]? InvokeBegin(VaultDokanOperations.PendingSave s) { s.BeginSending(); return null; }

        // 4) sisterKeyContract (7 canonical vectors from Fixtures/ui-visual-contract.json against live CryptDriveWindow)
        var repoRootForFixture = Path.GetDirectoryName(Path.GetDirectoryName(vectorsPath))!;
        var uiFixturePath = Path.Combine(repoRootForFixture, "tests", "CryptDrive.Tests", "Fixtures", "ui-visual-contract.json");
        if (!File.Exists(uiFixturePath))
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "CryptDrive.slnx")))
                {
                    uiFixturePath = Path.Combine(d.FullName, "tests", "CryptDrive.Tests", "Fixtures", "ui-visual-contract.json");
                    break;
                }
        }
        Assert.True(File.Exists(uiFixturePath), $"UI visual contract fixture must exist at '{uiFixturePath}' (Fail-Closed).");
        var uiFixtureRoot = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(uiFixturePath)));
        var sisterContract = Assert.IsType<JsonArray>(uiFixtureRoot["sisterKeyContract"]);
        Assert.Equal(7, sisterContract.Count);

        var sisterDir = Path.Combine(_root, "gold-sister-contract");
        var ownClient = Path.Combine(sisterDir, "google-client.json");
        var sisterClientPath = Path.Combine(sisterDir, "sister", "google-client.json");
        var settingsPath = Path.Combine(sisterDir, "settings.json");

        static void WriteOAuthClient(string path, string clientId, string project)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $$"""
                {
                  "installed": {
                    "client_id": "{{clientId}}",
                    "client_secret": "secret-{{project}}",
                    "project_id": "{{project}}",
                    "auth_uri": "https://accounts.google.com/o/oauth2/auth",
                    "token_uri": "https://oauth2.googleapis.com/token",
                    "redirect_uris": ["http://localhost"]
                  }
                }
                """);
        }

        static void CollectNavButtons(DependencyObject rootObj, List<Button> buttons)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(rootObj).OfType<DependencyObject>())
            {
                if (child is Button b && b.Tag is CryptDriveWindow.Page)
                    buttons.Add(b);
                CollectNavButtons(child, buttons);
            }
        }

        static DependencyObject? FindByAutomationId(DependencyObject rootObj, string automationId)
        {
            if (System.Windows.Automation.AutomationProperties.GetAutomationId(rootObj) == automationId)
                return rootObj;
            foreach (var child in LogicalTreeHelper.GetChildren(rootObj).OfType<DependencyObject>())
            {
                if (FindByAutomationId(child, automationId) is { } found)
                    return found;
            }
            return null;
        }

        WindowPagesTests.OnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var prevClient = GoogleAuth.ClientFileForTesting.Value;
            var prevSister = GoogleAuth.SisterClientCandidatesForTesting.Value;
            var prevSettings = AppSettings.PathForTesting.Value;
            var prevAccounts = GoogleAccounts.ForTesting.Value;
            var prevLicensed = StoreLicense.LicensedForTesting.Value;
            var prevDialogs = Dialogs.ShowForTesting;
            try
            {
                GoogleAuth.ClientFileForTesting.Value = ownClient;
                GoogleAuth.SisterClientCandidatesForTesting.Value = [sisterClientPath];
                AppSettings.PathForTesting.Value = settingsPath;
                GoogleAccounts.ForTesting.Value = new GoogleAccountRegistry(null, null);
                Dialogs.ShowForTesting = null;

                foreach (var node in sisterContract)
                {
                    var obj = Assert.IsType<JsonObject>(node);
                    var step = obj["step"]!.GetValue<string>();
                    var ownConfigured = obj["ownClientConfigured"]!.GetValue<bool>();
                    var isLicensed = obj["isLicensed"]!.GetValue<bool>();
                    int? sisterId = obj["sisterClient"]?.GetValue<int>();
                    int? dismissedId = obj["dismissedSisterClient"]?.GetValue<int>();
                    var expectedAutoPrompt = obj["shouldAutoPrompt"]!.GetValue<bool>();
                    var expectedSisterOfferable = obj["sisterOfferable"]!.GetValue<bool>();
                    var expectedAllTabsOpen = obj["allTabsOpen"]!.GetValue<bool>();
                    var expectedLockedPages = Assert.IsType<JsonArray>(obj["lockedPages"])
                        .Select(p => p!.GetValue<string>())
                        .ToArray();

                    if (sisterId is { } sId)
                        WriteOAuthClient(sisterClientPath, $"sister-{sId}.apps.googleusercontent.com", $"proj-{sId}");
                    else if (File.Exists(sisterClientPath))
                        File.Delete(sisterClientPath);

                    if (ownConfigured)
                        WriteOAuthClient(ownClient, $"sister-{sisterId ?? 999}.apps.googleusercontent.com", "proj-own");
                    else if (File.Exists(ownClient))
                        File.Delete(ownClient);

                    new AppSettings
                    {
                        DismissedSisterClientId = dismissedId is { } dId ? $"sister-{dId}.apps.googleusercontent.com" : ""
                    }.Save();

                    if (isLicensed)
                    {
                        StoreLicense.LicensedForTesting.Value = true;
                    }
                    else
                    {
                        StoreLicense.LicensedForTesting.Value = null;
                        StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                    }

                    var main = new CryptDriveWindow(_ => null, () => [])
                    {
                        ShowActivated = false,
                        ShowInTaskbar = false
                    };
                    try
                    {
                        main.Refresh();
                        Assert.Equal(expectedAutoPrompt, main.NeedsInitialSetupFirst);
                        Assert.Equal(expectedAutoPrompt, main.ShouldAutoShowGoogleSetupWizard());

                        var expectedDeferred = sisterId is { } s && dismissedId is { } d && s == d;
                        Assert.Equal(expectedDeferred, main.IsSisterSetupDeferred);
                        var accountPage = main.BuildPageForTesting(CryptDriveWindow.Page.Account, CryptDriveWindow.DefaultWidth);
                        var actualSisterOfferable = FindByAutomationId(accountPage, "ImportSisterGoogleClientButton") is not null;
                        Assert.Equal(expectedSisterOfferable, actualSisterOfferable);
                        if (!isLicensed)
                        {
                            var vaultsPage = main.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                            Assert.Equal(expectedSisterOfferable, FindByAutomationId(vaultsPage, "OnboardingImportSisterClientButton") is not null);
                        }

                        var navButtons = new List<Button>();
                        CollectNavButtons(main, navButtons);
                        Assert.True(navButtons.Count >= 5, $"sisterKeyContract step '{step}': expected >=5 nav buttons, got {navButtons.Count}");

                        var actualLockedPages = navButtons
                            .Where(b => !b.IsEnabled)
                            .Select(b => ((CryptDriveWindow.Page)b.Tag).ToString())
                            .ToArray();
                        Assert.Equal(expectedAllTabsOpen, actualLockedPages.Length == 0);
                        Assert.Equal(expectedLockedPages, actualLockedPages);
                    }
                    finally
                    {
                        main.AllowClose = true;
                        main.Close();
                    }
                }
            }
            finally
            {
                GoogleAuth.ClientFileForTesting.Value = prevClient;
                GoogleAuth.SisterClientCandidatesForTesting.Value = prevSister;
                AppSettings.PathForTesting.Value = prevSettings;
                GoogleAccounts.ForTesting.Value = prevAccounts;
                StoreLicense.LicensedForTesting.Value = prevLicensed;
                StoreLicense.ResetForTesting();
                Dialogs.ShowForTesting = prevDialogs;
            }
        });

        // 5) Optional pathMarkMovesWithFile section (all 9 PathMark bits vs real CloudFilesProvider.FollowRename)
        if (root["pathMarkMovesWithFile"] is JsonArray pathMarkArr)
            VerifyPathMarkMovesWithFileSection(pathMarkArr);
    }

    private void VerifyPathMarkMovesWithFileSection(JsonArray section)
    {
        Assert.NotEmpty(section);
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "gold-pathmarks")).FullName;
        var backend = new RecordingDeleteBackend();
        using var provider = new CloudFilesProvider(syncRoot, backend)
        {
            VaultId = "v-gold-pm",
            BaselineFile = Path.Combine(_root, "gold-pm.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };

        static CloudFilesProvider.PathMark ParseMask(JsonNode? node)
        {
            if (node is null) return CloudFilesProvider.PathMark.None;
            if (node is JsonValue val)
            {
                if (val.TryGetValue<int>(out var intMask))
                    return (CloudFilesProvider.PathMark)intMask;
                if (val.TryGetValue<string>(out var strVal) && !string.IsNullOrWhiteSpace(strVal))
                    return Enum.Parse<CloudFilesProvider.PathMark>(strVal, ignoreCase: true);
            }
            if (node is JsonArray arr)
            {
                var acc = CloudFilesProvider.PathMark.None;
                foreach (var item in arr)
                    acc |= ParseMask(item);
                return acc;
            }
            throw new InvalidOperationException($"Unsupported PathMark JSON node: {node.ToJsonString()}");
        }

        static CloudFilesProvider.PathMark ReadAll9Bits(CloudFilesProvider.PathMarks marks, string path)
        {
            var result = CloudFilesProvider.PathMark.None;
            for (var bit = 1; bit <= 256; bit <<= 1)
            {
                var flag = (CloudFilesProvider.PathMark)bit;
                if (marks.Has(path, flag)) result |= flag;
            }
            return result;
        }

        var idx = 0;
        foreach (var node in section)
        {
            var obj = Assert.IsType<JsonObject>(node);
            idx++;
            var caseOnly = obj["caseOnly"]?.GetValue<bool>() ?? false;
            var oldRel = obj["oldPath"]?.GetValue<string>() ?? $"case{idx}_old.txt";
            var newRel = obj["newPath"]?.GetValue<string>() ?? (caseOnly ? oldRel.ToUpperInvariant() : $"case{idx}_new.txt");
            var oldFull = Path.Combine(syncRoot, oldRel.Replace('/', Path.DirectorySeparatorChar));
            var newFull = Path.Combine(syncRoot, newRel.Replace('/', Path.DirectorySeparatorChar));

            if ((obj["mark"] ?? obj["bit"] ?? obj["name"]) is { } bitNode && obj["movesWithFile"] is { } movesNode)
            {
                var bit = ParseMask(bitNode);
                var expectedMoves = movesNode.GetValue<bool>();
                provider.MarksForTesting.Set(oldFull, bit);
                provider.FollowRename(oldFull, newFull);
                Assert.Equal(expectedMoves, provider.MarksForTesting.Has(newFull, bit));
                Assert.Equal(!expectedMoves, provider.MarksForTesting.Has(oldFull, bit));
                provider.MarksForTesting.Take(oldFull, (CloudFilesProvider.PathMark)0x1FF);
                provider.MarksForTesting.Take(newFull, (CloudFilesProvider.PathMark)0x1FF);
            }
            else if ((obj["initialOld"] ?? obj["oldMarks"] ?? obj["oldBefore"]) is { } initOldNode
                     && (obj["expectedOld"] ?? obj["expectedOldMarks"] ?? obj["oldAfter"]) is { } expOldNode
                     && (obj["expectedNew"] ?? obj["expectedNewMarks"] ?? obj["newAfter"]) is { } expNewNode)
            {
                var initOld = ParseMask(initOldNode);
                var initNew = ParseMask(obj["initialNew"] ?? obj["newMarks"] ?? obj["newBefore"]);
                var expOld = ParseMask(expOldNode);
                var expNew = ParseMask(expNewNode);

                if (initOld != CloudFilesProvider.PathMark.None) provider.MarksForTesting.Set(oldFull, initOld);
                if (initNew != CloudFilesProvider.PathMark.None) provider.MarksForTesting.Set(newFull, initNew);
                provider.FollowRename(oldFull, newFull);

                Assert.Equal(expOld, ReadAll9Bits(provider.MarksForTesting, oldFull));
                Assert.Equal(expNew, ReadAll9Bits(provider.MarksForTesting, newFull));
                provider.MarksForTesting.Take(oldFull, (CloudFilesProvider.PathMark)0x1FF);
                provider.MarksForTesting.Take(newFull, (CloudFilesProvider.PathMark)0x1FF);
            }
            else
            {
                Assert.Fail($"Unrecognized pathMarkMovesWithFile entry schema at index {idx - 1}: {obj.ToJsonString()}");
            }
        }
    }
}
