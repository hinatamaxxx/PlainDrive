using CryptDrive.Google;
using CryptDrive.Vault;
using CryptDrive.Windows;

namespace CryptDrive.Upload;

/// <summary>
/// Passwordless 1-click connection state manager for <see cref="VaultProfile"/> drives.
/// Replaces the former Cryptomator key unlock store while preserving the battle-tested
/// <see cref="Changed"/> and <see cref="Locking"/> lifecycle hooks used by bridges, transfers, and Explorer.
/// </summary>
public static class NativeUnlock
{
    /// <summary>Drives explicitly disconnected in this session.</summary>
    private static readonly HashSet<string> Locked = new(StringComparer.Ordinal);

    /// <summary>Drives explicitly connected in this session (overrides a stale profile snapshot with Disconnected=true).</summary>
    private static readonly HashSet<string> ExplicitlyConnected = new(StringComparer.Ordinal);

    /// <summary>Drives suspended because their Google account signed out or requires re-authentication.</summary>
    private static readonly HashSet<string> AccountHeld = new(StringComparer.Ordinal);

    /// <summary>Drives suspended in memory because the Microsoft Store license is unavailable or revoked (non-persistent).</summary>
    private static readonly HashSet<string> LicenseHeld = new(StringComparer.Ordinal);

    private static readonly Dictionary<string, int> Epochs = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    /// <summary>Raised when a drive's connection state changed (argument: drive ID).</summary>
    public static event Action<string>? Changed;

    /// <summary>Raised just before a drive disconnects (argument: drive ID) so active transfers cancel and opened temp files clean up.</summary>
    public static event Action<string>? Locking;

    public static int Epoch(string vaultId)
    {
        lock (Gate) return Epochs.GetValueOrDefault(vaultId);
    }

    private static void MoveEpoch(string vaultId) => Epochs[vaultId] = Epochs.GetValueOrDefault(vaultId) + 1;

    /// <summary>True when <paramref name="vault"/> is currently connected and eligible to mount/browse.</summary>
    public static bool IsConnected(VaultProfile vault)
    {
        if (vault is null) return false;
        if (!StoreLicense.IsLicensed && !DemoVault.IsAllowed(vault)) return false;
        if (VaultStorage.IsUnsupportedCloud(vault.EncryptedFolder)) return false;

        lock (Gate)
        {
            if (Locked.Contains(vault.Id) || AccountHeld.Contains(vault.Id) || LicenseHeld.Contains(vault.Id)) return false;
        }

        if (VaultStorage.IsGoogleDrive(vault.EncryptedFolder) && !DriveBackendFactory.HasRegisteredForTesting(vault.EncryptedFolder))
            return VaultAccounts.ActiveSession(vault) is not null;

        return true;
    }

    /// <summary>Alias for <see cref="IsConnected(VaultProfile)"/>.</summary>
    public static bool IsUnlocked(VaultProfile vault) => IsConnected(vault);

    /// <summary>Alias for <see cref="IsConnected(VaultProfile)"/>.</summary>
    public static bool HasKeyInMemory(VaultProfile vault) => IsConnected(vault);

    /// <summary>Whether the drive with <paramref name="vaultId"/> is currently connected.</summary>
    public static bool HasKeyInMemory(string vaultId)
    {
        if (string.IsNullOrEmpty(vaultId)) return false;
        if (string.Equals(vaultId, DemoVault.VaultId, StringComparison.Ordinal))
        {
            lock (Gate) return !Locked.Contains(vaultId) && !AccountHeld.Contains(vaultId);
        }
        var profile = AppSettings.Load().Vaults.FirstOrDefault(v => string.Equals(v.Id, vaultId, StringComparison.Ordinal));
        if (profile is not null) return IsConnected(profile);
        if (!StoreLicense.IsLicensed) return false;
        lock (Gate) return ExplicitlyConnected.Contains(vaultId) && !Locked.Contains(vaultId) && !AccountHeld.Contains(vaultId) && !LicenseHeld.Contains(vaultId);
    }

    /// <summary>Always false unless explicitly locked/forgotten in this session; persisted Disconnected is ignored under always-connected policy.</summary>
    public static bool IsLockedThisSession(VaultProfile vault)
    {
        lock (Gate) return Locked.Contains(vault.Id);
    }

    /// <summary>Whether the drive is waiting for its Google account to sign back in.</summary>
    public static bool IsAccountHeld(VaultProfile vault)
    {
        lock (Gate) return AccountHeld.Contains(vault.Id);
    }

