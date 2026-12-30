using CryptDrive.Vault;
using CryptDrive.Windows;

// Enforce Per-Monitor V2 DPI awareness as early as possible (fallback alongside app.manifest so 200%-300% 4K displays stay crisp).
_ = Program.SetProcessDpiAwarenessContext((nint)(-4));

// Cloud placeholders are seen as they are by this process, connected to their sync root or not (H-1, 2026-12-05): with
// Windows' default, a vault's kept files looked like plain files once its provider had disconnected and no other vault
// was connected, and the lock's note of them came out empty (PlaceholderCompatibility).
PlaceholderCompatibility.ExposeForProcess();

// Paths named on the command line are made full against the folder the command was started in, then the current folder
// becomes CryptDrive's own (sec-opus 4.1, N1): nothing is ever looked for in a folder another user may write to (a
// program started by a bare name, a library loaded later). Windows' own programs are started by their full path too
// (Windows.SystemPrograms).
args = Program.ApplyDevLaunchFlags(args, MsixPackage.HasStoreIdentity, AppUpdater.IsStoreBuild);
args = WithFullPaths(args);
Program.ApplySandboxDirectory(Environment.GetEnvironmentVariable(Program.SandboxDirVariable), MsixPackage.HasStoreIdentity, AppUpdater.IsStoreBuild);
try { Environment.CurrentDirectory = AppContext.BaseDirectory; }
catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not change the current folder: {AppLog.Describe(error)}"); }

if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
{
    Console.Error.WriteLine($"{CryptDrive.AppBrand.Name} requires Windows 11 (build 22000) or newer.");
    return 2;
}

// The language chosen in "全般" (Windows' display language unless one was chosen), for the windows and the commands alike.
try { Loc.UseLanguage(CryptDrive.Upload.AppSettings.Load().Language); }
catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { Loc.UseLanguage(""); }

try
{
    // A "cryptdrive:" link (the Google sign-in's page in the browser: cryptdrive://auth-complete): the running CryptDrive
    // brings its window to the front (started here when none runs). Nothing of the link is acted on but that (UriProtocol).
    if (args.Length > 0 && UriProtocol.IsLink(args[0]))
    {
        AppLog.Start();
        // (started by the browser, this one may come forward: the running one is let to, as it brings its window up)
        UriProtocol.LetRunningComeForward();
        var linkRequest = UriProtocol.RequestFor(args[0]);
        if (TrayApplication.TryActivateRunningForLink(linkRequest)) return 0;
        return TrayApplication.Run(TrayStartMode.Hidden, RunVaultBridgeAsync, linkRequest);
    }
    if (args.Length == 0 || args[0] is "gui" or "tray" or "add-vault" or "settings" or "explore")
    {
        AppLog.Start();
        if (!TrayApplication.IsSandboxMode) DokanUsbDriveProvider.CleanupStaleDriveIcons();
        // "cryptdrive:" links (the Google sign-in's page) come back to this CryptDrive.exe: registered for this Windows
        // user when it is not yet, or points elsewhere (not in the Store's package, whose manifest declares it).
        UriProtocol.Register();
    }
    if (args.Length == 0 || args[0] is "gui" or "tray")
    {
        // Store MSIX primary app activation (uap10:Parameters="gui", or 0-arg non-sign-in fallback): opens PlainDrive's main/settings window.
        // Store startup task at sign-in stays hidden in the tray; standalone unpackaged exe double-click retains TrayStartMode.Open.
        var mode = Program.ResolveStartMode(args, MsixPackage.IsStorePackage, PackageStartupTask.LaunchedAtSignIn);
        return TrayApplication.Run(mode, RunVaultBridgeAsync);
    }
    if (args[0] is "add-vault" or "settings" or "explore")
    {
        // (paths named on the command line are full already, see WithFullPaths: the running CryptDrive has its own current folder)
        return TrayApplication.Run(TrayStartMode.Hidden, RunVaultBridgeAsync, args);
    }
    // Commands answer in UTF-8 (vault names, messages), whatever code page the calling shell uses.
    // (Written to the standard handles directly: a window app has no console whose code page could be set.)
    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
    Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
    return await Program.RunCliAsync(args);
}
catch (Exception error)
{
    // A command's own refusal is said plainly; anything else with where it happened.
    Console.Error.WriteLine(error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException ? error.Message : error);
    return 1;
}

