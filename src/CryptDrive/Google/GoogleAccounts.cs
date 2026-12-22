using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CryptDrive.Windows;

namespace CryptDrive.Google;

// ==================================================================== identity

/// <summary>This PC's key of one Google account (opaque, a GUID's 32 hex digits): the name of its record file too.</summary>
public readonly record struct GoogleAccountKey(string Value)
{
    public static GoogleAccountKey New() => new(Guid.NewGuid().ToString("N"));

    public override string ToString() => Value;

    /// <summary>Whether a file name can be an account's key (only letters and digits: never a path).</summary>
    internal static bool IsValid(string value) => value.Length is > 0 and <= 64 && value.All(char.IsAsciiLetterOrDigit);
}

/// <summary>
/// Who a Google account is: its subject (<c>sub</c>, Google's id of the account, which never changes; null when it is
/// not known yet, a sign-in migrated from an earlier version) and its address (shown; it can change, and a recycled
/// address is another account). <see cref="Is"/> compares by subject when both have one, by the normalized address only
/// when neither has (post-audit P0-1a: one known subject and one unknown is never taken for the same principal);
/// <see cref="SameEmail"/> is the explicit address comparison for display, the command line and the vaults of earlier
/// versions that recorded an address only.
/// </summary>
public sealed record GoogleAccountIdentity(string? Sub, string Email)
{
    public string NormalizedEmail => Upload.VaultCatalog.NormalizedEmail(Email);

    /// <summary>Whether Google's subject of the account is known.</summary>
    public bool HasSubject => !string.IsNullOrWhiteSpace(Sub);

    /// <summary>The same address (normalized), whatever the subjects: never proof of one principal on its own.</summary>
    public bool SameEmail(GoogleAccountIdentity other) =>
        NormalizedEmail.Length != 0 && NormalizedEmail == other.NormalizedEmail;

    public bool Is(GoogleAccountIdentity other) =>
        HasSubject && other.HasSubject
            ? string.Equals(Sub, other.Sub, StringComparison.Ordinal)
            : !HasSubject && !other.HasSubject && SameEmail(other);

    /// <summary>Both subjects known and equal (the only proof that two identities are one principal).</summary>
    internal bool SameSubject(GoogleAccountIdentity other) =>
        HasSubject && other.HasSubject && string.Equals(Sub, other.Sub, StringComparison.Ordinal);

    /// <summary>The account as the change feed's cursor is kept for (Fable E-8): its subject, or its address.</summary>
    public string CursorId => Sub is { Length: > 0 } ? "sub:" + Sub : "email:" + NormalizedEmail;
}

/// <summary>Where an account's session is (Fable §5.4).</summary>
public enum GoogleAccountState
{
    /// <summary>Its record is there but cannot be read now (③): nothing is written over it, and it is read again.</summary>
    Unread,
    /// <summary>① Signed in: Drive can be used with it.</summary>
    Active,
    /// <summary>② Signing in again is needed (<see cref="NeedsReauthReason"/>); its record and vaults stay.</summary>
    NeedsReauth,
    /// <summary>Being signed out: no request goes out for it any more.</summary>
    SigningOut,
    /// <summary>Signed out: this session never becomes active again (a new sign-in is a new session).</summary>
    Removed
}

/// <summary>Why an account needs signing in again.</summary>
public enum NeedsReauthReason
{
    /// <summary><c>invalid_grant</c>: revoked, the password changed, a test app's seven days over.</summary>
    GrantRevoked,
    /// <summary>Its sign-in was given to another client than the one registered now (known without asking Google, E-3).</summary>
    ClientChanged,
    /// <summary>Google refused the client itself (<c>invalid_client</c>, deleted or its secret changed).</summary>
    ClientRejected
}

/// <summary>What changed of an account (raised with nothing held, from any thread: whoever shows it marshals).</summary>
public enum GoogleAccountChangeKind { Added, Restored, Refreshed, NeedsReauth, Unread, SigningOut, Removed, Reloaded }

/// <param name="Identity">
/// The account as it was when the change happened (post-audit P0-2b): a removal has already taken the session out of the
/// registry, so whoever purges its vaults' keys uses this, never a lookup afterwards.
/// </param>
public sealed record GoogleAccountChange(GoogleAccountKey Key, string Email, GoogleAccountChangeKind Kind, GoogleAccountState State, GoogleAccountIdentity? Identity = null);

// ==================================================================== the records (one sealed file per account)

/// <summary>One account's durable record (DPAPI, this Windows user): never more than one account in a file (Fable M-1).</summary>
/// <param name="LegacyEmail">
/// The normalized address of the single-slot sign-in of earlier versions this record's grant came from (post-audit P0-1a):
/// written with the migrated grant, or when that original subject-less record learns its subject from its own grant; kept
/// on the same principal's later sign-ins and refreshes. A vault that recorded that address only resolves to the account
/// carrying it. Null for a regular sign-in.
/// </param>
internal sealed record GoogleAccountRecord(GoogleAccountKey Key, string? Sub, string Email, string ClientId, string? RefreshToken, bool Revoked, long Rev, DateTime UpdatedUtc,
    string? LegacyEmail = null)
{
    public GoogleAccountIdentity Identity => new(Sub, Email);
}

/// <summary>
/// What a refresh was begun for (post-audit §6): the session's generation, the record's revision, the client and the grant.
/// Its answer is kept, in memory and on disk, only while all four are still what they were.
/// </summary>
internal readonly record struct RefreshOrigin(int Generation, long Revision, string ClientId, string Grant);

/// <summary>The three outcomes of reading a record (the three-valued verification principle).</summary>
internal enum AccountRecordRead { Missing, Read, Unread }

/// <summary>A record changed meanwhile (another process wrote it): nothing was written.</summary>
internal sealed class AccountRecordChangedException(GoogleAccountRecord? current) : IOException("The Google account's record changed meanwhile.")
{
    public GoogleAccountRecord? Current { get; } = current;
}

/// <summary>A record that is there and cannot be read now is never written over (Fable M-2).</summary>
internal sealed class AccountRecordUnreadException() : IOException(Loc.T("ログイン情報を読み込めません（再試行中…）"));

/// <summary>
/// The accounts' records: %LOCALAPPDATA%\CryptDrive\google-accounts\&lt;key&gt;.bin, one per account, each written with
/// <see cref="DurableFile"/> (DPAPI, flushed, swapped in) under the named mutex <c>Local\CryptDrive.GoogleAccounts</c>
/// (the command line's CryptDrive.exe and the running one write the same folder), with a revision that only grows.
/// </summary>
internal static class GoogleAccountStore
{
    internal const int Schema = 2;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes(AppBrand.Name + " Google account v2");
    private const string MutexName = AppBrand.GoogleAccountsMutexName;

    /// <summary>For the tests: the folder every test's records go to (never this PC's own).</summary>
    internal static string? AllTestsFolder { get; set; }

