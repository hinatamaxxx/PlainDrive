using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CryptDrive.Windows;

/// <summary>Result of querying the Microsoft Store for available package updates.</summary>
public sealed record StoreUpdateCheckResult(
    bool Available,
    int Count,
    string? Version = null,
    bool NotAvailable = false,
    bool Failed = false);

/// <summary>Outcome of <c>StoreContext.RequestDownloadAndInstallStorePackageUpdatesAsync</c>.</summary>
public enum StorePackageUpdateOutcome
{
    NoUpdates,
    Completed,
    Canceled,
    Error,
    NotAvailable
}

/// <summary>
/// Official Microsoft Store in-app package update coordinator (Store Policy 10.2.4):
/// <list type="bullet">
/// <item>Registers Win32 <c>RegisterApplicationRestart</c> with <c>"tray"</c> or <c>"gui"</c> (never secrets or tokens)
/// and <c>RESTART_NO_CRASH | RESTART_NO_HANG</c> (<c>3</c>) so Windows Restart Manager restarts PlainDrive after an update.</item>
/// <item>Subscribes to <c>Windows.ApplicationModel.PackageCatalog.OpenForCurrentPackage().PackageUpdating</c> to catch
/// external Store update attempts deferred with <c>0x80073D02</c> (<c>ERROR_PACKAGES_IN_USE</c>) in real time.</item>
/// <item>Queries and applies updates exclusively through <c>Windows.Services.Store.StoreContext</c>
/// (<c>GetAppAndOptionalStorePackageUpdatesAsync</c> / <c>RequestDownloadStorePackageUpdatesAsync</c> /
/// <c>RequestDownloadAndInstallStorePackageUpdatesAsync</c>).</item>
/// </list>
/// </summary>
public static class StorePackageUpdater
{
    /// <summary><c>RESTART_NO_CRASH (1) | RESTART_NO_HANG (2)</c>: restart only for Windows updates/reboots, never crashes/hangs.</summary>
    internal const uint RestartFlagsForUpdateOnly = 0x00000001u | 0x00000002u;

    private static readonly object Gate = new();
    private static long _stateTicket;
    private static long _appliedTicket;
    private static bool _hasPendingUpdate;
    private static string? _pendingVersion;
    private static int? _downloadProgressPercent;
    private static bool _applyingUpdate;
    private static bool _initialized;
    private static bool _startupBalloonShown;
    private static SynchronizationContext? _context;
    private static nint _packageCatalog;
    private static nint _packageUpdatingHandler;
    private static long _packageUpdatingToken;

    /// <summary>Delay before running the single silent startup Store update check (overridable in tests).</summary>
    internal static TimeSpan StartupCheckDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>For unit tests: overrides <see cref="CheckForUpdatesAsync"/>.</summary>
    internal static Func<CancellationToken, Task<StoreUpdateCheckResult>>? CheckUpdatesForTesting;

    /// <summary>For unit tests: overrides <see cref="DownloadUpdatesOnlyAsync"/>.</summary>
    internal static Func<nint, CancellationToken, Task<StorePackageUpdateOutcome>>? DownloadOnlyForTesting;

    /// <summary>For unit tests: overrides <see cref="DownloadAndInstallUpdatesAsync"/>.</summary>
    internal static Func<nint, string, CancellationToken, Task<StorePackageUpdateOutcome>>? ApplyUpdatesForTesting;

    /// <summary>For unit tests: intercepts <see cref="RegisterForUpdateRestart"/> calls instead of invoking kernel32.</summary>
    internal static Action<string, uint>? RegisterRestartForTesting;

    /// <summary>Whether a Microsoft Store package update is known to be waiting to install.</summary>
    public static bool HasPendingUpdate { get { lock (Gate) return _hasPendingUpdate; } }

    /// <summary>Target version reported by Windows if newer than <see cref="AppUpdater.CurrentVersion"/>, otherwise null.</summary>
    public static string? PendingVersion { get { lock (Gate) return _pendingVersion; } }

    /// <summary>Current whole-percent download progress (0..100) reported by the Store update operation, or null when idle/indeterminate.</summary>
    public static int? DownloadProgressPercent { get { lock (Gate) return _downloadProgressPercent; } }

    /// <summary>True while an intentional in-app Store package update restart is in progress.</summary>
    public static bool ApplyingUpdate { get { lock (Gate) return _applyingUpdate; } }

    /// <summary>Raised on the UI thread when <see cref="HasPendingUpdate"/> or <see cref="PendingVersion"/> changes.</summary>
    public static event Action? Changed;

    /// <summary>Raised on the UI thread when an external Store update fails with <c>0x80073D02</c> because PlainDrive is running.</summary>
    public static event Action<string?>? ExternalUpdateBlocked;