    /// <summary>Whether the drive is temporarily suspended in memory due to missing license.</summary>
    public static bool IsLicenseHeld(VaultProfile vault)
    {
        lock (Gate) return LicenseHeld.Contains(vault.Id);
    }

    /// <summary>1-click connect: clears disconnected state, persists <c>Disconnected = false</c>, and notifies bridges.</summary>
    public static bool Connect(VaultProfile vault)
    {
        ArgumentNullException.ThrowIfNull(vault);
        if (!StoreLicense.IsLicensed && !DemoVault.IsAllowed(vault)) return false;
        if (VaultStorage.IsUnsupportedCloud(vault.EncryptedFolder)) return false;
        if (VaultStorage.IsGoogleDrive(vault.EncryptedFolder)
            && !DriveBackendFactory.HasRegisteredForTesting(vault.EncryptedFolder)
            && VaultAccounts.ActiveSession(vault) is null)
        {
            return false;
        }

        lock (Gate)
        {
            Locked.Remove(vault.Id);
            AccountHeld.Remove(vault.Id);
            LicenseHeld.Remove(vault.Id);
            ExplicitlyConnected.Add(vault.Id);
            MoveEpoch(vault.Id);
        }

        PersistDisconnectedFlag(vault.Id, disconnected: false);
        Changed?.Invoke(vault.Id);
        return true;
    }

    /// <summary>1-click disconnect: notifies <see cref="Locking"/>, marks disconnected, persists <c>Disconnected = true</c>, and notifies bridges.</summary>
    public static void Disconnect(VaultProfile vault)
    {
        ArgumentNullException.ThrowIfNull(vault);
        Locking?.Invoke(vault.Id);
        lock (Gate)
        {
            Locked.Add(vault.Id);
            ExplicitlyConnected.Remove(vault.Id);
            MoveEpoch(vault.Id);
        }
        PersistDisconnectedFlag(vault.Id, disconnected: true);
        Changed?.Invoke(vault.Id);
    }

    /// <summary>Alias for <see cref="Disconnect(VaultProfile)"/>.</summary>
    public static void Lock(VaultProfile vault, bool persistDisconnected = true)
    {
        ArgumentNullException.ThrowIfNull(vault);
        Locking?.Invoke(vault.Id);
        lock (Gate)
        {
            Locked.Add(vault.Id);
            ExplicitlyConnected.Remove(vault.Id);
            MoveEpoch(vault.Id);
        }
        if (persistDisconnected)
            PersistDisconnectedFlag(vault.Id, disconnected: true);
        Changed?.Invoke(vault.Id);
    }

    /// <summary>Disconnects all drives in 1 click.</summary>
    public static void DisconnectAll(IEnumerable<VaultProfile> vaults) => LockAll(vaults, persistDisconnected: true);

    /// <summary>Alias for <see cref="DisconnectAll(IEnumerable{VaultProfile})"/>.</summary>
    public static void LockAll(IEnumerable<VaultProfile> vaults, bool persistDisconnected = true)
    {
        var listed = vaults.DistinctBy(v => v.Id, StringComparer.Ordinal).ToList();
        var ids = listed.Select(v => v.Id).ToList();
        foreach (var id in ids) Locking?.Invoke(id);

        lock (Gate)
        {
            foreach (var id in ids)
            {
                Locked.Add(id);
                ExplicitlyConnected.Remove(id);
                MoveEpoch(id);
            }
        }

        if (persistDisconnected && ids.Count > 0)
            PersistDisconnectedFlags(ids, disconnected: true);

        foreach (var id in ids) Changed?.Invoke(id);
    }

    /// <summary>Disconnects a subset of drives.</summary>
    public static void LockMany(IEnumerable<VaultProfile> vaults, bool persistDisconnected = true)
    {
        foreach (var vault in vaults.DistinctBy(v => v.Id, StringComparer.Ordinal).ToList())
            Lock(vault, persistDisconnected);
    }

    /// <summary>Removes a drive from memory state when it is deleted or removed from this PC.</summary>
    public static void Forget(VaultProfile vault)
    {
        ArgumentNullException.ThrowIfNull(vault);
        Locking?.Invoke(vault.Id);
        lock (Gate)
        {
            Locked.Add(vault.Id);
            ExplicitlyConnected.Remove(vault.Id);
            AccountHeld.Remove(vault.Id);
            LicenseHeld.Remove(vault.Id);
            MoveEpoch(vault.Id);
        }
        Changed?.Invoke(vault.Id);
    }

