using CryptDrive.Vault;

namespace CryptDrive.Explorer;

/// <summary>
/// A file or folder of a vault as CryptDrive's explorer shows it. <see cref="Path"/> is '/'-separated from the vault's
/// top ("" is the top). <see cref="Version"/> is the version of a file as it was listed (contract B): a change the user
/// chose on what was shown (delete) hits that version or nothing, and a reading of what was chosen reads that version
/// or fails (contract C). <see cref="ObjectId"/> is the storage's object that holds the file (contract E: a receipt of
/// what was sent names the object the vault confirmed).
/// </summary>
public sealed record VaultFsItem(string Path, string Name, bool IsDirectory, long Size, DateTime ModifiedUtc, string? Version = null, string? ObjectId = null);

/// <summary>
/// Which directory a folder of a vault is, whatever its path (contract A): the vault and the folder's id (Format 8's
/// dir.c9r; the vault's top is <see cref="Top"/>). A tab keeps the key of the folder it showed first: another folder
/// that took the path later is not taken for it.
/// </summary>
public readonly record struct DirectoryKey(string FsId, string DirectoryId)
{
    public const string Top = "<top>";
}

/// <summary>
/// One vault as CryptDrive's explorer uses it, straight from its cloud: listing, folders, renaming and moving (on the
/// cloud's side, nothing downloaded), deleting, reading a file as a stream and writing one from a stream. Nothing goes
/// through a folder of this PC: a vault whose Windows Explorer folder is off is used the same, and nothing is downloaded
/// that the user did not open or save. Every operation is asynchronous (the window never waits on the network).
/// <para>
/// <see cref="FsId"/> names the file system (the vault's id): operations started in the explorer keep the
/// (<see cref="FsId"/>, path) they began with, whatever tab is shown when they end. A file system of another cloud or
/// account (v0.22: two panes, transfers between clouds) is another implementation of this interface.
/// </para>
/// </summary>
public interface IVaultFileSystem : IAsyncDisposable
{
    /// <summary>The vault's id (the same as its <see cref="Upload.VaultProfile.Id"/>).</summary>
    string FsId { get; }

    /// <summary>The vault's name as shown.</summary>
    string DisplayName { get; }

    Task<IReadOnlyList<VaultFsItem>> ListAsync(string folder, CancellationToken cancellationToken = default);

