using System.Collections.Concurrent;
using CryptDrive.Google;
using CryptDrive.Vault;

namespace CryptDrive.Upload;

/// <summary>Live presence of a Google Drive vault folder observed via <see cref="DriveApi.GetIncludingTrashAsync"/>.</summary>
public enum VaultCloudPresence
{
    Unknown,
    Available,
    InTrash,
    Missing
}

/// <summary>
/// Tracks whether each registered Google Drive vault folder is currently available, in Google Drive's trash, or missing,
/// so the UI exits the infinite connecting spinner and automatically recovers once the user restores it from Trash.
/// </summary>
public static class VaultCloudStatus
{
    private sealed record StateEntry(string Scope, VaultCloudPresence Presence, long CheckedAtTicks);

    private static readonly ConcurrentDictionary<string, StateEntry> States = new(StringComparer.Ordinal);

    /// <summary>Raised whenever any vault's recorded cloud presence changes.</summary>
    public static event Action? Changed;

    public static string AccountScope(GoogleAccountSession? session) =>
        session is null ? ""
        : session.Identity.HasSubject || session.Identity.NormalizedEmail.Length > 0
            ? session.Identity.CursorId
            : session.Key.Value;

    private static string ScopeOf(string? accountKey, string? encryptedFolder) =>
        $"{accountKey ?? ""}\n{encryptedFolder ?? ""}";

    public static VaultCloudPresence For(string vaultId) =>
        string.IsNullOrEmpty(vaultId) ? VaultCloudPresence.Unknown
        : States.TryGetValue(vaultId, out var entry) ? entry.Presence : VaultCloudPresence.Unknown;

    public static VaultCloudPresence For(VaultProfile vault, string? accountKey = null)
    {
        if (vault is null || string.IsNullOrEmpty(vault.Id)) return VaultCloudPresence.Unknown;
        if (!States.TryGetValue(vault.Id, out var entry)) return VaultCloudPresence.Unknown;
        if (entry.Scope.Length == 0) return entry.Presence;
        var expectedScope = ScopeOf(accountKey, vault.EncryptedFolder);
        return string.Equals(entry.Scope, expectedScope, StringComparison.Ordinal)
            ? entry.Presence
            : VaultCloudPresence.Unknown;
    }

    public static bool NeedsProbe(VaultProfile vault, string? accountKey, TimeSpan retryAfter)
    {
        if (vault is null || string.IsNullOrEmpty(vault.Id)) return false;
        if (!States.TryGetValue(vault.Id, out var entry)) return true;
        var scope = ScopeOf(accountKey, vault.EncryptedFolder);
        if (entry.Scope.Length > 0 && !string.Equals(entry.Scope, scope, StringComparison.Ordinal))
            return true;
        if (entry.Presence == VaultCloudPresence.Unknown)
            return true;
        if (entry.Presence is VaultCloudPresence.InTrash or VaultCloudPresence.Missing)
            return Environment.TickCount64 - entry.CheckedAtTicks >= (long)retryAfter.TotalMilliseconds;
        return false;
    }

    public static void Set(string vaultId, VaultCloudPresence presence)
    {
        if (string.IsNullOrEmpty(vaultId)) return;
        var previous = States.TryGetValue(vaultId, out var current) ? current.Presence : VaultCloudPresence.Unknown;
        States[vaultId] = new StateEntry("", presence, Environment.TickCount64);
        if (previous != presence)
            Changed?.Invoke();
    }

    public static void Set(VaultProfile vault, string? accountKey, VaultCloudPresence presence)
    {
        if (vault is null || string.IsNullOrEmpty(vault.Id)) return;
        var scope = ScopeOf(accountKey, vault.EncryptedFolder);
        var now = Environment.TickCount64;
        var previous = States.TryGetValue(vault.Id, out var current) ? current : null;
        States[vault.Id] = new StateEntry(scope, presence, now);
        if (previous is null || previous.Presence != presence || !string.Equals(previous.Scope, scope, StringComparison.Ordinal))
            Changed?.Invoke();
    }

