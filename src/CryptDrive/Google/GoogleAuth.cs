using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CryptDrive.Google;

/// <summary>
/// The Google sign-in of the user's own OAuth client (Google Cloud project), as a desktop app: the browser opens
/// Google's sign-in, which answers on a loopback address only this PC can reach (PKCE). The client's id and secret are
/// read from %APPDATA%\CryptDrive\google-client.json (registered with <see cref="RegisterClient(string)"/>, or staged as
/// google-client.pending.json while a new one is tried: <see cref="StageClient"/>), never shipped with CryptDrive.
/// <para>
/// Since multi-account (案A) the accounts themselves are kept by <see cref="GoogleAccounts"/>: one sealed record and one
/// <see cref="GoogleAccountSession"/> (with its own <see cref="DriveApi"/>) per Google account. An instance of this class
/// is the host of one browser sign-in (its loopback listener, the code exchange and the checks, then the commit the caller
/// gives: <see cref="SignInCommit"/>, which writes the account's record durably before the browser is told it worked).
/// Without a commit (the tests of the page and the port), the instance keeps the one account it signed in as, in the
/// single-slot record of earlier versions (<see cref="TokenFile"/>, which <see cref="GoogleAccounts"/> migrates).
/// </para>
/// </summary>
public sealed class GoogleAuth
{
    public const string DriveScope = "https://www.googleapis.com/auth/drive";
    private const string Scopes = "openid email " + DriveScope;
    /// <summary>How long the sign-in waits for Google's answer in the browser before it gives up.</summary>
    public static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The loopback port Google answers the sign-in on (http://127.0.0.1:47820; a desktop app's client takes any port of
    /// the loopback address): always the same, so a browser that remembers the address ("常に開く" for the page's
    /// cryptdrive: link, before the official page is there) remembers one, not a new one at every sign-in. It is outside
    /// Windows' dynamic ports (49152–65535: the ports of outgoing connections, and the ranges Hyper-V and WSL reserve);
    /// when it is taken all the same (another sign-in under way), any free port is used.
    /// </summary>
    public const int LoopbackPort = AppBrand.OAuthLoopbackPort;

    /// <summary>How long the official page (<see cref="GoogleAuthPage.OfficialPage"/>) is given to answer (asked while the user is on Google's page).</summary>
    internal static readonly TimeSpan OfficialPageCheckTimeout = TimeSpan.FromSeconds(4);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    /// <summary>For the tests: the client the token endpoint is asked with, for the test that sets it only (Fable V-4: a token endpoint that never answers).</summary>
    internal static readonly AsyncLocal<HttpClient?> TokenHttpForTesting = new();
    /// <summary>For the tests: stubs pre-purchase OAuth client connectivity verification when offline.</summary>
    internal static readonly AsyncLocal<Func<string, string, CancellationToken, Task>?> VerifyClientForTesting = new();
    /// <summary>The DPAPI entropy of the single-slot record of earlier versions (google-token.bin).</summary>
    internal static readonly byte[] LegacyEntropy = Encoding.UTF8.GetBytes(AppBrand.Name + " Google sign-in");
    private readonly object _gate = new();
    private string? _refreshToken;
    /// <summary>The client the refresh token was given to (a token is only good with its own client).</summary>
    private string? _tokenClientId;

    /// <summary>For the tests: what posts to Google's token endpoint instead of the network.</summary>
    internal Func<Dictionary<string, string>, CancellationToken, Task<JsonNode>>? PostTokenForTesting { get; set; }

    /// <summary>For the tests: signed in as <paramref name="email"/> with a refresh token, without the browser.</summary>
    internal void SignInForTesting(string email, string refreshToken, string clientId)
    {
        lock (_gate) (Email, _refreshToken, _tokenClientId) = (email, refreshToken, clientId);
    }

    /// <summary>The account this instance signed in as (single-slot use only), or null.</summary>
    public string? Email { get; private set; }

    /// <summary>Raised after the Google API client was registered or replaced (the accounts' own changes: <see cref="GoogleAccounts.Changed"/>).</summary>
    public static event Action? Changed;

    public static string ClientFile => ClientFileForTesting.Value ?? Path.Combine(AllTestsFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppBrand.AppDataFolderName), "google-client.json");

    /// <summary>
    /// A new client JSON being tried (案A, E-5): the client registered and every account signed in with it stay as they
    /// are until a sign-in with the new one has worked (<see cref="PromotePendingClient"/>); called off or failed, this
    /// file goes (<see cref="DiscardPendingClient"/>) and nothing changed.
    /// </summary>
    public static string PendingClientFile => Path.Combine(Path.GetDirectoryName(ClientFile)!, "google-client.pending.json");

    /// <summary>The single-slot sign-in of earlier versions (read once, to migrate it: <see cref="GoogleAccounts"/>).</summary>
    public static string TokenFile => TokenFileForTesting.Value ?? Path.Combine(AllTestsFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName), "google-token.bin");

    /// <summary>For the tests: other files, for the test that sets them only (this PC's sign-in is never touched).</summary>
    internal static readonly AsyncLocal<string?> ClientFileForTesting = new();
    internal static readonly AsyncLocal<string?> TokenFileForTesting = new();
    /// <summary>For the tests: explicit candidate paths for sister app client detection.</summary>
    internal static readonly AsyncLocal<IReadOnlyList<string>?> SisterClientCandidatesForTesting = new();

    /// <summary>For the tests: the folder of the client and the single-slot sign-in for every test (never this PC's own).</summary>
    internal static string? AllTestsFolder { get; set; }

#if !STORE_BUILD
    internal enum DevSisterPreviewMode
    {
        Off,
        SisterAvailableUnconfigured,
        CleanUnconfigured
    }

    internal static readonly SisterClientInfo SyntheticPreviewSisterClient = new(
        AppBrand.SisterName,
        "<dev-preview>/CryptDrive/google-client.json",
        "preview-sister-client.apps.googleusercontent.com",
        "preview-secret",
        "cryptdrive-plaindrive-demo");

    private static int _devSisterPreviewMode;
    private static int _devSisterPreviewImported;

    internal static DevSisterPreviewMode SisterPreviewMode
    {
        get => (DevSisterPreviewMode)Volatile.Read(ref _devSisterPreviewMode);
        set
        {
            Volatile.Write(ref _devSisterPreviewImported, 0);
            Volatile.Write(ref _devSisterPreviewMode, (int)value);
            Changed?.Invoke();
        }
    }

    internal static bool IsSisterPreviewActive => SisterPreviewMode != DevSisterPreviewMode.Off;

    internal static void ResetSisterPreviewImported()
    {
        Volatile.Write(ref _devSisterPreviewImported, 0);
    }