    /// <summary>
    /// Selects the Win32 Restart Manager command line (<c>"gui"</c> or <c>"tray"</c>).
    /// Opens the PlainDrive window after restart whenever the main window or an Explorer window was visible;
    /// pure background sessions restart silently into the tray and reconnect drives automatically.
    /// Never contains tokens, paths, or user metadata.
    /// </summary>
    internal static string ResolveRestartCommandLine(bool mainWindowVisible, int openExplorerCount) =>
        mainWindowVisible || openExplorerCount > 0 ? "gui" : "tray";

    /// <summary>Strict allow-list ensuring only <c>"gui"</c> or <c>"tray"</c> can ever reach <c>RegisterApplicationRestart</c>.</summary>
    internal static string NormalizeRestartCommandLine(string? commandLine) =>
        string.Equals(commandLine, "gui", StringComparison.Ordinal) ? "gui" : "tray";

    /// <summary>Registers PlainDrive with Windows Restart Manager for update-only automatic restart.</summary>
    public static void RegisterForUpdateRestart(string commandLine)
    {
        var safeArgs = NormalizeRestartCommandLine(commandLine);
        if (RegisterRestartForTesting is { } sink)
        {
            sink(safeArgs, RestartFlagsForUpdateOnly);
            return;
        }
        try
        {
            var hr = RegisterApplicationRestart(safeArgs, RestartFlagsForUpdateOnly);
            if (hr < 0) Console.Error.WriteLine($"RegisterApplicationRestart failed (0x{hr:X8}).");
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
        {
            Console.Error.WriteLine($"RegisterApplicationRestart unavailable: {AppLog.Describe(error)}");
        }
    }

    /// <summary>
    /// Initializes Store update support on Store packages: registers <c>RegisterApplicationRestart("tray", 3)</c>
    /// and subscribes to <c>PackageCatalog.OpenForCurrentPackage().PackageUpdating</c> for <c>0x80073D02</c> events.
    /// Must be called once on the UI thread after its <see cref="SynchronizationContext"/> is set.
    /// </summary>
    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            _context = SynchronizationContext.Current;
        }
        if (!MsixPackage.IsStorePackage) return;
        RegisterForUpdateRestart("tray");
        if (!StoreLicense.FromStore || MsixPackage.CurrentFullName() is null) return;
        _ = Task.Run(() =>
        {
            try
            {
                using var com = new WinRt.ComScope();
                var statics = WinRt.Factory(Abi.PackageCatalogClass, Abi.PackageCatalogStatics);
                nint catalog = 0;
                try
                {
                    catalog = WinRt.CallForPointer(statics, Abi.PackageCatalogStaticsOpenForCurrentPackage, "PackageCatalog.OpenForCurrentPackage");
                }
                finally
                {
                    WinRt.Release(statics);
                }
                if (catalog == 0) return;
                var handler = WinRtEventHandler.Create(Abi.PackageUpdatingHandler, (_, args) => HandlePackageUpdatingArgs(args));
                try
                {
                    var token = WinRt.AddHandler(catalog, Abi.PackageCatalogPackageUpdatingAdd, handler, "PackageCatalog.PackageUpdating");
                    lock (Gate)
                    {
                        _packageCatalog = catalog;
                        _packageUpdatingHandler = handler;
                        _packageUpdatingToken = token;
                    }
                }
                catch
                {
                    WinRt.Release(handler);
                    WinRt.Release(catalog);
                    throw;
                }
            }
            catch (Exception error) when (error is COMException or InvalidCastException or TimeoutException)
            {
                Console.Error.WriteLine($"Could not subscribe to PackageCatalog.PackageUpdating: {AppLog.Describe(error)}");
            }
        });
    }

    /// <summary>
    /// Runs one silent, non-blocking Store update check after <see cref="StartupCheckDelay"/> on Store packages.
    /// Offline, unavailable, or up-to-date results produce zero UI noise; when an update is available,
    /// <see cref="HasPendingUpdate"/> becomes true and <paramref name="onUpdateAvailable"/> runs at most once per session.
    /// </summary>
    internal static async Task RunSilentStartupCheckAsync(Action<string?> onUpdateAvailable, CancellationToken stop)
    {
        if (!MsixPackage.IsStorePackage) return;
        try
        {
            var delay = StartupCheckDelay;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        if (stop.IsCancellationRequested || HasPendingUpdate) return;

        StoreUpdateCheckResult result;
        try
        {
            result = await CheckForUpdatesAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        if (stop.IsCancellationRequested || !result.Available) return;
        if (TryMarkStartupBalloonShown())
            onUpdateAvailable(result.Version);
    }

    private static bool TryMarkStartupBalloonShown()
    {
        lock (Gate)
        {
            if (_startupBalloonShown) return false;
            _startupBalloonShown = true;
            return true;
        }
    }

    /// <summary>Queries <c>StoreContext.GetAppAndOptionalStorePackageUpdatesAsync()</c> off the UI thread (15s timeout).</summary>
    public static async Task<StoreUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var ticket = Interlocked.Increment(ref _stateTicket);
        if (CheckUpdatesForTesting is { } custom)
        {
            var customResult = await custom(cancellationToken);
            if (!customResult.NotAvailable && !customResult.Failed)
                SetPendingState(customResult.Available, customResult.Version, ticket);
            return customResult;
        }
        if (!StoreLicense.FromStore || !MsixPackage.IsStorePackage || MsixPackage.CurrentFullName() is null)
            return new StoreUpdateCheckResult(false, 0, NotAvailable: true);

        try
        {
            var (count, version) = await Task.Run(() => QueryAvailableUpdates(cancellationToken), cancellationToken);
            SetPendingState(count > 0, version, ticket);
            return new StoreUpdateCheckResult(count > 0, count, version);
        }
        catch (OperationCanceledException error) when (Cancellation.IsRequested(error, cancellationToken))
        {
            throw;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Store package update check failed: {AppLog.Describe(error)}");
            return new StoreUpdateCheckResult(false, 0, Failed: true);
        }
    }

    /// <summary>
    /// Phase 1 (download-only): downloads and stages available Microsoft Store package updates via
    /// <c>StoreContext.RequestDownloadStorePackageUpdatesAsync</c> while PlainDrive remains open and protected,
    /// without setting <see cref="ApplyingUpdate"/> or triggering Restart Manager termination.
    /// </summary>
    public static async Task<StorePackageUpdateOutcome> DownloadUpdatesOnlyAsync(
        nint ownerHwnd = 0,
        CancellationToken cancellationToken = default)
    {
        if (DownloadOnlyForTesting is { } customDownload)
        {
            var outcome = await customDownload(ownerHwnd, cancellationToken);
            if (outcome == StorePackageUpdateOutcome.NoUpdates)
                SetPendingState(false, null, ticket: null);
            return outcome;
        }
        if (ApplyUpdatesForTesting is not null)
            return StorePackageUpdateOutcome.Completed;

        if (!StoreLicense.FromStore || !MsixPackage.IsStorePackage || MsixPackage.CurrentFullName() is null)
            return StorePackageUpdateOutcome.NotAvailable;

        nint updates = 0;
        nint iterable = 0;
        nint context3 = 0;
        try
        {
            (updates, iterable) = await FetchUpdateIterableAsync(cancellationToken);
            if (iterable == 0)
            {
                SetPendingState(false, null, ticket: null);
                return StorePackageUpdateOutcome.NoUpdates;
            }

            var context = await Task.Run(StoreLicense.StoreContextInstance, cancellationToken);
            var context3Iid = Abi.StoreContext3Interface;
            if (Marshal.QueryInterface(context, in context3Iid, out context3) >= 0 && context3 != 0
                && WinRt.CallForBoolean(context3, Abi.Context3CanSilentlyDownloadStorePackageUpdates, "StoreContext3.CanSilentlyDownloadStorePackageUpdates"))
            {
                var silentDownloadOp = WinRt.CallForPointer(
                    context3,
                    Abi.Context3TrySilentDownloadStorePackageUpdatesAsync,
                    iterable,
                    "StoreContext3.TrySilentDownloadStorePackageUpdatesAsync");

                return await WaitForUpdateOutcomeAsync(
                    silentDownloadOp,
                    "StoreContext3.TrySilentDownloadStorePackageUpdatesAsync",
                    cancellationToken);
            }

            // Silent download is unavailable on this device/account: skip the separate download prompt
            // so DownloadAndInstallUpdatesAsync shows at most a single Store confirmation dialog.
            return StorePackageUpdateOutcome.Completed;
        }
        catch (OperationCanceledException error) when (Cancellation.IsRequested(error, cancellationToken))
        {
            throw;
        }
        catch (OperationCanceledException error) when (!Cancellation.IsRequested(error, cancellationToken))
        {
            return StorePackageUpdateOutcome.Canceled;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or TimeoutException)
        {
            Console.Error.WriteLine($"Store package update download failed: {AppLog.Describe(error)}");
            return StorePackageUpdateOutcome.Error;
        }
        finally
        {
            SetDownloadProgress(null);
            WinRt.Release(context3);
            WinRt.Release(iterable);
            WinRt.Release(updates);
        }
    }

    /// <summary>
    /// Fetches fresh Store package updates, registers <paramref name="restartCommandLine"/> (<c>"gui"</c> or <c>"tray"</c>),
    /// attaches <paramref name="ownerHwnd"/> on the STA UI thread, and invokes
    /// <c>StoreContext.RequestDownloadAndInstallStorePackageUpdatesAsync</c>.
    /// Any non-<see cref="StorePackageUpdateOutcome.Completed"/> exit restores <c>RegisterApplicationRestart("tray")</c>.
    /// </summary>
    public static async Task<StorePackageUpdateOutcome> DownloadAndInstallUpdatesAsync(
        nint ownerHwnd,
        string restartCommandLine,
        CancellationToken cancellationToken = default)
    {
        var safeRestartArgs = NormalizeRestartCommandLine(restartCommandLine);
        if (ApplyUpdatesForTesting is { } custom)
        {
            RegisterForUpdateRestart(safeRestartArgs);
            SetApplyingUpdate(true);
            var completed = false;
            try
            {
                var outcome = await custom(ownerHwnd, safeRestartArgs, cancellationToken);
                if (outcome == StorePackageUpdateOutcome.Completed)
                {
                    completed = true;
                    SetPendingState(false, null, ticket: null);
                }
                else if (outcome == StorePackageUpdateOutcome.NoUpdates)
                {
                    SetPendingState(false, null, ticket: null);
                }
                return outcome;
            }
            finally
            {
                SetApplyingUpdate(false);
                if (!completed)
                    RegisterForUpdateRestart("tray");
            }
        }

        if (!StoreLicense.FromStore || !MsixPackage.IsStorePackage || MsixPackage.CurrentFullName() is null)
            return StorePackageUpdateOutcome.NotAvailable;

        nint updates = 0;
        nint iterable = 0;
        nint context3 = 0;
        var completedInstall = false;
        try
        {
            (updates, iterable) = await FetchUpdateIterableAsync(cancellationToken);
            if (iterable == 0)
            {
                SetPendingState(false, null, ticket: null);
                return StorePackageUpdateOutcome.NoUpdates;
            }

            var context = await Task.Run(StoreLicense.StoreContextInstance, cancellationToken);
            var canSilent = false;
            var context3Iid = Abi.StoreContext3Interface;
            if (Marshal.QueryInterface(context, in context3Iid, out context3) >= 0 && context3 != 0)
                canSilent = WinRt.CallForBoolean(context3, Abi.Context3CanSilentlyDownloadStorePackageUpdates, "StoreContext3.CanSilentlyDownloadStorePackageUpdates");

            if (!canSilent && !StoreLicense.InitializeWithWindow(context, ownerHwnd))
                return StorePackageUpdateOutcome.NotAvailable;

            RegisterForUpdateRestart(safeRestartArgs);

            SetApplyingUpdate(true);
            nint installOp;
            string opName;
            if (canSilent)
            {
                opName = "StoreContext3.TrySilentDownloadAndInstallStorePackageUpdatesAsync";
                installOp = WinRt.CallForPointer(
                    context3,
                    Abi.Context3TrySilentDownloadAndInstallStorePackageUpdatesAsync,
                    iterable,
                    opName);
            }
            else
            {
                opName = "StoreContext.RequestDownloadAndInstallStorePackageUpdatesAsync";
                installOp = WinRt.CallForPointer(
                    context,
                    Abi.ContextRequestDownloadAndInstallStorePackageUpdatesAsync,
                    iterable,
                    opName);
            }

            var mapped = await WaitForUpdateOutcomeAsync(
                installOp,
                opName,
                cancellationToken);
            if (mapped == StorePackageUpdateOutcome.Completed)
            {
                completedInstall = true;
                SetPendingState(false, null, ticket: null);
            }
            return mapped;
        }
        catch (OperationCanceledException error) when (Cancellation.IsRequested(error, cancellationToken))
        {
            throw;
        }
        catch (OperationCanceledException error) when (!Cancellation.IsRequested(error, cancellationToken))
        {
            return StorePackageUpdateOutcome.Canceled;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or TimeoutException)
        {
            Console.Error.WriteLine($"Store package update install failed: {AppLog.Describe(error)}");
            return StorePackageUpdateOutcome.Error;
        }
        finally
        {
            SetApplyingUpdate(false);
            SetDownloadProgress(null);
            if (!completedInstall)
                RegisterForUpdateRestart("tray");
            WinRt.Release(context3);
            WinRt.Release(iterable);
            WinRt.Release(updates);
        }
    }

    private static async Task<(nint Updates, nint Iterable)> FetchUpdateIterableAsync(CancellationToken cancellationToken)
    {
        var updates = await Task.Run(() =>
        {
            using var com = new WinRt.ComScope();
            var context = StoreLicense.StoreContextInstance();
            var op = WinRt.CallForPointer(context, Abi.ContextGetAppAndOptionalStorePackageUpdatesAsync, "StoreContext.GetAppAndOptionalStorePackageUpdatesAsync");
            return WinRt.WaitForPointer(op, TimeSpan.FromSeconds(15), cancellationToken, "StoreContext.GetAppAndOptionalStorePackageUpdatesAsync");
        }, cancellationToken);

        if (updates == 0) return (0, 0);
        try
        {
            var count = WinRt.CallForInt32(updates, Abi.VectorViewSize, "IVectorView<StorePackageUpdate>.Size");
            if (count <= 0)
            {
                WinRt.Release(updates);
                return (0, 0);
            }
            var iterableIid = Abi.StorePackageUpdateIterable;
            WinRt.Check(Marshal.QueryInterface(updates, in iterableIid, out var iterable), "IVectorView<StorePackageUpdate> (IIterable)");
            return (updates, iterable);
        }
        catch
        {
            WinRt.Release(updates);
            throw;
        }
    }

    private static async Task<StorePackageUpdateOutcome> WaitForUpdateOutcomeAsync(
        nint operation,
        string name,
        CancellationToken cancellationToken)
    {
        var progressHandler = CreateProgressHandler(status => SetDownloadProgress(ProgressPercentFromStatus(status)));
        try
        {
            // Always pass CancellationToken.None to Task.Run so WaitForPointerWithProgress always owns & releases operation.
            var state = await Task.Run(() =>
            {
                var result = WinRt.WaitForPointerWithProgress(
                    operation,
                    TimeSpan.FromHours(1),
                    cancellationToken,
                    name,
                    progressHandler);
                try
                {
                    if (result == 0) return 5; // OtherError
                    return WinRt.CallForInt32(result, Abi.StorePackageUpdateResultOverallState, "StorePackageUpdateResult.OverallState");
                }
                finally
                {
                    WinRt.Release(result);
                }
            }, CancellationToken.None);
            return MapUpdateState(state);
        }
        finally
        {
            WinRt.Release(progressHandler);
            SetDownloadProgress(null);
        }
    }

    internal static int? ProgressPercentFromStatus(StorePackageUpdateStatusAbi status)
    {
        if (double.IsFinite(status.TotalDownloadProgress) && status.TotalDownloadProgress >= 0.0)
        {
            if (status.TotalDownloadProgress > 0.0)
                return Math.Clamp((int)Math.Round(status.TotalDownloadProgress * 100.0), 0, 100);
            if (status.PackageDownloadSizeInBytes > 0 && status.PackageBytesDownloaded > 0)
                return Math.Clamp((int)Math.Round(status.PackageBytesDownloaded * 100.0 / status.PackageDownloadSizeInBytes), 0, 100);
            return 0;
        }
        return null;
    }

    internal static void SetDownloadProgress(int? percent)
    {
        var clamped = percent is { } value ? Math.Clamp(value, 0, 100) : (int?)null;
        bool changed;
        SynchronizationContext? context;
        lock (Gate)
        {
            changed = _downloadProgressPercent != clamped;
            _downloadProgressPercent = clamped;
            context = _context;
        }
        if (changed) Raise(context, () => Changed?.Invoke());
    }

    internal static nint CreateProgressHandler(Action<StorePackageUpdateStatusAbi> onProgress) =>
        WinRtStoreUpdateProgressHandler.Create(Abi.StorePackageUpdateProgressHandler, onProgress);

    internal static StorePackageUpdateOutcome MapUpdateState(int overallState) => overallState switch
    {
        3 => StorePackageUpdateOutcome.Completed, // StorePackageUpdateState_Completed
        4 => StorePackageUpdateOutcome.Canceled,  // StorePackageUpdateState_Canceled
        _ => StorePackageUpdateOutcome.Error
    };

    private static (int Count, string? Version) QueryAvailableUpdates(CancellationToken cancellationToken)
    {
        using var com = new WinRt.ComScope();
        var context = StoreLicense.StoreContextInstance();
        var op = WinRt.CallForPointer(context, Abi.ContextGetAppAndOptionalStorePackageUpdatesAsync, "StoreContext.GetAppAndOptionalStorePackageUpdatesAsync");
        var updates = WinRt.WaitForPointer(op, TimeSpan.FromSeconds(15), cancellationToken, "StoreContext.GetAppAndOptionalStorePackageUpdatesAsync");
        try
        {
            if (updates == 0) return (0, null);
            var size = WinRt.CallForInt32(updates, Abi.VectorViewSize, "IVectorView<StorePackageUpdate>.Size");
            if (size <= 0) return (0, null);
            var version = ReadNewerUpdateVersion(updates);
            return (size, version);
        }
        finally
        {
            WinRt.Release(updates);
        }
    }

    internal static string? ReadNewerUpdateVersion(nint updatesVectorView)
    {
        nint update = 0, package = 0;
        try
        {
            update = WinRt.CallForPointerAt(updatesVectorView, Abi.VectorViewGetAt, 0, "IVectorView<StorePackageUpdate>.GetAt");
            if (update == 0) return null;
            package = WinRt.CallForPointer(update, Abi.StorePackageUpdatePackage, "StorePackageUpdate.Package");
            var candidate = TryReadPackageVersion(package);
            return IsNewerVersion(candidate, AppUpdater.CurrentVersion) ? candidate : null;
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            WinRt.Release(package);
            WinRt.Release(update);
        }
    }

    internal static void HandlePackageUpdatingArgs(nint args)
    {
        if (args == 0) return;
        try
        {
            if (!WinRt.CallForBoolean(args, Abi.PackageUpdatingArgsIsComplete, "PackageUpdatingEventArgs.IsComplete"))
                return;
            var errorCode = WinRt.CallForInt32(args, Abi.PackageUpdatingArgsErrorCode, "PackageUpdatingEventArgs.ErrorCode");
            if (errorCode != Abi.ErrorPackagesInUse)
                return;

            string? targetVersion = null;
            nint targetPackage = 0;
            try
            {
                targetPackage = WinRt.CallForPointer(args, Abi.PackageUpdatingArgsTargetPackage, "PackageUpdatingEventArgs.TargetPackage");
                var candidate = TryReadPackageVersion(targetPackage);
                if (IsNewerVersion(candidate, AppUpdater.CurrentVersion))
                    targetVersion = candidate;
            }
            catch (Exception error) when (error is COMException or InvalidCastException)
            {
                // TargetPackage can be unavailable on failed PackageUpdating events; still mark update pending.
            }
            finally
            {
                WinRt.Release(targetPackage);
            }

            OnExternalUpdateBlocked(targetVersion);
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            Console.Error.WriteLine($"PackageUpdating inspection failed: {AppLog.Describe(error)}");
        }
    }

    internal static string? TryReadPackageVersion(nint package)
    {
        if (package == 0) return null;
        nint packageId = 0;
        try
        {
            packageId = WinRt.CallForPointer(package, Abi.PackageId, "Package.Id");
            if (packageId == 0) return null;
            var packed = WinRt.CallForUInt64(packageId, Abi.PackageIdVersion, "PackageId.Version");
            return FormatPackageVersion(packed);
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            WinRt.Release(packageId);
        }
    }

    internal static string? FormatPackageVersion(ulong packed)
    {
        var major = (ushort)(packed & 0xFFFF);
        var minor = (ushort)((packed >> 16) & 0xFFFF);
        var build = (ushort)((packed >> 32) & 0xFFFF);
        if (major == 0 && minor == 0 && build == 0) return null;
        return $"{major}.{minor}.{build}";
    }

    internal static bool IsNewerVersion(string? candidate, string current)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        return Version.TryParse(candidate, out var target)
            && Version.TryParse(current, out var now)
            && target > now;
    }

    /// <summary>For unit tests: simulates Windows firing <c>PackageCatalog.PackageUpdating</c> with <c>0x80073D02</c>.</summary>
    internal static void SimulateExternalUpdateBlockedForTesting(string? targetVersion = null)
    {
        var normalized = IsNewerVersion(targetVersion, AppUpdater.CurrentVersion) ? targetVersion : null;
        OnExternalUpdateBlocked(normalized);
    }

    internal static void ResetForTesting()
    {
        lock (Gate)
        {
            _appliedTicket = Interlocked.Increment(ref _stateTicket);
            _hasPendingUpdate = false;
            _pendingVersion = null;
            _downloadProgressPercent = null;
            _applyingUpdate = false;
            _initialized = false;
            _startupBalloonShown = false;
            _context = null;
        }
        StartupCheckDelay = TimeSpan.FromSeconds(5);
        CheckUpdatesForTesting = null;
        DownloadOnlyForTesting = null;
        ApplyUpdatesForTesting = null;
        RegisterRestartForTesting = null;
    }

    private static void SetApplyingUpdate(bool value)
    {
        lock (Gate) _applyingUpdate = value;
    }

    private static void SetPendingState(bool hasPending, string? version, long? ticket)
    {
        bool changed;
        SynchronizationContext? context;
        lock (Gate)
        {
            var effectiveTicket = ticket ?? Interlocked.Increment(ref _stateTicket);
            if (effectiveTicket < _appliedTicket) return;
            _appliedTicket = effectiveTicket;
            var nextVersion = hasPending ? (string.IsNullOrWhiteSpace(version) ? _pendingVersion : version) : null;
            changed = _hasPendingUpdate != hasPending || !string.Equals(_pendingVersion, nextVersion, StringComparison.Ordinal);
            _hasPendingUpdate = hasPending;
            _pendingVersion = nextVersion;
            context = _context;
        }
        if (changed) Raise(context, () => Changed?.Invoke());
    }

    private static void OnExternalUpdateBlocked(string? targetVersion)
    {
        SynchronizationContext? context;
        string? versionToNotify;
        lock (Gate)
        {
            if (_applyingUpdate) return;
            _appliedTicket = Interlocked.Increment(ref _stateTicket);
            _hasPendingUpdate = true;
            _startupBalloonShown = true;
            if (!string.IsNullOrWhiteSpace(targetVersion))
                _pendingVersion = targetVersion;
            versionToNotify = _pendingVersion;
            context = _context;
        }
        Console.WriteLine($"Store package update deferred (0x80073D02){(versionToNotify is not null ? $" ({versionToNotify})" : "")}.");
        Raise(context, () =>
        {
            Changed?.Invoke();
            ExternalUpdateBlocked?.Invoke(versionToNotify);
        });
    }

    private static void Raise(SynchronizationContext? context, Action action)
    {
        if (context is not null) context.Post(_ => action(), null);
        else action();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterApplicationRestart([MarshalAs(UnmanagedType.LPWStr)] string? pwzCommandline, uint dwFlags);

    /// <summary>
    /// Windows Runtime ABI IIDs and vtable slots verified directly against Windows SDK 10.0.26100.0
    /// <c>windows.services.store.h</c> and <c>windows.applicationmodel.h</c>.
    /// </summary>
    internal static class Abi
    {
        /// <summary><c>ERROR_PACKAGES_IN_USE</c>: fired when an external Store update cannot replace a running app.</summary>
        public const int ErrorPackagesInUse = unchecked((int)0x80073D02);

        // IStoreContext {ac98b6be-f4fd-4912-babd-5035e5e8bcab}:
        // +15 RequestPurchaseAsync, +16 RequestPurchaseWithPurchasePropertiesAsync,
        // +17 GetAppAndOptionalStorePackageUpdatesAsync, +18 RequestDownloadStorePackageUpdatesAsync,
        // +19 RequestDownloadAndInstallStorePackageUpdatesAsync.
        public static readonly Guid StoreContextInterface = new("ac98b6be-f4fd-4912-babd-5035e5e8bcab");
        public const int ContextGetAppAndOptionalStorePackageUpdatesAsync = WinRt.FirstMethod + 17;
        public const int ContextRequestDownloadStorePackageUpdatesAsync = WinRt.FirstMethod + 18;
        public const int ContextRequestDownloadAndInstallStorePackageUpdatesAsync = WinRt.FirstMethod + 19;

        // IStoreContext3 {e26226ca-1a01-4730-85a6-ecc896e4ae38}:
        // +0 get_CanSilentlyDownloadStorePackageUpdates, +1 TrySilentDownloadStorePackageUpdatesAsync,
        // +2 TrySilentDownloadAndInstallStorePackageUpdatesAsync.
        public static readonly Guid StoreContext3Interface = new("e26226ca-1a01-4730-85a6-ecc896e4ae38");
        public const int Context3CanSilentlyDownloadStorePackageUpdates = WinRt.FirstMethod;
        public const int Context3TrySilentDownloadStorePackageUpdatesAsync = WinRt.FirstMethod + 1;
        public const int Context3TrySilentDownloadAndInstallStorePackageUpdatesAsync = WinRt.FirstMethod + 2;

        // IAsyncOperationProgressHandler<StorePackageUpdateResult*, StorePackageUpdateStatus>
        // {961260f1-7352-5edf-9666-1f9a0a8ee477}: slot 3 Invoke(asyncInfo, StorePackageUpdateStatus).
        public static readonly Guid StorePackageUpdateProgressHandler = new("961260f1-7352-5edf-9666-1f9a0a8ee477");
        public const int AsyncOperationWithProgressPutProgress = WinRt.AsyncOperationWithProgressPutProgress;

        // IVectorView<StorePackageUpdate> {971c3ea6-4388-5a38-ae13-4929b6d6d780}:
        // +0 GetAt(uint index, IStorePackageUpdate**), +1 get_Size(uint*).
        public static readonly Guid StorePackageUpdateVectorView = new("971c3ea6-4388-5a38-ae13-4929b6d6d780");
        public const int VectorViewGetAt = WinRt.FirstMethod;
        public const int VectorViewSize = WinRt.FirstMethod + 1;

        // IIterable<StorePackageUpdate> {6b076c51-849e-5ec5-aed5-9b0585591902}.
        public static readonly Guid StorePackageUpdateIterable = new("6b076c51-849e-5ec5-aed5-9b0585591902");

        // IStorePackageUpdate {140fa150-3cbf-4a35-b91f-48271c31b072}: +0 get_Package, +1 get_Mandatory.
        public static readonly Guid StorePackageUpdateInterface = new("140fa150-3cbf-4a35-b91f-48271c31b072");
        public const int StorePackageUpdatePackage = WinRt.FirstMethod;
        public const int StorePackageUpdateMandatory = WinRt.FirstMethod + 1;

        // IStorePackageUpdateResult {e79142ed-61f9-4893-b4fe-cf191603af7b}: +0 get_OverallState, +1 get_StorePackageUpdateStatuses.
        public static readonly Guid StorePackageUpdateResultInterface = new("e79142ed-61f9-4893-b4fe-cf191603af7b");
        public const int StorePackageUpdateResultOverallState = WinRt.FirstMethod;

        // IAsyncOperationWithProgress<StorePackageUpdateResult*, StorePackageUpdateStatus>: GetResults is slot 10 (FirstMethod + 4).
        public const int AsyncOperationWithProgressGetResults = WinRt.AsyncOperationWithProgressGetResults;

        // Windows.ApplicationModel.PackageCatalog
        public const string PackageCatalogClass = "Windows.ApplicationModel.PackageCatalog";
        // IPackageCatalogStatics {a18c9696-e65b-4634-ba21-5e63eb7244a7}: +0 OpenForCurrentPackage, +1 OpenForCurrentUser.
        public static readonly Guid PackageCatalogStatics = new("a18c9696-e65b-4634-ba21-5e63eb7244a7");
        public const int PackageCatalogStaticsOpenForCurrentPackage = WinRt.FirstMethod;

        // IPackageCatalog {230a3751-9de3-4445-be74-91fb325abefe}:
        // +0/+1 PackageStaging, +2/+3 PackageInstalling, +4/+5 PackageUpdating, +6/+7 PackageUninstalling, +8/+9 PackageStatusChanged.
        public static readonly Guid PackageCatalogInterface = new("230a3751-9de3-4445-be74-91fb325abefe");
        public const int PackageCatalogPackageUpdatingAdd = WinRt.FirstMethod + 4;
        public const int PackageCatalogPackageUpdatingRemove = WinRt.FirstMethod + 5;

        // TypedEventHandler<PackageCatalog, PackageUpdatingEventArgs> {c23e15f6-c618-522a-82ab-4fab36665ce5}.
        public static readonly Guid PackageUpdatingHandler = new("c23e15f6-c618-522a-82ab-4fab36665ce5");

        // IPackageUpdatingEventArgs {cd7b4228-fd74-443e-b114-23e677b0e86f}:
        // +0 get_ActivityId, +1 get_SourcePackage, +2 get_TargetPackage, +3 get_Progress, +4 get_IsComplete, +5 get_ErrorCode.
        public static readonly Guid PackageUpdatingEventArgsInterface = new("cd7b4228-fd74-443e-b114-23e677b0e86f");
        public const int PackageUpdatingArgsTargetPackage = WinRt.FirstMethod + 2;
        public const int PackageUpdatingArgsIsComplete = WinRt.FirstMethod + 4;
        public const int PackageUpdatingArgsErrorCode = WinRt.FirstMethod + 5;

        // IPackage {163c792f-bd75-413c-bf23-b1fe7b95d825}: +0 get_Id.
        public static readonly Guid PackageInterface = new("163c792f-bd75-413c-bf23-b1fe7b95d825");
        public const int PackageId = WinRt.FirstMethod;

        // IPackageId {1adb665e-37c7-4790-9980-dd7ae74e8bb2}: +0 get_Name, +1 get_Version(PackageVersion*).
        public static readonly Guid PackageIdInterface = new("1adb665e-37c7-4790-9980-dd7ae74e8bb2");
        public const int PackageIdVersion = WinRt.FirstMethod + 1;
    }

    /// <summary>C ABI layout of <c>Windows.Services.Store.StorePackageUpdateStatus</c> (48 bytes on x64).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct StorePackageUpdateStatusAbi
    {
        public nint PackageFamilyName;
        public ulong PackageDownloadSizeInBytes;
        public ulong PackageBytesDownloaded;
        public double PackageDownloadProgress;
        public double TotalDownloadProgress;
        public int PackageUpdateState;
    }

    /// <summary>
    /// Hand-built agile COM handler for <c>IAsyncOperationProgressHandler&lt;StorePackageUpdateResult*, StorePackageUpdateStatus&gt;</c>.
    /// </summary>
    private static unsafe class WinRtStoreUpdateProgressHandler
    {
        private struct Instance
        {
            public void** Table;
            public int References;
            public nint Action;
            public Guid DelegateId;
        }

        private static readonly void** Table = CreateTable();

        private static void** CreateTable()
        {
            var table = (void**)NativeMemory.Alloc(4, (nuint)sizeof(void*));
            table[0] = (delegate* unmanaged[Stdcall]<Instance*, Guid*, nint*, int>)&QueryInterface;
            table[1] = (delegate* unmanaged[Stdcall]<Instance*, uint>)&AddRef;
            table[2] = (delegate* unmanaged[Stdcall]<Instance*, uint>)&Release;
            table[3] = (delegate* unmanaged[Stdcall]<Instance*, nint, StorePackageUpdateStatusAbi, int>)&Invoke;
            return table;
        }

        public static nint Create(Guid delegateId, Action<StorePackageUpdateStatusAbi> action)
        {
            var instance = (Instance*)NativeMemory.Alloc((nuint)sizeof(Instance));
            instance->Table = Table;
            instance->References = 1;
            instance->Action = GCHandle.ToIntPtr(GCHandle.Alloc(action));
            instance->DelegateId = delegateId;
            return (nint)instance;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(Instance* self, Guid* iid, nint* result)
        {
            if (*iid == WinRt.IUnknown || *iid == WinRt.IAgileObject || *iid == self->DelegateId)
            {
                Interlocked.Increment(ref self->References);
                *result = (nint)self;
                return 0;
            }
            *result = 0;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(Instance* self) => (uint)Interlocked.Increment(ref self->References);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Release(Instance* self)
        {
            var left = Interlocked.Decrement(ref self->References);
            if (left == 0)
            {
                GCHandle.FromIntPtr(self->Action).Free();
                NativeMemory.Free(self);
            }
            return (uint)left;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Invoke(Instance* self, nint asyncInfo, StorePackageUpdateStatusAbi status)
        {
            try { ((Action<StorePackageUpdateStatusAbi>)GCHandle.FromIntPtr(self->Action).Target!)(status); }
            catch (Exception error) { Console.Error.WriteLine($"Store update progress handler failed: {AppLog.Describe(error)}"); }
            return 0;
        }
    }
}
