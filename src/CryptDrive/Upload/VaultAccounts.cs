using System.Collections.Concurrent;
using CryptDrive.Google;

namespace CryptDrive.Upload;

/// <summary>
/// The Google account a vault belongs to, as one snapshot of the accounts resolves it (Fable §5.5): its account signed
/// in (<see cref="Bound"/>), there but waiting (signing in again, its record unread, being signed out:
/// <see cref="Waiting"/>), not on this PC (<see cref="SignedOut"/>), or not known yet (<see cref="Unresolved"/>: a vault
/// of an earlier version that recorded no account, while several accounts are signed in and none was proven its own).
/// </summary>
public abstract record VaultAccount
{
    public sealed record Bound(GoogleAccountSession Session) : VaultAccount;
    public sealed record Waiting(GoogleAccountSession Session) : VaultAccount;
    public sealed record SignedOut(GoogleAccountIdentity Identity) : VaultAccount;
    public sealed record Unresolved : VaultAccount;
    public sealed record NotGoogle : VaultAccount;
}

/// <summary>The vault's account is not known yet (③): nothing is opened with any account's sign-in.</summary>
public sealed class VaultAccountUnresolvedException() : IOException(Loc.T("所属アカウント未確認（このドライブがある Google アカウントを追加してください）"));

/// <summary>
/// Which Google account each vault is opened with (案A): never "the account signed in now" (there are several), always
/// the vault's own, pinned when an operation starts (Fable M-6, Sol P1-9). The vault's location string stays
/// "googledrive:&lt;folder id&gt;" (Fable M-10): the account is the profile's (<see cref="VaultProfile.AccountEmail"/>,
/// <see cref="VaultProfile.AccountSub"/>).
/// </summary>
public static class VaultAccounts
{
    /// <summary>The account recorded for the vault (null: none, a vault of an earlier version).</summary>
    public static GoogleAccountIdentity? Recorded(VaultProfile vault)
    {
        var email = (vault.AccountEmail ?? "").Trim();
        var sub = (vault.AccountSub ?? "").Trim();
        return email.Length > 0 || sub.Length > 0 ? new GoogleAccountIdentity(sub.Length > 0 ? sub : null, email) : null;
    }

    public static VaultAccount Resolve(VaultProfile vault) => Resolve(vault, GoogleAccounts.Current.Sessions);

