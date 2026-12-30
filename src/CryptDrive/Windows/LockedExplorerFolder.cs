namespace CryptDrive.Windows;

/// <summary>
/// What a vault's Explorer folder becomes while the vault is locked: its "(cloud icon) vault name" entry leaves Explorer's
/// navigation pane (its sync root is unregistered, <see cref="ShellSyncRootRegistration.Unregister"/>; the Store's package
/// alike, through StorageProviderSyncRootManager), and the cloud-only placeholders left in the folder (names of files and
/// folders whose data is not on this PC) are removed, so opening the folder while locked shows no list of the vault's
/// names. Anything with data on this PC (a file kept or opened here, a file made here and not sent yet, a link) is never
/// touched. Unlocking registers the folder again (<see cref="CloudFilesProvider.Start"/>), and the vault's names come back.
/// <para>
/// Only ever called with a vault's own Explorer folder, after its bridge has disconnected (CfDisconnectSyncRoot): a
/// deletion seen by a connected provider would delete the file from the vault too.
/// </para>
/// </summary>
public static class LockedExplorerFolder
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>What a tidy-up did: files and folders removed, entries kept (with data here, links, unreadable), and whether the folder itself went.</summary>
    public sealed record Result(int FilesRemoved, int FoldersRemoved, int Kept, bool FolderRemoved);

    /// <summary>For the tests: where the marks of folders hidden while locked are kept (this PC's own folder otherwise).</summary>
    internal static string? MarkFolderForTesting { get; set; }

    private static string MarkFolder => MarkFolderForTesting ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName, "explorer-locked");

    /// <summary>
    /// The vault was locked (or waits locked, as at start): its entry leaves Explorer's navigation pane at once and the
    /// cloud-only placeholders of its folder go. Errors are written to the log; nothing throws.
    /// </summary>
    /// <param name="vaultId">The vault's id: the note of the files kept in sync is protected for it (<see cref="RecordKeptInSync"/>).</param>
    /// <param name="baselineFile">Where the vault's sync state is kept (tests' override; else <see cref="SyncState.FileFor"/>).</param>
    public static Result? HideWhileLocked(string root, string name, string vaultId = "", string? baselineFile = null, CancellationToken stop = default)
    {
        if (stop.IsCancellationRequested) return null;
        root = Path.GetFullPath(root);
        try
        {
            if (ShellSyncRootRegistration.IsRegistered(root))
            {
                // Skip a duplicate full walk only if the provider's NoteKeptBeforeDisconnect just completed a full note within 10 s.
                var justNoted = NotedAt.TryGetValue(root, out var notedAt) && notedAt.Complete && DateTime.UtcNow - notedAt.At <= TimeSpan.FromSeconds(10) && HasKeptNote(root);
                if (!justNoted)
                {
                    RecordKeptInSync(root, name, vaultId: vaultId, reuseRecent: true,
                        baselines: SyncState.ReadOnce(baselineFile ?? SyncState.FileFor(root, vaultId), vaultId),
                        stop: stop, abortWalkOnStop: stop.CanBeCanceled);
                }
                if (stop.IsCancellationRequested) return null;
                // Mark before Unregister (P-02): a crash between the two still preserves "Always keep" pins at next unlock.
                Mark(root);
                ShellSyncRootRegistration.Unregister(root);
                Console.WriteLine($"{AppLog.Redacted(string.IsNullOrEmpty(vaultId) ? name : vaultId)}: disconnected; taken out of Explorer's navigation pane.");
            }
        }
        catch (Exception error) { Console.Error.WriteLine($"{AppLog.Redacted(string.IsNullOrEmpty(vaultId) ? name : vaultId)}: could not take the disconnected drive out of Explorer: {AppLog.Describe(error)}"); }
        // (Windows forgets the registration at once; a moment is allowed for it)
        for (var wait = 0; wait < 25 && !stop.IsCancellationRequested && ShellSyncRootRegistration.IsRegistered(root); wait++)
        {
            if (stop.CanBeCanceled)
            {
                if (stop.WaitHandle.WaitOne(200)) break;
            }
            else
            {
                Thread.Sleep(200);
            }
        }
        if (stop.IsCancellationRequested) return null;
        if (ShellSyncRootRegistration.IsRegistered(root))
        {
            Console.Error.WriteLine($"{AppLog.Redacted(string.IsNullOrEmpty(vaultId) ? name : vaultId)}: Explorer still has the folder registered; its placeholders were left as they are.");
            return null;
        }
        try
        {
            var result = RemoveCloudOnlyPlaceholders(root, stop: stop);
            if (stop.IsCancellationRequested) return null;
            if (result.FilesRemoved + result.FoldersRemoved > 0 || result.FolderRemoved)
                Console.WriteLine($"{AppLog.Redacted(string.IsNullOrEmpty(vaultId) ? name : vaultId)}: removed {result.FilesRemoved} cloud-only file(s) and {result.FoldersRemoved} folder(s) from {AppLog.Redacted(root)}" +
                                  (result.FolderRemoved ? " (and the empty folder itself)" : $"; {result.Kept} item(s) with data on this PC kept") + ".");
            return result;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"{AppLog.Redacted(string.IsNullOrEmpty(vaultId) ? name : vaultId)}: could not tidy {AppLog.Redacted(root)}: {AppLog.Describe(error)}");
            return null;
        }
    }

    /// <summary>
    /// Before the vault's folder is shown again (unlocked): the folder is made when it is not there (removed while locked),
    /// so the bridge goes on at once. False only when its drive is not there (a virtual disk not mounted yet) or the folder
    /// cannot be made.
    /// </summary>
    public static bool PrepareForUnlock(string root)
    {
        try
        {
            root = Path.GetFullPath(root);
            if (Path.GetPathRoot(root) is not { Length: > 0 } drive || !Directory.Exists(drive)) return false;
            Directory.CreateDirectory(root);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"Could not make the Explorer folder {AppLog.Redacted(root)}: {AppLog.Describe(error)}");
            return false;
        }
    }

    /// <summary>Whether the folder is marked as taken out of Explorer while its vault was locked (the mark is left as it is).</summary>
    public static bool HasHiddenMark(string root)
    {
        try { _ = File.GetAttributes(MarkPath(Path.GetFullPath(root))); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or ArgumentException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Whether the folder was taken out of Explorer when its vault was locked (the mark is removed: it is registered again
    /// now, or the folder is gone). The note of the files kept in sync goes too (it holds the names of the vault's files,
    /// protected: never left behind once nothing needs it) — unless <paramref name="keepKeptNote"/>: the folder is shown
    /// again (<see cref="CloudFilesProvider.Start"/>), and the note stays until every file it names is a placeholder again
    /// (<see cref="PruneKeptInSync"/>). Deleted at once, a lock (or CryptDrive quitting) before a large kept file was
    /// checked and made a placeholder again lost the only proof that it was the vault's: the next lock noted it no more,
    /// and the next unlock sent it as a conflict copy (a 712 MB video, live check 2026-12-05).
    /// </summary>
    public static bool TakeHiddenMark(string root, bool keepKeptNote = false)
    {
        var mark = MarkPath(Path.GetFullPath(root));
        if (!keepKeptNote) ForgetKeptInSync(root);
        try
        {
            _ = File.GetAttributes(mark);
            File.Delete(mark);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Removes the hidden mark (and the kept-in-sync note unless <paramref name="keepKeptNote"/>).
    /// Returns true when every targeted metadata file is deleted or confirmed absent; false when an I/O or permission error left a file behind.
    /// </summary>
    internal static bool TryTakeHiddenMark(string root, bool keepKeptNote = false)
    {
        var keptCleared = keepKeptNote || TryForgetKeptInSync(root);
        var mark = MarkPath(Path.GetFullPath(root));
        bool markCleared;
        try
        {
            _ = File.GetAttributes(mark);
            File.Delete(mark);
            markCleared = true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            markCleared = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not remove the hidden mark for {AppLog.Redacted(root)}: {AppLog.Describe(error)}");
            markCleared = IsConfirmedAbsent(mark);
        }
        return keptCleared && markCleared;
    }

    private static bool IsConfirmedAbsent(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void Mark(string root)
    {
        try
        {
            Directory.CreateDirectory(MarkFolder);
            File.WriteAllText(MarkPath(root), root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not note {AppLog.Redacted(root)} as hidden while disconnected: {AppLog.Describe(error)}"); }
    }

    private static string MarkPath(string root) => Path.Combine(MarkFolder, ShellSyncRootRegistration.SyncRootId(root).Replace('!', '_') + ".txt");

    private static string KeptInSyncPath(string root) => Path.Combine(MarkFolder, ShellSyncRootRegistration.SyncRootId(Path.GetFullPath(root)).Replace('!', '_') + ".in-sync.txt");

    /// <summary>
    /// One change of a folder's note at a time (read, then written again): the lock's <see cref="RecordKeptInSync"/>, the
    /// provider's <see cref="PruneKeptInSync"/> and its removal (<see cref="ForgetKeptInSync"/>). One gate per folder (Wave 3,
    /// Fable N-2): a vault whose kept files were being read no longer held up every other vault's unlock and tidy-up.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> NoteGates = new(StringComparer.OrdinalIgnoreCase);

    private static object NoteGate(string root) => NoteGates.GetOrAdd(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), _ => new object());

    /// <summary>A file kept on this PC that was in the vault when the vault was locked: its size and time then.</summary>
    public readonly record struct KeptFile(long Length, long WrittenTicks, string? Sha256 = null);

    /// <summary>A note's line for one file: "h:SHA-256&lt;TAB&gt;" when its bytes are known, then its size, time and path.</summary>
    private static string Line(string relative, KeptFile file) =>
        $"{(file.Sha256 is { } known ? "h:" + known + "\t" : "")}{file.Length}\t{file.WrittenTicks}\t{relative}";

    /// <summary>Whether a note of the files kept in sync is there for the folder (readable or not).</summary>
    public static bool HasKeptNote(string root)
    {
        try { return File.Exists(KeptInSyncPath(root)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>Removes the note of the files kept in sync. Returns true when deleted or confirmed absent; false if an existing note could not be deleted.</summary>
    internal static bool TryForgetKeptInSync(string root)
    {
        lock (NoteGate(root))
        {
            var path = KeptInSyncPath(root);
            try
            {
                _ = File.GetAttributes(path);
                File.Delete(path);
                return true;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not remove the note of the files kept in {AppLog.Redacted(root)}: {AppLog.Describe(error)}");
                return IsConfirmedAbsent(path);
            }
        }
    }

    /// <summary>Removes the note of the files kept in sync (the folder is no longer the vault's, or nothing of it is needed).</summary>
    public static void ForgetKeptInSync(string root) => _ = TryForgetKeptInSync(root);

    /// <summary>
    /// While the vault's folder is shown again: the note keeps only the files it names that are still plain files as they
    /// were noted (their size and time), not made placeholders again yet; it goes once none is left. A file made a
    /// placeholder, changed, or gone is no longer the note's. Nothing is written once <paramref name="stop"/> is set: the
    /// provider is disconnecting, and the lock's own note (<see cref="RecordKeptInSync"/>) comes after. True while files are
    /// left in it. <paramref name="attributesOf"/> is for the tests (placeholders cannot be made without a registered sync root).
    /// </summary>
    internal static bool PruneKeptInSync(string root, string vaultId = "", CancellationToken stop = default, Func<FileInfo, FileAttributes>? attributesOf = null)
    {
        attributesOf ??= info => info.Attributes;
        root = Path.GetFullPath(root);
        lock (NoteGate(root))
        {
            if (stop.IsCancellationRequested || !HasKeptNote(root)) return false;
            // (a note that could not be read now is not "empty": it stays as it is, and is pruned at a later look, Fable L-1)
            if (!TryReadKept(root, vaultId, out var kept)) return true;
            var left = new List<string>();
            foreach (var (relative, file) in kept)
            {
                var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    // (gone only when Windows says so: a file that cannot be looked at now keeps its line, Sol P2-1)
                    if (IsGone(path)) continue;
                    var info = new FileInfo(path);
                    if (info.LinkTarget is null && (attributesOf(info) & FileAttributes.ReparsePoint) == 0 && WasKeptInSync(kept, root, info))
                        left.Add(Line(relative, file));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { left.Add(Line(relative, file)); }
            }
            // (the provider began to disconnect meanwhile: the lock's own note comes next, and nothing is written over it)
            if (stop.IsCancellationRequested) return true;
            try
            {
                if (left.Count == 0) File.Delete(KeptInSyncPath(root));
                else if (left.Count < kept.Count) WriteNote(KeptInSyncPath(root), left, vaultId);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                // (the note is still there: pruned again with the next look, never left for good, Sol P2-1)
                Console.Error.WriteLine($"Could not update the note of the files kept in a vault's folder: {AppLog.Describe(error)}");
                return true;
            }
            return left.Count > 0;
        }

        static bool IsGone(string path)
        {
            try
            {
                File.GetAttributes(path);
                return false;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
        }
    }

    /// <summary>
    /// What the note of the files kept in sync is protected with: Windows' data protection for this user (DPAPI), bound to
    /// the vault (its id as the entropy). The note holds the names of the vault's files, and it stays while the vault is
    /// locked: it is never on disk in plain text (run-5-sol, run-5-neon §7.1). A note read with another vault's id (or
    /// none, where it was written with one) gives nothing, which only ever keeps more files (they count as not sent).
    /// </summary>
    private static byte[] KeptEntropy(string vaultId) => System.Text.Encoding.UTF8.GetBytes(AppBrand.Name + ".KeptInSync:" + vaultId);

    /// <summary>
    /// Writes the note, protected (<see cref="KeptEntropy"/>), atomically (Fable L-1, Sol P2-1): a new file in the same
    /// folder, flushed, swapped in (<see cref="DurableFile"/>), so a crash or a full disk never leaves half a note in place of
    /// the one there. The plain text is cleared from memory after.
    /// </summary>
    private static void WriteNote(string path, IEnumerable<string> lines, string vaultId)
    {
        var plain = System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lines));
        try { DurableFile.Write(path, plain, KeptEntropy(vaultId)); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>
    /// When this process last wrote each folder's note itself, after reading every file it names (by the folder's full
    /// path): a lock's note taken right after the provider's own (<see cref="CloudFilesProvider"/> notes the kept files just
    /// before it disconnects, H-1) does not read the same files a second time.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, bool Complete)> NotedAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a note this process wrote counts as just written (<see cref="NotedAt"/>).</summary>
    private static readonly TimeSpan RecentNote = TimeSpan.FromMinutes(2);

    /// <summary>What a note of the files kept in sync did (for the log and the tests).</summary>
    /// <param name="Noted">Lines written.</param>
    /// <param name="Read">Files whose bytes were read and hashed now.</param>
    /// <param name="Known">Files whose SHA-256 was known (their sync baseline, or the note a moment ago) and not read again.</param>
    /// <param name="WithoutSha">Files noted without their SHA-256 (could not be read now, or the deadline came first).</param>
    /// <param name="CloudFolders">Folders whose names are not on this PC (never opened, their provider not running): skipped.</param>
    /// <param name="UnknownFolders">Folders that could not be listed now: the earlier note's lines under them went on as they were.</param>
    internal sealed record KeptNote(int Noted, int Read, int Known, int WithoutSha, int CloudFolders, int UnknownFolders);

    /// <summary>
    /// Notes the files of the folder that are kept on this PC (their data here) and in sync with the vault, before the
    /// vault is locked: unregistering the folder turns them into plain files, which would then look made here and not
    /// sent — taking the locked vault off this PC was refused ("未送信のファイルがあります"), and the next unlock (or start)
    /// sent every one of them again (an 87 MB video each time, live check 2026-12-02). Only names and attributes are read.
    /// <paramref name="isInSync"/> and <paramref name="attributesOf"/> are for the tests (placeholders cannot be made
    /// without a registered sync root).
    /// <para>
    /// Wave 3 (Fable N-2, N-3): each folder is listed on its own — one that cannot be listed because its names are in the
    /// cloud only (never opened, its provider not running: ERROR_CLOUD_FILE_PROVIDER_NOT_RUNNING / _TERMINATED) holds
    /// nothing of this PC and is passed over; one that cannot be listed for another reason is not known now, and the
    /// earlier note's lines under it go on as they were (never "nothing kept there"). A single such folder made the whole
    /// note fail, and a start that found the vault locked (after a crash, a power cut, a Store update) noted nothing. A
    /// file whose sync baseline knows its bytes is not read (<paramref name="baselines"/>); one read now is told to
    /// <paramref name="learned"/> (its baseline learns its bytes, and the next lock reads nothing). Reading stops at
    /// <paramref name="stop"/> (the provider's deadline as it disconnects): the files not read by then are noted without
    /// their SHA-256, which only means they are checked against the vault again at the next unlock.
    /// </para>
    /// </summary>
    /// <param name="reuseRecent">
    /// The lock's note right after the provider's own (<see cref="HideWhileLocked"/>): a file still in sync, of the size and
    /// time the note this process wrote within the last two minutes gave it, keeps the SHA-256 read then (Windows clears a
    /// file's in-sync state with any write, and nothing marks it in sync again while its provider is disconnected).
    /// </param>
    internal static KeptNote? RecordKeptInSync(string root, string name, Func<string, bool>? isInSync = null, Func<FileSystemInfo, FileAttributes>? attributesOf = null, string vaultId = "",
        bool reuseRecent = false, Func<string, SyncBaseline?>? baselines = null, Action<IReadOnlyList<(string Path, string FileId, long Length, string Sha256)>>? learned = null, CancellationToken stop = default, bool abortWalkOnStop = false)
    {
        if (abortWalkOnStop && stop.IsCancellationRequested) return null;
        // (Windows' own state, read on the handle the bytes are hashed through, Sol P1-3; the tests' stand-ins as they say)
        var real = isInSync is null;
        isInSync ??= CloudFilesProvider.IsInSyncPlaceholder;
        attributesOf ??= info => info.Attributes;
        root = Path.GetFullPath(root);
        lock (NoteGate(root)) return RecordKeptInSyncNow(root, name, isInSync, real, attributesOf, vaultId, reuseRecent, baselines, learned, stop, abortWalkOnStop);
    }

    private static KeptNote? RecordKeptInSyncNow(string root, string name, Func<string, bool> isInSync, bool real, Func<FileSystemInfo, FileAttributes> attributesOf, string vaultId,
        bool reuseRecent, Func<string, SyncBaseline?>? baselines, Action<IReadOnlyList<(string Path, string FileId, long Length, string Sha256)>>? learned, CancellationToken stop, bool abortWalkOnStop)
    {
        if (abortWalkOnStop && stop.IsCancellationRequested) return null;
        // (the note of the lock before, when the files it names were not all placeholders again when this lock came; or the
        // provider's own, written a moment ago before it disconnected. One that cannot be read now is read once more a
        // moment later: a virus scan or a backup holding it is no "nothing noted before", GPT W-06)
        if (!TryReadKept(root, vaultId, out var earlier))
        {
            Thread.Sleep(250);
            if (!TryReadKept(root, vaultId, out earlier))
                Console.Error.WriteLine($"{AppLog.Redacted(name)}: the earlier note of the files kept on this PC could not be read; this note is taken without what it named.");
        }
        var recent = reuseRecent && NotedAt.TryGetValue(root, out var notedAt) && DateTime.UtcNow - notedAt.At < RecentNote;
        var lines = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var learnedBatch = new List<(string Path, string FileId, long Length, string Sha256)>();
        int read = 0, known = 0, withoutSha = 0, cloudFolders = 0, unknownFolders = 0;
        string RelativeOf(string full) => Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/');
        // (what the earlier note said of the files under a folder that cannot be listed now: not known now, so it goes on)
        void CarryOn(string folder)
        {
            var under = folder.Length == 0 ? "" : folder + "/";
            foreach (var (relative, file) in earlier)
                if (relative.StartsWith(under, StringComparison.OrdinalIgnoreCase)) lines.TryAdd(relative, Line(relative, file));
        }
        void Walk(DirectoryInfo folder)
        {
            FileSystemInfo[] entries;
            // (a folder whose names are not all here, its provider not running now: what is on this PC of it is listed
            // still, N-3. Its attributes never say "nothing of this PC here": a folder made here is marked the same way)
            try { entries = PlaceholderCompatibility.ListHere(folder, out var disguised); if (disguised) cloudFolders++; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Not known now: never "nothing kept there". What the earlier note said of it goes on.
                unknownFolders++;
                CarryOn(folder.FullName.Length <= root.Length ? "" : RelativeOf(folder.FullName));
                return;
            }
            foreach (var entry in entries)
            {
                try { NoteEntry(entry); }
                // (one entry that cannot be looked at now never ends the note: what the earlier note said of it goes on)
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    if (entry is DirectoryInfo) CarryOn(RelativeOf(entry.FullName));
                    else if (earlier.TryGetValue(RelativeOf(entry.FullName), out var was)) lines.TryAdd(RelativeOf(entry.FullName), Line(RelativeOf(entry.FullName), was));
                }
            }
        }
        void NoteEntry(FileSystemInfo entry)
        {
            if (IsLink(entry)) return;
            var attributes = attributesOf(entry);
            if (entry is DirectoryInfo inner)
            {
                if (FileHandles.IsForeignReparseDirectory(inner.FullName)) return;
                // (every folder is looked into, R-1: one marked as not opened may be one made here, with files of this PC)
                Walk(inner);
                return;
            }
            if (entry is not FileInfo file) return;
            var path = RelativeOf(file.FullName);
            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                // A plain file the earlier note named, unchanged since (its size and time to the tick): an earlier lock
                // made it a plain file, and it was not made the vault's placeholder again before this lock (CryptDrive
                // locked or quit while a large file was being checked). Its line goes on, with the SHA-256 noted then
                // (its bytes are compared with that when it comes back). Any other plain file is not the vault's.
                if (earlier.TryGetValue(path, out var noted) && WasKeptInSync(earlier, root, file)) lines[path] = Line(path, noted);
                return;
            }
            if (IsCloudOnlyFile(attributes)) return;
            if (!isInSync(file.FullName)) return;
            var (length, ticks) = (file.Length, file.LastWriteTimeUtc.Ticks);
            // (with the SHA-256 of its bytes, read on a handle no one writes through: what it holds when it comes back
            // is compared with that, never with its size and time alone, contract D. In sync on that very handle too, Sol
            // P1-3: a save between the look above and the read is no file kept in sync. Read a moment ago by the
            // provider's own note, still in sync and of that size and time: not read again)
            string? sha;
            if (recent && earlier.TryGetValue(path, out var just) && just.Sha256 is { } justRead && just.Length == length && just.WrittenTicks == ticks) { sha = justRead; known++; }
            else if (!real) sha = Upload.LocalCleanup.Verified.InSync(file.FullName)?.Sha256 is { } bytes ? Convert.ToHexString(bytes) : null;
            else
            {
                // (the bytes the provider recorded for this very file when it marked it in sync: its baseline, Fable N-2)
                var baseline = baselines?.Invoke(path);
                Upload.LocalCleanup.Verified? receipt;
                try
                {
                    receipt = Upload.LocalCleanup.Verified.InSyncPlaceholderKnown(file.FullName,
                        (id, size) => baseline?.KnownSha256For(id.ToString(), size) is { } knownSha ? Convert.FromHexString(knownSha) : null, stop);
                }
                // (the deadline came first: noted without its bytes, checked again at the next unlock)
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { receipt = null; }
                if (receipt?.Sha256 is { } bytes)
                {
                    sha = Convert.ToHexString(bytes);
                    if (receipt.KnownUsed) known++;
                    else
                    {
                        read++;
                        if (learned is not null) learnedBatch.Add((path, receipt.File.ToString(), receipt.Length, sha));
                    }
                }
                // (no longer in sync now: changed since the look above, not the vault's)
                else if (!stop.IsCancellationRequested && !isInSync(file.FullName)) return;
                // (still in sync, but its bytes cannot be read now, or the deadline came first: noted without them)
                else sha = null;
            }
            if (sha is null) withoutSha++;
            lines[path] = Line(path, new KeptFile(length, ticks, sha));
        }
        try
        {
            if (Directory.Exists(root) && !FileHandles.IsForeignReparseDirectory(root)) Walk(new DirectoryInfo(root));
            if (abortWalkOnStop && stop.IsCancellationRequested) return null;
            if (learnedBatch.Count > 0) learned?.Invoke(learnedBatch);
            Directory.CreateDirectory(MarkFolder);
            WriteNote(KeptInSyncPath(root), lines.Values, vaultId);
            NotedAt[root] = (DateTime.UtcNow, withoutSha == 0 && unknownFolders == 0 && !stop.IsCancellationRequested);
            if (unknownFolders > 0 || withoutSha > 0)
                Console.Error.WriteLine($"{AppLog.Redacted(string.IsNullOrEmpty(vaultId) ? name : vaultId)}: noted {lines.Count} kept file(s); {withoutSha} without their SHA-256, {unknownFolders} folder(s) not readable now (their earlier lines kept).");
            return new KeptNote(lines.Count, read, known, withoutSha, cloudFolders, unknownFolders);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Security.Cryptography.CryptographicException)
        {
            NotedAt.TryRemove(root, out _);
            Console.Error.WriteLine($"{AppLog.Redacted(string.IsNullOrEmpty(vaultId) ? name : vaultId)}: could not note the files kept on this PC: {AppLog.Describe(error)}");
            return null;
        }
    }

    /// <summary>
    /// The files noted by <see cref="RecordKeptInSync"/> at the last lock (relative paths, '/'); empty when none, or when
    /// the note cannot be read (protected for another vault, damaged). A note 1.0 wrote in plain text is read as it is,
    /// and written again protected when the vault is known (<paramref name="vaultId"/>).
    /// </summary>
    public static IReadOnlyDictionary<string, KeptFile> KeptInSync(string root, string vaultId = "")
    {
        TryReadKept(root, vaultId, out var kept);
        return kept;
    }

    /// <summary>
    /// As <see cref="KeptInSync"/>, telling a note that could not be read (false: unreadable now, protected for another
    /// vault, damaged; <paramref name="kept"/> empty) from one that is not there or names nothing (true). Taken for
    /// "nothing left", an unreadable note was deleted by its prune (Fable L-1).
    /// </summary>
    internal static bool TryReadKept(string root, string vaultId, out Dictionary<string, KeptFile> kept)
    {
        kept = new Dictionary<string, KeptFile>(StringComparer.OrdinalIgnoreCase);
        byte[]? plain = null;
        // (one change of the note at a time: 1.0's note is written again protected below, Sol P2-1)
        lock (NoteGate(root))
        {
            try
            {
                var path = KeptInSyncPath(root);
                var note = File.ReadAllBytes(path);
                plain = Crypto.DataProtection.Unprotect(note, KeptEntropy(vaultId));
                foreach (var line in System.Text.Encoding.UTF8.GetString(plain).Split('\n'))
                {
                    var text = line.TrimEnd('\r');
                    string? sha = null;
                    if (text.StartsWith("h:", StringComparison.Ordinal) && text.IndexOf('\t') is var tab and > 2) (sha, text) = (text[2..tab], text[(tab + 1)..]);
                    var parts = text.Split('\t', 3);
                    if (parts.Length == 3 && long.TryParse(parts[0], out var length) && long.TryParse(parts[1], out var ticks)) kept[parts[2]] = new KeptFile(length, ticks, sha);
                }
                return true;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                Console.Error.WriteLine($"Could not read the files kept in a vault's folder: {AppLog.Describe(error)}");
                kept.Clear();
                return false;
            }
            finally { if (plain is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
        }
    }

    /// <summary>
    /// Whether a plain file of the folder is one that was in the vault at the last lock and has not changed since (the
    /// same size and time to the tick): not a file made here, nothing to send.
    /// </summary>
    public static bool WasKeptInSync(IReadOnlyDictionary<string, KeptFile> kept, string root, FileInfo file) =>
        kept.TryGetValue(Path.GetRelativePath(Path.GetFullPath(root), file.FullName).Replace(Path.DirectorySeparatorChar, '/'), out var was)
        && was.Length == file.Length && was.WrittenTicks == file.LastWriteTimeUtc.Ticks;

    /// <summary>
    /// As <see cref="WasKeptInSync"/>, and the note knows the file's bytes (its SHA-256: Wave 3, GPT W-07). A line without
    /// them (a note of 1.0, a file that could not be read at the lock, or one the deadline left) is not known to be the
    /// vault's: its size and time also match an edit made within the same tick. It counts as unsent, and is never a
    /// receipt for a removal, until it is checked against the vault (at the next unlock).
    /// </summary>
    public static bool WasKeptInSyncWithBytes(IReadOnlyDictionary<string, KeptFile> kept, string root, FileInfo file) =>
        kept.TryGetValue(Path.GetRelativePath(Path.GetFullPath(root), file.FullName).Replace(Path.DirectorySeparatorChar, '/'), out var was)
        && was.Length == file.Length && was.WrittenTicks == file.LastWriteTimeUtc.Ticks && was.Sha256 is { Length: > 0 };

    /// <summary>
    /// Removes the cloud-only placeholders under <paramref name="root"/>: files whose data is not on this PC (a cloud
    /// file's placeholder, recalled on access or offline) and folders that hold nothing else (also the folder itself, when
    /// nothing is left in it). Kept, always: a file with data here (hydrated, or made here and not sent yet; any plain
    /// file), a link (junction or symbolic link, never followed), and anything that cannot be read or removed.
    /// <paramref name="attributesOf"/> is for the tests (placeholders cannot be made without a registered sync root).
    /// </summary>
    internal static Result RemoveCloudOnlyPlaceholders(string root, Func<FileSystemInfo, FileAttributes>? attributesOf = null, CancellationToken stop = default)
    {
        if (stop.IsCancellationRequested) return new Result(0, 0, 0, false);
        var verifyCloudHandle = attributesOf is null;
        attributesOf ??= info => info.Attributes;
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var rootInfo = new DirectoryInfo(root);
        // Never a drive's root, nor a folder reached through a link or foreign reparse point.
        if (!rootInfo.Exists || Path.GetPathRoot(root)?.TrimEnd(Path.DirectorySeparatorChar).Equals(root, StringComparison.OrdinalIgnoreCase) != false || IsLink(rootInfo) || IsForeignReparseDirectory(rootInfo.FullName))
            return new Result(0, 0, 0, false);
        int files = 0, folders = 0, kept = 0;
        var folderRemoved = Clean(rootInfo) switch
        {
            Left.Removed => true,
            Left.Empty => !stop.IsCancellationRequested && TryDeleteFolder(rootInfo, stop),
            _ => false
        };
        return new Result(files, folders, kept, folderRemoved);

        Left Clean(DirectoryInfo folder)
        {
            if (stop.IsCancellationRequested) return Left.Something;
            FileSystemInfo[] entries;
            try { entries = PlaceholderCompatibility.ListHere(folder); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (stop.IsCancellationRequested) return Left.Something;
                // A cloud folder never opened that cannot be listed at all: removing a folder (never its contents) fails by
                // itself when something is in it.
                return IsUnopenedCloudFolder(folder) && TryDeleteFolder(folder, stop) ? Left.Removed : Left.Something;
            }
            var nothingLeft = true;
            foreach (var entry in entries)
            {
                if (stop.IsCancellationRequested) return Left.Something;
                FileAttributes attributes;
                try { attributes = attributesOf(entry); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { kept++; nothingLeft = false; continue; }
                if (IsLink(entry)) { kept++; nothingLeft = false; continue; }
                if (entry is DirectoryInfo inner)
                {
                    if ((attributes & FileAttributes.ReparsePoint) != 0 && IsForeignReparseDirectory(inner.FullName)) { kept++; nothingLeft = false; continue; }
                    var left = Clean(inner);
                    if (stop.IsCancellationRequested) return Left.Something;
                    if (left == Left.Removed || left == Left.Empty && TryDeleteFolder(inner, stop)) folders++;
                    else nothingLeft = false;
                    continue;
                }
                var candidate = verifyCloudHandle
                    ? (attributes & FileAttributes.Directory) == 0 && (attributes & (RecallOnDataAccess | FileAttributes.Offline)) != 0
                    : IsCloudOnlyFile(attributes);
                if (!stop.IsCancellationRequested && candidate && TryDeleteFile((FileInfo)entry, attributes, verifyCloudHandle, stop)) files++;
                else { kept++; nothingLeft = false; }
            }
            return nothingLeft && !stop.IsCancellationRequested ? Left.Empty : Left.Something;
        }

        bool IsUnopenedCloudFolder(DirectoryInfo folder)
        {
            try { return FileHandles.IsUnopenedCloudFolder(attributesOf(folder)) && !IsLink(folder) && !IsForeignReparseDirectory(folder.FullName); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>What is left of a folder after its tidy-up.</summary>
    private enum Left { Something, Empty, Removed }

    /// <summary>A cloud file's placeholder with none of its data here: recalled when read (or marked offline).</summary>
    internal static bool IsCloudOnlyFile(FileAttributes attributes) =>
        (attributes & FileAttributes.Directory) == 0 && (attributes & FileAttributes.ReparsePoint) != 0 &&
        (attributes & (RecallOnDataAccess | FileAttributes.Offline)) != 0;

    /// <summary>A junction or a symbolic link (a cloud placeholder's own reparse point is not one).</summary>
    private static bool IsLink(FileSystemInfo info)
    {
        try { return info.LinkTarget is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    private static bool TryDeleteFile(FileInfo file, FileAttributes attributes, bool verifyCloudHandle, CancellationToken stop = default)
    {
        if (stop.IsCancellationRequested) return false;
        try
        {
            using var handle = FileHandles.Open(file.FullName, FileHandles.ReadAttributes | FileHandles.WriteAttributes | FileHandles.Delete, FileShare.Read);
            if (stop.IsCancellationRequested) return false;
            if (verifyCloudHandle)
            {
                var (attr, tag) = FileHandles.AttributeTag(handle);
                const uint pinnedAttribute = 0x00080000;
                if (!FileHandles.IsCloudTag(tag)
                    || !IsCloudOnlyFile((FileAttributes)attr)
                    || (attr & pinnedAttribute) != 0
                    || !FileHandles.IsInSyncOrZeroLocalData(handle, attr, tag))
                    return false;
            }
            if (stop.IsCancellationRequested) return false;
            var cleared = FileHandles.ClearReadOnly(handle);
            try { FileHandles.MarkForDeletion(handle); }
            catch
            {
                if (cleared) FileHandles.RestoreReadOnly(handle);
                throw;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not remove the cloud-only file {AppLog.Redacted(file.FullName)}: {AppLog.Describe(error)}");
            return false;
        }
    }

    /// <summary>Whether a directory is a non-Cloud-Files reparse point (junction, symlink, mount point, or unknown tag).</summary>
    private static bool IsForeignReparseDirectory(string fullPath)
    {
        try
        {
            using var handle = FileHandles.Open(fullPath, FileHandles.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory: true);
            return FileHandles.IsForeignReparse(FileHandles.AttributeTag(handle).ReparseTag);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Removes an empty folder through a verified handle (never non-empty folders or non-Cloud-Files reparse points).</summary>
    private static bool TryDeleteFolder(DirectoryInfo folder, CancellationToken stop = default)
    {
        if (stop.IsCancellationRequested) return false;
        try
        {
            using var handle = FileHandles.Open(folder.FullName, FileHandles.ReadAttributes | FileHandles.Delete, FileShare.Read | FileShare.Write, directory: true);
            if (stop.IsCancellationRequested) return false;
            var (attr, tag) = FileHandles.AttributeTag(handle);
            if ((attr & FileHandles.AttributeDirectory) == 0 || FileHandles.IsForeignReparse(tag)) return false;
            FileHandles.MarkForDeletion(handle);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