    public static string DefaultFolder => AllTestsFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName, "google-accounts");

    public static string PathOf(string folder, GoogleAccountKey key) => Path.Combine(folder, key.Value + ".bin");

    /// <summary>Runs <paramref name="work"/> holding the folder's mutex (the default folder's is the product's name; a test folder's its own).</summary>
    public static T Locked<T>(string folder, Func<T> work)
    {
        var name = string.Equals(folder, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName, "google-accounts"), StringComparison.OrdinalIgnoreCase)
            ? MutexName
            : MutexName + "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..16];
        using var mutex = new Mutex(false, name);
        var held = false;
        try
        {
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) throw new IOException(Loc.T("ログイン情報を読み込めません（再試行中…）"));
            return work();
        }
        finally { if (held) mutex.ReleaseMutex(); }
    }

    /// <summary>
    /// The keys of the records in the folder: none only when the folder is not there (a first start); an exception when it
    /// cannot be listed now (post-audit §5: an access failure is never taken for "no records").
    /// </summary>
    public static IReadOnlyList<GoogleAccountKey> List(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*.bin").Select(Path.GetFileNameWithoutExtension).OfType<string>()
                .Where(GoogleAccountKey.IsValid).Select(name => new GoogleAccountKey(name)).ToList();
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    /// <summary>A record, three-valued: none, read (and understood), or there and unreadable now (held, refused, damaged, a later schema).</summary>
    public static (AccountRecordRead Kind, GoogleAccountRecord? Record) Read(string folder, GoogleAccountKey key)
    {
        byte[]? bytes;
        try { bytes = DurableFile.Read(PathOf(folder, key), Entropy); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Console.Error.WriteLine($"A Google account's record cannot be read now: {AppLog.Describe(error)}");
            return (AccountRecordRead.Unread, null);
        }
        if (bytes is null) return (AccountRecordRead.Missing, null);
        try
        {
            if (Parse(bytes, key) is { } record) return (AccountRecordRead.Read, record);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or ArgumentException) { Console.Error.WriteLine($"A Google account's record is not understood: {error.Message}"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return (AccountRecordRead.Unread, null);
    }

    private static GoogleAccountRecord? Parse(byte[] bytes, GoogleAccountKey key)
    {
        if (JsonNode.Parse(bytes) is not JsonObject json) return null;
        // (a later version's record is kept as it is: never read as something it is not)
        if ((int?)json["schema"] is not { } schema || schema > Schema) return null;
        var email = GoogleAuth.Text(json["email"]);
        var client = GoogleAuth.Text(json["client_id"]) ?? "";
        if (email is null) return null;
        var refresh = GoogleAuth.Text(json["refresh_token"]);
        var revoked = (string?)json["state"] == "revoked" || refresh is null;
        var updated = DateTime.TryParse((string?)json["updated_utc"], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : DateTime.MinValue;
        return new GoogleAccountRecord(key, GoogleAuth.Text(json["sub"]), email, client, revoked ? null : refresh, revoked, (long?)json["rev"] ?? 0, updated,
            GoogleAuth.Text(json["legacy_email"]) is { } legacy ? Upload.VaultCatalog.NormalizedEmail(legacy) : null);
    }

    private static byte[] Serialize(GoogleAccountRecord record) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["schema"] = Schema, ["key"] = record.Key.Value, ["sub"] = record.Sub, ["email"] = record.Email, ["client_id"] = record.ClientId,
        ["refresh_token"] = record.Revoked ? null : record.RefreshToken, ["state"] = record.Revoked ? "revoked" : "active",
        ["rev"] = record.Rev, ["updated_utc"] = record.UpdatedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        ["legacy_email"] = record.LegacyEmail is { } legacy ? Upload.VaultCatalog.NormalizedEmail(legacy) : null
    }.ToJsonString());

    /// <summary>
    /// Writes a record (its revision one past the file's), only when the file is still at <paramref name="expectedRev"/>
    /// (when given; <see cref="AccountRecordChangedException"/> otherwise), and never over a record that cannot be read
    /// unless <paramref name="replaceUnread"/> (a new sign-in of that account replaces its own record). The caller holds
    /// the mutex or not: it is taken here.
    /// </summary>
    public static GoogleAccountRecord Write(string folder, GoogleAccountRecord record, long? expectedRev, bool replaceUnread) => Locked(folder, () =>
    {
        var (kind, current) = Read(folder, record.Key);
        if (kind == AccountRecordRead.Unread && !replaceUnread) throw new AccountRecordUnreadException();
        if (kind == AccountRecordRead.Read && expectedRev is { } expected && current!.Rev != expected) throw new AccountRecordChangedException(current);
        var next = record with { Rev = Math.Max(current?.Rev ?? 0, record.Rev) + 1, UpdatedUtc = DateTime.UtcNow };
        var payload = Serialize(next);
        try { DurableFile.Write(PathOf(folder, record.Key), payload, Entropy); }
        finally { CryptographicOperations.ZeroMemory(payload); }
        return next;
    });

    /// <summary>
    /// Deletes a record (a sign-out), only when it is still at <paramref name="expectedRev"/> (when given): false when it
    /// changed meanwhile (another process signed in again), and nothing was deleted.
    /// </summary>
    public static bool Delete(string folder, GoogleAccountKey key, long? expectedRev) => Locked(folder, () =>
    {
        var (kind, current) = Read(folder, key);
        if (kind == AccountRecordRead.Missing) return true;
        if (kind == AccountRecordRead.Read && expectedRev is { } expected && current!.Rev != expected) return false;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Delete(PathOf(folder, key));
                return true;
            }
            catch (IOException) when (attempt < 4) { Thread.Sleep(100 * attempt); }
        }
    });

    // ---------------------------------------------------------------- the single-slot sign-in of earlier versions (§5)

    /// <summary>
    /// The durable mark of the migration of the single-slot google-token.bin (post-audit §5), beside the records and
    /// outside their file pattern: which source (a digest, never a usable token) went to which key, and whether that copy
    /// was confirmed (<c>consumed</c>). Kept after the old file is retired and after a sign-out, so the old file, still
    /// there because it could not be deleted yet, is never imported again.
    /// </summary>
    internal const string MigrationFileName = "legacy-v1.migration";
    private static readonly byte[] MigrationEntropy = Encoding.UTF8.GetBytes(AppBrand.Name + " legacy Google migration v1");

    private sealed record LegacyMigration(int Schema, string Source, string Key, bool Consumed);

    /// <summary>For the tests: called just before the migration's mark is written (true: the "consumed" write); an exception stops there.</summary>
    internal static readonly AsyncLocal<Action<bool>?> MigrationMarkFaultForTesting = new();

    private static string MigrationPath(string folder) => Path.Combine(folder, MigrationFileName);

    private static string LegacySource(string email, string refresh, string client) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(new JsonArray(Upload.VaultCatalog.NormalizedEmail(email), refresh, client).ToJsonString())));

    private static bool SameLegacyGrant(GoogleAccountRecord record, string source) =>
        !record.Revoked && record.RefreshToken is { } token && LegacySource(record.Email, token, record.ClientId) == source;

    /// <summary>The migration's mark: null when there is none; an exception when it is there and cannot be read or understood (③).</summary>
    private static LegacyMigration? ReadMigration(string folder)
    {
        if (DurableFile.Read(MigrationPath(folder), MigrationEntropy) is not { } bytes) return null;
        if (JsonNode.Parse(bytes) is not JsonObject json || (int?)json["schema"] != 1
            || GoogleAuth.Text(json["source"]) is not { } source || GoogleAuth.Text(json["key"]) is not { } key || !GoogleAccountKey.IsValid(key)
            || json["consumed"] is not JsonValue consumedValue || !consumedValue.TryGetValue<bool>(out var consumed))
            throw new JsonException("The mark of the earlier version's migration is not understood.");
        return new LegacyMigration(1, source, key, consumed);
    }

    private static void SaveMigration(string folder, LegacyMigration marker)
    {
        MigrationMarkFaultForTesting.Value?.Invoke(marker.Consumed);
        DurableFile.Write(MigrationPath(folder), Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schema"] = marker.Schema, ["source"] = marker.Source, ["key"] = marker.Key, ["consumed"] = marker.Consumed
        }.ToJsonString()), MigrationEntropy);
    }

    /// <summary>
    /// The key a migration planned and has not confirmed yet (null: none planned, or confirmed): its record is not shown,
    /// written, revoked or deleted by anything but <see cref="MigrateLegacy"/> until it is. Throws when the mark cannot be read now.
    /// </summary>
    internal static GoogleAccountKey? PendingLegacyKey(string folder) =>
        ReadMigration(folder) is { Consumed: false } started ? new GoogleAccountKey(started.Key) : null;

    /// <summary>
    /// Refuses to change <paramref name="key"/>'s record (<see cref="AccountRecordUnreadException"/>) while a migration
    /// planned it and has not confirmed it, or while the mark cannot be read (the caller holds the mutex).
    /// </summary>
    internal static void CheckLegacyConsumed(string folder, GoogleAccountKey key)
    {
        LegacyMigration? marker;
        try { marker = ReadMigration(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine($"The mark of the earlier version's migration cannot be read now: {AppLog.Describe(error)}");
            throw new AccountRecordUnreadException();
        }
        if (marker is { Consumed: false } && marker.Key == key.Value) throw new AccountRecordUnreadException();
    }

    /// <summary>Deletes the old file (best effort: a failure is logged, and it is retried at the next read; its mark keeps it from being imported again).</summary>
    private static void TryRetireLegacy(string legacyFile)
    {
        try { File.Delete(legacyFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"The sign-in of an earlier version could not be retired yet (consumed; tried again later): {error.GetType().Name}");
        }
    }

    /// <summary>
    /// Migrates the single-slot sign-in of earlier versions (google-token.bin) into a record of its own, once, without
    /// signing in again (post-audit §5): a file that is there and cannot be read or understood (a field missing, blank or
    /// of another type) is <see cref="MigrationOutcome.Unread"/> and kept as it is; otherwise the destination key is
    /// planned in a durable mark first, the record written and read back, the mark confirmed (<c>consumed</c>), and only
    /// then the old file retired (a retirement that fails is tried again later, and the mark keeps the old file from ever
    /// being imported again, also after the account was signed out). A record already holding this very grant is the
    /// destination; another record of the same address is another account (kept apart). Nothing is revoked.
    /// </summary>
    public static MigrationOutcome MigrateLegacy(string folder, string legacyFile) => Locked(folder, () =>
    {
        try { return MigrateLegacyCore(folder, legacyFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException
                                          or InvalidOperationException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"The sign-in of an earlier version cannot be migrated now (kept, tried again later): {AppLog.Describe(error)}");
            return MigrationOutcome.Unread;
        }
    });

    private static MigrationOutcome MigrateLegacyCore(string folder, string legacyFile)
    {
        var marker = ReadMigration(folder);
        var legacy = GoogleAuth.ReadLegacy(legacyFile);
        if (legacy is not { } old)
        {
            // (the old file gone after its copy was written and before the mark was confirmed: confirmed now, from the copy)
            if (marker is { Consumed: false } started)
            {
                var pending = Read(folder, new GoogleAccountKey(started.Key));
                if (pending is not (AccountRecordRead.Read, { } kept) || !SameLegacyGrant(kept, started.Source)) return MigrationOutcome.Unread;
                SaveMigration(folder, started with { Consumed = true });
                return MigrationOutcome.Migrated;
            }
            return MigrationOutcome.None;
        }
        var source = LegacySource(old.Email, old.RefreshToken, old.ClientId);
        // (another source than the one marked: nothing known of it, kept as it is)
        if (marker is not null && marker.Source != source) return MigrationOutcome.Unread;
        if (marker is { Consumed: true })
        {
            TryRetireLegacy(legacyFile);
            return MigrationOutcome.Migrated;
        }
        if (marker is null)
        {
            var records = List(folder).Select(key => Read(folder, key)).ToArray();
            if (records.Any(read => read.Kind == AccountRecordRead.Unread)) return MigrationOutcome.Unread;
            var exact = records.Select(read => read.Record).OfType<GoogleAccountRecord>().FirstOrDefault(record => SameLegacyGrant(record, source));
            marker = new LegacyMigration(1, source, (exact?.Key ?? GoogleAccountKey.New()).Value, Consumed: false);
            SaveMigration(folder, marker);
        }
        var destination = new GoogleAccountKey(marker.Key);
        var present = Read(folder, destination);
        if (present.Kind == AccountRecordRead.Missing)
        {
            var record = new GoogleAccountRecord(destination, null, old.Email, old.ClientId, old.RefreshToken, false, 0, DateTime.UtcNow,
                LegacyEmail: Upload.VaultCatalog.NormalizedEmail(old.Email));
            Write(folder, record, expectedRev: null, replaceUnread: false);
            present = Read(folder, destination);
        }
        // (read back: the old file goes only once its account is surely kept here)
        if (present is not (AccountRecordRead.Read, { } back) || !SameLegacyGrant(back, source)) return MigrationOutcome.Unread;
        SaveMigration(folder, marker with { Consumed = true });
        TryRetireLegacy(legacyFile);
        return MigrationOutcome.Migrated;
    }

    // ---------------------------------------------------------------- the staged client and its grant, as one (§7)

    /// <summary>The sealed intent of a staged client's promotion with its grant (post-audit §7), beside the records.</summary>
    internal const string ClientCommitFileName = "client-commit.pending";
    private static readonly byte[] ClientCommitEntropy = Encoding.UTF8.GetBytes(AppBrand.Name + " Google client commit v1");

    /// <summary>The old client's exact bytes (null: there was none), the new one's digest, the key, and digests of the grant before and after (never a token).</summary>
    private sealed record ClientCommit(int Schema, byte[]? OldClient, string NewClientHash, string Key, string? BeforeGrant, string AfterGrant);

    private static string ClientCommitPath(string folder) => Path.Combine(folder, ClientCommitFileName);

    private static byte[]? ReadIfMissing(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string? GrantProof(GoogleAccountRecord? record) =>
        record is null ? null : Hash(Encoding.UTF8.GetBytes(new JsonArray(
            record.Key.Value, record.Sub, record.Email, record.ClientId, record.RefreshToken, record.Revoked, record.Rev, record.LegacyEmail).ToJsonString()));

    private static ClientCommit? ReadClientCommit(string folder)
    {
        if (DurableFile.Read(ClientCommitPath(folder), ClientCommitEntropy) is not { } bytes) return null;
        if (JsonNode.Parse(bytes) is not JsonObject json || (int?)json["schema"] != 1
            || GoogleAuth.Text(json["new_client"]) is not { } newClient || GoogleAuth.Text(json["key"]) is not { } key || !GoogleAccountKey.IsValid(key)
            || GoogleAuth.Text(json["after"]) is not { } after)
            throw new IOException("The Google client change is not understood.");
        var old = GoogleAuth.Text(json["old_client"]) is { } encoded ? Convert.FromBase64String(encoded) : null;
        return new ClientCommit(1, old, newClient, key, GoogleAuth.Text(json["before"]), after);
    }

    private static void WriteClientCommit(string folder, ClientCommit plan) =>
        DurableFile.Write(ClientCommitPath(folder), Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schema"] = plan.Schema, ["old_client"] = plan.OldClient is { } old ? Convert.ToBase64String(old) : null,
            ["new_client"] = plan.NewClientHash, ["key"] = plan.Key, ["before"] = plan.BeforeGrant, ["after"] = plan.AfterGrant
        }.ToJsonString()), ClientCommitEntropy);

    private static void RemoveClientCommit(string folder) => File.Delete(ClientCommitPath(folder));

    /// <summary>A record or its confirmed absence (null); one that cannot be read now throws.</summary>
    private static GoogleAccountRecord? ReadDefinite(string folder, GoogleAccountKey key) => Read(folder, key) switch
    {
        (AccountRecordRead.Read, var record) => record,
        (AccountRecordRead.Missing, _) => null,
        _ => throw new AccountRecordUnreadException()
    };

    private static void ReplaceClientBytes(byte[]? bytes)
    {
        if (bytes is null)
        {
            try { File.Delete(GoogleAuth.ClientFile); }
            catch (DirectoryNotFoundException) { }
        }
        else GoogleAuth.WriteAtomically(GoogleAuth.ClientFile, bytes);
    }

    /// <summary>
    /// Settles a staged client's promotion that was cut short (the caller holds the mutex): both sides committed, the
    /// intent goes; the grant still the old one, the old client is put back (the staged one can be staged again). Anything
    /// else (another change of either side meanwhile) is not guessed at: <see cref="IOException"/>, and nothing is changed.
    /// </summary>
    public static void RecoverPendingCommit(string folder)
    {
        if (ReadClientCommit(folder) is not { } plan) return;
        var record = ReadDefinite(folder, new GoogleAccountKey(plan.Key));
        var live = ReadIfMissing(GoogleAuth.ClientFile);
        var isNewClient = live is not null && Hash(live) == plan.NewClientHash;
        if (GrantProof(record) == plan.AfterGrant && isNewClient)
        {
            RemoveClientCommit(folder);
            return;
        }
        if (GrantProof(record) != plan.BeforeGrant) throw new IOException("The Google client change could not be reconciled.");
        var isOldClient = plan.OldClient is null ? live is null : live is not null && live.AsSpan().SequenceEqual(plan.OldClient);
        if (!isNewClient && !isOldClient) throw new IOException("The Google client changed while a replacement was pending.");
        if (!isOldClient) ReplaceClientBytes(plan.OldClient);
        RemoveClientCommit(folder);
    }

    /// <summary>
    /// Promotes the staged client (google-client.pending.json) and writes the grant made with it as one recoverable step
    /// (post-audit §7; the caller holds the mutex): the staged bytes must be the very ones the sign-in used
    /// (<paramref name="expectedClientHash"/>) and the record still at <paramref name="next"/>'s revision. The intent is
    /// written first; a failure leaves the old client and grant (put back where needed); a crash is settled by
    /// <see cref="RecoverPendingCommit"/> at the next store operation. The record written.
    /// </summary>
    public static GoogleAccountRecord CommitPendingClientAndGrant(string folder, GoogleAccountRecord next, string expectedClientHash, Action<ClientCommitStep>? fault = null)
    {
        RecoverPendingCommit(folder);
        var pending = ReadIfMissing(GoogleAuth.PendingClientFile) ?? throw new IOException("The staged Google client is missing.");
        if (Hash(pending) != expectedClientHash || GoogleAuth.ReadClientJson(Encoding.UTF8.GetString(pending)).Id != next.ClientId)
            throw new IOException("The staged Google client changed during sign-in.");
        var before = ReadDefinite(folder, next.Key);
        if ((before?.Rev ?? 0) != next.Rev) throw new AccountRecordChangedException(before);
        var target = next with { Rev = checked(next.Rev + 1) };
        var plan = new ClientCommit(1, ReadIfMissing(GoogleAuth.ClientFile), Hash(pending), next.Key.Value, GrantProof(before), GrantProof(target)!);
        WriteClientCommit(folder, plan);
        GoogleAccountRecord written;
        try
        {
            fault?.Invoke(ClientCommitStep.BeforePromote);
            File.Move(GoogleAuth.PendingClientFile, GoogleAuth.ClientFile, overwrite: true);
            fault?.Invoke(ClientCommitStep.BeforeGrantWrite);
            var installed = ReadIfMissing(GoogleAuth.ClientFile);
            if (installed is null || Hash(installed) != plan.NewClientHash) throw new IOException("The staged Google client could not be verified.");
            written = Write(folder, next, before?.Rev, replaceUnread: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A failed atomic write can be ambiguous: both sides are read before choosing.
            if (ReadDefinite(folder, next.Key) is { } kept && GrantProof(kept) == plan.AfterGrant
                && ReadIfMissing(GoogleAuth.ClientFile) is { } client && Hash(client) == plan.NewClientHash)
                written = kept;
            else
            {
                RecoverPendingCommit(folder);
                throw;
            }
        }
        fault?.Invoke(ClientCommitStep.AfterGrantWrite);
        try { RecoverPendingCommit(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Both sides are committed: the intent is retired by the next store operation (never a false failure here).
            Console.Error.WriteLine($"Could not retire the Google client commit: {AppLog.Describe(error)}");
        }
        return written;
    }
}

/// <summary>The steps of <see cref="GoogleAccountStore.CommitPendingClientAndGrant"/> a test can stop at.</summary>
public enum ClientCommitStep { BeforePromote, BeforeGrantWrite, AfterGrantWrite }

internal enum MigrationOutcome { None, Migrated, Unread }

// ==================================================================== one account's session

/// <summary>
/// One signed-in Google account (Fable §5.4, Sol P0-1): its own state, tokens and <see cref="Api"/> (its own
/// <see cref="DriveApi"/>, sharing one connection pool with the others), so a request begun for this account can only
/// ever carry this account's bearer. A refresh under way is shared by every caller (one request, whoever asked first;
/// a caller that gives up only stops waiting), has its own deadline, and a refresh that could not be decided makes the
/// next callers fail at once for a few seconds instead of asking again one after another.
/// <para>
/// Post-audit P0-1a: a session whose subject is known never changes principal (a record of another or no subject under
/// its key is indeterminate: unread, its old identity kept), and every change of its sign-in or state moves its
/// generation on and ends the admission of the work begun before (<see cref="CaptureAdmission"/>,
/// <see cref="TryAdmit"/>): a Drive operation, a bridge's start or an unlock admitted for one generation never goes on
/// with another's.
/// </para>
/// <para>
/// Lock order: <c>_gate</c> guards the fields; the registry's account transaction (its load lock, then the store's
/// mutex) is always taken before it, and only an admitted action (<see cref="TryAdmit"/>) or a refresh's durable
/// write (<see cref="PublishRefresh"/>) runs under it. Events are raised by the registry with nothing held.
/// </para>
/// </summary>
public sealed class GoogleAccountSession
{
    /// <summary>The refresh's own deadline (a caller's cancellation never stops it for the others).</summary>
    internal static TimeSpan RefreshTimeout => RefreshTimeoutForTesting.Value ?? TimeSpan.FromSeconds(20);

    /// <summary>For the tests: a shorter deadline of the refreshes begun by the test that sets it only.</summary>
    internal static readonly AsyncLocal<TimeSpan?> RefreshTimeoutForTesting = new();
    /// <summary>How long callers fail at once after a refresh that could not be decided (③).</summary>
    internal static TimeSpan RefreshCooldown { get; set; } = TimeSpan.FromSeconds(5);

    private readonly GoogleAccountRegistry _registry;
    private readonly object _gate = new();
    private GoogleAccountIdentity _identity = new(null, "");
    private string? _legacyEmail;
    private GoogleAccountState _state = GoogleAccountState.Unread;
    private NeedsReauthReason? _reason;
    private string? _refreshToken, _clientId, _accessToken;
    private DateTime _expiresUtc;
    private int _generation;
    private long _rev;
    private Task<string>? _refreshing;
    private object? _refreshAttempt;
    private DateTime _refreshFailedUntilUtc;
    private GoogleAccountState _beforeSignOut;
    /// <summary>
    /// The credentials Google refused (<see cref="NeedsReauthReason.ClientRejected"/>), as a digest of the client's id and
    /// secret (Fable V-5): a record read again with that very client keeps the refusal; another secret of the same client
    /// (registered here or by another CryptDrive.exe) lifts it. Null: none refused, or not known.
    /// </summary>
    private string? _rejectedClient;
    /// <summary>
    /// The revision of the record a sign-out could not delete (Fable V-3): while the record read again is still that very
    /// one, the account stays needing a sign-in (the user signed it out), never active again; a newer record (signed in
    /// again elsewhere) is taken.
    /// </summary>
    private long? _signOutFailedAt;
    /// <summary>Whether a record or sign-in was ever taken (a fresh session takes its first record whatever it says).</summary>
    private bool _loaded;
    /// <summary>The admission of the current generation: cancelled the moment the generation moves on.</summary>
    private CancellationTokenSource _admission = new();

    internal GoogleAccountSession(GoogleAccountRegistry registry, GoogleAccountKey key, HttpMessageHandler? handler = null)
    {
        _registry = registry;
        Key = key;
        Api = new DriveApi(AccessTokenAsync, handler, InvalidateAccessToken) { Session = this };
    }

    public GoogleAccountKey Key { get; }

    /// <summary>This account's own Drive API (made once; its bearer is only ever this account's).</summary>
    public DriveApi Api { get; }

    public GoogleAccountIdentity Identity { get { lock (_gate) return _identity; } }

    public string Email => Identity.Email;

    public GoogleAccountState State { get { lock (_gate) return _state; } }

    public NeedsReauthReason? Reason { get { lock (_gate) return _reason; } }

    /// <summary>Moves on with every change of state or of sign-in (a request begun before it is not taken for this one's).</summary>
    public int Generation { get { lock (_gate) return _generation; } }

    public bool IsActive => State == GoogleAccountState.Active;

    internal long Rev { get { lock (_gate) return _rev; } }

    internal string? ClientId { get { lock (_gate) return _clientId; } }

    /// <summary>
    /// The normalized address of the earlier version's single-slot sign-in this account's grant came from (its durable
    /// <see cref="GoogleAccountRecord.LegacyEmail"/>): a vault that recorded that address only is this account's.
    /// </summary>
    internal string? LegacyEmail { get { lock (_gate) return _legacyEmail; } }

    public override string ToString() => $"{Email} ({State})";

    /// <summary>The refresh token a sign-in that got none may go on with: this account's own, of the same client, not refused.</summary>
    internal string? ReusableRefreshToken(string clientId)
    {
        lock (_gate)
            return _refreshToken is { Length: > 0 } refresh && _clientId == clientId && !(_state == GoogleAccountState.NeedsReauth && _reason == NeedsReauthReason.GrantRevoked) ? refresh : null;
    }

    // ---------------------------------------------------------------- admission (post-audit P0-1a)

    /// <summary>What a piece of work was admitted for: the generation, the subject, and the token that ends with them.</summary>
    internal readonly record struct Admission(int Generation, string? Subject, CancellationToken Ended);

    /// <summary>The admission of the current generation (not active: <see cref="GoogleSignInRequiredException"/>).</summary>
    internal Admission CaptureAdmission()
    {
        lock (_gate)
        {
            if (_state != GoogleAccountState.Active) throw SignInRequired();
            return new Admission(_generation, _identity.Sub, _admission.Token);
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> under the session's gate only while <paramref name="expected"/> is still the
    /// session's (active, the same generation and subject): false, with nothing run, otherwise. The action is short and
    /// takes no lock of the registry (a key's gate is allowed after this one, never before).
    /// </summary>
    internal bool TryAdmit<T>(Admission expected, Func<T> action, out T result)
    {
        lock (_gate)
        {
            if (_state != GoogleAccountState.Active || _generation != expected.Generation
                || expected.Subject is { } sub && sub != _identity.Sub)
            {
                result = default!;
                return false;
            }
            result = action();
            return true;
        }
    }

    /// <summary>Called only under <c>_gate</c>: the generation moves on, any in-flight refresh is cleared, and old work is told to end.</summary>
    private void AdvanceGenerationLocked()
    {
        var old = _admission;
        _admission = new CancellationTokenSource();
        _generation++;
        (_refreshing, _refreshAttempt) = (null, null);
        // (the callbacks run off this thread: nothing of the admitted work runs under the gate)
        _ = old.CancelAsync();
    }

    // ---------------------------------------------------------------- what the registry sets

    /// <summary>
    /// Takes a record read from its file (the client registered now decides whether it is usable). True when anything
    /// changed. A session signing out takes nothing (its sign-out decides). A record that would change the principal of
    /// this key (another or no subject where one is known; a subject learned with neither the old grant nor the earlier
    /// version's lineage) is indeterminate: the session is unread and read again, its identity kept (post-audit P0-1a).
    /// </summary>
    internal bool Apply(GoogleAccountRecord record, ClientIdRead client)
    {
        lock (_gate)
        {
            if (_state is GoogleAccountState.SigningOut or GoogleAccountState.Removed) return false;
            if (_loaded && !SamePrincipalLocked(record)) return IndeterminateLocked();
            var state = record.Revoked ? GoogleAccountState.NeedsReauth
                : client.Kind == ClientIdKind.Known && client.Id != record.ClientId || client.Kind == ClientIdKind.None ? GoogleAccountState.NeedsReauth
                : GoogleAccountState.Active;
            NeedsReauthReason? reason = record.Revoked ? NeedsReauthReason.GrantRevoked : state == GoogleAccountState.NeedsReauth ? NeedsReauthReason.ClientChanged : null;
            var sameTokens = _refreshToken == record.RefreshToken && _clientId == record.ClientId;
            // (Fable V-3: the very record a sign-out could not delete is never active again; a newer one is taken)
            if (_signOutFailedAt is { } failedAt)
            {
                if (record.Rev == failedAt && !record.Revoked) (state, reason) = (GoogleAccountState.NeedsReauth, NeedsReauthReason.GrantRevoked);
                else if (record.Rev != failedAt) _signOutFailedAt = null;
            }
            // (Fable V-5: a client Google refused stays refused while the record and the client's credentials are the ones
            // refused: a record read again never flips it back to active, only another secret does)
            else if (state == GoogleAccountState.Active && _state == GoogleAccountState.NeedsReauth && _reason == NeedsReauthReason.ClientRejected
                     && sameTokens && (_rejectedClient is null || client.Digest is null || client.Digest == _rejectedClient))
                (state, reason) = (GoogleAccountState.NeedsReauth, NeedsReauthReason.ClientRejected);
            var sameBinding = _identity.Sub == record.Sub;
            var changed = !sameTokens || _state != state || _reason != reason || _identity != record.Identity || _rev != record.Rev || _legacyEmail != record.LegacyEmail;
            if (!changed) return false;
            if (!sameTokens || _state != state || _reason != reason || !sameBinding)
            {
                _accessToken = null;
                // Re-signing into an already-active account of the same subject and client (e.g. CLI sign-in + reload)
                // rotates tokens without aborting active transfers or Explorer bridges for that same principal (A-P1-1).
                var keepGeneration = _loaded && _state == GoogleAccountState.Active && state == GoogleAccountState.Active
                    && _reason == reason && _identity.SameSubject(record.Identity) && _clientId == record.ClientId;
                if (keepGeneration) (_refreshing, _refreshAttempt) = (null, null);
                else AdvanceGenerationLocked();
            }
            (_identity, _state, _reason, _refreshToken, _clientId, _rev, _legacyEmail) = (record.Identity, state, reason, record.RefreshToken, record.ClientId, record.Rev, record.LegacyEmail);
            if (_state != GoogleAccountState.NeedsReauth || _reason != NeedsReauthReason.ClientRejected) _rejectedClient = null;
            _refreshFailedUntilUtc = default;
            _loaded = true;
            return true;
        }
    }

    /// <summary>Whether a record read again is this key's principal (called under <c>_gate</c>, for a session that took one before).</summary>
    private bool SamePrincipalLocked(GoogleAccountRecord record)
    {
        if (_identity.HasSubject) return _identity.SameSubject(record.Identity);
        var sameGrant = _refreshToken == record.RefreshToken && _clientId == record.ClientId;
        var lineage = record.LegacyEmail is { } legacy && legacy == _identity.NormalizedEmail;
        // (its subject learned from its own grant, or carried with the earlier version's lineage: the same principal)
        if (record.Identity.HasSubject) return sameGrant || lineage;
        // (still no subject: only the same grant, or that grant refused)
        return sameGrant || record.Revoked || lineage;
    }

    /// <summary>Under <c>_gate</c>: the record cannot be taken for this key now; the session is unread, its identity kept.</summary>
    private bool IndeterminateLocked()
    {
        Console.Error.WriteLine("A Google account's record names another principal than its session: kept as it is and read again.");
        _accessToken = null;
        if (_state != GoogleAccountState.Unread)
        {
            _state = GoogleAccountState.Unread;
            AdvanceGenerationLocked();
            return true;
        }
        return false;
    }

    /// <summary>Its record cannot be read now: known only as unread (never as signed out).</summary>
    internal void MarkUnread()
    {
        lock (_gate)
        {
            if (_state is GoogleAccountState.SigningOut or GoogleAccountState.Removed) return;
            _state = GoogleAccountState.Unread;
            _accessToken = null;
            AdvanceGenerationLocked();
        }
    }

    /// <summary>
    /// A sign-in was kept (its record written already): active with its new tokens. A session that already holds a
    /// principal takes only a sign-in of that very subject (post-audit P0-1a; the registry proves it before), except
    /// <paramref name="adoptSubject"/>: a subject-less slot migrated from an earlier version that needs a sign-in again
    /// takes the subject its own address proved (Fable V-3; the registry chooses it, <see cref="GoogleAccountRegistry"/>).
    /// </summary>
    internal void Commit(GoogleAccountRecord record, string accessToken, int expiresInSeconds, bool adoptSubject = false)
    {
        lock (_gate)
        {
            if (_loaded && !_identity.SameSubject(record.Identity) && !(adoptSubject && !_identity.HasSubject && _state == GoogleAccountState.NeedsReauth))
                throw new InvalidOperationException("A sign-in of another Google account cannot replace this account's.");
            var keepGeneration = _loaded && _state == GoogleAccountState.Active
                && _identity.SameSubject(record.Identity)
                && _clientId == record.ClientId;
            (_identity, _refreshToken, _clientId, _rev, _reason, _legacyEmail) = (record.Identity, record.RefreshToken, record.ClientId, record.Rev, null, record.LegacyEmail);
            (_rejectedClient, _signOutFailedAt) = (null, null);
            _state = GoogleAccountState.Active;
            _accessToken = accessToken;
            _expiresUtc = DateTime.UtcNow.AddSeconds(expiresInSeconds - 120);
            _refreshFailedUntilUtc = default;
            // (a refresh begun before is for the grant replaced: dropped, and asked again with this one; its own end
            // compares its attempt, so it never clears the next one)
            _loaded = true;
            if (keepGeneration) (_refreshing, _refreshAttempt) = (null, null);
            else AdvanceGenerationLocked();
        }
    }

    /// <summary>
    /// Active → needs signing in again, only while it is still the sign-in <paramref name="generation"/> was of.
    /// <paramref name="rejectedClient"/>: the digest of the credentials Google refused (<see cref="NeedsReauthReason.ClientRejected"/>).
    /// </summary>
    internal bool Demote(NeedsReauthReason reason, int? generation = null, string? rejectedClient = null)
    {
        lock (_gate)
        {
            if (generation is { } expected && _generation != expected) return false;
            if (_state != GoogleAccountState.Active) return false;
            (_state, _reason, _accessToken) = (GoogleAccountState.NeedsReauth, reason, null);
            _rejectedClient = reason == NeedsReauthReason.ClientRejected ? rejectedClient : null;
            AdvanceGenerationLocked();
            return true;
        }
    }

    /// <summary>Active → needs signing in again, only while the session is still at <paramref name="origin"/> (same generation, revision, client and grant).</summary>
    internal bool Demote(NeedsReauthReason reason, RefreshOrigin origin, string? rejectedClient = null)
    {
        lock (_gate)
        {
            if (!IsAtLocked(origin)) return false;
            (_state, _reason, _accessToken) = (GoogleAccountState.NeedsReauth, reason, null);
            _rejectedClient = reason == NeedsReauthReason.ClientRejected ? rejectedClient : null;
            AdvanceGenerationLocked();
            return true;
        }
    }

    /// <summary>
    /// Needs signing in again for a client that is registered again (another client changed back, or Google's refusal of
    /// this client answered with its new secret, Fable V-5): active once more (its record unchanged; its grant is asked
    /// again with the client registered now). A grant Google refused stays refused.
    /// </summary>
    internal bool Promote()
    {
        lock (_gate)
        {
            if (_state != GoogleAccountState.NeedsReauth || _reason is not (NeedsReauthReason.ClientChanged or NeedsReauthReason.ClientRejected) || _refreshToken is null) return false;
            (_state, _reason, _rejectedClient) = (GoogleAccountState.Active, null, null);
            _refreshFailedUntilUtc = default;
            AdvanceGenerationLocked();
            return true;
        }
    }

    /// <summary>
    /// A sign-out that could not be completed (its record neither deleted nor marked revoked, Fable V-3): never left
    /// signing out (shown connected with no button that works). It needs a sign-in again, as signed out: no request goes
    /// out for it, its vaults stay held, and that very record read again keeps it so (<see cref="Apply"/>); "ログアウト…"
    /// can be tried again, and a sign-in takes it back. True when it was signing out.
    /// </summary>
    internal bool FailSignOut()
    {
        lock (_gate)
        {
            if (_state != GoogleAccountState.SigningOut) return false;
            (_state, _reason, _accessToken) = (GoogleAccountState.NeedsReauth, NeedsReauthReason.GrantRevoked, null);
            _signOutFailedAt = _rev;
            AdvanceGenerationLocked();
            return true;
        }
    }

    internal bool BeginSignOut()
    {
        lock (_gate)
        {
            if (_state is GoogleAccountState.SigningOut or GoogleAccountState.Removed) return false;
            _beforeSignOut = _state;
            (_state, _accessToken) = (GoogleAccountState.SigningOut, null);
            AdvanceGenerationLocked();
            return true;
        }
    }

    internal void CancelSignOut()
    {
        var client = ClientIdRead.Now();
        lock (_gate)
        {
            if (_state != GoogleAccountState.SigningOut) return;
            if (_beforeSignOut == GoogleAccountState.Active
                && (client.Kind == ClientIdKind.None || (client.Kind == ClientIdKind.Known && client.Id != _clientId)))
            {
                (_state, _reason, _accessToken) = (GoogleAccountState.NeedsReauth, NeedsReauthReason.ClientChanged, null);
            }
            else
            {
                _state = _beforeSignOut;
            }
            AdvanceGenerationLocked();
        }
    }

    internal void MarkRemoved()
    {
        lock (_gate)
        {
            (_state, _accessToken, _refreshToken) = (GoogleAccountState.Removed, null, null);
            AdvanceGenerationLocked();
        }
    }

    // ---------------------------------------------------------------- the access token

    /// <summary>
    /// A valid access token of this account, refreshed when it is about to expire (one refresh for every caller). Not
    /// active: <see cref="GoogleSignInRequiredException"/> naming this account (never another account's token); its record
    /// unreadable now: read again once, then <see cref="GoogleRecordUnreadException"/>.
    /// </summary>
    public async Task<string> AccessTokenAsync(CancellationToken token)
    {
        var retriedUnread = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task<string>? refreshing = null;
            lock (_gate)
            {
                if (_state == GoogleAccountState.Unread)
                {
                    if (retriedUnread) throw new GoogleRecordUnreadException();
                }
                else
                {
                    if (_state != GoogleAccountState.Active) throw SignInRequired();
                    if (_accessToken is { } current && DateTime.UtcNow < _expiresUtc) return current;
                    if (DateTime.UtcNow < _refreshFailedUntilUtc) throw new GoogleUnreachableException();
                    if (_refreshing is null)
                    {
                        // (what this refresh is for: its answer is kept only while all of it is still so, post-audit §6)
                        var origin = new RefreshOrigin(_generation, _rev, _clientId ?? "", _refreshToken!);
                        var attempt = new object();
                        (_refreshing, _refreshAttempt) = (Task.Run(() => RefreshAsync(origin, attempt)), attempt);
                    }
                    refreshing = _refreshing;
                }
            }
            if (refreshing is null)
            {
                retriedUnread = true;
                _registry.RetryRecord(this);
                continue;
            }
            // (a caller that gives up only stops waiting: the refresh goes on for the others)
            try { return await refreshing.WaitAsync(token).ConfigureAwait(false); }
            catch (StaleRefreshException) { }
        }
    }

    private GoogleSignInRequiredException SignInRequired() => new(Key, Email);

    private async Task<string> RefreshAsync(RefreshOrigin origin, object attempt)
    {
        try
        {
            (string Id, string Secret) client;
            try { client = _registry.ClientCredentials(); }
            catch (InvalidOperationException)
            {
                // (no client registered at all, or not a client's JSON: its key needs replacing, known without asking)
                if (!_registry.Changed(this, Demote(NeedsReauthReason.ClientChanged, origin), GoogleAccountChangeKind.NeedsReauth)) throw new StaleRefreshException();
                throw SignInRequired();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Cooldown(origin);
                throw new GoogleUnreachableException(error);
            }
            // Its token is another client's than the one registered now: never sent (E-3).
            if (client.Id != origin.ClientId)
            {
                if (!_registry.Changed(this, Demote(NeedsReauthReason.ClientChanged, origin), GoogleAccountChangeKind.NeedsReauth)) throw new StaleRefreshException();
                throw SignInRequired();
            }
            using var deadline = new CancellationTokenSource(RefreshTimeout);
            TokenReply kind;
            JsonNode? reply;
            try
            {
                (kind, reply) = await _registry.PostTokenAsync(new()
                {
                    ["refresh_token"] = origin.Grant, ["client_id"] = client.Id, ["client_secret"] = client.Secret, ["grant_type"] = "refresh_token"
                }, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // Fable V-4: the refresh's own deadline (before HttpClient's own) is no answer (③), never a caller's
                // cancellation: every waiter gets "unreachable", and the next callers fail at once for a few seconds.
                Cooldown(origin);
                throw new GoogleUnreachableException();
            }
            switch (kind)
            {
                case TokenReply.Granted:
                {
                    var access = GoogleAuth.Text(reply!["access_token"]) ?? throw new GoogleUnreachableException();
                    // A replacement refresh token (rotation, Sol P1-4) is kept durably before it is used; a blank one is none.
                    var rotated = GoogleAuth.Text(reply["refresh_token"]) is { } fresh && fresh != origin.Grant ? fresh : null;
                    var (_, sub) = GoogleAuth.IdentityFromIdToken(GoogleAuth.Text(reply["id_token"]));
                    // (kept, in memory and on disk, only while the sign-in, its revision, client and grant are still the
                    // ones it was asked for: a newer sign-in is never written over, post-audit §6)
                    return _registry.PersistRefresh(this, origin, access, GoogleAuth.ExpiresIn(reply), rotated, sub);
                }
                case TokenReply.GrantRevoked:
                    // Only the very grant refused, of this sign-in, is marked so (a newer one written meanwhile is taken instead, E-12).
                    if (_registry.ConfirmRevoked(this, origin)) throw SignInRequired();
                    throw new StaleRefreshException();
                case TokenReply.ClientRejected:
                    // (the very credentials refused are remembered: only another secret lifts the refusal, Fable V-5)
                    if (!_registry.Changed(this, Demote(NeedsReauthReason.ClientRejected, origin, ClientIdRead.DigestOf(client.Id, client.Secret)), GoogleAccountChangeKind.NeedsReauth))
                        throw new StaleRefreshException();
                    throw SignInRequired();
                default:
                    Cooldown(origin);
                    throw new GoogleUnreachableException();
            }
        }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(_refreshAttempt, attempt)) (_refreshing, _refreshAttempt) = (null, null);
        }
    }

    /// <summary>
    /// The answer of a refresh, kept (post-audit §6): only while the session is still at <paramref name="origin"/> (active,
    /// the same generation, revision, client and grant) and of its principal (another subject in the answer: refused,
    /// <see cref="RefreshPrincipalChangedException"/>). <paramref name="persist"/> writes the durable record (null: no
    /// folder) under this gate, so nothing else changes the session between the check and the write; a rotated token is
    /// used only once it was written.
    /// </summary>
    internal string PublishRefresh(RefreshOrigin origin, string access, int expires, string? rotated, string? sub,
        Func<string, string?, GoogleAccountRecord?> persist)
    {
        lock (_gate)
        {
            if (_state != GoogleAccountState.Active || _generation != origin.Generation
                || _rev != origin.Revision || _clientId != origin.ClientId || _refreshToken != origin.Grant)
                throw new StaleRefreshException();
            if (_identity.HasSubject && sub is not null && sub != _identity.Sub) throw new RefreshPrincipalChangedException();
            var subject = _identity.HasSubject ? _identity.Sub : sub;
            var durable = persist(rotated ?? origin.Grant, subject);
            if (durable is { } kept)
            {
                _identity = kept.Identity;
                _legacyEmail = kept.LegacyEmail;
                _rev = kept.Rev;
            }
            else _identity = _identity with { Sub = subject };
            _refreshToken = durable?.RefreshToken ?? rotated ?? origin.Grant;
            _accessToken = access;
            _expiresUtc = DateTime.UtcNow.AddSeconds(expires - 120);
            _refreshFailedUntilUtc = default;
            return access;
        }
    }

    /// <summary>A session whose subject is not known yet asks for a refresh next (its answer proves the subject, post-audit P0-1a).</summary>
    internal void DropAccessTokenUntilSubjectKnown()
    {
        lock (_gate) if (!_identity.HasSubject) _accessToken = null;
    }

    /// <summary>Whether the session is still where a refresh began (active, the same generation, revision, client and grant).</summary>
    internal bool IsAt(RefreshOrigin origin)
    {
        lock (_gate) return IsAtLocked(origin);
    }

    private bool IsAtLocked(RefreshOrigin origin) =>
        _state == GoogleAccountState.Active && _generation == origin.Generation && _rev == origin.Revision
        && _clientId == origin.ClientId && _refreshToken == origin.Grant;

    /// <summary>A refresh whose answer could not be kept: callers fail at once for a few seconds, while it is the same grant.</summary>
    internal void CooldownFor(RefreshOrigin origin) => Cooldown(origin);

    /// <summary>Callers fail at once for a few seconds (a refresh that could not be decided), only while it is the same grant.</summary>
    private void Cooldown(RefreshOrigin origin)
    {
        lock (_gate)
            if (IsAtLocked(origin)) _refreshFailedUntilUtc = DateTime.UtcNow + RefreshCooldown;
    }

    /// <summary>
    /// Drops the access token kept in memory when it is <paramref name="rejected"/> (Google answered 401 to it before it
    /// was due to expire), so the next request gets a fresh one. Compared by value: a later token is never dropped.
    /// </summary>
    public void InvalidateAccessToken(string rejected)
    {
        lock (_gate) if (_accessToken == rejected) _accessToken = null;
    }

    /// <summary>For the tests: active with a refresh token and an access token, without the browser or a file.</summary>
    internal void ActivateForTesting(GoogleAccountIdentity identity, string clientId, string refreshToken, string? accessToken = null)
    {
        lock (_gate)
        {
            (_identity, _clientId, _refreshToken, _state, _reason) = (identity, clientId, refreshToken, GoogleAccountState.Active, null);
            _accessToken = accessToken;
            _expiresUtc = accessToken is null ? default : DateTime.UtcNow.AddHours(1);
            _loaded = true;
            AdvanceGenerationLocked();
        }
    }
}

/// <summary>A refresh answered for a sign-in that is no longer the one it was for: the caller asks again.</summary>
internal sealed class StaleRefreshException() : IOException("The sign-in changed meanwhile.");

/// <summary>
/// The work was admitted for a sign-in of the account that is no longer its own (signed in again, signed out, needing a
/// sign-in again: post-audit P0-1a): nothing more of it was sent, and nothing it got is used.
/// </summary>
public sealed class GoogleSessionChangedException() : IOException(Loc.T("Google ドライブに接続できませんでした。もう一度お試しください。"));

/// <summary>A refresh answered with another subject than the account's own: its answer is dropped and the account needs a sign-in (post-audit §6).</summary>
internal sealed class RefreshPrincipalChangedException() : IOException("The Google account of the refresh is another principal.");

/// <summary>An account's record cannot be read now (③): it is tried again; nothing is taken for signed out.</summary>
public sealed class GoogleRecordUnreadException() : IOException(Loc.T("ログイン情報を読み込めません（再試行中…）"));

/// <summary>Google could not be asked now (③: no network, a timeout, a busy answer): nothing about the account changed.</summary>
public sealed class GoogleUnreachableException(Exception? inner = null) : IOException(Loc.T("Google ドライブに接続できませんでした。もう一度お試しください。"), inner);

/// <summary>The Google Cloud project's Drive API is not enabled (E-4): the sign-in is not kept.</summary>
public sealed class GoogleDriveApiDisabledException() : IOException(Loc.T("Google Cloud プロジェクトで Google Drive API が有効になっていません。Google API 設定ガイドの手順に沿って有効化してください。"));

/// <summary>A targeted sign-in ("ログインする…" of one account) chose another account in the browser: nothing was kept (判断 3).</summary>
public sealed class GoogleWrongAccountException(string expected, string chosen)
    : IOException(Loc.F("{0} ではなく {1} が選択されたため、ログインを完了しませんでした。{1} を追加する場合は「Google アカウントを追加…」を使ってください。", expected, chosen))
{
    public string Expected { get; } = expected;
    public string Chosen { get; } = chosen;
}

// ==================================================================== the client registered, three-valued

internal enum ClientIdKind { Known, None, Unknown }

/// <param name="Digest">A digest of the client's id and secret (never the secret itself): another secret of the same client differs (Fable V-5).</param>
internal readonly record struct ClientIdRead(ClientIdKind Kind, string? Id, string? Digest = null)
{
    /// <summary>
    /// The client registered now, read from its file itself (post-audit §6): none only when the file (or its folder) is not
    /// there or is no desktop client's JSON; unknown (③) when it is there and cannot be read now.
    /// </summary>
    public static ClientIdRead Now()
    {
        string text;
        try { text = File.ReadAllText(GoogleAuth.ClientFile); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return new(ClientIdKind.None, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new(ClientIdKind.Unknown, null); }
        try
        {
            var (id, secret, _) = GoogleAuth.ReadClientJson(text);
            return new(ClientIdKind.Known, id, DigestOf(id, secret));
        }
        catch (InvalidOperationException) { return new(ClientIdKind.None, null); }
    }

    /// <summary>The digest of a client's credentials (SHA-256 of its id and secret: nothing usable is kept).</summary>
    public static string DigestOf(string id, string secret) => GoogleAccountStore.Hash(Encoding.UTF8.GetBytes(new JsonArray(id, secret).ToJsonString()));
}

// ==================================================================== signing in

/// <summary>
/// What a browser sign-in is for: <see cref="Expected"/> null, "Google アカウントを追加…" (any account: a new one is added,
/// one signed in already is refreshed in place, one waiting is signed in again); otherwise "ログインする…" of that one
/// account only (another chosen in the browser keeps nothing). <see cref="UsePendingClient"/>: with the staged JSON key.
/// <para>
/// Post-audit P0-1a: an <see cref="Expected"/> with a subject takes only that subject (its address may have changed); one
/// with an address only (a vault of an earlier version, which recorded no subject, or the command line's
/// <c>--account</c>: <see cref="EmailHintOnly"/>) takes that address, and the sign-in is kept under the subject Google
/// proved, never under another principal's key. <see cref="ExpectedKey"/> (an account's own "ログインする…") takes only
/// that key, and only once it is proven the same subject.
/// </para>
/// </summary>
public sealed record GoogleSignInRequest(GoogleAccountIdentity? Expected = null, bool UsePendingClient = false, GoogleAccountKey? ExpectedKey = null, bool EmailHintOnly = false);

public enum GoogleSignInOutcome
{
    /// <summary>A new account was added ("{0} を追加しました。").</summary>
    Added,
    /// <summary>The account was signed in already; its sign-in was refreshed in place ("{0} はすでにログイン済みです。").</summary>
    AlreadySignedIn,
    /// <summary>An account that needed signing in again is signed in ("{0} の再ログインが完了しました。").</summary>
    Reauthenticated,
    /// <summary>The account asked for is signed in ("{0} でログインしました。").</summary>
    SignedIn
}

public sealed record GoogleSignInResult(GoogleAccountSession Session, GoogleSignInOutcome Outcome)
{
    public string Email => Session.Email;

    /// <summary>What the window says of it (the words of the spec, verbatim).</summary>
    public string Message => Outcome switch
    {
        GoogleSignInOutcome.Added => Loc.F("{0} を追加しました。", Email),
        GoogleSignInOutcome.AlreadySignedIn => Loc.F("{0} はすでにログイン済みです。", Email),
        GoogleSignInOutcome.Reauthenticated => Loc.F("{0} の再ログインが完了しました。", Email),
        _ => Loc.F("{0} でログインしました。", Email)
    };
}

// ==================================================================== the registry

/// <summary>
/// The Google accounts of this PC, all signed in at once (案A): one <see cref="GoogleAccountSession"/> per record of
/// <see cref="GoogleAccountStore"/>. Loaded once (the single-slot sign-in of earlier versions migrated first), read
/// again on "reload" (another CryptDrive.exe signed in or out) and every half minute while a record is unreadable.
/// <para>
/// Post-audit §6: every change of a session together with its record is one account transaction
/// (<see cref="AccountTransaction"/>: the load lock, then the store's mutex, then the sessions' gates; no lock is held
/// across an await, and events are raised after it), and a cut-short client change is settled at its start.
/// </para>
/// </summary>
public sealed class GoogleAccountRegistry
{
    private readonly object _gate = new();
    private readonly object _loading = new();
    private readonly Dictionary<GoogleAccountKey, GoogleAccountSession> _sessions = new();
    private readonly SemaphoreSlim _interactive = new(1, 1);
    /// <summary>The records' folder; null: in memory only (the window's tests).</summary>
    private readonly string? _folder;
    private readonly string? _legacyFile;
    private readonly HttpMessageHandler? _handler;
    private bool _loaded;
    private bool _legacyUnread;
    private Timer? _retry;

    internal GoogleAccountRegistry(string? folder, string? legacyFile, HttpMessageHandler? handler = null)
    {
        // (a registry in memory only is the tests': its accounts never reach the network unless a test gives its own Drive)
        (_folder, _legacyFile, _handler) = (folder, legacyFile, handler ?? (folder is null ? new NoNetwork() : null));
        if (folder is null) Volatile.Write(ref _loaded, true);
    }

    /// <summary>For the tests: the window's "signed in as" one address, in memory only (nothing is read, written or sent).</summary>
    internal static GoogleAccountRegistry Simulating(string email)
    {
        var registry = new GoogleAccountRegistry(null, null) { PostTokenForTesting = (_, _) => Task.FromResult<(TokenReply, JsonNode?)>((TokenReply.Indeterminate, null)) };
        registry.AddForTesting(email, sub: null);
        return registry;
    }

    /// <summary>For the tests: an account active in memory (no record is written when the registry has no folder).</summary>
    internal GoogleAccountSession AddForTesting(string email, string? sub = null, string clientId = "test-client", string refreshToken = "refresh", string? accessToken = "access", GoogleAccountState state = GoogleAccountState.Active)
    {
        var session = new GoogleAccountSession(this, GoogleAccountKey.New(), _handler);
        session.ActivateForTesting(new GoogleAccountIdentity(sub, email), clientId, refreshToken, accessToken);
        if (state == GoogleAccountState.NeedsReauth) session.Demote(NeedsReauthReason.GrantRevoked);
        else if (state == GoogleAccountState.Unread) session.MarkUnread();
        lock (_gate) _sessions[session.Key] = session;
        return session;
    }

    /// <summary>For the tests: what posts to the token endpoint instead of the network (an exception is ③).</summary>
    internal Func<Dictionary<string, string>, CancellationToken, Task<(TokenReply Kind, JsonNode? Body)>>? PostTokenForTesting { get; set; }

    /// <summary>For the tests: the check that Drive can be used with a new sign-in's access token (instead of about.get).</summary>
    internal Func<string, CancellationToken, Task>? DriveCheckForTesting { get; set; }

    /// <summary>For the tests: the browser sign-in's host (its loopback and token endpoint hooks).</summary>
    internal Func<GoogleAuth>? FlowForTesting { get; set; }

    /// <summary>For the tests: the client's credentials instead of the registered file.</summary>
    internal Func<(string Id, string Secret)>? ClientForTesting { get; set; }

    /// <summary>For the tests: what is called at each step of a staged client's promotion with its grant (null in the product).</summary>
    internal Action<ClientCommitStep>? PendingCommitFaultForTesting { get; set; }

    // ---------------------------------------------------------------- what is there

    /// <summary>Every account known (signed in, waiting to be read, or needing a sign-in again), by address.</summary>
    public IReadOnlyList<GoogleAccountSession> Sessions
    {
        get
        {
            EnsureLoaded();
            lock (_gate)
                return _sessions.Values.Where(session => session.State != GoogleAccountState.Removed)
                    .OrderBy(session => session.State == GoogleAccountState.Unread ? 1 : 0).ThenBy(session => session.Identity.NormalizedEmail, StringComparer.Ordinal)
                    .ThenBy(session => session.Key.Value, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>The accounts signed in now (Drive can be used with them).</summary>
    public IReadOnlyList<GoogleAccountSession> ActiveSessions => Sessions.Where(session => session.IsActive).ToList();

    public GoogleAccountSession? Find(GoogleAccountKey key)
    {
        EnsureLoaded();
        lock (_gate) return _sessions.GetValueOrDefault(key) is { State: not GoogleAccountState.Removed } session ? session : null;
    }

    /// <summary>The account of <paramref name="identity"/> (by subject, or by address when neither has one), whatever its state; null when none.</summary>
    public GoogleAccountSession? Find(GoogleAccountIdentity identity) =>
        Sessions.FirstOrDefault(session => session.State != GoogleAccountState.Unread && session.Identity.Is(identity));

    /// <summary>
    /// The one account of an address (display, the command line): by the normalized address explicitly, and only when
    /// exactly one account has it (two principals of one recycled address are never guessed between, post-audit P0-1a).
    /// </summary>
    public GoogleAccountSession? FindByEmail(string email)
    {
        var wanted = new GoogleAccountIdentity(null, email);
        return Sessions.Where(session => session.State != GoogleAccountState.Unread && session.Identity.SameEmail(wanted)).Take(2).ToArray() is [var only] ? only : null;
    }

    /// <summary>Whether a record of this PC cannot be read now (it is tried again; the account page says so).</summary>
    public bool AnyUnread => Sessions.Any(session => session.State == GoogleAccountState.Unread) || _legacyUnread;

    private void EnsureLoaded()
    {
        if (Volatile.Read(ref _loaded)) return;
        lock (_loading)
        {
            if (Volatile.Read(ref _loaded)) return;
            try
            {
                ReloadCore(raise: false);
                Volatile.Write(ref _loaded, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"The Google accounts could not be read: {AppLog.Describe(error)}"); }
        }
    }

    /// <summary>
    /// One change of sessions together with their records (post-audit §6): the load lock, then the store's mutex (a client
    /// change cut short settled first, §7), then <paramref name="work"/> (which takes the sessions' gates). Synchronous:
    /// nothing is awaited inside, and events are raised by the caller after it.
    /// </summary>
    private T AccountTransaction<T>(Func<T> work)
    {
        lock (_loading)
            return _folder is { } folder
                ? GoogleAccountStore.Locked(folder, () =>
                {
                    GoogleAccountStore.RecoverPendingCommit(folder);
                    return work();
                })
                : work();
    }

    /// <summary>
    /// A change of the client files (registered, staged, discarded, promoted) under the same transaction as the accounts'
    /// records (post-audit §7): never in the middle of a staged client's promotion with its grant.
    /// </summary>
    internal void ClientFileTransaction(Action work) => AccountTransaction(() =>
    {
        work();
        return 0;
    });

    /// <summary>
    /// The records read again (another process signed in or out, a record that could not be read now can): what differs
    /// is taken, a record gone is a sign-out, a record unreadable now leaves what is held as it is. True when anything changed.
    /// </summary>
    public bool Reload()
    {
        if (_folder is null) return false;
        lock (_loading)
        {
            var changed = ReloadCore(raise: true);
            Volatile.Write(ref _loaded, true);
            return changed;
        }
    }

    private bool ReloadCore(bool raise)
    {
        if (_folder is not { } folder) return false;
        var (changes, retry) = GoogleAccountStore.Locked(folder, () => ReloadSnapshot(folder));
        if (retry) StartRetries();
        else StopRetries();
        if (raise) foreach (var change in changes) GoogleAccounts.Raise(change);
        return changes.Count > 0;
    }

    /// <summary>The records as they are now taken into the sessions (the caller holds the load lock and the store's mutex).</summary>
    private (List<GoogleAccountChange> Changes, bool Retry) ReloadSnapshot(string folder)
    {
        var changes = new List<GoogleAccountChange>();
        // (a client change cut short is settled first; when it cannot be, what is held stays and it is tried again, §7)
        try { GoogleAccountStore.RecoverPendingCommit(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException)
        {
            Console.Error.WriteLine($"A Google client change cut short cannot be settled now: {AppLog.Describe(error)}");
            return (changes, true);
        }
        // The single-slot sign-in of earlier versions: always looked at (an access failure is unread, never "none", §5).
        if (_legacyFile is not null)
        {
            try { _legacyUnread = GoogleAccountStore.MigrateLegacy(folder, _legacyFile) == MigrationOutcome.Unread; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _legacyUnread = true;
                Console.Error.WriteLine($"The sign-in of an earlier version could not be migrated yet: {AppLog.Describe(error)}");
            }
        }
        else _legacyUnread = false;
        // (a key the migration planned and has not confirmed is not shown yet; a mark that cannot be read: nothing new
        // is taken from this look, what is held stays, and it is looked at again)
        GoogleAccountKey? planned = null;
        var markUnread = false;
        try { planned = GoogleAccountStore.PendingLegacyKey(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidOperationException)
        {
            markUnread = true;
            Console.Error.WriteLine($"The mark of the earlier version's migration cannot be read now: {AppLog.Describe(error)}");
        }
        IReadOnlyList<GoogleAccountKey> keys;
        // (a folder that cannot be listed now: nothing is known, and what is held stays)
        try { keys = GoogleAccountStore.List(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"The Google accounts' folder cannot be listed now: {AppLog.Describe(error)}");
            return (changes, true);
        }
        var reads = keys.Where(key => key != planned).Select(key => (Key: key, Read: GoogleAccountStore.Read(folder, key))).ToList();
        // Two records of one principal (a crash between writing a new one and retiring an old one): the newest is kept.
        // Records without a subject are one only when they hold the very same grant of the same client (an address alone
        // proves no duplicate, post-audit §5); a refused one without a subject is never taken for another's.
        foreach (var duplicate in reads.Where(read => read.Read.Kind == AccountRecordRead.Read && (read.Read.Record!.Identity.HasSubject || !read.Read.Record!.Revoked))
                     .GroupBy(read => read.Read.Record!.Identity.HasSubject ? "sub:" + read.Read.Record!.Sub : "grant:" + read.Read.Record!.ClientId + "\n" + read.Read.Record!.RefreshToken)
                     .SelectMany(group => group.OrderByDescending(read => read.Read.Record!.UpdatedUtc).Skip(1)).ToList())
        {
            try { GoogleAccountStore.Delete(folder, duplicate.Key, duplicate.Read.Record!.Rev); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"A duplicate Google account record could not be retired: {AppLog.Describe(error)}"); }
            reads.Remove(duplicate);
        }
        var client = ClientIdRead.Now();
        var retry = reads.Any(read => read.Read.Kind == AccountRecordRead.Unread) || _legacyUnread || markUnread;
        lock (_gate)
        {
            foreach (var (key, read) in reads)
            {
                if (!_sessions.TryGetValue(key, out var session) || session.State == GoogleAccountState.Removed)
                {
                    if (markUnread) continue;
                    session = new GoogleAccountSession(this, key, _handler);
                    _sessions[key] = session;
                    if (read.Kind == AccountRecordRead.Read) session.Apply(read.Record!, client);
                    else session.MarkUnread();
                    changes.Add(new(key, session.Email, GoogleAccountChangeKind.Added, session.State, session.Identity));
                }
                else if (read.Kind == AccountRecordRead.Read && session.State != GoogleAccountState.SigningOut)
                {
                    var before = session.State;
                    if (session.Apply(read.Record!, client))
                        changes.Add(new(key, session.Email, before == GoogleAccountState.Unread ? GoogleAccountChangeKind.Restored : GoogleAccountChangeKind.Reloaded, session.State, session.Identity));
                }
                // (a record unreadable now: what is held stays as it is, never taken for a sign-out)
                if (session.State == GoogleAccountState.Unread) retry = true;
            }
            // A record no longer there: signed out by another process (never decided from a look whose mark was unread).
            if (!markUnread)
            {
                var present = reads.Select(read => read.Key).ToHashSet();
                foreach (var session in _sessions.Values.Where(session => !present.Contains(session.Key) && session.State is not (GoogleAccountState.Removed or GoogleAccountState.SigningOut)).ToList())
                {
                    var identity = session.Identity;
                    session.MarkRemoved();
                    _sessions.Remove(session.Key);
                    changes.Add(new(session.Key, identity.Email, GoogleAccountChangeKind.Removed, GoogleAccountState.Removed, identity));
                }
            }
        }
        return (changes, retry);
    }

    /// <summary>Reads one session's record again (its access found it unread).</summary>
    internal void RetryRecord(GoogleAccountSession session)
    {
        if (_folder is not { } folder) return;
        GoogleAccountChange? change = null;
        try
        {
            change = AccountTransaction(() =>
            {
                if (GoogleAccountStore.PendingLegacyKey(folder) == session.Key) return null;
                var read = GoogleAccountStore.Read(folder, session.Key);
                if (read.Kind != AccountRecordRead.Read) return null;
                var before = session.State;
                return session.Apply(read.Record!, ClientIdRead.Now())
                    ? new GoogleAccountChange(session.Key, session.Email, before == GoogleAccountState.Unread ? GoogleAccountChangeKind.Restored : GoogleAccountChangeKind.Reloaded, session.State, session.Identity)
                    : null;
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine($"A Google account's record could not be read again: {AppLog.Describe(error)}");
        }
        if (change is { } raised) GoogleAccounts.Raise(raised);
    }

    /// <summary>Every half minute while a record cannot be read (Fable E-1): read again, until all can.</summary>
    private void StartRetries()
    {
        lock (_gate) _retry ??= new Timer(_ =>
        {
            try { Reload(); }
            catch (Exception error) { Console.Error.WriteLine($"The Google accounts could not be read again: {AppLog.Describe(error)}"); }
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    private void StopRetries()
    {
        Timer? retry;
        lock (_gate) (retry, _retry) = (_retry, null);
        retry?.Dispose();
    }

    // ---------------------------------------------------------------- the client

    /// <summary>The registered client's credentials, read after any cut-short client change was settled (post-audit §7).</summary>
    internal (string Id, string Secret) ClientCredentials()
    {
        if (ClientForTesting?.Invoke() is { } testing) return testing;
        return _folder is null ? GoogleAuth.ClientCredentials() : AccountTransaction(() => GoogleAuth.ClientCredentials());
    }

    /// <summary>
    /// Another client was registered: the accounts signed in with another one need signing in again (E-3, known without
    /// asking Google), and those of this one, waiting for it, are active again: those of another client before, and those
    /// whose client Google refused (Fable V-5: the same client registered again, its secret made anew, needs no sign-in).
    /// </summary>
    internal void ClientRegistered()
    {
        if (!Volatile.Read(ref _loaded)) return;
        var client = ClientIdRead.Now();
        if (client.Kind == ClientIdKind.Unknown) return;
        foreach (var session in Sessions)
        {
            if (session.State == GoogleAccountState.Active && (client.Kind == ClientIdKind.None || session.ClientId != client.Id))
                Changed(session, session.Demote(NeedsReauthReason.ClientChanged), GoogleAccountChangeKind.NeedsReauth);
            else if (session.State == GoogleAccountState.NeedsReauth && session.Reason is NeedsReauthReason.ClientChanged or NeedsReauthReason.ClientRejected
                     && client.Kind == ClientIdKind.Known && session.ClientId == client.Id)
                Changed(session, session.Promote(), GoogleAccountChangeKind.Restored);
        }
    }

    // ---------------------------------------------------------------- the token endpoint

    internal async Task<(TokenReply Kind, JsonNode? Body)> PostTokenAsync(Dictionary<string, string> form, CancellationToken token)
    {
        if (PostTokenForTesting is { } post)
        {
            try { return await post(form, token).ConfigureAwait(false); }
            catch (GoogleTokenRejectedException) { return (TokenReply.GrantRevoked, null); }
            catch (GoogleClientRejectedException) { return (TokenReply.ClientRejected, null); }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException) { return (TokenReply.Indeterminate, null); }
        }
        var (kind, body, _) = await GoogleAuth.PostClassifiedAsync(form, token).ConfigureAwait(false);
        return (kind, body);
    }

    /// <summary>Raises a change of a session when <paramref name="changed"/> (with nothing held); returns it.</summary>
    internal bool Changed(GoogleAccountSession session, bool changed, GoogleAccountChangeKind kind)
    {
        if (changed) GoogleAccounts.Raise(new(session.Key, session.Email, kind, session.State, session.Identity));
        return changed;
    }

    /// <summary>
    /// A refresh of <paramref name="session"/> was refused with <c>invalid_grant</c> (post-audit §6): nothing is done
    /// unless the session is still at <paramref name="origin"/>; the record is then read again under the mutex and marked
    /// revoked only when it still holds the very grant refused, at the revision it was refused at (E-12); a newer sign-in
    /// written meanwhile (another process) is taken instead (false: ask again), and a record gone is a sign-out of that
    /// generation only. True when the account now needs signing in again (or is gone).
    /// </summary>
    internal bool ConfirmRevoked(GoogleAccountSession session, RefreshOrigin origin)
    {
        if (_folder is not { } folder) return Changed(session, session.Demote(NeedsReauthReason.GrantRevoked, origin), GoogleAccountChangeKind.NeedsReauth);
        GoogleAccountChange? change = null;
        var demoted = true;
        try
        {
            AccountTransaction(() =>
            {
                // (a sign-in since the refusal was asked for: its grant is left alone, and the caller asks again, E-12)
                if (!session.IsAt(origin))
                {
                    demoted = false;
                    return 0;
                }
                var (kind, record) = GoogleAccountStore.Read(folder, session.Key);
                if (kind == AccountRecordRead.Read && (record!.RefreshToken != origin.Grant || record.Rev != origin.Revision || record.ClientId != origin.ClientId))
                {
                    // signed in anew elsewhere, or changed meanwhile: that one is taken, and asked again
                    if (session.Apply(record, ClientIdRead.Now())) change = new(session.Key, session.Email, GoogleAccountChangeKind.Reloaded, session.State, session.Identity);
                    demoted = session.State == GoogleAccountState.NeedsReauth;
                    return 0;
                }
                switch (kind)
                {
                    case AccountRecordRead.Read:
                        GoogleAccountStore.CheckLegacyConsumed(folder, session.Key);
                        demoted = session.Demote(NeedsReauthReason.GrantRevoked, origin);
                        if (!demoted) break;
                        // Commit the change notification before persisting to disk so an IOException still fires SuspendLostAccount (P-05).
                        change = new(session.Key, session.Email, GoogleAccountChangeKind.NeedsReauth, GoogleAccountState.NeedsReauth, session.Identity);
                        if (!record!.Revoked)
                        {
                            var revoked = GoogleAccountStore.Write(folder, record with { RefreshToken = null, Revoked = true }, origin.Revision, replaceUnread: false);
                            session.Apply(revoked, ClientIdRead.Now());
                        }
                        break;
                    case AccountRecordRead.Missing:
                        // (signed out by another process: a sign-out of the very grant refused only)
                        if (!session.IsAt(origin)) { demoted = false; break; }
                        var identity = session.Identity;
                        session.MarkRemoved();
                        lock (_gate) _sessions.Remove(session.Key);
                        change = new(session.Key, identity.Email, GoogleAccountChangeKind.Removed, GoogleAccountState.Removed, identity);
                        break;
                    default:
                        // (unreadable now: known in memory only; the record is not written)
                        demoted = session.Demote(NeedsReauthReason.GrantRevoked, origin);
                        if (demoted) change = new(session.Key, session.Email, GoogleAccountChangeKind.NeedsReauth, GoogleAccountState.NeedsReauth, session.Identity);
                        break;
                }
                return 0;
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"A refused Google sign-in could not be recorded: {AppLog.Describe(error)}");
            // (the durable grant is kept; the refusal is known in memory, for the attempt still current only)
            if (change is null)
            {
                demoted = session.Demote(NeedsReauthReason.GrantRevoked, origin);
                if (demoted) change = new(session.Key, session.Email, GoogleAccountChangeKind.NeedsReauth, GoogleAccountState.NeedsReauth, session.Identity);
            }
        }
        if (change is { } raised) GoogleAccounts.Raise(raised);
        return demoted;
    }

    /// <summary>
    /// The answer of a refresh, kept (post-audit §6): inside one account transaction, the client registered now must still
    /// be the one the refresh was made with, and the session and its record still at <paramref name="origin"/> (generation,
    /// revision, client, grant, subject); only then is a rotated refresh token or a subject learned written, and the
    /// bearer published. A newer sign-in meanwhile: nothing written, the newer record taken, and the caller asks again
    /// (<see cref="StaleRefreshException"/>). A record that cannot be read or written now: nothing changes (③). Another
    /// subject in the answer: the account needs a sign-in again.
    /// </summary>
    internal string PersistRefresh(GoogleAccountSession session, RefreshOrigin origin, string access, int expires, string? rotated, string? subject)
    {
        try
        {
            return AccountTransaction(() =>
            {
                if (_folder is not null)
                {
                    var current = ClientIdRead.Now();
                    if (current.Kind == ClientIdKind.Unknown) throw new AccountRecordUnreadException();
                    if (current.Kind != ClientIdKind.Known || current.Id != origin.ClientId) throw new AccountRecordChangedException(null);
                }
                return session.PublishRefresh(origin, access, expires, rotated, subject, (grant, sub) =>
                {
                    if (_folder is not { } folder) return null;
                    var (kind, disk) = GoogleAccountStore.Read(folder, session.Key);
                    if (kind == AccountRecordRead.Unread) throw new AccountRecordUnreadException();
                    if (disk is null || disk.Revoked || disk.Rev != origin.Revision || disk.ClientId != origin.ClientId
                        || disk.RefreshToken != origin.Grant || disk.Sub != session.Identity.Sub)
                        throw new AccountRecordChangedException(disk);
                    var next = disk with
                    {
                        RefreshToken = grant,
                        Sub = sub,
                        // (the original subject-less record learning its subject from its own grant keeps its lineage)
                        LegacyEmail = disk.LegacyEmail ?? (disk.Sub is null && sub is not null ? disk.Identity.NormalizedEmail : null)
                    };
                    if (next == disk) return disk;
                    GoogleAccountStore.CheckLegacyConsumed(folder, session.Key);
                    return GoogleAccountStore.Write(folder, next, origin.Revision, replaceUnread: false);
                });
            });
        }
        catch (AccountRecordChangedException)
        {
            // (the newer snapshot is taken outside the transaction, then its token asked for)
            bool reloaded;
            try { reloaded = Reload(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { reloaded = false; }
            if (reloaded) throw new StaleRefreshException();
            session.CooldownFor(origin);
            throw new GoogleUnreachableException();
        }
        catch (RefreshPrincipalChangedException)
        {
            Changed(session, session.Demote(NeedsReauthReason.GrantRevoked, origin), GoogleAccountChangeKind.NeedsReauth);
            throw new GoogleSignInRequiredException(session.Key, session.Email);
        }
        catch (Exception error) when (error is not StaleRefreshException && error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"A Google account's refreshed sign-in could not be kept (nothing changed): {AppLog.Describe(error)}");
            session.CooldownFor(origin);
            throw new GoogleUnreachableException(error);
        }
    }

    // ---------------------------------------------------------------- signing in

    /// <summary>
    /// Signs in in the browser for <paramref name="request"/> (one browser sign-in at a time on this PC): the candidate is
    /// checked (the account asked for, by subject too; Google Drive usable with it: E-4), its record written durably (a
    /// staged client promoted with it in one recoverable step, post-audit §7), and only then is it taken in memory and the
    /// browser told (E-2). Never revokes anything (判断 1, M-5).
    /// </summary>
    public async Task<GoogleSignInResult> SignInAsync(GoogleSignInRequest request, Action<string>? openBrowser, Action<string>? attemptFailed, CancellationToken token)
    {
        EnsureLoaded();
        await _interactive.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var flow = FlowForTesting?.Invoke() ?? new GoogleAuth();
            GoogleSignInResult? result = null;
            await flow.SignInAsync(request.Expected?.Email, openBrowser, attemptFailed, token, async (candidate, commitToken) =>
            {
                // (the staged key is promoted together with this sign-in's grant, inside the commit, before anything is
                // published or the browser told it worked, E-5 / post-audit §7)
                result = await CommitSignInAsync(request, candidate, commitToken).ConfigureAwait(false);
                return result.Email;
            }, request.UsePendingClient).ConfigureAwait(false);
            return result!;
        }
        finally { _interactive.Release(); }
    }

    /// <summary>
    /// The commit of a checked sign-in (see <see cref="SignInAsync"/>; post-audit P0-1a): only a candidate whose subject
    /// Google proved is kept, under the key of that very subject (or a new key), never under another principal's. A
    /// subject-less account of the same address migrated from an earlier version proves its own subject with its own
    /// grant first (an inconclusive check leaves it apart). The target asked for (<see cref="GoogleSignInRequest"/>) is
    /// checked before Drive is asked and again inside the transaction.
    /// </summary>
    internal async Task<GoogleSignInResult> CommitSignInAsync(GoogleSignInRequest request, GoogleSignInCandidate candidate, CancellationToken token)
    {
        EnsureLoaded();
        var identity = candidate.Identity;
        if (!identity.HasSubject) throw new IOException(Loc.T("Google アカウントのメールアドレスを確認できませんでした。"));
        RequireTarget(request, candidate);
        // A subject-less account of this address (migrated from an earlier version): its own grant proves its subject.
        var legacy = Sessions.Where(session => !session.Identity.HasSubject && session.Identity.SameEmail(identity))
            .Where(session => request.ExpectedKey is null || request.ExpectedKey == session.Key).ToArray();
        if (legacy is [{ IsActive: true } only])
        {
            // (a refresh, not a bearer kept in memory: its answer's ID token is what proves the subject)
            only.DropAccessTokenUntilSubjectKnown();
            try { await only.AccessTokenAsync(token).ConfigureAwait(false); }
            catch (IOException) when (!token.IsCancellationRequested) { }
        }
        token.ThrowIfCancellationRequested();
        // (a known wrong subject is refused before Drive is asked)
        if (request.ExpectedKey is { } wanted && (Find(wanted) is not { } target || !target.Identity.SameSubject(identity)))
            throw new GoogleWrongAccountException(ExpectedEmail(request, candidate), candidate.Email);
        // Google Drive can be used with it before it is kept ("接続中" means it, E-4).
        await DriveCheckAsync(candidate.AccessToken, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var (result, change) = AccountTransaction(() =>
                {
                    token.ThrowIfCancellationRequested();
                    return CommitCore(request, candidate, identity);
                });
                // (a staged client promoted with this grant: the other accounts follow it before success is said)
                if (request.UsePendingClient)
                {
                    ClientRegistered();
                    GoogleAuth.RaiseChanged();
                }
                GoogleAccounts.Raise(change);
                return result;
            }
            catch (AccountRecordChangedException) when (attempt == 0 && _folder is not null)
            {
                // (a record changed meanwhile, here or by another process: taken, and the commit decided again once)
                Reload();
            }
        }
    }

    /// <summary>The address a refusal names: the one asked for.</summary>
    private string ExpectedEmail(GoogleSignInRequest request, GoogleSignInCandidate candidate) =>
        request.Expected?.Email is { Length: > 0 } email ? email
        : request.ExpectedKey is { } key && Find(key) is { } session ? session.Email : candidate.Email;

    /// <summary>
    /// Whether the candidate is the account asked for: a subject asked for takes only that subject (its address may have
    /// changed); an address asked for (an earlier version's vault, which recorded no subject, or the command line) takes
    /// that address, whatever new subject it proves (it is kept under that subject only).
    /// </summary>
    private static void RequireTarget(GoogleSignInRequest request, GoogleSignInCandidate candidate)
    {
        if (request.Expected is not { } expected) return;
        var matches = expected.HasSubject && !request.EmailHintOnly ? expected.SameSubject(candidate.Identity) : expected.SameEmail(candidate.Identity);
        if (!matches) throw new GoogleWrongAccountException(expected.Email, candidate.Email);
    }

    /// <summary>The durable write of a sign-in and its taking in memory, as one (inside <see cref="AccountTransaction"/>).</summary>
    private (GoogleSignInResult Result, GoogleAccountChange Change) CommitCore(GoogleSignInRequest request, GoogleSignInCandidate candidate, GoogleAccountIdentity identity)
    {
        RequireTarget(request, candidate);
        // The slot of this subject, chosen again inside the transaction (never by address).
        GoogleAccountSession? existing;
        var adopting = false;
        if (request.ExpectedKey is { } wanted)
        {
            existing = Find(wanted);
            if (existing is null || !existing.Identity.SameSubject(identity)) throw new GoogleWrongAccountException(ExpectedEmail(request, candidate), candidate.Email);
        }
        else
        {
            var sameSubject = Sessions.Where(session => session.Identity.SameSubject(identity)).ToArray();
            // (that account's record cannot be read now: nothing is kept for it under another key meanwhile)
            if (sameSubject.Length > 1) throw new AccountRecordUnreadException();
            existing = sameSubject.FirstOrDefault();
            // Fable V-3: a slot migrated from an earlier version whose subject was never learned and that needs a sign-in
            // again (its own grant can no longer prove its subject: refused, or of another client) is that address's own
            // slot. A sign-in of that very address takes it over in place, with the subject Google proved now and this
            // new grant only (its old grant is never reused), and keeps its lineage, instead of leaving a dead slot of
            // the same address beside a new one (which would leave the vaults of that address unresolved). Only exactly
            // one such slot, and none of the proven subject; an active slot still proves its subject with its own grant.
            if (existing is null && Sessions.Where(session => !session.Identity.HasSubject && session.State == GoogleAccountState.NeedsReauth
                        && (session.Identity.SameEmail(identity) || session.LegacyEmail is { } lineage && lineage == identity.NormalizedEmail))
                    .Take(2).ToArray() is [var dormant])
                (existing, adopting) = (dormant, true);
        }
        // (being signed out, or its record unreadable now: nothing is kept for it meanwhile; signing in again comes after)
        if (existing?.State is GoogleAccountState.SigningOut or GoogleAccountState.Unread) throw new AccountRecordUnreadException();
        var refresh = candidate.RefreshToken ?? (adopting ? null : existing?.ReusableRefreshToken(candidate.ClientId))
            ?? throw new IOException(Loc.T("Google からログインを維持するための情報を受け取れませんでした。Google アカウントの「サードパーティ製のアプリとサービス」でこのアプリのアクセスを削除してから、もう一度ログインしてください。"));
        var key = existing?.Key ?? GoogleAccountKey.New();
        var record = new GoogleAccountRecord(key, identity.Sub, candidate.Email, candidate.ClientId, refresh, false, existing?.Rev ?? 0, DateTime.UtcNow, existing?.LegacyEmail);
        GoogleAccountRecord written;
        if (_folder is { } folder)
        {
            GoogleAccountStore.CheckLegacyConsumed(folder, key);
            var (kind, disk) = GoogleAccountStore.Read(folder, key);
            if (kind == AccountRecordRead.Unread) throw new AccountRecordUnreadException();
            long? expectedRev = null;
            if (kind == AccountRecordRead.Read)
            {
                // (a new key's record must not be there; an existing one still the revision and principal this session holds)
                if (existing is null || disk!.Rev != existing.Rev || disk.Identity.HasSubject && !disk.Identity.SameSubject(identity)) throw new AccountRecordChangedException(disk);
                expectedRev = disk.Rev;
            }
            else record = record with { Rev = 0 };
            // (the same subject kept meanwhile under another key, by another process: taken first, never a second key of it)
            if (existing is null || adopting)
                foreach (var other in GoogleAccountStore.List(folder).Where(other => other != key))
                    if (GoogleAccountStore.Read(folder, other) is (AccountRecordRead.Read, { } kept) && kept.Identity.SameSubject(identity))
                        throw new AccountRecordChangedException(kept);
            if (request.UsePendingClient)
                written = GoogleAccountStore.CommitPendingClientAndGrant(folder, record,
                    candidate.ClientFileHash ?? throw new IOException("The staged Google client changed during sign-in."), PendingCommitFaultForTesting);
            else
            {
                // (an ordinary sign-in: the client registered now must still be the one it was made with)
                var client = ClientIdRead.Now();
                if (client.Kind == ClientIdKind.Unknown) throw new AccountRecordUnreadException();
                if (client.Kind != ClientIdKind.Known || client.Id != candidate.ClientId) throw new GoogleClientRejectedException();
                written = GoogleAccountStore.Write(folder, record, expectedRev, replaceUnread: false);
            }
        }
        else
        {
            if (request.UsePendingClient) throw new InvalidOperationException("A staged client is promoted only with a durable account store.");
            written = record with { Rev = record.Rev + 1 };
        }
        var before = existing?.State;
        GoogleAccountSession session;
        lock (_gate)
        {
            session = existing ?? new GoogleAccountSession(this, key, _handler);
            _sessions[key] = session;
        }
        session.Commit(written, candidate.AccessToken, candidate.ExpiresInSeconds, adopting);
        var targeted = request.Expected is not null || request.ExpectedKey is not null;
        var outcome = existing is null
            ? targeted ? GoogleSignInOutcome.SignedIn : GoogleSignInOutcome.Added
            : before == GoogleAccountState.Active
                ? targeted ? GoogleSignInOutcome.SignedIn : GoogleSignInOutcome.AlreadySignedIn
                : GoogleSignInOutcome.Reauthenticated;
        var kindOfChange = existing is null ? GoogleAccountChangeKind.Added : before == GoogleAccountState.Active ? GoogleAccountChangeKind.Refreshed : GoogleAccountChangeKind.Restored;
        return (new GoogleSignInResult(session, outcome), new GoogleAccountChange(key, session.Email, kindOfChange, session.State, session.Identity));
    }

    /// <summary>Asks Drive's about.get with a new sign-in's access token: the Drive API disabled is said (E-4); no answer keeps nothing.</summary>
    private async Task DriveCheckAsync(string accessToken, CancellationToken token)
    {
        if (DriveCheckForTesting is { } check) { await check(accessToken, token).ConfigureAwait(false); return; }
        var api = new DriveApi(_ => Task.FromResult(accessToken), _handler);
        try { await api.AboutAsync(token).ConfigureAwait(false); }
        catch (DriveApiException error) when (error.Reason is "accessNotConfigured" or "SERVICE_DISABLED" || error.StatusCode == HttpStatusCode.Forbidden && error.Message.Contains("SERVICE_DISABLED", StringComparison.Ordinal))
        {
            throw new GoogleDriveApiDisabledException();
        }
    }

    // ---------------------------------------------------------------- signing out (local, per account)

    /// <summary>
    /// The first step of signing out of one account (Fable §5.6): from now on no request goes out for it, and its vaults
    /// resolve as signed out (post-audit P0-2a: their bridges are no longer wanted). The caller then locks its vaults,
    /// waits for their bridges to be disconnected and drained, and calls <see cref="CompleteSignOut"/> (or <see cref="CancelSignOut"/>).
    /// </summary>
    public bool BeginSignOut(GoogleAccountSession session)
    {
        bool began;
        lock (_loading) began = session.BeginSignOut();
        return Changed(session, began, GoogleAccountChangeKind.SigningOut);
    }

    public void CancelSignOut(GoogleAccountSession session)
    {
        lock (_loading) session.CancelSignOut();
        GoogleAccounts.Raise(new(session.Key, session.Email, GoogleAccountChangeKind.Reloaded, session.State, session.Identity));
    }

    /// <summary>
    /// A sign-out whose last step failed (<see cref="CompleteSignOut"/> threw: its record could be neither deleted nor
    /// marked revoked, the store's mutex was not had, the record unreadable or changed; Fable V-3): the account is never
    /// left signing out. It needs a sign-in again (<see cref="NeedsReauthReason.GrantRevoked"/>) and stays so while its
    /// record is that very one; "ログアウト…" can be tried again. True when it was signing out.
    /// </summary>
    public bool FailSignOut(GoogleAccountSession session)
    {
        bool failed;
        lock (_loading) failed = session.FailSignOut();
        // (said as a reload, not as a sign-in Google refused: the user asked to sign out, nothing to sign in to is announced)
        if (failed) GoogleAccounts.Raise(new(session.Key, session.Email, GoogleAccountChangeKind.Reloaded, session.State, session.Identity));
        return failed;
    }

    /// <summary>
    /// Deletes the account's record (on this PC only: nothing is revoked at Google, so every other PC with the same key
    /// stays signed in, 判断 1) and forgets the session, only while it is signing out and its record is still the revision
    /// signed out (post-audit P0-2a/§6: a newer sign-in written meanwhile is never deleted). A record that cannot be
    /// deleted is marked revoked instead, at that same revision; a record unreadable now, or a migration not confirmed
    /// for this key, leaves the account signing out (its grant intact) and throws: the sign-out can be tried again.
    /// </summary>
    public void CompleteSignOut(GoogleAccountSession session)
    {
        var change = AccountTransaction(() =>
        {
            if (session.State != GoogleAccountState.SigningOut) throw new InvalidOperationException("The Google account is not signing out.");
            var expected = session.Rev;
            if (_folder is { } folder)
            {
                GoogleAccountStore.CheckLegacyConsumed(folder, session.Key);
                var (kind, record) = GoogleAccountStore.Read(folder, session.Key);
                if (kind == AccountRecordRead.Unread) throw new AccountRecordUnreadException();
                if (record is not null)
                {
                    if (record.Rev != expected) throw new AccountRecordChangedException(record);
                    bool deleted;
                    try { deleted = GoogleAccountStore.Delete(folder, session.Key, expected); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"A Google account's record could not be deleted: {AppLog.Describe(error)}");
                        var (_, still) = GoogleAccountStore.Read(folder, session.Key);
                        if (still is null || still != record) throw;
                        GoogleAccountStore.Write(folder, record with { RefreshToken = null, Revoked = true }, expected, replaceUnread: false);
                        deleted = true;
                    }
                    if (!deleted) throw new AccountRecordChangedException(null);
                }
            }
            var identity = session.Identity;
            session.MarkRemoved();
            lock (_gate) _sessions.Remove(session.Key);
            return new GoogleAccountChange(session.Key, identity.Email, GoogleAccountChangeKind.Removed, GoogleAccountState.Removed, identity);
        });
        GoogleAccounts.Raise(change);
    }

    /// <summary>A handler that never reaches the network (the simulated accounts of the window's tests).</summary>
    private sealed class NoNetwork : HttpMessageHandler
    {
        // (a refusal Drive does not retry: nothing waits, and no offline pause is set for the other tests' Drives)
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":{"errors":[{"reason":"simulated"}],"message":"No network in the tests."}}""")
            });
    }
}

/// <summary>The accounts of this PC (<see cref="GoogleAccountRegistry"/>), and what changes of them.</summary>
public static class GoogleAccounts
{
    /// <summary>For the tests: another registry, for the test that sets it only.</summary>
    internal static readonly AsyncLocal<GoogleAccountRegistry?> ForTesting = new();

    // (the single-slot file of earlier versions at its own place, never a test's own file of the moment)
    private static readonly Lazy<GoogleAccountRegistry> SharedInstance = new(() => new GoogleAccountRegistry(GoogleAccountStore.DefaultFolder,
        Path.Combine(GoogleAuth.AllTestsFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName), "google-token.bin")));

    private static readonly ConcurrentDictionary<string, GoogleAccountRegistry> Simulated = new(StringComparer.Ordinal);

    /// <summary>The registry in use: this PC's (or, in the tests, the test's own; signed in as one address, a simulated one).</summary>
    public static GoogleAccountRegistry Current => ForTesting.Value
        ?? (GoogleAccount.SignedInForTesting.Value is { } email ? Simulated.GetOrAdd(email, GoogleAccountRegistry.Simulating) : SharedInstance.Value);

    /// <summary>Every account known, by address.</summary>
    public static IReadOnlyList<GoogleAccountSession> All => Current.Sessions;

    /// <summary>The accounts signed in now.</summary>
    public static IReadOnlyList<GoogleAccountSession> Active => Current.ActiveSessions;

    /// <summary>
    /// An account was added, signed in again, needs signing in again, was signed out… (raised from any thread, with
    /// nothing held: whoever shows it marshals to its own).
    /// </summary>
    public static event Action<GoogleAccountChange>? Changed;

    internal static void Raise(GoogleAccountChange change) => Changed?.Invoke(change);
}
