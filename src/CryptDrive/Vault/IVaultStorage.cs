namespace CryptDrive.Vault;

/// <summary>
/// A file or folder in a vault's encrypted folder.
/// <para>
/// <see cref="Revision"/> names the very content a file had when it was looked up, where the store can tell (Google
/// Drive: the file's id and Drive's checksum of its bytes); null where it cannot (a folder on this PC, a folder). A read
/// is bound to one opening of the file (<see cref="IVaultStorage.OpenReadSessionAsync"/>): size and time alone do not
/// tell a file from one written over it with the same size and time.
/// </para>
/// <para>
/// <see cref="ObjectId"/>, <see cref="ParentId"/> and <see cref="Version"/> say which object the entry is and how it
/// was when it was looked up (Google Drive: the file's id, its folder's id and Drive's checksum of its bytes with their
/// size; a folder on this PC: the file's 128-bit id, its folder's id, and its length, time and the SHA-256 of its bytes,
/// so an edit that keeps the length and puts the time back is another version). A change that is to hit only what was
/// looked at carries them (<see cref="StorageTarget"/>, contract B). <see cref="Content"/> names the bytes alone,
/// whatever object holds them ("md5:…:size" in Google Drive, "sha256:…:length" on this PC): a copy has its original's.
/// </para>
/// <para>
/// <see cref="ConflictOf"/> is set for an item the store shows under a name of its own making because another item has
/// its real name (Google Drive lets a folder hold several items of one name; two PCs made the same name at once): the
/// name both have. Such an item is never hidden and never thrown away for its name; the vault gives it a name of its own.
/// </para>
/// </summary>
public sealed record StorageEntry(string Name, bool IsDirectory, long Size, DateTime ModifiedUtc, string? Revision = null, string? ConflictOf = null,
    string? ObjectId = null, string? ParentId = null, string? Version = null, string? Content = null);

/// <summary>
/// One opening of a file of the store, for reading (contract C): the object it is (<see cref="ObjectId"/>), the content
/// it held when opened (<see cref="Revision"/>) and its length then. Every range read through it is of that one content,
/// or fails with <see cref="StorageFileChangedException"/>: a file that turns out shorter than <see cref="Length"/> or
/// longer, or another object. A folder on this PC is opened once (a handle that lets no one write to it meanwhile); a
/// cloud file is read by its id, with its whole length checked on every range. What is kept of a file's reading (its
/// content key, bytes fetched ahead) belongs to one <see cref="Revision"/>; <see cref="Shareable"/> says whether that
/// revision names lasting content (two openings with the same revision hold the same bytes: Google Drive's id and
/// checksum) or only this opening (a folder on this PC: a number of its own each time), so nothing is ever shared
/// between two openings that could hold different bytes.
/// </summary>
public interface IStorageReadSession : IAsyncDisposable
{
    string ObjectId { get; }
    string Revision { get; }
    bool Shareable { get; }
    long Length { get; }

    /// <summary>
    /// Reads <paramref name="destination"/>.Length bytes from <paramref name="offset"/>, fewer only where the file ends
    /// (at <see cref="Length"/>); 0 at or past it. Never fewer before the end: a file cut short meanwhile throws.
    /// </summary>
    ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken, Action<int>? received = null);
}

/// <summary>What became of a change that was to hit one object as it was looked at (<see cref="StorageTarget"/>).</summary>
public enum MutationOutcome
{
    /// <summary>Done, to the object expected.</summary>
    Applied,
    /// <summary>The object is not as expected any more (changed, moved, renamed or replaced elsewhere): nothing was changed, and both versions are kept.</summary>
    Conflict,
    /// <summary>The store cannot bind the change to the object expected: nothing was sent.</summary>
    Unsupported,
    /// <summary>The change was sent and no answer came: whether it was done is asked again (never assumed either way).</summary>
    Indeterminate
}

/// <summary>
/// The object a change is to hit, as it was when the user (or the code acting for them) chose it (contract B): the
/// path it was found at, its id, its folder's id, its name and its version. A change made with it hits that object in
/// that version or nothing; the version is never replaced by a newer one looked up just before the change.
/// </summary>
public sealed record StorageTarget(string Path, string? ObjectId, string? ParentId, string ExpectedName, string? Version)
{
    public static StorageTarget Of(string path, StorageEntry entry) => new(path, entry.ObjectId, entry.ParentId, VaultStorage.Name(path), entry.Version);
}

/// <summary>A change of one object (<see cref="IVaultStorage.MutateAsync"/>).</summary>
public abstract record StorageMutation
{
    /// <summary>The object goes (in a cloud: to its trash).</summary>
    public sealed record Delete : StorageMutation;
    /// <summary>The object gets another name or folder; never over another item.</summary>
    public sealed record Move(string NewPath) : StorageMutation;
    /// <summary>New content for the object's name, verified against the expected object and version when given.</summary>
    public sealed record Write(long Length, DateTime? ModifiedUtc, Func<Stream, Task> Produce) : StorageMutation;
    /// <summary>Updates the object's last-modified time (UTC) without modifying its content, verified against the expected object and version when given.</summary>
    public sealed record SetModifiedTime(DateTime ModifiedUtc) : StorageMutation;
}

/// <summary>The answer to a change of one object (see <see cref="MutationOutcome"/>); <see cref="Entry"/> is the object after a change that was applied.</summary>
public sealed record MutationResult(MutationOutcome Outcome, StorageEntry? Entry = null, string? Detail = null)
{
    public static readonly MutationResult Unsupported = new(MutationOutcome.Unsupported);
    public bool Applied => Outcome == MutationOutcome.Applied;

