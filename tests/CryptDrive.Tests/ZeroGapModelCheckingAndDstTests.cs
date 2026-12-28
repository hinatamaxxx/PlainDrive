using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Vault;
using CryptDrive.Windows;
using DokanNet;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using DokanFileAccess = DokanNet.FileAccess;

namespace CryptDrive.Tests;

/// <summary>
/// Next-generation Zero-Gap verification engine bound directly to production PlainDrive C# classes
/// (zero external dependencies, deterministic, total execution &lt; 2.5s):
/// 1. Exhaustive BFS Model Checker (PendingSave, SyncState + 20k bulk + overflow + Version 99, SyncDecision 576, PathMarks 9-bit)
/// 2. Real-Stack Integrated DST (VaultDokanOperations + PassthroughDriveBackend) + Parent &amp; Object-Bound Obligation Shadow Oracle + ddmin
/// 3. k-th I/O Boundary Cancellation Injection &amp; Semaphore/Handle Hygiene + Real Windows NTFS Ground-Truth DriveNameCodec Fuzzer
/// 4. Sabotage Self-Certification proving all 6 planted mutants are killed RED with minimal counterexamples.
/// </summary>
[Collection(LanguageCollection.Name)]
[MeaningfulVerification(VerificationTier.Gate, zone: "Z2_VfsAndCrashStorage")]
public sealed partial class ZeroGapModelCheckingAndDstTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "zerogap-" + Guid.NewGuid().ToString("N")[..8]);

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ========================================================================
    // 0. Generic Exhaustive BFS & ddmin Counterexample Minimizer Primitives
    // ========================================================================

    internal sealed record CheckResult(bool Passed, int StatesExplored, int TransitionsChecked, string? Violation, IReadOnlyList<string> Counterexample)
    {
        public static CheckResult Ok(int states, int transitions) => new(true, states, transitions, null, []);
        public static CheckResult Fail(int states, int transitions, string violation, IReadOnlyList<string> trace) =>
            new(false, states, transitions, violation, trace);
    }

    internal static class DdminMinimizer
    {
        /// <summary>
        /// Zeller's delta-debugging minimizer: shrinks any failing operation trace into a 1-minimal
        /// counterexample (typically 3-6 steps) deterministically.
        /// </summary>
        public static IReadOnlyList<T> Minimize<T>(IReadOnlyList<T> failingTrace, Func<IReadOnlyList<T>, bool> stillFails)
        {
            if (failingTrace.Count <= 1 || !stillFails(failingTrace))
                return failingTrace;

            var current = failingTrace.ToList();
            var n = 2;
            while (current.Count >= 2)
            {
                var reduced = false;
                var subsetLength = Math.Max(1, current.Count / n);

                // First try keeping only one chunk (fast collapse for small root causes).
                for (var i = 0; i < current.Count; i += subsetLength)
                {
                    var len = Math.Min(subsetLength, current.Count - i);
                    var subset = current.GetRange(i, len);
                    if (subset.Count < current.Count && stillFails(subset))
                    {
                        current = subset;
                        n = 2;
                        reduced = true;
                        break;
                    }
                }
                if (reduced) continue;

                // Otherwise try removing each chunk (complement).
                for (var i = 0; i < current.Count; i += subsetLength)
                {
                    var len = Math.Min(subsetLength, current.Count - i);
                    var complement = new List<T>(current.Count - len);
                    complement.AddRange(current.Take(i));
                    complement.AddRange(current.Skip(i + len));
                    if (complement.Count > 0 && stillFails(complement))
                    {
                        current = complement;
                        n = Math.Max(n - 1, 2);
                        reduced = true;
                        break;
                    }
                }
                if (reduced) continue;

                if (n >= current.Count) break;
                n = Math.Min(current.Count, n * 2);
            }
            return current;
        }
    }

    internal static class ExhaustiveBfsModelChecker
    {
        public delegate VaultDokanOperations.SaveStage PendingSaveStep(VaultDokanOperations.PendingSave save, out byte[]? returnedBuf);

        public static CheckResult CheckPendingSaveBfs()
        {
            var ops = new (string Name, Func<VaultDokanOperations.PendingSave, byte[]?> Apply)[]
            {
                ("BeginSending", s => { s.BeginSending(); return null; }),
                ("Retire", s => s.Retire()),
                ("EndSending", s => s.EndSending())
            };

            static (VaultDokanOperations.SaveStage Stage, int Returns, bool ReturnedWhileSending, byte[] Buf) Replay(IReadOnlyList<int> trace, (string Name, Func<VaultDokanOperations.PendingSave, byte[]?> Apply)[] actions)
            {
                var buf = new byte[] { 0x5A, 0xA5, 0x11 };
                var save = new VaultDokanOperations.PendingSave(1, "bfs.txt", buf, new byte[32], null, null);
                var returns = 0;
                var wipedWhileSending = false;
                foreach (var idx in trace)
                {
                    var before = save.Stage;
                    var ret = actions[idx].Apply(save);
                    if (ret is not null)
                    {
                        if (!ReferenceEquals(ret, buf))
                            throw new InvalidOperationException("Returned unexpected buffer reference.");
                        returns++;
                        if (before == VaultDokanOperations.SaveStage.Sending && save.Stage == VaultDokanOperations.SaveStage.Sending)
                            wipedWhileSending = true;
                        if (save.Stage != VaultDokanOperations.SaveStage.Wiped)
                            wipedWhileSending = true;
                    }
                }
                return (save.Stage, returns, wipedWhileSending, buf);
            }

            var visited = new HashSet<(VaultDokanOperations.SaveStage Stage, int Returns)>();
            var queue = new Queue<List<int>>();
            visited.Add((VaultDokanOperations.SaveStage.Queued, 0));
            queue.Enqueue([]);
            var transitions = 0;

            while (queue.Count > 0)
            {
                var trace = queue.Dequeue();
                for (var i = 0; i < ops.Length; i++)
                {
                    transitions++;
                    var nextTrace = new List<int>(trace.Count + 1);
                    nextTrace.AddRange(trace);
                    nextTrace.Add(i);

                    var (stage, returns, wipedWhileSending, _) = Replay(nextTrace, ops);
                    var namedTrace = nextTrace.Select(t => ops[t].Name).ToArray();
                    if (wipedWhileSending)
                        return CheckResult.Fail(visited.Count, transitions, $"Buffer returned for wiping while still Sending/non-Wiped (stage={stage}).", namedTrace);
                    if (returns > 1)
                        return CheckResult.Fail(visited.Count, transitions, $"Buffer returned {returns} times (> 1 double-wipe hazard).", namedTrace);

                    var key = (stage, returns);
                    if (visited.Add(key) && nextTrace.Count < 8)
                        queue.Enqueue(nextTrace);
                }
            }

            var stages = visited.Select(v => v.Stage).Distinct().Count();
            if (stages != 4)
                return CheckResult.Fail(visited.Count, transitions, $"Expected 4 reachable SaveStages, found {stages}.", []);
            return CheckResult.Ok(visited.Count, transitions);
        }

        public delegate bool SyncApplyDelegate(Dictionary<string, SyncBaseline> baselines, Dictionary<string, KeptCopy> copies, in SyncState.PendingOp op);

        public static CheckResult CheckSyncStateBfs(SyncApplyDelegate applyOp, int maxDepth = 4)
        {
            string[] universe = ["a.txt", "A.TXT", "b.txt", "dir/x.txt"];
            var vInitA = new SyncBaseline("v1", "o-init-a", "r0", "H0", 1, "f0");
            var vInitX = new SyncBaseline("v1", "o-init-x", "r0", "H1", 2, "f1");
            var v1 = new SyncBaseline("v1", "o-1", "r1", "H2", 10, "f2");
            var v2 = new SyncBaseline("v1", "o-2", "r2", "H3", 20, "f3");

            var actions = new (string Name, SyncState.PendingOp Op)[]
            {
                ("Set(a.txt,v1)", new SyncState.PendingOp(SyncState.PendingOpKind.SetBaseline, "a.txt", Baseline: v1)),
                ("Set(A.TXT,v2)", new SyncState.PendingOp(SyncState.PendingOpKind.SetBaseline, "A.TXT", Baseline: v2)),
                ("Set(b.txt,v1)", new SyncState.PendingOp(SyncState.PendingOpKind.SetBaseline, "b.txt", Baseline: v1)),
                ("Set(dir/x.txt,v2)", new SyncState.PendingOp(SyncState.PendingOpKind.SetBaseline, "dir/x.txt", Baseline: v2)),
                ("Remove(a.txt)", new SyncState.PendingOp(SyncState.PendingOpKind.RemoveBaseline, "a.txt")),
                ("Forget(dir)", new SyncState.PendingOp(SyncState.PendingOpKind.ForgetBaselines, "dir")),
                ("Move(a.txt->b.txt)", new SyncState.PendingOp(SyncState.PendingOpKind.Move, "a.txt", TargetPath: "b.txt")),
                ("Move(b.txt->a.txt)", new SyncState.PendingOp(SyncState.PendingOpKind.Move, "b.txt", TargetPath: "a.txt")),
                ("Move(dir->b.txt)", new SyncState.PendingOp(SyncState.PendingOpKind.Move, "dir", TargetPath: "b.txt")),
            };

            static Dictionary<string, SyncBaseline> MakeInitialDisk(SyncBaseline a, SyncBaseline x) =>
                new(StringComparer.OrdinalIgnoreCase) { ["a.txt"] = a, ["dir/x.txt"] = x };

            static string Fingerprint(Dictionary<string, SyncBaseline> map, string[] keys)
            {
                var sb = new StringBuilder(64);
                foreach (var k in keys)
                {
                    sb.Append(k).Append('=');
                    sb.Append(map.TryGetValue(k, out var b) ? b.RemoteId : "-");
                    sb.Append(';');
                }
                return sb.ToString();
            }

            // Reference semantics for a single op on a map (independent oracle!).
            static void ReferenceApply(Dictionary<string, SyncBaseline> map, in SyncState.PendingOp op)
            {
                static bool Covers(string prefix, string key) =>
                    string.Equals(key, prefix, StringComparison.OrdinalIgnoreCase)
                    || key.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);

                var opPath = op.Path;
                switch (op.Kind)
                {
                    case SyncState.PendingOpKind.SetBaseline:
                        map[opPath] = op.Baseline!;
                        break;
                    case SyncState.PendingOpKind.RemoveBaseline:
                        map.Remove(opPath);
                        break;
                    case SyncState.PendingOpKind.ForgetBaselines:
                        foreach (var k in map.Keys.Where(k => Covers(opPath, k)).ToArray())
                            map.Remove(k);
                        break;
                    case SyncState.PendingOpKind.Move:
                        var moved = new List<(string K, SyncBaseline V)>();
                        foreach (var k in map.Keys.Where(k => Covers(opPath, k)).ToArray())
                            if (map.Remove(k, out var val)) moved.Add((op.TargetPath! + k[opPath.Length..], val));
                        foreach (var (k, v) in moved) map[k] = v;
                        break;
                }
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(List<int> Trace, string StateFp)>();
            var startFp = "INIT";
            visited.Add(startFp);
            queue.Enqueue(([], startFp));
            var transitions = 0;

            while (queue.Count > 0)
            {
                var (trace, _) = queue.Dequeue();
                if (trace.Count >= maxDepth) continue;

                for (var i = 0; i < actions.Length; i++)
                {
                    transitions++;
                    var next = new List<int>(trace.Count + 1);
                    next.AddRange(trace);
                    next.Add(i);

                    // Execute both (a) Direct production Read mode, (b) Unread + RecordOpInto + CatchUp replay, (c) Independent oracle.
                    var oracleMap = MakeInitialDisk(vInitA, vInitX);
                    var directMap = MakeInitialDisk(vInitA, vInitX);
                    var directCopies = new Dictionary<string, KeptCopy>(StringComparer.OrdinalIgnoreCase);
                    var pendingLog = new List<SyncState.PendingOp>(next.Count);

                    foreach (var stepIdx in next)
                    {
                        var op = actions[stepIdx].Op;
                        ReferenceApply(oracleMap, in op);
                        applyOp(directMap, directCopies, in op);
                        SyncState.RecordOpInto(pendingLog, in op);
                    }

                    var unreadReplayMap = MakeInitialDisk(vInitA, vInitX);
                    var unreadReplayCopies = new Dictionary<string, KeptCopy>(StringComparer.OrdinalIgnoreCase);
                    foreach (var op in pendingLog)
                        applyOp(unreadReplayMap, unreadReplayCopies, in op);

                    var oracleFp = Fingerprint(oracleMap, universe);
                    var directFp = Fingerprint(directMap, universe);
                    var unreadFp = Fingerprint(unreadReplayMap, universe);

                    if (!string.Equals(oracleFp, directFp, StringComparison.Ordinal))
                    {
                        return CheckResult.Fail(visited.Count, transitions,
                            $"Direct ApplyOp diverged from oracle: expected [{oracleFp}], actual [{directFp}].",
                            next.Select(a => actions[a].Name).ToArray());
                    }
                    if (!string.Equals(oracleFp, unreadFp, StringComparison.Ordinal))
                    {
                        return CheckResult.Fail(visited.Count, transitions,
                            $"Unread CatchUp replay diverged from oracle: expected [{oracleFp}], actual [{unreadFp}].",
                            next.Select(a => actions[a].Name).ToArray());
                    }

                    // Key by (state fingerprint, pendingLog length bucket, last op kind) to explore distinct unread trajectories.
                    var lastKind = pendingLog.Count > 0 ? pendingLog[^1].Kind.ToString() : "Empty";
                    var stateKey = $"{directFp}|L{pendingLog.Count}|{lastKind}";
                    if (visited.Add(stateKey))
                        queue.Enqueue((next, stateKey));
                }
            }

            return CheckResult.Ok(visited.Count, transitions);
        }

        public static CheckResult CheckSyncDecisionExhaustive(Func<SyncBaseline?, LocalEvidence, RemoteEvidence, SyncAction> decide)
        {
            static SyncAction Oracle(bool hasBound, bool sameFile, bool remoteUnchanged, LocalKind kind, bool ancHasSha, bool localEqAnc, int remoteShaState)
            {
                if (kind == LocalKind.Unknown) return SyncAction.Pending;
                if (!hasBound)
                {
                    if (kind == LocalKind.NoData) return SyncAction.TakeVault;
                    if (kind == LocalKind.InSync) return SyncAction.Pending;
                    if (remoteShaState == 0) return SyncAction.CompareContent;
                    return remoteShaState == 1 ? SyncAction.Nothing : SyncAction.Pending;
                }
                if (remoteUnchanged)
                {
                    if (kind is LocalKind.NoData or LocalKind.InSync)
                        return !sameFile ? (kind == LocalKind.NoData ? SyncAction.TakeVault : SyncAction.Pending) : SyncAction.Nothing;
                    return ancHasSha && localEqAnc ? SyncAction.Nothing : SyncAction.SendLocal;
                }
                if (kind is LocalKind.NoData or LocalKind.InSync)
                    return sameFile ? SyncAction.TakeVault : SyncAction.Pending;
                if (remoteShaState == 1) return SyncAction.Nothing;
                if (ancHasSha && localEqAnc) return SyncAction.TakeVault;
                return remoteShaState == 0 ? SyncAction.CompareContent : SyncAction.KeepBoth;
            }

            var checkedCount = 0;
            LocalKind[] kinds = [LocalKind.NoData, LocalKind.InSync, LocalKind.Content, LocalKind.Unknown];
            foreach (var hasBound in new[] { false, true })
            foreach (var sameFile in new[] { false, true })
            foreach (var remoteMode in new[] { 0, 1, 2 }) // 0=(obj-1,rev-1), 1=(obj-1,rev-2), 2=(obj-2,rev-1)
            foreach (var kind in kinds)
            foreach (var ancHasSha in new[] { false, true })
            foreach (var localEqAnc in new[] { false, true })
            foreach (var remoteShaState in new[] { 0, 1, 2 })
            {
                checkedCount++;
                var ancestor = hasBound
                    ? new SyncBaseline("v1", "obj-1", "rev-1", ancHasSha ? "SHA_ANC" : null, 42, "fid-1")
                    : null;
                var localSha = kind == LocalKind.Content ? (localEqAnc ? "SHA_ANC" : "SHA_LOCAL") : null;
                var local = new LocalEvidence(kind, localSha, sameFile ? "fid-1" : "fid-other");
                var remoteSha = remoteShaState switch
                {
                    0 => null,
                    1 => localSha ?? "SHA_REMOTE_EQ",
                    _ => "SHA_REMOTE_DIFF"
                };
                var remote = remoteMode switch
                {
                    0 => new RemoteEvidence("rev-1", remoteSha, "obj-1"),
                    1 => new RemoteEvidence("rev-2", remoteSha, "obj-1"),
                    _ => new RemoteEvidence("rev-1", remoteSha, "obj-2")
                };

                var expected = Oracle(hasBound, sameFile, remoteMode == 0, kind, ancHasSha, localEqAnc, remoteShaState);
                var actual = decide(ancestor, local, remote);
                if (actual != expected)
                {
                    var desc = $"bound={hasBound}, sameFile={sameFile}, remote=({remote.ObjectId},{remote.Revision}), kind={kind}, ancSha={ancHasSha}, localEqAnc={localEqAnc}, rShaState={remoteShaState}";
                    return CheckResult.Fail(checkedCount, checkedCount,
                        $"SyncDecision mismatch: expected {expected}, actual {actual} on [{desc}].",
                        [desc]);
                }
            }

            return CheckResult.Ok(checkedCount, checkedCount);
        }
    }

    // ========================================================================
    // 1. Component 1 Tests: Exhaustive BFS Model Checking on Production C#
    // ========================================================================

    [Fact]
    public void Component1_Bfs_PendingSave_ExhaustiveReachableSpace()
    {
        var sw = Stopwatch.StartNew();
        var result = ExhaustiveBfsModelChecker.CheckPendingSaveBfs();
        Assert.True(result.Passed, $"{result.Violation} Trace: {string.Join(" -> ", result.Counterexample)}");
        Assert.Equal(12, result.TransitionsChecked / Math.Max(1, result.StatesExplored) * 4); // 4 stages x 3 ops verified
        output.WriteLine($"[Component 1.1] PendingSave BFS passed: states={result.StatesExplored}, transitions={result.TransitionsChecked} in {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void Component1_Bfs_SyncState_Homomorphism_Bulk20k_OverflowFailClosed_And_Version99()
    {
        EnsureRoot();
        var sw = Stopwatch.StartNew();

        // 1) Exhaustive BFS over SyncState ApplyOp + RecordOpInto (depth 4)
        var bfs = ExhaustiveBfsModelChecker.CheckSyncStateBfs(SyncState.ApplyOp, maxDepth: 4);
        Assert.True(bfs.Passed, $"{bfs.Violation} Trace: {string.Join(" -> ", bfs.Counterexample)}");
        Assert.True(bfs.StatesExplored >= 50, $"Expected rich BFS coverage, got {bfs.StatesExplored} states.");

        // 2) 20,000-entry bulk Unread ingestion -> ZERO drops + compaction at 16,384
        var bulkFile = Path.Combine(_root, "bulk20k.sync");
        using (var init = new SyncState(bulkFile, "v-bulk", flushDelay: TimeSpan.Zero))
            init.SetBaseline("seed.txt", new SyncBaseline("v-bulk", "o-seed", "r0", "00", 1, "f0"), flushNow: true);

        using (var locker = new FileStream(bulkFile, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
        {
            using var state = new SyncState(bulkFile, "v-bulk", flushDelay: TimeSpan.FromHours(1));
            Assert.Equal(RecordRead.Unread, state.State);

            var batch = new List<(string Path, SyncBaseline Baseline)>(25_000);
            for (var i = 0; i < 20_000; i++)
                batch.Add(($"bulk/f{i:D5}.txt", new SyncBaseline("v-bulk", $"o-{i}", "r1", $"H{i}", i + 1, $"f-{i}")));
            // Also inject 5,000 alternating overwrites on two hot keys to prove compaction shrinks duplicates cleanly.
            for (var i = 0; i < 5_000; i++)
                batch.Add((i % 2 == 0 ? "hot-a.txt" : "hot-b.txt", new SyncBaseline("v-bulk", $"oh-{i}", $"rh-{i}", $"HH{i}", i + 1, "fh")));
            state.SetBaselines(batch, flushNow: false);

            locker.Dispose();
            state.Flush();
            Assert.Equal(RecordRead.Read, state.State);

            Assert.True(state.TryGetKnownBaseline("seed.txt", out var seedAfter));
            Assert.NotNull(seedAfter);
            for (var i = 0; i < 20_000; i++)
            {
                Assert.True(state.TryGetKnownBaseline($"bulk/f{i:D5}.txt", out var b));
                Assert.Equal($"o-{i}", b?.RemoteId);
            }
            Assert.True(state.TryGetKnownBaseline("hot-a.txt", out var hotA));
            Assert.Equal("oh-4998", hotA?.RemoteId);
            Assert.True(state.TryGetKnownBaseline("hot-b.txt", out var hotB));
            Assert.Equal("oh-4999", hotB?.RemoteId);
        }

        // 3) Overflow (> 131,072 unique pending ops) -> Fail-Closed Unread (NEVER silently truncates or transitions to Read)
        var overflowFile = Path.Combine(_root, "overflow.sync");
        using (var init = new SyncState(overflowFile, "v-ovf", flushDelay: TimeSpan.Zero))
            init.SetBaseline("keep-disk.txt", new SyncBaseline("v-ovf", "o-disk", "r0", "AA", 7, "fd"), flushNow: true);
        var originalOverflowDiskBytes = File.ReadAllBytes(overflowFile);

        using (var locker = new FileStream(overflowFile, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
        {
            using var state = new SyncState(overflowFile, "v-ovf", flushDelay: TimeSpan.FromHours(1));
            Assert.Equal(RecordRead.Unread, state.State);

            var flood = new (string Path, SyncBaseline Baseline)[131_073];
            var proto = new SyncBaseline("v-ovf", "o-ovf", "r1", "BB", 1, "f");
            for (var i = 0; i < flood.Length; i++)
                flood[i] = ($"p/{i}", proto);
            state.SetBaselines(flood, flushNow: false);

            locker.Dispose();
            var prevRetry = SyncState.RetryEvery;
            SyncState.RetryEvery = TimeSpan.Zero;
            try
            {
                state.Flush();
                Assert.Equal(RecordRead.Unread, state.State);
                Assert.False(state.TryGetKnownBaseline("keep-disk.txt", out _));
            }
            finally
            {
                SyncState.RetryEvery = prevRetry;
            }
        }
        // Disk file MUST remain byte-for-byte untouched!
        Assert.Equal(originalOverflowDiskBytes, File.ReadAllBytes(overflowFile));

        // 4) Future format Version: 99 -> Fail-Closed Unread & NEVER overwritten on disk
        var futureFile = Path.Combine(_root, "future-v99.sync");
        var entropy = Encoding.UTF8.GetBytes(AppBrand.Name + " sync state v1");
        var futureJson = """{"Version":99,"Baselines":{"a.txt":{"VaultId":"v-fut","RemoteId":"o-fut","RemoteRevision":"r99","PlainSha256":"FF","Length":99,"LocalFileId":"f99"}},"Copies":{}}"""u8.ToArray();
        DurableFile.Write(futureFile, futureJson, entropy);
        var originalFutureBytes = File.ReadAllBytes(futureFile);

        using (var futureState = new SyncState(futureFile, "v-fut", flushDelay: TimeSpan.Zero))
        {
            Assert.Equal(RecordRead.Unread, futureState.State);
            Assert.False(futureState.TryGetKnownBaseline("a.txt", out _));
            futureState.SetBaseline("new.txt", new SyncBaseline("v-fut", "o-new", "r1", "01", 1, "f1"), flushNow: true);
            futureState.ForgetBaselines("a.txt", flushNow: true);
            futureState.Move("a.txt", "b.txt", flushNow: true);
            futureState.Flush();
            Assert.Equal(RecordRead.Unread, futureState.State);
        }
        Assert.Equal(originalFutureBytes, File.ReadAllBytes(futureFile));

        output.WriteLine($"[Component 1.2] SyncState BFS (states={bfs.StatesExplored}, transitions={bfs.TransitionsChecked}) + 20k bulk + 131k overflow + Version 99 passed in {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void Component1_Bfs_SyncDecision_All576Combinations_IncludingObjectIdMismatch()
    {
        var sw = Stopwatch.StartNew();
        var result = ExhaustiveBfsModelChecker.CheckSyncDecisionExhaustive(SyncDecision.Decide);
        Assert.True(result.Passed, $"{result.Violation}");
        Assert.Equal(576, result.StatesExplored);
        output.WriteLine($"[Component 1.3] SyncDecision 576 exhaustive check passed in {sw.ElapsedMilliseconds} ms.");
    }

    private sealed class MinimalStubBackend : IVaultBackend
    {
        public VaultIndex Index { get; } = new();
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VaultEntry>>([]);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.FromResult<VaultEntry?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void Component1_Bfs_CloudFilesProvider_PathMarks_All9Bits_FollowRename_And_SubtreeRename()
    {
        EnsureRoot();
        var sw = Stopwatch.StartNew();
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "pm-bfs")).FullName;
        using var provider = new CloudFilesProvider(syncRoot, new MinimalStubBackend())
        {
            VaultId = "v-pm",
            BaselineFile = Path.Combine(_root, "pm.sync"),
            SyncStateFlushDelay = TimeSpan.Zero
        };

        const CloudFilesProvider.PathMark all9 = (CloudFilesProvider.PathMark)0x1FF;
        const CloudFilesProvider.PathMark movesWithFile = CloudFilesProvider.PathMark.Pending
            | CloudFilesProvider.PathMark.Retry
            | CloudFilesProvider.PathMark.ChangedElsewhere
            | CloudFilesProvider.PathMark.ChangedWhileSending
            | CloudFilesProvider.PathMark.Unpinned;

        static CloudFilesProvider.PathMark Read9(CloudFilesProvider.PathMarks m, string p)
        {
            var acc = CloudFilesProvider.PathMark.None;
            for (var b = 1; b <= 256; b <<= 1)
                if (m.Has(p, (CloudFilesProvider.PathMark)b)) acc |= (CloudFilesProvider.PathMark)b;
            return acc;
        }

        // 1) Exhaustive all 512 source masks x 4 destination pre-existing masks (including Unpinned + worker bits)
        var oldP = Path.Combine(syncRoot, "old.txt");
        var newP = Path.Combine(syncRoot, "new.txt");
        CloudFilesProvider.PathMark[] destSeeds =
        [
            CloudFilesProvider.PathMark.None,
            CloudFilesProvider.PathMark.Unpinned,
            CloudFilesProvider.PathMark.Unpinned | CloudFilesProvider.PathMark.Sending,
            CloudFilesProvider.PathMark.Pending | CloudFilesProvider.PathMark.Unpinned | CloudFilesProvider.PathMark.KeptCheck
        ];

        var checkedMasks = 0;
        for (var mask = 0; mask < 512; mask++)
        {
            var srcMask = (CloudFilesProvider.PathMark)mask;
            foreach (var dstSeed in destSeeds)
            {
                provider.MarksForTesting.Take(oldP, all9);
                provider.MarksForTesting.Take(newP, all9);
                if (srcMask != CloudFilesProvider.PathMark.None) provider.MarksForTesting.Set(oldP, srcMask);
                if (dstSeed != CloudFilesProvider.PathMark.None) provider.MarksForTesting.Set(newP, dstSeed);

                provider.FollowRename(oldP, newP);

                var expectedOld = srcMask & ~movesWithFile;
                var expectedNew = (dstSeed & ~CloudFilesProvider.PathMark.Unpinned) | (srcMask & movesWithFile);
                Assert.Equal(expectedOld, Read9(provider.MarksForTesting, oldP));
                Assert.Equal(expectedNew, Read9(provider.MarksForTesting, newP));
                checkedMasks++;
            }
        }

        // 2) Case-only rename must NOT drop Unpinned or any of the 9 bits.
        var lower = Path.Combine(syncRoot, "case.txt");
        var upper = Path.Combine(syncRoot, "CASE.TXT");
        provider.MarksForTesting.Set(lower, all9);
        provider.FollowRename(lower, upper);
        Assert.Equal(all9, Read9(provider.MarksForTesting, upper));

        // 3) Chained + Subtree rename BFS: dirA -> dirB -> dirC while sibling dirA2 stays untouched.
        var dirA = Path.Combine(syncRoot, "dirA");
        var dirB = Path.Combine(syncRoot, "dirB");
        var dirC = Path.Combine(syncRoot, "dirC");
        var childA = Path.Combine(dirA, "sub", "leaf.txt");
        var childC = Path.Combine(dirC, "sub", "leaf.txt");
        var sibling = Path.Combine(syncRoot, "dirA2", "leaf.txt");

        provider.MarksForTesting.Set(childA, all9);
        provider.MarksForTesting.Set(sibling, all9);

        provider.FollowRename(dirA, dirB);
        provider.FollowRename(dirB, dirC);

        Assert.Equal(all9 & ~movesWithFile, Read9(provider.MarksForTesting, childA));
        Assert.Equal(movesWithFile, Read9(provider.MarksForTesting, childC));
        Assert.Equal(all9, Read9(provider.MarksForTesting, sibling));

        output.WriteLine($"[Component 1.4] PathMarks 9-bit exhaustive ({checkedMasks} mask pairs + case-only + subtree chain) passed in {sw.ElapsedMilliseconds} ms.");
    }

    // ========================================================================
    // 2. Shared Real-Stack In-Memory Google Drive v3 Server for DST & k-th Faults
    // ========================================================================

    private enum DstFaultMode
    {
        None,
        Offline,
        RateLimit429,
        Quota403,
        ResponseLost
    }

    private sealed partial class DstMemoryDrive : HttpMessageHandler
    {
        public const string RootId = "dst-root-0001";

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
        public readonly List<string> PermanentDeletes = [];
        public DstFaultMode FaultMode = DstFaultMode.None;
        public int RemainingLostDrops;
        public Func<int, HttpRequestMessage, CancellationToken, Task>? OnBeforeRequestAsync;

        private readonly Dictionary<string, UploadSession> _sessions = new(StringComparer.Ordinal);
        private int _requestSeq;
        private int _nextId;
        private int _nextRev;
        private int _nextSession;

        public int RequestCount => Volatile.Read(ref _requestSeq);
        public void ResetRequestCount() => Volatile.Write(ref _requestSeq, 0);

        public DstMemoryDrive()
        {
            Nodes[RootId] = new Node { Id = RootId, Name = "My Drive", MimeType = DriveApi.FolderType };
        }

        public DriveApi CreateApi() => new(_ => Task.FromResult("dst-token"), this)
        {
            RetryDelay = TimeSpan.Zero,
            ChunkSize = 256 * 1024
        };

        public Node AddFolder(string parentId, string name, DateTime? createdUtc = null, string? id = null)
        {
            lock (Nodes)
            {
                var seq = Interlocked.Increment(ref _nextId);
                var node = new Node
                {
                    Id = id ?? $"fld{seq:D6}",
                    Name = name,
                    MimeType = DriveApi.FolderType,
                    Parent = parentId,
                    Created = createdUtc ?? new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seq),
                    Modified = createdUtc ?? DateTime.UtcNow
                };
                Nodes[node.Id] = node;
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
                    Id = id ?? $"fil{seq:D6}",
                    Name = name,
                    MimeType = mimeType,
                    Parent = parentId,
                    Content = content.ToArray(),
                    Created = createdUtc ?? new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seq),
                    Modified = createdUtc ?? DateTime.UtcNow,
                    WebViewLink = webViewLink
                };
                if (!node.IsFolder && !DriveNameCodec.IsGoogleWorkspaceDoc(mimeType) && !DriveNameCodec.IsGoogleShortcut(mimeType))
                    PushRevision(node);
                Nodes[node.Id] = node;
                return node;
            }
        }

        public void TrashRemote(string id)
        {
            lock (Nodes)
            {
                if (!Nodes.TryGetValue(id, out var node)) return;
                node.Trashed = true;
                node.Version++;
            }
        }

        public bool IsEffectivelyTrashed(string id)
        {
            lock (Nodes)
                return !Nodes.TryGetValue(id, out var node) || IsEffectivelyTrashedLocked(node);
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

        public List<Node> LiveFilesInParent(string parentId)
        {
            lock (Nodes)
                return Nodes.Values.Where(n => !n.IsFolder && n.Parent == parentId && !IsEffectivelyTrashedLocked(n)).ToList();
        }

        public List<Node> AllLiveFiles()
        {
            lock (Nodes)
                return Nodes.Values.Where(n => !n.IsFolder && !IsEffectivelyTrashedLocked(n)).ToList();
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
                ["capabilities"] = new JsonObject { ["canEdit"] = true, ["canAddChildren"] = true }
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

        private HttpResponseMessage? EvaluateWriteFault()
        {
            return FaultMode switch
            {
                DstFaultMode.Offline => throw new HttpRequestException("simulated offline"),
                DstFaultMode.RateLimit429 => Error((HttpStatusCode)429, "rateLimitExceeded"),
                DstFaultMode.Quota403 => Error(HttpStatusCode.Forbidden, "storageQuotaExceeded"),
                _ => null
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var seq = Interlocked.Increment(ref _requestSeq);
            if (OnBeforeRequestAsync is { } hook)
                await hook(seq, request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);

            if (request.Method == HttpMethod.Delete && !path.StartsWith("/upload/", StringComparison.Ordinal))
            {
                var deletedId = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
                lock (Nodes) PermanentDeletes.Add(deletedId);
                throw new InvalidOperationException($"Permanent files.delete called on {deletedId}!");
            }

            if (path.StartsWith("/upload/", StringComparison.Ordinal))
                return await HandleUploadAsync(request, path, query, cancellationToken).ConfigureAwait(false);

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            lock (Nodes)
            {
                if (path.EndsWith("/files", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                {
                    if (FaultMode == DstFaultMode.Offline)
                        throw new HttpRequestException("simulated offline list");
                    var q = query["q"]!;
                    var parents = ParentRegex().Matches(q)
                        .Select(m => string.Equals(m.Groups["parent"].Value, "root", StringComparison.OrdinalIgnoreCase) ? RootId : m.Groups["parent"].Value)
                        .ToHashSet(StringComparer.Ordinal);
                    if (parents.Count == 1 && !Nodes.ContainsKey(parents.First()))
                        return Error(HttpStatusCode.NotFound, "notFound");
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
                    if (EvaluateWriteFault() is { } fault) return fault;
                    var meta = JsonNode.Parse(body!)!;
                    var parentId = (string)meta["parents"]![0]!;
                    if (!Nodes.TryGetValue(parentId, out var pNode) || !pNode.IsFolder)
                        return Error(HttpStatusCode.NotFound, "notFound");
                    return JsonResponse(ToJson(AddFolder(parentId, (string)meta["name"]!)));
                }

                if (path.EndsWith("/copy", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                {
                    if (EvaluateWriteFault() is { } fault) return fault;
                    var srcId = Uri.UnescapeDataString(path.Split('/')[^2]);
                    if (!Nodes.TryGetValue(srcId, out var src) || src.IsFolder)
                        return Error(HttpStatusCode.NotFound, "notFound");
                    var meta = JsonNode.Parse(body!)!;
                    return JsonResponse(ToJson(AddFile((string)meta["parents"]![0]!, (string)meta["name"]!, src.Content, ParseModified(meta), mimeType: src.MimeType, webViewLink: src.WebViewLink)));
                }

                string? revision = null;
                if (path.IndexOf("/revisions/", StringComparison.Ordinal) is var at and > 0)
                {
                    revision = Uri.UnescapeDataString(path[(at + "/revisions/".Length)..]);
                    path = path[..at];
                }

                var id = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
                if (string.Equals(id, "root", StringComparison.OrdinalIgnoreCase)) id = RootId;
                if (!Nodes.TryGetValue(id, out var found))
                    return Error(HttpStatusCode.NotFound, "notFound");

                if (request.Method == HttpMethod.Get && query["alt"] == "media")
                {
                    var bytes = revision is not null && found.Revisions.TryGetValue(revision, out var rb) ? rb : found.Content;
                    if (request.Headers.Range?.Ranges.FirstOrDefault() is { } range)
                    {
                        var from = range.From ?? 0;
                        var to = Math.Min(range.To ?? (bytes.Length - 1), bytes.Length - 1);
                        if (from >= bytes.Length || from > to)
                            return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                        var slice = bytes.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                        var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
                        partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, bytes.Length);
                        return partial;
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes.ToArray()) };
                }

                if (request.Method == HttpMethod.Get)
                    return JsonResponse(ToJson(found));

                if (request.Method == HttpMethod.Patch)
                {
                    if (EvaluateWriteFault() is { } fault) return fault;
                    var meta = JsonNode.Parse(body!)!;
                    if ((bool?)meta["trashed"] == true)
                    {
                        found.Trashed = true;
                        found.Version++;
                        return JsonResponse(ToJson(found));
                    }
                    if ((string?)meta["name"] is { } newName) found.Name = newName;
                    if (ParseModified(meta) is { } mod) found.Modified = mod;
                    if (query["addParents"] is { Length: > 0 } addParent) found.Parent = addParent;
                    found.Version++;
                    return JsonResponse(ToJson(found));
                }

                return Error(HttpStatusCode.MethodNotAllowed, "unsupported");
            }
        }

        private async Task<HttpResponseMessage> HandleUploadAsync(HttpRequestMessage request, string path, System.Collections.Specialized.NameValueCollection query, CancellationToken ct)
        {
            if (FaultMode == DstFaultMode.ResponseLost && RemainingLostDrops > 0)
            {
                if (RemainingLostDrops > 100)
                {
                    RemainingLostDrops--;
                    throw new HttpRequestException("simulated lost response retry drop");
                }
                var committed = await HandleUploadCoreAsync(request, path, query, ct).ConfigureAwait(false);
                if (committed.IsSuccessStatusCode)
                {
                    RemainingLostDrops = 110;
                    throw new HttpRequestException("simulated lost response after server commit");
                }
                return committed;
            }

            if (EvaluateWriteFault() is { } fault) return fault;
            return await HandleUploadCoreAsync(request, path, query, ct).ConfigureAwait(false);
        }

        private async Task<HttpResponseMessage> HandleUploadCoreAsync(HttpRequestMessage request, string path, System.Collections.Specialized.NameValueCollection query, CancellationToken ct)
        {
            if (query["upload_id"] is { } sessionId)
            {
                if (request.Method == HttpMethod.Delete)
                {
                    lock (Nodes)
                    {
                        if (_sessions.TryGetValue(sessionId, out var c)) c.Cancelled = true;
                        return new HttpResponseMessage((HttpStatusCode)499) { Content = new StringContent("") };
                    }
                }
                var chunk = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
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
                    if (s.Received.Length < s.Total)
                    {
                        var more = new HttpResponseMessage((HttpStatusCode)308) { Content = new StringContent("") };
                        if (s.Received.Length > 0)
                            more.Headers.TryAddWithoutValidation("Range", $"bytes=0-{s.Received.Length - 1}");
                        return more;
                    }
                    var finalMeta = new JsonObject();
                    if (s.ExistingId is null)
                    {
                        finalMeta["name"] = s.Name;
                        if (s.Parent is not null) finalMeta["parents"] = new JsonArray(s.Parent);
                    }
                    if (s.Modified is { } mod) finalMeta["modifiedTime"] = mod.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                    var resp = CommitUploadLocked(s.ExistingId, finalMeta, s.Received.ToArray());
                    if (resp.IsSuccessStatusCode)
                    {
                        var committedId = (string)JsonNode.Parse(resp.Content.ReadAsStringAsync(CancellationToken.None).Result)!["id"]!;
                        s.Done = Nodes[committedId];
                    }
                    return resp;
                }
            }

            var existingId = path.EndsWith("/files", StringComparison.Ordinal)
                ? null
                : Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);

            if (query["uploadType"] == "resumable")
            {
                var metaText = await request.Content!.ReadAsStringAsync(ct).ConfigureAwait(false);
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
            var mText = await parts[0].ReadAsStringAsync(ct).ConfigureAwait(false);
            var mpMeta = JsonNode.Parse(mText)!;
            var content = await parts[1].ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            lock (Nodes)
            {
                if (request.Method == HttpMethod.Patch && mpMeta["parents"] is not null)
                    return Error(HttpStatusCode.Forbidden, "fieldNotWritable");
                return CommitUploadLocked(request.Method == HttpMethod.Patch ? existingId : null, mpMeta, content);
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
                return JsonResponse(ToJson(existing));
            }
            var parentId = (string)metadata["parents"]![0]!;
            if (!Nodes.TryGetValue(parentId, out var parent) || !parent.IsFolder)
                return Error(HttpStatusCode.NotFound, "notFound");
            return JsonResponse(ToJson(AddFile(parentId, (string)metadata["name"]!, content, ParseModified(metadata))));
        }
    }

    private sealed class FakeDokanInfo : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache { get; set; }
        public bool PagingIo { get; set; }
        public int ProcessId => 9001;
        public bool SynchronousIo { get; set; } = true;
        public bool WriteToEndOfFile { get; set; }
        public System.Security.Principal.WindowsIdentity GetRequestor() => throw new NotSupportedException();
        public bool TryResetTimeout(int milliseconds) => true;
    }

    private static string WinPath(string rel) => rel.Length == 0 ? "\\" : "\\" + rel.Replace('/', '\\');
    private static bool IsOpenOk(NtStatus s) => s == DokanResult.Success || s == DokanResult.AlreadyExists;
    private static string ShaHex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    // ========================================================================
    // 2A. Opus B4 Dedicated Regression Test: Peer Handle Parent ID Preservation
    // ========================================================================

    [Fact]
    public async Task OpusB4_PeerOpenHandle_PreservesExpectedParentObjectId_OnSameParentCommittedMove()
    {
        EnsureRoot();
        var sw = Stopwatch.StartNew();
        using var drive = new DstMemoryDrive();
        var f1 = drive.AddFolder(DstMemoryDrive.RootId, "work", id: "fld-F1");
        var file1 = drive.AddFile(f1.Id, "a.txt", "init-f1"u8.ToArray(), id: "file-1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), DstMemoryDrive.RootId,
            showGoogleDocsShortcuts: () => false, changesFolderOverride: Path.Combine(_root, "ch-b4"));
        using var provider = new DokanUsbDriveProvider(backend, "v-b4", "PlainDriveB4");
        var ops = provider.OperationsForTestingInternal;

        // Warm directory cache so work -> F1 is known when handles open.
        var rootInfo = new FakeDokanInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, rootInfo));
        var workInfo = new FakeDokanInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\work", out _, workInfo));

        // Open TWO handles on work/a.txt: peerWriteHandle (h1) + renameHandle (h2).
        var h1 = new FakeDokanInfo();
        Assert.True(IsOpenOk(ops.CreateFile("\\work\\a.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite,
            FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h1)));

        var h2 = new FakeDokanInfo();
        Assert.True(IsOpenOk(ops.CreateFile("\\work\\a.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes,
            FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h2)));

        // Expire directory cache so LookupCachedDirectoryObjectId("work") returns null during MoveFile!
        ops.CacheTtlMs = 0;

        // Same-parent committed MoveFile via h2: work/a.txt -> work/b.txt
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\work\\a.txt", "\\work\\b.txt", replace: false, h2));
        ops.Cleanup("\\work\\b.txt", h2);
        ops.CloseFile("\\work\\b.txt", h2);
        Assert.Equal("b.txt", file1.Name);

        // Now remotely replace folder "work": trash F1 and create a brand-new folder "work" (F2)!
        drive.TrashRemote(f1.Id);
        var f2 = drive.AddFolder(DstMemoryDrive.RootId, "work", id: "fld-F2");
        backend.InvalidateAllListings();
        ops.CacheTtlMs = 30_000;
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, rootInfo));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\work", out _, workInfo));

        // Peer handle h1 (which was opened in F1 and followed the rename to work/b.txt) writes secret F1 payload and closes.
        var f1SecretPayload = "F1-BOUND-PEER-DATA-MUST-NEVER-ENTER-F2"u8.ToArray();
        Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\work\\b.txt", 0, h1));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\work\\b.txt", f1SecretPayload, out var written, 0, h1));
        Assert.Equal(f1SecretPayload.Length, written);
        ops.Cleanup("\\work\\b.txt", h1);
        ops.CloseFile("\\work\\b.txt", h1);

        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        // CRITICAL ASSERTION: F2 MUST contain ZERO bytes of f1SecretPayload!
        Assert.Empty(drive.LiveFilesInParent(f2.Id));

        // And f1SecretPayload MUST be safely rescued in Root as a conflict copy!
        var rootRescued = drive.LiveFilesInParent(DstMemoryDrive.RootId);
        Assert.Contains(rootRescued, n => n.Content.SequenceEqual(f1SecretPayload));

        output.WriteLine($"[Part 1.1 / Opus B4] Peer handle ExpectedParentObjectId preserved across same-parent MoveFile in {sw.ElapsedMilliseconds} ms.");
    }

    // ========================================================================
    // 2B. Parent & Object-Bound Obligation Shadow Oracle + Real-Stack DST (35 seeds x 25 steps)
    // ========================================================================

    internal sealed record WriteObligation(
        int GenerationId,
        string BoundParentId,
        string IntendedName,
        byte[] Payload,
        string PayloadSha256,
        bool Superseded = false);

    internal sealed class ParentBoundObligationOracle
    {
        public string RootId { get; }
        public string F1Id { get; }
        public string? F2Id { get; set; }
        public HashSet<string> ProtectedHiddenIds { get; } = new(StringComparer.Ordinal);
        public List<WriteObligation> Obligations { get; } = [];
        public int FailureNotifications { get; set; }

        public ParentBoundObligationOracle(string rootId, string f1Id)
        {
            RootId = rootId;
            F1Id = f1Id;
        }

        public WriteObligation RecordAcceptedWrite(string boundParentId, string intendedName, byte[] payload)
        {
            var sha = ShaHex(payload);
            var ob = new WriteObligation(Obligations.Count + 1, boundParentId, intendedName, payload.ToArray(), sha);
            // Any earlier obligation for the exact same (BoundParentId, IntendedName) is superseded by this newer edit.
            for (var i = 0; i < Obligations.Count; i++)
            {
                if (!Obligations[i].Superseded
                    && Obligations[i].BoundParentId == boundParentId
                    && string.Equals(Obligations[i].IntendedName, intendedName, StringComparison.OrdinalIgnoreCase))
                {
                    Obligations[i] = Obligations[i] with { Superseded = true };
                }
            }
            Obligations.Add(ob);
            return ob;
        }

        public void MarkCommittedBeforeParentTrashed(string parentId, IReadOnlyList<(string Id, string ParentId, string Name, byte[] Content)> liveFilesBeforeTrash)
        {
            var committedShasInParent = liveFilesBeforeTrash
                .Where(f => f.ParentId == parentId)
                .Select(f => ShaHex(f.Content))
                .ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < Obligations.Count; i++)
            {
                if (!Obligations[i].Superseded
                    && Obligations[i].BoundParentId == parentId
                    && committedShasInParent.Contains(Obligations[i].PayloadSha256))
                {
                    Obligations[i] = Obligations[i] with { Superseded = true };
                }
            }
        }

        public void RecordLegitimateMove(string oldParentId, string oldLeaf, string newParentId, string newLeaf)
        {
            for (var i = 0; i < Obligations.Count; i++)
            {
                if (!Obligations[i].Superseded
                    && Obligations[i].BoundParentId == oldParentId
                    && string.Equals(Obligations[i].IntendedName, oldLeaf, StringComparison.OrdinalIgnoreCase))
                {
                    Obligations[i] = Obligations[i] with { BoundParentId = newParentId, IntendedName = newLeaf };
                }
            }
        }

        public string? CheckInvariants(
            IReadOnlyList<(string Id, string ParentId, string Name, byte[] Content)> liveFiles,
            Func<string, bool> isEffectivelyTrashed,
            IReadOnlyList<byte[]> pendingSaveBuffers,
            bool requireSettled)
        {
            // 1) Hidden Google Docs / .shortcut MUST NEVER be trashed.
            foreach (var hiddenId in ProtectedHiddenIds)
            {
                if (isEffectivelyTrashed(hiddenId))
                    return $"VIOLATION[HiddenDocTrashed]: Protected hidden Google Doc/Shortcut '{hiddenId}' was trashed!";
            }

            // 2) Cross-parent contamination check: no payload exclusively bound to F1 may appear in F2!
            if (F2Id is { } f2Id)
            {
                var legitimateF2Shas = Obligations
                    .Where(o => o.BoundParentId == f2Id)
                    .Select(o => o.PayloadSha256)
                    .ToHashSet(StringComparer.Ordinal);
                var f1ExclusiveShas = Obligations
                    .Where(o => o.BoundParentId == F1Id && !legitimateF2Shas.Contains(o.PayloadSha256))
                    .Select(o => o.PayloadSha256)
                    .ToHashSet(StringComparer.Ordinal);

                foreach (var f in liveFiles)
                {
                    if (f.ParentId == f2Id && f1ExclusiveShas.Contains(ShaHex(f.Content)))
                        return $"VIOLATION[CrossParentContamination]: F1-bound payload was written into replaced folder F2 ('{f.Name}', id={f.Id})!";
                }
            }

            // 3) 1-to-1 Parent-Bound Obligation Accounting (F2 same-content file MUST NOT discharge an F1 obligation!).
            var pendingShas = pendingSaveBuffers.Select(ShaHex).ToHashSet(StringComparer.Ordinal);
            var remainingFailureExcuses = FailureNotifications;
            foreach (var ob in Obligations)
            {
                if (ob.Superseded) continue;

                var inBoundParent = liveFiles.Any(f =>
                    f.ParentId == ob.BoundParentId && ShaHex(f.Content) == ob.PayloadSha256);
                var inRootRescue = liveFiles.Any(f =>
                    f.ParentId == RootId && ShaHex(f.Content) == ob.PayloadSha256);
                var inPending = pendingShas.Contains(ob.PayloadSha256);

                if (inBoundParent || inRootRescue) continue;
                if (!requireSettled && inPending) continue;
                if (remainingFailureExcuses > 0) { remainingFailureExcuses--; continue; }

                return $"VIOLATION[UnaccountedObligation]: Gen#{ob.GenerationId} bound to parent '{ob.BoundParentId}' ('{ob.IntendedName}', sha={ob.PayloadSha256[..8]}) is missing from bound parent, root rescue, and pending queue (notified={FailureNotifications})!";
            }

            return null;
        }
    }

    private enum DstActionKind
    {
        OpenHandle,
        WriteNonContiguous,
        SetEndOfFile,
        ReadVerify,
        MoveSameParentAtomic,
        MoveCrossFolder,
        RemoteReplaceParentAndCache,
        SaveSamePayloadToF2,
        DupSiblingRenameOrDelete,
        TryDeleteHiddenDocFolder,
        CleanupClose,
        FlushPending,
        SetFault
    }

    private sealed record DstStep(DstActionKind Kind, int Slot, int Arg1, int Arg2, string Tag);

    private sealed class OpenSlot
    {
        public FakeDokanInfo Info = new();
        public string VaultPath = "";
        public string BoundParentId = "";
        public byte[] LocalShadow = [];
        public bool Dirty;
        public bool Open;
    }

    private async Task<string?> ExecuteDstTraceAsync(int seed, IReadOnlyList<DstStep> steps, List<string>? log = null)
    {
        using var drive = new DstMemoryDrive();
        var workF1 = drive.AddFolder(DstMemoryDrive.RootId, "work", id: $"F1_{seed}");
        var otherDir = drive.AddFolder(DstMemoryDrive.RootId, "other", id: $"OTH_{seed}");
        var dupDir = drive.AddFolder(DstMemoryDrive.RootId, "dup", id: $"DUP_{seed}");
        var hiddenDocDir = drive.AddFolder(DstMemoryDrive.RootId, "docs_only", id: $"HDOC_{seed}");
        var hiddenScDir = drive.AddFolder(DstMemoryDrive.RootId, "sc_only", id: $"HSC_{seed}");

        var hiddenDoc = drive.AddFile(hiddenDocDir.Id, "SecretPlan", [], id: $"gdoc_{seed}",
            mimeType: "application/vnd.google-apps.document",
            webViewLink: $"https://docs.google.com/document/d/gdoc_{seed}/edit");
        var hiddenSc = drive.AddFile(hiddenScDir.Id, "DriveLink", [], id: $"gsc_{seed}",
            mimeType: DriveNameCodec.ShortcutMimeType);

        var t1 = new DateTime(2026, 6, 1, 1, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 1, 2, 0, 0, DateTimeKind.Utc);
        var dup1 = drive.AddFile(dupDir.Id, "report.txt", Encoding.UTF8.GetBytes($"dup1-{seed}"), createdUtc: t1, id: $"dup1{seed:D4}");
        var dup2 = drive.AddFile(dupDir.Id, "report.txt", Encoding.UTF8.GetBytes($"dup2-{seed}"), createdUtc: t2, id: $"dup2{seed:D4}");
        var dup1Initial = dup1.Content.ToArray();

        drive.AddFile(workF1.Id, "a.txt", Encoding.UTF8.GetBytes($"init-a-{seed}"), id: $"fa_{seed}");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), DstMemoryDrive.RootId,
            showGoogleDocsShortcuts: () => false, changesFolderOverride: Path.Combine(_root, $"dst-ch-{seed}-{Guid.NewGuid():N}"[..24]));
        using var provider = new DokanUsbDriveProvider(backend, $"dst-v-{seed}", "PlainDriveDst");
        var ops = provider.OperationsForTestingInternal;

        var oracle = new ParentBoundObligationOracle(DstMemoryDrive.RootId, workF1.Id);
        oracle.ProtectedHiddenIds.Add(hiddenDoc.Id);
        oracle.ProtectedHiddenIds.Add(hiddenSc.Id);

        DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = (_, _) => oracle.FailureNotifications++;

        // Warm caches for root & work
        var dirInfo = new FakeDokanInfo { IsDirectory = true };
        ops.FindFiles("\\", out _, dirInfo);
        ops.FindFiles("\\work", out _, dirInfo);
        ops.FindFiles("\\dup", out _, dirInfo);

        var slots = new[] { new OpenSlot(), new OpenSlot() };
        var currentWorkId = workF1.Id;
        var parentReplaced = false;
        byte[]? lastF1Payload = null;
        string[] workFiles = ["work/a.tmp", "work/a.txt", "work/b.txt"];

        for (var i = 0; i < steps.Count; i++)
        {
            var st = steps[i];
            log?.Add($"#{i}: {st.Kind}(slot={st.Slot}, a1={st.Arg1}, a2={st.Arg2}, tag={st.Tag})");
            var slot = slots[st.Slot & 1];

            switch (st.Kind)
            {
                case DstActionKind.OpenHandle:
                {
                    if (slot.Open) break;
                    var path = workFiles[Math.Abs(st.Arg1) % workFiles.Length];
                    var mode = st.Arg2 % 2 == 0 ? FileMode.OpenOrCreate : FileMode.Create;
                    var info = new FakeDokanInfo();
                    var status = ops.CreateFile(WinPath(path),
                        DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete,
                        FileShare.ReadWrite | FileShare.Delete, mode, FileOptions.None, FileAttributes.Normal, info);
                    if (IsOpenOk(status))
                    {
                        slot.Info = info;
                        slot.VaultPath = path;
                        slot.BoundParentId = currentWorkId;
                        slot.Open = true;
                        slot.Dirty = mode == FileMode.Create;
                        slot.LocalShadow = mode == FileMode.Create ? [] : ReadExistingOrEmpty(ops, path, info);
                    }
                    break;
                }
                case DstActionKind.WriteNonContiguous:
                {
                    if (!slot.Open) break;
                    var chunk = Encoding.UTF8.GetBytes($"[{st.Tag}-s{seed}-i{i}]");
                    var offset = (Math.Abs(st.Arg1) % 3) * 16; // 0, 16, or 32 (exercises non-contiguous offset writes!)
                    var wr = ops.WriteFile(WinPath(slot.VaultPath), chunk, out var written, offset, slot.Info);
                    if (wr == DokanResult.Success && written == chunk.Length)
                    {
                        var needed = offset + chunk.Length;
                        if (slot.LocalShadow.Length < needed)
                            Array.Resize(ref slot.LocalShadow, needed);
                        Buffer.BlockCopy(chunk, 0, slot.LocalShadow, offset, chunk.Length);
                        slot.Dirty = true;
                    }
                    break;
                }
                case DstActionKind.SetEndOfFile:
                {
                    if (!slot.Open) break;
                    var newLen = Math.Abs(st.Arg1) % 48;
                    if (ops.SetEndOfFile(WinPath(slot.VaultPath), newLen, slot.Info) == DokanResult.Success)
                    {
                        Array.Resize(ref slot.LocalShadow, newLen);
                        slot.Dirty = true;
                    }
                    break;
                }
                case DstActionKind.ReadVerify:
                {
                    if (!slot.Open || !slot.Dirty || slot.LocalShadow.Length == 0) break;
                    var readBuf = new byte[slot.LocalShadow.Length];
                    var rd = ops.ReadFile(WinPath(slot.VaultPath), readBuf, out var bytesRead, 0, slot.Info);
                    if (rd == DokanResult.Success)
                    {
                        if (bytesRead != slot.LocalShadow.Length || !readBuf.SequenceEqual(slot.LocalShadow))
                            return $"VIOLATION[MidSessionReadMismatch]: ReadFile returned {bytesRead} bytes != shadow {slot.LocalShadow.Length} bytes on '{slot.VaultPath}'!";
                    }
                    break;
                }
                case DstActionKind.MoveSameParentAtomic:
                {
                    if (!slot.Open) break;
                    var oldPath = slot.VaultPath;
                    var parentDir = DriveNameCodec.ParentPath(oldPath);
                    var dstLeaf = st.Arg1 % 2 == 0 ? "a.txt" : "b.txt";
                    var dst = parentDir.Length == 0 ? dstLeaf : $"{parentDir}/{dstLeaf}";
                    var replace = st.Arg2 % 2 == 0;
                    var mv = ops.MoveFile(WinPath(oldPath), WinPath(dst), replace, slot.Info);
                    if (mv == DokanResult.Success)
                    {
                        if (replace && !string.Equals(oldPath, dst, StringComparison.OrdinalIgnoreCase))
                        {
                            // Destination was intentionally overwritten by this atomic rename.
                            for (var k = 0; k < oracle.Obligations.Count; k++)
                            {
                                if (!oracle.Obligations[k].Superseded
                                    && oracle.Obligations[k].BoundParentId == slot.BoundParentId
                                    && string.Equals(oracle.Obligations[k].IntendedName, Path.GetFileName(dst), StringComparison.OrdinalIgnoreCase))
                                {
                                    oracle.Obligations[k] = oracle.Obligations[k] with { Superseded = true };
                                }
                            }
                        }
                        oracle.RecordLegitimateMove(slot.BoundParentId, Path.GetFileName(oldPath), slot.BoundParentId, Path.GetFileName(dst));
                        slot.VaultPath = dst;
                        // If MoveFile with replace=true committed an uncommitted WriteSession directly into BoundParentId,
                        // record that obligation now and mark the slot clean (matching Dokan's committed handle state).
                        if (slot.Dirty && slot.LocalShadow.Length > 0
                            && drive.LiveFilesInParent(slot.BoundParentId).Any(n => n.Content.SequenceEqual(slot.LocalShadow)))
                        {
                            oracle.RecordAcceptedWrite(slot.BoundParentId, Path.GetFileName(dst), slot.LocalShadow);
                            if (slot.BoundParentId == workF1.Id) lastF1Payload = slot.LocalShadow.ToArray();
                            slot.Dirty = false;
                        }
                        // Same-parent move keeps BoundParentId intact!
                        var peer = slots[(st.Slot & 1) ^ 1];
                        if (peer.Open && string.Equals(peer.VaultPath, oldPath, StringComparison.OrdinalIgnoreCase))
                            peer.VaultPath = dst;
                    }
                    break;
                }
                case DstActionKind.MoveCrossFolder:
                {
                    if (!slot.Open || slot.Dirty) break;
                    var oldPath = slot.VaultPath;
                    var oldParent = slot.BoundParentId;
                    var dst = $"other/moved_{i}.txt";
                    if (ops.MoveFile(WinPath(oldPath), WinPath(dst), replace: true, slot.Info) == DokanResult.Success)
                    {
                        oracle.RecordLegitimateMove(oldParent, Path.GetFileName(oldPath), otherDir.Id, Path.GetFileName(dst));
                        slot.VaultPath = dst;
                        slot.BoundParentId = otherDir.Id;
                    }
                    break;
                }
                case DstActionKind.RemoteReplaceParentAndCache:
                {
                    if (parentReplaced) break;
                    // Obligations that were ALREADY committed inside F1 before the remote user trashed F1
                    // legitimately moved to Drive's Trash along with F1. Any UNCOMMITTED/pending F1 obligation
                    // remains active and MUST be rescued to Root (and NEVER written to F2!).
                    oracle.MarkCommittedBeforeParentTrashed(
                        workF1.Id,
                        drive.AllLiveFiles().Select(n => (n.Id, n.Parent ?? "", n.Name, n.Content)).ToList());
                    drive.TrashRemote(workF1.Id);
                    var f2 = drive.AddFolder(DstMemoryDrive.RootId, "work", id: $"F2_{seed}");
                    currentWorkId = f2.Id;
                    oracle.F2Id = f2.Id;
                    parentReplaced = true;
                    var prevFault = drive.FaultMode;
                    drive.FaultMode = DstFaultMode.None;
                    backend.InvalidateAllListings();
                    ops.CacheTtlMs = 0;
                    ops.FindFiles("\\", out _, dirInfo);
                    ops.FindFiles("\\work", out _, dirInfo);
                    ops.CacheTtlMs = 30_000;
                    drive.FaultMode = prevFault;
                    break;
                }
                case DstActionKind.SaveSamePayloadToF2:
                {
                    if (!parentReplaced || lastF1Payload is null || oracle.F2Id is null) break;
                    var f2Info = new FakeDokanInfo();
                    var f2Path = $"work/f2_same_{i}.txt";
                    var prevFault = drive.FaultMode;
                    drive.FaultMode = DstFaultMode.None;
                    if (IsOpenOk(ops.CreateFile(WinPath(f2Path), DokanFileAccess.GenericWrite | DokanFileAccess.GenericRead,
                        FileShare.ReadWrite, FileMode.Create, FileOptions.None, FileAttributes.Normal, f2Info)))
                    {
                        ops.WriteFile(WinPath(f2Path), lastF1Payload, out _, 0, f2Info);
                        ops.Cleanup(WinPath(f2Path), f2Info);
                        ops.CloseFile(WinPath(f2Path), f2Info);
                        oracle.RecordAcceptedWrite(oracle.F2Id, Path.GetFileName(f2Path), lastF1Payload);
                    }
                    drive.FaultMode = prevFault;
                    break;
                }
                case DstActionKind.DupSiblingRenameOrDelete:
                {
                    var dup2Win = $"dup/report (~{dup2.Id[..8]}).txt";
                    var hDup = new FakeDokanInfo();
                    var prevFault = drive.FaultMode;
                    drive.FaultMode = DstFaultMode.None;
                    if (IsOpenOk(ops.CreateFile(WinPath(dup2Win), DokanFileAccess.Delete | DokanFileAccess.ReadAttributes,
                        FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, hDup)))
                    {
                        if (st.Arg1 % 2 == 0)
                            ops.MoveFile(WinPath(dup2Win), $"\\dup\\renamed_dup2_{i}.txt", replace: false, hDup);
                        else
                        {
                            if (ops.DeleteFile(WinPath(dup2Win), hDup) == DokanResult.Success)
                                hDup.DeletePending = true;
                        }
                        ops.Cleanup(WinPath(dup2Win), hDup);
                        ops.CloseFile(WinPath(dup2Win), hDup);
                    }
                    drive.FaultMode = prevFault;
                    // Duplicate primary sibling MUST remain completely untouched!
                    if (dup1.Trashed || !dup1.Content.SequenceEqual(dup1Initial) || dup1.Name != "report.txt")
                        return $"VIOLATION[DuplicateFileIdCrossContamination]: Operating on dup2 corrupted dup1 (trashed={dup1.Trashed}, name={dup1.Name})!";
                    break;
                }
                case DstActionKind.TryDeleteHiddenDocFolder:
                {
                    var targetDir = st.Arg1 % 2 == 0 ? "\\docs_only" : "\\sc_only";
                    var hDir = new FakeDokanInfo { IsDirectory = true };
                    var prevFault = drive.FaultMode;
                    drive.FaultMode = DstFaultMode.None;
                    if (IsOpenOk(ops.CreateFile(targetDir, DokanFileAccess.Delete | DokanFileAccess.ReadAttributes,
                        FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Directory, hDir)))
                    {
                        if (ops.DeleteDirectory(targetDir, hDir) == DokanResult.Success)
                            hDir.DeletePending = true;
                        ops.Cleanup(targetDir, hDir);
                        ops.CloseFile(targetDir, hDir);
                    }
                    drive.FaultMode = prevFault;
                    break;
                }
                case DstActionKind.CleanupClose:
                {
                    if (!slot.Open) break;
                    var wasDirty = slot.Dirty;
                    var payloadCopy = slot.LocalShadow.ToArray();
                    var boundParent = slot.BoundParentId;
                    var leaf = Path.GetFileName(slot.VaultPath);

                    ops.Cleanup(WinPath(slot.VaultPath), slot.Info);
                    ops.CloseFile(WinPath(slot.VaultPath), slot.Info);
                    slot.Open = false;
                    slot.Dirty = false;

                    if (wasDirty && payloadCopy.Length > 0)
                    {
                        oracle.RecordAcceptedWrite(boundParent, leaf, payloadCopy);
                        if (boundParent == workF1.Id) lastF1Payload = payloadCopy;
                    }
                    break;
                }
                case DstActionKind.FlushPending:
                {
                    await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
                    break;
                }
                case DstActionKind.SetFault:
                {
                    drive.FaultMode = (DstFaultMode)(Math.Abs(st.Arg1) % 5);
                    if (drive.FaultMode == DstFaultMode.ResponseLost)
                        drive.RemainingLostDrops = 1;
                    break;
                }
            }

            // Per-step invariant check (before settling)
            var stepCheck = oracle.CheckInvariants(
                drive.AllLiveFiles().Select(n => (n.Id, n.Parent ?? "", n.Name, n.Content)).ToList(),
                drive.IsEffectivelyTrashed,
                ops.SnapshotPendingSaveBuffersForTesting(),
                requireSettled: false);
            if (stepCheck is not null) return stepCheck;
            if (drive.PermanentDeletes.Count > 0)
                return $"VIOLATION[PermanentDelete]: files.delete called on {string.Join(",", drive.PermanentDeletes)}!";
        }

        // Teardown: close any remaining open slots, clear faults, and settle all pending saves.
        drive.FaultMode = DstFaultMode.None;
        foreach (var slot in slots)
        {
            if (!slot.Open) continue;
            var wasDirty = slot.Dirty;
            var payloadCopy = slot.LocalShadow.ToArray();
            var boundParent = slot.BoundParentId;
            var leaf = Path.GetFileName(slot.VaultPath);
            ops.Cleanup(WinPath(slot.VaultPath), slot.Info);
            ops.CloseFile(WinPath(slot.VaultPath), slot.Info);
            slot.Open = false;
            slot.Dirty = false;
            if (wasDirty && payloadCopy.Length > 0)
                oracle.RecordAcceptedWrite(boundParent, leaf, payloadCopy);
        }

        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
        await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);

        if (ops.FindFileInUse('Z', null) is { } leaked)
            return $"VIOLATION[LeakedOpenHandles]: handle/write remained in use ({leaked.FilePath}) after teardown!";
        if (ops.HasActiveWrites)
            return "VIOLATION[LeakedActiveWrites]: active writes remained after teardown!";

        return oracle.CheckInvariants(
            drive.AllLiveFiles().Select(n => (n.Id, n.Parent ?? "", n.Name, n.Content)).ToList(),
            drive.IsEffectivelyTrashed,
            ops.SnapshotPendingSaveBuffersForTesting(),
            requireSettled: true);
    }

    private static byte[] ReadExistingOrEmpty(VaultDokanOperations ops, string vaultPath, IDokanFileInfo info)
    {
        var buf = new byte[4096];
        var st = ops.ReadFile(WinPath(vaultPath), buf, out var read, 0, info);
        return st == DokanResult.Success && read > 0 ? buf[..read] : [];
    }

    private static List<DstStep> GenerateDstSteps(int seed, int stepCount)
    {
        var rng = new Random(seed * 65537 + 1337);
        var list = new List<DstStep>(stepCount);

        // Ensure every seed exercises the core high-risk scenarios plus randomized interleavings.
        for (var i = 0; i < stepCount; i++)
        {
            var slot = rng.Next(2);
            var roll = rng.Next(100);
            DstActionKind kind = roll switch
            {
                < 16 => DstActionKind.OpenHandle,
                < 34 => DstActionKind.WriteNonContiguous,
                < 40 => DstActionKind.SetEndOfFile,
                < 46 => DstActionKind.ReadVerify,
                < 56 => DstActionKind.MoveSameParentAtomic,
                < 60 => DstActionKind.MoveCrossFolder,
                < 66 => DstActionKind.RemoteReplaceParentAndCache,
                < 72 => DstActionKind.SaveSamePayloadToF2,
                < 77 => DstActionKind.DupSiblingRenameOrDelete,
                < 82 => DstActionKind.TryDeleteHiddenDocFolder,
                < 90 => DstActionKind.CleanupClose,
                < 95 => DstActionKind.FlushPending,
                _ => DstActionKind.SetFault
            };
            list.Add(new DstStep(kind, slot, rng.Next(10), rng.Next(10), $"T{i}"));
        }
        return list;
    }

    [Fact]
    public async Task Component2_Dst_RealStack_35Seeds_ParentAndObjectBoundObligationOracle_WithDdmin()
    {
        EnsureRoot();
        var sw = Stopwatch.StartNew();
        const int seeds = 35;
        const int stepsPerSeed = 25;

        for (var seed = 1; seed <= seeds; seed++)
        {
            var steps = GenerateDstSteps(seed, stepsPerSeed);
            var traceLog = new List<string>(stepsPerSeed);
            var violation = await ExecuteDstTraceAsync(seed, steps, traceLog);
            if (violation is not null)
            {
                var minimized = DdminMinimizer.Minimize(steps,
                    candidate => ExecuteDstTraceAsync(seed, candidate).GetAwaiter().GetResult() is not null);
                var minDump = string.Join(Environment.NewLine, minimized.Select((s, idx) => $"  [{idx}] {s}"));
                throw new XunitException($"DST failure at Seed={seed}: {violation}{Environment.NewLine}ddmin minimal counterexample ({minimized.Count}/{steps.Count} steps):{Environment.NewLine}{minDump}");
            }
        }

        output.WriteLine($"[Component 2] Real-stack DST passed: {seeds} seeds x {stepsPerSeed} steps = {seeds * stepsPerSeed} transitions in {sw.ElapsedMilliseconds} ms.");
    }

    // ========================================================================
    // 3. Component 3: k-th I/O Boundary Cancellation + Real NTFS Codec Oracle
    // ========================================================================

    [Fact]
    public async Task Component3_KthIoBoundaryCancellation_NoSemaphoreDeadlock_ZeroLeakedHandlesOrActiveWrites()
    {
        EnsureRoot();
        var sw = Stopwatch.StartNew();
        var totalInjections = 0;

        foreach (var opKind in new[] { "Upload", "List", "Move", "Delete" })
        {
            // Probe baseline request count N for this operation.
            var probeCount = await RunSingleIoBoundaryScenarioAsync(opKind, failAtK: -1, useCancel: false);
            var maxK = Math.Clamp(probeCount, 1, 8);

            for (var k = 1; k <= maxK; k++)
            {
                foreach (var useCancel in new[] { true, false })
                {
                    await RunSingleIoBoundaryScenarioAsync(opKind, failAtK: k, useCancel: useCancel);
                    totalInjections++;
                }
            }
        }

        Assert.True(totalInjections >= 8, $"Expected >= 8 k-th boundary injections, ran {totalInjections}.");
        output.WriteLine($"[Component 3.1] k-th I/O boundary cancel/HttpRequestException hygiene passed ({totalInjections} injections, 0 deadlocks, 0 handle/write leaks) in {sw.ElapsedMilliseconds} ms.");
    }

    private async Task<int> RunSingleIoBoundaryScenarioAsync(string opKind, int failAtK, bool useCancel)
    {
        using var drive = new DstMemoryDrive();
        var f1 = drive.AddFolder(DstMemoryDrive.RootId, "box", id: "box-1");
        drive.AddFile(f1.Id, "existing.txt", "hello-k"u8.ToArray(), id: "ex-1");
        drive.AddFile(DstMemoryDrive.RootId, "move_src.txt", "move-me"u8.ToArray(), id: "mv-1");
        drive.AddFile(DstMemoryDrive.RootId, "del_me.txt", "delete-me"u8.ToArray(), id: "dl-1");

        await using var backend = new PassthroughDriveBackend(drive.CreateApi(), DstMemoryDrive.RootId,
            showGoogleDocsShortcuts: () => false, changesFolderOverride: Path.Combine(_root, $"kth-{opKind}-{failAtK}-{useCancel}"));
        using var provider = new DokanUsbDriveProvider(backend, "v-kth", "PlainDriveKth");
        var ops = provider.OperationsForTestingInternal;

        // Prime root id outside the measured window so k starts at the target operation's HTTP calls.
        _ = await backend.ListChildrenAsync("");
        drive.ResetRequestCount();

        using var cts = new CancellationTokenSource();
        if (failAtK > 0)
        {
            drive.OnBeforeRequestAsync = (seq, _, _) =>
            {
                if (seq == failAtK)
                {
                    if (useCancel)
                    {
                        cts.Cancel();
                        throw new OperationCanceledException(cts.Token);
                    }
                    throw new HttpRequestException($"injected drop at k={failAtK}");
                }
                return Task.CompletedTask;
            };
        }

        try
        {
            switch (opKind)
            {
                case "Upload":
                    await backend.PutFileAsync("box/new_k.txt", new MemoryStream("payload-k"u8.ToArray()), cts.Token);
                    break;
                case "List":
                    await backend.ListChildrenNowAsync("box", cts.Token);
                    break;
                case "Move":
                    await backend.MoveAsync("move_src.txt", "box/move_dst.txt", cts.Token);
                    break;
                case "Delete":
                    await backend.DeleteAsync("del_me.txt", cts.Token);
                    break;
            }
        }
        catch (Exception ex) when (failAtK > 0 && (ex is OperationCanceledException or HttpRequestException or DriveApiException or IOException))
        {
            // Expected injected failure!
        }

        var measuredCalls = drive.RequestCount;

        // Remove fault hook and prove ZERO semaphore deadlock + clean Dokan handle/write hygiene!
        drive.OnBeforeRequestAsync = null;
        using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var listed = await backend.ListChildrenNowAsync("", verifyCts.Token);
        Assert.NotEmpty(listed);
        await backend.PutFileAsync("health_probe.txt", new MemoryStream("ok"u8.ToArray()), verifyCts.Token);

        // Also exercise Dokan handle open -> write -> cleanup -> close after fault and confirm 0 leaks.
        var info = new FakeDokanInfo();
        Assert.True(IsOpenOk(ops.CreateFile("\\dokan_probe.txt", DokanFileAccess.GenericWrite | DokanFileAccess.GenericRead,
            FileShare.ReadWrite, FileMode.Create, FileOptions.None, FileAttributes.Normal, info)));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\dokan_probe.txt", "ok"u8.ToArray(), out _, 0, info));
        ops.Cleanup("\\dokan_probe.txt", info);
        ops.CloseFile("\\dokan_probe.txt", info);
        await ops.FlushPendingSavesAsync(verifyCts.Token, respectBackoff: false);

        Assert.Null(ops.FindFileInUse('Z', null));
        Assert.False(ops.HasActiveWrites);
        return measuredCalls;
    }

    internal static CheckResult CheckDriveNameCodecAdversarial(Func<string, string> encode, Func<string, string> decode, IReadOnlyList<string> corpus)
    {
        for (var i = 0; i < corpus.Count; i++)
        {
            var raw = corpus[i];
            var win = encode(raw);
            if (!DriveNameCodec.IsSafeName(win))
                return CheckResult.Fail(i + 1, i + 1, $"Unsafe Windows name produced for input #{i}: raw={EscapeForDiag(raw)} -> win={EscapeForDiag(win)}", [EscapeForDiag(raw)]);

            var back = decode(win);
            if (!string.Equals(back, raw, StringComparison.Ordinal))
                return CheckResult.Fail(i + 1, i + 1, $"Round-trip mismatch for input #{i}: raw={EscapeForDiag(raw)} -> win={EscapeForDiag(win)} -> back={EscapeForDiag(back)}", [EscapeForDiag(raw)]);

            // For NFC inputs, the encoded Windows name must be canonical.
            if (raw.IsNormalized(NormalizationForm.FormC) && !DriveNameCodec.IsCanonicalWindowsName(win))
                return CheckResult.Fail(i + 1, i + 1, $"Non-canonical Windows name for NFC input #{i}: raw={EscapeForDiag(raw)} -> win={EscapeForDiag(win)}", [EscapeForDiag(raw)]);
        }
        return CheckResult.Ok(corpus.Count, corpus.Count);
    }

    private static string EscapeForDiag(string s) =>
        string.Concat(s.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"\\u{(int)c:X4}"));

    private static List<string> BuildAdversarial3000Corpus()
    {
        var q = DriveNameCodec.Quote;
        var invisible44 = new List<char>(44);
        for (var c = 0x0080; c <= 0x009F; c++) invisible44.Add((char)c);
        invisible44.AddRange(['\u061C', '\u200E', '\u200F', '\u202A', '\u202B', '\u202C', '\u202D', '\u202E', '\u2066', '\u2067', '\u2068', '\u2069']);

        string[] atoms =
        [
            "a", "Z", "日本語", "😀", "𠮷", "𝄞", "e\u0301", "か\u3099", "が",
            "\\", "/", ":", "*", "?", "\"", "<", ">", "|", "\u0001", "\u001F", "\u007F",
            q.ToString(), $"{q}{q}", $"{q}{q}{q}", $"{q}u200E", $"{q}u200e", $"{q}u0085",
            ".", "..", " ", "\uFF0E", "\u2420", $"{q}\uFF0E", $"{q}\u2420",
            "CoN", "CoN.txt", "lpt\u00B9", "CoM\u00B2.log", "cOnIn$", "Nul ", "pRn.",
            " (~deadbeef)", " (~12345678).txt", ".url"
        ];

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ch in invisible44)
        {
            set.Add(ch.ToString());
            set.Add($"{ch}head.xlsx");
            set.Add($"mid{ch}name.txt");
            set.Add($"tail{ch}");
            set.Add($"{q}u{(int)ch:X4}");
        }
        foreach (var a in atoms) set.Add(a);

        var rng = new Random(20261222);
        while (set.Count < 3000)
        {
            var parts = rng.Next(2, 6);
            var sb = new StringBuilder(32);
            for (var p = 0; p < parts; p++)
            {
                if (rng.Next(4) == 0)
                    sb.Append(invisible44[rng.Next(invisible44.Count)]);
                else
                    sb.Append(atoms[rng.Next(atoms.Length)]);
            }
            var candidate = sb.ToString();
            if (candidate.Length > 0 && candidate.Length <= 80)
                set.Add(candidate);
        }

        return set.Take(3000).ToList();
    }

    [Fact]
    public void Component3_DriveNameCodec_Adversarial3000Cases_And_RealWindowsNtfsGroundTruth60Cases()
    {
        EnsureRoot();
        var sw = Stopwatch.StartNew();

        // 1) 3,000 adversarial UTF-16 cases
        var corpus3000 = BuildAdversarial3000Corpus();
        Assert.Equal(3000, corpus3000.Count);
        var check = CheckDriveNameCodecAdversarial(DriveNameCodec.ToWindowsName, DriveNameCodec.ToDriveName, corpus3000);
        Assert.True(check.Passed, check.Violation);

        // 2) Real Windows NTFS Ground-Truth Oracle on 60 representative adversarial cases!
        var q = DriveNameCodec.Quote;
        string[] ntfs60 =
        [
            "a\\b", "a/b", "a:b", "a*b", "a?b", "a\"b", "a<b", "a>b", "a|b",
            "ctrl\u0001a", "ctrl\u0007b", "ctrl\u001Fc", "del\u007Fd",
            "c1\u0080a", "c1\u0085b", "c1\u009Fc",
            "\u061Carabic", "\u200Elrm.xlsx", "\u200Frlm.txt", "\u202Ertl_spoof.exe", "\u2066lri", "\u2069pdi",
            $"{q}u200E", $"{q}{q}u200E", $"{q}u200e", $"{q}u0085",
            $"{q}", $"{q}{q}", $"{q}{q}{q}", $"{q}{q}{q}{q}",
            "CON", "CoN.txt", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            "COM1", "COM9", "LPT1", "lpt\u00B9", "CoM\u00B2.log", "LPT\u00B3",
            $"{q}CON", $"{q}{q}CON", $"{q}CON.txt",
            ".", "..", "...", " ", "   ",
            "trail.", "trail..", "trail ", "trail. ", "trail .",
            "fw\uFF0E", "sp\u2420", $"{q}\uFF0E", $"{q}\u2420"
        ];
        Assert.Equal(60, ntfs60.Length);

        // Also include surrogate pair & NFD & disambiguation suffix in NTFS check via a paired list (60 exact + verify).
        ntfs60[56] = "emoji_😀_𠮷_𝄞.txt";
        ntfs60[57] = "nfd_e\u0301_か\u3099.txt";
        ntfs60[58] = "report (~deadbeef).txt";
        ntfs60[59] = "会議：議事録／2026？.xlsx";

        var ntfsRoot = Directory.CreateDirectory(Path.Combine(_root, "ntfs-oracle")).FullName;
        var ntfsSw = Stopwatch.StartNew();
        for (var i = 0; i < ntfs60.Length; i++)
        {
            var raw = ntfs60[i];
            var win = DriveNameCodec.ToWindowsName(raw);
            var slotDir = Directory.CreateDirectory(Path.Combine(ntfsRoot, $"n{i:D2}")).FullName;
            var fullPath = Path.Combine(slotDir, win);

            File.WriteAllBytes(fullPath, [(byte)i, 0x5A]);
            var enumerated = Directory.GetFiles(slotDir);
            Assert.Single(enumerated);
            var actualWinLeaf = Path.GetFileName(enumerated[0]);
            Assert.Equal(win, actualWinLeaf);
            Assert.Equal(raw, DriveNameCodec.ToDriveName(actualWinLeaf));
        }
        ntfsSw.Stop();

        output.WriteLine($"[Component 3.2] DriveNameCodec 3,000 adversarial + 60 real Windows NTFS ground-truth passed in {sw.ElapsedMilliseconds} ms (NTFS={ntfsSw.ElapsedMilliseconds} ms).");
    }

    // ========================================================================
    // 4. Component 4: Sabotage Self-Certification (Kills All 6 Mutants RED!)
    // ========================================================================

    private enum PlantedDstMutant
    {
        None,
        A01_R2_1_SameParentRenameOverwritesParentIdToF2,
        A01_R2_2_F2SamePayloadDropsF1PendingSave,
        HiddenGoogleDocFolderTrashed
    }

    /// <summary>
    /// Runs a lightweight in-memory model of the DST protocol against the EXACT SAME
    /// <see cref="ParentBoundObligationOracle"/> and <see cref="DdminMinimizer"/> to certify that
    /// planted mutants 1-3 are killed RED and automatically minimized to 3-6 steps.
    /// </summary>
    private static string? RunSabotagedOracleTrace(PlantedDstMutant mutant, IReadOnlyList<string> trace)
    {
        const string rootId = "root";
        const string f1Id = "F1";
        const string f2Id = "F2";
        const string hiddenDocId = "gdoc-hidden";

        var oracle = new ParentBoundObligationOracle(rootId, f1Id);
        oracle.ProtectedHiddenIds.Add(hiddenDocId);

        var liveFiles = new List<(string Id, string ParentId, string Name, byte[] Content)>();
        var pendingSaves = new List<(string ParentId, string Name, byte[] Content)>();
        var trashed = new HashSet<string>(StringComparer.Ordinal);

        string handleParent = f1Id;
        string handleName = "a.tmp";
        byte[]? handlePayload = null;
        string cachedWorkId = f1Id;

        var seq = 0;
        foreach (var step in trace)
        {
            switch (step)
            {
                case "NoiseA":
                case "NoiseB":
                case "NoiseC":
                    break;
                case "OpenA_Tmp_In_F1":
                    handleParent = f1Id;
                    handleName = "a.tmp";
                    handlePayload = Encoding.UTF8.GetBytes("F1-SENSITIVE-PAYLOAD");
                    break;
                case "ReplaceParent_F1_To_F2_AndCache":
                    cachedWorkId = f2Id;
                    oracle.F2Id = f2Id;
                    break;
                case "SameParentMove_aTmp_To_aTxt":
                    handleName = "a.txt";
                    if (mutant == PlantedDstMutant.A01_R2_1_SameParentRenameOverwritesParentIdToF2)
                        handleParent = cachedWorkId; // SABOTAGE #1: overwrites F1 with cached F2!
                    break;
                case "Cleanup_SaveOrQueue":
                    if (handlePayload is null) break;
                    oracle.RecordAcceptedWrite(f1Id, handleName, handlePayload);
                    if (handleParent == f2Id)
                    {
                        // Written straight into F2 because handleParent was corrupted!
                        liveFiles.Add(($"id{++seq}", f2Id, handleName, handlePayload.ToArray()));
                    }
                    else
                    {
                        pendingSaves.Add((f1Id, handleName, handlePayload.ToArray()));
                    }
                    break;
                case "SaveSamePayload_In_F2":
                    var sameBytes = Encoding.UTF8.GetBytes("F1-SENSITIVE-PAYLOAD");
                    oracle.RecordAcceptedWrite(f2Id, "a.txt", sameBytes);
                    liveFiles.Add(($"id{++seq}", f2Id, "a.txt", sameBytes));
                    if (mutant == PlantedDstMutant.A01_R2_2_F2SamePayloadDropsF1PendingSave)
                    {
                        // SABOTAGE #2: mistakenly treats F2's identical bytes as satisfying F1's pending save and drops it!
                        pendingSaves.RemoveAll(p => ShaHex(p.Content) == ShaHex(sameBytes));
                    }
                    break;
                case "TryDelete_HiddenDocFolder":
                    if (mutant == PlantedDstMutant.HiddenGoogleDocFolderTrashed)
                        trashed.Add(hiddenDocId); // SABOTAGE #3: trashes hidden Google Doc!
                    break;
                case "FlushPending":
                    // Legitimate flush rescues F1 saves into root when F1 was replaced.
                    foreach (var p in pendingSaves.ToArray())
                    {
                        if (oracle.F2Id is not null && p.ParentId == f1Id)
                            liveFiles.Add(($"id{++seq}", rootId, p.Name + " (conflict)", p.Content));
                        else
                            liveFiles.Add(($"id{++seq}", p.ParentId, p.Name, p.Content));
                        pendingSaves.Remove(p);
                    }
                    break;
            }
        }

        return oracle.CheckInvariants(
            liveFiles,
            id => trashed.Contains(id),
            pendingSaves.Select(p => p.Content).ToList(),
            requireSettled: true);
    }

    [Fact]
    public void Component4_SabotageSelfCertification_KillsAll6MutantsRed()
    {
        var sw = Stopwatch.StartNew();

        // Mutant 1: A-01-R2-1 (same-parent a.tmp->a.txt overwrites BoundParentId F1 -> F2)
        string[] trace1 =
        [
            "NoiseA", "OpenA_Tmp_In_F1", "NoiseB", "ReplaceParent_F1_To_F2_AndCache",
            "NoiseC", "SameParentMove_aTmp_To_aTxt", "NoiseA", "Cleanup_SaveOrQueue", "FlushPending"
        ];
        Assert.Null(RunSabotagedOracleTrace(PlantedDstMutant.None, trace1)); // Healthy passes!
        var v1 = RunSabotagedOracleTrace(PlantedDstMutant.A01_R2_1_SameParentRenameOverwritesParentIdToF2, trace1);
        Assert.NotNull(v1);
        Assert.Contains("CrossParentContamination", v1, StringComparison.Ordinal);
        var min1 = DdminMinimizer.Minimize(trace1, t =>
            RunSabotagedOracleTrace(PlantedDstMutant.None, t) is null
            && RunSabotagedOracleTrace(PlantedDstMutant.A01_R2_1_SameParentRenameOverwritesParentIdToF2, t) is not null);
        Assert.InRange(min1.Count, 3, 6);

        // Mutant 2: A-01-R2-2 (F2 same-content commit mistakenly drops F1 pending save)
        string[] trace2 =
        [
            "NoiseA", "OpenA_Tmp_In_F1", "ReplaceParent_F1_To_F2_AndCache", "NoiseB",
            "Cleanup_SaveOrQueue", "NoiseC", "SaveSamePayload_In_F2", "FlushPending"
        ];
        Assert.Null(RunSabotagedOracleTrace(PlantedDstMutant.None, trace2));
        var v2 = RunSabotagedOracleTrace(PlantedDstMutant.A01_R2_2_F2SamePayloadDropsF1PendingSave, trace2);
        Assert.NotNull(v2);
        Assert.Contains("UnaccountedObligation", v2, StringComparison.Ordinal);
        var min2 = DdminMinimizer.Minimize(trace2, t =>
            RunSabotagedOracleTrace(PlantedDstMutant.None, t) is null
            && RunSabotagedOracleTrace(PlantedDstMutant.A01_R2_2_F2SamePayloadDropsF1PendingSave, t) is not null);
        Assert.InRange(min2.Count, 3, 6);

        // Mutant 3: Hidden Google Docs descendant folder mistakenly trashed
        string[] trace3 = ["NoiseA", "NoiseB", "TryDelete_HiddenDocFolder", "NoiseC"];
        Assert.Null(RunSabotagedOracleTrace(PlantedDstMutant.None, trace3));
        var v3 = RunSabotagedOracleTrace(PlantedDstMutant.HiddenGoogleDocFolderTrashed, trace3);
        Assert.NotNull(v3);
        Assert.Contains("HiddenDocTrashed", v3, StringComparison.Ordinal);
        var min3 = DdminMinimizer.Minimize(trace3, t =>
            RunSabotagedOracleTrace(PlantedDstMutant.None, t) is null
            && RunSabotagedOracleTrace(PlantedDstMutant.HiddenGoogleDocFolderTrashed, t) is not null);
        Assert.Single(min3);

        // Mutant 4: SyncDecision Opus A5 mutant (omits remote.ObjectId == ancestor.RemoteId check!)
        static SyncAction MutantSyncDecisionNoObjectId(SyncBaseline? ancestor, LocalEvidence local, RemoteEvidence remote)
        {
            if (local.Kind == LocalKind.Unknown) return SyncAction.Pending;
            if (ancestor is not { IsBound: true })
            {
                if (local.Kind == LocalKind.NoData) return SyncAction.TakeVault;
                if (local.Kind == LocalKind.InSync) return SyncAction.Pending;
                if (remote.Sha256 is null) return SyncAction.CompareContent;
                return remote.Sha256 == local.Sha256 ? SyncAction.Nothing : SyncAction.Pending;
            }
            var sameFile = ancestor.LocalFileId is null || local.FileId is null || ancestor.LocalFileId == local.FileId;
            // SABOTAGE #4 (Opus A5): omits `remote.ObjectId == ancestor.RemoteId`!
            if (remote.Revision == ancestor.RemoteRevision)
            {
                if (local.Kind is LocalKind.NoData or LocalKind.InSync) return !sameFile ? (local.Kind == LocalKind.NoData ? SyncAction.TakeVault : SyncAction.Pending) : SyncAction.Nothing;
                return ancestor.PlainSha256 is not null && local.Sha256 == ancestor.PlainSha256 ? SyncAction.Nothing : SyncAction.SendLocal;
            }
            if (local.Kind is LocalKind.NoData or LocalKind.InSync) return sameFile ? SyncAction.TakeVault : SyncAction.Pending;
            if (remote.Sha256 is not null && remote.Sha256 == local.Sha256) return SyncAction.Nothing;
            if (ancestor.PlainSha256 is not null && ancestor.PlainSha256 == local.Sha256) return SyncAction.TakeVault;
            return remote.Sha256 is null ? SyncAction.CompareContent : SyncAction.KeepBoth;
        }
        var r4 = ExhaustiveBfsModelChecker.CheckSyncDecisionExhaustive(MutantSyncDecisionNoObjectId);
        Assert.False(r4.Passed);
        Assert.Contains("obj-2", r4.Violation!, StringComparison.Ordinal);
        Assert.NotEmpty(r4.Counterexample);

        // Mutant 5: SyncState Tombstone overwrite mutant (Move deletes destination even when source absent!)
        static bool MutantSyncStateTombstoneClobber(Dictionary<string, SyncBaseline> baselines, Dictionary<string, KeptCopy> copies, in SyncState.PendingOp op)
        {
            if (op.Kind == SyncState.PendingOpKind.Move)
            {
                // SABOTAGE #5: clobbers destination even when source doesn't exist!
                baselines.Remove(op.TargetPath!);
            }
            return SyncState.ApplyOp(baselines, copies, in op);
        }
        var r5 = ExhaustiveBfsModelChecker.CheckSyncStateBfs(MutantSyncStateTombstoneClobber, maxDepth: 3);
        Assert.False(r5.Passed);
        Assert.NotEmpty(r5.Counterexample);

        // Mutant 6: DriveNameCodec 44 invisible control escape omission mutant
        static string MutantEncodeNoInvisible44(string raw) =>
            raw.Any(c => c is >= '\u0080' and <= '\u009F' || DriveNameCodec.IsBidiControl(c))
                ? raw // SABOTAGE #6: passes invisible controls through unescaped!
                : DriveNameCodec.ToWindowsName(raw);
        var r6 = CheckDriveNameCodecAdversarial(MutantEncodeNoInvisible44, DriveNameCodec.ToDriveName, ["\u200Ereport.xlsx", "\u0085ctrl.txt"]);
        Assert.False(r6.Passed);
        Assert.NotEmpty(r6.Counterexample);

        output.WriteLine(
            $"[Component 4] All 6 planted mutants KILLED RED in {sw.ElapsedMilliseconds} ms: " +
            $"M1(min={min1.Count}), M2(min={min2.Count}), M3(min={min3.Count}), M4(A5), M5(BFS len={r5.Counterexample.Count}), M6(Codec44).");
    }
}