    private static void RecordProbed(VaultProfile vault, string? accountKey, VaultCloudPresence presence)
    {
        if (string.IsNullOrEmpty(vault.Id)) return;
        var scope = ScopeOf(accountKey, vault.EncryptedFolder);
        var now = Environment.TickCount64;

        if (presence == VaultCloudPresence.Unknown)
        {
            // Never clobber an already-confirmed state for the same scope on transient network/auth errors.
            if (States.TryGetValue(vault.Id, out var existing)
                && string.Equals(existing.Scope, scope, StringComparison.Ordinal)
                && existing.Presence != VaultCloudPresence.Unknown)
            {
                States[vault.Id] = existing with { CheckedAtTicks = now };
            }
            return;
        }

        // Verify the vault is still registered with the same EncryptedFolder before recording a confirmed result.
        var settings = AppSettings.Load();
        if (!settings.Unread && !settings.Vaults.Any(v => v.Id == vault.Id && string.Equals(v.EncryptedFolder, vault.EncryptedFolder, StringComparison.Ordinal)))
            return;

        var previous = States.TryGetValue(vault.Id, out var current) ? current : null;
        States[vault.Id] = new StateEntry(scope, presence, now);
        if (previous is null || previous.Presence != presence || !string.Equals(previous.Scope, scope, StringComparison.Ordinal))
            Changed?.Invoke();
    }

    public static void Clear(string vaultId)
    {
        if (string.IsNullOrEmpty(vaultId)) return;
        if (States.TryRemove(vaultId, out var previous) && previous.Presence != VaultCloudPresence.Unknown)
            Changed?.Invoke();
    }

    internal static void ResetForTesting()
    {
        var hadAny = !States.IsEmpty;
        States.Clear();
        if (hadAny) Changed?.Invoke();
    }

    /// <summary>
    /// Full probe for a Google Drive folder: checks folder existence and trashed state via
    /// <see cref="DriveApi.GetIncludingTrashAsync"/> (delegates directly to <see cref="ProbeFolderAsync"/>).
    /// Returns <see cref="VaultCloudPresence.Unknown"/> on transient network/auth errors.
    /// </summary>
    public static Task<VaultCloudPresence> ProbeAsync(DriveApi api, string rootId, CancellationToken ct = default) =>
        ProbeFolderAsync(api, rootId, ct);

    /// <summary>
    /// Lightweight periodic probe for an already-mounted Google Drive vault folder: checks
    /// <see cref="DriveApi.GetIncludingTrashAsync"/> only (1 API call every 30s).
    /// </summary>
    public static async Task<VaultCloudPresence> ProbeFolderAsync(DriveApi api, string rootId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootId)) return VaultCloudPresence.Missing;
        try
        {
            var item = await api.GetIncludingTrashAsync(rootId, ct).ConfigureAwait(false);
            if (item is null || !item.IsFolder) return VaultCloudPresence.Missing;
            return item.Trashed ? VaultCloudPresence.InTrash : VaultCloudPresence.Available;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException or GoogleSignInRequiredException or GoogleSessionChangedException || Cancellation.IsTimeout(error, ct))
        {
            return VaultCloudPresence.Unknown;
        }
    }

    /// <summary>Probes a Google Drive vault and records the resulting confirmed <see cref="VaultCloudPresence"/> for <paramref name="vault"/>.</summary>
    public static async Task<VaultCloudPresence> ProbeAndRecordAsync(VaultProfile vault, GoogleAccountSession session, CancellationToken ct = default)
    {
        if (!VaultStorage.IsGoogleDrive(vault.EncryptedFolder) || VaultStorage.IsRegistered(vault.EncryptedFolder))
            return VaultCloudPresence.Unknown;
        var rootId = VaultStorage.GoogleDriveFolderId(vault.EncryptedFolder);
        var presence = await ProbeAsync(session.Api, rootId, ct).ConfigureAwait(false);
        RecordProbed(vault, AccountScope(session), presence);
        return presence;
    }

    /// <summary>Lightweight folder-only probe for a live mounted Google Drive vault that records confirmed results without clobbering state on transient errors.</summary>
    public static async Task<VaultCloudPresence> ProbeFolderAndRecordAsync(VaultProfile vault, GoogleAccountSession session, CancellationToken ct = default)
    {
        if (!VaultStorage.IsGoogleDrive(vault.EncryptedFolder) || VaultStorage.IsRegistered(vault.EncryptedFolder))
            return VaultCloudPresence.Unknown;
        var rootId = VaultStorage.GoogleDriveFolderId(vault.EncryptedFolder);
        var presence = await ProbeFolderAsync(session.Api, rootId, ct).ConfigureAwait(false);
        RecordProbed(vault, AccountScope(session), presence);
        return presence;
    }
}