    /// <summary>
    /// Applied, but the content that landed could not be shown to be the bytes sent (no checksum from the storage, or
    /// changed, moved or gone before it was confirmed: GPT IO-01, Wave 3). The write stands; nothing is taken away on the
    /// strength of it (no receipt for a cut file: <see cref="IVaultStorage.WriteConfirmedAsync"/> gives none).
    /// </summary>
    public bool ContentUnconfirmed { get; init; }

    /// <summary>The change as an exception when it was not applied (for the callers that throw).</summary>
    public MutationResult Required(string path) => Outcome switch
    {
        MutationOutcome.Applied => this,
        MutationOutcome.Conflict => throw new StorageConflictException(path, Detail),
        MutationOutcome.Unsupported => throw new NotSupportedException(Loc.T("このドライブではこの操作を安全に行えません。")),
        _ => throw new IOException(Loc.F("「{0}」の変更が完了したか確認できませんでした。もう一度お試しください。", VaultStorage.Name(path)))
    };
}

/// <summary>
/// The item a change was to hit is not as it was looked at any more (changed, moved, renamed or replaced elsewhere):
/// nothing was changed, and both versions stay.
/// </summary>
public sealed class StorageConflictException(string path, string? detail = null)
    : IOException(Loc.F("「{0}」は他の場所で変更されていたため、変更しませんでした。", VaultStorage.Name(path)))
{
    public string Path { get; } = path;
    public string? Detail { get; } = detail;
}

/// <summary>
/// The file is no longer the one a read began with (written over, replaced or gone since): the reader starts again
/// from the file as it is now, and never hands out bytes of two revisions as one file.
/// </summary>
public sealed class StorageFileChangedException(string path, Exception? inner = null)
    : IOException(Loc.F("「{0}」が見つかりません。移動または削除された可能性があります。", VaultStorage.Name(path)), inner)
{
    public string Path { get; } = path;
}

/// <summary>
/// What was written did not land where the vault shows it: the item, or a folder above it, was deleted elsewhere
/// (in Google Drive: it is in the trash). The write is reported as failed, and what was remembered of the path is dropped.
/// </summary>
public sealed class StorageItemGoneException(string path, Exception? inner = null)
    : IOException(Loc.F("「{0}」が見つかりません。移動または削除された可能性があります。", VaultStorage.Name(path)), inner)
{
    public string Path { get; } = path;
}

/// <summary>
/// Where a vault's encrypted files are: a folder in a cloud (Google Drive through its API; see <see cref="ICloudStorageProvider"/>),
/// or a folder on this PC (the tests). Paths are '/'-separated and relative to the vault folder ("" is the folder).
/// <para>
/// Every operation has an asynchronous form, the one CryptDrive's own windows use (a request over the network never holds
/// a thread while it waits). The synchronous forms remain for the callers that run on threads of their own (Windows'
/// Cloud Files callbacks, the mirrors); a cloud storage implements them by waiting on the asynchronous ones. A storage
/// that is not remote may implement only the synchronous forms: the asynchronous ones then call them.
/// </para>
/// </summary>
public interface IVaultStorage : IDisposable
{
    /// <summary>The vault's location as kept in the settings (see <see cref="VaultStorage.Open"/>).</summary>
    string Location { get; }

    /// <summary>Each look-up is a request over the network (so CryptDrive asks as little as it can).</summary>
    bool IsRemote { get; }

    StorageEntry? Find(string path);
    bool FileExists(string path) => Find(path) is { IsDirectory: false };
    bool DirectoryExists(string path) => Find(path) is { IsDirectory: true };

    /// <summary>The entries of a folder; empty when there is no such folder.</summary>
    IReadOnlyList<StorageEntry> List(string directory);

    byte[] ReadAllBytes(string path);

    /// <summary>
    /// Opens a file for reading (contract C): every read of file contents by the vault goes through one such opening
    /// (see NativeVault.Reads.cs and <see cref="IStorageReadSession"/>), never through the path once per range.
    /// <paramref name="expectedVersion"/>, when given, is the version (<see cref="StorageEntry.Version"/>) the caller
    /// chose the file in: another one there now throws <see cref="StorageFileChangedException"/>, before a byte is read.
    /// There is no default: each store says how it fixes the file.
    /// </summary>
    Task<IStorageReadSession> OpenReadSessionAsync(string path, string? expectedVersion, CancellationToken cancellationToken);

    /// <summary>
    /// Changes one object as it was looked at (contract B): <paramref name="expected"/> is the object and its version
    /// as the caller chose it. A store that cannot bind the change to that object answers
    /// <see cref="MutationOutcome.Unsupported"/> without sending anything.
    /// </summary>
    Task<MutationResult> MutateAsync(StorageTarget expected, StorageMutation change, CancellationToken cancellationToken) => Task.FromResult(MutationResult.Unsupported);

    /// <summary>Writes (or replaces) a small file at once.</summary>
    void WriteAllBytes(string path, byte[] content);

