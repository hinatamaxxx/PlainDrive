namespace CryptDrive.Google;

/// <summary>
/// The Google accounts CryptDrive reaches Google Drive with, in short (案A: several at once, <see cref="GoogleAccounts"/>):
/// the user's own Google API client and the accounts' sign-ins, through CryptDrive's own Drive API code (each account's
/// own <see cref="DriveApi"/>). No other program is involved.
/// </summary>
public static class GoogleAccount
{
    /// <summary>For the tests: signed in as this address, without reading this PC's sign-in.</summary>
    internal static readonly AsyncLocal<string?> SignedInForTesting = new();

    /// <summary>Whether at least one Google account is signed in (any account: a vault's own is <see cref="IsVaultAccountSignedIn"/>).</summary>
    public static bool IsSignedIn => GoogleAccounts.Current.ActiveSessions.Count > 0;

    /// <summary>
    /// Whether the Google account of <paramref name="vault"/> is signed in (its storage can be reached with that account's
    /// own sign-in, never another's); true for a vault that is not in Google Drive.
    /// </summary>
    public static bool IsVaultAccountSignedIn(Upload.VaultProfile vault) =>
        Upload.VaultAccounts.Resolve(vault) is Upload.VaultAccount.Bound or Upload.VaultAccount.NotGoogle;

    /// <summary>The first account signed in (by address), or null: for what names one account only (the command line's status).</summary>
    public static string? Email => GoogleAccounts.Current.ActiveSessions.FirstOrDefault()?.Email;

    /// <summary>The Google Cloud project of the user's own client, when one is registered and its project is known.</summary>
    public static string? Project => SignedInForTesting.Value is not null ? "test-project" : GoogleAuth.ClientProject;

    /// <summary>Whether a Google API client of the user's own is registered (signed in or not).</summary>
    public static bool HasOwnClient => SignedInForTesting.Value is not null || GoogleAuth.HasClient;

    /// <summary>"Google Drive API (own client, project …)" or "none", for "status".</summary>
    public static string Describe() => IsSignedIn
        ? $"Google Drive API (own client{(Project is { } project ? $", project {project}" : "")}, {GoogleAccounts.Current.ActiveSessions.Count} account(s))"
        : HasOwnClient ? "none (client registered, not signed in)" : "none";

    /// <summary>Requests to Google so far (for the log).</summary>
    public static long Requests => DriveApi.Counts.Requests;
}
