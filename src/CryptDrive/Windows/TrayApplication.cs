using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using CryptDrive.Upload;
using Forms = System.Windows.Forms;

namespace CryptDrive.Windows;

/// <summary>How CryptDrive.exe was started.</summary>
public enum TrayStartMode
{
    /// <summary>At sign-in: only the notification-area icon.</summary>
    Hidden,
    /// <summary>"gui": open CryptDrive's own window.</summary>
    Window,
    /// <summary>Double-clicked: CryptDrive's explorer opens on the first vault (CryptDrive's window when there is none yet).</summary>
    Open
}

/// <summary>
/// Runs one Explorer bridge per vault with a notification-area icon, its OneDrive-like flyout (what is moving, the
/// space, the vaults, the commands; <see cref="TrayFlyoutWindow"/>) and CryptDrive's settings window (the vaults and
/// their settings, the mirrors, the account, general). What the icon's left click, right click and double-click do is
/// chosen in "全般" (<see cref="TrayClickSettings"/>, <see cref="TrayClickGate"/>). The UI runs as a WPF application with
/// Windows 11's Fluent theme; the tray icon itself is WinForms.
/// </summary>
public sealed class TrayApplication : IDisposable
{
    internal const string NormalKernelPrefix = AppBrand.NormalKernelPrefix;
    internal const string SandboxKernelPrefix = AppBrand.SandboxKernelPrefix;
    internal const string SandboxOAuthActiveEventName = AppBrand.SandboxKernelPrefix + "OAuthActive";

    /// <summary>Whether this process is running in isolated local sandbox mode (<c>PLAINDRIVE_SANDBOX_DIR</c> / <c>--dev-clean</c>).</summary>
    internal static bool IsSandboxMode => !MsixPackage.HasStoreIdentity && !AppUpdater.IsStoreBuild && !string.IsNullOrEmpty(AppSettings.SandboxFolder);

    internal static string DevOwnerMutexPrefix(bool sandbox) =>
        sandbox ? AppBrand.SandboxKernelPrefix + "OwnerPid." : AppBrand.NormalKernelPrefix + "DevOwnerPid.";

    internal static string DevQuitEventName(int pid) => AppBrand.NormalKernelPrefix + "DevQuit." + pid;

    internal static string KernelPrefixForSandboxFolder(string? sandboxFolder)
    {
        if (string.IsNullOrWhiteSpace(sandboxFolder)) return NormalKernelPrefix;
        var normalized = Path.GetFullPath(sandboxFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(normalized);
        if (leaf.StartsWith("plaindrive-clean-test-", StringComparison.OrdinalIgnoreCase))
            return SandboxKernelPrefix;
        var hash8 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToUpperInvariant())))[..8];
        return SandboxKernelPrefix + hash8 + ".";
    }

    private static string KernelPrefix => IsSandboxMode ? KernelPrefixForSandboxFolder(AppSettings.SandboxFolder) : NormalKernelPrefix;
    internal static string TrayMutexName => KernelPrefix + "Tray";
    internal static string ShowEventName => KernelPrefix + "ShowWindow";
    internal static string RequestEventName => KernelPrefix + "Request";
    internal static string QuitEventName => KernelPrefix + "Quit";
    internal static string ActivateEventName => KernelPrefix + "Activate";
    internal static string ActivateAuthCompleteEventName => KernelPrefix + "ActivateAuthComplete";
    internal static string ForegroundAckEventName => KernelPrefix + "ForegroundAck";

    private static readonly object SandboxOAuthGate = new();
    private static EventWaitHandle? _sandboxOAuthActive;
    private static long _sandboxOAuthTicket;
    internal static TimeSpan SandboxOAuthExpiryDuration { get; set; } = TimeSpan.FromMinutes(10);
    internal static TimeSpan DeferredUsbRetryInterval { get; set; } = TimeSpan.FromSeconds(5);
    private readonly System.Windows.Application _app;
    private readonly Forms.NotifyIcon _tray;
    private readonly System.Drawing.Icon _idleIcon = AppIcon.LoadSmall();
    private readonly System.Drawing.Icon _busyIcon = AppIcon.LoadSmallSyncing();
    private readonly CryptDriveWindow _window;
    private readonly System.Windows.Interop.HwndSource? _windowSource;
    private readonly TransferShutdownGuard _shutdownGuard;
    private readonly Func<VaultProfile, bool, CancellationToken, Action<CloudFilesProvider?>, Task> _bridge;
    internal readonly record struct PendingFormerRoot(string VaultId, string FormerRoot, string DisplayName);
    private readonly Dictionary<string, Bridge> _bridges = new();
    private readonly Dictionary<(string VaultId, string FormerRootUpper), PendingFormerRoot> _pendingFormerRootCleanups = new();
    private readonly object _providersGate = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CloudFilesProvider> _providers = new();
    private readonly EventWaitHandle _showEvent;
    private readonly EventWaitHandle _quitEvent;
#if !STORE_BUILD
    private readonly EventWaitHandle? _devQuitEvent;
#endif
    private readonly EventWaitHandle _requestEvent;
    private readonly EventWaitHandle _activateEvent;
    private readonly EventWaitHandle _activateAuthCompleteEvent;
    private readonly EventWaitHandle _foregroundAckEvent;
    private readonly object _signalWaitsGate = new();
    private RegisteredWaitHandle[]? _signalWaits;
    private readonly SemaphoreSlim _applying = new(1, 1);
    private readonly CancellationTokenSource _exitCts = new();
    private readonly DeferredUsbRetryScheduler _deferredUsbRetry;
    private readonly TrayFlyoutWindow _flyout;
    private readonly TrayClickGate _clicks;
    /// <summary>Windows' double-click time after a first left click (when a double-click has an action of its own).</summary>
    private readonly DispatcherTimer _clickWait;
    /// <summary>Active mount/connection warnings keyed by vault ID (derived into the tray tooltip; cleared on reconnect or vault removal).</summary>
    private readonly Dictionary<string, string> _bridgeWarnings = new(StringComparer.Ordinal);
    private const int LifecycleRunning = 0;
    private const int LifecycleExiting = 1;
    private const int LifecycleDisposed = 2;
    private int _lifecycleState;
    private bool _pendingUpdateBalloonActive;
    private bool IsExitingOrDisposed => Volatile.Read(ref _lifecycleState) >= LifecycleExiting;
    /// <summary>The handlers of other classes' static events, taken off again when the tray goes (none outlives it).</summary>
    private readonly Action _languageChanged, _googleChanged, _licenseChanged, _driverAvailabilityChanged;
    private readonly Action<string?> _externalUpdateBlocked;
    private readonly Action<string, string> _usbSaveFailed;
    private readonly Action<CryptDrive.Google.GoogleAccountChange> _accountChanged;

    /// <summary>A running bridge, the vault settings it was started with, and the mount mode it owns.</summary>
    internal sealed class Bridge(VaultProfile vault, bool virtualUsb, CancellationTokenSource stop, Task task)
    {
        private readonly object _retryLock = new();
        private Func<Task>? _retryTeardown;
        private Task? _inFlightRetry;
        private bool _retrySettled;

        public VaultProfile Vault { get; set; } = vault;
        public bool VirtualUsb { get; } = virtualUsb;
        public bool DeferredVirtualUsb { get; set; }
        public CancellationTokenSource Stop { get; } = stop;
        public Task Task { get; } = task;
        public Func<Task>? RetryTeardown
        {
            get { lock (_retryLock) return _retryTeardown; }
            set
            {
                lock (_retryLock)
                {
                    _retryTeardown = value;
                    if (value is not null) _retrySettled = false;
                }
            }
        }

        internal void AdoptRetryIfMissing(Func<Task>? candidate)
        {
            if (candidate is null) return;
            lock (_retryLock)
            {
                if (_retrySettled) return;
                _retryTeardown ??= candidate;
            }
        }

        internal Task? GetOrStartRetryAsync()
        {
            lock (_retryLock)
            {
                if (_inFlightRetry is { IsCompleted: false } active) return active;
                if (_retrySettled) return Task.CompletedTask;
                if (_retryTeardown is not { } retry) return null;
                _inFlightRetry = RunRetryCoreAsync(retry);
                return _inFlightRetry;
            }
        }

        private async Task RunRetryCoreAsync(Func<Task> retry)
        {
            try
            {
                await Task.Run(retry).ConfigureAwait(false);
                lock (_retryLock)
                {
                    _retryTeardown = null;
                    _retrySettled = true;
                }
            }
            catch (BridgeTeardownException error)
            {
                if (error.RetryTeardown is not null)
                    lock (_retryLock) _retryTeardown = error.RetryTeardown;
                throw;
            }
        }
    }

    internal sealed class DeferredUsbRetryScheduler(Func<TimeSpan> getInterval, Func<bool> hasDeferred, Func<Task> triggerReapply, CancellationToken stop)
    {
        private int _scheduled;

        public void ScheduleIfNeeded()
        {
            if (stop.IsCancellationRequested || !hasDeferred()) return;
            if (Interlocked.CompareExchange(ref _scheduled, 1, 0) != 0) return;
            var delay = getInterval();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _scheduled, 0);
                    return;
                }
                Interlocked.Exchange(ref _scheduled, 0);
                if (stop.IsCancellationRequested || !hasDeferred()) return;
                try { await triggerReapply().ConfigureAwait(false); }
                catch (Exception error) when (error is TaskCanceledException or OperationCanceledException or ObjectDisposedException) { }
            }, CancellationToken.None);
        }
    }

    private TrayApplication(System.Windows.Application app, TrayStartMode mode, Func<VaultProfile, bool, CancellationToken, Action<CloudFilesProvider?>, Task> bridge, string[]? request)
    {
        _app = app;
        _bridge = bridge;
        _deferredUsbRetry = new DeferredUsbRetryScheduler(
            () => DeferredUsbRetryInterval,
            () =>
            {
                if (IsExitingOrDisposed) return false;
                lock (_bridges) return HasDeferredVirtualUsbBridge(_bridges.Values) || _pendingFormerRootCleanups.Count > 0;
            },
            async () =>
            {
                if (IsExitingOrDisposed) return;
                await _app.Dispatcher.InvokeAsync(() =>
                {
                    if (!IsExitingOrDisposed) _ = ApplyVaultsAsync();
                }).Task.ConfigureAwait(false);
            },
            _exitCts.Token);
        // Create cross-process wait handles early so another CryptDrive.exe started right after Mutex acquisition can signal immediately.
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
#if !STORE_BUILD
        if (!StoreLicense.FromStore && !AppUpdater.IsStoreBuild)
        {
            try { _devQuitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DevQuitEventName(Environment.ProcessId)); }
            catch (UnauthorizedAccessException) { }
        }