    /// <summary>
    /// As <see cref="WriteAsync"/>, and says which object the store keeps the content in now, and in which version
    /// (contract E: what a receipt of the bytes sent is bound to). A store that cannot tell from the write itself looks
    /// at the path just after; null when nothing can be said.
    /// </summary>
    async Task<StorageEntry?> WriteConfirmedAsync(string path, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken)
    {
        await WriteAsync(path, length, modifiedUtc, write, cancellationToken).ConfigureAwait(false);
        return await FindAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes (or replaces) a file of <paramref name="length"/> bytes that <paramref name="write"/> produces. A failed write
    /// leaves the old file.
    /// </summary>
    Task WriteAsync(string path, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken);

    void CreateDirectory(string path);

    /// <summary>Forgets what is remembered about a path, so the next look-up asks again (a store that remembers nothing ignores it).</summary>
    void Forget(string path) { }
    void ForgetCorrupt(string path) => Forget(path);

    /// <summary>Deletes a file or a folder with everything in it (a cloud keeps it in its trash).</summary>
    void Delete(string path);

    /// <summary>
    /// Deletes the directory at <paramref name="path"/> ONLY when it is empty (ignoring an optional single
    /// <paramref name="allowedFile"/> such as Cryptomator's <c>dirid.c9r</c>). Returns false without deleting
    /// if any other child exists or if the storage cannot guarantee an empty-only removal (Sol P1-02).
    /// </summary>
    Task<bool> DeleteEmptyDirectoryAsync(string path, string? allowedFile = null, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Renames or moves a file or folder; the target must not exist.</summary>
    void Move(string oldPath, string newPath);

    // ---------------------------------------------------------------- the asynchronous forms

    Task<StorageEntry?> FindAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(Find(path));

    async Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) =>
        await FindAsync(path, cancellationToken) is { IsDirectory: false };

    Task<IReadOnlyList<StorageEntry>> ListAsync(string directory, CancellationToken cancellationToken = default) => Task.FromResult(List(directory));

    /// <summary>A whole (small) file as the store has it now: never an older copy of it (the vault's key file, its configuration).</summary>
    Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(ReadAllBytes(path));

    /// <summary>
    /// A small file whose content never changes while its revision stays (dir.c9r, name.c9s): a store that remembers
    /// answers from its copy as long as the file's look-up shows the same revision, and asks again when it does not.
    /// </summary>
    Task<byte[]> ReadSmallAsync(string path, CancellationToken cancellationToken = default) => ReadAllBytesAsync(path, cancellationToken);

    /// <summary>
    /// The other items that have the name of <paramref name="path"/> where a store allows several (Google Drive), as
    /// the last look at the path found them: each under the name the store shows it by (<see cref="StorageEntry.ConflictOf"/>).
    /// From memory; nothing is asked.
    /// </summary>
    IReadOnlyList<StorageEntry> Rivals(string path) => [];

    Task WriteAllBytesAsync(string path, byte[] content, CancellationToken cancellationToken = default)
    {
        WriteAllBytes(path, content);
        return Task.CompletedTask;
    }

    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        CreateDirectory(path);
        return Task.CompletedTask;
    }

    Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        Delete(path);
        return Task.CompletedTask;
    }

    Task MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
    {
        Move(oldPath, newPath);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Copies a file (never a folder) to <paramref name="destinationPath"/>, which must not exist yet, on the store's own
    /// side: in a cloud the cloud makes the copy (Google Drive's files.copy), so no byte is downloaded or uploaded. The
    /// copy keeps the source's modified time. (A store that cannot copy on its own side reads and writes the file: only
    /// small test stores do.)
    /// </summary>
    async Task CopyFileAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        if (await FileExistsAsync(destinationPath, cancellationToken)) throw new IOException(Loc.F("「{0}」はすでにあります。", VaultStorage.Name(destinationPath)));
        await WriteAllBytesAsync(destinationPath, await ReadAllBytesAsync(sourcePath, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// The folders whose contents changed elsewhere since the last call (another PC, Google Drive's website), for
    /// stores that can tell; null when it cannot be told (then every folder is looked at again), as the first time.
    /// </summary>
    Task<IReadOnlyCollection<string>?> ChangedFoldersAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyCollection<string>?>(null);

    /// <summary>
    /// Learns the vault's whole encrypted tree (d/XX/YYYY…, its entries, and the small files inside folder entries) in as
    /// few requests as the store can, so a search of the whole vault looks nothing up one folder at a time. Calls made at
    /// the same time share one warming. A store that answers at once (a folder on this PC) has nothing to do.
    /// </summary>
    Task WarmTreeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>
/// A vault's location as the settings keep it: "&lt;scheme&gt;:&lt;folder&gt;" (the folder's id in that cloud), or
/// "&lt;scheme&gt;:&lt;account&gt;:&lt;folder&gt;" once a cloud holds vaults of more than one account. Google Drive's
/// "googledrive:&lt;folder id&gt;" of every version so far reads as before (Drive's ids never hold ':').
/// <para>
/// Read in this order (final audit T1-13, interference 4): ① no ':', a ':' as its first or second character ("C:\…",
/// "C:"), or "\\" first (UNC, "\\?\", "\\.\"): a folder on this PC; ② a scheme of the shape of one
/// (<c>^[a-z][a-z0-9+.-]{1,31}$</c>) that a provider of this build knows: that cloud; ②' the same shape, unknown to this
/// build (a cloud a later version added: "onedrive:…", "webdav:https://h:8443/v"): an unsupported location
/// (<see cref="IsUnsupported"/>), whose rest is kept whole and written back as it was, never split at its ':' nor taken
/// for a folder here; ③ anything else (capitals, spaces…): a folder on this PC, as before.
/// </para>
/// </summary>
public sealed record VaultLocation(string Scheme, string? Account, string Folder)
{
    private static readonly System.Text.RegularExpressions.Regex SchemeShape = new("^[a-z][a-z0-9+.-]{1,31}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static VaultLocation Parse(string location)
    {
        var colon = location.IndexOf(':');
        // ① "C:\…" and other paths of this PC: no scheme, one letter before the colon, or a network or device path.
        if (colon <= 1 || location.StartsWith(@"\\", StringComparison.Ordinal)) return new VaultLocation("", null, location);
        var scheme = location[..colon];
        var rest = location[(colon + 1)..];
        // ② a cloud this build has
        if (CloudProviders.Knows(scheme))
        {
            var second = rest.IndexOf(':');
            return second < 0 ? new VaultLocation(scheme, null, rest) : new VaultLocation(scheme, rest[..second], rest[(second + 1)..]);
        }
        // ②' a cloud of a later version: kept as it is, opened by nothing here
        if (SchemeShape.IsMatch(scheme)) return new VaultLocation(scheme, null, rest) { IsUnsupported = true };
        // ③ anything else: a folder on this PC, as before
        return new VaultLocation("", null, location);
    }

    public bool IsLocal => Scheme.Length == 0;

    /// <summary>
    /// A cloud this build has no provider for (a later version's): never opened (<see cref="VaultStorage.Open"/> refuses
    /// it), never unlocked, never bridged, its row says a newer CryptDrive is needed, and its location is written back as
    /// it was read.
    /// </summary>
    public bool IsUnsupported { get; init; }

    public override string ToString() => IsLocal ? Folder : Account is null ? $"{Scheme}:{Folder}" : $"{Scheme}:{Account}:{Folder}";
}

/// <summary>
/// A cloud vaults can live in. v1.0 ships Google Drive (<see cref="GoogleDriveProvider"/>); OneDrive, Dropbox, S3 and
/// others are added by registering a provider for their scheme (<see cref="CloudProviders.Register"/>), with nothing else
/// to change: the vaults, the explorer and the transfers only see <see cref="IVaultStorage"/>.
/// </summary>
public interface ICloudStorageProvider
{
    /// <summary>The scheme of the locations it opens ("googledrive", "onedrive", "dropbox", "s3"…).</summary>
    string Scheme { get; }

    /// <summary>The cloud's name as shown ("Google Drive").</summary>
    string DisplayName { get; }

    /// <summary>Whether an account is signed in to (for <paramref name="account"/> when given, else the default one).</summary>
    bool IsSignedIn(string? account);

    /// <summary>The storage of a vault folder in this cloud.</summary>
    IVaultStorage Open(VaultLocation location);
}

/// <summary>The cloud providers this build has, by scheme.</summary>
public static class CloudProviders
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ICloudStorageProvider> Registered = new(StringComparer.Ordinal);

    static CloudProviders() => Register(new GoogleDriveProvider());

    public static void Register(ICloudStorageProvider provider) => Registered[provider.Scheme] = provider;

    public static bool Knows(string scheme) => Registered.ContainsKey(scheme);

    public static ICloudStorageProvider? For(string scheme) => Registered.GetValueOrDefault(scheme);

    public static IReadOnlyCollection<ICloudStorageProvider> All => Registered.Values.ToArray();
}

/// <summary>
/// Google Drive, through CryptDrive's own Drive API code and the user's own client (<see cref="Google.GoogleAuth"/>), each
/// vault with its own account's sign-in (案A: <see cref="Upload.VaultAccounts.ForLocation"/>; never "the account signed in
/// now", and never another account's bearer: the storage holds its account's own <see cref="Google.DriveApi"/>).
/// </summary>
public sealed class GoogleDriveProvider : ICloudStorageProvider
{
    public const string SchemeName = "googledrive";
    public string Scheme => SchemeName;
    public string DisplayName => "Google Drive";

    /// <summary>Whether the account named (an address) is signed in; without one, whether any is.</summary>
    public bool IsSignedIn(string? account) => account is { Length: > 0 }
        ? Google.GoogleAccounts.Current.FindByEmail(account)?.IsActive == true
        : Google.GoogleAccount.IsSignedIn;

    public IVaultStorage Open(VaultLocation location) =>
        throw new NotSupportedException("Google Drive opens directly through DriveBackendFactory / PassthroughDriveBackend.");
}

/// <summary>Opens the storage of a vault location (see <see cref="VaultLocation"/>).</summary>
public static class VaultStorage
{
    public const string GoogleDrivePrefix = GoogleDriveProvider.SchemeName + ":";

    public static bool IsCloud(string location) => !VaultLocation.Parse(location).IsLocal;

    public static bool IsGoogleDrive(string location) => VaultLocation.Parse(location).Scheme == GoogleDriveProvider.SchemeName;

    /// <summary>Whether a location is in a cloud this build has no provider for (a later version's: <see cref="VaultLocation.IsUnsupported"/>).</summary>
    public static bool IsUnsupportedCloud(string location) =>
        !Upload.DemoVault.IsDemoLocation(location)
        && !Registered.ContainsKey(RootKey(location))
        && VaultLocation.Parse(location).IsUnsupported;

    /// <summary>
    /// Whether two locations are one physical root (post-audit P0-1b): the same Google Drive folder id however the
    /// location is written; otherwise the same string.
    /// </summary>
    internal static bool SameRoot(string left, string right) =>
        IsGoogleDrive(left) && IsGoogleDrive(right)
            ? string.Equals(GoogleDriveFolderId(left), GoogleDriveFolderId(right), StringComparison.Ordinal)
            : string.Equals(left, right, StringComparison.Ordinal);

    /// <summary>A location's physical root as one string (<see cref="SameRoot"/>): "googledrive:&lt;folder id&gt;", or the location itself.</summary>
    internal static string RootKey(string location) => IsGoogleDrive(location) ? GoogleDrivePrefix + GoogleDriveFolderId(location) : location;

    public static string GoogleDriveLocation(string folderId) => GoogleDrivePrefix + folderId;

    /// <summary>The Google Drive folder id of a Google Drive location ("googledrive:[account:]id").</summary>
    public static string GoogleDriveFolderId(string location) => VaultLocation.Parse(location).Folder;

    /// <summary>The cloud's name for a location ("Google Drive"; "" for a folder on this PC).</summary>
    public static string ProviderName(string location) =>
        VaultLocation.Parse(location) is { IsLocal: false } parsed ? CloudProviders.For(parsed.Scheme)?.DisplayName ?? parsed.Scheme : "";

    /// <summary>
    /// The storages of cloud vaults, by the account session, the location and the change feed's cursor they were opened
    /// for (Fable M-7: never by the location alone; post-audit P0-1b: one storage selection is the session and its cursor
    /// together); a null session for a cloud without accounts.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Google.GoogleAccountSession? Session, string Location, string Cursor, bool TrustRootOnlyCursor), IVaultStorage> Clouds = new();

    /// <summary>
    /// The storage of a location. A cloud vault has one shared instance per account, so what it learned (which paths
    /// exist) serves every user of the vault, and remote changes keep it current; disposing it does nothing. A vault in
    /// Google Drive is opened with its own account's sign-in only (案A); that account signed out, or not known, throws.
    /// </summary>
    public static IVaultStorage Open(string location)
    {
        if (Registered.TryGetValue(RootKey(location), out var registered)) return registered;
        var parsed = VaultLocation.Parse(location);
        if (parsed.IsLocal) return new LocalVaultStorage(location);
        // (an unsupported location, a later version's cloud, ends here: nothing opens it)
        var provider = CloudProviders.For(parsed.Scheme) ?? throw new NotSupportedException($"Cloud provider '{parsed.Scheme}' is not available in this build.");
        if (provider is GoogleDriveProvider) throw new NotSupportedException("Google Drive opens directly through DriveBackendFactory.");
        return Clouds.GetOrAdd((null, location, "", false), _ => provider.Open(parsed));
    }

    internal static IVaultStorage Open(string location, Google.GoogleAccountSession session)
    {
        if (!IsGoogleDrive(location)) return Open(location);
        if (!session.IsActive) throw new Google.GoogleSignInRequiredException(session.Key, session.Email);
        if (Registered.TryGetValue(RootKey(location), out var registered)) return registered;
        throw new NotSupportedException("Google Drive opens directly through DriveBackendFactory.");
    }

    /// <summary>Everything the storages remembered is dropped (opened again on the next use).</summary>
    public static void AccountChanged() => Clouds.Clear();

    /// <summary>
    /// One account was signed out (or signed in again as a new session): only its storages are dropped; every other
    /// account's stay as they are (Fable M-3).
    /// </summary>
    public static void Evict(Google.GoogleAccountKey account)
    {
        foreach (var key in Clouds.Keys.Where(key => key.Session?.Key == account).ToList()) Clouds.TryRemove(key, out _);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IVaultStorage> Registered = new(StringComparer.Ordinal);

    /// <summary>Makes <see cref="Open"/> answer with <paramref name="storage"/> for its location (other kinds of storage, tests).</summary>
    public static void Register(IVaultStorage storage) => Registered[RootKey(storage.Location)] = storage;

    internal static bool IsRegistered(string location) => Registered.ContainsKey(RootKey(location));

    public static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static string Combine(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;

    /// <summary>Earliest UTC timestamp representable by Windows FILETIME (<c>1601-01-01 00:00:00 UTC</c>).</summary>
    internal static readonly DateTime MinWindowsFileTimeUtc = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Latest safe UTC timestamp representable by Windows FILETIME (<c>9999-12-31 23:59:59 UTC</c>).</summary>
    internal static readonly DateTime MaxWindowsFileTimeUtc = new(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc);

    /// <summary>
    /// Converts <paramref name="timestamp"/> to UTC and returns it only when it lies inside the Windows FILETIME
    /// range (<c>1601-01-01 UTC</c>..<c>9999-12-31 23:59:59 UTC</c>); otherwise returns <c>null</c>.
    /// </summary>
    internal static DateTime? TryNormalizeFileTimeUtc(DateTime timestamp)
    {
        var utc = timestamp.Kind == DateTimeKind.Local
            ? timestamp.ToUniversalTime()
            : DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
        return utc >= MinWindowsFileTimeUtc && utc <= MaxWindowsFileTimeUtc ? utc : null;
    }

    /// <summary>Best-effort guarded <see cref="File.SetLastWriteTimeUtc(string, DateTime)"/> that ignores pre-1601 or out-of-range timestamps.</summary>
    internal static void TrySetLastWriteTimeUtc(string path, DateTime timestamp)
    {
        if (TryNormalizeFileTimeUtc(timestamp) is not { } utc) return;
        try { File.SetLastWriteTimeUtc(path, utc); }
        catch (ArgumentOutOfRangeException) { }
    }

    /// <summary>Best-effort guarded <see cref="File.SetLastWriteTimeUtc(Microsoft.Win32.SafeHandles.SafeFileHandle, DateTime)"/> that ignores pre-1601 or out-of-range timestamps.</summary>
    internal static void TrySetLastWriteTimeUtc(Microsoft.Win32.SafeHandles.SafeFileHandle handle, DateTime timestamp)
    {
        if (TryNormalizeFileTimeUtc(timestamp) is not { } utc) return;
        try { File.SetLastWriteTimeUtc(handle, utc); }
        catch (ArgumentOutOfRangeException) { }
    }
}

/// <summary>
/// A vault folder on this PC: the tests' vaults (CryptDrive's own vaults are in a cloud). What it does to a file is
/// bound to the file it looked at (contracts B and C): a read opens the file once and holds it so no one writes to it
/// meanwhile; a delete, a rename or a replacement holds the folder it is in (so the folder is neither renamed nor
/// replaced meanwhile) and checks it is the folder expected, opens the very file, checks it is the one expected (its
/// 128-bit id, length, time and the SHA-256 of its bytes, all read on that handle: an edit of the same length with the
/// time put back is another version), and acts on that handle (<see cref="CryptDrive.Windows.FileHandles"/>), never on
/// the name again. A new name is made only where nothing has it: an item that took the name meanwhile is a conflict
/// (<see cref="MutationOutcome.Conflict"/>), never replaced.
/// </summary>
public sealed class LocalVaultStorage(string folder) : IVaultStorage
{
    private readonly string _root = Path.GetFullPath(folder);

    public string Location => _root;
    public bool IsRemote => false;

    private string Full(string path) => path.Length == 0 ? _root : Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>What a file is and holds, read on one handle: its id (when supported), its length, its time and the SHA-256 of its bytes ("?" when they cannot be read now: that version matches none).</summary>
    private static (string? Id, string Version, string? Content) VersionOn(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var identity = CryptDrive.Windows.FileHandles.TryIdentity(handle)?.ToString();
        var length = RandomAccess.GetLength(handle);
        var time = File.GetLastWriteTimeUtc(handle).Ticks;
        string? sha;
        try { sha = Convert.ToHexString(CryptDrive.Windows.FileHandles.Sha256(handle, length)); }
        catch (IOException) { sha = null; }
        return (identity, $"{identity ?? "noid"}:{length}:{time}:{sha ?? "?"}", sha is null ? null : $"sha256:{sha}:{length}");
    }

    private static StorageEntry EntryOf(FileSystemInfo item)
    {
        var parent = item is FileInfo file ? file.DirectoryName : (item as DirectoryInfo)?.Parent?.FullName;
        var parentId = parent is null ? null : CryptDrive.Windows.FileHandles.IdentityOf(parent, directory: true)?.ToString();
        if (item is DirectoryInfo)
            return new StorageEntry(item.Name, true, 0, item.LastWriteTimeUtc, ObjectId: CryptDrive.Windows.FileHandles.IdentityOf(item.FullName, directory: true)?.ToString(), ParentId: parentId);
        try
        {
            // (read so as not to stand in another program's way: a file being written is read as it is, or not at all)
            using var handle = CryptDrive.Windows.FileHandles.Open(item.FullName, CryptDrive.Windows.FileHandles.GenericRead, FileShare.ReadWrite | FileShare.Delete);
            var (id, version, content) = VersionOn(handle);
            return new StorageEntry(item.Name, false, RandomAccess.GetLength(handle), item.LastWriteTimeUtc, ObjectId: id, ParentId: parentId, Version: version, Content: content);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new StorageEntry(item.Name, false, ((FileInfo)item).Length, item.LastWriteTimeUtc, ParentId: parentId, Version: "?");
        }
    }

    public StorageEntry? Find(string path)
    {
        var full = Full(path);
        if (File.Exists(full)) return EntryOf(new FileInfo(full));
        if (Directory.Exists(full)) return EntryOf(new DirectoryInfo(full));
        return null;
    }

    public bool FileExists(string path) => File.Exists(Full(path));
    public bool DirectoryExists(string path) => Directory.Exists(Full(path));

    public IReadOnlyList<StorageEntry> List(string directory)
    {
        var full = Full(directory);
        if (!Directory.Exists(full)) return [];
        return new DirectoryInfo(full).EnumerateFileSystemInfos().Select(EntryOf).ToList();
    }

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(Full(path));

    private static bool IsUnreadableVersion(string? version) =>
        version is not null && (version == "?" || version.EndsWith(":?", StringComparison.Ordinal));

    /// <summary>
    /// One handle for the whole reading (FileShare.Read: no one writes to, replaces or deletes the file meanwhile). Its
    /// revision is a number of this opening alone: nothing read through another opening is ever taken for it.
    /// </summary>
    public Task<IStorageReadSession> OpenReadSessionAsync(string path, string? expectedVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try { handle = CryptDrive.Windows.FileHandles.Open(Full(path), CryptDrive.Windows.FileHandles.GenericRead, FileShare.Read); }
        catch (DirectoryNotFoundException) { throw new FileNotFoundException(Loc.T("ドライブにファイルがありません。"), path); }
        try
        {
            var (attributes, tag) = CryptDrive.Windows.FileHandles.AttributeTag(handle);
            if ((attributes & CryptDrive.Windows.FileHandles.AttributeDirectory) != 0
                || CryptDrive.Windows.FileHandles.IsForeignReparse(tag))
            {
                throw new StorageFileChangedException(path);
            }
            // (the version chosen, compared on the very handle the reading is made through: its id, length, time and bytes;
            // three-valued ':?' / '?' unreadable versions never match)
            var (identity, version, content) = VersionOn(handle);
            if (expectedVersion is not null
                && (content is null || IsUnreadableVersion(expectedVersion) || IsUnreadableVersion(version) || version != expectedVersion))
            {
                throw new StorageFileChangedException(path);
            }
            var id = identity ?? "noid";
            var session = new LocalReadSession(path, handle, id, $"local:{id}:{Guid.NewGuid():N}", RandomAccess.GetLength(handle));
            return Task.FromResult<IStorageReadSession>(session);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private sealed class LocalReadSession(string path, Microsoft.Win32.SafeHandles.SafeFileHandle handle, string objectId, string revision, long length) : IStorageReadSession
    {
        public string ObjectId => objectId;
        public string Revision => revision;
        public bool Shareable => false;
        public long Length => length;

        public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken, Action<int>? received = null)
        {
            if (offset >= length || destination.Length == 0) return 0;
            destination = destination[..(int)Math.Min(destination.Length, length - offset)];
            var total = 0;
            while (total < destination.Length)
            {
                var read = await RandomAccess.ReadAsync(handle, destination[total..], offset + total, cancellationToken).ConfigureAwait(false);
                // (the handle lets no one write: a file shorter than it was opened with is not the file opened)
                if (read == 0) throw new StorageFileChangedException(path);
                total += read;
            }
            received?.Invoke(total);
            return total;
        }

        public ValueTask DisposeAsync()
        {
            handle.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public void WriteAllBytes(string path, byte[] content)
    {
        if (SynchronizationContext.Current is not null)
        {
            Task.Run(() => WriteAsync(path, content.Length, null, output => output.WriteAsync(content).AsTask(), CancellationToken.None)).GetAwaiter().GetResult();
            return;
        }
        WriteAsync(path, content.Length, null, output => output.WriteAsync(content).AsTask(), CancellationToken.None).GetAwaiter().GetResult();
    }

    public async Task WriteAsync(string path, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken) =>
        (await ReplaceAsync(path, null, length, modifiedUtc, write, cancellationToken).ConfigureAwait(false)).Required(path);

    public async Task<StorageEntry?> WriteConfirmedAsync(string path, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken) =>
        (await ReplaceAsync(path, null, length, modifiedUtc, write, cancellationToken).ConfigureAwait(false)).Required(path).Entry;

    /// <summary>
    /// Writes the new content under a temporary name first (a failed write leaves the old file), then: no file there when
    /// the write began, it takes the name only while the name is still free (another writer that took it meanwhile is a
    /// conflict: its file stays as it is, and the temporary one is taken away); a file there, its folder is held and
    /// checked, that file is opened (nobody else may write, rename
    /// or delete it while it is held), checked against <paramref name="expected"/> when given (its id, length, time and
    /// bytes on that handle, and its folder's id), renamed aside through that very handle, the new file takes the name
    /// (never over an item that appeared meanwhile), and the old one is deleted through its handle. Whatever goes wrong
    /// puts the old file back under its name.
    /// </summary>
    private async Task<MutationResult> ReplaceAsync(string path, StorageTarget? expected, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken)
    {
        var full = Full(path);
        var folder = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".plaindrive-{Guid.NewGuid():N}.tmp");
        // (whether the name is free as the write begins: a new name stays one, whoever takes it meanwhile;
        // an expected target with null ObjectId/ParentId/Version explicitly requires absence — create-only)
        var createOnly = expected is { ObjectId: null, ParentId: null, Version: null };
        if (createOnly && (File.Exists(full) || Directory.Exists(full)))
            return new MutationResult(MutationOutcome.Conflict, Detail: "already exists");
        var free = createOnly || (expected is null && !File.Exists(full) && !Directory.Exists(full));
        try
        {
            var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, true);
            try
            {
                await write(output).ConfigureAwait(false);
                if (length >= 0 && output.Length != length) throw new IOException("Unexpected ciphertext length.");
            }
            finally { await output.DisposeAsync().ConfigureAwait(false); }
            if (modifiedUtc is { } modified) VaultStorage.TrySetLastWriteTimeUtc(temporary, modified);
            if (free)
            {
                try
                {
                    File.Move(temporary, full, overwrite: false);
                    return new MutationResult(MutationOutcome.Applied, Find(path));
                }
                // (another writer took the free name meanwhile: its file is never written over for a name that was free)
                catch (IOException) when (File.Exists(full) || Directory.Exists(full)) { return new MutationResult(MutationOutcome.Conflict, Detail: "made meanwhile"); }
            }
            // (the folder the file is in, held so it is neither renamed nor replaced meanwhile, and the one expected)
            using var parent = CryptDrive.Windows.FileHandles.Open(folder, CryptDrive.Windows.FileHandles.ReadAttributes, FileShare.Read | FileShare.Write, directory: true);
            if (CryptDrive.Windows.FileHandles.IsForeignReparse(CryptDrive.Windows.FileHandles.AttributeTag(parent).ReparseTag))
                return new MutationResult(MutationOutcome.Conflict, Detail: "reparse folder");
            if (expected?.ParentId is { } parentId && CryptDrive.Windows.FileHandles.TryIdentity(parent)?.ToString() != parentId) return new MutationResult(MutationOutcome.Conflict, Detail: "another folder");
            if (expected is not null)
            {
                Microsoft.Win32.SafeHandles.SafeFileHandle old;
                try { old = CryptDrive.Windows.FileHandles.Open(full, CryptDrive.Windows.FileHandles.GenericRead, FileShare.Read); }
                catch (FileNotFoundException) { return new MutationResult(MutationOutcome.Conflict, Detail: "gone"); }
                using (old)
                {
                    if (!Matches(old, expected)) return new MutationResult(MutationOutcome.Conflict, Detail: "changed");
                }
            }
            File.Move(temporary, full, overwrite: true);
            return new MutationResult(MutationOutcome.Applied, Find(path));
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>
    /// Whether the file the handle is open on is the object <paramref name="expected"/> names, in its version: its id,
    /// and its length, time and the SHA-256 of its bytes, all read on that handle (no one writes to it while it is held).
    /// Foreign reparse points and unreadable three-valued (<c>:?</c> / <c>?</c>) versions never match.
    /// </summary>
    private static bool Matches(Microsoft.Win32.SafeHandles.SafeFileHandle handle, StorageTarget expected)
    {
        if (CryptDrive.Windows.FileHandles.IsForeignReparse(CryptDrive.Windows.FileHandles.AttributeTag(handle).ReparseTag))
            return false;
        var (identity, version, content) = VersionOn(handle);
        if (expected.ObjectId is not null && expected.ObjectId != identity) return false;
        if (expected.Version is null) return true;
        if (content is null || IsUnreadableVersion(expected.Version) || IsUnreadableVersion(version)) return false;
        return expected.Version == version;
    }

    public async Task<MutationResult> MutateAsync(StorageTarget expected, StorageMutation change, CancellationToken cancellationToken)
    {
        var full = Full(expected.Path);
        if (change is StorageMutation.Write write) return await ReplaceAsync(expected.Path, expected, write.Length, write.ModifiedUtc, write.Produce, cancellationToken).ConfigureAwait(false);
        var directory = Directory.Exists(full);
        // (the folder it is in, held so it is neither renamed nor replaced meanwhile, and the one expected)
        Microsoft.Win32.SafeHandles.SafeFileHandle parent;
        try { parent = CryptDrive.Windows.FileHandles.Open(Path.GetDirectoryName(full)!, CryptDrive.Windows.FileHandles.ReadAttributes, FileShare.Read | FileShare.Write, directory: true); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return new MutationResult(MutationOutcome.Conflict, Detail: "gone"); }
        using var _ = parent;
        if (CryptDrive.Windows.FileHandles.IsForeignReparse(CryptDrive.Windows.FileHandles.AttributeTag(parent).ReparseTag))
            return new MutationResult(MutationOutcome.Conflict, Detail: "reparse folder");
        if (expected.ParentId is { } parentId && CryptDrive.Windows.FileHandles.TryIdentity(parent)?.ToString() != parentId) return new MutationResult(MutationOutcome.Conflict, Detail: "another folder");
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try { handle = CryptDrive.Windows.FileHandles.Open(full, CryptDrive.Windows.FileHandles.GenericRead | (change is StorageMutation.SetModifiedTime ? CryptDrive.Windows.FileHandles.WriteAttributes : CryptDrive.Windows.FileHandles.Delete), FileShare.Read, directory); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return new MutationResult(MutationOutcome.Conflict, Detail: "gone"); }
        using (handle)
        {
            if (CryptDrive.Windows.FileHandles.IsForeignReparse(CryptDrive.Windows.FileHandles.AttributeTag(handle).ReparseTag))
                return new MutationResult(MutationOutcome.Conflict, Detail: "reparse item");
            if (directory && expected.Version is not null)
                return new MutationResult(MutationOutcome.Conflict, Detail: "directory");
            if (!directory && !Matches(handle, expected) || directory && expected.ObjectId is { } id && id != CryptDrive.Windows.FileHandles.TryIdentity(handle)?.ToString())
                return new MutationResult(MutationOutcome.Conflict, Detail: "changed");
            if (change is StorageMutation.Delete && !directory)
            {
                CryptDrive.Windows.FileHandles.MarkForDeletion(handle);
                return new MutationResult(MutationOutcome.Applied);
            }
            if (change is StorageMutation.SetModifiedTime touch)
            {
                if (directory) return new MutationResult(MutationOutcome.Conflict, Detail: "directory");
                VaultStorage.TrySetLastWriteTimeUtc(handle, touch.ModifiedUtc);
            }
            else if (change is not StorageMutation.Move) return MutationResult.Unsupported;
        }
        if (change is StorageMutation.SetModifiedTime)
            return new MutationResult(MutationOutcome.Applied, Find(expected.Path));
        var target = Full(((StorageMutation.Move)change).NewPath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target) || Directory.Exists(target)) throw new IOException(Loc.F("「{0}」はすでにあります。", VaultStorage.Name(((StorageMutation.Move)change).NewPath)));
        if (directory) Directory.Move(full, target);
        else File.Move(full, target, overwrite: false);
        return new MutationResult(MutationOutcome.Applied, Find(((StorageMutation.Move)change).NewPath));
    }

    public void CreateDirectory(string path) => Directory.CreateDirectory(Full(path));

    public void Delete(string path)
    {
        var full = Full(path);
        if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        else if (File.Exists(full)) File.Delete(full);
        else throw new FileNotFoundException(Loc.T("ドライブにありません。"), path);
    }

    public Task<bool> DeleteEmptyDirectoryAsync(string path, string? allowedFile = null, CancellationToken cancellationToken = default)
    {
        var full = Full(path);
        if (!Directory.Exists(full)) return Task.FromResult(false);
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(full); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Task.FromResult(false); }
        string? allowedPath = null;
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (allowedFile is not null && string.Equals(name, allowedFile, StringComparison.Ordinal) && File.Exists(entry))
                allowedPath = entry;
            else
                return Task.FromResult(false);
        }
        byte[]? backup = null;
        try
        {
            if (allowedPath is not null)
            {
                backup = File.ReadAllBytes(allowedPath);
                File.Delete(allowedPath);
            }
            Directory.Delete(full, recursive: false);
            return Task.FromResult(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (allowedPath is not null && backup is not null && Directory.Exists(full) && !File.Exists(allowedPath))
            {
                try { File.WriteAllBytes(allowedPath, backup); }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException) { }
            }
            return Task.FromResult(false);
        }
    }

    public void Move(string oldPath, string newPath)
    {
        var from = Full(oldPath);
        var to = Full(newPath);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to, overwrite: false);
    }

    public Task CopyFileAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        var from = Full(sourcePath);
        var to = Full(destinationPath);
        if (!File.Exists(from)) throw new FileNotFoundException(Loc.T("ドライブにありません。"), sourcePath);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to, overwrite: false);
        VaultStorage.TrySetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
        return Task.CompletedTask;
    }

    public void Dispose() { }
}