#endif

    /// <summary>Whether the Google Cloud client (google-client.json) is registered.</summary>
    public static bool HasClient
    {
        get
        {
#if !STORE_BUILD
            if (IsSisterPreviewActive)
                return Volatile.Read(ref _devSisterPreviewImported) != 0;
#endif
            return File.Exists(ClientFile);
        }
    }

    /// <summary>The registered Google Cloud client (id, secret, project), or null when unconfigured.</summary>
    internal static (string Id, string Secret, string? Project)? CurrentClient
    {
        get
        {
#if !STORE_BUILD
            if (IsSisterPreviewActive)
            {
                return Volatile.Read(ref _devSisterPreviewImported) != 0
                    ? (SyntheticPreviewSisterClient.Id, SyntheticPreviewSisterClient.Secret, SyntheticPreviewSisterClient.Project)
                    : null;
            }
#endif
            try { return HasClient ? ReadClientJson(File.ReadAllText(ClientFile)) : null; }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>The Google Cloud project of the registered client (not secret), or null.</summary>
    public static string? ClientProject => CurrentClient?.Project;

    /// <summary>The id of the registered client (not secret), or null when there is none or it cannot be read now.</summary>
    internal static string? RegisteredClientId => CurrentClient?.Id;

    private static (string Id, string Secret)? RegisteredClientCredentials =>
        CurrentClient is { } current ? (current.Id, current.Secret) : null;

    private const int MaxSisterClientFileBytes = 64 * 1024;

    /// <summary>
    /// Candidate paths where the sister app's <c>google-client.json</c> may exist (MSIX LocalCache\Roaming and
    /// unpackaged %APPDATA%). Under test isolation (unless <see cref="SisterClientCandidatesForTesting"/> is set),
    /// returns an empty list so tests never touch the developer PC's real profile directories.
    /// </summary>
    internal static IReadOnlyList<string> SisterClientCandidatePaths()
    {
        if (SisterClientCandidatesForTesting.Value is { } testPaths)
            return testPaths;

        // Test isolation guard: never scan real %APPDATA% / %LOCALAPPDATA%\Packages during automated tests.
        if (ClientFileForTesting.Value is not null || AllTestsFolder is not null || Upload.AppSettings.PathForTesting.Value is not null)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>(4);
        void AddCandidate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (seen.Add(full)) paths.Add(full);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
            {
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (!string.IsNullOrWhiteSpace(userProfile))
            AddCandidate(Path.Combine(userProfile, "AppData", "Local", "Packages", AppBrand.SisterStoreFamilyName, "LocalCache", "Roaming", AppBrand.SisterAppDataFolderName, "google-client.json"));
        if (!string.IsNullOrWhiteSpace(localAppData))
            AddCandidate(Path.Combine(localAppData, "Packages", AppBrand.SisterStoreFamilyName, "LocalCache", "Roaming", AppBrand.SisterAppDataFolderName, "google-client.json"));
        if (!string.IsNullOrWhiteSpace(appData))
            AddCandidate(Path.Combine(appData, AppBrand.SisterAppDataFolderName, "google-client.json"));
        if (!string.IsNullOrWhiteSpace(userProfile))
            AddCandidate(Path.Combine(userProfile, "AppData", "Roaming", AppBrand.SisterAppDataFolderName, "google-client.json"));

        return paths;
    }

    /// <summary>
    /// Safely probes sister app <c>google-client.json</c> locations (read-only, rejecting symlinks/junctions and
    /// oversized files) and returns the most recently modified valid desktop OAuth client, or <c>null</c>.
    /// </summary>
    public static SisterClientInfo? TryFindSisterClient(bool excludeRegisteredClient = true)
    {
#if !STORE_BUILD
        if (IsSisterPreviewActive)
        {
            if (SisterPreviewMode != DevSisterPreviewMode.SisterAvailableUnconfigured)
                return null;
            if (excludeRegisteredClient && Volatile.Read(ref _devSisterPreviewImported) != 0)
                return null;
            return SyntheticPreviewSisterClient;
        }
#endif
        string? ownClientPath = null;
        try { ownClientPath = Path.GetFullPath(ClientFile); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or SecurityException) { }

        (SisterClientInfo Info, DateTime LastWriteUtc)? best = null;
        foreach (var candidate in SisterClientCandidatePaths())
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                var fullPath = Path.GetFullPath(candidate);
                if (ownClientPath is not null && string.Equals(fullPath, ownClientPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                var info = new FileInfo(fullPath);
                if (!info.Exists) continue;
                if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) continue;
                if (info.Directory is not { } dir || !dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (info.Length <= 0 || info.Length > MaxSisterClientFileBytes) continue;

                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length <= 0 || stream.Length > MaxSisterClientFileBytes) continue;
                var buffer = new byte[MaxSisterClientFileBytes + 1];
                var totalRead = 0;
                while (totalRead < buffer.Length)
                {
                    var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                    if (read == 0) break;
                    totalRead += read;
                }
                if (totalRead <= 0 || totalRead > MaxSisterClientFileBytes) continue;

                using var memory = new MemoryStream(buffer, 0, totalRead, writable: false);
                using var reader = new StreamReader(memory, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var (id, secret, project) = ReadClientJson(reader.ReadToEnd());
                var lastWriteUtc = info.LastWriteTimeUtc;
                if (best is null || lastWriteUtc > best.Value.LastWriteUtc)
                    best = (new SisterClientInfo(AppBrand.SisterName, fullPath, id, secret, project), lastWriteUtc);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or SecurityException or ArgumentException or NotSupportedException)
            {
            }
        }

        if (best is null) return null;
        if (excludeRegisteredClient
            && RegisteredClientCredentials is { } own
            && string.Equals(own.Id, best.Value.Info.Id, StringComparison.Ordinal)
            && string.Equals(own.Secret, best.Value.Info.Secret, StringComparison.Ordinal))
            return null;
        return best.Value.Info;
    }

    /// <summary>Whether this instance holds a sign-in (single-slot use only).</summary>
    public bool IsSignedIn
    {
        get { lock (_gate) return _refreshToken is { Length: > 0 }; }
    }

    // ---------------------------------------------------------------- the client

    /// <summary>
    /// The id, secret and project of a desktop app's client JSON from Google Cloud (its "installed" part). A web
    /// application's client ("web") and anything else are refused with what to do instead.
    /// </summary>
    public static (string Id, string Secret, string? Project) ReadClientJson(string text)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch (JsonException) { root = null; }
        if (root?["web"] is not null && root["installed"] is null)
            throw new InvalidOperationException(Loc.T("これは「ウェブ アプリケーション」用の OAuth クライアント JSON です。PlainDrive で使うには、Google Cloud で種類「デスクトップ アプリ」のクライアントを作成し、その JSON を選んでください。"));
        var client = root?["installed"];
        if (client is null || (string?)client["client_id"] is not { } id || id.Trim().Length == 0 || (string?)client["client_secret"] is not { } secret || secret.Trim().Length == 0)
            throw new InvalidOperationException(Loc.T("Google Cloud の「デスクトップ アプリ」用 OAuth クライアント JSON ではありません。"));
        return (id.Trim(), secret.Trim(), (string?)client["project_id"]);
    }

    /// <summary>
    /// Verifies that <paramref name="clientId"/> and <paramref name="clientSecret"/> are accepted by Google's OAuth
    /// token server without signing in to any Google account: posts a dummy authorization_code probe to Google's fixed
    /// token endpoint and treats <c>invalid_grant</c> / <c>invalid_request</c> as verified connectivity, rejecting
    /// <c>invalid_client</c> / <c>deleted_client</c> / <c>unauthorized_client</c> and network/5xx failures.
    /// </summary>
    public static async Task VerifyClientConnectivityAsync(string clientId, string clientSecret, string? tokenUri = null, CancellationToken cancellationToken = default)
    {
        clientId = clientId.Trim();
        clientSecret = clientSecret.Trim();
        if (clientId.Length == 0 || clientSecret.Length == 0)
            throw new InvalidOperationException(Loc.T("クライアント ID とクライアント シークレットを入力してください。"));
        if (!string.IsNullOrWhiteSpace(tokenUri)
            && !string.Equals(tokenUri.Trim(), "https://oauth2.googleapis.com/token", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(tokenUri.Trim(), "https://www.googleapis.com/oauth2/v4/token", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(Loc.T("Google Cloud の「デスクトップ アプリ」用 OAuth クライアント JSON ではありません。"));
        }
        if (VerifyClientForTesting.Value is { } stub)
        {
            await stub(clientId, clientSecret, cancellationToken);
            return;
        }
#if !STORE_BUILD
        if (IsSisterPreviewActive
            && string.Equals(clientId, SyntheticPreviewSisterClient.Id, StringComparison.Ordinal)
            && string.Equals(clientSecret, SyntheticPreviewSisterClient.Secret, StringComparison.Ordinal))
        {
            return;
        }
#endif
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = $"{AppBrand.UriScheme}_connectivity_probe",
            ["redirect_uri"] = "http://127.0.0.1",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret
        };
        HttpResponseMessage response;
        try
        {
            response = await (TokenHttpForTesting.Value ?? Http).PostAsync(
                "https://oauth2.googleapis.com/token",
                new FormUrlEncodedContent(form),
                cancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or IOException || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new IOException(Loc.T("Google の認証サーバーへ接続できませんでした。インターネット接続を確認してからもう一度お試しください。"), error);
        }
        using (response)
        {
            string body;
            try { body = await response.Content.ReadAsStringAsync(cancellationToken); }
            catch (Exception error) when (error is HttpRequestException or IOException || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new IOException(Loc.T("Google の認証サーバーへ接続できませんでした。インターネット接続を確認してからもう一度お試しください。"), error);
            }
            if ((int)response.StatusCode >= 500)
                throw new IOException(Loc.T("Google の認証サーバーへ接続できませんでした。インターネット接続を確認してからもう一度お試しください。"));
            JsonNode? json;
            try { json = JsonNode.Parse(body); }
            catch (JsonException) { json = null; }
            var oauthError = Text(json?["error"]);
            if (oauthError is "invalid_client" or "deleted_client" or "unauthorized_client")
                throw new InvalidOperationException(Loc.T("この接続キー（JSON）は Google Cloud 側で無効または削除されています。Google Cloud で有効な「デスクトップ アプリ」用の JSON キーを作成して選択してください。"));
            if (oauthError is "invalid_grant" or "invalid_request")
                return;
            throw new IOException(Loc.T("Google の認証サーバーへ接続できませんでした。インターネット接続を確認してからもう一度お試しください。"));
        }
    }

    /// <summary>Registers the desktop app's client JSON downloaded from Google Cloud (a file of another kind is refused).</summary>
    public static void RegisterClient(string clientJsonPath)
    {
        var (id, secret, project) = ReadClientJson(File.ReadAllText(clientJsonPath));
        RegisterClient(id, secret, project);
    }

    /// <summary>
    /// Registers the user's own client. The accounts signed in with another client are not forgotten: they need signing
    /// in again (<see cref="NeedsReauthReason.ClientChanged"/>, known without asking Google), and work again as they were
    /// if the old client is registered again.
    /// </summary>
    public static void RegisterClient(string clientId, string clientSecret, string? project)
    {
#if !STORE_BUILD
        if (IsSisterPreviewActive)
        {
            Volatile.Write(ref _devSisterPreviewImported, 1);
            Changed?.Invoke();
            return;
        }
#endif
        // (under the accounts' store mutex, after any cut-short client change is settled: post-audit §7)
        GoogleAccounts.Current.ClientFileTransaction(() =>
        {
            WriteClient(ClientFile, clientId, clientSecret, project);
            DiscardPendingClientCore();
        });
        GoogleAccounts.Current.ClientRegistered();
        Changed?.Invoke();
    }

    /// <summary>Raises <see cref="Changed"/> (a staged client was promoted with its grant: post-audit §7).</summary>
    internal static void RaiseChanged() => Changed?.Invoke();

    /// <summary>
    /// Stages a new client JSON (案A, E-5) without touching the one registered: it is used by the next sign-in that asks
    /// for it (<see cref="GoogleSignInRequest.UsePendingClient"/>) and registered only once that sign-in worked.
    /// </summary>
    public static (string Id, string? Project, string Hash) StageClient(string clientJsonPath)
    {
        var (id, secret, project) = ReadClientJson(File.ReadAllText(clientJsonPath));
        return StageClient(id, secret, project);
    }

    /// <summary>Stages a manually entered client ID and secret (案A, E-5) without touching the registered client or writing a temp file.</summary>
    public static (string Id, string? Project, string Hash) StageClient(string id, string secret, string? project)
    {
        string hash = "";
        GoogleAccounts.Current.ClientFileTransaction(() =>
        {
            WriteClient(PendingClientFile, id, secret, project);
            hash = GoogleAccountStore.Hash(File.ReadAllBytes(PendingClientFile));
        });
        return (id, project, hash);
    }

    /// <summary>
    /// The staged client becomes the registered one in one step, when it holds the same client (a new secret only: no
    /// grant changes, post-audit §7): only the very bytes staged (<paramref name="expectedHash"/>) of the client registered
    /// now; a staged file missing or changed meanwhile throws, and nothing changes. Another client is promoted only
    /// together with the grant of a sign-in made with it (<see cref="GoogleAccountStore.CommitPendingClientAndGrant"/>).
    /// </summary>
    public static void PromotePendingClient(string expectedHash)
    {
        GoogleAccounts.Current.ClientFileTransaction(() =>
        {
            byte[] staged;
            try { staged = File.ReadAllBytes(PendingClientFile); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { throw new IOException("The staged Google client is missing.", error); }
            if (GoogleAccountStore.Hash(staged) != expectedHash) throw new IOException("The staged Google client changed meanwhile.");
            var id = ReadClientJson(Encoding.UTF8.GetString(staged)).Id;
            if (id != RegisteredClientId) throw new IOException("The staged Google client is another client than the one registered.");
            File.Move(PendingClientFile, ClientFile, overwrite: true);
        });
        GoogleAccounts.Current.ClientRegistered();
        Changed?.Invoke();
    }

    /// <summary>The staged client goes (called off, or failed): the registered one and every account stay as they were.</summary>
    public static void DiscardPendingClient()
    {
        try { GoogleAccounts.Current.ClientFileTransaction(DiscardPendingClientCore); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not delete the staged Google client: {Windows.AppLog.Describe(error)}"); }
    }

    /// <summary>Deletes the staged client file only (never the intent of a promotion under way: the store settles that).</summary>
    private static void DiscardPendingClientCore()
    {
        try { if (File.Exists(PendingClientFile)) File.Delete(PendingClientFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not delete the staged Google client: {Windows.AppLog.Describe(error)}"); }
    }

    private static void WriteClient(string path, string clientId, string clientSecret, string? project)
    {
        clientId = clientId.Trim();
        clientSecret = clientSecret.Trim();
        if (clientId.Length == 0 || clientSecret.Length == 0) throw new ArgumentException(Loc.T("クライアント ID とクライアント シークレットを入力してください。"));
        var installed = new JsonObject
        {
            ["client_id"] = clientId, ["client_secret"] = clientSecret,
            ["auth_uri"] = "https://accounts.google.com/o/oauth2/auth", ["token_uri"] = "https://oauth2.googleapis.com/token",
            ["redirect_uris"] = new JsonArray("http://localhost")
        };
        if (project is { Length: > 0 }) installed["project_id"] = project;
        WriteAtomically(path, Encoding.UTF8.GetBytes(new JsonObject { ["installed"] = installed }.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
    }

    /// <summary>The registered client's id and secret (or the staged one's), read now; throws when there is none.</summary>
    internal static (string Id, string Secret) ClientCredentials(bool pending = false)
    {
        var (id, secret, _) = ClientCredentialsWithHash(pending);
        return (id, secret);
    }

    /// <summary>
    /// As <see cref="ClientCredentials"/>, with the digest of the very bytes they were read from (post-audit §7: a staged
    /// client is promoted only while it is still those bytes).
    /// </summary>
    internal static (string Id, string Secret, string Hash) ClientCredentialsWithHash(bool pending = false)
    {
        var file = pending ? PendingClientFile : ClientFile;
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException(Loc.T("Google Cloud の接続キー（google-client.json）が登録されていません。"), error);
        }
        var (id, secret, _) = ReadClientJson(Encoding.UTF8.GetString(bytes));
        return (id, secret, GoogleAccountStore.Hash(bytes));
    }

    // ---------------------------------------------------------------- the single-slot record of earlier versions

    /// <summary>
    /// The single-slot sign-in of earlier versions as this instance (the tests of the sign-in's page and port, and what
    /// <see cref="GoogleAccounts"/> migrates). A file that cannot be read is said and left alone (never taken for "none"
    /// when it is migrated: <see cref="ReadLegacy"/>).
    /// </summary>
    internal static GoogleAuth Load(string tokenFile)
    {
        var auth = new GoogleAuth();
        try
        {
            if (ReadLegacy(tokenFile) is { } legacy)
                (auth.Email, auth._refreshToken, auth._tokenClientId) = (legacy.Email, legacy.RefreshToken, legacy.ClientId);
        }
        catch (Exception error) when (error is IOException or CryptographicException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not read the Google sign-in: {error.Message}");
        }
        return auth;
    }

    /// <summary>
    /// The single-slot record, three-valued (post-audit §5): null only when there is none; its address, refresh token and
    /// client when it was read and every one of them is a string that is not blank; an exception when it is there and
    /// cannot be read now, or is not understood (a field missing, blank or of another type: never taken for "none", the
    /// file is kept).
    /// </summary>
    internal static (string Email, string RefreshToken, string ClientId)? ReadLegacy(string tokenFile)
    {
        if (Windows.DurableFile.Read(tokenFile, LegacyEntropy) is not { } bytes) return null;
        if (JsonNode.Parse(bytes) is not JsonObject json
            || Text(json["email"]) is not { } email
            || Text(json["refresh_token"]) is not { } refresh
            || Text(json["client_id"]) is not { } client)
            throw new JsonException("The legacy Google sign-in is not understood.");
        return (email, refresh, client);
    }

    private void Save()
    {
        string json;
        lock (_gate) json = new JsonObject { ["email"] = Email, ["refresh_token"] = _refreshToken, ["client_id"] = _tokenClientId }.ToJsonString();
        Windows.DurableFile.Write(TokenFile, Encoding.UTF8.GetBytes(json), LegacyEntropy);
    }

    // ---------------------------------------------------------------- the sign-in

    /// <summary>
    /// Signs in in the browser and keeps the account. <paramref name="expectedEmail"/>, when given, must be the account
    /// chosen (the one whose Drive holds the vaults); another account is refused. <paramref name="openBrowser"/> gets the
    /// address to open (by default the desktop's browser opens it). Gives up after <see cref="SignInTimeout"/>.
    /// </summary>
    public Task<string> SignInAsync(string? expectedEmail, Action<string>? openBrowser, CancellationToken token) =>
        SignInAsync(expectedEmail, openBrowser, attemptFailed: null, token);

    /// <summary>
    /// Signs in in the browser (see the other overload) and keeps the account only once everything was checked: the
    /// code is exchanged for tokens, the account's address read, the account the one asked for, Google Drive's access
    /// granted and a refresh token there. Until then the sign-in held before (another account, or this one) stays as it
    /// was, whatever happens (called off, refused, Drive's checkbox left off, the time up). Only then does the browser get
    /// its page (<see cref="GoogleAuthPage"/>), saying what really happened.
    /// <para>
    /// Google answers on <see cref="LoopbackPort"/> (any free port when it is taken). Connected and called off send the
    /// browser on to CryptDrive's own page on its website (302 Found to <see cref="GoogleAuthPage.ConnectedAddress"/> /
    /// <see cref="GoogleAuthPage.CancelledAddress"/>) when that page answers as itself (asked meanwhile, within
    /// <see cref="OfficialPageCheckTimeout"/>); otherwise, offline or before it is published, the page comes from here as before.
    /// </para>
    /// <para>
    /// Google Drive's checkbox left off is not the end: the page says so with "もう一度 Google の画面を開いてやり直す" (Google's
    /// page again), and this sign-in goes on waiting for it, within the same <see cref="SignInTimeout"/>;
    /// <paramref name="attemptFailed"/> is told why meanwhile (the window says it, and lets the sign-in be started again).
    /// When the time is up after such a try, its reason is what is thrown (not only "the time is up").
    /// </para>
    /// <para>
    /// <paramref name="commit"/> (案A): what keeps the checked candidate (<see cref="GoogleAccounts"/> writes the account's own
    /// record durably first, then switches memory, E-2); it returns the address to show, or throws (an
    /// <see cref="IOException"/> is said on the browser's page, and nothing was kept). Without one, this instance keeps it
    /// (single-slot). <paramref name="pendingClient"/> signs in with the staged client (<see cref="StageClient"/>).
    /// </para>
    /// </summary>
    public async Task<string> SignInAsync(string? expectedEmail, Action<string>? openBrowser, Action<string>? attemptFailed, CancellationToken token,
        SignInCommit? commit = null, bool pendingClient = false)
    {
        // (the digest of the very bytes the credentials were read from: a staged client is promoted only while it is them, §7)
        var (clientId, clientSecret, clientHash) = ClientCredentialsWithHash(pendingClient);
        using var timeout = new CancellationTokenSource(SignInTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using var listener = ListenOnLoopback();
        var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        // (whether CryptDrive's own page is there to send the browser on to at the end: asked now, while the user is on Google's page)
        var officialPage = OfficialPageThereAsync(token);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));
        var url = "https://accounts.google.com/o/oauth2/v2/auth?" + Query(new()
        {
            ["client_id"] = clientId, ["redirect_uri"] = redirect, ["response_type"] = "code", ["scope"] = Scopes,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["state"] = state,
            // (the account is always chosen in the browser; a targeted sign-in suggests its own with login_hint)
            ["access_type"] = "offline", ["prompt"] = "select_account consent", ["login_hint"] = expectedEmail?.Trim() ?? "",
            ["hl"] = GoogleLanguageCode(Loc.EffectiveLanguage)
        });
        (openBrowser ?? (address => Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })))(url);

        // (what went wrong with the last try that the sign-in still waits after: said when the time is up)
        Exception? lastTry = null;
        try
        {
            using (linked.Token.Register(listener.Stop))
            {
                while (true)
                {
                    // (the browser's connection; for the tests, one of theirs: no socket, nothing a filter on this PC can cut)
                    using var client = AcceptForTesting is null ? await listener.AcceptTcpClientAsync(linked.Token) : null;
                    await using var stream = client?.GetStream() ?? await AcceptForTesting!(linked.Token);
                    // A browser opens connections ahead of need that may never send a request (Chrome's and Edge's
                    // pre-connects), and a tab may close one half way: such a connection is given a few seconds and
                    // dropped, never left to hold up the one that brings the answer (neon M-05).
                    string request;
                    using (var reading = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                    {
                        reading.CancelAfter(TimeSpan.FromSeconds(5));
                        try { request = await ReadRequestLineAsync(stream, reading.Token); }
                        catch (Exception error) when (!linked.IsCancellationRequested && error is OperationCanceledException or IOException or SocketException) { continue; }
                    }
                    var query = request.Split(' ').ElementAtOrDefault(1) is { } target && target.Contains('?') ? Parse(target[(target.IndexOf('?') + 1)..]) : [];
                    // (only Google's answer to this sign-in: its state; anything else, a favicon too, is not found)
                    if (query.GetValueOrDefault("state") != state || !query.ContainsKey("code") && !query.ContainsKey("error"))
                    {
                        await AnswerAsync(stream, 404, "", linked.Token);
                        continue;
                    }
                    if (!query.ContainsKey("code"))
                    {
                        // Called off on Google's page ("キャンセル", access_denied): nothing changed.
                        if (await officialPage) await AnswerAsync(stream, 302, GoogleAuthPage.Redirecting(GoogleAuthPage.CancelledAddress()), linked.Token, GoogleAuthPage.CancelledAddress());
                        else await AnswerAsync(stream, 200, GoogleAuthPage.Cancelled(), linked.Token);
                        throw new OperationCanceledException(Loc.T("ログインを取りやめました。"));
                    }
                    string email;
                    // (the exchange and the commit are bound to the sign-in's own deadline too: none ends after it, Sol P1-2)
                    try { email = await CompleteSignInAsync(query["code"], clientId, clientSecret, redirect, verifier, expectedEmail, commit, linked.Token, clientHash); }
                    catch (GoogleDriveNotGrantedException error)
                    {
                        // Drive's checkbox was left off: nothing was kept, and this sign-in waits for Google's page again.
                        lastTry = error;
                        await AnswerAsync(stream, 200, GoogleAuthPage.DriveNotGranted(url), linked.Token);
                        attemptFailed?.Invoke(error.Message);
                        continue;
                    }
                    catch (Exception error) when (error is IOException or HttpRequestException or JsonException or FormatException or InvalidOperationException or UnauthorizedAccessException && !linked.IsCancellationRequested)
                    {
                        await AnswerAsync(stream, 200, GoogleAuthPage.Failed(error.Message), linked.Token);
                        throw;
                    }
                    // Kept: the page says so (and opens CryptDrive), and nothing that happens to the browser undoes it.
                    // CryptDrive's own page on its website when it is there (the address bar, and the origin the browser
                    // asks to open CryptDrive for, are then https://hinatamaxxx.github.io), this one's otherwise.
                    if (await officialPage)
                    {
                        var address = GoogleAuthPage.ConnectedAddress(email);
                        await AnswerAsync(stream, 302, GoogleAuthPage.Redirecting(address), CancellationToken.None, address);
                    }
                    else await AnswerAsync(stream, 200, GoogleAuthPage.Connected(email), CancellationToken.None);
                    return email;
                }
            }
        }
        catch (Exception error) when (timeout.IsCancellationRequested && !token.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            if (lastTry is not null) throw new IOException(lastTry.Message, lastTry);
            throw new TimeoutException(Loc.F("{0} 分以内にブラウザーでのログインが完了しなかったため中止しました。もう一度「Googleにログイン」を押してください。", (int)SignInTimeout.TotalMinutes));
        }
        // ("ログインをやめる": the listener stopped first may say so as a socket's or a disposed object's error; it is the
        // cancellation asked for, E-17)
        catch (Exception error) when (token.IsCancellationRequested && error is SocketException or ObjectDisposedException or IOException)
        {
            throw new OperationCanceledException(Loc.T("ログインを取りやめました。"), error, token);
        }
    }

    /// <summary>
    /// Exchanges Google's code for tokens and checks everything before anything is kept: the account's address (and its
    /// subject), the account asked for, Google Drive's access (<see cref="GoogleDriveNotGrantedException"/> when its
    /// checkbox was left off), an access token and its time. Then the commit keeps it (see <see cref="SignInAsync(string?, Action{string}?, Action{string}?, CancellationToken, SignInCommit?, bool)"/>).
    /// </summary>
    private async Task<string> CompleteSignInAsync(string code, string clientId, string clientSecret, string redirect, string verifier, string? expectedEmail,
        SignInCommit? commit, CancellationToken token, string? clientHash = null)
    {
        var reply = await PostAsync(new()
        {
            ["code"] = code, ["client_id"] = clientId, ["client_secret"] = clientSecret, ["redirect_uri"] = redirect,
            ["grant_type"] = "authorization_code", ["code_verifier"] = verifier
        }, token);
        var (email, sub) = IdentityFromIdToken(Text(reply["id_token"]));
        if (email is null) throw new IOException(Loc.T("Google アカウントのメールアドレスを確認できませんでした。"));
        // (a single-slot sign-in for one account: another is refused before anything else; the accounts' own targeted
        // sign-in decides in its commit, by subject too)
        if (commit is null && expectedEmail is { Length: > 0 } && !email.Equals(expectedEmail.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new IOException(Loc.F("{0} ではなく {1} でログインしました。{2} を選んで、もう一度ログインしてください。", expectedEmail, email, expectedEmail));
        if (!(Text(reply["scope"]) ?? "").Split(' ').Contains(DriveScope))
            throw new GoogleDriveNotGrantedException();
        // (the access token and its time are checked before anything changes: a reply without one keeps what was held)
        var access = Text(reply["access_token"]) ?? throw new IOException(Loc.T("Google からアクセス用の情報を受け取れませんでした。"));
        var candidate = new GoogleSignInCandidate(email, sub, clientId, access, Text(reply["refresh_token"]), ExpiresIn(reply)) { ClientFileHash = clientHash };
        if (commit is not null) return await commit(candidate, token);
        lock (_gate)
        {
            // Google may leave out the refresh token when this client was allowed before: the one kept for the same
            // account and client goes on (nothing else could refresh the access later). An empty one is none (Sol P1-1).
            var refresh = candidate.RefreshToken;
            if (refresh is null && _refreshToken is not null && _tokenClientId == clientId && string.Equals(Email, email, StringComparison.OrdinalIgnoreCase))
                refresh = _refreshToken;
            if (refresh is null) throw new IOException(Loc.T("Google からログインを維持するための情報を受け取れませんでした。Google アカウントの「サードパーティ製のアプリとサービス」でこのアプリのアクセスを削除してから、もう一度ログインしてください。"));
            candidate = candidate with { RefreshToken = refresh };
        }
        // Written durably first, then kept in memory (E-2): a record that could not be written changes nothing.
        string? replaced;
        lock (_gate) replaced = _refreshToken is { } before && !string.Equals(Email, email, StringComparison.OrdinalIgnoreCase) && before != candidate.RefreshToken ? before : null;
        var json = new JsonObject { ["email"] = email, ["refresh_token"] = candidate.RefreshToken, ["client_id"] = clientId }.ToJsonString();
        Windows.DurableFile.Write(TokenFile, Encoding.UTF8.GetBytes(json), LegacyEntropy);
        lock (_gate) (Email, _refreshToken, _tokenClientId) = (email, candidate.RefreshToken, clientId);
        // (the single slot switched to another account lets the one switched from go at Google, quietly; the accounts of
        // 案A never revoke on their own: a local sign-out keeps every other PC signed in, Fable E-11/M-5)
        if (replaced is not null) _ = RevokeQuietlyAsync(replaced);
        return email;
    }

    /// <summary>The seconds a token reply says its access token lasts (a malformed or missing one: an hour), bounded.</summary>
    internal static int ExpiresIn(JsonNode reply)
    {
        var node = reply["expires_in"];
        long seconds = node is JsonValue value && (value.TryGetValue<long>(out var number) || value.TryGetValue<string>(out var text) && long.TryParse(text, out number)) ? number : 3600;
        return (int)Math.Clamp(seconds, 60, 86400);
    }

    /// <summary>A string field of a reply, or null when it is missing, not a string or blank (an empty refresh token is none, Sol P1-1).</summary>
    internal static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Trim().Length > 0 ? text.Trim() : null;

    /// <summary>
    /// For the tests: what gives the sign-in the browser's connections instead of its loopback socket (a request written
    /// and the page read back in memory: a filter of localhost traffic on the test's PC cannot cut it).
    /// </summary>
    internal Func<CancellationToken, Task<Stream>>? AcceptForTesting { get; set; }

    /// <summary>For the tests: what revokes a replaced refresh token instead of asking Google.</summary>
    internal Func<string, Task>? RevokeForTesting { get; set; }

    /// <summary>For the tests: whether the official page is there, instead of asking the website (given the check's token).</summary>
    internal Func<CancellationToken, Task<bool>>? OfficialPageCheckForTesting { get; set; }

    /// <summary>
    /// The sign-in's loopback listener: on <see cref="LoopbackPort"/>, or on any free port when that one cannot be had
    /// (taken, or reserved on this PC). Bound exclusively, so no other program can bind the same address and take the
    /// browser's answer.
    /// </summary>
    internal static readonly AsyncLocal<int?> LoopbackPortForTesting = new();

    internal static TcpListener ListenOnLoopback()
    {
        var port = LoopbackPortForTesting.Value ?? LoopbackPort;
        var fixedPort = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try
        {
            fixedPort.Start();
            return fixedPort;
        }
        catch (SocketException error)
        {
            fixedPort.Dispose();
            Console.Error.WriteLine($"The sign-in's port {port} could not be used ({error.SocketErrorCode}): another one is used.");
        }
        var anyPort = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        try { anyPort.Start(); }
        catch { anyPort.Dispose(); throw; }
        return anyPort;
    }

    /// <summary>
    /// Whether CryptDrive's own page for the end of the sign-in is on its website (<see cref="GoogleAuthPage.OfficialPage"/>):
    /// it answers 200 within <see cref="OfficialPageCheckTimeout"/> with <see cref="GoogleAuthPage.OfficialPageMarker"/> in
    /// its first bytes. Nothing but the page's own address is sent. Never throws: anything else (offline, not published
    /// yet, another page, too slow) is "no", and the sign-in's page then comes from the loopback address as before.
    /// </summary>
    private async Task<bool> OfficialPageThereAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(OfficialPageCheckTimeout);
        try
        {
            if (OfficialPageCheckForTesting is { } check) return await check(timeout.Token);
            using var response = await Http.GetAsync(GoogleAuthPage.OfficialPage, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK) return false;
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            // (the marker is in the page's head: its first bytes are enough, and nothing larger is read)
            var buffer = new byte[16 * 1024];
            var length = 0;
            int read;
            while (length < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(length), timeout.Token)) > 0) length += read;
            return Encoding.UTF8.GetString(buffer, 0, length).Contains(GoogleAuthPage.OfficialPageMarker, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            Console.Error.WriteLine($"{AppBrand.Name}'s sign-in page on its website is not used: {Windows.AppLog.Describe(error)}");
            return false;
        }
    }

    private async Task RevokeQuietlyAsync(string refreshToken)
    {
        try
        {
            if (RevokeForTesting is { } revoke) { await revoke(refreshToken); return; }
            using var _ = await Http.PostAsync("https://oauth2.googleapis.com/revoke", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshToken }));
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException) { Console.Error.WriteLine($"Could not revoke the sign-in switched from: {CryptDrive.Windows.AppLog.Describe(error)}"); }
    }

    /// <summary>
    /// Answers the browser (the page is taken even when the browser has closed the connection before reading it); with
    /// <paramref name="location"/>, a redirect there (302 Found).
    /// </summary>
    private static async Task AnswerAsync(Stream stream, int status, string html, CancellationToken token, string? location = null)
    {
        try { await RespondAsync(stream, status, html, token, location); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
    }

    private Task<JsonNode> PostAsync(Dictionary<string, string> form, CancellationToken token) =>
        PostTokenForTesting is { } post ? post(form, token) : PostTokenAsync(form, token);

    private static async Task<JsonNode> PostTokenAsync(Dictionary<string, string> form, CancellationToken token)
    {
        var (kind, body, status) = await PostClassifiedAsync(form, token);
        return kind switch
        {
            TokenReply.Granted => body!,
            TokenReply.GrantRevoked => throw new GoogleTokenRejectedException(),
            TokenReply.ClientRejected => throw new GoogleClientRejectedException(),
            _ => throw new IOException(Loc.F("Google にログインできませんでした（{0}）。", status))
        };
    }

    /// <summary>
    /// Posts to Google's token endpoint and classifies the answer into the four outcomes (Fable §5.3): granted; the grant
    /// revoked (<c>invalid_grant</c>); the client refused (<c>invalid_client</c>, <c>deleted_client</c>,
    /// <c>unauthorized_client</c>); or nothing known (no network, a timeout, 429, 5xx, an unreadable body, any other
    /// error): only the two refusals change an account. The error is read from the reply's JSON, never by a substring.
    /// </summary>
    internal static async Task<(TokenReply Kind, JsonNode? Body, int Status)> PostClassifiedAsync(Dictionary<string, string> form, CancellationToken token)
    {
        HttpResponseMessage response;
        try { response = await (TokenHttpForTesting.Value ?? Http).PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(form), token); }
        catch (Exception error) when (error is HttpRequestException or IOException || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Google's token endpoint did not answer: {CryptDrive.Windows.AppLog.Describe(error)}");
            return (TokenReply.Indeterminate, null, 0);
        }
        using (response)
        {
            string body;
            try { body = await response.Content.ReadAsStringAsync(token); }
            catch (Exception error) when (error is HttpRequestException or IOException || Cancellation.IsTimeout(error, token)) { return (TokenReply.Indeterminate, null, (int)response.StatusCode); }
            return Classify(response.StatusCode, body);
        }
    }

    /// <summary>The four outcomes of a token endpoint's answer (see <see cref="PostClassifiedAsync"/>).</summary>
    internal static (TokenReply Kind, JsonNode? Body, int Status) Classify(HttpStatusCode status, string body)
    {
        JsonNode? json;
        try { json = JsonNode.Parse(body); }
        catch (JsonException) { json = null; }
        if (status == HttpStatusCode.OK) return json is JsonObject && Text(json["access_token"]) is not null ? (TokenReply.Granted, json, 200) : (TokenReply.Indeterminate, null, 200);
        return (ClassifyError(status, Text(json?["error"])), json, (int)status);
    }

    /// <summary>An OAuth error code of the token endpoint as one of the outcomes (only 400 and 401 are refusals).</summary>
    internal static TokenReply ClassifyError(HttpStatusCode status, string? error) =>
        status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
            ? error switch
            {
                "invalid_grant" => TokenReply.GrantRevoked,
                "invalid_client" or "deleted_client" or "unauthorized_client" => TokenReply.ClientRejected,
                _ => TokenReply.Indeterminate
            }
            : TokenReply.Indeterminate;

    /// <summary>
    /// The address and the subject (Google's id of the account, which never changes) in an ID token received straight
    /// from Google's token endpoint (over TLS, so not verified again): (null, null) when there is none.
    /// </summary>
    internal static (string? Email, string? Sub) IdentityFromIdToken(string? idToken)
    {
        if (idToken?.Split('.') is not [_, var payload, _]) return (null, null);
        try
        {
            payload = payload.Replace('-', '+').Replace('_', '/');
            payload += new string('=', (4 - payload.Length % 4) % 4);
            var claims = JsonNode.Parse(Convert.FromBase64String(payload));
            return (Text(claims?["email"]), Text(claims?["sub"]));
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException) { return (null, null); }
    }

    private static async Task<string> ReadRequestLineAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[8192];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), token);
            if (read == 0) break;
            length += read;
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            if (text.Contains("\r\n\r\n")) return text[..text.IndexOf("\r\n", StringComparison.Ordinal)];
        }
        var all = Encoding.ASCII.GetString(buffer, 0, length);
        return all.Split("\r\n")[0];
    }

    /// <summary>
    /// Sends a page to the browser: <paramref name="html"/> as it is (made by <see cref="GoogleAuthPage"/>, which encodes
    /// what it shows), never cached, never framed, and never sniffed as anything else. With <paramref name="location"/>
    /// (an address of <see cref="GoogleAuthPage.OfficialPage"/>, its values escaped), the browser is sent on there, and
    /// no referrer goes with it (Referrer-Policy on the redirect).
    /// </summary>
    private static async Task RespondAsync(Stream stream, int status, string html, CancellationToken token, string? location = null)
    {
        if (location is not null && (!location.StartsWith(GoogleAuthPage.OfficialPage + "#", StringComparison.Ordinal) || location.Any(c => c < 0x21 || c > 0x7E)))
            throw new ArgumentException($"Only {AppBrand.Name}'s own page, its address escaped, is redirected to.", nameof(location));
        var body = Encoding.UTF8.GetBytes(html);
        var reason = status switch { 200 => "OK", 302 => "Found", _ => "Not Found" };
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\n" + (location is null ? "" : $"Location: {location}\r\n") +
            $"Content-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, token);
        await stream.WriteAsync(body, token);
    }

    /// <summary>Writes a file under a temporary name first, so a crash never leaves half of it.</summary>
    internal static void WriteAtomically(string path, byte[] content)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(content);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Maps CryptDrive's <see cref="Loc.EffectiveLanguage"/> to Google's <c>hl</c> OAuth query parameter.</summary>
    internal static string GoogleLanguageCode(string language) => language switch
    {
        "ja" => "ja",
        "en" => "en",
        "zh-Hans" => "zh-CN",
        "zh-Hant" => "zh-TW",
        "ko" => "ko",
        "es" => "es",
        "pt-BR" => "pt-BR",
        "fr" => "fr",
        "de" => "de",
        "id" => "id",
        "th" => "th",
        "vi" => "vi",
        _ => "ja"
    };

    private static string Query(Dictionary<string, string> values) =>
        string.Join('&', values.Where(pair => pair.Value.Length > 0).Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static Dictionary<string, string> Parse(string query) => query.Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(part => part.Split('=', 2))
        .GroupBy(part => Uri.UnescapeDataString(part[0]))
        .ToDictionary(group => group.Key, group => group.First() is { Length: > 1 } part ? Uri.UnescapeDataString(part[1].Replace('+', ' ')) : "");
}

/// <summary>Detected desktop OAuth client from the sister app (<see cref="AppBrand.SisterName"/>).</summary>
public sealed record SisterClientInfo(string AppName, string SourcePath, string Id, string Secret, string? Project);

/// <summary>What a browser sign-in got from Google, every part checked, before anything is kept (案A).</summary>
/// <param name="RefreshToken">Null when Google left it out (or sent a blank one): the account's own may go on (same subject and client).</param>
/// <param name="ExpiresInSeconds">How long the access token lasts, bounded (<see cref="GoogleAuth.ExpiresIn"/>).</param>
public sealed record GoogleSignInCandidate(string Email, string? Sub, string ClientId, string AccessToken, string? RefreshToken, int ExpiresInSeconds)
{
    public GoogleAccountIdentity Identity => new(Sub, Email);

    /// <summary>The digest of the client file's bytes the sign-in was made with (post-audit §7: a staged client is promoted only while it is those bytes).</summary>
    public string? ClientFileHash { get; init; }
}

/// <summary>Keeps a checked sign-in (durably first) and returns the address to show; throws to keep nothing.</summary>
public delegate Task<string> SignInCommit(GoogleSignInCandidate candidate, CancellationToken token);

/// <summary>The four outcomes of an answer of Google's token endpoint (Fable §5.3).</summary>
internal enum TokenReply
{
    /// <summary>① An access token was given.</summary>
    Granted,
    /// <summary>② <c>invalid_grant</c>: the account's grant is no longer good; it needs signing in again.</summary>
    GrantRevoked,
    /// <summary>② <c>invalid_client</c> / <c>deleted_client</c> / <c>unauthorized_client</c>: the JSON key needs replacing.</summary>
    ClientRejected,
    /// <summary>③ Nothing known (no network, a timeout, 429, 5xx, an unreadable body, any other error): nothing changes.</summary>
    Indeterminate
}

/// <summary>Google needs the user to sign in (again) before Drive can be used: the account, when it is known.</summary>
public sealed class GoogleSignInRequiredException : IOException
{
    public GoogleSignInRequiredException() : base(Loc.T("Google にログインしてください（PlainDrive ウィンドウの「アカウント」）。")) { }

    public GoogleSignInRequiredException(GoogleAccountKey? account, string? email) : this() => (Account, Email) = (account, email);

    /// <summary>The account that needs signing in (null when no account is known for what was asked).</summary>
    public GoogleAccountKey? Account { get; }

    /// <summary>Its address, when it is known.</summary>
    public string? Email { get; }
}

internal sealed class GoogleTokenRejectedException() : IOException("Google rejected the sign-in.");

/// <summary>Google refused the OAuth client itself (deleted, or its secret changed): the JSON key needs replacing.</summary>
internal sealed class GoogleClientRejectedException() : IOException(Loc.T("Google API の接続キーが変更または無効化されました。もう一度ログインするか、JSON キーを確認してください。"));

/// <summary>Google's consent screen was left with Google Drive's checkbox off: signed in, but without the access CryptDrive needs (nothing is kept).</summary>
internal sealed class GoogleDriveNotGrantedException() : IOException(Loc.T("Google ドライブへのアクセスが許可されませんでした。ログイン画面で Google ドライブへのアクセスにチェックを入れてください。"));