    Task<VaultFsItem?> FindAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Makes a folder (with its parents when missing).</summary>
    Task CreateFolderAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Deletes a file, or a folder with everything in it (to the cloud's trash).</summary>
    Task DeleteAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Renames or moves inside the vault, on the cloud's side: no byte of the files is read or sent. The target must not exist.</summary>
    Task MoveAsync(string from, string to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies a file or folder inside the vault, on the cloud's side: no byte is decrypted, downloaded or uploaded (the
    /// cloud copies the encrypted contents; <see cref="NativeVault.CopyAsync"/>). The target must not exist.
    /// </summary>
    Task CopyAsync(string from, string to, CancellationToken cancellationToken = default);

    /// <summary>A file's decrypted contents as a read-only, seekable stream (<see cref="VaultReadStream"/>).</summary>
    Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes (or replaces) the file at <paramref name="path"/> from <paramref name="source"/>, encrypted as it is read and
    /// sent as it is encrypted (no copy is made anywhere). <paramref name="progress"/> is told of the source's bytes read.
    /// </summary>
    Task WriteAsync(string path, ITransferSource source, CancellationToken cancellationToken = default, Action<long>? progress = null);

    /// <summary>A folder's contents changed through this file system (its path): the panes showing it list it again.</summary>
    event Action<string>? Changed;

    /// <summary>
    /// The files and folders inside <paramref name="rootFolder"/> (at any depth, not the folder itself; "" is the whole
    /// vault) whose names contain every word of <paramref name="query"/> (<see cref="VaultSearch"/>). This form lists
    /// folder by folder; a vault opened with its key answers from its index (<see cref="NativeVault.SearchAsync"/>).
    /// </summary>
    async Task<IReadOnlyList<VaultFsItem>> SearchAsync(string rootFolder, string query, CancellationToken cancellationToken = default)
    {
        var tokens = VaultSearch.Tokens(query);
        var found = new List<VaultFsItem>();
        if (tokens.Length == 0) return found;
        var folders = new Queue<string>([DriveNameCodec.NormalizePath(rootFolder)]);
        while (folders.TryDequeue(out var folder))
            foreach (var item in await ListAsync(folder, cancellationToken))
            {
                if (VaultSearch.Matches(item.Name, tokens)) found.Add(item);
                if (item.IsDirectory) folders.Enqueue(item.Path);
            }
        return found;
    }

    /// <summary>A folder is to be looked at again by the next search ("最新の情報に更新", a change made elsewhere).</summary>
    void InvalidateSearch(string folder) { }

    /// <summary>Drops all cached directory listings so the next list reads fresh remote state (F5 / refresh).</summary>
    void InvalidateAllListings() { }

    /// <summary>Learns the vault's encrypted folder tree in bulk so deep folder scans avoid per-folder round-trips.</summary>
    Task WarmTreeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Which directory the folder at <paramref name="folder"/> is now, read from its name entries (contract A); null when
    /// there is no such folder, or the file system cannot tell (then nothing is compared).
    /// </summary>
    Task<DirectoryKey?> DirectoryKeyAsync(string folder, CancellationToken cancellationToken = default) => Task.FromResult<DirectoryKey?>(null);

    /// <summary>
    /// Lists a folder and says which directory the listing is of (contract A). With <paramref name="expected"/> (the key
    /// a tab holds for the folder) another directory there, or none that can be resolved, is no listing of the tab's
    /// folder: (null, the key found) and nothing is listed. A vault opened with its key lists by the directory's id
    /// (<see cref="NativeVault.ListVerifiedAsync"/>); this form reads the key before and after the listing.
    /// </summary>
    async Task<(IReadOnlyList<VaultFsItem>? Items, DirectoryKey? Key)> ListVerifiedAsync(string folder, DirectoryKey? expected, CancellationToken cancellationToken = default)
    {
        var before = await DirectoryKeyAsync(folder, cancellationToken);
        // (a file system that tells no directory: listed as it is, there is nothing to compare; one held for a tab: not the tab's)
        if (before is null) return expected is null ? (await ListAsync(folder, cancellationToken), null) : (null, null);
        if (expected is { } wanted && before != wanted) return (null, before);
        var items = await ListAsync(folder, cancellationToken);
        var after = await DirectoryKeyAsync(folder, cancellationToken);
        if (after == before) return (items, after);
        return expected is null ? throw new DirectoryChangingException(folder) : (null, after);
    }

    /// <summary>
    /// As <see cref="WriteAsync"/>, into the directory <paramref name="into"/> names only (contract A: the folder the
    /// user saw; another directory at the path now is <see cref="DirectoryReplacedException"/>, nothing written), and says
    /// what the vault holds at the path afterwards: the object and version confirmed (contract E: what a receipt of the
    /// bytes sent is bound to). This form checks the key just before and looks just after.
    /// </summary>
    async Task<VaultFsItem?> WriteConfirmedAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null)
    {
        if (into is { } folder && await DirectoryKeyAsync(VaultStorage.Parent(path), cancellationToken) != folder) throw new DirectoryReplacedException(VaultStorage.Parent(path));
        await WriteAsync(path, source, cancellationToken, progress);
        return await FindAsync(path, cancellationToken);
    }

    /// <summary>
    /// As <see cref="WriteConfirmedAsync"/>, but fails with <see cref="StorageConflictException"/> if an entry already
    /// exists at <paramref name="path"/> (never overwrites a file that arrived concurrently: Sol P1-05).
    /// </summary>
    Task<VaultFsItem?> WriteConfirmedCreateOnlyAsync(string path, ITransferSource source, DirectoryKey? into, CancellationToken cancellationToken = default, Action<long>? progress = null) =>
        WriteConfirmedAsync(path, source, into, cancellationToken, progress);

    /// <summary>
    /// Deletes the folder at <paramref name="path"/> ONLY when its live directory identity matches
    /// <paramref name="expectedKey"/> (when given) and it contains no live children (never recursive delete: Sol P1-02).
    /// Returns false without deleting if non-empty or unsupported.
    /// </summary>
    Task<bool> DeleteEmptyDirectoryAsync(string path, DirectoryKey? expectedKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// The folder at <paramref name="path"/>, inside the directory <paramref name="parent"/> names (contract A, round 4: the
    /// folder an upload made or the user saw there; another directory at the parent's path now is
    /// <see cref="DirectoryReplacedException"/>, nothing made), found there or made there; the key of that folder, for
    /// what goes into it next to be bound to it in turn (null where the file system cannot tell). Without a parent, the
    /// folder is made with its parents as <see cref="CreateFolderAsync(string, CancellationToken)"/> makes it. This form
    /// checks the parent's key just before and reads the folder's key just after; a vault opened with its key makes the
    /// folder in the parent's directory by its id (<see cref="NativeVault.EnsureDirectoryInAsync"/>).
    /// </summary>
    async Task<DirectoryKey?> CreateFolderInAsync(string path, DirectoryKey? parent, CancellationToken cancellationToken)
    {
        if (parent is { } folder && await DirectoryKeyAsync(VaultStorage.Parent(path), cancellationToken) != folder) throw new DirectoryReplacedException(VaultStorage.Parent(path));
        await CreateFolderAsync(path, cancellationToken);
        return await DirectoryKeyAsync(path, cancellationToken);
    }

    /// <summary>As <see cref="MoveAsync(string, string, CancellationToken)"/>, into the directory <paramref name="into"/> names only (contract A).</summary>
    async Task MoveAsync(string from, string to, DirectoryKey? into, CancellationToken cancellationToken)
    {
        if (into is { } folder && await DirectoryKeyAsync(VaultStorage.Parent(to), cancellationToken) != folder) throw new DirectoryReplacedException(VaultStorage.Parent(to));
        await MoveAsync(from, to, cancellationToken);
    }

    /// <summary>As <see cref="CopyAsync(string, string, CancellationToken)"/>, into the directory <paramref name="into"/> names only (contract A).</summary>
    async Task CopyAsync(string from, string to, DirectoryKey? into, CancellationToken cancellationToken)
    {
        if (into is { } folder && await DirectoryKeyAsync(VaultStorage.Parent(to), cancellationToken) != folder) throw new DirectoryReplacedException(VaultStorage.Parent(to));
        await CopyAsync(from, to, cancellationToken);
    }

    /// <summary>
    /// A file's decrypted contents as <see cref="OpenReadAsync(string, CancellationToken)"/> gives them, only while the
    /// file is the version <paramref name="expectedVersion"/> the user chose (as listed; contract C): another version there
    /// now is <see cref="StorageFileChangedException"/>, before a byte is read.
    /// </summary>
    Task<Stream> OpenReadAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => OpenReadAsync(path, cancellationToken);

    /// <summary>
    /// Deletes the file at <paramref name="path"/> only while it is the version <paramref name="expectedVersion"/> the
    /// user chose (contract B); another version there is a conflict (<see cref="StorageConflictException"/>).
    /// </summary>
    Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => DeleteAsync(path, cancellationToken);

    /// <summary>
    /// Atomically replaces <paramref name="target"/> (verified against <paramref name="expectedVersion"/> and
    /// <paramref name="into"/>) with <paramref name="source"/> inside the same drive.
    /// </summary>
    Task<bool> ReplaceAsync(string source, string target, string expectedVersion, DirectoryKey? into, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(Loc.T("このドライブではこの操作を安全に行えません。"));

    /// <summary>
    /// What a search finds may be different now, though nothing changed through this file system: a first search was
    /// answered from what this PC kept of the drive's names, and the drive has been looked at again since. A search
    /// shown is asked again. Raised on any thread.
    /// </summary>
    event Action? SearchRefreshed { add { } remove { } }
}

/// <summary>
/// Something to upload into a drive: a file or folder of this PC (<see cref="LocalTransferSource"/>).
/// </summary>
public interface ITransferSource
{
    string Name { get; }
    bool IsDirectory { get; }
    /// <summary>The file's size (0 for a folder).</summary>
    long Length { get; }
    DateTime? ModifiedUtc { get; }
    /// <summary>The path on this PC, when the source is a file or folder of this PC (for the checks before an upload).</summary>
    string? LocalPath { get; }
    Task<Stream> OpenReadAsync(CancellationToken cancellationToken);
    /// <summary>A folder's files and folders (nothing for a file).</summary>
    Task<IReadOnlyList<ITransferSource>> ChildrenAsync(CancellationToken cancellationToken);

    /// <summary>
    /// What the last <see cref="OpenReadAsync"/> opened, for a file of this PC (contract E): its folder's id and its own,
    /// read on the very handles its bytes were read through (null for anything else, a link among them: never removed
    /// for having been sent).
    /// </summary>
    OpenedSource? Opened => null;
}

/// <summary>
/// A file of this PC as it was opened to be sent (contract E): where it was, its folder's id (held while the file was
/// opened in it) and its own volume and 128-bit id, read on the handle the bytes were read through. A receipt of the
/// sending (<see cref="Upload.LocalCleanup.Verified.FromSend"/>) is made from this, never from the path afterwards.
/// </summary>
public sealed record OpenedSource(string Path, Windows.FileIdentity Parent, Windows.FileIdentity File, Windows.LocalFileStamp? Stamp = null);

/// <summary>A file or folder of this PC, read as it is uploaded (nothing is copied first).</summary>
public sealed class LocalTransferSource(string path, bool requireReceipt = true) : ITransferSource
{
    private readonly string _path = Path.GetFullPath(path).TrimEnd('\\');
    private readonly bool _requireReceipt = requireReceipt;

    public string Name
    {
        get
        {
            var name = Path.GetFileName(_path);
            return name.IsNormalized(System.Text.NormalizationForm.FormC) ? name : name.Normalize(System.Text.NormalizationForm.FormC);
        }
    }
    public bool IsDirectory => Directory.Exists(_path);
    public long Length => IsDirectory ? 0 : new FileInfo(_path).Length;
    public DateTime? ModifiedUtc => IsDirectory ? null : File.GetLastWriteTimeUtc(_path);
    public string? LocalPath => _path;

    public OpenedSource? Opened { get; private set; }

    /// <summary>For the tests: reads a handle's id in place of Windows (to stand for a volume that has no 128-bit ids).</summary>
    internal static readonly AsyncLocal<Func<Microsoft.Win32.SafeHandles.SafeFileHandle, Windows.FileIdentity>?> IdentityForTesting = new();

    /// <summary>
    /// The handle's volume and 128-bit file id, or null where the volume cannot give one (FAT32 and exFAT USB sticks and
    /// SD cards, Samba shares, other clouds' drives: FileIdInfo fails there). No other id stands in for it: the 64-bit
    /// numbers of GetFileInformationByHandle are made from a FAT file's place in its folder and can come back for
    /// another file after a delete, which would make a receipt (contract E) name a file that was never sent.
    /// </summary>
    private static Windows.FileIdentity? TryIdentity(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        try { return IdentityForTesting.Value is { } replaced ? replaced(handle) : Windows.FileHandles.Identity(handle); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Opens the file for reading. For ordinary copies (<c>requireReceipt == false</c>), uses standard
    /// <see cref="FileStream"/> directly so every Windows filesystem (NTFS, exFAT, FAT32, ReFS, SMB, WSL, UDF, WebDAV,
    /// virtual drives) works without NTFS-only handle queries. For cuts (<c>requireReceipt == true</c>), captures the
    /// Contract E receipt (<see cref="Opened"/>) when the volume supports it, and falls back to ordinary reading with
    /// <see cref="Opened"/> left null (so the upload still succeeds and the source is safely kept) on volumes that do not.
    /// </summary>
    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken)
    {
        Opened = null;
        if (!_requireReceipt)
            return Task.FromResult<Stream>(new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, useAsync: true));

        Microsoft.Win32.SafeHandles.SafeFileHandle? handle = null;
        Microsoft.Win32.SafeHandles.SafeFileHandle? held = null;
        try { held = Windows.FileHandles.Open(Path.GetDirectoryName(_path)!, Windows.FileHandles.ReadAttributes, FileShare.Read | FileShare.Write, directory: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        try
        {
            using (var parent = held)
            {
                var parentId = parent is null ? null : TryIdentity(parent);
                // (opened as it is, not followed: a link or a cloud placeholder is opened again the usual way below)
                handle = Windows.FileHandles.Open(_path, Windows.FileHandles.GenericRead, FileShare.Read);
                var (_, tag) = Windows.FileHandles.AttributeTag(handle);
                if (tag != 0)
                {
                    var first = TryIdentity(handle);
                    handle.Dispose();
                    handle = File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    // (a placeholder of a cloud is the file itself, read through its provider; a link leads elsewhere: no
                    //  receipt. Both ids, before and after opening it again, are needed and must be the same.)
                    if (Windows.FileHandles.IsCloudTag(tag) && first is { } before && TryIdentity(handle) is { } after && after == before && parentId is { } folder)
                        Opened = new OpenedSource(_path, folder, before, Windows.FileHandles.CaptureStamp(handle));
                }
                else if (parentId is { } folder && TryIdentity(handle) is { } file)
                    Opened = new OpenedSource(_path, folder, file, Windows.FileHandles.CaptureStamp(handle));
            }
            return Task.FromResult<Stream>(new FileStream(handle, FileAccess.Read, 1 << 20, isAsync: false));
        }
        catch (IOException error) when (Windows.FileHandles.IsUnsupportedInfoError(error))
        {
            handle?.Dispose();
            Opened = null;
            return Task.FromResult<Stream>(new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true));
        }
        catch
        {
            handle?.Dispose();
            Opened = null;
            throw;
        }
    }

    /// <summary>
    /// The folder's files and folders, leaving out junctions and symbolic links (they may loop back into the folder or
    /// lead elsewhere on the PC). OneDrive's and other clouds' online-only files are no links (they have no target) and are kept.
    /// </summary>
    public Task<IReadOnlyList<ITransferSource>> ChildrenAsync(CancellationToken cancellationToken)
    {
        if (!IsDirectory) return Task.FromResult<IReadOnlyList<ITransferSource>>([]);
        var root = new DirectoryInfo(_path);
        if (IsLink(root)) return Task.FromResult<IReadOnlyList<ITransferSource>>([]);
        return Task.FromResult<IReadOnlyList<ITransferSource>>(root.EnumerateFileSystemInfos()
            .Where(child => !IsLink(child))
            .Select(child => (ITransferSource)new LocalTransferSource(child.FullName, _requireReceipt))
            .ToList());
    }

    private static bool IsLink(FileSystemInfo info)
    {
        try { return info.LinkTarget is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
}