    /// <summary>
    /// The vault's account among <paramref name="sessions"/> (one snapshot for a whole page: it never changes half way).
    /// A vault that recorded none is the only account's of this PC (the single-account case of every earlier version:
    /// no other sign-in exists that could be used for it), unless a look in that account's Drive found its folder is not
    /// there; with several accounts it is the one a look found it in (<see cref="ProbeLegacyAsync"/>), else unresolved.
    /// </summary>
    public static VaultAccount Resolve(VaultProfile vault, IReadOnlyList<GoogleAccountSession> sessions)
    {
        if (!Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder)) return new VaultAccount.NotGoogle();
        var known = sessions.Where(session => session.State is not (GoogleAccountState.Removed or GoogleAccountState.Unread)).ToList();
        if (Recorded(vault) is { } wanted)
        {
            static bool Matches(GoogleAccountSession session, GoogleAccountIdentity target) =>
                target.HasSubject
                    ? session.Identity.SameSubject(target)
                    : session.Identity.SameEmail(target) || session.LegacyEmail is { } legacy && legacy == target.NormalizedEmail;
            // Post-audit P0-1a: a vault bound to a subject is that subject's only (never an account of the same address
            // whose subject is unknown or another). A vault of an earlier version that recorded an address only is the
            // account of that address (signed in again since, its subject proven by Google, or migrated from the
            // single-slot sign-in: its lineage), only while exactly one account has it; its subject is then recorded
            // once the vault is reached with it (BackfillAccountEmails), and pins it from then on.
            var owners = known.Where(session => Matches(session, wanted)).Take(2).ToArray();
            if (owners is [var own]) return At(own);
            // P1-5b: if the recorded account matches an Unread session (transiently unreadable record, identity kept),
            // return Waiting rather than SignedOut so Explorer SyncRoot is not torn down and no duplicate "未ログイン" card appears.
            if (owners.Length == 0
                && sessions.Where(session => session.State == GoogleAccountState.Unread && Matches(session, wanted)).Take(2).ToArray() is [var unread])
            {
                return At(unread);
            }
            return new VaultAccount.SignedOut(wanted);
        }
        if (Probed.TryGetValue(vault.EncryptedFolder, out var probed) && known.FirstOrDefault(session => session.Key == probed) is { } found) return At(found);
        if (known.Count == 1 && sessions.Count == 1 && !Invisible.ContainsKey((vault.EncryptedFolder, known[0].Key))) return At(known[0]);
        return new VaultAccount.Unresolved();
    }

    /// <summary>
    /// A session as a vault's account: signed in (bound), being signed out or gone (signed out: its bridge is no longer
    /// wanted from the moment the sign-out begins, so it is disconnected and drained before the grant goes, post-audit
    /// P0-2a), or waiting (a sign-in again needed, its record unread).
    /// </summary>
    private static VaultAccount At(GoogleAccountSession session) => session.State switch
    {
        GoogleAccountState.Active => new VaultAccount.Bound(session),
        GoogleAccountState.SigningOut or GoogleAccountState.Removed => new VaultAccount.SignedOut(session.Identity),
        _ => new VaultAccount.Waiting(session)
    };

    /// <summary>
    /// Whether two recorded accounts of one vault are the same account (by subject when both have one; otherwise by
    /// address: an address recorded first and its subject filled in later is no change).
    /// </summary>
    public static bool SameRecordedAccount(GoogleAccountIdentity before, GoogleAccountIdentity after) =>
        before.HasSubject && after.HasSubject ? before.SameSubject(after) : before.SameEmail(after);

    /// <summary>The account signed in for the vault, or null (not Google Drive, signed out, waiting, unresolved).</summary>
    public static GoogleAccountSession? ActiveSession(VaultProfile vault) => Resolve(vault) is VaultAccount.Bound bound ? bound.Session : null;

    /// <summary>
    /// The account signed in that a running bridge reaches its vault with (null: none), resolved with the account the
    /// settings saved last record for the vault (<see cref="Live"/>), never with the profile the bridge started with
    /// (Fable V-2): a vault of an earlier version started with no account, then recorded (BackfillAccountEmails), keeps
    /// its account when a second one is added (its bridge is not started again for an account filled in,
    /// <see cref="Windows.TrayApplication.AccountChanged"/>).
    /// </summary>
    public static GoogleAccountSession? BridgeSession(VaultProfile started, IReadOnlyList<GoogleAccountSession>? sessions = null) =>
        Resolve(Live(started), sessions ?? GoogleAccounts.Current.Sessions) is VaultAccount.Bound bound ? bound.Session : null;

    /// <summary>
    /// <paramref name="started"/> with the account the settings saved last record for the same vault (the same id at the
    /// same physical root); itself when the vault is no longer on the list.
    /// </summary>
    internal static VaultProfile Live(VaultProfile started)
    {
        if (started.EncryptedFolder.Length == 0) return started;
        return KnownVaults(started.EncryptedFolder)?.FirstOrDefault(saved => saved.Id == started.Id) is { } saved
            ? started with { AccountEmail = saved.AccountEmail, AccountSub = saved.AccountSub }
            : started;
    }

    /// <summary>The vaults of an account (recorded with it, or resolved to it).</summary>
    public static IReadOnlyList<VaultProfile> Of(GoogleAccountSession session, IEnumerable<VaultProfile> vaults, IReadOnlyList<GoogleAccountSession>? sessions = null)
    {
        sessions ??= GoogleAccounts.Current.Sessions;
        return vaults.Where(vault => Resolve(vault, sessions) is VaultAccount.Bound bound && bound.Session == session
                                     || Resolve(vault, sessions) is VaultAccount.Waiting waiting && waiting.Session == session).ToList();
    }

    // ---------------------------------------------------------------- the storage's account

    /// <summary>
    /// The account a registered vault's storage is opened with (post-audit P0-1b: the saved profile's binding is the
    /// authority, never a process-wide pin of its location), and whether the change feed's cursor kept for its folder
    /// alone (by earlier versions) may be taken over: only when the vault recorded this very account's verified subject
    /// (Fable E-8). Throws when the account is not signed in (<see cref="GoogleSignInRequiredException"/> naming it) or
    /// not known (<see cref="VaultAccountUnresolvedException"/>): another account's sign-in is never used.
    /// </summary>
    internal static (GoogleAccountSession Session, bool TrustRootOnlyCursor) ForProfile(VaultProfile vault, IReadOnlyList<GoogleAccountSession>? sessions = null) =>
        Resolve(vault, sessions ?? GoogleAccounts.Current.Sessions) switch
        {
            VaultAccount.Bound bound => (bound.Session, Recorded(vault) is { } recorded && recorded.SameSubject(bound.Session.Identity)),
            VaultAccount.Waiting waiting => throw new GoogleSignInRequiredException(waiting.Session.Key, waiting.Session.Email),
            VaultAccount.SignedOut signedOut => throw new GoogleSignInRequiredException(null, signedOut.Identity.Email),
            _ => throw new VaultAccountUnresolvedException()
        };

    /// <summary>
    /// The account a location's storage is opened with (<see cref="Vault.VaultStorage.Open(string)"/>): the saved profile
    /// of that physical root (<see cref="ForProfile"/>); two profiles of one root are unresolved (post-audit P0-1b). A
    /// location of no vault on the list: only the only account of this PC, as every earlier version did; an operation
    /// that made or found a folder in one account's Drive opens it with that account explicitly
    /// (<see cref="Vault.VaultStorage.Open(string, GoogleAccountSession)"/>).
    /// </summary>
    public static (GoogleAccountSession Session, bool TrustRootOnlyCursor) ForLocation(string location)
    {
        var sessions = GoogleAccounts.Current.Sessions;
        var vaults = KnownVaults(location);
        // P1-5a: fail closed when settings.json could not be read (vaults is null) so an unbound folder ID never
        // receives the sole active session's OAuth token.
        if (vaults is null || vaults.Count > 1) throw new VaultAccountUnresolvedException();
        if (vaults.Count == 0)
        {
            var active = sessions.Where(session => session.State != GoogleAccountState.Removed).ToList();
            if (!GoogleAccounts.Current.AnyUnread && active.Count == 1 && active[0].IsActive) return (active[0], false);
            if (!GoogleAccounts.Current.AnyUnread && active.Count == 0) throw new GoogleSignInRequiredException();
            throw new VaultAccountUnresolvedException();
        }
        return ForProfile(vaults[0], sessions);
    }

    /// <summary>The vaults last read from the settings, by physical root (kept by every read and change of the settings).</summary>
    private static volatile IReadOnlyDictionary<string, VaultProfile[]>? _known;

    /// <summary>Keeps the vaults read from the settings, so opening a storage does not read the settings file again.</summary>
    internal static void Remember(IEnumerable<VaultProfile> vaults) =>
        _known = vaults.Where(vault => vault.EncryptedFolder.Length > 0).GroupBy(vault => Vault.VaultStorage.RootKey(vault.EncryptedFolder), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);

    /// <summary>
    /// The saved profiles of a physical root (the same Drive folder however its location is written), or null when
    /// settings.json could not be read and no remembered entry exists for this root (fail closed, P1-5a).
    /// </summary>
    internal static IReadOnlyList<VaultProfile>? KnownVaults(string location)
    {
        if (_known?.TryGetValue(Vault.VaultStorage.RootKey(location), out var known) == true) return known;
        // (not among the vaults read last: read again, the settings may have changed meanwhile)
        var settings = AppSettings.Load();
        if (settings.Unread) return null;
        return settings.Vaults.Where(item => Vault.VaultStorage.SameRoot(item.EncryptedFolder, location)).ToList();
    }

    // ---------------------------------------------------------------- the vaults of earlier versions (no account recorded)

    /// <summary>Locations proven to be in one account's Drive (by a look), until the account is recorded in the settings.</summary>
    private static readonly ConcurrentDictionary<string, GoogleAccountKey> Probed = new(StringComparer.Ordinal);
    /// <summary>Locations an account was asked about and does not see (404).</summary>
    private static readonly ConcurrentDictionary<(string Location, GoogleAccountKey Account), byte> Invisible = new();
    /// <summary>When each location was last looked for (not asked again within <see cref="ProbeEvery"/>).</summary>
    private static readonly ConcurrentDictionary<string, DateTime> LastProbe = new(StringComparer.Ordinal);
    private static readonly TimeSpan ProbeEvery = TimeSpan.FromMinutes(2);

    /// <summary>For the tests: what an account answers for a folder id instead of Drive (true: it sees it and owns it; false: 404; null: no answer; an exception: ③).</summary>
    internal static Func<GoogleAccountSession, string, CancellationToken, Task<(bool Visible, bool? OwnedByMe)>>? ProbeForTesting { get; set; }

    /// <summary>
    /// Looks for the folders of the vaults that recorded no account in every account signed in (files.get, three-valued:
    /// seen / 404 / no answer), and records the account where it is certain (Fable §5.5): seen by exactly one account
    /// with no account unanswered; seen by several, the one that owns it. Anything uncertain records nothing and is asked
    /// again later. Returns the vaults whose account was recorded (the settings are written here).
    /// </summary>
    public static async Task<IReadOnlyList<VaultProfile>> ProbeLegacyAsync(IReadOnlyList<VaultProfile> vaults, CancellationToken token, bool force = false)
    {
        var sessions = GoogleAccounts.Current.Sessions;
        var active = sessions.Where(session => session.State == GoogleAccountState.Active).ToList();
        if (active.Count == 0) return [];
        // P1-5c: if any account on this PC cannot be probed right now (NeedsReauth / Unread), treat the probe as
        // incomplete so a shared legacy vault is never permanently misbound to a collaborator session.
        var hasUnprobedAccount = GoogleAccounts.Current.AnyUnread || sessions.Any(session => session.State is GoogleAccountState.NeedsReauth or GoogleAccountState.Unread);
        var found = new Dictionary<string, GoogleAccountSession>(StringComparer.Ordinal);
        foreach (var vault in vaults.Where(vault => Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder) && Recorded(vault) is null))
        {
            var now = DateTime.UtcNow;
            if (!force && LastProbe.TryGetValue(vault.EncryptedFolder, out var last) && now - last < ProbeEvery) continue;
            LastProbe[vault.EncryptedFolder] = now;
            var folderId = Vault.VaultStorage.GoogleDriveFolderId(vault.EncryptedFolder);
            var seen = new List<(GoogleAccountSession Session, bool? OwnedByMe)>();
            var unknown = hasUnprobedAccount;
            foreach (var session in active)
            {
                try
                {
                    var (visible, owned) = ProbeForTesting is { } probe ? await probe(session, folderId, token).ConfigureAwait(false) : await AskAsync(session, folderId, token).ConfigureAwait(false);
                    if (visible) seen.Add((session, owned));
                    else Invisible[(vault.EncryptedFolder, session.Key)] = 0;
                }
                catch (Exception error) when (error is IOException or HttpRequestException || error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    unknown = true;
                }
            }
            GoogleAccountSession? owner = seen.Count == 1 && !unknown ? seen[0].Session
                : seen.Count > 1 && seen.Where(answer => answer.OwnedByMe == true).ToList() is [var single] ? single.Session
                : null;
            if (owner is null) continue;
            Probed[vault.EncryptedFolder] = owner.Key;
            found[vault.Id] = owner;
        }
        if (found.Count == 0) return [];
        var recorded = new List<VaultProfile>();
        AppSettings.Update(settings => settings with
        {
            Vaults = settings.Vaults.Select(vault =>
            {
                if (!found.TryGetValue(vault.Id, out var owner) || Recorded(vault) is not null) return vault;
                var filled = vault with { AccountEmail = owner.Email, AccountSub = owner.Identity.Sub ?? "" };
                recorded.Add(filled);
                return filled;
            }).ToList()
        });
        return recorded;
    }

    private static async Task<(bool Visible, bool? OwnedByMe)> AskAsync(GoogleAccountSession session, string folderId, CancellationToken token)
    {
        var item = await session.Api.GetIncludingTrashAsync(folderId, token).ConfigureAwait(false);
        return item is { IsFolder: true } ? (true, item.OwnedByMe) : (false, null);
    }

    /// <summary>For the tests: what the looks found is forgotten.</summary>
    internal static void ForgetProbesForTesting()
    {
        Probed.Clear();
        Invisible.Clear();
        LastProbe.Clear();
    }
}
