using CryptDrive.Vault;

namespace CryptDrive.Windows;

/// <summary>What is done with a file of a vault's Explorer folder once its vault entry was listed again.</summary>
internal enum SyncAction
{
    /// <summary>The file and the vault's entry are the same content (or the vault did not change): nothing to do.</summary>
    Nothing,
    /// <summary>Unchanged here, changed in the vault: the file takes the vault's version.</summary>
    TakeVault,
    /// <summary>Changed here only: this PC's version is (being) sent; nothing of the vault's is taken.</summary>
    SendLocal,
    /// <summary>Changed here and in the vault since they were last the same: both versions are kept.</summary>
    KeepBoth,
    /// <summary>
    /// Not settled by what is known: nothing is done until it is (照合待ち; the file is decided when it is sent).
    /// Also any placeholder with local data marked in sync by Windows that lacks a common ancestor: the in-sync mark
    /// alone names no remote object/version, so local data is never overwritten without content verification (whereas a
    /// cloud-only <see cref="LocalKind.NoData"/> placeholder has zero local bytes to lose and returns <see cref="TakeVault"/>).
    /// </summary>
    Pending,
    /// <summary>Both sides hold content of their own and the vault's plain bytes would settle it: hash them and decide again.</summary>
    CompareContent
}

/// <summary>What the file of this PC is, as read now (contract D).</summary>
internal enum LocalKind
{
    /// <summary>A placeholder whose data is not on this PC: nothing of it here to lose.</summary>
    NoData,
    /// <summary>
    /// A placeholder Windows marks in sync. Its content is the ancestor's only where there is one (a baseline of this very
    /// file, its id): the mark itself names no object or version of the vault.
    /// </summary>
    InSync,
    /// <summary>Its bytes, hashed on a handle that let no one write to it (<see cref="LocalEvidence.Sha256"/>).</summary>
    Content,
    /// <summary>Could not be read now (another program is writing it): nothing is decided on it.</summary>
    Unknown
}

internal readonly record struct LocalEvidence(
    LocalKind Kind,
    string? Sha256 = null,
    string? FileId = null,
    LocalFileStamp? Stamp = null);

/// <summary>What the vault holds: its version of the file, the object that holds it, and the SHA-256 of its plain bytes when they were read (else null).</summary>
internal readonly record struct RemoteEvidence(string? Revision, string? Sha256 = null, string? ObjectId = null);

/// <summary>
/// The three-way rule of a vault's Explorer folder (contract D): the common ancestor (<see cref="SyncBaseline"/>: the
/// vault's version and the plain SHA-256 both sides last shared, kept sealed across restarts), what the vault holds now,
/// and the file of this PC as read now.
/// <para>
/// The ancestor of a placeholder is recorded as the placeholder is made from the vault's entry. Without a common
/// ancestor, a cloud-only placeholder (<see cref="LocalKind.NoData"/>) has no local bytes to lose and takes the vault's
/// version (protected by <c>CF_UPDATE_FLAG_VERIFY_IN_SYNC</c>), whereas a hydrated placeholder marked in sync
/// (<see cref="LocalKind.InSync"/>) or a local file with differing content waits (<see cref="SyncAction.Pending"/>).
/// </para>
/// </summary>
internal static class SyncDecision
{
    /// <summary>
    /// The action for one file. <paramref name="ancestor"/> counts only when bound (<see cref="SyncBaseline.IsBound"/>);
    /// the vault is unchanged since it only when it holds that very object in that version. Nothing known of the local
    /// file (<see cref="LocalKind.Unknown"/>) decides nothing (<see cref="SyncAction.Pending"/>). Without a common
    /// ancestor, <see cref="LocalKind.NoData"/> takes the vault's version (<see cref="SyncAction.TakeVault"/>);
    /// <see cref="LocalKind.InSync"/> (hydrated) waits (<see cref="SyncAction.Pending"/>); and local
    /// <see cref="LocalKind.Content"/> never lets the vault overwrite it (settles only on identical SHA-256).
    /// </summary>
    public static SyncAction Decide(SyncBaseline? ancestor, LocalEvidence local, RemoteEvidence remote)
    {
        // Nothing known of this PC's file now (another program writes it, it could not be read): nothing is decided.
        if (local.Kind == LocalKind.Unknown) return SyncAction.Pending;
        if (ancestor is not { IsBound: true })
        {
            // No common ancestor. A cloud-only placeholder has zero local data to lose: take the vault's version
            // (Windows refuses the update unless still in sync via CF_UPDATE_FLAG_VERIFY_IN_SYNC).
            if (local.Kind == LocalKind.NoData) return SyncAction.TakeVault;
            // Windows' in-sync mark with data here is no ancestor record: never overwrite local bytes on it alone.
            if (local.Kind == LocalKind.InSync) return SyncAction.Pending;
            // Local content: identical SHA-256 on both sides settles it; otherwise wait.
            if (remote.Sha256 is null) return SyncAction.CompareContent;
            return remote.Sha256 == local.Sha256 ? SyncAction.Nothing : SyncAction.Pending;
        }
        // (a placeholder that is not the very file the ancestor was made for: as if there were none)
        var sameFile = ancestor.LocalFileId is null || local.FileId is null || ancestor.LocalFileId == local.FileId;
        // The vault holds the object and version both last shared: nothing of it to take. A change here is the watcher's to send.
        if (remote.ObjectId is not null && remote.ObjectId == ancestor.RemoteId && remote.Revision == ancestor.RemoteRevision)
        {
            if (local.Kind is LocalKind.NoData or LocalKind.InSync) return !sameFile ? (local.Kind == LocalKind.NoData ? SyncAction.TakeVault : SyncAction.Pending) : SyncAction.Nothing;
            return ancestor.PlainSha256 is not null && local.Sha256 == ancestor.PlainSha256 ? SyncAction.Nothing : SyncAction.SendLocal;
        }
        // Changed in the vault. Nothing of this PC's own here (the very file of the ancestor, in sync): the vault's version is
        // taken. A placeholder that is not the ancestor's file has no ancestor of its own: it waits.
        if (local.Kind is LocalKind.NoData or LocalKind.InSync) return sameFile ? SyncAction.TakeVault : SyncAction.Pending;
        // Content of this PC's. The same bytes on both sides: nothing to do (and the caller records the ancestor).
        if (remote.Sha256 is not null && remote.Sha256 == local.Sha256) return SyncAction.Nothing;
        // Unchanged here since the ancestor: only the vault changed.
        if (ancestor.PlainSha256 is not null && ancestor.PlainSha256 == local.Sha256) return SyncAction.TakeVault;
        // Changed on both sides (or here, against an ancestor whose bytes this PC never read): both are kept.
        return remote.Sha256 is null ? SyncAction.CompareContent : SyncAction.KeepBoth;
    }
}