    /// <summary>
    /// Suspends drives belonging to a Google account that just signed out or needs re-auth,
    /// without changing the user's persisted <see cref="VaultProfile.Disconnected"/> preference.
    /// </summary>
    public static void SuspendForAccount(IEnumerable<VaultProfile> vaults, GoogleAccountKey? account = null)
    {
        var ids = vaults.Select(v => v.Id).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in ids) Locking?.Invoke(id);
        lock (Gate)
        {
            foreach (var id in ids)
            {
                AccountHeld.Add(id);
                MoveEpoch(id);
            }
        }
        foreach (var id in ids) Changed?.Invoke(id);
    }

    /// <summary>Releases account-level hold when the Google account signs back in.</summary>
    public static void ReleaseAccountHold(IEnumerable<VaultProfile> vaults)
    {
        var released = new List<string>();
        lock (Gate)
        {
            foreach (var vault in vaults)
                if (AccountHeld.Remove(vault.Id)) released.Add(vault.Id);
        }
        foreach (var id in released) Changed?.Invoke(id);
    }

    /// <summary>
    /// Suspends non-demo drives in memory when the Store license is unavailable or revoked,
    /// without persisting <see cref="VaultProfile.Disconnected"/> = true to settings.json.
    /// </summary>
    public static void SuspendForLicense(IEnumerable<VaultProfile> vaults)
    {
        var ids = vaults.Where(v => v.Id != DemoVault.VaultId).Select(v => v.Id).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in ids) Locking?.Invoke(id);
        lock (Gate)
        {
            foreach (var id in ids)
            {
                LicenseHeld.Add(id);
                MoveEpoch(id);
            }
        }
        foreach (var id in ids) Changed?.Invoke(id);
    }

    /// <summary>
    /// Releases all license-level holds once a valid Store license is verified and notifies listeners
    /// for all registered active non-demo drives (even if <see cref="LicenseHeld"/> was empty at startup).
    /// </summary>
    public static void ReleaseLicenseHold(IEnumerable<VaultProfile>? vaults = null)
    {
        var notifyIds = new HashSet<string>(StringComparer.Ordinal);
        lock (Gate)
        {
            foreach (var id in LicenseHeld) notifyIds.Add(id);
            LicenseHeld.Clear();
        }
        var candidates = vaults;
        if (candidates is null)
        {
            var settings = AppSettings.Load();
            if (!settings.Unread) candidates = settings.Vaults;
        }
        if (candidates is not null)
        {
            foreach (var vault in candidates)
            {
                if (vault is not null && !string.IsNullOrEmpty(vault.Id) && vault.Id != DemoVault.VaultId && IsConnected(vault))
                    notifyIds.Add(vault.Id);
            }
        }
        foreach (var id in notifyIds) Changed?.Invoke(id);
    }

    /// <summary>No-op kept for startup hook compatibility (no encrypted metadata to warm up).</summary>
    public static Task WarmUpAsync(IEnumerable<VaultProfile> vaults) => Task.CompletedTask;

    /// <summary>For tests: clears session-only connection flags for a single drive.</summary>
    internal static void ForgetSessionForTesting(VaultProfile vault)
    {
        lock (Gate)
        {
            Locked.Remove(vault.Id);
            ExplicitlyConnected.Remove(vault.Id);
            AccountHeld.Remove(vault.Id);
            LicenseHeld.Remove(vault.Id);
        }
    }

    /// <summary>For tests: clears all in-memory connection state.</summary>
    internal static void ResetForTesting()
    {
        lock (Gate)
        {
            Locked.Clear();
            ExplicitlyConnected.Clear();
            AccountHeld.Clear();
            LicenseHeld.Clear();
            Epochs.Clear();
        }
    }

    private static void PersistDisconnectedFlag(string vaultId, bool disconnected) =>
        PersistDisconnectedFlags([vaultId], disconnected);

    private static void PersistDisconnectedFlags(IReadOnlyCollection<string> vaultIds, bool disconnected)
    {
        try
        {
            var idSet = new HashSet<string>(vaultIds, StringComparer.Ordinal);
            var current = AppSettings.Load();
            if (current.Unread) return;
            if (!current.Vaults.Any(v => idSet.Contains(v.Id) && v.Disconnected != disconnected)) return;

            AppSettings.Update(settings =>
            {
                var changed = false;
                var updated = new List<VaultProfile>(settings.Vaults.Count);
                foreach (var item in settings.Vaults)
                {
                    if (idSet.Contains(item.Id) && item.Disconnected != disconnected)
                    {
                        updated.Add(item with { Disconnected = disconnected });
                        changed = true;
                    }
                    else
                    {
                        updated.Add(item);
                    }
                }
                return changed ? settings with { Vaults = updated } : settings;
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not persist drive connection state: {AppLog.Describe(error)}");
        }
    }
}
