namespace CryptDrive.Vault;

/// <summary>
/// A disposable handle to a single opened revision of a drive file (<see cref="IVaultBackend.OpenReadAsync"/>),
/// ensuring the underlying read session is released on dispose.
/// </summary>
public sealed class VaultReadHandle(Func<long, Memory<byte>, CancellationToken, Task<int>> read, IDisposable? resource = null) : IDisposable
{
    public Task<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
        read(offset, destination, cancellationToken);

    public void Dispose() => resource?.Dispose();
}

/// <summary>
/// Plaintext view used by the Windows Cloud Files provider. The backend decides
/// how data is encrypted and where the encrypted representation is stored.
/// </summary>
public interface IVaultBackend : IAsyncDisposable
{
    VaultIndex Index { get; }
    Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default);

    /// <summary>
    /// The children of a directory as the vault has them now, asked again rather than from what is remembered: before a
    /// listing that came back empty is believed (everything of the folder on this PC would be taken away).
    /// </summary>
    Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => ListChildrenAsync(directory, cancellationToken);

    /// <summary>
    /// Opens a file for reading as it is now, which must be <paramref name="expectedSize"/> bytes long (the size of the
    /// placeholder it is read into): every read through the returned <see cref="VaultReadHandle"/> is of that one
    /// revision of the file, or fails (<see cref="StorageFileChangedException"/>). Callers must dispose the handle.
    /// </summary>
    async Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default)
    {
        if (await CurrentFileAsync(vaultPath, cancellationToken) is not { IsDirectory: false } now || now.PlaintextSize != expectedSize)
            throw new StorageFileChangedException(vaultPath);
        return new VaultReadHandle((offset, destination, token) => ReadRangeAsync(vaultPath, offset, destination, token));
    }

    Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) =>
        expectedVersion is not null
            ? throw new NotSupportedException("Version-bound OpenReadAsync must be overridden by the backend.")
            : OpenReadAsync(vaultPath, expectedSize, cancellationToken);
    Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default);
    Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default);
    Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default);
    Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) =>
        PutFileAsync(vaultPath, plaintext, cancellationToken);
    Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) =>
        PutVersionAsync(vaultPath, plaintext, expected, cancellationToken);
    Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken, string? expectedParentFolderId) =>
        PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);

    async Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
    {
        await PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken).ConfigureAwait(false);
        var normalized = DriveNameCodec.NormalizePath(vaultPath);
        if (Index.Entries.TryGetValue(normalized, out var indexed) && !indexed.IsDirectory) return indexed;
        return await CurrentFileAsync(vaultPath, cancellationToken).ConfigureAwait(false);
    }

    Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken, string? expectedParentFolderId) =>
        PutVersionEntryAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);

    /// <summary>Updates the last-modified timestamp (UTC) of an existing file without re-uploading its content; returns the updated entry, or null when unsupported, throwing <see cref="StorageConflictException"/> on version conflict or <see cref="FileNotFoundException"/> when missing.</summary>
    Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<VaultEntry?>(null);

    Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task<bool> ReplaceAsync(string source, string target, string expectedVersion, string? expectedSourceObjectId, string? expectedSourceVersion, CancellationToken cancellationToken = default) =>
        ReplaceAsync(source, target, expectedVersion, cancellationToken);
    Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default);
    Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an empty directory initiated from the Windows Cloud Files sync root. Returns <see langword="false"/>
    /// without deleting when the live remote path has been replaced by a regular file or still contains any live child.
    /// </summary>
    async Task<bool> DeleteDirectoryFromSyncRootAsync(string vaultPath, CancellationToken cancellationToken = default)
    {
        if (await CurrentFileAsync(vaultPath, cancellationToken).ConfigureAwait(false) is { IsDirectory: false })
            return false;
        if ((await ListChildrenNowAsync(vaultPath, cancellationToken).ConfigureAwait(false)).Count > 0)
            return false;
        return await DeleteEmptyDirectoryAsync(vaultPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes <paramref name="vaultPath"/> ONLY when it is currently an empty directory (never deletes children recursively).
    /// Returns true when the directory was deleted; false when missing or non-empty.
    /// </summary>
    Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Deletes <paramref name="vaultPath"/> ONLY when it is currently an empty directory matching
    /// <paramref name="expectedObjectId"/> (when provided).
    /// </summary>
    Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, string? expectedObjectId, CancellationToken cancellationToken = default) =>
        DeleteEmptyDirectoryAsync(vaultPath, cancellationToken);

    /// <summary>
    /// Deletes the file at <paramref name="vaultPath"/> only while it is the version <paramref name="expectedVersion"/>
    /// (the one this PC last shared with the vault: contract B). False when another version is there now (changed
    /// elsewhere): nothing is deleted. True when it was deleted, or was not there any more. A backend that cannot tell
    /// versions apart deletes by the path.
    /// </summary>
    async Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default)
    {
        await DeleteAsync(vaultPath, cancellationToken);
        return true;
    }

    Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default);

    Task<bool> MoveAsync(string oldPath, string newPath, string? expectedSourceObjectId, string? expectedSourceVersion, CancellationToken cancellationToken = default) =>
        MoveAsync(oldPath, newPath, cancellationToken);

    /// <summary>The stable backend object/directory identifier for an existing directory at <paramref name="vaultPath"/>, or null when missing/unsupported.</summary>
    Task<string?> DirectoryObjectIdAsync(string vaultPath, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// Copies a file or folder inside the drive on the cloud's side; false when the source is gone. The destination must not exist.
    /// </summary>
    Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(Loc.T("このドライブではコピーできません。"));

    /// <summary>A file as the vault has it now (not as last seen), or null.</summary>
    Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the underlying drive root is confirmed read-only (e.g. a view-only shared folder or the in-memory demo drive).
    /// Returns <see langword="true"/> only when read-only access is confirmed; defaults to <see langword="false"/>.
    /// </summary>
    Task<bool> IsReadOnlyAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Drops idle read-ahead buffers held by the backend so RAM and sessions are freed promptly.</summary>
    void DropIdleReadAhead() { }

    /// <summary>
    /// The cleartext directories changed elsewhere since the last call, when the storage can tell (Google Drive's
    /// change feed); null when it cannot, and every known directory is looked at again.
    /// </summary>
    Task<IReadOnlyCollection<string>?> ChangedDirectoriesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<string>?>(null);
}