/// <summary>
/// Shows one vault in Explorer, decrypted by CryptDrive with the key unlocked in this session (see NativeUnlock):
/// it waits until the vault is unlocked and its cloud folder is reachable, and closes when it is locked.
/// </summary>
static async Task RunVaultBridgeAsync(CryptDrive.Upload.VaultProfile vault, bool virtualUsb, CancellationToken stop, Action<CloudFilesProvider?> changed)
{
    // Exclusive mount mode: TrayApplication is the sole authority deciding virtualUsb vs. deferred Explorer Sync.
    var usbWanted = virtualUsb;
    var explorer = !usbWanted && vault.ExplorerSync && vault.SyncFolder.Length > 0;
    var syncRoot = explorer ? Path.GetFullPath(vault.SyncFolder) : "";
    using var wake = new SemaphoreSlim(0);
    // (an event raised from a snapshot of its handlers can still reach this one after the bridge ended: neon M-06)
    Action<string> onChange = id =>
    {
        if (id != vault.Id) return;
        try { wake.Release(); }
        catch (ObjectDisposedException) { }
    };
    CryptDrive.Upload.NativeUnlock.Changed += onChange;
    // A Google account signed in, signed in again or out: the bridge looks again at once (no 30 seconds' wait, E-6).
    Action<CryptDrive.Google.GoogleAccountChange> onAccount = _ =>
    {
        try { wake.Release(); }
        catch (ObjectDisposedException) { }
    };
    CryptDrive.Google.GoogleAccounts.Changed += onAccount;
    // Whether the vault's folder was shown (unlocked) in this run and has not been hidden since, and whether every
    // provider this run started was confirmed disconnected (Fable V-1: only then is the folder hidden on the way out).
    var shownSinceHidden = false;
    var tornDown = true;
    try
    {
        if (usbWanted && vault.SyncFolder.Length > 0)
        {
            var formerSyncRoot = Path.GetFullPath(vault.SyncFolder);
            if (ShellSyncRootRegistration.IsRegistered(formerSyncRoot))
            {
                try { await Task.Run(() => LockedExplorerFolder.HideWhileLocked(formerSyncRoot, vault.Name, vault.Id)); }
                catch (Exception error) { Console.Error.WriteLine($"{AppLog.Redacted(vault.Id)}: could not hide former Explorer sync root before virtual USB mode: {AppLog.Describe(error)}"); }
            }
        }
        Console.WriteLine($"Waiting for {AppLog.Redacted(vault.Name)} to connect.");
        // Whether the drive's Explorer folder was taken out of Explorer while disconnected.
        var hidden = false;
        while (!stop.IsCancellationRequested)
        {
            var connected = CryptDrive.Upload.NativeUnlock.IsConnected(vault);
            var session = AccountSession(vault);
            CryptDrive.Google.GoogleAccountSession.Admission? admission = null;
            if (session is not null)
            {
                try { admission = session.CaptureAdmission(); }
                catch (CryptDrive.Google.GoogleSignInRequiredException) { session = null; }
            }
            var accountReady = !VaultStorage.IsGoogleDrive(vault.EncryptedFolder) || session is not null || DriveBackendFactory.HasRegisteredForTesting(vault.EncryptedFolder);
            if ((!connected || !accountReady) && explorer && !hidden)
            {
                hidden = true;
                shownSinceHidden = false;
                await Task.Run(() => LockedExplorerFolder.HideWhileLocked(syncRoot, vault.Name, vault.Id));
                continue;
            }
            var isCloudDrive = VaultStorage.IsGoogleDrive(vault.EncryptedFolder) && session is not null && !DriveBackendFactory.HasRegisteredForTesting(vault.EncryptedFolder);
            var ready = connected && accountReady && (!explorer || LockedExplorerFolder.PrepareForUnlock(syncRoot));
            if (ready)
            {
                if (isCloudDrive)
                {
                    using var unlockProbeCts = CancellationTokenSource.CreateLinkedTokenSource(stop, admission?.Ended ?? CancellationToken.None);
                    unlockProbeCts.CancelAfter(TimeSpan.FromSeconds(10));
                    Action<string> cancelUnlockProbeIfLocked = _ =>
                    {
                        if (!CryptDrive.Upload.NativeUnlock.IsConnected(vault))
                        {
                            try { unlockProbeCts.Cancel(); } catch (ObjectDisposedException) { }
                        }
                    };
                    CryptDrive.Upload.NativeUnlock.Changed += cancelUnlockProbeIfLocked;
                    try
                    {
                        cancelUnlockProbeIfLocked(vault.Id);
                        var presence = await CryptDrive.Upload.VaultCloudStatus.ProbeAndRecordAsync(vault, session!, unlockProbeCts.Token);
                        ready = presence == CryptDrive.Upload.VaultCloudPresence.Available;
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (OperationCanceledException) when (unlockProbeCts.IsCancellationRequested)
                    {
                        ready = false;
                    }
                    finally
                    {
                        CryptDrive.Upload.NativeUnlock.Changed -= cancelUnlockProbeIfLocked;
                    }
                }
                else
                {
                    ready = await Task.Run(() => Reachable(vault.EncryptedFolder, session));
                }
                if (ready && (!CryptDrive.Upload.NativeUnlock.IsConnected(vault) || (admission is { } adm && adm.Ended.IsCancellationRequested)))
                    ready = false;
            }
            else if (!connected && isCloudDrive && CryptDrive.Upload.VaultCloudStatus.For(vault, CryptDrive.Upload.VaultCloudStatus.AccountScope(session))
                is CryptDrive.Upload.VaultCloudPresence.InTrash or CryptDrive.Upload.VaultCloudPresence.Missing)
            {
                using var lockedProbeCts = CancellationTokenSource.CreateLinkedTokenSource(stop, admission?.Ended ?? CancellationToken.None);
                lockedProbeCts.CancelAfter(TimeSpan.FromSeconds(10));
                Action<string> cancelLockedProbeIfUnlocked = _ =>
                {
                    if (CryptDrive.Upload.NativeUnlock.IsConnected(vault))
                    {
                        try { lockedProbeCts.Cancel(); } catch (ObjectDisposedException) { }
                    }
                };
                CryptDrive.Upload.NativeUnlock.Changed += cancelLockedProbeIfUnlocked;
                try
                {
                    cancelLockedProbeIfUnlocked(vault.Id);
                    await CryptDrive.Upload.VaultCloudStatus.ProbeAndRecordAsync(vault, session!, lockedProbeCts.Token);
                }
                catch (OperationCanceledException) when (lockedProbeCts.IsCancellationRequested)
                {
                    if (stop.IsCancellationRequested) break;
                    if (CryptDrive.Upload.NativeUnlock.IsConnected(vault)) continue;
                }
                finally
                {
                    CryptDrive.Upload.NativeUnlock.Changed -= cancelLockedProbeIfUnlocked;
                }
            }
            if (!ready || !connected)
            {
                try { await wake.WaitAsync(VaultStorage.IsGoogleDrive(vault.EncryptedFolder) ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(5), stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                if (vault.UsbDriveMount) _ = DokanUsbDriveProvider.IsDriverInstalled;
                continue;
            }
            hidden = false;
            shownSinceHidden = explorer;
            using var unlocked = CancellationTokenSource.CreateLinkedTokenSource(stop, admission?.Ended ?? CancellationToken.None);
            IVaultBackend? backend = null;
            var failed = false;
            try
            {
                backend = DriveBackendFactory.OpenBackend(vault, session);
                CloudFilesProvider? provider = null;
                if (explorer)
                {
                    provider = new CloudFilesProvider(syncRoot, backend)
                    {
                        DisplayName = vault.Name, LocalOnlyFolders = CryptDrive.Upload.VaultCatalog.LocalOnlyFolders(vault),
                        VaultId = vault.Id, Activity = CryptDrive.Upload.ActivityLog.Shared
                    };
                }
                DokanUsbDriveProvider? usbProvider = null;
                if (usbWanted)
                {
                    Func<CancellationToken, Task<(long Total, long Free)?>>? quotaProvider = session is null
                        ? null
                        : async ct =>
                        {
                            var (_, limit, usage) = await session.Api.AboutAsync(ct).ConfigureAwait(false);
                            if (limit is not > 0) return null;
                            return (limit.Value, Math.Max(0L, limit.Value - usage));
                        };
                    usbProvider = new DokanUsbDriveProvider(backend, vault.Id, vault.Name, vault.UsbDriveLetter, quotaProvider, allowOtherSessions: vault.UsbAllowOtherSessions);
                }
                bool Admitted() => session is null || admission is { } admitted && session.TryAdmit(admitted, () => true, out _);
                bool StillWanted() => CryptDrive.Upload.NativeUnlock.IsConnected(vault) && SameAccount(vault, session);
                try
                {
                    // Looked at again right before Windows is told about the folder (opus M-9, run-5-opus N2): the vault
                    // locked, or taken off the list (its folder about to be emptied), while it was being opened; and its
                    // account's admission checked before the start, right before the connection, and as it is published
                    // (post-audit P0-2a: a sign-out begun meanwhile never sees it published).
                    var current = provider is null
                        ? !stop.IsCancellationRequested && StillWanted() && Admitted()
                        : TrayApplication.StartBridgeIfCurrent(session, admission, stop, StillWanted,
                            () => provider.Start(canConnect: session is null ? null : Admitted),
                            () => changed(provider));
                    if (provider is not null && current) Console.WriteLine($"{AppLog.Redacted(vault.Id)} is shown in Explorer.");
                    if (current && usbProvider is not null)
                    {
                        try
                        {
                            if (!TrayApplication.StartBridgeIfCurrent(session, admission, stop, StillWanted, usbProvider.Start, () => { }))
                                current = false;
                        }
                        catch (Exception error) when (!stop.IsCancellationRequested)
                        {
                            Console.Error.WriteLine($"{AppLog.Redacted(vault.Id)}: virtual USB drive mount failed: {AppLog.Describe(error)}");
                            await usbProvider.StopAsync();
                            usbProvider = null;
                            if (!explorer) throw;
                        }
                    }
                    bool HoldUsbPendingOnReauth() =>
                        usbProvider is not null
                        && TrayApplication.ShouldRetainUsbOnNeedsReauth(vault, session);
                    // (a sign-in Google no longer accepts disconnects the folder too: it waits, as at start, for one, fable #13)
                    // (its own account signed out, needing a sign-in again, or another session since: disconnected, Sol P0-2;
                    //  except Owner A1: on NeedsReauth, keep DokanUsbDriveProvider alive while RAM pending saves wait for re-sign-in)
                    var nextPresenceCheck = Environment.TickCount64 + 30_000L;
                    while (current && !stop.IsCancellationRequested &&
                           Program.ShouldKeepBridgeMounted(vault, session, Admitted(), usbProvider is not null) &&
                           (VaultStorage.IsGoogleDrive(vault.EncryptedFolder) || Directory.Exists(vault.EncryptedFolder)) &&
                           (!explorer || Directory.Exists(syncRoot)))
                    {
                        if (usbProvider is not null && !usbProvider.IsFileSystemRunning)
                        {
                            Console.WriteLine($"{AppLog.Redacted(vault.Id)}: virtual USB drive was unmounted externally; cleaning up before remount.");
                            failed = true;
                            break;
                        }
                        try { await wake.WaitAsync(TimeSpan.FromSeconds(2), stop); }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                        if (vault.UsbDriveMount) _ = DokanUsbDriveProvider.IsDriverInstalled;

                        if (usbProvider is not null && session is not null && !Admitted() && SameAccount(vault, session))
                        {
                            try
                            {
                                admission = session.CaptureAdmission();
                                await DokanUsbDriveProvider.FlushPendingSavesForAsync(vault.Id, stop);
                            }
                            catch (CryptDrive.Google.GoogleSignInRequiredException) { }
                            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                            catch (Exception error)
                            {
                                Console.Error.WriteLine($"{AppLog.Redacted(vault.Id)}: post-reauth pending save flush failed: {AppLog.Describe(error)}");
                            }
                        }

                        if (!Program.ShouldKeepBridgeMounted(vault, session, Admitted(), usbProvider is not null))
                            break;
                        if (usbProvider is not null && !usbProvider.IsFileSystemRunning)
                        {
                            Console.WriteLine($"{AppLog.Redacted(vault.Id)}: virtual USB drive was unmounted externally; cleaning up before remount.");
                            failed = true;
                            break;
                        }

                        if (isCloudDrive && Admitted() && !HoldUsbPendingOnReauth() && Environment.TickCount64 >= nextPresenceCheck)
                        {
                            nextPresenceCheck = Environment.TickCount64 + 30_000L;
                            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(stop, admission?.Ended ?? CancellationToken.None);
                            probeCts.CancelAfter(TimeSpan.FromSeconds(10));
                            Action<string> cancelProbeIfLocked = _ =>
                            {
                                if (!CryptDrive.Upload.NativeUnlock.IsUnlocked(vault))
                                {
                                    try { probeCts.Cancel(); } catch (ObjectDisposedException) { }
                                }
                            };
                            CryptDrive.Upload.NativeUnlock.Changed += cancelProbeIfLocked;
                            try
                            {
                                cancelProbeIfLocked(vault.Id);
                                var livePresence = await CryptDrive.Upload.VaultCloudStatus.ProbeFolderAndRecordAsync(vault, session!, probeCts.Token);
                                if (livePresence is CryptDrive.Upload.VaultCloudPresence.InTrash or CryptDrive.Upload.VaultCloudPresence.Missing)
                                    break;
                            }
                            catch (OperationCanceledException) when (probeCts.IsCancellationRequested)
                            {
                                if (!CryptDrive.Upload.NativeUnlock.IsUnlocked(vault) || stop.IsCancellationRequested || (admission?.Ended.IsCancellationRequested ?? false)) break;
                            }
                            finally
                            {
                                CryptDrive.Upload.NativeUnlock.Changed -= cancelProbeIfLocked;
                            }
                        }
                    }
                }
                finally
                {
                    if (usbProvider is not null)
                    {
                        try { await usbProvider.StopAsync(); }
                        catch (Exception error)
                        {
                            tornDown = false;
                            var pendingUsb = usbProvider;
                            var pendingCloud = provider;
                            var pendingBackend = backend;
                            Func<Task> retryTeardown = async () =>
                            {
                                try { await pendingUsb.StopAsync().ConfigureAwait(false); }
                                catch (BridgeTeardownException) { throw; }
                                catch (Exception retryError) { throw new BridgeTeardownException($"{AppLog.Redacted(vault.Id)}: virtual USB drive could not be unmounted.", retryError); }
                                if (pendingCloud is not null)
                                {
                                    try { await pendingCloud.StopBridgeAsync().ConfigureAwait(false); }
                                    catch (BridgeTeardownException) { throw; }
                                    catch (Exception retryError) { throw new BridgeTeardownException($"{AppLog.Redacted(vault.Id)}: the provider could not be stopped.", retryError); }
                                }
                                if (pendingBackend is not null) await pendingBackend.DisposeAsync().ConfigureAwait(false);
                            };
                            throw error is BridgeTeardownException bte
                                ? new BridgeTeardownException(bte.Message, bte.InnerException ?? bte, retryTeardown)
                                : new BridgeTeardownException($"{AppLog.Redacted(vault.Id)}: virtual USB drive could not be unmounted.", error, retryTeardown);
                        }
                    }
                    // Disconnected from Windows (tried again until it is confirmed) and every worker drained before the vault
                    // behind it is closed; a teardown that cannot be confirmed keeps the bridge unsettled (post-audit P0-2a).
                    if (provider is not null)
                    {
                        try { await provider.StopBridgeAsync(); }
                        catch (Exception error)
                        {
                            tornDown = false;
                            var pendingCloud = provider;
                            var pendingBackend = backend;
                            var hideOnDone = TrayApplication.LeavesExplorerWhenStopped(vault, shownSinceHidden, virtualUsb: usbWanted);
                            Func<Task> retryTeardown = async () =>
                            {
                                try { await pendingCloud.StopBridgeAsync().ConfigureAwait(false); }
                                catch (BridgeTeardownException) { throw; }
                                catch (Exception retryError) { throw new BridgeTeardownException($"{AppLog.Redacted(vault.Id)}: the provider could not be stopped.", retryError); }
                                if (pendingBackend is not null) await pendingBackend.DisposeAsync().ConfigureAwait(false);
                                if (hideOnDone)
                                {
                                    try { await Task.Run(() => LockedExplorerFolder.HideWhileLocked(syncRoot, vault.Name, vault.Id)).ConfigureAwait(false); }
                                    catch (Exception hideError) { Console.Error.WriteLine($"{AppLog.Redacted(vault.Id)}: the folder could not be taken out of Explorer: {AppLog.Describe(hideError)}"); }
                                }
                            };
                            throw error is BridgeTeardownException bte
                                ? new BridgeTeardownException(bte.Message, bte.InnerException ?? bte, retryTeardown)
                                : new BridgeTeardownException($"{AppLog.Redacted(vault.Id)}: the provider could not be stopped.", error, retryTeardown);
                        }
                    }
                }
                await unlocked.CancelAsync();
            }
            catch (Exception error) when (!stop.IsCancellationRequested && error is not BridgeTeardownException)
            {
                Console.Error.WriteLine($"{AppLog.Redacted(vault.Id)} unavailable: {AppLog.Describe(error)}");
                failed = true;
            }
            finally
            {
                await unlocked.CancelAsync();
                if (tornDown && backend is not null) await backend.DisposeAsync();
                changed(null);
            }
            if (failed)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            }
        }
    }
    finally
    {
        // Fable V-1: stopped while its vault is no longer to be shown (locked, or its account signed out: a sign-out stops
        // the bridge the moment it begins, before the loop above could look again), its folder leaves Explorer as a locked
        // vault's, its cloud-only placeholders removed (no list of the vault's names is left in it). Only once every
        // provider of this run was confirmed disconnected (a teardown not confirmed leaves the folder as it is).
        if (tornDown && TrayApplication.LeavesExplorerWhenStopped(vault, shownSinceHidden, virtualUsb: usbWanted))
        {
            try { await Task.Run(() => LockedExplorerFolder.HideWhileLocked(syncRoot, vault.Name, vault.Id)); }
            catch (Exception error) { Console.Error.WriteLine($"{AppLog.Redacted(vault.Id)}: the folder could not be taken out of Explorer: {AppLog.Describe(error)}"); }
        }
        CryptDrive.Upload.NativeUnlock.Changed -= onChange;
        CryptDrive.Google.GoogleAccounts.Changed -= onAccount;
    }
}

/// <summary>
/// The signed-in session of a vault's own Google account (null: not Google Drive, or its account is not signed in),
/// resolved with the account the settings saved last record for the vault, not the profile the bridge started with
/// (Fable V-2: a vault of an earlier version recorded meanwhile keeps its account when another one is added).
/// </summary>
static CryptDrive.Google.GoogleAccountSession? AccountSession(CryptDrive.Upload.VaultProfile vault) =>
    CryptDrive.Upload.VaultAccounts.BridgeSession(vault);

/// <summary>Whether the vault is still reached with the very session it was connected with (always, outside Google Drive).</summary>
static bool SameAccount(CryptDrive.Upload.VaultProfile vault, CryptDrive.Google.GoogleAccountSession? session) =>
    !VaultStorage.IsGoogleDrive(vault.EncryptedFolder) || session is not null && ReferenceEquals(AccountSession(vault), session);

/// <summary>
/// The command line with the paths it names made full, against the folder the command was started in (before the current
/// folder becomes CryptDrive's own): "add-mirror &lt;folder&gt;", "settings &lt;vault folder&gt;" and
/// "register-google &lt;client JSON&gt;". Everything else is as given.
/// </summary>
static string[] WithFullPaths(string[] args)
{
    if (args.Length < 2 || args[0].ToLowerInvariant() is not ("settings" or "register-google")) return args;
    var full = (string[])args.Clone();
    try { full[1] = Path.GetFullPath(args[1]); }
    catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
    return full;
}

/// <summary>Whether the drive target can be reached now (local directory for tests, or registered test backend, or Google Drive folder).</summary>
static bool Reachable(string location, CryptDrive.Google.GoogleAccountSession? session)
{
    try
    {
        if (DriveBackendFactory.HasRegisteredForTesting(location)) return true;
        var parsed = VaultLocation.Parse(location);
        if (parsed.IsLocal) return Directory.Exists(location);
        if (VaultStorage.IsGoogleDrive(location) && session is not null)
        {
            var presence = CryptDrive.Upload.VaultCloudStatus.ProbeFolderAsync(session.Api, parsed.Folder, CancellationToken.None).GetAwaiter().GetResult();
            return presence == CryptDrive.Upload.VaultCloudPresence.Available;
        }
        return false;
    }
    catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or TaskCanceledException)
    {
        Console.Error.WriteLine($"Drive not reachable ({AppLog.Redacted(location)}): {AppLog.Describe(error)}");
        return false;
    }
}

internal partial class Program
{
    /// <summary>
    /// Whether the active bridge mount loop should keep the vault/drive mounted: either unlocked with the same active
    /// admitted session, or retaining a mounted virtual USB drive with unsent RAM saves while awaiting re-sign-in
    /// (<see cref="CryptDrive.Google.GoogleAccountState.NeedsReauth"/>).
    /// </summary>
    internal static bool ShouldKeepBridgeMounted(
        CryptDrive.Upload.VaultProfile vault,
        CryptDrive.Google.GoogleAccountSession? session,
        bool admitted,
        bool hasUsbProvider,
        IReadOnlyList<CryptDrive.Google.GoogleAccountSession>? sessions = null)
    {
        var sameAccount = !VaultStorage.IsGoogleDrive(vault.EncryptedFolder)
            || (session is not null && ReferenceEquals(CryptDrive.Upload.VaultAccounts.BridgeSession(vault, sessions), session));
        var unlocked = sessions is null
            ? CryptDrive.Upload.NativeUnlock.IsUnlocked(vault)
            : !CryptDrive.Upload.NativeUnlock.IsLockedThisSession(vault) && !CryptDrive.Upload.NativeUnlock.IsAccountHeld(vault);
        if (unlocked && sameAccount && admitted)
            return true;
        return hasUsbProvider && TrayApplication.ShouldRetainUsbOnNeedsReauth(vault, session, sessions);
    }

    /// <summary>Environment variable redirecting profile data to an isolated folder in non-Store dev runs (ignored in Store packages and STORE_BUILD).</summary>
    internal const string SandboxDirVariable = CryptDrive.AppBrand.SandboxDirEnvVar;

    /// <summary>
    /// Resolves the initial <see cref="TrayStartMode"/> for <c>[]</c>, <c>["gui"]</c>, or <c>["tray"]</c>.
    /// Store MSIX 0-arg launches open the main/settings window unless activated by the sign-in startup task;
    /// unpackaged 0-arg double-clicks retain <see cref="TrayStartMode.Open"/>.
    /// </summary>
    internal static TrayStartMode ResolveStartMode(string[] args, bool isStorePackage, Func<bool> launchedAtSignIn) =>
        args.Length == 0
            ? isStorePackage
                ? (launchedAtSignIn() ? TrayStartMode.Hidden : TrayStartMode.Window)
                : TrayStartMode.Open
            : args[0] == "tray" ? TrayStartMode.Hidden : TrayStartMode.Window;

    /// <summary>
    /// Strips dev-only launch flags (<c>--dev-relaunch</c>, <c>--dev-clean</c>, <c>--dev-sandbox</c>, <c>--dev-experimental</c>, <c>--dev-no-dokan</c>, <c>--dev-license=*</c>) from
    /// <paramref name="args"/> in all builds, and applies them only in non-Store dev builds without Store identity.
    /// </summary>
    internal static string[] ApplyDevLaunchFlags(string[] args, bool hasStoreIdentity, bool storeBuild)
    {
        if (args.Length == 0) return args;

        List<string>? filtered = null;
#if !STORE_BUILD
        var devRelaunch = false;
        var devClean = false;
        var devSandbox = false;
        var devExperimental = false;
        var devNoDokan = false;
        string? devLicense = null;
#endif
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            var isDevFlag = arg.Equals("--dev-relaunch", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--dev-clean", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--dev-sandbox", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--dev-experimental", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--dev-no-dokan", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--dev-license=", StringComparison.OrdinalIgnoreCase);

            if (!isDevFlag)
            {
                filtered?.Add(arg);
                continue;
            }

            if (filtered is null)
            {
                filtered = new List<string>(args.Length - 1);
                for (var j = 0; j < i; j++) filtered.Add(args[j]);
            }

#if !STORE_BUILD
            if (arg.Equals("--dev-relaunch", StringComparison.OrdinalIgnoreCase))
            {
                devRelaunch = true;
            }
            else if (arg.Equals("--dev-clean", StringComparison.OrdinalIgnoreCase))
            {
                devClean = true;
            }
            else if (arg.Equals("--dev-sandbox", StringComparison.OrdinalIgnoreCase))
            {
                devSandbox = true;
            }
            else if (arg.Equals("--dev-experimental", StringComparison.OrdinalIgnoreCase))
            {
                devExperimental = true;
            }
            else if (arg.Equals("--dev-no-dokan", StringComparison.OrdinalIgnoreCase))
            {
                devNoDokan = true;
            }
            else if (arg.StartsWith("--dev-license=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg["--dev-license=".Length..].Trim().ToLowerInvariant();
                if (value is "unlicensed" or "licensed")
                    devLicense = value;
            }
#endif
        }

        if (filtered is null) return args;

#if !STORE_BUILD
        if (!hasStoreIdentity && !storeBuild)
        {
            Environment.SetEnvironmentVariable(CryptDrive.AppBrand.DevModeEnvVar, "1");

            if (devExperimental)
            {
                Environment.SetEnvironmentVariable(CryptDrive.AppBrand.ExperimentalEnvVar, "1");
            }

            if (devNoDokan)
            {
                DokanUsbDriveProvider.SimulateDriverMissing = true;
            }

            if (devLicense is not null)
            {
                Environment.SetEnvironmentVariable(CryptDrive.AppBrand.LicenseModeEnvVar, devLicense);
            }

            if (devRelaunch)
            {
                StopOtherDevInstances();
            }

            if (devClean)
            {
                PruneStaleCleanTestFolders();
                var cleanDir = Path.Combine(
                    Path.GetTempPath(),
                    "plaindrive-clean-test-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
                Directory.CreateDirectory(cleanDir);
                try { File.WriteAllText(Path.Combine(cleanDir, CleanTestOwnershipMarkerFile), "PlainDrive --dev-clean sandbox"); }
                catch (Exception) { }
                Environment.SetEnvironmentVariable(SandboxDirVariable, cleanDir);
            }
            else if (devSandbox)
            {
                var devProfileDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PlainDrive-DevProfile");
                Directory.CreateDirectory(devProfileDir);
                Environment.SetEnvironmentVariable(SandboxDirVariable, devProfileDir);
            }
        }
#endif

        return filtered.ToArray();
    }

#if !STORE_BUILD
    internal static bool HoldsModeOwnerMutex(string prefix, int pid)
    {
        try
        {
            if (!Mutex.TryOpenExisting(prefix + pid, out var existing)) return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal readonly record struct DevInstanceCandidate(int Pid, int SessionId, string? ModulePath, bool HoldsNormalOwner, bool HoldsSandboxOwner);

    internal static (bool SignalNormalQuit, bool SignalSandboxQuit, List<int> TargetPids) EvaluateDevRelaunchTargets(
        IEnumerable<DevInstanceCandidate> candidates,
        int selfId,
        int currentSessionId,
        string selfPath)
    {
        var signalNormal = false;
        var signalSandbox = false;
        var targetPids = new List<int>();
        if (string.IsNullOrEmpty(selfPath)) return (false, false, targetPids);
        foreach (var candidate in candidates)
        {
            if (candidate.Pid == selfId || candidate.SessionId != currentSessionId) continue;
            if (string.IsNullOrEmpty(candidate.ModulePath) || !candidate.ModulePath.Equals(selfPath, StringComparison.OrdinalIgnoreCase)) continue;
            if (!candidate.HoldsNormalOwner && !candidate.HoldsSandboxOwner) continue;
            if (candidate.HoldsNormalOwner) signalNormal = true;
            if (candidate.HoldsSandboxOwner) signalSandbox = true;
            targetPids.Add(candidate.Pid);
        }
        return (signalNormal, signalSandbox, targetPids);
    }

    private static void StopOtherDevInstances()
    {
        var normalPrefix = TrayApplication.DevOwnerMutexPrefix(sandbox: false);
        var sandboxPrefix = TrayApplication.DevOwnerMutexPrefix(sandbox: true);
        var selfId = Environment.ProcessId;
        int currentSessionId;
        using (var current = System.Diagnostics.Process.GetCurrentProcess())
            currentSessionId = current.SessionId;
        var selfPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfPath)) return;

        static List<DevInstanceCandidate> SnapshotCandidates(int selfId, int sessionId, string normalPrefix, string sandboxPrefix)
        {
            var candidates = new List<DevInstanceCandidate>();
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(CryptDrive.AppBrand.ProcessName))
            {
                try
                {
                    if (p.Id == selfId || p.HasExited || p.SessionId != sessionId) continue;
                    var holdsNormal = HoldsModeOwnerMutex(normalPrefix, p.Id);
                    var holdsSandbox = HoldsModeOwnerMutex(sandboxPrefix, p.Id);
                    if (!holdsNormal && !holdsSandbox) continue;
                    var modulePath = p.MainModule?.FileName;
                    candidates.Add(new DevInstanceCandidate(p.Id, p.SessionId, modulePath, holdsNormal, holdsSandbox));
                }
                catch (Exception) { }
                finally
                {
                    p.Dispose();
                }
            }
            return candidates;
        }

        static bool SignalQuitEvent(string quitEventName)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(quitEventName, out var quitEvent))
                {
                    using (quitEvent)
                    {
                        try { return quitEvent.Set(); }
                        catch (Exception) { return false; }
                    }
                }
            }
            catch (UnauthorizedAccessException) { }
            return false;
        }

        // Never signal Quit or kill anything if zero matching same-binary dev instances (normal or sandbox) are running
        // (protects running Store apps and executables launched from any other folder).
        var initialCandidates = SnapshotCandidates(selfId, currentSessionId, normalPrefix, sandboxPrefix);
        var initial = EvaluateDevRelaunchTargets(initialCandidates, selfId, currentSessionId, selfPath);
        if (initial.TargetPids.Count == 0) return;

        // Signal only each verified target dev PID's per-PID DevQuit.<pid> event; never open or signal NormalKernelPrefix + "Quit"
        // (shared with Store). Pre-upgrade sandbox targets without DevQuit.<pid> may fall back to SandboxKernelPrefix + "Quit".
        var targetSet = initial.TargetPids.ToHashSet();
        var needLegacySandboxQuit = false;
        foreach (var candidate in initialCandidates)
        {
            if (!targetSet.Contains(candidate.Pid)) continue;
            var signaled = SignalQuitEvent(TrayApplication.DevQuitEventName(candidate.Pid));
            if (!signaled && candidate.HoldsSandboxOwner)
                needLegacySandboxQuit = true;
        }
        if (needLegacySandboxQuit)
            SignalQuitEvent(TrayApplication.SandboxKernelPrefix + "Quit");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromMilliseconds(2500))
        {
            var remaining = EvaluateDevRelaunchTargets(
                SnapshotCandidates(selfId, currentSessionId, normalPrefix, sandboxPrefix),
                selfId, currentSessionId, selfPath);
            if (remaining.TargetPids.Count == 0) return;
            Thread.Sleep(50);
        }

        foreach (var p in System.Diagnostics.Process.GetProcessesByName(CryptDrive.AppBrand.ProcessName))
        {
            try
            {
                if (p.Id == selfId || p.HasExited || p.SessionId != currentSessionId) continue;
                if (!HoldsModeOwnerMutex(normalPrefix, p.Id) && !HoldsModeOwnerMutex(sandboxPrefix, p.Id)) continue;
                var modulePath = p.MainModule?.FileName;
                if (string.IsNullOrEmpty(modulePath) || !modulePath.Equals(selfPath, StringComparison.OrdinalIgnoreCase)) continue;
                p.Kill();
                p.WaitForExit(1500);
            }
            catch (Exception) { }
            finally
            {
                p.Dispose();
            }
        }
    }

    internal static bool HasActiveSandboxProcess()
    {
        var sandboxOwnerPrefix = TrayApplication.DevOwnerMutexPrefix(sandbox: true);
        int currentSessionId;
        using (var current = System.Diagnostics.Process.GetCurrentProcess())
            currentSessionId = current.SessionId;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(CryptDrive.AppBrand.ProcessName))
        {
            try
            {
                if (p.HasExited || p.SessionId != currentSessionId) continue;
                if (HoldsModeOwnerMutex(sandboxOwnerPrefix, p.Id)) return true;
            }
            catch (Exception) { }
            finally
            {
                p.Dispose();
            }
        }
        return false;
    }

    internal const string CleanTestOwnershipMarkerFile = ".plaindrive-clean-sandbox";
    private static readonly System.Text.RegularExpressions.Regex CleanTestGeneratedDirNameRegex =
        new(@"^plaindrive-clean-test-\d{8}-\d{6}-\d{3}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static void PruneStaleCleanTestFolders(string? tempRoot = null, TimeSpan? maxAge = null, Func<bool>? hasActiveSandbox = null)
    {
        try
        {
            if ((hasActiveSandbox ?? HasActiveSandboxProcess)()) return;
            var root = tempRoot ?? Path.GetTempPath();
            var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromHours(2));
            foreach (var dir in Directory.EnumerateDirectories(root, "plaindrive-clean-test-*"))
            {
                try
                {
                    var leaf = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!CleanTestGeneratedDirNameRegex.IsMatch(leaf)) continue;
                    var longPath = CryptDrive.Windows.FileHandles.LongPath(dir);
                    FileAttributes attr;
                    try { attr = File.GetAttributes(longPath); }
                    catch (Exception) { continue; }
                    if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                    if (!File.Exists(Path.Combine(longPath, CleanTestOwnershipMarkerFile))) continue;
                    if (Directory.GetLastWriteTimeUtc(longPath) >= cutoff) continue;
                    TryDeleteStaleDirectory(longPath);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }

    private static void TryDeleteStaleDirectory(string longDir)
    {
        FileAttributes attr;
        try { attr = File.GetAttributes(longDir); }
        catch (Exception) { return; }

        if ((attr & FileAttributes.ReparsePoint) != 0)
        {
            try
            {
                if ((attr & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(longDir, attr & ~FileAttributes.ReadOnly);
                Directory.Delete(longDir, recursive: false);
            }
            catch (Exception) { }
            return;
        }

        if ((attr & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
        {
            try { File.SetAttributes(longDir, FileAttributes.Directory); }
            catch (Exception) { }
        }

        try
        {
            foreach (var longFile in Directory.EnumerateFiles(longDir))
            {
                try
                {
                    FileAttributes fileAttr;
                    try { fileAttr = File.GetAttributes(longFile); }
                    catch (Exception) { continue; }
                    if ((fileAttr & FileAttributes.ReparsePoint) == 0
                        && (fileAttr & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        File.SetAttributes(longFile, FileAttributes.Normal);
                    }
                    File.Delete(longFile);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(longDir))
                TryDeleteStaleDirectory(sub);
        }
        catch (Exception) { }

        try
        {
            Directory.Delete(longDir, recursive: false);
        }
        catch (Exception) { }
    }
#endif

    /// <summary>
    /// Redirects <see cref="CryptDrive.Upload.AppSettings"/>, Google OAuth/account stores, and remembered vault keys
    /// to an isolated sandbox directory during local non-Store testing. Completely ignored when
    /// <paramref name="hasStoreIdentity"/> or <paramref name="storeBuild"/> is true.
    /// </summary>
    internal static string? ApplySandboxDirectory(string? envValue, bool hasStoreIdentity, bool storeBuild)
    {
        if (hasStoreIdentity || storeBuild || string.IsNullOrWhiteSpace(envValue)) return null;
        var dir = Path.GetFullPath(envValue.Trim());
        Directory.CreateDirectory(dir);
        CryptDrive.Upload.AppSettings.SandboxFolder = dir;
        CryptDrive.Google.GoogleAuth.AllTestsFolder = dir;
        CryptDrive.Google.GoogleAccountStore.AllTestsFolder = Path.Combine(dir, "google-accounts");
        SyncState.Folder = Path.Combine(dir, "sync");
        return dir;
    }

    /// <summary>Runs a CLI command with consistent error formatting and exit code (exposed for unit tests).</summary>
    internal static async Task<int> RunCliAsync(string[] args, TextWriter? output = null, TextWriter? error = null)
    {
        var stdout = output ?? Console.Out;
        var stderr = error ?? Console.Error;
        try
        {
            return await RunAsync(args, stdout, stderr);
        }
        catch (Exception ex)
        {
            // A command's own refusal is said plainly; anything else with where it happened.
            stderr.WriteLine(ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException ? ex.Message : ex);
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        switch (args[0].ToLowerInvariant())
        {
            case "quit":
                if (EventWaitHandle.TryOpenExisting(TrayApplication.QuitEventName, out var quit))
                {
                    using (quit) quit.Set();
                }
                return 0;

            // The user's own Google API client (a desktop app's client JSON from Google Cloud).
            case "register-google":
                if (args.Length != 2) throw new ArgumentException("register-google requires: <client-json-path>");
                CryptDrive.Google.GoogleAuth.RegisterClient(args[1]);
                stdout.WriteLine($"Registered the Google API client (project {CryptDrive.Google.GoogleAuth.ClientProject ?? "?"}).");
                stdout.WriteLine("The downloaded file is no longer needed. Next: sign-in");
                TrayApplication.Ask(["reload"]);
                return 0;

            case "status":
                await PrintStatusAsync(stdout, stderr);
                return 0;

            // For a setup by an AI agent: the sign-in address goes to the output too (the browser opens as well), to open in
            // the browser the agent uses. "sign-in" uses the user's own Google API client, registered with register-google.
            case "sign-in":
            {
                if (!CryptDrive.Google.GoogleAuth.HasClient)
                    throw new InvalidOperationException("No Google API client is registered. Run register-google <client-json-path> first (the desktop app's OAuth client JSON from your own Google Cloud project).");
                // (案A: adds the account chosen in the browser, or signs one in again; --account <address> signs in that one only)
                var wanted = OptionValue(args, "--account");
                // (an account kept here of that address: its own slot, by its key, once Google proves its subject; none, or one
                // not known by subject: the address filters what is chosen in the browser, and the sign-in is kept under the
                // subject Google proves: post-audit P0-1a)
                var stored = wanted is null ? null : CommandTarget(wanted);
                var request = stored is { } target
                    ? new CryptDrive.Google.GoogleSignInRequest(target.Identity, ExpectedKey: target.Identity.HasSubject ? target.Key : null)
                    : new CryptDrive.Google.GoogleSignInRequest(wanted is null ? null : new CryptDrive.Google.GoogleAccountIdentity(null, wanted), EmailHintOnly: wanted is not null);
                var result = await CryptDrive.Google.GoogleAccounts.Current.SignInAsync(request, url =>
                {
                    stdout.WriteLine(url);
                    stdout.Flush();
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
                    catch (System.ComponentModel.Win32Exception error) { stderr.WriteLine($"Could not open the browser: {error.Message}"); }
                }, null, CancellationToken.None);
                stdout.WriteLine($"Signed in: {result.Email} ({result.Outcome}); {CryptDrive.Google.GoogleAccount.Describe()}");
                TrayApplication.Ask(["reload"]);
                return 0;
            }

            case "drive-vaults":
            {
                var account = CommandAccount(args);
                var rootMount = await CryptDrive.Google.GoogleDriveVaults.MyDriveRootMountAsync(account, CancellationToken.None);
                stdout.WriteLine($"{rootMount.Location}\t{rootMount.Name}\t{rootMount.DrivePath}\t{account.Email}");
                return 0;
            }

            case "add-drive-vault" or "add-drive":
            {
                await RefreshLicenseForCliAsync(stderr);
                if (!StoreLicense.IsLicensed)
                    throw new InvalidOperationException($"Adding a drive requires the {CryptDrive.AppBrand.Name} full license. Open {CryptDrive.AppBrand.Name}, complete the Google Drive connection check, and purchase the full license.");
                var account = CommandAccount(args);
                var given = WithoutOption(args, "--account");
                if (given.Length > 2) throw new ArgumentException("add-drive requires: [display-name] [--account <address>]");
                var rootMount = await CryptDrive.Google.GoogleDriveVaults.MyDriveRootMountAsync(account, CancellationToken.None);
                var requestedName = given.Length == 2 ? given[1].Trim() : "";
                if (requestedName.Length > 0 && CryptDrive.Upload.VaultCatalog.NameProblem(requestedName) is { } problem)
                    throw new ArgumentException(problem);
                var already = false;
                var addedName = requestedName;
                // (the window's own registration planner, under the settings' cross-process lock: a My Drive root already on
                // the list, also one registered meanwhile by the window, is never added twice; post-audit P0-1b)
                CryptDrive.Upload.AppSettings.Update(current =>
                {
                    if (already = current.Vaults.Any(vault =>
                        (VaultStorage.SameRoot(vault.EncryptedFolder, rootMount.Location) || vault.IsMyDriveRoot)
                        && (string.IsNullOrEmpty(vault.AccountSub) || string.IsNullOrEmpty(account.Identity.Sub)
                            ? string.Equals(vault.AccountEmail, account.Email, StringComparison.OrdinalIgnoreCase)
                            : string.Equals(vault.AccountSub, account.Identity.Sub, StringComparison.Ordinal))))
                        return current;
                    addedName = requestedName.Length > 0
                        ? requestedName
                        : CryptDrive.Upload.CryptDriveWindow.DefaultVaultName(current.Vaults.Select(v => v.Name));
                    var profile = new CryptDrive.Upload.VaultProfile
                    {
                        Name = addedName, EncryptedFolder = rootMount.Location, DrivePath = rootMount.DrivePath, ExplorerSync = true,
                        IsMyDriveRoot = true,
                        // (the account it was found in, never "the one signed in now": 案A, E-9)
                        AccountEmail = account.Email, AccountSub = account.Identity.Sub ?? ""
                    };
                    return CryptDrive.Upload.CryptDriveWindow.AddNewProfile(current, profile);
                }, required: true);
                if (already) { stdout.WriteLine("Already added."); return 0; }
                TrayApplication.Ask(["reload"]);
                stdout.WriteLine($"Added {addedName}. Mounted in {CryptDrive.AppBrand.Name}.");
                return 0;
            }

            case "help" or "--help" or "-h":
                PrintHelp(stdout);
                return 0;

            default:
                throw new ArgumentException($"Unknown command: {args[0]}");
        }
    }

    /// <summary>Refreshes the Microsoft Store durable add-on license (bounded to 5 seconds) before CLI commands that report or require it.</summary>
    private static async Task RefreshLicenseForCliAsync(TextWriter stderr)
    {
        try { await StoreLicense.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { stderr.WriteLine("Store license check did not finish within 5 seconds."); }
    }

    /// <summary>The value after <paramref name="option"/> on the command line ("--account a@example.com"), or null.</summary>
    private static string? OptionValue(string[] args, string option)
    {
        var at = Array.FindIndex(args, arg => arg.Equals(option, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < args.Length ? args[at + 1].Trim() : null;
    }

    /// <summary>The command line without <paramref name="option"/> and its value.</summary>
    private static string[] WithoutOption(string[] args, string option)
    {
        var at = Array.FindIndex(args, arg => arg.Equals(option, StringComparison.OrdinalIgnoreCase));
        return at < 0 ? args : args.Where((_, index) => index != at && index != at + 1).ToArray();
    }

    /// <summary>
    /// The Google account a command works in (案A): "--account &lt;address&gt;", or the only account signed in; with several
    /// and none named, the command lists them and stops (never "the first one").
    /// </summary>
    private static CryptDrive.Google.GoogleAccountSession CommandAccount(string[] args)
    {
        var active = CryptDrive.Google.GoogleAccounts.Active;
        if (OptionValue(args, "--account") is { } wanted)
        {
            // (by address explicitly: two accounts of one address are never guessed between, post-audit P0-1a)
            var matching = active.Where(session => session.Identity.SameEmail(new CryptDrive.Google.GoogleAccountIdentity(null, wanted))).Take(2).ToArray();
            if (matching.Length > 1)
                throw new InvalidOperationException($"Several signed-in Google accounts have the address {wanted}: choose the account in {CryptDrive.AppBrand.Name}'s window.");
            return matching.FirstOrDefault()
                   ?? throw new InvalidOperationException($"{wanted} is not signed in. Signed in: {string.Join(", ", active.Select(session => session.Email))}. Run: sign-in --account {wanted}");
        }
        return active.Count switch
        {
            1 => active[0],
            0 => throw new InvalidOperationException("No Google account is signed in. Run: sign-in"),
            _ => throw new InvalidOperationException($"Several Google accounts are signed in ({string.Join(", ", active.Select(session => session.Email))}): name one with --account <address>.")
        };
    }

    /// <summary>
    /// The account kept on this PC that "sign-in --account &lt;address&gt;" signs in again (null: none of that address);
    /// several of one address need a choice in the window (post-audit P0-1a).
    /// </summary>
    private static CryptDrive.Google.GoogleAccountSession? CommandTarget(string wanted)
    {
        var matching = CryptDrive.Google.GoogleAccounts.All
            .Where(session => session.Identity.SameEmail(new CryptDrive.Google.GoogleAccountIdentity(null, wanted))).Take(2).ToArray();
        return matching.Length > 1
            ? throw new InvalidOperationException($"Several Google accounts kept on this PC have the address {wanted}: choose the account in {CryptDrive.AppBrand.Name}'s window.")
            : matching.FirstOrDefault();
    }

    /// <summary>
    /// What a setup (by a person or an AI agent, see AGENTS.md) needs to know: whether each step is done. No secrets.
    /// </summary>
    private static async Task PrintStatusAsync(TextWriter stdout, TextWriter stderr)
    {
        await RefreshLicenseForCliAsync(stderr);
        var running = System.Diagnostics.Process.GetProcessesByName(CryptDrive.AppBrand.ProcessName).Any(process => process.Id != Environment.ProcessId);
        var settings = CryptDrive.Upload.AppSettings.Load();
        stdout.WriteLine($"version: {AppUpdater.CurrentVersion}");
        stdout.WriteLine($"package: {MsixPackage.Describe()}");
        stdout.WriteLine($"edition: {(StoreLicense.IsLicensed ? "full" : "unlicensed")} ({StoreLicense.Current.Source})");
        stdout.WriteLine("updates: Microsoft Store");
        stdout.WriteLine($"running: {(running ? "yes" : "no")}");
        stdout.WriteLine($"transport: {CryptDrive.Google.GoogleAccount.Describe()}");
        stdout.WriteLine($"google-client: {(CryptDrive.Google.GoogleAuth.HasClient ? $"yes (project {CryptDrive.Google.GoogleAuth.ClientProject ?? "?"}{(CryptDrive.Google.GoogleAccount.IsSignedIn ? "" : ", not signed in yet")})" : "no")}");
        stdout.WriteLine($"google-sign-in: {(CryptDrive.Google.GoogleAccount.IsSignedIn ? "yes" : "no")}");
        foreach (var account in CryptDrive.Google.GoogleAccounts.All)
            stdout.WriteLine($"- google-account: {(account.Email.Length > 0 ? account.Email : "(unreadable record)")}: {account.State}{(account.Reason is { } reason ? $" ({reason})" : "")}");
        stdout.WriteLine($"drives: {settings.Vaults.Count}");
        foreach (var vault in settings.Vaults)
        {
            stdout.WriteLine($"- {vault.Name}: {vault.DrivePath}; connected: {(!vault.Disconnected ? "yes" : "no")}; " +
                             $"mode: {(vault.UsbDriveMount ? "virtual-usb" : vault.ExplorerSync ? vault.SyncFolder : "explorer-only")}");
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    internal static extern bool SetProcessDpiAwarenessContext(nint value);

    private static void PrintHelp(TextWriter stdout)
    {
        var help = """
            PlainDrive - Direct Google Drive mounting as a virtual USB drive and Windows Explorer integration

            plaindrive gui        open PlainDrive's window (drives, settings and transfers; stays in the notification area)
            plaindrive explore [drive-name]   open PlainDrive's explorer on a drive
            plaindrive tray       start in the notification area
            plaindrive quit       quit the running PlainDrive
            plaindrive settings [drive-folder]   open the window on the drives (with that drive's settings open)
            plaindrive status     what is set up: transport, Google API client, sign-in, drives (no secrets)
            plaindrive register-google <client-json-path>   register your own Google API client JSON
            plaindrive sign-in [--account <address>]   sign in to Google with your own Google API client
            plaindrive drive-vaults [--account <address>]   show the Google account's My Drive root mount
            plaindrive add-drive [display-name] [--account <address>]   mount the Google account's entire My Drive (alias: add-drive-vault)
            """;
        stdout.WriteLine(help);
    }
}