/// <summary>
/// What CloudFilesProvider asks of Windows to read a file of the folder and to give it the vault's version (contract D),
/// separated so decisions can be tested with a stand-in (<see cref="WindowsPlaceholders"/> is Windows' Cloud Files).
/// </summary>
internal interface IPlaceholderSystem
{
    LocalEvidence Evidence(string path);

    LocalEvidence? NoDataEvidence(string path) => Evidence(path) is { Kind: LocalKind.NoData } evidence ? evidence : null;

    LocalEvidence? MadeEvidence(string path, VaultEntry entry) => NoDataEvidence(path);

    string? FileId(string path);

    void Create(string parent, VaultEntry entry);

    bool TakeVault(string path, VaultEntry entry, LocalEvidence expected);
}

/// <summary>Names for the copy kept when a file was changed on this PC and in the vault.</summary>
internal static class ConflictNames
{
    public static string Free(string fileName, string mark, Func<string, bool> taken)
    {
        var name = DriveNameCodec.AppendSuffixBeforeExtension(fileName, mark, isFolder: false);
        for (var number = 2; taken(name); number++)
            name = DriveNameCodec.AppendSuffixBeforeExtension(fileName, $"{mark} ({number})", isFolder: false);
        return name;
    }
}

/// <summary>Windows' Cloud Files, as <see cref="CloudFilesProvider"/> reads and updates the files of a vault's Explorer folder.</summary>
internal sealed class WindowsPlaceholders : IPlaceholderSystem
{
    public static readonly WindowsPlaceholders Instance = new();

    public LocalEvidence Evidence(string path) => CloudFilesProvider.LocalEvidenceOf(path);

    public LocalEvidence? NoDataEvidence(string path) => CloudFilesProvider.HoldsNoDataHere(path) && Evidence(path) is { Kind: LocalKind.NoData } evidence ? evidence : null;

    public LocalEvidence? MadeEvidence(string path, VaultEntry entry)
    {
        try { return new FileInfo(path).Length == entry.PlaintextSize ? NoDataEvidence(path) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public string? FileId(string path) => FileHandles.IdentityOf(path, directory: false)?.ToString();

    public void Create(string parent, VaultEntry entry) => CloudFilesProvider.CreatePlaceholderIn(parent, entry, onDemandDirectory: true);

    public bool TakeVault(string path, VaultEntry entry, LocalEvidence expected) => CloudFilesProvider.UpdatePlaceholderFromRemote(path, entry, expected);
}