#endif
        _requestEvent = new EventWaitHandle(false, EventResetMode.AutoReset, RequestEventName);
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateAuthCompleteEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateAuthCompleteEventName);
        _foregroundAckEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ForegroundAckEventName);
        _window = new CryptDriveWindow(id => _providers.GetValueOrDefault(id), SnapshotProviders);
        // Ensure a Win32 HWND even when started hidden so ShutdownBlockReasonCreate and WM_QUERYENDSESSION/WM_ENDSESSION work reliably.
        var windowHwnd = new System.Windows.Interop.WindowInteropHelper(_window).EnsureHandle();
        _shutdownGuard = new TransferShutdownGuard(
            () => _window.HasUnfinishedTransfers,
            () => IsExitingOrDisposed,
            ShutdownTargetHandles,
            EndSession,
            isApplyingUpdate: () => StorePackageUpdater.ApplyingUpdate,
            onCloseAppRestart: CloseAppForRestart);
        _windowSource = System.Windows.Interop.HwndSource.FromHwnd(windowHwnd);
        _windowSource?.AddHook(_shutdownGuard.HandleWindowMessage);
        _tray = new Forms.NotifyIcon { Icon = _idleIcon, Text = Truncate($"{AppBrand.Name} {AppUpdater.CurrentVersion}\n{Loc.T("起動しています")}"), Visible = true };
        _flyout = new TrayFlyoutWindow(_window, new TrayFlyoutActions(
            OpenSettings: ShowWindow,
            OpenPage: page => _window.Show(page),
            Exit: () => _ = ExitAsync(ask: true),
            OpenPrimaryVault: Open,
            // (a line of "最近のアクティビティ": its folder, with the item selected for 📁)
            OpenExplorer: (vaultId, path, select) => _window.OpenExplorer(vaultId, path, selectItemPath: select),
            OpenVaultFile: (vaultId, path) => _ = _window.OpenVaultFileAsync(vaultId, path)));
        // The clicks do what "全般" says (left and right: the progress, double-click: CryptDrive's explorer at first). With
        // a double-click action, a left click waits Windows' double-click time first, so a double-click never shows the
        // single click's action on the way.
        _clicks = new TrayClickGate(() => TrayClickSettings.From(AppSettings.Load()));
        _clickWait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, Forms.SystemInformation.DoubleClickTime)) };
        _clickWait.Tick += (_, _) => Apply(_clicks.WaitOver());
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) Apply(_clicks.LeftClick(_flyout.IsOpenOrJustClosed));
            else if (e.Button == Forms.MouseButtons.Right) Apply(_clicks.RightClick(_flyout.IsOpenOrJustClosed));
        };
        _tray.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) Apply(_clicks.LeftDoubleClick(_flyout.IsOpenOrJustClosed));
        };
        _window.ActivityChanged += activity =>
        {
            _tray.Icon = activity.IsBusy ? _busyIcon : _idleIcon;
            UpdateTooltip();
            _shutdownGuard.Update();
        };
        _window.Notify += (title, text) =>
        {
            if (!_window.IsVisible || !_window.IsActive) ShowBalloon(title, text);
        };
        _window.SettingsChanged += () => _ = ApplyVaultsAsync();
        // (what waits for a vault's bridge to stop before its folder is emptied: the settings applied, on this thread)
        _window.BridgesSettled = () => _app.Dispatcher.InvokeAsync(() => ApplyVaultsAsync(failWhenUnread: true)).Task.Unwrap();
        _window.RunExclusiveSyncFolderCleanup = RunExclusiveSyncFolderCleanupAsync;
        _window.ExitRequested += () => _ = ExitAsync(ask: false);
        _tray.BalloonTipClicked += (_, _) => OnBalloonTipClicked();
        // Register Windows Restart Manager ("tray") and PackageCatalog.PackageUpdating 0x80073D02 listener on Store packages.
        _externalUpdateBlocked = _ => _app.Dispatcher.BeginInvoke(ShowPendingUpdateBalloon);
        StorePackageUpdater.ExternalUpdateBlocked += _externalUpdateBlocked;
        StorePackageUpdater.Initialize();
        // Register kernel signal waits after StartAfterLicenseAsync finishes initial license wait so early IPC requests
        // (such as "explore") are not prematurely downgraded to unlicensed before StoreLicense.InitializeAsync resolves.
        // Files opened read-only from the explorer last time (a program still had them open then) go now.
        _ = Task.Run(Explorer.OpenedFiles.CleanUp);
        // Durable add-on license changed (initial Store read completed, or purchase completed): clean up trial demo data, refresh UI and start bridges.
        _licenseChanged = () => _app.Dispatcher.BeginInvoke(() =>
        {
            if (IsExitingOrDisposed) return;
            if (StoreLicense.IsLicensed)
            {
                _window.CloseDemoExplorers();
                _ = Task.Run(DemoVault.LockAndCleanUpOnLicense);
            }
            _window.RefreshInBackground();
            UpdateTooltip();
            _ = ApplyVaultsAsync();
        });
        StoreLicense.Changed += _licenseChanged;
        // Signed in or out, or Google no longer takes the sign-in kept (revoked, expired): the pages follow, and a
        // sign-in lost on its own is told (otherwise every request of the Explorer folders failed without a word, fable #13).
        _googleChanged = () => _app.Dispatcher.BeginInvoke(() =>
        {
            if (!IsExitingOrDisposed) _window.RefreshInBackground();
        });
        CryptDrive.Google.GoogleAuth.Changed += _googleChanged;
        // An account added, signed in again, needing a sign-in again or signed out (案A): the pages follow, the bridges of
        // that account's vaults start or stop at once, and an account signed in again lets its vaults open by themselves
        // again (P1-6). A sign-in Google no longer takes is told, naming the account (otherwise every request of its
        // Explorer folders failed without a word, fable #13).
        _accountChanged = change => _app.Dispatcher.BeginInvoke(() =>
        {
            if (IsExitingOrDisposed) return;
            // An account lost (removed on a reload, or demoted by a refresh: post-audit P0-2b): the keys it admitted leave
            // memory before anything else, even when a later change restored it meanwhile; a confirmed removal forgets its
            // storages and space too. Its own holds are then released by the current matching sign-in, if there is one.
            if (change.State is CryptDrive.Google.GoogleAccountState.Removed or CryptDrive.Google.GoogleAccountState.NeedsReauth)
            {
                SuspendLostAccount(change, AppSettings.Load().Vaults, CryptDrive.Google.GoogleAccounts.Current.Sessions);
                if (change.State == CryptDrive.Google.GoogleAccountState.Removed)
                {
                    CryptDrive.Vault.VaultStorage.Evict(change.Key);
                    DriveSpace.Forget(change.Key);
                }
                if (CryptDrive.Google.GoogleAccounts.Current.Find(change.Key) is { IsActive: true }) _window.AccountSignedIn(change.Key);
            }
            if (change.State == CryptDrive.Google.GoogleAccountState.Active) _window.AccountSignedIn(change.Key);
            if (StoreLicense.IsLicensed && change.Kind == CryptDrive.Google.GoogleAccountChangeKind.NeedsReauth)
            {
                var sign = Loc.T("Google にログインしてください（PlainDrive ウィンドウの「アカウント」）。");
                ShowBalloon(change.Email.Length > 0 ? change.Email : AppBrand.Name, sign);
            }
            UpdateTooltip();
            _window.RefreshInBackground();
            _ = ApplyVaultsAsync();
        });
        CryptDrive.Google.GoogleAccounts.Changed += _accountChanged;
        UpdateTooltip();
        // Another language chosen in "全般": the tooltip follows (the flyout and the windows follow on their own).
        _languageChanged = () => _app.Dispatcher.BeginInvoke(() =>
        {
            UpdateTooltip();
            _shutdownGuard.Update();
        });
        Loc.Changed += _languageChanged;
        _driverAvailabilityChanged = () => _app.Dispatcher.BeginInvoke(() =>
        {
            if (!IsExitingOrDisposed) _ = ApplyVaultsAsync();
        });
        DokanUsbDriveProvider.DriverAvailabilityChanged += _driverAvailabilityChanged;
        _usbSaveFailed = (title, message) => _app.Dispatcher.BeginInvoke(() =>
        {
            if (!IsExitingOrDisposed) ShowBalloon(title, message);
        });
        DokanUsbDriveProvider.SaveFailedNotification += _usbSaveFailed;
        // Windows signs out, restarts or shuts down: block with an OS shutdown warning while transfers are unfinished
        // (if the user or another app cancels shutdown, transfers continue; EndSession() only runs on confirmed
        // WM_ENDSESSION(wParam != 0) via _shutdownGuard or Dispatcher.ShutdownStarted, never during WM_QUERYENDSESSION).
        _app.SessionEnding += (_, e) =>
        {
            if (_shutdownGuard.ShouldCancelSessionEnding()) e.Cancel = true;
        };
        _app.Dispatcher.ShutdownStarted += (_, _) => EndSession();
        if (mode == TrayStartMode.Window && request is null) _app.Dispatcher.BeginInvoke(DispatcherPriority.Send, ShowWindow);
        _ = StartAfterLicenseAsync(mode, request);
    }

    /// <summary>
    /// Initializes the Store durable add-on license check (bounded to 5 seconds so startup never stalls; a late completion
    /// still triggers <see cref="StoreLicense.Changed"/>) before auto-unlocking/mounting vaults or acting on startup open/CLI requests.
    /// When the local ClipSVC cache had no license yet, waits up to 3 seconds for the background online check only if the
    /// user already has drives or launched with an explicit license-dependent intent.
    /// </summary>
    private async Task StartAfterLicenseAsync(TrayStartMode mode, string[]? request)
    {
        try
        {
            try { await StoreLicense.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { Console.Error.WriteLine("Initial Store license read did not finish within 5 seconds; continuing in background."); }
            if (IsExitingOrDisposed) return;
            if (!StoreLicense.IsLicensed && ShouldWaitForInitialOnlineLicense(mode, request, AppSettings.Load().Vaults.Count, PeekRequests()))
            {
                try { await StoreLicense.InitialOnlineCheck.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (TimeoutException) { Console.Error.WriteLine("Initial online Store license check did not finish within 3 seconds; continuing in background."); }
                if (IsExitingOrDisposed) return;
            }
            if (StoreLicense.IsLicensed) _ = Task.Run(DemoVault.LockAndCleanUpOnLicense);
            await ApplyVaultsAsync();
            if (IsExitingOrDisposed) return;
            CompleteStartupAfterVaults(
                mode,
                request,
                () => IsExitingOrDisposed,
                RegisterSignalWaits,
                TakeRequests,
                Handle,
                Open,
                action => _app.Dispatcher.BeginInvoke(action));
            // Non-blocking silent background update check a few seconds after startup (Store package only).
            if (MsixPackage.IsStorePackage)
                _ = StorePackageUpdater.RunSilentStartupCheckAsync(
                    _ => _app.Dispatcher.BeginInvoke(ShowPendingUpdateBalloon),
                    _exitCts.Token);
        }
        finally
        {
            if (!IsExitingOrDisposed) RegisterSignalWaits();
        }
    }

    internal static bool ShouldWaitForInitialOnlineLicense(
        TrayStartMode mode,
        string[]? request,
        int vaultCount,
        IReadOnlyList<string[]>? queuedRequests = null) =>
        vaultCount > 0
        || mode == TrayStartMode.Open
        || IsLicenseDependentRequest(request)
        || (queuedRequests is not null && queuedRequests.Any(IsLicenseDependentRequest));

    private static bool IsLicenseDependentRequest(string[]? request) =>
        request is ["explore" or "add-vault", ..];

    /// <summary>
    /// Registers kernel signal waits BEFORE opening any initial window/wizard (which may enter a modal ShowDialog()
    /// loop on NeedsInitialSetupFirst). Any AutoResetEvent signaled during startup remains set in the kernel and
    /// fires immediately upon RegisterWaitForSingleObject, processed by the UI Dispatcher (including inside ShowDialog).
    /// </summary>
    internal static void CompleteStartupAfterVaults(
        TrayStartMode mode,
        string[]? request,
        Func<bool> isExiting,
        Action registerSignalWaits,
        Func<IReadOnlyList<string[]>> takeRequests,
        Action<string[]> handle,
        Action open,
        Action<Action> postToUi)
    {
        registerSignalWaits();
        foreach (var pending in takeRequests())
        {
            if (isExiting()) return;
            handle(pending);
        }
        if (request is not null)
            postToUi(() => { if (!isExiting()) handle(request); });
        else if (mode == TrayStartMode.Open)
            postToUi(() => { if (!isExiting()) open(); });
    }

    internal static RegisteredWaitHandle RegisterDispatcherWait(
        EventWaitHandle signal,
        Dispatcher dispatcher,
        Func<bool> shouldSkip,
        Action onSignal) =>
        ThreadPool.RegisterWaitForSingleObject(signal, (_, _) =>
        {
            if (shouldSkip()) return;
            dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
            {
                if (shouldSkip()) return;
                onSignal();
            });
        }, null, Timeout.Infinite, executeOnlyOnce: false);

    private void RegisterSignalWaits()
    {
        lock (_signalWaitsGate)
        {
            if (IsExitingOrDisposed || _signalWaits is not null) return;
            bool Skip() => IsExitingOrDisposed;
            var waits = new List<RegisteredWaitHandle>(6)
            {
                RegisterDispatcherWait(_showEvent, _app.Dispatcher, Skip, () => { try { ShowWindow(); } finally { TryAckForeground(); } }),
                RegisterDispatcherWait(_activateAuthCompleteEvent, _app.Dispatcher, Skip, () => { try { Handle([UriProtocol.ActivateRequest, "auth-complete"]); } finally { TryAckForeground(); } }),
                RegisterDispatcherWait(_activateEvent, _app.Dispatcher, Skip, () => { try { Handle([UriProtocol.ActivateRequest, ""]); } finally { TryAckForeground(); } }),
                RegisterDispatcherWait(_requestEvent, _app.Dispatcher, Skip, () => { try { foreach (var pending in TakeRequests()) Handle(pending); } finally { TryAckForeground(); } }),
                RegisterDispatcherWait(_quitEvent, _app.Dispatcher, Skip, () => _ = ExitAsync(ask: false))
            };
#if !STORE_BUILD
            if (_devQuitEvent is not null)
                waits.Add(RegisterDispatcherWait(_devQuitEvent, _app.Dispatcher, Skip, () => _ = ExitAsync(ask: false)));
#endif
            _signalWaits = waits.ToArray();
        }
    }

    private void UnregisterSignalWaits()
    {
        RegisteredWaitHandle[]? waits;
        lock (_signalWaitsGate)
        {
            waits = _signalWaits;
            _signalWaits = null;
        }
        if (waits is null) return;
        foreach (var wait in waits) wait.Unregister(null);
    }

    private void TryAckForeground()
    {
        try { _foregroundAckEvent.Set(); }
        catch (ObjectDisposedException) { }
    }

    private static bool UsesSharedSandboxOAuthEvent => IsSandboxMode && KernelPrefix == SandboxKernelPrefix;

    /// <summary>
    /// Marks whether a <c>--dev-clean</c> sandboxed process (<see cref="UsesSharedSandboxOAuthEvent"/>) currently has a
    /// Google OAuth browser sign-in in progress or is awaiting browser return (<c>plaindrive://auth-complete</c>).
    /// No-op outside <c>--dev-clean</c> sandbox mode so custom sandboxes never perturb shared OAuth routing.
    /// </summary>
    internal static void SetSandboxOAuthActive(bool active)
    {
        if (!UsesSharedSandboxOAuthEvent) return;
        lock (SandboxOAuthGate)
        {
            _sandboxOAuthTicket++;
            if (active)
            {
                _sandboxOAuthActive ??= new EventWaitHandle(false, EventResetMode.ManualReset, SandboxOAuthActiveEventName);
                _sandboxOAuthActive.Set();
            }
            else
            {
                _sandboxOAuthActive?.Reset();
            }
        }
    }

    /// <summary>
    /// Schedules automatic reset of <see cref="SandboxOAuthActiveEventName"/> after <paramref name="delay"/>
    /// (default 10 minutes) if no newer sign-in supersedes it, so closing the browser without clicking
    /// "CryptDrive を開く" never leaves sandbox OAuth routing latched indefinitely.
    /// </summary>
    internal static void ScheduleSandboxOAuthExpiry(TimeSpan? delay = null)
    {
        if (!UsesSharedSandboxOAuthEvent) return;
        long ticket;
        lock (SandboxOAuthGate)
        {
            if (_sandboxOAuthActive is null) return;
            try
            {
                if (!_sandboxOAuthActive.WaitOne(0)) return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            ticket = ++_sandboxOAuthTicket;
        }
        var wait = delay ?? SandboxOAuthExpiryDuration;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(wait).ConfigureAwait(false); }
            catch (Exception) { return; }
            lock (SandboxOAuthGate)
            {
                if (_sandboxOAuthTicket == ticket && _sandboxOAuthActive is not null)
                {
                    try { _sandboxOAuthActive.Reset(); }
                    catch (ObjectDisposedException) { }
                }
            }
        });
    }

    /// <summary>Resets and disposes the sandbox OAuth-active kernel handle when the sandbox process exits or sign-in fails.</summary>
    internal static void ReleaseSandboxOAuthActive()
    {
        lock (SandboxOAuthGate)
        {
            _sandboxOAuthTicket++;
            if (_sandboxOAuthActive is null) return;
            try { _sandboxOAuthActive.Reset(); } catch (ObjectDisposedException) { }
            _sandboxOAuthActive.Dispose();
            _sandboxOAuthActive = null;
        }
    }

    /// <summary>
    /// Returns the session-scoped kernel event name for a zero-file <c>cryptdrive:</c> activation request
    /// (bypassing <see cref="RequestFolder"/> so sandboxed <c>--dev-clean</c> instances still receive browser links),
    /// or <see langword="null"/> for CLI requests that travel via <see cref="RequestFolder"/>.
    /// </summary>
    internal static string? ActivationEventNameFor(string[]? request, string? prefix = null)
    {
        if (request is not { Length: > 0 } || request[0] != UriProtocol.ActivateRequest) return null;
        var resolvedPrefix = prefix ?? KernelPrefix;
        return request.Length >= 2 && request[1] == "auth-complete"
            ? resolvedPrefix + "ActivateAuthComplete"
            : resolvedPrefix + "Activate";
    }

    /// <summary>
    /// Selects which kernel IPC prefix (<paramref name="sandboxPrefix"/> or <paramref name="normalPrefix"/>) should
    /// receive an incoming <c>cryptdrive:</c> browser protocol activation, or <see langword="null"/> when neither runs.
    /// </summary>
    internal static string? SelectLinkTargetPrefix(bool normalRunning, bool sandboxRunning, bool sandboxOAuth,
        string normalPrefix = NormalKernelPrefix, string sandboxPrefix = SandboxKernelPrefix) =>
        sandboxRunning && (sandboxOAuth || !normalRunning) ? sandboxPrefix
        : normalRunning ? normalPrefix
        : null;

    /// <summary>
    /// Routes a <c>cryptdrive:</c> link launched by the browser (where <c>CRYPTDRIVE_SANDBOX_DIR</c> is not inherited)
    /// to either a running sandbox instance (when its OAuth flow is active or no normal instance runs) or a running
    /// production/Store instance. Returns <see langword="true"/> when a running instance was signaled.
    /// </summary>
    internal static bool TryActivateRunningForLink(string[] activateRequest,
        string normalPrefix = NormalKernelPrefix, string sandboxPrefix = SandboxKernelPrefix)
    {
        static bool MutexExists(string name)
        {
            try
            {
                if (!Mutex.TryOpenExisting(name, out var existing)) return false;
                existing.Dispose();
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        static bool EventIsSignaled(string name)
        {
            try
            {
                if (!EventWaitHandle.TryOpenExisting(name, out var handle)) return false;
                using (handle) return handle.WaitOne(0);
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        var normalRunning = MutexExists(normalPrefix + "Tray");
        var sandboxRunning = MutexExists(sandboxPrefix + "Tray");
        var sandboxOAuthSignaled = EventIsSignaled(sandboxPrefix + "OAuthActive");
        // Fail-closed: if Sandbox.OAuthActive is signaled but Sandbox.Tray cannot be opened, do not fall back to
        // activating or launching a normal-profile instance.
        if (sandboxOAuthSignaled && !sandboxRunning)
            return ActivationEventNameFor(activateRequest, sandboxPrefix) is not null;
        var sandboxOAuth = sandboxRunning && sandboxOAuthSignaled;
        var targetPrefix = SelectLinkTargetPrefix(normalRunning, sandboxRunning, sandboxOAuth, normalPrefix, sandboxPrefix);
        if (targetPrefix is null) return false;
        if (ActivationEventNameFor(activateRequest, targetPrefix) is not { } eventName) return false;
        SignalRunningAndWaitAck(eventName, targetPrefix + "ForegroundAck");
        return true;
    }

    private CloudFilesProvider[] SnapshotProviders()
    {
        lock (_providersGate) return _providers.Values.ToArray();
    }

    // Requests ("cryptdrive settings", "cryptdrive explore"…) passed from other CryptDrive.exe processes: a file each,
    // one line per argument.
    internal static string RequestFolder => AppSettings.SandboxFolder is { Length: > 0 } sandbox
        ? Path.Combine(sandbox, "requests")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppBrand.AppDataFolderName, "requests");

    private static void WriteRequest(string[] request)
    {
        Directory.CreateDirectory(RequestFolder);
        File.WriteAllLines(Path.Combine(RequestFolder, Guid.NewGuid().ToString("N") + ".txt"), request);
    }

    private static List<string[]> PeekRequests()
    {
        var requests = new List<string[]>();
        if (!Directory.Exists(RequestFolder)) return requests;
        foreach (var file in Directory.EnumerateFiles(RequestFolder, "*.txt").OrderBy(File.GetCreationTimeUtc).ToArray())
        {
            try { requests.Add(File.ReadAllLines(file)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not read the request {AppLog.Redacted(file)}: {AppLog.Describe(error)}"); }
        }
        return requests;
    }

    private static List<string[]> TakeRequests()
    {
        var requests = new List<string[]>();
        if (!Directory.Exists(RequestFolder)) return requests;
        foreach (var file in Directory.EnumerateFiles(RequestFolder, "*.txt").OrderBy(File.GetCreationTimeUtc).ToArray())
        {
            try
            {
                requests.Add(File.ReadAllLines(file));
                File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not read the request {AppLog.Redacted(file)}: {AppLog.Describe(error)}"); }
        }
        return requests;
    }

    /// <summary>
    /// "add-vault" opens the page for adding a drive; "settings" opens the main/settings window (or a drive's settings when a
    /// drive folder is given); "explore" opens or activates PlainDrive's explorer ("explore &lt;drive name&gt;" opens that drive).
    /// </summary>
    private void Handle(string[] request) =>
        HandleRequest(request, _window, ShowWindow, () =>
        {
            // (signed in or out, or as another account: the space and the Drive's vaults remembered of the old sign-in go,
            // as after a sign-in in the window; post-fix S-3)
            if (ReloadGoogleSignIn()) _window.GoogleSignInReloaded();
            _window.ApplySettings();
        });

    internal static void HandleRequest(string[] request, CryptDriveWindow window, Action showWindow, Action? reload = null, bool? initialOnlinePending = null)
    {
        if (request.Length == 0) return;
        // A "plaindrive:" link (the Google sign-in's page): the window to the front, as it is.
        if (request[0] == UriProtocol.ActivateRequest)
        {
            if (!StoreLicense.IsLicensed && (request.Length < 2 || request[1] != "auth-complete"))
            {
                window.Show(CryptDriveWindow.Page.Vaults);
                var front = window.TopmostBrowserReturnTarget();
                CryptDriveWindow.ComeToFront(front);
                return;
            }
            window.BringForwardFromBrowser();
            return;
        }
        // (with no drive yet, or while unlicensed, "ドライブ" shows the onboarding card)
        if (request[0] == "add-vault")
        {
            window.Show(!StoreLicense.IsLicensed || AppSettings.Load().Vaults.Count == 0 ? CryptDriveWindow.Page.Vaults : CryptDriveWindow.Page.AddVault);
            return;
        }
        if (request[0] == "explore")
        {
            if (request.Length > 1 && !string.IsNullOrWhiteSpace(request[1]))
            {
                if (!StoreLicense.IsLicensed) { window.Show(CryptDriveWindow.Page.Vaults); return; }
                var named = AppSettings.Load().Vaults.FirstOrDefault(vault => vault.Name.Equals(request[1], StringComparison.CurrentCultureIgnoreCase));
                window.OpenExplorer(named?.Id);
                return;
            }
            if (StoreLicense.IsLicensed)
            {
                window.OpenOrActivateExplorer(VaultToOpen(AppSettings.Load().Vaults)?.Id);
            }
            else
            {
                var onlinePending = initialOnlinePending ?? !StoreLicense.InitialOnlineCheck.IsCompleted;
                window.OpenOrActivateExplorer(DemoVault.VaultId);
                if (onlinePending) window.UpgradeDemoExplorerOnInitialLicense = true;
            }
            return;
        }
        // The settings were changed by a command (such as add-drive-vault): read them again. And the sign-in: a command may
        // have signed in ("sign-in" of an AI agent's setup), which this running app had not followed until it was
        // started again (final audit T1-14).
        if (request[0] == "reload")
        {
            reload?.Invoke();
            return;
        }
        if (request[0] == "settings" && (request.Length == 1 || string.IsNullOrWhiteSpace(request[1])))
        {
            showWindow();
            return;
        }
        string? folder = null;
        if (request.Length > 1 && !string.IsNullOrWhiteSpace(request[1]))
        {
            try { folder = Path.GetFullPath(request[1]).TrimEnd('\\'); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Console.Error.WriteLine($"Ignoring invalid folder path in request: {AppLog.Describe(error)}");
            }
        }
        var vault = folder is null ? null : AppSettings.Load().Vaults.FirstOrDefault(vault =>
            vault.SyncFolder.Length > 0 && Path.GetFullPath(vault.SyncFolder).TrimEnd('\\').Equals(folder, StringComparison.OrdinalIgnoreCase));
        window.Show(CryptDriveWindow.Page.Vaults, vault?.Id);
    }

    /// <summary>
    /// The Google accounts kept on this PC read again (another CryptDrive.exe signed in or out, 案A: each account's record
    /// on its own; an account signed out elsewhere goes with its storages only). Returns whether anything changed.
    /// </summary>
    private static bool ReloadGoogleSignIn()
    {
        try
        {
            var before = CryptDrive.Google.GoogleAccounts.All.Select(session => session.Key).ToHashSet();
            var changed = CryptDrive.Google.GoogleAccounts.Current.Reload();
            foreach (var gone in before.Where(key => CryptDrive.Google.GoogleAccounts.Current.Find(key) is null))
                CryptDrive.Vault.VaultStorage.Evict(gone);
            return changed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not read the Google sign-in again: {AppLog.Describe(error)}");
            return false;
        }
    }

    /// <summary>
    /// Starts a bridge for every vault shown in Windows Explorer and stops the bridges of vaults that were
    /// removed, renamed or moved. Registrations of folders no longer used are removed from Explorer.
    /// </summary>
    private async Task ApplyVaultsAsync(bool failWhenUnread = false)
    {
        await _applying.WaitAsync();
        try { await ApplyVaultsCoreAsync(failWhenUnread); }
        finally { _applying.Release(); }
    }

    /// <summary>
    /// Whether a mounted virtual USB drive for <paramref name="vault"/> should stay mounted with its RAM pending saves
    /// when its Google account transitions to <see cref="CryptDrive.Google.GoogleAccountState.NeedsReauth"/> (token
    /// expired/revoked remotely, not explicit sign-out or vault lock), so re-signing in flushes the edits without loss.
    /// </summary>
    internal static bool ShouldRetainUsbOnNeedsReauth(
        VaultProfile vault,
        CryptDrive.Google.GoogleAccountSession? session,
        IReadOnlyList<CryptDrive.Google.GoogleAccountSession>? sessions = null) =>
        session is { State: CryptDrive.Google.GoogleAccountState.NeedsReauth }
        && !NativeUnlock.IsLockedThisSession(vault)
        && DokanUsbDriveProvider.IsVaultTransferring(vault.Id)
        && VaultAccounts.Resolve(VaultAccounts.Live(vault), sessions ?? CryptDrive.Google.GoogleAccounts.Current.Sessions) is VaultAccount.Waiting waiting
        && ReferenceEquals(waiting.Session, session);

    /// <summary>
    /// The vaults of an account lost (post-audit P0-2b: removed, seen on a reload, or demoted by a refresh): their keys
    /// leave memory, also the keys that account admitted whatever their profile says now, and they wait for it; a vault
    /// bound to another account is left alone. Taken from the change's own identity (a removed account is no longer in
    /// the registry). The keys kept on this PC and the user's own locks stay.
    /// </summary>
    internal static void SuspendLostAccount(CryptDrive.Google.GoogleAccountChange change, IReadOnlyList<VaultProfile> vaults,
        IReadOnlyList<CryptDrive.Google.GoogleAccountSession> sessions)
    {
        if (change.State is not (CryptDrive.Google.GoogleAccountState.Removed or CryptDrive.Google.GoogleAccountState.NeedsReauth)) return;
        var own = vaults.Where(vault => CryptDrive.Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder)
                                        && (VaultAccounts.Resolve(vault, sessions) is VaultAccount.Waiting waiting && waiting.Session.Key == change.Key
                                            || VaultAccounts.Recorded(vault) is { } recorded && change.Identity is { } previous && VaultAccounts.SameRecordedAccount(recorded, previous)))
            .Where(vault => VaultAccounts.Resolve(vault, sessions) is not VaultAccount.Bound bound || bound.Session.Key == change.Key)
            .Where(vault => change.State != CryptDrive.Google.GoogleAccountState.NeedsReauth
                            || !DokanUsbDriveProvider.IsVaultTransferring(vault.Id))
            .ToList();
        NativeUnlock.SuspendForAccount(own, change.Key);
    }

    /// <summary>
    /// Starts a bridge's provider and publishes it only while it is still wanted and its account's admission is still the
    /// one it was prepared under (post-audit P0-2a): checked before the start, inside it right before Windows is told
    /// about the folder (the provider's <c>canConnect</c>), and again before publication, which runs under the account's
    /// admission. A vault on this PC (no session) is checked against the stop and <paramref name="stillWanted"/> only.
    /// </summary>
    internal static bool StartBridgeIfCurrent(CryptDrive.Google.GoogleAccountSession? session,
        CryptDrive.Google.GoogleAccountSession.Admission? admission, CancellationToken stop,
        Func<bool> stillWanted, Action start, Action publish)
    {
        if (stop.IsCancellationRequested || !stillWanted()) return false;
        if (session is null)
        {
            start();
            if (stop.IsCancellationRequested || !stillWanted()) return false;
            publish();
            return true;
        }
        if (admission is not { } expected) return false;
        if (!session.TryAdmit(expected, () => true, out _)) return false;
        start();
        if (stop.IsCancellationRequested || !stillWanted()) return false;
        return session.TryAdmit(expected, () =>
        {
            if (stop.IsCancellationRequested) return false;
            publish();
            return true;
        }, out var published) && published;
    }

    private async Task ApplyVaultsCoreAsync(bool failWhenUnread = false)
    {
        if (IsExitingOrDisposed)
        {
            if (failWhenUnread)
            {
                bool any;
                lock (_bridges) any = _bridges.Count > 0;
                if (any) throw new IOException($"{AppBrand.Name} is exiting; bridges are still stopping.");
            }
            return;
        }
        try
        {
            var current = AppSettings.Load();
            if (current.Unread)
            {
                if (failWhenUnread) throw new IOException("settings.json could not be read.");
                return;
            }
            var all = current.Vaults;
            if (StoreLicense.IsLicensed) _ = NativeUnlock.WarmUpAsync(all);
            var shown = all.Where(UsesExplorerSync).ToList();
            // A vault mirrored to folders of this PC runs too, shown in Explorer or not.
            // (another Google account's vaults wait until that account is signed in again: its sign-in would only be refused)
            var wanted = all.Where(WantsBridge).ToDictionary(vault => vault.Id);
            List<Bridge> stopping;
            // (a vault bound to another account than its bridge was started with is started again, M-17; only an account filled
            // in where none was recorded, the same one, leaves it running)
            lock (_bridges) stopping = _bridges.Values.Where(running => ShouldStopBridge(running, wanted)).ToList();
            // C-1: if Dokan became available while an Explorer-mode bridge still has unsent, transferring, or open local files,
            // keep that CloudFilesProvider bridge running until those settle instead of hiding the sync root and trapping data.
            var deferredExplorerVaults = new List<VaultProfile>();
            var deferred = new HashSet<Bridge>();
            if (stopping.Count > 0)
            {
                foreach (var running in stopping)
                {
                    if (running.RetryTeardown is not null || running.Stop.IsCancellationRequested || running.Task.IsCompleted
                        || !IsUsbTransitionOnly(running.Vault, running.VirtualUsb, wanted))
                        continue;
                    CloudFilesProvider? activeProvider;
                    lock (_providersGate) _providers.TryGetValue(running.Vault.Id, out activeProvider);
                    if (await ShouldDeferVirtualUsbTransitionAsync(running.Vault, activeProvider))
                    {
                        Console.WriteLine($"{AppLog.Redacted(running.Vault.Id)}: deferring virtual USB transition while local sync folder is busy or has unsent/open files.");
                        deferred.Add(running);
                        deferredExplorerVaults.Add(running.Vault);
                    }
                }
                if (deferred.Count > 0)
                    stopping.RemoveAll(deferred.Contains);
            }
            var stoppingSet = stopping.ToHashSet();
            lock (_bridges)
                RefreshSurvivingBridges(_bridges.Values, stoppingSet, deferred, wanted);
            // Each vault shown in Explorer is an entry of its own in the navigation pane (the single "CryptDrive" entry of
            // earlier versions goes), while it is unlocked only: a locked vault's folder is taken out of Explorer by its bridge
            // (LockedExplorerFolder), also right after start and while unlicensed. (Only the
            // keys already in memory are asked about here: nothing is read from the Credential Manager or Google Drive. A vault
            // unlocked by itself a moment later is shown by its bridge, CloudFilesProvider.Start.)
            // (案A: and only while the vault's own Google account is signed in: never shown for an account signed out, E-6)
            var navVaults = deferredExplorerVaults.Count == 0
                ? shown
                : shown.Concat(deferredExplorerVaults).DistinctBy(vault => vault.Id).ToList();
            try { ShellSyncRootRegistration.SetVaultFolders(StoreLicense.IsLicensed ? navVaults.Where(vault => NativeUnlock.HasKeyInMemory(vault) && CryptDrive.Google.GoogleAccount.IsVaultAccountSignedIn(vault)).Select(vault => vault.SyncFolder).ToList() : []); }
            catch (Exception error) { Console.Error.WriteLine($"Could not update the navigation pane: {AppLog.Describe(error)}"); }
            // Post-audit P0-2a: every stopping bridge stays owned (in _bridges) until its teardown is confirmed: first all are
            // told to stop, then each is joined (disconnected from Windows, its workers drained) and only then let go. One that
            // cannot confirm its teardown stays, is never replaced with a new connection, retains an actionable retry delegate
            // for subsequent passes, and fails the caller waiting for the bridges to settle (a sign-out then keeps its grant).
            lock (_bridges)
                PreRegisterFormerRoots(stopping, wanted, _pendingFormerRootCleanups);
            var attemptedFormerRootCleanups = new HashSet<(string VaultId, string FormerRootUpper)>();
            var unsettled = await StopBridgesAsync(
                stopping,
                _bridges,
                wanted,
                vaultId => { lock (_providersGate) _providers.TryRemove(vaultId, out _); },
                async formerVault =>
                {
                    if (formerVault.SyncFolder.Length == 0) return;
                    var formerRoot = NormalizeFolderPath(formerVault.SyncFolder);
                    var pendingTarget = new PendingFormerRoot(formerVault.Id, formerRoot, formerVault.Name);
                    var pendingKey = PendingFormerRootKey(formerVault.Id, formerRoot);
                    lock (_bridges) _pendingFormerRootCleanups[pendingKey] = pendingTarget;
                    CancellationToken stop;
                    try { stop = _exitCts.Token; }
                    catch (ObjectDisposedException) { return; }
                    if (IsExitingOrDisposed || stop.IsCancellationRequested) return;
                    var hidden = false;
                    try
                    {
                        hidden = await Task.Run(() => LockedExplorerFolder.HideWhileLocked(formerRoot, formerVault.Name, formerVault.Id, stop: stop)) is not null;
                    }
                    catch (Exception error) { Console.Error.WriteLine($"{AppLog.Redacted(formerVault.Id)}: could not hide former Explorer sync root: {AppLog.Describe(error)}"); }
                    if (IsExitingOrDisposed || stop.IsCancellationRequested || !hidden)
                    {
                        attemptedFormerRootCleanups.Add(pendingKey);
                        return;
                    }
                    attemptedFormerRootCleanups.Add(pendingKey);
                    var cleaned = await TryCleanUpFormerSyncRootAsync(pendingTarget);
                    if (cleaned)
                        lock (_bridges) _pendingFormerRootCleanups.Remove(pendingKey);
                });
            if (IsExitingOrDisposed)
            {
                if (unsettled.Count > 0) throw new BridgeTeardownException(unsettled);
                return;
            }
            // (what is wanted is looked at again from the states now: an account may have signed out while the bridges stopped)
            var latest = AppSettings.Load();
            if (latest.Unread)
            {
                if (unsettled.Count > 0) throw new BridgeTeardownException(unsettled);
                if (failWhenUnread) throw new IOException("settings.json could not be read.");
                return;
            }
            wanted = latest.Vaults.Where(WantsBridge).ToDictionary(vault => vault.Id);
            // C-1: before starting a new virtual USB bridge, check off-thread whether its SyncFolder still has unsent or open files;
            // if so, start in Explorer Sync mode until those finish settling.
            List<VaultProfile> toStart;
            lock (_bridges) toStart = wanted.Values.Where(vault => !_bridges.ContainsKey(vault.Id)).ToList();
            var deferNewToExplorer = new HashSet<string>(StringComparer.Ordinal);
            foreach (var vault in toStart)
            {
                if (!UsesVirtualUsb(vault) || !vault.ExplorerSync || vault.SyncFolder.Length == 0) continue;
                if (await ShouldDeferVirtualUsbTransitionAsync(vault, activeProvider: null))
                {
                    Console.WriteLine($"{AppLog.Redacted(vault.Id)}: local sync folder is busy or has unsent/open files; starting in Explorer Sync mode until clear.");
                    deferNewToExplorer.Add(vault.Id);
                }
            }
            List<string> keep;
            HashSet<string> runningExplorerIds;
            lock (_bridges)
            {
                foreach (var vault in wanted.Values.Where(vault => !_bridges.ContainsKey(vault.Id)))
                {
                    var started = Start(vault, forceExplorerSync: deferNewToExplorer.Contains(vault.Id));
                    _bridges[vault.Id] = started;
                    if (BridgeOwnsExplorerSyncRoot(started.Vault, started.VirtualUsb))
                    {
                        var startedRootUpper = NormalizeFolderPath(started.Vault.SyncFolder).ToUpperInvariant();
                        foreach (var staleKey in _pendingFormerRootCleanups.Keys.Where(k => k.FormerRootUpper == startedRootUpper).ToList())
                            _pendingFormerRootCleanups.Remove(staleKey);
                    }
                }
                keep = _bridges.Values
                    .Where(bridge => BridgeOwnsExplorerSyncRoot(bridge.Vault, bridge.VirtualUsb))
                    .Select(bridge => bridge.Vault.SyncFolder)
                    .ToList();
                runningExplorerIds = _bridges.Values
                    .Where(bridge => !bridge.VirtualUsb)
                    .Select(bridge => bridge.Vault.Id)
                    .ToHashSet();
            }
            PruneBridgeWarnings(wanted, toStart);
            if (string.IsNullOrEmpty(AppSettings.SandboxFolder))
            {
                await Task.Run(() =>
                {
                    try { ShellSyncRootRegistration.RemoveStaleRegistrations(keep); }
                    catch (Exception error) { Console.Error.WriteLine($"{AppLog.Describe(error)} {error.StackTrace}"); }
                    // The empty folders of vaults no longer shown (taken off the list, or turned off) are removed too.
                    try { VaultCatalog.RemoveEmptyLeftoverFolders(VaultCatalog.DefaultSyncParent, all.Where(vault => UsesExplorerSync(vault) || runningExplorerIds.Contains(vault.Id))); }
                    catch (Exception error) { Console.Error.WriteLine($"{AppLog.Describe(error)} {error.StackTrace}"); }
                });
            }
            if (!IsExitingOrDisposed && !_exitCts.IsCancellationRequested)
            {
                List<((string VaultId, string FormerRootUpper) Key, PendingFormerRoot Target)> pendingCleanups;
                lock (_bridges) pendingCleanups = _pendingFormerRootCleanups.Select(entry => (entry.Key, entry.Value)).ToList();
                foreach (var (key, target) in pendingCleanups)
                {
                    if (IsExitingOrDisposed || _exitCts.IsCancellationRequested) break;
                    if (attemptedFormerRootCleanups.Contains(key)) continue;
                    if (await TryCleanUpFormerSyncRootAsync(target))
                        lock (_bridges) _pendingFormerRootCleanups.Remove(key);
                }
            }
            if (unsettled.Count > 0) throw new BridgeTeardownException(unsettled);
        }
        finally
        {
            if (!IsExitingOrDisposed)
                _deferredUsbRetry.ScheduleIfNeeded();
        }
    }

    internal static (string VaultId, string FormerRootUpper) PendingFormerRootKey(string vaultId, string formerRoot) =>
        (vaultId, NormalizeFolderPath(formerRoot).ToUpperInvariant());

    internal static void RefreshSurvivingBridges(
        IEnumerable<Bridge> bridges,
        IReadOnlySet<Bridge> stopping,
        IReadOnlySet<Bridge> deferred,
        IReadOnlyDictionary<string, VaultProfile> wanted)
    {
        foreach (var bridge in bridges)
        {
            var isDeferred = deferred.Contains(bridge);
            if (!stopping.Contains(bridge) && !isDeferred && wanted.TryGetValue(bridge.Vault.Id, out var currentWanted))
                bridge.Vault = currentWanted;
            bridge.DeferredVirtualUsb = isDeferred;
        }
    }

    internal static void PreRegisterFormerRoots(
        IEnumerable<Bridge> stopping,
        IReadOnlyDictionary<string, VaultProfile> wanted,
        Dictionary<(string VaultId, string FormerRootUpper), PendingFormerRoot> pendingFormerRootCleanups)
    {
        foreach (var running in stopping)
        {
            if (running.Vault.SyncFolder.Length == 0 || !ShouldHideFormerSyncRoot(running.Vault, running.VirtualUsb, wanted))
                continue;
            var formerRoot = NormalizeFolderPath(running.Vault.SyncFolder);
            var pendingKey = PendingFormerRootKey(running.Vault.Id, formerRoot);
            pendingFormerRootCleanups[pendingKey] = new PendingFormerRoot(running.Vault.Id, formerRoot, running.Vault.Name);
        }
    }

    private Task<bool> TryCleanUpFormerSyncRootAsync(PendingFormerRoot target)
    {
        CancellationToken stop;
        try { stop = _exitCts.Token; }
        catch (ObjectDisposedException) { return Task.FromResult(false); }
        return TryCleanUpFormerSyncRootCoreAsync(target, () => IsExitingOrDisposed, stop, _bridges, _providersGate, _providers);
    }

    internal static Task<bool> TryCleanUpFormerSyncRootCoreAsync(
        VaultProfile formerVault,
        Func<bool> isExiting,
        CancellationToken stop,
        Dictionary<string, Bridge> bridges,
        object providersGate,
        System.Collections.Concurrent.ConcurrentDictionary<string, CloudFilesProvider> providers,
        Func<string, bool>? isRegistered = null) =>
        TryCleanUpFormerSyncRootCoreAsync(
            new PendingFormerRoot(formerVault.Id, formerVault.SyncFolder, formerVault.Name),
            isExiting, stop, bridges, providersGate, providers, isRegistered);

    internal static async Task<bool> TryCleanUpFormerSyncRootCoreAsync(
        PendingFormerRoot target,
        Func<bool> isExiting,
        CancellationToken stop,
        Dictionary<string, Bridge> bridges,
        object providersGate,
        System.Collections.Concurrent.ConcurrentDictionary<string, CloudFilesProvider> providers,
        Func<string, bool>? isRegistered = null)
    {
        if (target.FormerRoot.Length == 0) return true;
        if (isExiting() || stop.IsCancellationRequested) return false;
        var formerRoot = NormalizeFolderPath(target.FormerRoot);
        try
        {
            var latestSettings = AppSettings.Load();
            if (latestSettings.Unread) return false;
            var ownedByExplorerSetting = latestSettings.Vaults.Any(v =>
                UsesExplorerSync(v)
                && NormalizeFolderPath(v.SyncFolder).Equals(formerRoot, StringComparison.OrdinalIgnoreCase));
            if (ownedByExplorerSetting) return true;
            bool ownedByExplorerBridge;
            lock (bridges)
                ownedByExplorerBridge = bridges.Values.Any(b => BridgeOwnsExplorerSyncRoot(b.Vault, b.VirtualUsb)
                    && NormalizeFolderPath(b.Vault.SyncFolder).Equals(formerRoot, StringComparison.OrdinalIgnoreCase));
            bool ownedByProvider;
            lock (providersGate)
                ownedByProvider = providers.Values.Any(active =>
                    active.Root.Length > 0
                    && NormalizeFolderPath(active.Root).Equals(formerRoot, StringComparison.OrdinalIgnoreCase));
            if (ownedByExplorerBridge || ownedByProvider) return false;
            var currentVault = latestSettings.Vaults.FirstOrDefault(v => v.Id == target.VaultId);
            var localOnly = currentVault is not null ? VaultCatalog.LocalOnlyFolders(currentVault) : [];
            var checkRegistered = isRegistered ?? ShellSyncRootRegistration.IsRegistered;
            var retryNeeded = false;
            await Task.Run(() =>
            {
                if (stop.IsCancellationRequested)
                {
                    retryNeeded = true;
                    return;
                }
                if (checkRegistered(formerRoot))
                {
                    var hideAgain = LockedExplorerFolder.HideWhileLocked(formerRoot, target.DisplayName, target.VaultId, stop: stop);
                    if (hideAgain is null || stop.IsCancellationRequested || checkRegistered(formerRoot))
                    {
                        retryNeeded = true;
                        return;
                    }
                }
                if (Directory.Exists(formerRoot))
                {
                    var inUse = VaultFilesInUse.FindInDirectory(formerRoot, localOnly, stop);
                    if (stop.IsCancellationRequested || inUse is not null)
                    {
                        retryNeeded = true;
                        return;
                    }
                    var snap = VaultCatalog.SnapshotRenamedFolder(formerRoot, localOnly, vaultId: target.VaultId, stop: stop);
                    if (stop.IsCancellationRequested)
                    {
                        retryNeeded = true;
                        return;
                    }
                    VaultCatalog.RemoveRenamedLeftover(formerRoot, snap, out var retryableLeftover, stop);
                    if (retryableLeftover || stop.IsCancellationRequested)
                    {
                        retryNeeded = true;
                        return;
                    }
                }
                if (!stop.IsCancellationRequested && !Directory.Exists(formerRoot))
                {
                    var markCleared = LockedExplorerFolder.TryTakeHiddenMark(formerRoot);
                    var syncCleared = SyncState.TryForgetRecordsOf(formerRoot, target.VaultId);
                    if (!markCleared || !syncCleared)
                        retryNeeded = true;
                }
            }).ConfigureAwait(false);
            return !retryNeeded;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{AppLog.Redacted(target.VaultId)}: could not clean up former Explorer sync root: {AppLog.Describe(error)}");
            return false;
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static string NormalizeFolderPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal Task RunExclusiveSyncFolderCleanupAsync(string? vaultId, string folder, Action<CancellationToken> cleanup)
    {
        if (IsExitingOrDisposed || folder.Length == 0) return Task.CompletedTask;
        CancellationToken stop;
        try { stop = _exitCts.Token; }
        catch (ObjectDisposedException) { return Task.CompletedTask; }
        return RunExclusiveSyncFolderCleanupCoreAsync(_applying, () => IsExitingOrDisposed, stop, _bridges, _providersGate, _providers, vaultId, folder, cleanup);
    }

    internal static async Task RunExclusiveSyncFolderCleanupCoreAsync(
        SemaphoreSlim applyGate,
        Func<bool> isExiting,
        CancellationToken stop,
        Dictionary<string, Bridge> bridges,
        object providersGate,
        System.Collections.Concurrent.ConcurrentDictionary<string, CloudFilesProvider> providers,
        string? vaultId,
        string folder,
        Action<CancellationToken> cleanup,
        Func<string, bool>? isRegistered = null)
    {
        if (isExiting() || stop.IsCancellationRequested || folder.Length == 0) return;
        try { await applyGate.WaitAsync(stop).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { return; }
        try
        {
            if (isExiting() || stop.IsCancellationRequested) return;
            var fullFolder = NormalizeFolderPath(folder);
            lock (bridges)
            {
                if (bridges.Values.Any(b => BridgeOwnsExplorerSyncRoot(b.Vault, b.VirtualUsb)
                        && NormalizeFolderPath(b.Vault.SyncFolder).Equals(fullFolder, StringComparison.OrdinalIgnoreCase)))
                    return;
            }
            lock (providersGate)
            {
                if ((vaultId is not null && providers.ContainsKey(vaultId))
                    || providers.Values.Any(active => NormalizeFolderPath(active.Root).Equals(fullFolder, StringComparison.OrdinalIgnoreCase)))
                    return;
            }
            if ((isRegistered ?? ShellSyncRootRegistration.IsRegistered)(folder)) return;
            await Task.Run(() => cleanup(stop)).ConfigureAwait(false);
        }
        finally { applyGate.Release(); }
    }

    internal static bool HasDeferredVirtualUsbBridge(IEnumerable<Bridge> bridges) =>
        bridges.Any(static bridge =>
            (!bridge.VirtualUsb && (UsesVirtualUsb(bridge.Vault) || bridge.DeferredVirtualUsb))
            || bridge.RetryTeardown is not null
            || bridge.Task.IsFaulted);

    internal static async Task<bool> ShouldDeferVirtualUsbTransitionAsync(VaultProfile vault, CloudFilesProvider? activeProvider)
    {
        if (activeProvider?.IsTransferring == true) return true;
        var folder = vault.SyncFolder;
        var localOnly = VaultCatalog.LocalOnlyFolders(vault);
        return await Task.Run(() =>
        {
            if (!Directory.Exists(folder)) return false;
            return CloudFilesProvider.HasUnsentFiles(folder, localOnly, vault.Id)
                || CloudFilesProvider.HasFilesOpenForWriting(folder, localOnly)
                || VaultFilesInUse.FindInVault(vault) is not null;
        }).ConfigureAwait(false);
    }

    internal static Func<Task>? ExtractFaultedRetryTeardown(Task task) =>
        task is { IsFaulted: true, Exception: { } agg }
        && agg.Flatten().InnerExceptions.OfType<BridgeTeardownException>().FirstOrDefault(static e => e.RetryTeardown is not null) is { RetryTeardown: { } retry }
            ? retry
            : null;

    internal static async Task<Exception?> SettleStoppingBridgeAsync(Bridge running)
    {
        if (running.GetOrStartRetryAsync() is { } retryTask)
        {
            try
            {
                await retryTask.ConfigureAwait(false);
                return null;
            }
            catch (BridgeTeardownException error)
            {
                Console.Error.WriteLine($"{AppLog.Redacted(running.Vault.Id)}: the bridge's teardown retry is still not confirmed: {AppLog.Describe(error)}");
                return error;
            }
        }
        try
        {
            await running.Task.ConfigureAwait(false);
            return null;
        }
        catch (BridgeTeardownException error)
        {
            running.AdoptRetryIfMissing(error.RetryTeardown);
            Console.Error.WriteLine($"{AppLog.Redacted(running.Vault.Id)}: the bridge's teardown is not confirmed: {AppLog.Describe(error)}");
            return error;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"{AppLog.Describe(error)} {error.StackTrace}");
            return null;
        }
    }

    internal static async Task<List<Exception>> StopBridgesAsync(
        IReadOnlyList<Bridge> stopping,
        Dictionary<string, Bridge> bridges,
        IReadOnlyDictionary<string, VaultProfile> wanted,
        Action<string> removeProvider,
        Func<VaultProfile, Task> hideFormerSyncRoot)
    {
        foreach (var running in stopping)
        {
            running.AdoptRetryIfMissing(ExtractFaultedRetryTeardown(running.Task));
            SafeCancel(running.Stop);
        }
        var unsettled = new List<Exception>();
        foreach (var running in stopping)
        {
            var teardownError = await SettleStoppingBridgeAsync(running);
            if (teardownError is not null)
            {
                unsettled.Add(teardownError);
                continue;
            }
            lock (bridges)
                if (bridges.TryGetValue(running.Vault.Id, out var owned) && ReferenceEquals(owned, running)) bridges.Remove(running.Vault.Id);
            removeProvider(running.Vault.Id);
            running.Stop.Dispose();
            if (ShouldHideFormerSyncRoot(running.Vault, running.VirtualUsb, wanted))
                await hideFormerSyncRoot(running.Vault);
        }
        return unsettled;
    }

    /// <summary>Whether the vault is configured to mount exclusively as a Dokan virtual USB drive.</summary>
    internal static bool UsesVirtualUsb(VaultProfile vault) =>
        vault.UsbDriveMount && DokanUsbDriveProvider.IsDriverInstalled;

    /// <summary>
    /// Whether <paramref name="vault"/> is currently operating in Virtual USB mode rather than a deferred Explorer Sync
    /// fallback (<see cref="CloudFilesProvider"/> still connected while unsent/open local files settle).
    /// </summary>
    internal static bool EffectivelyUsesVirtualUsb(VaultProfile vault, bool hasActiveExplorerProvider, char? usbLetter = null)
    {
        if (!UsesVirtualUsb(vault)) return false;
        var mounted = usbLetter ?? DokanUsbDriveProvider.MountedLetterFor(vault.Id);
        return mounted is not null || !hasActiveExplorerProvider;
    }

    /// <summary>Whether the vault mounts as a standard Windows Explorer Cloud Files SyncRoot (mutually exclusive with <see cref="UsesVirtualUsb"/>).</summary>
    internal static bool UsesExplorerSync(VaultProfile vault) =>
        !UsesVirtualUsb(vault) && vault.ExplorerSync && vault.SyncFolder.Length > 0;

    /// <summary>
    /// Whether a vault runs a bridge: shown in Windows Explorer (or virtual USB drive), and not another Google account's (its sign-in
    /// would only be refused), nor in a cloud of a later version (nothing of it can be opened here, final audit T1-13).
    /// </summary>
    internal static bool WantsBridge(VaultProfile vault) =>
        (UsesExplorerSync(vault) || UsesVirtualUsb(vault))
        // (案A: a vault whose account is on this PC, signed in or waiting for a sign-in again: its bridge waits and
        // connects the moment it is; a signed-out account's vaults, and those whose account is not known yet, run none.
        // While unlicensed, NativeUnlock.Key returns null so the bridge stays locked and hides via HideWhileLocked
        // instead of RemoveStaleRegistrations raw-unregistering the SyncRoot.)
        && VaultAccounts.Resolve(vault) is VaultAccount.Bound or VaultAccount.Waiting or VaultAccount.NotGoogle
        && !CryptDrive.Vault.VaultStorage.IsUnsupportedCloud(vault.EncryptedFolder);

    /// <summary>Whether a running bridge owns a Windows Explorer Cloud Files SyncRoot folder.</summary>
    internal static bool BridgeOwnsExplorerSyncRoot(VaultProfile vault, bool virtualUsb) =>
        !virtualUsb && vault.ExplorerSync && vault.SyncFolder.Length > 0;

    /// <summary>Returns a copy of <paramref name="vault"/> with Virtual USB settings cleared so non-USB settings can be compared independently.</summary>
    internal static VaultProfile WithoutUsbSettings(VaultProfile vault) =>
        vault with { UsbDriveMount = false, UsbDriveLetter = "", UsbAllowOtherSessions = false };

    /// <summary>Whether a running bridge must be stopped and replaced for <paramref name="wanted"/>.</summary>
    internal static bool ShouldStopBridge(VaultProfile runningVault, bool runningVirtualUsb, IReadOnlyDictionary<string, VaultProfile> wanted)
    {
        if (!wanted.TryGetValue(runningVault.Id, out var vault)) return true;
        if (AccountChanged(runningVault, vault)) return true;
        var nextVirtualUsb = UsesVirtualUsb(vault);
        if (nextVirtualUsb != runningVirtualUsb) return true;
        return !runningVirtualUsb && !nextVirtualUsb
            ? WithoutUsbSettings(vault) != WithoutUsbSettings(runningVault)
            : vault != runningVault;
    }

    /// <summary>Whether a live bridge entry (including one retained with a pending teardown retry, cancellation, or completed/faulted task) must be reconciled.</summary>
    internal static bool ShouldStopBridge(Bridge running, IReadOnlyDictionary<string, VaultProfile> wanted) =>
        running.RetryTeardown is not null
        || running.Stop.IsCancellationRequested
        || running.Task.IsCompleted
        || ShouldStopBridge(running.Vault, running.VirtualUsb, wanted);

    /// <summary>Whether a running Explorer-mode bridge would only stop because virtual USB mode became available or was enabled for the exact same non-USB vault settings and account.</summary>
    internal static bool IsUsbTransitionOnly(VaultProfile runningVault, bool runningVirtualUsb, IReadOnlyDictionary<string, VaultProfile> wanted) =>
        BridgeOwnsExplorerSyncRoot(runningVault, runningVirtualUsb)
        && wanted.TryGetValue(runningVault.Id, out var nextVault)
        && WithoutUsbSettings(nextVault) == WithoutUsbSettings(runningVault)
        && !AccountChanged(runningVault, nextVault)
        && UsesVirtualUsb(nextVault);

    /// <summary>Whether a stopped Explorer-mode bridge is transitioning into virtual USB mode and must hide its former sync root.</summary>
    internal static bool ShouldHideFormerSyncRoot(VaultProfile runningVault, bool runningVirtualUsb, IReadOnlyDictionary<string, VaultProfile> wanted) =>
        BridgeOwnsExplorerSyncRoot(runningVault, runningVirtualUsb)
        && wanted.TryGetValue(runningVault.Id, out var nextVault)
        && UsesVirtualUsb(nextVault);

    /// <summary>
    /// Whether an ending bridge takes its vault's Explorer folder out of Explorer on its way out, as a locked vault's
    /// (<see cref="LockedExplorerFolder.HideWhileLocked"/>, Fable V-1): a folder it showed in this run and has not hidden
    /// since, while the vault is no longer to be shown: its key left memory (locked, or held for its account), or its
    /// Google account is no longer signed in for it (a sign-out stops the bridge the moment it begins, before its loop
    /// could look again and hide the folder: the placeholders, a list of the vault's names, stayed in the folder). A vault
    /// still unlocked with its account (its settings changed, CryptDrive quits) is left as it is. Called only after the
    /// bridge's provider disconnected.
    /// </summary>
    internal static bool LeavesExplorerWhenStopped(VaultProfile vault, bool shownSinceHidden, bool? virtualUsb = null) =>
        shownSinceHidden && (virtualUsb.HasValue ? BridgeOwnsExplorerSyncRoot(vault, virtualUsb.Value) : UsesExplorerSync(vault))
        && (!NativeUnlock.HasKeyInMemory(vault)
            || CryptDrive.Vault.VaultStorage.IsGoogleDrive(vault.EncryptedFolder) && VaultAccounts.BridgeSession(vault) is null);

    /// <summary>Whether a vault's account changed since its bridge started (an account filled in where none was is no change).</summary>
    internal static bool AccountChanged(VaultProfile running, VaultProfile now) =>
        VaultAccounts.Recorded(running) is { } before && (VaultAccounts.Recorded(now) is not { } after || !VaultAccounts.SameRecordedAccount(before, after));

    private Bridge Start(VaultProfile vault, bool forceExplorerSync = false)
    {
        var virtualUsb = !forceExplorerSync && UsesVirtualUsb(vault);
        var usesExplorer = BridgeOwnsExplorerSyncRoot(vault, virtualUsb);
        var stop = new CancellationTokenSource();
        var task = Task.Run(async () =>
        {
            try
            {
                // Started from the startup apps, CryptDrive can run before the drive of its folders (such as a virtual disk) is
                // mounted. (The folder itself is made by the bridge once the vault is unlocked: a locked vault's folder may
                // have been removed, with nothing of this PC left in it.)
                if (usesExplorer)
                    while (Path.GetPathRoot(vault.SyncFolder) is { } drive && !Directory.Exists(drive)) await Task.Delay(TimeSpan.FromSeconds(2), stop.Token);
                await _bridge(vault, virtualUsb, stop.Token, provider =>
                {
                    lock (_providersGate)
                    {
                        if (provider is null) _providers.TryRemove(vault.Id, out _);
                        else _providers[vault.Id] = provider;
                    }
                    // The vault's line ("Googleドライブに接続しています…") and its "エクスプローラーで開く" follow at once,
                    // without waiting for something else to build the page again. (Connected: the vault was reached with the
                    // account signed in now, and a vault of an earlier version gets that account's address: final audit T1-8.)
                    _ = _app.Dispatcher.BeginInvoke(() =>
                    {
                        if (provider is not null)
                        {
                            ClearBridgeWarning(vault.Id);
                            _window.BackfillAccountEmails();
                        }
                        _window.RefreshInBackground();
                    });
                });
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            // (a teardown that could not be confirmed while stopping is the caller's to know: never taken for a stop)
            catch (Exception error) when (error is not BridgeTeardownException)
            {
                Console.Error.WriteLine($"{AppLog.Redacted(vault.Id)}: the bridge stopped: {AppLog.Describe(error)}");
                _ = _app.Dispatcher.BeginInvoke(() =>
                {
                    if (IsExitingOrDisposed) return;
                    SetBridgeWarning(vault.Id, vault.Name);
                    ShowBalloon(Loc.F("{0} に接続できません", vault.Name), error.Message);
                });
            }
        });
        _ = task.ContinueWith(_ =>
        {
            if (!IsExitingOrDisposed) _deferredUsbRetry.ScheduleIfNeeded();
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new Bridge(vault, virtualUsb, stop, task);
    }

    // ---------------------------------------------------------------- tooltip and notifications

    /// <summary>
    /// Derives the tray tooltip status line deterministically from live state in strict priority order:
    /// transferring -&gt; Google re-authentication required -&gt; mount/connection warning -&gt; idle normal text.
    /// Periodic idle <see cref="CryptDriveWindow.ActivityChanged"/> updates never overwrite active warnings.
    /// </summary>
    internal static string DeriveTooltipStatus(
        bool isBusy,
        string? activitySummary,
        bool needsReauth,
        string? warningVaultName)
    {
        if (isBusy && !string.IsNullOrWhiteSpace(activitySummary))
            return activitySummary;
        if (needsReauth)
            return Loc.T("Google にログインしてください（PlainDrive ウィンドウの「アカウント」）。");
        if (!string.IsNullOrWhiteSpace(warningVaultName))
            return Loc.F("{0} に接続できません", warningVaultName);
        return Loc.T("ドライブを表示しています");
    }

    private void SetBridgeWarning(string vaultId, string vaultName)
    {
        lock (_bridgeWarnings) _bridgeWarnings[vaultId] = vaultName;
        UpdateTooltip();
    }

    private void ClearBridgeWarning(string vaultId)
    {
        bool changed;
        lock (_bridgeWarnings) changed = _bridgeWarnings.Remove(vaultId);
        if (changed) UpdateTooltip();
    }

    private void PruneBridgeWarnings(IReadOnlyDictionary<string, VaultProfile> wanted, IReadOnlyList<VaultProfile> restarting)
    {
        var changed = false;
        lock (_bridgeWarnings)
        {
            foreach (var vault in restarting)
                changed |= _bridgeWarnings.Remove(vault.Id);
            foreach (var id in _bridgeWarnings.Keys.Where(id => !wanted.ContainsKey(id)).ToArray())
                changed |= _bridgeWarnings.Remove(id);
        }
        if (changed) UpdateTooltip();
    }

    private string? FirstBridgeWarning()
    {
        lock (_bridgeWarnings)
            return _bridgeWarnings.Count > 0 ? _bridgeWarnings.Values.First() : null;
    }

    /// <summary>The tooltip: name and version, and what PlainDrive is doing (derived deterministically from live state).</summary>
    private string Tooltip()
    {
        var activity = _window.Activity;
        var needsReauth = StoreLicense.IsLicensed
            && CryptDrive.Google.GoogleAccounts.Current.Sessions.Any(s => s.State == CryptDrive.Google.GoogleAccountState.NeedsReauth);
        return Truncate($"{AppBrand.Name} {AppUpdater.CurrentVersion}\n{DeriveTooltipStatus(activity.IsBusy, activity.Summary, needsReauth, FirstBridgeWarning())}");
    }

    private void UpdateTooltip()
    {
        if (IsExitingOrDisposed || _tray is null) return;
        if (!_app.Dispatcher.CheckAccess())
        {
            _ = _app.Dispatcher.BeginInvoke(UpdateTooltip);
            return;
        }
        _tray.Text = Tooltip();
    }

    private void ShowPendingUpdateBalloon()
    {
        if (IsExitingOrDisposed) return;
        _window.RefreshInBackground();
        var body = _window.Busy
            ? Loc.T("転送完了後に「更新」画面から更新して再起動できます。")
            : Loc.T("ここをクリックするか「更新」画面の「更新して再起動」から安全に適用できます。");
        ShowBalloon(Loc.T("PlainDrive の更新準備ができました"), body, forPendingUpdate: true);
    }

    private void ShowBalloon(string title, string text, bool forPendingUpdate = false)
    {
        _pendingUpdateBalloonActive = forPendingUpdate;
        if (string.IsNullOrEmpty(text)) text = string.IsNullOrEmpty(title) ? AppBrand.Name : title;
        _tray.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.None);
    }

    internal static bool ShouldOpenUpdatesPageOnBalloonClick(bool pendingUpdateBalloonActive, bool hasPendingUpdate) =>
        pendingUpdateBalloonActive && hasPendingUpdate;

    private void OnBalloonTipClicked()
    {
        var openUpdates = ShouldOpenUpdatesPageOnBalloonClick(_pendingUpdateBalloonActive, StorePackageUpdater.HasPendingUpdate);
        _pendingUpdateBalloonActive = false;
        if (openUpdates)
        {
            _window.Show(CryptDriveWindow.Page.Updates);
            return;
        }
        ShowWindow();
    }

    /// <summary>
    /// CryptDrive.exe double-clicked (or the flyout's "フォルダーを開く"): CryptDrive's explorer opens on the first vault;
    /// with none yet, the settings' "保管庫".
    /// </summary>
    private void Open()
    {
        if (!StoreLicense.IsLicensed) { _window.Show(CryptDriveWindow.Page.Vaults); return; }
        var vaults = AppSettings.Load().Vaults;
        if (VaultToOpen(vaults) is { } vault) _window.OpenExplorer(vault.Id);
        else _window.Show(CryptDriveWindow.Page.Vaults);
    }

    /// <summary>The vault the icon opens CryptDrive's explorer on: the first unlocked one, else the first of the list (null when there is none).</summary>
    internal static VaultProfile? VaultToOpen(IReadOnlyList<VaultProfile> vaults, Func<VaultProfile, bool>? unlocked = null) =>
        vaults.FirstOrDefault(unlocked ?? NativeUnlock.IsUnlocked) ?? vaults.FirstOrDefault();

    /// <summary>Does what a click on the icon decided (<see cref="TrayClickGate"/>).</summary>
    private void Apply(TrayClickDecision decision)
    {
        if (decision.StopWait) _clickWait.Stop();
        if (decision.StartWait)
        {
            // (Windows' setting is read each time: changed in the Control Panel, it applies at once)
            _clickWait.Interval = TimeSpan.FromMilliseconds(Math.Max(1, Forms.SystemInformation.DoubleClickTime));
            _clickWait.Start();
        }
        if (decision.CloseFlyout) _flyout.HideFlyout();
        switch (decision.Run)
        {
            case TrayClickAction.Flyout: _flyout.Toggle(); break;
            case TrayClickAction.Explorer: _flyout.HideFlyout(); Open(); break;
            case TrayClickAction.Settings: _flyout.HideFlyout(); ShowWindow(); break;
            case TrayClickAction.Menu: ShowMenu(); break;
        }
    }

    /// <summary>The icon's menu (Windows' own): open the settings, quit.</summary>
    private void ShowMenu()
    {
        _flyout.HideFlyout();
        TrayMenu.Show(_flyout.Handle, [
            new TrayMenu.Item(Loc.T("設定を開く"), ShowWindow, Default: true),
            null,
            new TrayMenu.Item(Loc.T("PlainDrive を終了"), () => _ = ExitAsync(ask: true))
        ]);
    }

    private void ShowWindow()
    {
        // What changed on other PCs shows within seconds, not at the next minute's look.
        foreach (var provider in SnapshotProviders()) provider.RefreshSoon();
        _window.ShowInitialSetupOrMainWindow();
    }

    /// <param name="ask">Quitting from the menu: says what stops working and how to start CryptDrive again.</param>
    private async Task ExitAsync(bool ask = true)
    {
        if (!_app.Dispatcher.CheckAccess())
        {
            await _app.Dispatcher.InvokeAsync(() => ExitAsync(ask)).Task.Unwrap();
            return;
        }
        if (IsExitingOrDisposed) return;
        if (ask)
        {
            if (DokanUsbDriveProvider.TotalPendingSaveCount > 0)
            {
                using (var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                {
                    try { await DokanUsbDriveProvider.FlushPendingSavesForAsync(null, flushCts.Token); }
                    catch (OperationCanceledException) when (flushCts.IsCancellationRequested) { }
                    catch (Exception error) { Console.Error.WriteLine($"Pending save flush before exit failed: {AppLog.Describe(error)}"); }
                }
                var pendingCount = DokanUsbDriveProvider.TotalPendingSaveCount;
                if (pendingCount > 0 && !Dialogs.Confirm(_window.IsVisible ? _window : null,
                    Loc.T("未送信の保存データがあります"),
                    Loc.F("仮想 USB ドライブに Google ドライブへ未送信の保存データが {0} 件残っています（回線切断または容量制限など）。\n\n今終了すると、未送信の編集内容は破棄されます（Google ドライブ上の編集前の版は残ります）。", pendingCount),
                    Loc.T("未送信の変更を破棄して終了する"), cancelFirst: true, cancelText: Loc.T("戻って待機する")))
                    return;
            }
            var unlocked = AppSettings.Load().Vaults.Where(NativeUnlock.IsUnlocked).ToList();
            if (await Task.Run(() => VaultFilesInUse.FindInAnyVault(unlocked)) is var (_, open))
            {
                Dialogs.Message(_window.IsVisible ? _window : null, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(open));
                return;
            }
            var startupEnabled = (await StartupRegistration.ReadAsync()).IsEnabled;
            if (!Dialogs.Confirm(_window.IsVisible ? _window : null, Loc.T("PlainDrive を終了しますか？"),
                    Loc.F("終了すると、マウント中のドライブを開けなくなります。{0}\n\nもう一度使うときはスタートメニューから PlainDrive を起動してください。{1}", (_window.Busy ? Loc.T("実行中の転送も中止されます（送信済みのファイルは Google ドライブに残ります）。") : ""), (startupEnabled ? Loc.T("次回 Windows にサインインしたときは自動で起動します。") : "")), Loc.T("終了する"), cancelFirst: true, cancelText: Loc.T("しない"))) return;
            var unlockedAfter = AppSettings.Load().Vaults.Where(NativeUnlock.IsUnlocked).ToList();
            if (await Task.Run(() => VaultFilesInUse.FindInAnyVault(unlockedAfter)) is var (_, openAfter))
            {
                Dialogs.Message(_window.IsVisible ? _window : null, Loc.T("ファイルが使用中です"), VaultFilesInUse.OperationBlockedMessage(openAfter));
                return;
            }
        }
        // In this order (neon H-13): nothing new starts (no request handled, no bridge started by a change of the
        // settings: one being applied finishes first, and any after it sees the exit), then one list of the bridges.
        if (Interlocked.CompareExchange(ref _lifecycleState, LifecycleExiting, LifecycleRunning) != LifecycleRunning) return;
        SafeCancel(_exitCts);
        try
        {
            UnregisterSignalWaits();
            _clickWait.Stop();
            var applying = await _applying.WaitAsync(TimeSpan.FromSeconds(30));
            Bridge[] bridges;
            try
            {
                lock (_bridges) bridges = _bridges.Values.ToArray();
            }
            finally
            {
                if (applying) _applying.Release();
            }
            // The transfers stop writing (and close the vaults they opened) before the vaults' views are closed.
            try { await _window.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException) { Console.Error.WriteLine("Some transfers did not stop in time."); }
            foreach (var running in bridges)
            {
                running.AdoptRetryIfMissing(ExtractFaultedRetryTeardown(running.Task));
                SafeCancel(running.Stop);
            }
            var stopped = new List<Bridge>();
            var deadline = Environment.TickCount64 + 30_000;
            foreach (var running in bridges)
            {
                var left = Math.Max(0, deadline - Environment.TickCount64);
                try
                {
                    if (running.GetOrStartRetryAsync() is { } retryTask)
                    {
                        await retryTask.WaitAsync(TimeSpan.FromMilliseconds(left));
                        stopped.Add(running);
                    }
                    else
                    {
                        await running.Task.WaitAsync(TimeSpan.FromMilliseconds(left));
                        if (running.Task.IsCompletedSuccessfully) stopped.Add(running);
                    }
                }
                catch (TimeoutException) { Console.Error.WriteLine("A bridge did not stop in time."); }
                catch (Exception error) { Console.Error.WriteLine($"A bridge ended with {AppLog.Describe(error)}."); }
            }
            // A vault that will be locked at the next start (automatic unlocking off) leaves Explorer now, as when it is
            // locked: its entry is not left in the navigation pane while CryptDrive is not running. Only bridges confirmed
            // disconnected above are hidden (P-04), alongside any former Explorer sync root whose HideWhileLocked was
            // interrupted by exit while transitioning to Virtual USB.
            PendingFormerRoot[] pendingFormerRoots;
            lock (_bridges) pendingFormerRoots = _pendingFormerRootCleanups.Values.ToArray();
            var leaving = CollectShutdownHideTargets(bridges, stopped, pendingFormerRoots, _providersGate, _providers);
            if (leaving.Count > 0)
            {
                try { await Task.Run(() => { foreach (var target in leaving) LockedExplorerFolder.HideWhileLocked(target.FormerRoot, target.DisplayName, target.VaultId); }).WaitAsync(TimeSpan.FromSeconds(30)); }
                catch (TimeoutException) { Console.Error.WriteLine("Taking the locked vaults out of Explorer did not finish in time."); }
            }
        }
        finally
        {
            _shutdownGuard.Release();
            _window.ReleaseTransferProtections();
            _flyout.Close();
            _window.AllowClose = true;
            _window.CloseSetupWizardForExit();
            _window.Close();
            // (a copy a program still had open when its explorer window closed)
            try { Explorer.OpenedFiles.CleanUp(); }
            catch { }
            _app.Shutdown();
        }
    }

    private static void SafeCancel(CancellationTokenSource stop)
    {
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// The vaults (of <paramref name="bridges"/>, all stopped) that will be locked at the next start: automatic unlocking
    /// off, or locked by hand in this session. They leave Explorer when CryptDrive ends
    /// (<see cref="LockedExplorerFolder.HideWhileLocked"/>), so their names do not stay in the navigation pane and their
    /// folders while CryptDrive is not running.
    /// </summary>
    private static List<VaultProfile> LockedAtNextStart(IEnumerable<Bridge> bridges) => bridges
        .Where(running => BridgeOwnsExplorerSyncRoot(running.Vault, running.VirtualUsb))
        .Select(running => running.Vault)
        .Where(NativeUnlock.IsLockedThisSession).ToList();

    internal static List<PendingFormerRoot> CollectShutdownHideTargets(
        IReadOnlyList<Bridge> bridges,
        IReadOnlyList<Bridge> stopped,
        IReadOnlyList<PendingFormerRoot> pendingFormerRoots,
        object providersGate,
        System.Collections.Concurrent.ConcurrentDictionary<string, CloudFilesProvider> providers,
        Func<string, bool>? isRegistered = null,
        Func<string, bool>? directoryExists = null)
    {
        var result = new List<PendingFormerRoot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vault in LockedAtNextStart(stopped))
        {
            if (vault.SyncFolder.Length == 0) continue;
            var normalized = NormalizeFolderPath(vault.SyncFolder);
            if (seen.Add(normalized))
                result.Add(new PendingFormerRoot(vault.Id, normalized, vault.Name));
        }
        if (pendingFormerRoots.Count == 0) return result;
        var stoppedSet = new HashSet<Bridge>(stopped);
        var stillConnected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bridge in bridges)
        {
            if (!stoppedSet.Contains(bridge) && BridgeOwnsExplorerSyncRoot(bridge.Vault, bridge.VirtualUsb))
                stillConnected.Add(NormalizeFolderPath(bridge.Vault.SyncFolder));
        }
        lock (providersGate)
        {
            foreach (var active in providers.Values)
            {
                if (active.Root.Length > 0)
                    stillConnected.Add(NormalizeFolderPath(active.Root));
            }
        }
        var checkRegistered = isRegistered ?? ShellSyncRootRegistration.IsRegistered;
        var checkExists = directoryExists ?? Directory.Exists;
        foreach (var pending in pendingFormerRoots)
        {
            if (pending.FormerRoot.Length == 0) continue;
            var normalized = NormalizeFolderPath(pending.FormerRoot);
            if (stillConnected.Contains(normalized) || seen.Contains(normalized)) continue;
            if (!checkRegistered(normalized) && !checkExists(normalized)) continue;
            if (seen.Add(normalized))
                result.Add(pending with { FormerRoot = normalized });
        }
        return result;
    }

    /// <summary>Window handles that carry the OS shutdown block reason while transfers are unfinished.</summary>
    private IReadOnlyList<IntPtr> ShutdownTargetHandles()
    {
        var handles = new List<IntPtr>(2);
        var mainHwnd = new System.Windows.Interop.WindowInteropHelper(_window).Handle;
        if (mainHwnd != IntPtr.Zero) handles.Add(mainHwnd);
        if (NativeTransferProgress.Window is { } progressWindow)
        {
            var progressHwnd = new System.Windows.Interop.WindowInteropHelper(progressWindow).Handle;
            if (progressHwnd != IntPtr.Zero && progressHwnd != mainHwnd) handles.Add(progressHwnd);
        }
        return handles;
    }

    /// <summary>
    /// Windows is signing out, restarting or shutting down (Application.SessionEnding, sec-opus 4.4): what quitting does,
    /// within the few seconds Windows waits. Nothing new starts; the transfers and the bridges are stopped; the vaults
    /// that will be locked at the next start leave Explorer — only those whose bridge has stopped in time (has
    /// disconnected its folder: a placeholder removed while connected would be removed from Google Drive too); the
    /// others are left to the next start, which hides a locked vault's folder before anything else.
    /// </summary>
    private void EndSession()
    {
        if (Interlocked.CompareExchange(ref _lifecycleState, LifecycleExiting, LifecycleRunning) != LifecycleRunning) return;
        SafeCancel(_exitCts);
        UnregisterSignalWaits();
        _shutdownGuard.Release();
        _window.ReleaseTransferProtections();
        _clickWait.Stop();
        // First (Windows may end the process before the rest is done): no decrypted copy opened from the explorer stays.
        try { Explorer.OpenedFiles.CleanUp(); }
        catch { }
        Bridge[] bridges;
        lock (_bridges) bridges = _bridges.Values.ToArray();
        // Cancel transfers and wait for their background work/vault disposal without blocking on the UI dispatcher.
        _window.Queue.StopAllForSessionEnding(TimeSpan.FromSeconds(3));
        foreach (var running in bridges)
        {
            running.AdoptRetryIfMissing(ExtractFaultedRetryTeardown(running.Task));
            SafeCancel(running.Stop);
        }
        var stopped = new List<Bridge>();
        var until = Environment.TickCount64 + 5_000;
        foreach (var running in bridges)
        {
            var left = (int)Math.Max(0, until - Environment.TickCount64);
            try
            {
                if (running.GetOrStartRetryAsync() is { } retryTask)
                {
                    if (retryTask.Wait(left) && retryTask.IsCompletedSuccessfully)
                        stopped.Add(running);
                }
                else if (running.Task.Wait(left) && running.Task.IsCompletedSuccessfully)
                {
                    stopped.Add(running);
                }
            }
            catch (AggregateException) { }
        }
        PendingFormerRoot[] pendingFormerRoots;
        lock (_bridges) pendingFormerRoots = _pendingFormerRootCleanups.Values.ToArray();
        var leaving = CollectShutdownHideTargets(bridges, stopped, pendingFormerRoots, _providersGate, _providers);
        if (leaving.Count > 0)
        {
            var hiding = Task.Run(() => { foreach (var target in leaving) LockedExplorerFolder.HideWhileLocked(target.FormerRoot, target.DisplayName, target.VaultId); });
            if (!hiding.Wait(TimeSpan.FromSeconds(8))) Console.Error.WriteLine("Taking the locked vaults out of Explorer did not finish before Windows ended the session.");
        }
        Console.WriteLine($"The session ends: {stopped.Count} of {bridges.Length} bridge(s) stopped, {leaving.Count} vault(s) taken out of Explorer.");
    }

    /// <summary>
    /// Completes a Windows Restart Manager <c>ENDSESSION_CLOSEAPP</c> shutdown (e.g., Microsoft Store package update)
    /// by closing all WPF windows and exiting the process cleanly after <see cref="EndSession"/> tore down bridges.
    /// </summary>
    private void CloseAppForRestart()
    {
        _flyout.Close();
        _window.AllowClose = true;
        _window.CloseSetupWizardForExit();
        foreach (var explorer in _window.ExplorerWindows.ToArray())
        {
            try { explorer.Close(); } catch (InvalidOperationException) { }
        }
        _window.Close();
        _app.Shutdown();
    }

    /// <summary>
    /// Passes a request to the running CryptDrive; false when it is not running, or when the one running was started as
    /// administrator (its named objects cannot be opened from here, opus H-3: said in the log).
    /// </summary>
    public static bool Ask(string[] request)
    {
        try
        {
            if (!Mutex.TryOpenExisting(TrayMutexName, out var running)) return false;
            running.Dispose();
            WriteRequest(request);
            if (!EventWaitHandle.TryOpenExisting(RequestEventName, out var pending)) return false;
            using (pending) pending.Set();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"A {AppBrand.Name} started as administrator is running; it cannot be asked from here. Quit it and start {AppBrand.Name} normally.");
            return false;
        }
    }

    private static void SignalRunningAndWaitAck(string eventName, string? ackEventName = null)
    {
        EventWaitHandle? ack = null;
        try
        {
            if (EventWaitHandle.TryOpenExisting(ackEventName ?? ForegroundAckEventName, out ack))
                ack.WaitOne(0);
        }
        catch (UnauthorizedAccessException)
        {
            ack?.Dispose();
            ack = null;
        }
        try
        {
            UriProtocol.LetRunningComeForward();
            var signaled = false;
            try
            {
                if (EventWaitHandle.TryOpenExisting(eventName, out var pending))
                {
                    using (pending) signaled = pending.Set();
                }
            }
            catch (UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"The running {AppBrand.Name} cannot be asked from here.");
                return;
            }
            if (!signaled) return;
            UriProtocol.LetRunningComeForward();
            ack?.WaitOne(1500);
        }
        finally
        {
            ack?.Dispose();
        }
    }

    /// <param name="request">A request from the command line ("add-vault", "add-mirror", "upload" and paths, or "settings" and a vault folder).</param>
    public static int Run(TrayStartMode mode, Func<VaultProfile, bool, CancellationToken, Action<CloudFilesProvider?>, Task> bridge, string[]? request = null)
    {
        var result = 0;
        var thread = new Thread(() =>
        {
            Forms.Application.EnableVisualStyles();
            // The saved look ("全般" > "外観（テーマ）") from the start, so no window is first drawn in the other one.
            var app = new System.Windows.Application
            {
                ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown,
                ThemeMode = AppTheme.Start(AppSettings.Load().Theme)
            };
            // Windows' light or dark changed while CryptDrive follows it: the frames Windows draws follow too (WPF's theme
            // follows by itself; the windows build their pages again, see their own handlers).
            Microsoft.Win32.UserPreferenceChangedEventHandler windowsTheme = (_, _) => app.Dispatcher.BeginInvoke(() =>
            {
                if (AppTheme.Current == AppTheme.FollowWindows) AppTheme.RefreshFrames();
            });
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += windowsTheme;
            app.Exit += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= windowsTheme;
            // A UI error must not take down the Explorer bridges running in this process.
            app.DispatcherUnhandledException += (_, e) =>
            {
                // (its kind and where, never its message: an error met handling a vault's items may quote one's name)
                Console.Error.WriteLine($"An error in the windows: {AppLog.Describe(e.Exception)} {e.Exception.StackTrace}");
                e.Handled = true;
                Dialogs.Message(null, Loc.T("PlainDrive でエラーが発生しました"), e.Exception.Message);
            };
            // A CryptDrive started as administrator made these named objects: one started normally cannot open them
            // (UnauthorizedAccessException, opus H-3). Said plainly, instead of ending without a word.
            Mutex mutex;
            bool owner;
            try { mutex = new Mutex(true, TrayMutexName, out owner); }
            catch (UnauthorizedAccessException error)
            {
                Console.Error.WriteLine($"A {AppBrand.Name} started as administrator is running; this one ends.");
                Dialogs.Message(null, Loc.T("PlainDrive でエラーが発生しました"), error.Message);
                result = 1;
                return;
            }
            using var held = mutex;
            if (!owner)
            {
                // Already running: open what was asked for and leave.
                if (ActivationEventNameFor(request) is { } activateEvent)
                {
                    SignalRunningAndWaitAck(activateEvent);
                }
                else if (request is not null)
                {
                    WriteRequest(request);
                    SignalRunningAndWaitAck(RequestEventName);
                }
                else if (mode == TrayStartMode.Open)
                {
                    WriteRequest(["explore"]);
                    SignalRunningAndWaitAck(RequestEventName);
                }
                else if (mode == TrayStartMode.Window)
                {
                    WriteRequest(["settings"]);
                    SignalRunningAndWaitAck(RequestEventName);
                }
                return;
            }
            Mutex? devOwner = null;
            if (!MsixPackage.HasStoreIdentity && !AppUpdater.IsStoreBuild)
            {
                try { devOwner = new Mutex(true, DevOwnerMutexPrefix(IsSandboxMode) + Environment.ProcessId, out _); }
                catch (UnauthorizedAccessException) { }
            }
            using var heldDevOwner = devOwner;
            try
            {
                // The window thread's context from the start (neon C-03): WPF sets it only once app.Run() pumps, so the
                // work the tray starts while it is made (the Store's license, the daily update check, applying the
                // vaults) would otherwise go on on the thread pool after its first await, and touch the windows there.
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
                using var tray = new TrayApplication(app, mode, bridge, request);
                app.Run();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{AppLog.Describe(error)} {error.StackTrace}");
                // (CryptDrive's own headless message, as every other window; Windows' plain box only if even that cannot be drawn)
                try { Dialogs.Message(null, Loc.T("PlainDrive でエラーが発生しました"), error.Message); }
                catch (Exception drawing) when (drawing is InvalidOperationException or System.ComponentModel.Win32Exception or System.Windows.Markup.XamlParseException)
                {
                    Forms.MessageBox.Show(error.Message, AppBrand.Name, Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Error);
                }
                result = 1;
            }
            finally
            {
                if (heldDevOwner is not null)
                {
                    try { heldDevOwner.ReleaseMutex(); }
                    catch (ApplicationException) { }
                }
                try { held.ReleaseMutex(); }
                catch (ApplicationException) { }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    // NotifyIcon.Text is limited to 127 characters.
    private static string Truncate(string text) => text.Length > 127 ? text[..127] : text;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _lifecycleState, LifecycleDisposed) == LifecycleDisposed) return;
        SafeCancel(_exitCts);
        _exitCts.Dispose();
        UnregisterSignalWaits();
        _clickWait.Stop();
        _windowSource?.RemoveHook(_shutdownGuard.HandleWindowMessage);
        _shutdownGuard.Dispose();
        _window.ReleaseTransferProtections();
        Loc.Changed -= _languageChanged;
        DokanUsbDriveProvider.DriverAvailabilityChanged -= _driverAvailabilityChanged;
        DokanUsbDriveProvider.SaveFailedNotification -= _usbSaveFailed;
        StoreLicense.Changed -= _licenseChanged;
        StorePackageUpdater.ExternalUpdateBlocked -= _externalUpdateBlocked;
        CryptDrive.Google.GoogleAuth.Changed -= _googleChanged;
        CryptDrive.Google.GoogleAccounts.Changed -= _accountChanged;
        _showEvent.Dispose();
        _quitEvent.Dispose();
#if !STORE_BUILD
        _devQuitEvent?.Dispose();
#endif
        _requestEvent.Dispose();
        _activateEvent.Dispose();
        _activateAuthCompleteEvent.Dispose();
        _foregroundAckEvent.Dispose();
        ReleaseSandboxOAuthActive();
        Bridge[] bridges;
        lock (_bridges) bridges = _bridges.Values.ToArray();
        foreach (var running in bridges) { running.Stop.Cancel(); running.Stop.Dispose(); }
        _tray.Visible = false;
        _tray.Dispose();
        _idleIcon.Dispose();
        _busyIcon.Dispose();
    }
}

/// <summary>
/// A vault's bridge could not confirm that it stopped (post-audit P0-2a: its folder still connected to Windows, or a
/// worker of it not ended): it stays owned and is never replaced, and whoever waits for the bridges to settle (a
/// sign-out, a vault taken off the list) does not go on as if it had.
/// </summary>
public sealed class BridgeTeardownException : IOException
{
    public Func<Task>? RetryTeardown { get; }

    public BridgeTeardownException(string message, Exception? inner = null, Func<Task>? retryTeardown = null) : base(message, inner) =>
        RetryTeardown = retryTeardown;

    public BridgeTeardownException(IReadOnlyList<Exception> failures)
        : base("A vault's bridge could not confirm that it stopped.", failures.Count == 1 ? failures[0] : new AggregateException(failures)) { }
}
