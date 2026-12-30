using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using CryptDrive.Upload;
using CryptDrive.Vault;
using DokanNet;
using DokanNet.Logging;
using Microsoft.Win32;
using Vanara.PInvoke;
using DokanFileAccess = DokanNet.FileAccess;

namespace CryptDrive.Windows;

/// <summary>
/// Zero-local-disk virtual USB drive over <see cref="IVaultBackend"/> using Dokan v2.
/// Mounts strictly as a drive letter (<c>D:\</c>–<c>Z:\</c>) and streams reads and writes through RAM and
/// <see cref="Pipe"/> without writing any file data to the local disk.
/// </summary>
public sealed class DokanUsbDriveProvider : IDisposable
{
    private const string ExplorerDrivesRegistryPath = @"Software\Classes\Applications\Explorer.exe\Drives";
    private const string ManagedMarkerValueName = AppBrand.DriveIconMarker;
    internal const string OfficialReleasesUrl = "https://github.com/dokan-dev/dokany/releases";
    internal const uint SHCNE_DRIVEADD = 0x00000100;
    internal const uint SHCNE_DRIVEREMOVED = 0x00000080;
    private const uint SHCNE_UPDATEDIR = 0x00001000;
    internal const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_PATHW = 0x0005;

    private static int _dokanResolverRegistered;

    static DokanUsbDriveProvider() => EnsureDokanDllImportResolverRegistered();

    private static void EnsureDokanDllImportResolverRegistered()
    {
        if (Interlocked.CompareExchange(ref _dokanResolverRegistered, 1, 0) != 0) return;
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Dokan).Assembly, ResolveDokanNativeLibrary);
        }
        catch (InvalidOperationException)
        {
            // Resolver was already registered for DokanNet in this process.
        }
    }

    internal static IntPtr ResolveDokanNativeLibrary(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName.Equals("dokan2.dll", StringComparison.OrdinalIgnoreCase)
            || libraryName.Equals("dokan2", StringComparison.OrdinalIgnoreCase))
        {
            var systemDll = Path.Combine(Environment.SystemDirectory, "dokan2.dll");
            return NativeLibrary.Load(systemDll);
        }
        return IntPtr.Zero;
    }

    private static readonly object MountGate = new();
    private static readonly HashSet<char> ReservedLetters = [];
    private static readonly ConcurrentDictionary<string, char> ActiveMounts = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DokanUsbDriveProvider> ActiveProviders = new(StringComparer.Ordinal);
    private static readonly object ProbeGate = new();
    private static long _lastProbeTick;
    private static bool _lastProbeResult;
    private static bool? _lastObservedDriverAvailable;
#if !STORE_BUILD
    private static volatile bool _simulateDriverMissing;

    /// <summary>
    /// Dev-only toggle (always <see langword="false"/> in <c>STORE_BUILD</c> and packaged Store runs) that simulates
    /// an environment without Dokan Library v2 installed so uninstalled UI and SyncRoot fallback can be tested.
    /// </summary>
    internal static bool SimulateDriverMissing
    {
        get => !MsixPackage.HasStoreIdentity && !AppUpdater.IsStoreBuild && _simulateDriverMissing;
        set
        {
            if (MsixPackage.HasStoreIdentity || AppUpdater.IsStoreBuild) return;
            if (_simulateDriverMissing == value) return;
            _simulateDriverMissing = value;
            if (!ObserveDriverAvailability(ComputeLiveDriverAvailability()))
                MountedDrivesChanged?.Invoke();
        }
    }
#endif

    /// <summary>For unit tests: override whether the Dokan v2 driver is detected on this PC.</summary>
    internal static readonly AsyncLocal<bool?> DriverInstalledForTesting = new();

    /// <summary>For unit tests: skip writing to HKCU Explorer drive icon registry keys.</summary>
    internal static readonly AsyncLocal<bool> SkipDriveIconRegistryForTesting = new();

    /// <summary>For unit tests: override the HKCU registry base path used for drive icon registration.</summary>
    internal static readonly AsyncLocal<string?> DriveIconRegistryBaseForTesting = new();

    /// <summary>For unit tests: override whether a DOS drive letter is defined in the Win32 device namespace.</summary>
    internal static AsyncLocal<Func<char, bool>?> IsDosDriveDefinedForTesting { get; } = new();

    /// <summary>For unit tests: override the backing pool wrapped by <see cref="ZeroingMemoryPool"/> for &gt; 16 MiB Pipe uploads.</summary>
    internal static readonly AsyncLocal<MemoryPool<byte>?> PipeBackingPoolForTesting = new();

    /// <summary>For unit tests: observe <c>SHChangeNotify</c> drive events emitted during mount/unmount.</summary>
    internal static readonly AsyncLocal<Action<uint, string?>?> ShellNotifyForTesting = new();

    /// <summary>Raised whenever a virtual USB drive mounts or unmounts so the UI updates reactively.</summary>
    public static event Action? MountedDrivesChanged;

    /// <summary>Raised whenever live Dokan v2 driver availability transitions between available and unavailable.</summary>
    public static event Action? DriverAvailabilityChanged;

    /// <summary>
    /// Raised when a virtual USB drive save fails unrecoverably (permission/quota/stream failure or pending RAM cap
    /// exceeded) so the tray can alert the user without exposing confidential file names in Windows notifications.
    /// </summary>
    public static event Action<string, string>? SaveFailedNotification;

    /// <summary>For unit tests: observe user-visible save-failure notifications emitted by virtual USB operations.</summary>
    internal static readonly AsyncLocal<Action<string, string>?> SaveFailedNotificationForTesting = new();

    internal static void RaiseSaveFailedNotification(string title, string message)
    {
        if (SaveFailedNotificationForTesting.Value is { } observer)
        {
            observer(title, message);
            return;
        }
        SaveFailedNotification?.Invoke(title, message);
    }

    /// <summary>Whether Dokan Library v2 (<c>dokan2.dll</c> and its kernel driver) is installed and ready.</summary>
    public static bool IsDriverInstalled
    {
        get
        {
            if (DriverInstalledForTesting.Value is { } overridden) return overridden;
            var available = ComputeLiveDriverAvailability();
            ObserveDriverAvailability(available);
            return available;
        }
    }

    private static bool ComputeLiveDriverAvailability()
    {
#if !STORE_BUILD
        if (SimulateDriverMissing) return false;
#endif
        var dll = Path.Combine(Environment.SystemDirectory, "dokan2.dll");
        if (!File.Exists(dll))
        {
            lock (ProbeGate)
            {
                _lastProbeTick = 0;
                _lastProbeResult = false;
            }
            return false;
        }
        lock (ProbeGate)
        {
            var now = Environment.TickCount64;
            if (_lastProbeTick != 0 && now - _lastProbeTick < 2_000)
                return _lastProbeResult;
            var probed = ProbeDriverInstalled();
            _lastProbeResult = probed;
            _lastProbeTick = now == 0 ? 1 : now;
            return probed;
        }
    }

    internal static bool ObserveDriverAvailability(bool available)
    {
        var changed = false;
        lock (ProbeGate)
        {
            if (_lastObservedDriverAvailable is { } prev)
            {
                if (prev != available)
                {
                    _lastObservedDriverAvailable = available;
                    changed = true;
                }
            }
            else
            {
                _lastObservedDriverAvailable = available;
            }
        }
        if (changed)
        {
            DriverAvailabilityChanged?.Invoke();
            MountedDrivesChanged?.Invoke();
        }
        return changed;
    }

    private static readonly object DokanLifecycleGate = new();

    [DllImport("dokan2.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern uint DokanVersion();

    [DllImport("dokan2.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern uint DokanDriverVersion();

    private static bool ProbeDriverInstalled()
    {
        EnsureDokanDllImportResolverRegistered();
        try
        {
            return DokanVersion() > 0 && DokanDriverVersion() > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>For unit tests: override mounted drive letters per vault ID without mounting a live Dokan drive.</summary>
    internal static readonly AsyncLocal<IReadOnlyDictionary<string, char>?> MountedLettersForTesting = new();

    /// <summary>For unit tests: override active <see cref="VaultDokanOperations"/> per vault ID without mounting a live Dokan drive.</summary>
    internal static readonly AsyncLocal<IReadOnlyDictionary<string, VaultDokanOperations>?> OperationsForTesting = new();

    private static IReadOnlyDictionary<string, VaultDokanOperations>? ActiveTestOperations => OperationsForTesting.Value;

    /// <summary>The currently mounted drive letter for <paramref name="vaultId"/>, or <c>null</c> when not mounted.</summary>
    public static char? MountedLetterFor(string vaultId)
    {
        if (MountedLettersForTesting.Value is { } overridden && overridden.TryGetValue(vaultId, out var testLetter))
            return char.ToUpperInvariant(testLetter);
        return ActiveMounts.TryGetValue(vaultId, out var letter) ? letter : null;
    }

    /// <summary>Whether the virtual USB drive for <paramref name="vaultId"/> is currently mounted or still stopping/draining.</summary>
    public static bool IsMountedOrStopping(string vaultId) =>
        MountedLetterFor(vaultId) is not null || ActiveProviders.ContainsKey(vaultId);

    /// <summary>
    /// O(1) in-memory open-file inspection for the mounted virtual USB drive of <paramref name="vaultId"/> (zero Drive API calls).
    /// </summary>
    public static FileInUseInfo? FindFileInUse(string vaultId, string? vaultRelativePath = null)
    {
        if (ActiveTestOperations is { } testOps && testOps.TryGetValue(vaultId, out var ops))
            return ops.FindFileInUse(MountedLetterFor(vaultId), vaultRelativePath);
        if (ActiveProviders.TryGetValue(vaultId, out var provider))
            return provider._operations.FindFileInUse(provider._mountedLetter ?? MountedLetterFor(vaultId), vaultRelativePath);
        return null;
    }

    /// <summary>For unit tests: observe <c>SHCNE_UPDATEDIR</c> notifications emitted for virtual USB drive cache invalidations.</summary>
    internal static readonly AsyncLocal<Action<string>?> DirectoryUpdatedNotificationForTesting = new();

    /// <summary>Invalidates all cached directories on the mounted virtual USB drive for <paramref name="vaultId"/>, if mounted.</summary>
    public static void InvalidateVaultCache(string vaultId) => InvalidateVaultDirectory(vaultId, null);

    /// <summary>Invalidates all cached directories on every currently mounted virtual USB drive.</summary>
    public static void InvalidateAllMountedCaches()
    {
        foreach (var vaultId in ActiveProviders.Keys.ToArray())
            InvalidateVaultDirectory(vaultId, null);
    }

    /// <summary>For tests: temporarily registers a provider in <see cref="ActiveProviders"/> without mounting a live Dokan drive.</summary>
    internal static IDisposable RegisterActiveProviderForTesting(string vaultId, DokanUsbDriveProvider provider)
    {
        ActiveProviders[vaultId] = provider;
        return new ActionOnDispose(() => ActiveProviders.TryRemove(new KeyValuePair<string, DokanUsbDriveProvider>(vaultId, provider)));
    }

    private sealed class ActionOnDispose(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }

    /// <summary>Immediately invalidates <paramref name="vaultRelativeDir"/> (or all directories when null/empty) on the mounted virtual USB drive for <paramref name="vaultId"/> and notifies Windows Explorer.</summary>
    public static void InvalidateVaultDirectory(string vaultId, string? vaultRelativeDir = null)
    {
        if (!ActiveProviders.TryGetValue(vaultId, out var provider)) return;
        if (string.IsNullOrEmpty(vaultRelativeDir) || vaultRelativeDir is "." or "*")
        {
            (provider._vault as PassthroughDriveBackend)?.InvalidateAllListings();
            provider._operations.InvalidateAllDirectories();
            provider.NotifyDirectoryUpdated();
        }
        else
        {
            (provider._vault as PassthroughDriveBackend)?.InvalidateDirectoryAndDescendants(vaultRelativeDir);
            provider._operations.InvalidateSubtree(vaultRelativeDir);
            provider.NotifyDirectoryUpdated(vaultRelativeDir);
        }
    }

    private void NotifyDirectoryUpdated(string? vaultRelativeDir = null)
    {
        if (_mountedLetter is not { } letter) return;
        var root = $"{char.ToUpperInvariant(letter)}:\\";
        var normalized = string.IsNullOrEmpty(vaultRelativeDir) || vaultRelativeDir is "." or "*"
            ? ""
            : DriveNameCodec.NormalizePath(vaultRelativeDir);
        var winPath = normalized.Length == 0 ? root : Path.Combine(root, normalized.Replace('/', '\\'));
        if (DirectoryUpdatedNotificationForTesting.Value is { } observer)
        {
            observer(winPath);
            return;
        }
        if (!SkipDriveIconRegistryForTesting.Value && DriveIconRegistryBaseForTesting.Value is null)
            SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, winPath, IntPtr.Zero);
    }

    /// <summary>Whether the mounted virtual USB drive for <paramref name="vaultId"/> is actively moving write or pending-flush data right now.</summary>
    public static bool IsVaultActivelyMovingData(string vaultId) =>
        ActiveProviders.TryGetValue(vaultId, out var provider) && provider.IsActivelyMovingData;

    /// <summary>Whether any mounted virtual USB drive is actively moving write or pending-flush data right now.</summary>
    public static bool AnyActivelyMovingData => ActiveProviders.Values.Any(static provider => provider.IsActivelyMovingData);

    /// <summary>Whether the mounted virtual USB drive for <paramref name="vaultId"/> has active writes or queued pending RAM saves.</summary>
    public static bool IsVaultTransferring(string vaultId)
    {
        if (ActiveTestOperations is { } testOps && testOps.TryGetValue(vaultId, out var ops))
            return ops.HasActiveWrites || ops.HasPendingSaves;
        return ActiveProviders.TryGetValue(vaultId, out var provider) && provider.IsTransferring;
    }

    /// <summary>Whether any mounted virtual USB drive has active writes or queued pending RAM saves.</summary>
    public static bool AnyTransferring => ActiveProviders.Values.Any(static provider => provider.IsTransferring);

    /// <summary>Number of queued pending RAM saves for <paramref name="vaultId"/> (0 when not mounted).</summary>
    public static int PendingSaveCountFor(string vaultId)
    {
        if (ActiveTestOperations is { } testOps && testOps.TryGetValue(vaultId, out var ops))
            return ops.PendingSaveCount;
        return ActiveProviders.TryGetValue(vaultId, out var provider) ? provider._operations.PendingSaveCount : 0;
    }

    /// <summary>Total queued pending RAM saves across all currently mounted virtual USB drives.</summary>
    public static int TotalPendingSaveCount
    {
        get
        {
            if (ActiveTestOperations is { } testOps)
                return testOps.Values.Sum(static ops => ops.PendingSaveCount);
            return ActiveProviders.Values.Sum(static provider => provider._operations.PendingSaveCount);
        }
    }

    /// <summary>Attempts an immediate flush of queued pending RAM saves for <paramref name="vaultId"/> (or all mounted virtual USB drives when null).</summary>
    public static async Task FlushPendingSavesForAsync(string? vaultId = null, CancellationToken cancellationToken = default)
    {
        if (ActiveTestOperations is { } testOps)
        {
            if (vaultId is not null)
            {
                if (testOps.TryGetValue(vaultId, out var ops))
                    await ops.FlushPendingSavesAsync(cancellationToken, respectBackoff: false).ConfigureAwait(false);
                return;
            }
            foreach (var ops in testOps.Values.ToArray())
                await ops.FlushPendingSavesAsync(cancellationToken, respectBackoff: false).ConfigureAwait(false);
            return;
        }
        if (vaultId is not null)
        {
            if (ActiveProviders.TryGetValue(vaultId, out var provider))
                await provider._operations.FlushPendingSavesAsync(cancellationToken, respectBackoff: false).ConfigureAwait(false);
            return;
        }
        foreach (var provider in ActiveProviders.Values.ToArray())
            await provider._operations.FlushPendingSavesAsync(cancellationToken, respectBackoff: false).ConfigureAwait(false);
    }

    private static string EffectiveDrivesRegistryPath => DriveIconRegistryBaseForTesting.Value ?? ExplorerDrivesRegistryPath;

    private static void NotifyShellDriveEvent(uint eventId, uint flags, string? item1)
    {
        if (ShellNotifyForTesting.Value is { } observer)
        {
            observer(eventId, item1);
            return;
        }
        if (!SkipDriveIconRegistryForTesting.Value && DriveIconRegistryBaseForTesting.Value is null)
            SHChangeNotify(eventId, flags, item1, IntPtr.Zero);
    }

    internal static bool IsOwnedDefaultIconValue(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return false;
        var candidate = rawValue.Trim();
        var lastComma = candidate.LastIndexOf(',');
        if (lastComma >= 0 && int.TryParse(candidate[(lastComma + 1)..].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
            candidate = candidate[..lastComma].Trim();
        candidate = candidate.Trim('"');
        if (candidate.Length == 0) return false;

        var fileName = Path.GetFileName(candidate);
        return fileName.Equals($"{AppBrand.Name}.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals($"{AppBrand.Name}.ico", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals($"{AppBrand.Name}-dev.ico", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool RegisterDriveIcon(char letter)
    {
        if (SkipDriveIconRegistryForTesting.Value || TrayApplication.IsSandboxMode) return false;
        var upper = char.ToUpperInvariant(letter);
        if (upper is < 'D' or > 'Z') return false;
        try
        {
            var expectedIcon = $"\"{AppIcon.IconFile}\",0";
            var keyPath = $@"{EffectiveDrivesRegistryPath}\{upper}";
            using (var existing = Registry.CurrentUser.OpenSubKey(keyPath))
            {
                if (existing is not null)
                {
                    var isOurs = existing.GetValue(ManagedMarkerValueName) is int marker && marker == 1;
                    if (existing.GetValueNames().Any(n => !string.Equals(n, ManagedMarkerValueName, StringComparison.OrdinalIgnoreCase))
                        || existing.GetSubKeyNames().Any(n => !string.Equals(n, "DefaultIcon", StringComparison.OrdinalIgnoreCase))
                        || (!isOurs && (existing.ValueCount > 0 || existing.SubKeyCount > 0)))
                        return false;
                    using var existingIcon = existing.OpenSubKey("DefaultIcon");
                    if (existingIcon is not null
                        && (existingIcon.SubKeyCount > 0
                            || existingIcon.GetValueNames().Any(n => n.Length != 0)
                            || (existingIcon.GetValue("") is { } raw
                                && (raw is not string cur
                                    || (!string.Equals(cur, expectedIcon, StringComparison.OrdinalIgnoreCase)
                                        && !IsOwnedDefaultIconValue(cur))))))
                        return false;
                }
            }
            using var letterKey = Registry.CurrentUser.CreateSubKey(keyPath);
            letterKey.SetValue(ManagedMarkerValueName, 1, RegistryValueKind.DWord);
            using var iconKey = letterKey.CreateSubKey("DefaultIcon");
            iconKey.SetValue("", expectedIcon, RegistryValueKind.String);
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Console.Error.WriteLine($"Could not register virtual USB drive icon for {upper}: {AppLog.Describe(error)}");
            return false;
        }
    }

    private static bool RemoveOwnedDriveIconCore(RegistryKey drivesKey, string subName)
    {
        bool letterEmpty;
        using (var letterKey = drivesKey.OpenSubKey(subName, writable: true))
        {
            if (letterKey is null || letterKey.GetValue(ManagedMarkerValueName) is not int marker || marker != 1)
                return false;

            var iconEmpty = false;
            using (var iconKey = letterKey.OpenSubKey("DefaultIcon", writable: true))
            {
                if (iconKey is not null)
                {
                    if (IsOwnedDefaultIconValue(iconKey.GetValue("")?.ToString()))
                        iconKey.DeleteValue("", throwOnMissingValue: false);
                    iconEmpty = iconKey.ValueCount == 0 && iconKey.SubKeyCount == 0;
                }
            }
            if (iconEmpty)
                letterKey.DeleteSubKey("DefaultIcon", throwOnMissingSubKey: false);

            letterKey.DeleteValue(ManagedMarkerValueName, throwOnMissingValue: false);

            letterEmpty = letterKey.ValueCount == 0 && letterKey.SubKeyCount == 0;
        }
        if (letterEmpty)
            drivesKey.DeleteSubKey(subName, throwOnMissingSubKey: false);
        return true;
    }

    internal static bool UnregisterDriveIcon(char letter)
    {
        if (SkipDriveIconRegistryForTesting.Value || TrayApplication.IsSandboxMode) return false;
        var upper = char.ToUpperInvariant(letter);
        if (upper is < 'D' or > 'Z') return false;
        try
        {
            using var drivesKey = Registry.CurrentUser.OpenSubKey(EffectiveDrivesRegistryPath, writable: true);
            return drivesKey is not null && RemoveOwnedDriveIconCore(drivesKey, upper.ToString());
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Console.Error.WriteLine($"Could not remove virtual USB drive icon for {upper}: {AppLog.Describe(error)}");
            return false;
        }
    }

    /// <summary>
    /// Non-destructively removes stale per-user Explorer drive icon registrations created by PlainDrive
    /// (<c>PlainDriveManaged == 1</c>) for drive letters that are not currently mounted (e.g. left behind after an abrupt crash).
    /// Removes only <c>PlainDriveManaged</c> and owned <c>DefaultIcon</c> values, deleting subkeys only when empty.
    /// </summary>
    public static void CleanupStaleDriveIcons() => CleanupStaleDriveIcons(CurrentOccupiedOsDriveMask());

    internal static void CleanupStaleDriveIcons(uint logicalDrivesMask)
    {
        if (SkipDriveIconRegistryForTesting.Value || TrayApplication.IsSandboxMode) return;
        try
        {
            using var drivesKey = Registry.CurrentUser.OpenSubKey(EffectiveDrivesRegistryPath, writable: true);
            if (drivesKey is null) return;
            var activeLetters = ActiveMounts.Values.ToHashSet();
            var removedAny = false;
            foreach (var subName in drivesKey.GetSubKeyNames())
            {
                if (subName.Length != 1) continue;
                var upper = char.ToUpperInvariant(subName[0]);
                if (upper is < 'D' or > 'Z') continue;
                if (activeLetters.Contains(upper)) continue;
                if ((logicalDrivesMask & (1u << (upper - 'A'))) != 0) continue;
                if (RemoveOwnedDriveIconCore(drivesKey, subName))
                    removedAny = true;
            }
            if (removedAny)
                NotifyShellDriveEvent(SHCNE_ASSOCCHANGED, 0, null);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Console.Error.WriteLine($"Could not clean up stale virtual USB drive icons: {AppLog.Describe(error)}");
        }
    }

    internal static bool IsDriveLetterCurrentlyFreeOnOs(char letter)
    {
        var upper = char.ToUpperInvariant(letter);
        if (upper is < 'D' or > 'Z') return false;
        if (ActiveMounts.Values.Contains(upper)) return false;
        return (CurrentOccupiedOsDriveMask() & (1u << (upper - 'A'))) == 0;
    }

    internal static void FinalizeUnmountedDriveLetter(char letter, bool unregisterIcon = true, bool notifyShell = true)
    {
        var upper = char.ToUpperInvariant(letter);
        var iconRemoved = unregisterIcon && UnregisterDriveIcon(upper);
        lock (MountGate) ReservedLetters.Remove(upper);
        if (!notifyShell) return;
        var stillFree = IsDriveLetterCurrentlyFreeOnOs(upper);
        if (stillFree)
            NotifyShellDriveEvent(SHCNE_DRIVEREMOVED, SHCNF_PATHW, $"{upper}:\\");
        if (stillFree || iconRemoved)
            NotifyShellDriveEvent(SHCNE_ASSOCCHANGED, 0, null);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string? dwItem1, IntPtr dwItem2);

    private const int ErrorInsufficientBuffer = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint QueryDosDeviceW(string lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);

    internal static bool IsDosDriveDefinedResult(uint queryResult, int lastWin32Error) =>
        queryResult != 0 || lastWin32Error == ErrorInsufficientBuffer;

    internal static bool IsDosDriveDefined(char letter)
    {
        var upper = char.ToUpperInvariant(letter);
        if (upper is < 'A' or > 'Z') return false;
        if (IsDosDriveDefinedForTesting.Value is { } overrideFn)
            return overrideFn(upper);
        var buf = new char[260];
        var res = QueryDosDeviceW($"{upper}:", buf, (uint)buf.Length);
        return IsDosDriveDefinedResult(res, res == 0 ? Marshal.GetLastWin32Error() : 0);
    }

    /// <summary>
    /// Picks a free drive letter in <c>'D'..'Z'</c> given a Win32 logical drives bitmask (bit 0 = A, bit 25 = Z).
    /// Uses <paramref name="preferred"/> when it is a valid free letter in <c>'D'..'Z'</c>; otherwise scans <c>'Z'</c> down to <c>'D'</c>.
    /// </summary>
    public static char PickFreeDriveLetter(string? preferred, uint logicalDrivesBitmask)
    {
        if (TryNormalizeLetter(preferred) is { } wanted && IsLetterFree(wanted, logicalDrivesBitmask))
            return wanted;
        for (var letter = 'Z'; letter >= 'D'; letter--)
            if (IsLetterFree(letter, logicalDrivesBitmask))
                return letter;
        throw new IOException(Loc.T("空きドライブ文字（D:〜Z:）がありません。"));
    }

    /// <summary>Picks a free drive letter on this PC excluding both OS drives and active CryptDrive USB mounts.</summary>
    public static char PickFreeDriveLetter(string? preferred = null) =>
        PickFreeDriveLetter(preferred, CurrentOccupiedDriveMask());

    internal static uint CurrentOccupiedDriveMask()
    {
        lock (MountGate) return CurrentOccupiedDriveMaskUnlocked();
    }

    private static bool IsLetterFree(char letter, uint mask) =>
        letter is >= 'D' and <= 'Z' && (mask & (1u << (letter - 'A'))) == 0;

    internal static char? TryNormalizeLetter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim().TrimEnd('\\', ':');
        if (trimmed.Length != 1) return null;
        var upper = char.ToUpperInvariant(trimmed[0]);
        return upper is >= 'D' and <= 'Z' ? upper : null;
    }

    private readonly IVaultBackend _vault;
    private readonly string _vaultId;
    private readonly string _displayName;
    private readonly string? _preferredDriveLetter;
    private readonly bool _allowOtherSessions;
    private volatile bool _writeProtected;
    private readonly CancellationTokenSource _refreshStop = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly VaultDokanOperations _operations;
    private readonly object _stopLock = new();
    private Dokan? _dokan;
    private DokanInstance? _instance;
    private Task? _refreshTask;
    private Task? _stopTask;
    private char? _mountedLetter;
    private int _started;
    private int _stopped;

    public DokanUsbDriveProvider(IVaultBackend vault, string vaultId, string displayName, string? preferredDriveLetter = null,
        Func<CancellationToken, Task<(long Total, long Free)?>>? quotaProvider = null, bool allowOtherSessions = false, bool writeProtected = false)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _vaultId = vaultId ?? throw new ArgumentNullException(nameof(vaultId));
        _displayName = string.IsNullOrWhiteSpace(displayName) ? AppBrand.Name : displayName;
        _preferredDriveLetter = preferredDriveLetter;
        _allowOtherSessions = allowOtherSessions;
        _writeProtected = writeProtected;
        _operations = new VaultDokanOperations(_vault, _displayName, _stop.Token, _vaultId, quotaProvider, NotifyDirectoryUpdated);
    }

    internal DokanOptions EffectiveMountOptions =>
        (_allowOtherSessions ? DokanOptions.RemovableDrive : DokanOptions.RemovableDrive | DokanOptions.CurrentSession)
        | (_writeProtected ? DokanOptions.WriteProtection : default);

    internal VaultDokanOperations OperationsForTestingInternal => _operations;

    /// <summary>The mounted drive letter (e.g. <c>'Z'</c>), or <c>null</c> when not mounted.</summary>
    public char? MountedLetter => _mountedLetter;

    /// <summary>The mounted drive root (e.g. <c>"Z:\\"</c>), or <c>null</c> when not mounted.</summary>
    public string? MountPoint => _mountedLetter is { } letter ? $"{letter}:\\" : null;

    /// <summary>Whether this virtual USB drive is actively moving write or pending-flush data right now.</summary>
    public bool IsActivelyMovingData => _operations.HasActiveWrites;

    /// <summary>Whether this virtual USB drive has active writes or queued pending RAM saves.</summary>
    public bool IsTransferring => _operations.HasActiveWrites || _operations.HasPendingSaves;

    /// <summary>Whether the underlying Dokan mount instance is currently running.</summary>
    public bool IsFileSystemRunning
    {
        get
        {
            if (_instance is not { } inst) return false;
            try { return inst.IsFileSystemRunning(); }
            catch (ObjectDisposedException) { return false; }
            catch (Exception) { return false; }
        }
    }

    internal static bool IsRetryableMountCollision(DokanException ex) =>
        ex.ErrorStatus is DokanStatus.DriveLetterError or DokanStatus.MountError or DokanStatus.MountPointError or DokanStatus.StartError;

    internal static char MountWithFallbackCore(
        string? preferredLetter,
        Func<uint> getOccupiedMask,
        Action<char> reserveLetter,
        Action<char> releaseLetter,
        Action<char> mountAction,
        Func<bool>? isStopped = null,
        object? selectionGate = null)
    {
        uint failedMask = 0;
        DokanException? lastDokanEx = null;

        while (true)
        {
            if (isStopped?.Invoke() == true)
                throw new ObjectDisposedException(nameof(DokanUsbDriveProvider));

            char letter;
            try
            {
                if (selectionGate is not null)
                {
                    lock (selectionGate)
                    {
                        letter = PickFreeDriveLetter(preferredLetter, getOccupiedMask() | failedMask);
                        reserveLetter(letter);
                    }
                }
                else
                {
                    letter = PickFreeDriveLetter(preferredLetter, getOccupiedMask() | failedMask);
                    reserveLetter(letter);
                }
            }
            catch (IOException) when (lastDokanEx is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastDokanEx).Throw();
                throw;
            }

            try
            {
                mountAction(letter);
                return letter;
            }
            catch (DokanException dokanEx) when (isStopped?.Invoke() != true && IsRetryableMountCollision(dokanEx))
            {
                releaseLetter(letter);
                failedMask |= 1u << (letter - 'A');
                lastDokanEx = dokanEx;
            }
            catch
            {
                releaseLetter(letter);
                throw;
            }
        }
    }

    /// <summary>Mounts the vault as a removable virtual USB drive so Windows 11 Explorer displays it in the top-level left navigation pane (below PC / above Network) just like a physical external USB drive, isolated to the current session by default or shared across sessions when <see cref="_allowOtherSessions"/> is enabled.</summary>
    public void Start()
    {
        EnsureDokanDllImportResolverRegistered();
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("DokanUsbDriveProvider has already been started.");
        if (Volatile.Read(ref _stopped) != 0)
            throw new ObjectDisposedException(nameof(DokanUsbDriveProvider));

        EnsureWriteProtectionProbed();

        char? mountedLetter = null;
        var iconRegistered = false;
        var driveAddNotified = false;
        try
        {
            Dokan dokan;
            lock (DokanLifecycleGate)
            {
                dokan = new Dokan(new NullLogger());
                _dokan = dokan;
            }
            var letter = MountWithFallbackCore(
                _preferredDriveLetter,
                CurrentOccupiedDriveMaskUnlocked,
                c => { lock (MountGate) ReservedLetters.Add(c); },
                c => { lock (MountGate) ReservedLetters.Remove(c); },
                c =>
                {
                    var mountPoint = $"{c}:\\";
                    _instance = new DokanInstanceBuilder(dokan)
                        .ConfigureLogger(() => new NullLogger())
                        .ConfigureOptions(options =>
                        {
                            options.MountPoint = mountPoint;
                            // RemovableDrive makes Windows 11 Explorer display the virtual USB drive in the top-level left
                            // navigation pane (below PC / above Network) like a physical external USB drive, combined with
                            // CurrentSession by default (or session-wide RemovableDrive when UsbAllowOtherSessions is enabled).
                            options.Options = EffectiveMountOptions;
                            // Keep multi-threaded IRP dispatch enabled so overlapping CopyFileEx reads run in parallel.
                            options.SingleThread = false;
                            options.TimeOut = TimeSpan.FromMinutes(2);
                        })
                        .Build(_operations);
                },
                isStopped: () => Volatile.Read(ref _stopped) != 0,
                selectionGate: MountGate);
            mountedLetter = letter;

            if (Volatile.Read(ref _stopped) != 0)
                throw new ObjectDisposedException(nameof(DokanUsbDriveProvider));

            iconRegistered = RegisterDriveIcon(letter);

            _mountedLetter = letter;
            ActiveMounts[_vaultId] = letter;
            ActiveProviders[_vaultId] = this;
            NotifyShellDriveEvent(SHCNE_DRIVEADD, SHCNF_PATHW, $"{letter}:\\");
            driveAddNotified = true;
            NotifyShellDriveEvent(SHCNE_ASSOCCHANGED, 0, null);
            _refreshTask = Task.Run(() => RefreshLoopAsync(_refreshStop.Token));
            MountedDrivesChanged?.Invoke();
            Console.WriteLine($"{AppLog.Redacted(_vaultId)} is mounted as virtual USB drive {letter}:.");
        }
        catch
        {
            ActiveMounts.TryRemove(_vaultId, out _);
            ActiveProviders.TryRemove(new KeyValuePair<string, DokanUsbDriveProvider>(_vaultId, this));
            _mountedLetter = null;
            try { _instance?.Dispose(); } catch (Exception) { }
            _instance = null;
            if (mountedLetter is { } letterToRelease)
                FinalizeUnmountedDriveLetter(letterToRelease, unregisterIcon: iconRegistered, notifyShell: iconRegistered || driveAddNotified);
            lock (DokanLifecycleGate)
            {
                try { _dokan?.Dispose(); } catch (Exception) { }
                _dokan = null;
            }
            throw;
        }
    }

    internal static uint CurrentOccupiedOsDriveMask()
    {
        var mask = Kernel32.GetLogicalDrives();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.Name.Length > 0 && char.ToUpperInvariant(drive.Name[0]) is >= 'A' and <= 'Z' and var c)
                mask |= 1u << (c - 'A');
        }
        for (var c = 'D'; c <= 'Z'; c++)
        {
            var bit = 1u << (c - 'A');
            if ((mask & bit) == 0 && IsDosDriveDefined(c))
                mask |= bit;
        }
        return mask;
    }

    private static uint CurrentOccupiedDriveMaskUnlocked()
    {
        var mask = CurrentOccupiedOsDriveMask();
        foreach (var c in ActiveMounts.Values)
            if (c is >= 'A' and <= 'Z') mask |= 1u << (c - 'A');
        lock (MountGate)
        {
            foreach (var c in ReservedLetters)
                if (c is >= 'A' and <= 'Z') mask |= 1u << (c - 'A');
        }
        return mask;
    }

    internal void EnsureWriteProtectionProbed()
    {
        if (!_writeProtected && ProbeIsReadOnly())
            _writeProtected = true;
    }

    internal bool ProbeIsReadOnly()
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            probeCts.CancelAfter(TimeSpan.FromSeconds(5));
            var task = Task.Run(() => _vault.IsReadOnlyAsync(probeCts.Token), probeCts.Token);
            return task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException error) when (Cancellation.IsRequested(error, _stop.Token)) { return false; }
        catch (Exception) { return false; }
    }

    private const int IndividualNotifyThreshold = 16;

    private async Task RefreshLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

            await RunRefreshTickAsync(ct).ConfigureAwait(false);
        }
    }

    internal async Task RunRefreshTickAsync(CancellationToken ct)
    {
        try { _vault.DropIdleReadAhead(); }
        catch (Exception) { }

        try { await _operations.FlushPendingSavesAsync(ct, respectBackoff: true).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (Cancellation.IsRequested(error, ct)) { return; }
        catch (Exception error)
        {
            Console.Error.WriteLine($"{AppLog.Redacted(_vaultId)}: virtual USB pending save retry failed: {AppLog.Describe(error)}");
        }

        try
        {
            var changed = await _vault.ChangedDirectoriesAsync(ct).ConfigureAwait(false);
            if (changed is null)
            {
                _operations.InvalidateAllDirectories();
                NotifyDirectoryUpdated();
            }
            else if (changed.Count > 0)
            {
                foreach (var dir in changed) _operations.InvalidateSubtree(dir);
                if (changed.Count <= IndividualNotifyThreshold)
                {
                    foreach (var dir in changed) NotifyDirectoryUpdated(dir);
                }
                else
                {
                    NotifyDirectoryUpdated();
                }
            }
        }
        catch (OperationCanceledException error) when (Cancellation.IsRequested(error, ct)) { }
        catch (Exception error)
        {
            Console.Error.WriteLine($"{AppLog.Redacted(_vaultId)}: virtual USB drive refresh failed: {AppLog.Describe(error)}");
        }
    }

    /// <summary>Unmounts the virtual USB drive, lets in-flight commits finish, drains all tasks, and releases RAM buffers.</summary>
    public Task StopAsync()
    {
        lock (_stopLock)
        {
            if (_stopTask is null || _stopTask.IsFaulted)
            {
                Volatile.Write(ref _stopped, 1);
                _stopTask = StopCoreAsync();
            }
            return _stopTask;
        }
    }

    private async Task StopCoreAsync()
    {
        var letter = _mountedLetter;

        // 1. Stop the 15s background refresh loop first.
        try { await _refreshStop.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }

        // 2. Unmount the drive letter from Dokan FIRST so in-flight Cleanup commits can finish normally.
        if (_instance is { } instance)
        {
            Exception? unmountFailure = null;
            try { await Task.Run(() => instance.Dispose()).ConfigureAwait(false); }
            catch (Exception error)
            {
                unmountFailure = error;
                Console.Error.WriteLine($"{AppLog.Redacted(_vaultId)}: Dokan instance dispose failed: {AppLog.Describe(error)}");
            }

            var stillRunning = false;
            try { stillRunning = instance.IsFileSystemRunning(); }
            catch (ObjectDisposedException) { stillRunning = false; }
            catch (Exception error)
            {
                unmountFailure ??= error;
                stillRunning = true;
            }

            if (unmountFailure is not null || stillRunning)
            {
                // Keep _instance and active ownership intact until unmount is confirmed so backend keys are not wiped prematurely.
                var reason = unmountFailure ?? new IOException($"{AppLog.Redacted(_vaultId)}: virtual USB drive is still running after unmount.");
                throw new BridgeTeardownException([reason]);
            }
            _instance = null;
        }

        // 2b. After Dokan unmount (and before cancelling _stop), attempt one final flush of any RAM-buffered pending saves.
        if (_operations.HasPendingSaves)
        {
            using var finalFlushCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await _operations.FlushPendingSavesAsync(finalFlushCts.Token, respectBackoff: false).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (Cancellation.IsRequested(error, finalFlushCts.Token)) { }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{AppLog.Redacted(_vaultId)}: final virtual USB pending save flush failed: {AppLog.Describe(error)}");
            }
        }

        // 3. Cancel remaining operations after unmount and drain all tasks to completion before backend keys are wiped.
        try { await _stop.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }

        if (_refreshTask is { } refresh)
        {
            try { await refresh.ConfigureAwait(false); }
            catch (OperationCanceledException error) when (Cancellation.IsRequested(error, _refreshStop.Token)) { }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{AppLog.Redacted(_vaultId)}: virtual USB drive refresh loop ended with error: {AppLog.Describe(error)}");
            }
        }

        await _operations.DrainAndDisposeAsync().ConfigureAwait(false);

        lock (DokanLifecycleGate)
        {
            if (_dokan is { } dokan)
            {
                _dokan = null;
                try { dokan.Dispose(); }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"{AppLog.Redacted(_vaultId)}: Dokan dispose failed: {AppLog.Describe(error)}");
                }
            }
        }

        _mountedLetter = null;
        var removed = ActiveMounts.TryRemove(_vaultId, out _);
        ActiveProviders.TryRemove(new KeyValuePair<string, DokanUsbDriveProvider>(_vaultId, this));
        if (letter is { } c)
            FinalizeUnmountedDriveLetter(c, unregisterIcon: true, notifyShell: true);
        if (removed || letter is not null)
        {
            Console.WriteLine($"{AppLog.Redacted(_vaultId)} unmounted virtual USB drive.");
            MountedDrivesChanged?.Invoke();
        }
        _refreshStop.Dispose();
        _stop.Dispose();
    }

    public void Dispose()
    {
        var task = StopAsync();
        if (task.IsCompletedSuccessfully) return;
        if (SynchronizationContext.Current is not null)
            Task.Run(() => task).GetAwaiter().GetResult();
        else
            task.GetAwaiter().GetResult();
    }
}

/// <summary>
/// Zero-local-disk <see cref="IDokanOperations"/> adapter over <see cref="IVaultBackend"/>.
/// Exposed internally so unit tests can exercise all file-system semantics directly against a real
/// <see cref="NativeVaultBackend"/> with or without a kernel mount.
/// </summary>
internal sealed class VaultDokanOperations : IDokanOperations, IDisposable
{
    internal const int RamBufferThreshold = 16 * 1024 * 1024;
    /// <summary>NT kernel <c>STATUS_INSUFFICIENT_RESOURCES</c> (<c>0xC000009A</c>; not named in DokanNet's enum).</summary>
    internal const NtStatus StatusInsufficientResources = (NtStatus)0xC000009AL;
    private const int PipeDrainChunkSize = 256 * 1024;
    private const long PipePauseThreshold = 32 * 1024 * 1024;
    private const long PipeResumeThreshold = 16 * 1024 * 1024;
    private const int MaxReorderBytes = 16 * 1024 * 1024;
    private const int MaxReorderChunks = 256;
    private const int MaxConcurrentStreams = 4;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan QuotaTtl = TimeSpan.FromSeconds(60);
    private static readonly DateTime MinValidFileTimeUtc = new(1601, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    private const DokanFileAccess DataOrDeleteAccess =
        DokanFileAccess.ReadData | DokanFileAccess.WriteData | DokanFileAccess.AppendData |
        DokanFileAccess.Delete | DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite |
        DokanFileAccess.GenericAll | DokanFileAccess.GenericExecute | DokanFileAccess.Execute;

    private sealed record CachedDir(
        long ExpiresAtTicks,
        Dictionary<string, VaultEntry> ByName,
        Dictionary<string, VaultEntry> ByExactName,
        bool HasCaseCollision,
        HashSet<string>? CollidingNames = null);

    private sealed class ParentOrdinalLeafIgnoreCaseComparer : IEqualityComparer<string>
    {
        public static readonly ParentOrdinalLeafIgnoreCaseComparer Instance = new();

        public bool Equals(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            var (px, nx) = SplitParent(x);
            var (py, ny) = SplitParent(y);
            return string.Equals(px, py, StringComparison.Ordinal)
                && string.Equals(nx, ny, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(string obj)
        {
            var (p, n) = SplitParent(obj);
            return HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(p),
                StringComparer.OrdinalIgnoreCase.GetHashCode(n));
        }
    }

    private readonly record struct StreamingControl(
        SemaphoreSlim Slots,
        Action TouchActivity,
        Func<long> LastActivityTicks,
        Func<int> StallTimeoutMs,
        Action BeginPusher,
        Action EndPusher,
        Func<int> ActivePushers);

    private sealed class ActivityTrackingReadStream(Stream inner, Action onRead) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            if (n > 0) onRead();
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            var n = inner.Read(buffer);
            if (n > 0) onRead();
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var n = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            if (n > 0) onRead();
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0) onRead();
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class StreamingSlotsExhaustedException()
        : IOException("All virtual USB streaming slots are stalled.");

    private sealed class MoveReservation(string oldPath, string newPath)
    {
        public string OldPath { get; } = oldPath;
        public string NewPath { get; } = newPath;
    }

    internal enum SaveStage { Queued, Sending, RetiredWhileSending, Wiped }
    internal enum SaveTargetRoute { PrimaryOrConflict, ConflictCopyOnly }
    internal enum FailureAlertState { Unnotified, Notified }

    /// <summary>A save rescued in RAM. Its stage changes under <see cref="_pendingSavesLock"/> only; the one caller that transitions it to <see cref="SaveStage.Wiped"/> gets its buffer to zero outside the lock.</summary>
    internal sealed class PendingSave(long id, string vaultPath, byte[] plaintext, byte[] sha256, VaultEntry? expectedEntry, DateTime? modifiedUtc, bool conflictCopyOnly = false, bool failureNotified = false, Exception? lastError = null, string? expectedParentObjectId = null)
    {
        public long Id { get; } = id;
        public string VaultPath { get; } = vaultPath;
        public byte[] Plaintext { get; } = plaintext;
        public byte[] Sha256 { get; } = sha256;
        public VaultEntry? ExpectedEntry { get; } = expectedEntry;
        public DateTime? ModifiedUtc { get; } = modifiedUtc;
        public string? ExpectedParentObjectId { get; } = expectedParentObjectId;
        public SaveTargetRoute Route { get; set; } = conflictCopyOnly ? SaveTargetRoute.ConflictCopyOnly : SaveTargetRoute.PrimaryOrConflict;
        public bool IsConflictCopyOnly => Route == SaveTargetRoute.ConflictCopyOnly;
        public SaveStage Stage { get; private set; }
        public bool IsRetired => Stage >= SaveStage.RetiredWhileSending;
        public FailureAlertState AlertState { get; set; } = failureNotified ? FailureAlertState.Notified : FailureAlertState.Unnotified;
        public bool IsFailureNotified => AlertState == FailureAlertState.Notified;
        public Exception? LastError { get; set; } = lastError;
        public DateTime LastAttemptUtc { get; set; } = DateTime.UtcNow;
        public string? AssignedConflictPath { get; set; }

        public void BeginSending() { if (Stage == SaveStage.Queued) Stage = SaveStage.Sending; }

        /// <summary>Saved, replaced or given up: returns the buffer to zero outside <see cref="_pendingSavesLock"/>, or leaves wiping to <see cref="EndSending"/> while its bytes are still being read.</summary>
        public byte[]? Retire()
        {
            if (Stage == SaveStage.Sending) { Stage = SaveStage.RetiredWhileSending; return null; }
            if (IsRetired) return null;
            Stage = SaveStage.Wiped;
            return Plaintext;
        }

        public byte[]? EndSending()
        {
            if (Stage == SaveStage.RetiredWhileSending) { Stage = SaveStage.Wiped; return Plaintext; }
            if (Stage == SaveStage.Sending) Stage = SaveStage.Queued;
            return null;
        }
    }

    private const string SyntheticAutorunFileName = "autorun.inf";
    private const string SyntheticVolumeIconFileName = ".plaindrive-volume.ico";
    private const FileAttributes SyntheticFileAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
    private static readonly byte[] SyntheticAutorunBytes =
        System.Text.Encoding.ASCII.GetBytes($"[autorun]\r\nicon={SyntheticVolumeIconFileName},0\r\n");

    private sealed class SyntheticVolumeFileHandle(string fileName, byte[] content)
    {
        public string FileName { get; } = fileName;
        public byte[] Content { get; } = content;
    }

    private readonly IVaultBackend _vault;
    private readonly string _volumeLabel;
    private readonly string _vaultId;
    private readonly Func<CancellationToken, Task<(long Total, long Free)?>>? _quotaProvider;
    private readonly Action<string?>? _notifyDirectoryUpdated;
    private readonly CancellationToken _stop;
    private readonly DateTime _mountedUtc = DateTime.UtcNow;
    private byte[]? _syntheticVolumeIconBytes;
    private readonly object _dirCacheSync = new();
    private readonly Dictionary<string, CachedDir> _dirCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _dirGeneration = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _dirLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WriteSession> _activeWrites = new(StringComparer.Ordinal);
    private readonly List<MoveReservation> _movesInFlight = [];
    private readonly ConcurrentDictionary<long, FileHandle> _openHandles = new();
    private readonly SemaphoreSlim _streamingSlots = new(MaxConcurrentStreams, MaxConcurrentStreams);
    private readonly StreamingControl _streamingControl;
    private readonly object _activeWritesLock = new();
    private readonly object _pendingSavesLock = new();
    private readonly List<PendingSave> _pendingSaves = [];
    private readonly SemaphoreSlim _pendingFlushGate = new(1, 1);
    private long _pendingSaveBytes;
    private long _nextPendingSaveId;
    private readonly object _quotaLock = new();
    private readonly object _drainLock = new();
    private Task? _drainTask;
    private (long Total, long Free)? _cachedQuota;
    private long _quotaExpiresAtTicks;
    private int _quotaRefreshing;
    private long _globalDirGeneration;
    private long _lastStreamingActivityTicks = Environment.TickCount64;
    private int _activeStreamingPushers;
    private long _nextHandleId;
    private int _committingWrites;
    private int _pendingFlushing;
    private int _disposed;

    public VaultDokanOperations(IVaultBackend vault, string displayName, CancellationToken stop, string vaultId = "",
        Func<CancellationToken, Task<(long Total, long Free)?>>? quotaProvider = null,
        Action<string?>? notifyDirectoryUpdated = null)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _volumeLabel = SanitizeVolumeLabel(displayName);
        _stop = stop;
        _vaultId = vaultId ?? "";
        _quotaProvider = quotaProvider;
        _notifyDirectoryUpdated = notifyDirectoryUpdated;
        _streamingControl = new StreamingControl(
            _streamingSlots,
            () => Volatile.Write(ref _lastStreamingActivityTicks, Environment.TickCount64),
            () => Volatile.Read(ref _lastStreamingActivityTicks),
            () => StreamingStallTimeoutMs,
            () => Interlocked.Increment(ref _activeStreamingPushers),
            () => Interlocked.Decrement(ref _activeStreamingPushers),
            () => Volatile.Read(ref _activeStreamingPushers));
        TriggerQuotaRefreshIfNeeded();
    }

    /// <summary>Maximum total plaintext bytes buffered in RAM for failed Cleanup retries (default 64 MiB; overridable in tests).</summary>
    internal long MaxPendingSaveBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Whether any failed Cleanup RAM edits are currently queued for retry.</summary>
    internal bool HasPendingSaves { get { lock (_pendingSavesLock) return _pendingSaves.Count > 0; } }

    /// <summary>Number of queued pending RAM saves (for tests).</summary>
    internal int PendingSaveCount { get { lock (_pendingSavesLock) return _pendingSaves.Count; } }

    /// <summary>Total plaintext bytes currently held in the pending RAM save queue (for tests).</summary>
    internal long PendingSaveBytes { get { lock (_pendingSavesLock) return _pendingSaveBytes; } }

    /// <summary>Returns references to the plaintext buffers currently held in the pending RAM save queue (for zeroing tests).</summary>
    internal byte[][] SnapshotPendingSaveBuffersForTesting() { lock (_pendingSavesLock) return _pendingSaves.Select(static p => p.Plaintext).ToArray(); }

    /// <summary>Maximum idle stall time (ms) while waiting for all 4 streaming slots before failing with InsufficientResources (overridable in tests).</summary>
    internal int StreamingStallTimeoutMs { get; set; } = 15_000;

    /// <summary>Directory listing cache TTL (ms), overridable in tests to verify TTL expiry deterministically.</summary>
    internal long CacheTtlMs { get; set; } = (long)CacheTtl.TotalMilliseconds;

    /// <summary>Whether any write sessions or pending-save flushes are actively moving data.</summary>
    internal bool HasActiveWrites =>
        Volatile.Read(ref _committingWrites) > 0
        || Volatile.Read(ref _pendingFlushing) > 0
        || _activeWrites.Values.Any(static s => !s.IsFaulted && (s.IsDirty || s.IsStreaming));

    /// <summary>O(1) in-memory check for any open data/delete file handle or active write matching <paramref name="vaultRelativePath"/> (zero Drive API calls).</summary>
    internal FileInUseInfo? FindFileInUse(char? letter, string? vaultRelativePath)
    {
        var target = string.IsNullOrEmpty(vaultRelativePath)
            ? null
            : vaultRelativePath.Replace('\\', '/').Trim('/');
        var prefix = target is { Length: > 0 } ? target + "/" : null;

        bool Matches(string path)
        {
            if (path.Length == 0) return false;
            if (target is null || target.Length == 0) return true;
            return path.Equals(target, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(prefix!, StringComparison.OrdinalIgnoreCase);
        }

        string? matchedPath = null;
        foreach (var (writePath, session) in _activeWrites)
        {
            if (session.IsFaulted || !string.Equals(writePath, session.CurrentVaultPath, StringComparison.Ordinal))
                continue;
            if (Matches(writePath))
            {
                matchedPath = writePath;
                break;
            }
        }
        if (matchedPath is null)
        {
            lock (_activeWritesLock)
            {
                foreach (var move in _movesInFlight)
                {
                    if (Matches(move.OldPath))
                    {
                        matchedPath = move.OldPath;
                        break;
                    }
                    if (Matches(move.NewPath))
                    {
                        matchedPath = move.NewPath;
                        break;
                    }
                }
            }
        }
        if (matchedPath is null)
        {
            foreach (var handle in _openHandles.Values)
            {
                if (handle.IsDirectory || handle.IsCleanedUp || !handle.HasDataOrDeleteAccess) continue;
                var path = handle.VaultPath;
                if (Matches(path))
                {
                    matchedPath = path;
                    break;
                }
            }
        }
        if (matchedPath is null) return null;
        var fullPath = letter is { } c
            ? $"{char.ToUpperInvariant(c)}:\\{matchedPath.Replace('/', '\\')}"
            : matchedPath.Replace('/', '\\');
        return new FileInUseInfo(fullPath, LeafName(matchedPath), AppName: null);
    }

    /// <summary>
    /// D1 (R3-37): Grows a plaintext <see cref="MemoryStream"/> explicitly so the old backing array is copied into
    /// the new buffer and zeroed with <see cref="CryptographicOperations.ZeroMemory"/> before disposal instead of
    /// leaving plaintext in an orphaned array during <see cref="MemoryStream"/> reallocation.
    /// </summary>
    internal static MemoryStream EnsureRamCapacityZeroingOld(MemoryStream stream, long requiredLength)
    {
        if (requiredLength <= stream.Capacity) return stream;
        var required = checked((int)requiredLength);
        long doubled = Math.Max(4096L, (long)stream.Capacity * 2L);
        if (required <= RamBufferThreshold && doubled > RamBufferThreshold)
            doubled = RamBufferThreshold;
        var nextCapacity = checked((int)Math.Max(required, doubled));
        var next = new MemoryStream(nextCapacity);
        var existingLength = checked((int)stream.Length);
        var prevPos = stream.Position;
        if (existingLength > 0)
        {
            if (stream.TryGetBuffer(out var seg) && seg.Array is not null)
            {
                next.Write(seg.Array, seg.Offset, existingLength);
            }
            else
            {
                stream.Position = 0;
                stream.CopyTo(next);
            }
        }
        next.Position = Math.Min(prevPos, next.Length);
        ZeroAndDisposeMemoryStream(stream);
        return next;
    }

    internal static void SetMemoryStreamLengthZeroingTail(MemoryStream stream, long newLength)
    {
        if (newLength < stream.Length && stream.TryGetBuffer(out var segment) && segment.Array is not null)
        {
            var start = checked((int)newLength);
            var end = Math.Min(stream.Capacity, segment.Array.Length - segment.Offset);
            if (end > start)
                CryptographicOperations.ZeroMemory(segment.Array.AsSpan(segment.Offset + start, end - start));
        }
        stream.SetLength(newLength);
    }

    internal static void ZeroAndDisposeMemoryStream(MemoryStream? stream)
    {
        if (stream is null) return;
        if (stream.TryGetBuffer(out var segment) && segment.Array is not null)
        {
            var wipeLen = Math.Min(stream.Capacity, segment.Array.Length - segment.Offset);
            if (wipeLen > 0)
                CryptographicOperations.ZeroMemory(segment.Array.AsSpan(segment.Offset, wipeLen));
        }
        stream.Dispose();
    }

    /// <summary>Number of backend directory list calls executed (for verifying cache hit / fast-reject behavior in tests).</summary>
    internal int DirectoryListCalls => Volatile.Read(ref _directoryListCalls);
    private int _directoryListCalls;

    private static string SanitizeVolumeLabel(string displayName)
    {
        var clean = (displayName ?? "").Trim();
        if (clean.Length == 0) return AppBrand.Name;
        return clean.Length > 32 ? clean[..32] : clean;
    }

    private T Sync<T>(Func<CancellationToken, Task<T>> work)
    {
        if (SynchronizationContext.Current is not null)
            return Task.Run(() => work(_stop), _stop).GetAwaiter().GetResult();
        return work(_stop).GetAwaiter().GetResult();
    }

    private void Sync(Func<CancellationToken, Task> work)
    {
        if (SynchronizationContext.Current is not null)
            Task.Run(() => work(_stop), _stop).GetAwaiter().GetResult();
        else
            work(_stop).GetAwaiter().GetResult();
    }

    private const int MaxDirCacheEntries = 4096;

    internal static string ToVaultPath(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return "";
        var trimmed = fileName.Trim('\\', '/');
        return trimmed.Length == 0 ? "" : DriveNameCodec.NormalizePath(trimmed);
    }

    private static (string Parent, string Name) SplitParent(string vaultPath)
    {
        var slash = vaultPath.LastIndexOf('/');
        return slash < 0 ? ("", vaultPath) : (vaultPath[..slash], vaultPath[(slash + 1)..]);
    }

    private static string LeafName(string vaultPath)
    {
        var slash = vaultPath.LastIndexOf('/');
        return slash < 0 ? vaultPath : vaultPath[(slash + 1)..];
    }

    private static string CombineCanonical(string parent, string name) =>
        parent.Length == 0 ? name : parent + "/" + name;

    private static bool AreSameFileIdentity(VaultEntry? a, VaultEntry? b)
    {
        var hasA = a?.ObjectId is { Length: > 0 };
        var hasB = b?.ObjectId is { Length: > 0 };
        if (hasA && hasB)
            return string.Equals(a!.ObjectId, b!.ObjectId, StringComparison.Ordinal);
        return hasA == hasB;
    }

    private static bool SamePeerFile(string pathA, VaultEntry? entryA, string pathB, VaultEntry? entryB) =>
        ParentOrdinalLeafIgnoreCaseComparer.Instance.Equals(pathA, pathB)
        && AreSameFileIdentity(entryA, entryB);

    private static bool IsStrictDescendantOrdinal(string path, string ancestor) =>
        ancestor.Length > 0
        && path.Length > ancestor.Length
        && path[ancestor.Length] == '/'
        && path.StartsWith(ancestor, StringComparison.Ordinal);

    private static bool PathsOverlap(string a, string b) =>
        ParentOrdinalLeafIgnoreCaseComparer.Instance.Equals(a, b)
        || IsStrictDescendantOrdinal(a, b)
        || IsStrictDescendantOrdinal(b, a);

    private bool HasConflictingActiveWriteLocked(string targetPath, VaultEntry? targetEntry, WriteSession? ignoreSession = null)
    {
        if (_activeWrites.TryGetValue(targetPath, out var exact) && !ReferenceEquals(exact, ignoreSession))
            return true;
        foreach (var (writePath, active) in _activeWrites)
        {
            if (ReferenceEquals(active, ignoreSession)) continue;
            if (!ParentOrdinalLeafIgnoreCaseComparer.Instance.Equals(writePath, targetPath)) continue;
            if (targetEntry is not null)
            {
                if (SamePeerFile(targetPath, targetEntry, active.CurrentVaultPath, active.ExpectedEntry))
                    return true;
                continue;
            }
            return true;
        }
        return false;
    }

    private WriteSession? FindPeerActiveWriteLocked(string targetPath, VaultEntry? targetEntry, WriteSession? ignoreSession = null)
    {
        if (_activeWrites.TryGetValue(targetPath, out var exact)
            && !ReferenceEquals(exact, ignoreSession)
            && string.Equals(targetPath, exact.CurrentVaultPath, StringComparison.Ordinal)
            && !(targetEntry?.ObjectId is { Length: > 0 } idA
                && exact.ExpectedEntry?.ObjectId is { Length: > 0 } idB
                && !string.Equals(idA, idB, StringComparison.Ordinal)))
        {
            return exact;
        }
        foreach (var (_, active) in _activeWrites)
        {
            if (!ReferenceEquals(active, ignoreSession)
                && SamePeerFile(targetPath, targetEntry, active.CurrentVaultPath, active.ExpectedEntry))
            {
                return active;
            }
        }
        return null;
    }

    private WriteSession? FindVisibleActiveWriteForLookup(string canonicalLookupPath, out bool exactOrdinalMatch, out bool hasMultipleCaseMatches)
    {
        hasMultipleCaseMatches = false;
        if (_activeWrites.TryGetValue(canonicalLookupPath, out var exact)
            && IsVisibleActiveWrite(exact)
            && string.Equals(canonicalLookupPath, exact.CurrentVaultPath, StringComparison.Ordinal))
        {
            exactOrdinalMatch = true;
            return exact;
        }
        WriteSession? found = null;
        foreach (var (writePath, session) in _activeWrites)
        {
            if (IsVisibleActiveWrite(session)
                && string.Equals(writePath, session.CurrentVaultPath, StringComparison.Ordinal)
                && ParentOrdinalLeafIgnoreCaseComparer.Instance.Equals(canonicalLookupPath, session.CurrentVaultPath))
            {
                if (found is not null)
                {
                    hasMultipleCaseMatches = true;
                    break;
                }
                found = session;
            }
        }
        exactOrdinalMatch = false;
        return found;
    }

    private bool IsBlockedByMoveInFlightLocked(string vaultPath, MoveReservation? ignore = null)
    {
        if (vaultPath.Length == 0) return false;
        foreach (var move in _movesInFlight)
        {
            if (ReferenceEquals(move, ignore)) continue;
            if (PathsOverlap(vaultPath, move.OldPath) || PathsOverlap(vaultPath, move.NewPath))
                return true;
        }
        return false;
    }

    private bool IsValidLeafName(string vaultPath, bool requireCanonical = true)
    {
        var leaf = LeafName(vaultPath);
        if (leaf.Length == 0) return false;
        try
        {
            VaultFileNames.Validate(leaf);
            return !requireCanonical || _vault is not PassthroughDriveBackend || DriveNameCodec.IsCanonicalWindowsName(leaf);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private void BumpDirGenerationLocked(string dirPath)
    {
        if (_dirGeneration.Count >= MaxDirCacheEntries && !_dirGeneration.ContainsKey(dirPath))
        {
            _globalDirGeneration++;
            _dirGeneration.Clear();
        }
        _dirGeneration[dirPath] = (_dirGeneration.TryGetValue(dirPath, out var current) ? current : 0L) + 1L;
    }

    private long CurrentDirGenerationLocked(string dirPath) =>
        _dirGeneration.TryGetValue(dirPath, out var gen) ? gen : 0L;

    internal void InvalidateAllDirectories()
    {
        lock (_dirCacheSync)
        {
            _globalDirGeneration++;
            _dirCache.Clear();
        }
    }

    internal void InvalidateDirectory(string dirPath)
    {
        var normalized = DriveNameCodec.NormalizePath(dirPath is "." ? "" : dirPath);
        lock (_dirCacheSync)
        {
            BumpDirGenerationLocked(normalized);
            if (!_dirCache.Remove(normalized))
            {
                foreach (var key in _dirCache.Keys.ToArray())
                {
                    if (key.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        BumpDirGenerationLocked(key);
                        _dirCache.Remove(key);
                    }
                }
            }
        }
    }

    internal void InvalidateSubtree(string dirPath)
    {
        var normalized = DriveNameCodec.NormalizePath(dirPath is "." ? "" : dirPath);
        lock (_dirCacheSync)
        {
            _globalDirGeneration++;
            if (normalized.Length == 0)
            {
                _dirCache.Clear();
                return;
            }
            BumpDirGenerationLocked(normalized);
            var prefix = normalized + "/";
            var matchedOrdinal = false;
            foreach (var key in _dirCache.Keys.ToArray())
            {
                if (key.Equals(normalized, StringComparison.Ordinal) || key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    BumpDirGenerationLocked(key);
                    _dirCache.Remove(key);
                    matchedOrdinal = true;
                }
            }
            if (!matchedOrdinal)
            {
                foreach (var key in _dirCache.Keys.ToArray())
                {
                    if (key.Equals(normalized, StringComparison.OrdinalIgnoreCase) || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        BumpDirGenerationLocked(key);
                        _dirCache.Remove(key);
                    }
                }
            }
        }
    }

    private bool HasValidCachedDirectory(string dirPath)
    {
        lock (_dirCacheSync)
            return _dirCache.TryGetValue(dirPath, out var cached) && Environment.TickCount64 < cached.ExpiresAtTicks;
    }

    private bool TryResolveCachedDirKeyLocked(string dir, out string actualKey, out bool ambiguousCaseMatch)
    {
        ambiguousCaseMatch = false;
        if (_dirCache.ContainsKey(dir))
        {
            actualKey = dir;
            return true;
        }
        string? singleMatch = null;
        foreach (var key in _dirCache.Keys)
        {
            if (key.Equals(dir, StringComparison.OrdinalIgnoreCase))
            {
                if (singleMatch is not null)
                {
                    ambiguousCaseMatch = true;
                    actualKey = dir;
                    return false;
                }
                singleMatch = key;
            }
        }
        if (singleMatch is not null)
        {
            actualKey = singleMatch;
            return true;
        }
        actualKey = dir;
        return false;
    }

    private bool DirectoryHasCaseCollision(string parentDir)
    {
        var dir = DriveNameCodec.NormalizePath(parentDir is "." ? "" : parentDir);
        lock (_dirCacheSync)
        {
            if (TryResolveCachedDirKeyLocked(dir, out var key, out var ambiguous))
                return _dirCache.TryGetValue(key, out var cached) && cached.HasCaseCollision;
            return ambiguous;
        }
    }

    private bool DirectoryHasCollisionOrDisambiguation(string dirPath, string movedPath)
    {
        if (movedPath.Contains(" (~", StringComparison.Ordinal))
            return true;
        var dir = DriveNameCodec.NormalizePath(dirPath is "." ? "" : dirPath);
        lock (_dirCacheSync)
        {
            if (!_dirCache.TryGetValue(dir, out var cached) || Environment.TickCount64 >= cached.ExpiresAtTicks)
                return false;
            if (cached.HasCaseCollision)
                return true;
            foreach (var entry in cached.ByName.Values)
            {
                if (LeafName(entry.Path).Contains(" (~", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }

    private void UpsertCachedEntry(string parentDir, VaultEntry entry)
    {
        var dir = DriveNameCodec.NormalizePath(parentDir is "." ? "" : parentDir);
        var name = LeafName(entry.Path);
        lock (_dirCacheSync)
        {
            BumpDirGenerationLocked(dir);
            if (name.Length == 0) return;
            if (_dirCache.TryGetValue(dir, out var cached) && Environment.TickCount64 < cached.ExpiresAtTicks)
            {
                if (cached.HasCaseCollision)
                {
                    _dirCache.Remove(dir);
                    return;
                }
                var copy = new Dictionary<string, VaultEntry>(cached.ByName, StringComparer.OrdinalIgnoreCase);
                string? oldExactKey = null;
                if (copy.TryGetValue(name, out var existing))
                {
                    oldExactKey = LeafName(existing.Path);
                    if (!string.Equals(oldExactKey, name, StringComparison.Ordinal)
                        && !AreSameFileIdentity(existing, entry))
                    {
                        _dirCache.Remove(dir);
                        return;
                    }
                }
                copy.Remove(name);
                copy[name] = entry;

                var exactCopy = new Dictionary<string, VaultEntry>(cached.ByExactName, StringComparer.Ordinal);
                if (oldExactKey is { Length: > 0 } && !string.Equals(oldExactKey, name, StringComparison.Ordinal))
                    exactCopy.Remove(oldExactKey);
                foreach (var k in exactCopy.Keys.Where(k => !string.Equals(k, name, StringComparison.Ordinal) && string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToArray())
                {
                    if (!AreSameFileIdentity(exactCopy[k], entry))
                    {
                        _dirCache.Remove(dir);
                        return;
                    }
                    exactCopy.Remove(k);
                }
                exactCopy[name] = entry;
                _dirCache[dir] = new CachedDir(cached.ExpiresAtTicks, copy, exactCopy, HasCaseCollision: false);
            }
        }
    }

    private void RemoveCachedEntry(string parentDir, string entryVaultPath)
    {
        var dir = DriveNameCodec.NormalizePath(parentDir is "." ? "" : parentDir);
        var name = LeafName(entryVaultPath);
        lock (_dirCacheSync)
        {
            BumpDirGenerationLocked(dir);
            if (name.Length == 0) return;
            if (_dirCache.TryGetValue(dir, out var cached) && Environment.TickCount64 < cached.ExpiresAtTicks)
            {
                if (cached.HasCaseCollision)
                {
                    _dirCache.Remove(dir);
                    return;
                }
                if (cached.ByName.TryGetValue(name, out var existing))
                {
                    var copy = new Dictionary<string, VaultEntry>(cached.ByName, StringComparer.OrdinalIgnoreCase);
                    copy.Remove(name);
                    var exactCopy = new Dictionary<string, VaultEntry>(cached.ByExactName, StringComparer.Ordinal);
                    exactCopy.Remove(name);
                    var oldExactKey = LeafName(existing.Path);
                    if (oldExactKey.Length > 0) exactCopy.Remove(oldExactKey);
                    _dirCache[dir] = new CachedDir(cached.ExpiresAtTicks, copy, exactCopy, HasCaseCollision: false);
                }
            }
        }
    }

    private void SeedEmptyDirectoryCache(string dirPath)
    {
        var dir = DriveNameCodec.NormalizePath(dirPath is "." ? "" : dirPath);
        var fresh = new CachedDir(
            Environment.TickCount64 + CacheTtlMs,
            new Dictionary<string, VaultEntry>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, VaultEntry>(StringComparer.Ordinal),
            HasCaseCollision: false);
        lock (_dirCacheSync)
        {
            BumpDirGenerationLocked(dir);
            _dirCache[dir] = fresh;
        }
    }

    private async Task<CachedDir> GetDirectoryAsync(string dirPath, CancellationToken ct)
    {
        lock (_dirCacheSync)
        {
            if (_dirCache.TryGetValue(dirPath, out var cached) && Environment.TickCount64 < cached.ExpiresAtTicks)
                return cached;
        }

        if (_dirLocks.Count >= MaxDirCacheEntries && !_dirLocks.ContainsKey(dirPath))
        {
            foreach (var key in _dirLocks.Keys.ToArray())
            {
                if (_dirLocks.Count < MaxDirCacheEntries) break;
                if (_dirLocks.TryGetValue(key, out var candidate) && candidate.CurrentCount == 1)
                    _dirLocks.TryRemove(new KeyValuePair<string, SemaphoreSlim>(key, candidate));
            }
        }
        var gate = _dirLocks.GetOrAdd(dirPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long globalGenBefore;
            long genBefore;
            lock (_dirCacheSync)
            {
                if (_dirCache.TryGetValue(dirPath, out var cached) && Environment.TickCount64 < cached.ExpiresAtTicks)
                    return cached;
                globalGenBefore = _globalDirGeneration;
                genBefore = CurrentDirGenerationLocked(dirPath);
            }

            Interlocked.Increment(ref _directoryListCalls);
            var children = await _vault.ListChildrenAsync(dirPath, ct).ConfigureAwait(false);
            var map = new Dictionary<string, VaultEntry>(children.Count, StringComparer.OrdinalIgnoreCase);
            var exactMap = new Dictionary<string, VaultEntry>(children.Count, StringComparer.Ordinal);
            var hasCaseCollision = false;
            HashSet<string>? collidingNames = null;
            foreach (var child in children)
            {
                var name = LeafName(child.Path);
                if (name.Length == 0) continue;
                if (exactMap.TryAdd(name, child))
                {
                    if (!map.TryAdd(name, child))
                    {
                        hasCaseCollision = true;
                        (collidingNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(name);
                    }
                }
                else
                {
                    exactMap[name] = child;
                    map.Remove(name);
                    map[name] = child;
                }
            }
            var fresh = new CachedDir(Environment.TickCount64 + CacheTtlMs, map, exactMap, hasCaseCollision, collidingNames);
            lock (_dirCacheSync)
            {
                if (_globalDirGeneration == globalGenBefore && CurrentDirGenerationLocked(dirPath) == genBefore)
                {
                    if (_dirCache.Count >= MaxDirCacheEntries && !_dirCache.ContainsKey(dirPath))
                    {
                        var nowTicks = Environment.TickCount64;
                        foreach (var expired in _dirCache.Where(kv => nowTicks >= kv.Value.ExpiresAtTicks).Select(kv => kv.Key).ToArray())
                            _dirCache.Remove(expired);
                        if (_dirCache.Count >= MaxDirCacheEntries)
                            _dirCache.Clear();
                    }
                    _dirCache[dirPath] = fresh;
                    return fresh;
                }
                if (_dirCache.TryGetValue(dirPath, out var newer) && Environment.TickCount64 < newer.ExpiresAtTicks)
                    return newer;
                return fresh;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Resolves a vault path strictly through the in-memory directory cache so missing files (e.g. desktop.ini,
    /// Thumbs.db, autorun.inf) are rejected in O(1) with 0 extra Drive API calls once the parent directory is cached.
    /// </summary>
    private async Task<(VaultEntry? Entry, bool ParentExists, string CanonicalParent)> LookupEntryAsync(string vaultPath, CancellationToken ct)
    {
        if (vaultPath.Length == 0)
            return (new VaultEntry("", true, 0, _mountedUtc), true, "");

        var (parent, name) = SplitParent(vaultPath);
        var canonicalParent = parent;
        if (parent.Length > 0 && !HasValidCachedDirectory(parent))
        {
            var (parentEntry, _, _) = await LookupEntryAsync(parent, ct).ConfigureAwait(false);
            if (parentEntry is null || !parentEntry.IsDirectory)
                return (null, false, "");
            canonicalParent = parentEntry.Path;
        }

        var canonicalLookupPath = CombineCanonical(canonicalParent, name);
        var activeWrite = FindVisibleActiveWriteForLookup(canonicalLookupPath, out var exactOrdinal, out var hasMultipleCaseMatches);
        if (activeWrite is not null)
        {
            if (exactOrdinal)
            {
                var expected = activeWrite.ExpectedEntry;
                return (new VaultEntry(activeWrite.CurrentVaultPath, false, activeWrite.CurrentLength, activeWrite.EffectiveLastWriteUtc, expected?.Revision, expected?.ObjectId), true, canonicalParent);
            }
            var cachedOrFreshDir = await GetDirectoryAsync(canonicalParent, ct).ConfigureAwait(false);
            if (cachedOrFreshDir.ByExactName.TryGetValue(name, out var exactSibling))
                return (exactSibling, true, canonicalParent);
            if (hasMultipleCaseMatches
                || cachedOrFreshDir.CollidingNames?.Contains(name) == true
                || (cachedOrFreshDir.ByName.TryGetValue(name, out var ciOther)
                    && !string.Equals(LeafName(ciOther.Path), LeafName(activeWrite.CurrentVaultPath), StringComparison.Ordinal)))
            {
                return (null, true, canonicalParent);
            }
            var expectedCase = activeWrite.ExpectedEntry;
            return (new VaultEntry(activeWrite.CurrentVaultPath, false, activeWrite.CurrentLength, activeWrite.EffectiveLastWriteUtc, expectedCase?.Revision, expectedCase?.ObjectId), true, canonicalParent);
        }

        var dir = await GetDirectoryAsync(canonicalParent, ct).ConfigureAwait(false);
        if (dir.ByExactName.TryGetValue(name, out var exactEntry))
            return (exactEntry, true, canonicalParent);
        if (dir.CollidingNames?.Contains(name) == true)
            return (null, true, canonicalParent);
        return dir.ByName.TryGetValue(name, out var entry) ? (entry, true, canonicalParent) : (null, true, canonicalParent);
    }

    private static bool IsVisibleActiveWrite(WriteSession session) =>
        !session.IsFaulted && (session.ExistedInVault || session.IsDirty || session.IsStreaming || session.HasPreSizedReservation);

    private static Task<T> WithTimeoutHeartbeatAsync<T>(IDokanFileInfo info, Func<Task<T>> work)
    {
        var task = work();
        return task.IsCompleted ? task : AwaitWithHeartbeatAsync(info, task);
    }

    private static Task WithTimeoutHeartbeatAsync(IDokanFileInfo info, Func<Task> work) =>
        WithTimeoutHeartbeatAsync(info, async () => { await work().ConfigureAwait(false); return true; });

    private static async Task<T> AwaitWithHeartbeatAsync<T>(IDokanFileInfo info, Task<T> task)
    {
        var gate = new object();
        var stopped = false;
        var timer = new Timer(_ =>
        {
            lock (gate)
            {
                if (stopped) return;
                try { info.TryResetTimeout(120_000); }
                catch (Exception) { }
            }
        }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            lock (gate) stopped = true;
            await timer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private string? LookupCachedDirectoryObjectId(string dirPath)
    {
        if (dirPath.Length == 0) return null;
        var (grandParent, dirName) = SplitParent(dirPath);
        lock (_dirCacheSync)
        {
            if (_dirCache.TryGetValue(grandParent, out var cached) && Environment.TickCount64 < cached.ExpiresAtTicks)
            {
                if (cached.ByExactName.TryGetValue(dirName, out var exact) && exact.IsDirectory && !string.IsNullOrEmpty(exact.ObjectId))
                    return exact.ObjectId;
                if (cached.CollidingNames?.Contains(dirName) != true
                    && cached.ByName.TryGetValue(dirName, out var ci) && ci.IsDirectory && !string.IsNullOrEmpty(ci.ObjectId))
                    return ci.ObjectId;
            }
        }
        var normalized = DriveNameCodec.NormalizePath(dirPath);
        if (_vault.Index.Entries.TryGetValue(normalized, out var indexed)
            && string.Equals(indexed.Path, normalized, StringComparison.Ordinal)
            && indexed.IsDirectory
            && !string.IsNullOrEmpty(indexed.ObjectId))
            return indexed.ObjectId;
        return null;
    }

    private FileHandle RegisterHandle(string vaultPath, bool isDirectory, long fileSize, DateTime modifiedUtc, bool existedInVault, VaultEntry? expectedEntry = null, WriteSession? writeSession = null, bool hasDataOrDeleteAccess = false, string? expectedParentObjectId = null)
    {
        var id = Interlocked.Increment(ref _nextHandleId);
        var handle = new FileHandle(id, _vault, vaultPath, isDirectory, fileSize, modifiedUtc, existedInVault, _stop, expectedEntry, writeSession, hasDataOrDeleteAccess, expectedParentObjectId);
        _openHandles[id] = handle;
        return handle;
    }

    private NtStatus MapError(Exception error, string redactedContext)
    {
        if (Cancellation.IsRequested(error, _stop)) return DokanResult.Unsuccessful;
        return error switch
        {
            StreamingSlotsExhaustedException => StatusInsufficientResources,
            OperationCanceledException => DokanResult.Unsuccessful,
            Google.DriveLimitException limit when string.Equals(limit.Reason, "storageQuotaExceeded", StringComparison.OrdinalIgnoreCase) => LogAndReturn(DokanResult.DiskFull, error, redactedContext),
            StorageConflictException or StorageFileChangedException => DokanResult.SharingViolation,
            FileNotFoundException => DokanResult.FileNotFound,
            DirectoryNotFoundException => DokanResult.PathNotFound,
            UnauthorizedAccessException => DokanResult.AccessDenied,
            NotSupportedException or NotImplementedException => DokanResult.NotImplemented,
            ArgumentException => DokanResult.InvalidName,
            IOException => LogAndReturn(DokanResult.Error, error, redactedContext),
            _ => LogAndReturn(DokanResult.InternalError, error, redactedContext)
        };
    }

    private static NtStatus LogAndReturn(NtStatus status, Exception error, string redactedContext)
    {
        Console.Error.WriteLine($"Virtual USB drive operation failed ({AppLog.Redacted(redactedContext)}): {AppLog.Describe(error)}");
        return status;
    }

    private byte[] GetSyntheticVolumeIconBytes() =>
        LazyInitializer.EnsureInitialized(ref _syntheticVolumeIconBytes, AppIcon.ReadIconBytes);

    private bool TryGetSyntheticVolumeFile(string vaultPath, out string canonicalName, out byte[] content)
    {
        if (vaultPath.Equals(SyntheticAutorunFileName, StringComparison.OrdinalIgnoreCase))
        {
            canonicalName = SyntheticAutorunFileName;
            content = SyntheticAutorunBytes;
            return true;
        }
        if (vaultPath.Equals(SyntheticVolumeIconFileName, StringComparison.OrdinalIgnoreCase))
        {
            canonicalName = SyntheticVolumeIconFileName;
            content = GetSyntheticVolumeIconBytes();
            return true;
        }
        canonicalName = "";
        content = [];
        return false;
    }

    private static int ReadSyntheticBytes(byte[] content, long offset, byte[] buffer)
    {
        if (offset >= content.Length || buffer.Length == 0)
            return 0;
        var count = (int)Math.Min(buffer.Length, content.Length - offset);
        Buffer.BlockCopy(content, (int)offset, buffer, 0, count);
        return count;
    }

    private FileInformation MakeSyntheticFileInfo(string name, long length) => new()
    {
        FileName = name,
        Attributes = SyntheticFileAttributes,
        CreationTime = _mountedUtc,
        LastAccessTime = _mountedUtc,
        LastWriteTime = _mountedUtc,
        Length = length
    };

    // ---------------------------------------------------------------- IDokanOperations

    public NtStatus CreateFile(string fileName, DokanFileAccess access, FileShare share, FileMode mode, FileOptions options, FileAttributes attributes, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (fileName.Contains(':'))
            return DokanResult.FileNotFound;

        try
        {
            var vaultPath = ToVaultPath(fileName);
            if (vaultPath.Length == 0)
            {
                if (mode == FileMode.CreateNew) return DokanResult.FileExists;
                info.IsDirectory = true;
                info.Context = RegisterHandle("", isDirectory: true, 0, _mountedUtc, existedInVault: true);
                return DokanResult.Success;
            }

            return Sync(ct => CreateFileAsync(vaultPath, access, mode, options, info, ct));
        }
        catch (Exception error)
        {
            return MapError(error, fileName);
        }
    }

    private async Task<NtStatus> CreateFileAsync(string vaultPath, DokanFileAccess access, FileMode mode, FileOptions options, IDokanFileInfo info, CancellationToken ct)
    {
        var (entry, parentExists, canonicalParent) = await LookupEntryAsync(vaultPath, ct).ConfigureAwait(false);
        if (!parentExists)
            return DokanResult.PathNotFound;
        var canonicalVaultPath = CombineCanonical(canonicalParent, LeafName(vaultPath));

        if (entry is null && TryGetSyntheticVolumeFile(vaultPath, out var syntheticName, out var syntheticBytes))
        {
            if (mode == FileMode.CreateNew)
                return NtStatus.ObjectNameCollision;
            if (info.IsDirectory)
                return DokanResult.NotADirectory;
            var syntheticWantsModify = (access & (DokanFileAccess.WriteData | DokanFileAccess.AppendData
                | DokanFileAccess.GenericWrite | DokanFileAccess.GenericAll
                | DokanFileAccess.Delete | DokanFileAccess.WriteAttributes | DokanFileAccess.WriteExtendedAttributes)) != 0;
            var syntheticDeleteOnClose = (options & FileOptions.DeleteOnClose) != 0;
            if (syntheticWantsModify || syntheticDeleteOnClose || mode is FileMode.Create or FileMode.Truncate or FileMode.Append)
                return DokanResult.AccessDenied;
            if (mode is not (FileMode.Open or FileMode.OpenOrCreate))
                return DokanResult.AccessDenied;
            info.Context = new SyntheticVolumeFileHandle(syntheticName, syntheticBytes);
            return mode == FileMode.OpenOrCreate ? DokanResult.AlreadyExists : DokanResult.Success;
        }

        if (info.IsDirectory)
        {
            switch (mode)
            {
                case FileMode.CreateNew:
                    return entry is not null ? DokanResult.FileExists : await CreateDirectoryAsync(canonicalVaultPath, canonicalParent, info, ct).ConfigureAwait(false);

                case FileMode.Open:
                    if (entry is null) return DokanResult.PathNotFound;
                    if (!entry.IsDirectory) return DokanResult.NotADirectory;
                    var openedDirEntry = await BindDirectoryEntryAsync(entry, ct).ConfigureAwait(false);
                    info.Context = RegisterHandle(openedDirEntry.Path, isDirectory: true, 0, openedDirEntry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: openedDirEntry);
                    return DokanResult.Success;

                case FileMode.OpenOrCreate:
                    if (entry is null) return await CreateDirectoryAsync(canonicalVaultPath, canonicalParent, info, ct).ConfigureAwait(false);
                    if (!entry.IsDirectory) return DokanResult.NotADirectory;
                    var existingDirEntry = await BindDirectoryEntryAsync(entry, ct).ConfigureAwait(false);
                    info.Context = RegisterHandle(existingDirEntry.Path, isDirectory: true, 0, existingDirEntry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: existingDirEntry);
                    return DokanResult.AlreadyExists;

                default:
                    return DokanResult.AccessDenied;
            }
        }

        // Opening an existing directory without FILE_DIRECTORY_FILE (common for Explorer & GetFileAttributes)
        if (entry is { IsDirectory: true })
        {
            if (mode is FileMode.CreateNew or FileMode.Create or FileMode.Truncate)
                return DokanResult.AccessDenied;
            info.IsDirectory = true;
            var implicitDirEntry = await BindDirectoryEntryAsync(entry, ct).ConfigureAwait(false);
            info.Context = RegisterHandle(implicitDirEntry.Path, isDirectory: true, 0, implicitDirEntry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: implicitDirEntry);
            return DokanResult.Success;
        }

        var wantsWrite = (access & (DokanFileAccess.WriteData | DokanFileAccess.AppendData | DokanFileAccess.GenericWrite | DokanFileAccess.GenericAll)) != 0;
        var hasDataOrDeleteAccess = (access & DataOrDeleteAccess) != 0;
        var requestsReadWriteOrDelete = hasDataOrDeleteAccess
            || mode is FileMode.Create or FileMode.CreateNew or FileMode.Truncate;
        var resolvedPath = entry?.Path ?? canonicalVaultPath;
        var expectedParentObjectId = canonicalParent.Length > 0
            ? LookupCachedDirectoryObjectId(canonicalParent) ?? await _vault.DirectoryObjectIdAsync(canonicalParent, ct).ConfigureAwait(false)
            : null;
        var existed = entry is not null;
        var expectedEntry = existed ? entry : null;

        if (existed
            && CloudFilesProvider.IsVirtualDocShortcut(entry!)
            && (wantsWrite || mode is FileMode.Create or FileMode.Truncate or FileMode.CreateNew or FileMode.Append))
        {
            return DokanResult.AccessDenied;
        }

        // Standard Windows exclusive-write sharing: block second reader, writer, or deleter while a write session or move owns the path.
        if (requestsReadWriteOrDelete)
        {
            lock (_activeWritesLock)
            {
                if (IsTakenLocked(null))
                    return DokanResult.SharingViolation;
            }
        }

        switch (mode)
        {
            case FileMode.Open:
                return existed ? OpenExisting(wantsWrite, DokanResult.Success) : DokanResult.FileNotFound;

            case FileMode.CreateNew:
                if (existed) return DokanResult.FileExists;
                return IsValidLeafName(canonicalVaultPath) ? StartNewContent(DokanResult.Success) : NtStatus.ObjectNameInvalid;

            case FileMode.Create:
                return existed || IsValidLeafName(resolvedPath) ? StartNewContent(existed ? DokanResult.AlreadyExists : DokanResult.Success) : NtStatus.ObjectNameInvalid;

            case FileMode.OpenOrCreate:
                if (existed) return OpenExisting(wantsWrite, DokanResult.AlreadyExists);
                return IsValidLeafName(canonicalVaultPath) ? StartNewContent(DokanResult.Success) : NtStatus.ObjectNameInvalid;

            case FileMode.Truncate:
                return existed ? StartNewContent(DokanResult.Success) : DokanResult.FileNotFound;

            case FileMode.Append:
                if (!existed) return IsValidLeafName(canonicalVaultPath) ? StartNewContent(DokanResult.Success) : NtStatus.ObjectNameInvalid;
                return entry!.PlaintextSize > RamBufferThreshold ? DokanResult.NotImplemented : OpenExisting(write: true, DokanResult.AlreadyExists);

            default:
                return DokanResult.AccessDenied;
        }

        bool IsTakenLocked(WriteSession? own) =>
            HasConflictingActiveWriteLocked(resolvedPath, expectedEntry, own) || IsBlockedByMoveInFlightLocked(resolvedPath);

        // The file as it is: registered under the lock that shows its path is still free, so no writer or move slips in between.
        NtStatus OpenExisting(bool write, NtStatus opened)
        {
            WriteSession? session = null;
            if (write)
            {
                session = TryCreateWriteSession(resolvedPath, existedInVault: true, existingSize: entry!.PlaintextSize, dirty: false, expectedEntry: expectedEntry, expectedParentObjectId: expectedParentObjectId);
                if (session is null) return DokanResult.SharingViolation;
            }
            if (!requestsReadWriteOrDelete) return Register();
            lock (_activeWritesLock)
            {
                if (!IsTakenLocked(session)) return Register();
                session?.Dispose();
                return DokanResult.SharingViolation;
            }

            NtStatus Register()
            {
                info.Context = RegisterHandle(resolvedPath, isDirectory: false, entry!.PlaintextSize, entry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: expectedEntry, writeSession: session, hasDataOrDeleteAccess: hasDataOrDeleteAccess, expectedParentObjectId: expectedParentObjectId);
                return opened;
            }
        }

        // Content made anew (a new file, or an existing one emptied): to be sent even when nothing is written.
        NtStatus StartNewContent(NtStatus opened)
        {
            var session = TryCreateWriteSession(resolvedPath, existedInVault: existed, existingSize: 0, dirty: true, expectedEntry: expectedEntry, expectedParentObjectId: expectedParentObjectId);
            if (session is null) return DokanResult.SharingViolation;
            info.Context = RegisterHandle(resolvedPath, isDirectory: false, 0, DateTime.UtcNow, existedInVault: existed, expectedEntry: expectedEntry, writeSession: session, hasDataOrDeleteAccess: hasDataOrDeleteAccess, expectedParentObjectId: expectedParentObjectId);
            return opened;
        }
    }

    private async Task<NtStatus> CreateDirectoryAsync(string path, string parent, IDokanFileInfo info, CancellationToken ct)
    {
        if (!IsValidLeafName(path)) return NtStatus.ObjectNameInvalid;
        lock (_activeWritesLock)
        {
            if (IsBlockedByMoveInFlightLocked(path))
                return DokanResult.SharingViolation;
        }
        await _vault.AddDirectoryAsync(path, ct).ConfigureAwait(false);
        var created = _vault.Index.Entries.TryGetValue(DriveNameCodec.NormalizePath(path), out var indexed)
            ? indexed
            : new VaultEntry(path, true, 0, DateTimeOffset.UtcNow);
        created = await BindDirectoryEntryAsync(created, ct).ConfigureAwait(false);
        UpsertCachedEntry(parent, created);
        SeedEmptyDirectoryCache(created.Path);
        info.Context = RegisterHandle(created.Path, isDirectory: true, 0, created.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: created);
        return DokanResult.Success;
    }

    private async Task<VaultEntry> BindDirectoryEntryAsync(VaultEntry entry, CancellationToken ct)
    {
        if (!entry.IsDirectory || !string.IsNullOrEmpty(entry.ObjectId))
            return entry;
        var id = LookupCachedDirectoryObjectId(entry.Path)
            ?? await _vault.DirectoryObjectIdAsync(entry.Path, ct).ConfigureAwait(false);
        return !string.IsNullOrEmpty(id) ? entry with { ObjectId = id } : entry;
    }

    private WriteSession? TryCreateWriteSession(string vaultPath, bool existedInVault, long existingSize, bool dirty, VaultEntry? expectedEntry, string? expectedParentObjectId = null)
    {
        lock (_activeWritesLock)
        {
            if (IsBlockedByMoveInFlightLocked(vaultPath) || (dirty && HasConflictingActiveWriteLocked(vaultPath, expectedEntry)))
                return null;
            var session = new WriteSession(_vault, vaultPath, existedInVault, existingSize, dirty, expectedEntry, _streamingControl, _stop, expectedParentObjectId);
            if (dirty)
                _activeWrites[vaultPath] = session;
            return session;
        }
    }

    private bool TryClaimActiveWrite(FileHandle handle, WriteSession session)
    {
        lock (_activeWritesLock)
        {
            var vaultPath = handle.VaultPath;
            if (IsBlockedByMoveInFlightLocked(vaultPath))
                return false;
            if (HasConflictingActiveWriteLocked(vaultPath, handle.ExpectedEntry ?? session.ExpectedEntry, ignoreSession: session))
                return false;
            if (!session.CurrentVaultPath.Equals(vaultPath, StringComparison.Ordinal))
                session.UpdatePath(vaultPath, handle.ExpectedParentObjectId);
            _activeWrites[vaultPath] = session;
            return true;
        }
    }

    private void ReleaseActiveWrite(WriteSession session)
    {
        lock (_activeWritesLock)
        {
            foreach (var kv in _activeWrites)
            {
                if (ReferenceEquals(kv.Value, session))
                    _activeWrites.TryRemove(kv);
            }
        }
    }

    public NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
    {
        bytesRead = 0;
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (offset < 0) return DokanResult.InvalidParameter;
        if (buffer.Length == 0) return DokanResult.Success;

        string vaultPath = "";
        try
        {
            if (info.Context is SyntheticVolumeFileHandle syntheticHandle)
            {
                bytesRead = ReadSyntheticBytes(syntheticHandle.Content, offset, buffer);
                return DokanResult.Success;
            }
            vaultPath = ToVaultPath(fileName);
            if (info.Context is FileHandle handle)
            {
                if (handle.IsDirectory) return DokanResult.AccessDenied;
                var (status, count) = Sync(ct => WithTimeoutHeartbeatAsync(info, () => handle.ReadAsync(offset, buffer, ct)));
                bytesRead = count;
                return status;
            }
            if (TryGetSyntheticVolumeFile(vaultPath, out _, out var syntheticBytes))
            {
                var (existingEntry, _, _) = Sync(ct => LookupEntryAsync(vaultPath, ct));
                if (existingEntry is null)
                {
                    bytesRead = ReadSyntheticBytes(syntheticBytes, offset, buffer);
                    return DokanResult.Success;
                }
            }
            // Paging / handleless read fallback: loop until buffer filled or genuine EOF.
            var read = Sync(ct => WithTimeoutHeartbeatAsync(info, async () =>
            {
                var total = 0;
                while (total < buffer.Length)
                {
                    var n = await _vault.ReadRangeAsync(vaultPath, offset + total, buffer.AsMemory(total), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    total += n;
                }
                return total;
            }));
            bytesRead = read;
            return DokanResult.Success;
        }
        catch (Exception error)
        {
            if (error is StorageFileChangedException or StorageConflictException)
            {
                var failedPath = info.Context is FileHandle fh ? fh.VaultPath : vaultPath;
                if (failedPath.Length > 0)
                    InvalidateDirectory(SplitParent(failedPath).Parent);
            }
            return MapError(error, vaultPath);
        }
    }

    public NtStatus WriteFile(string fileName, byte[] buffer, out int bytesWritten, long offset, IDokanFileInfo info)
    {
        bytesWritten = 0;
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (info.Context is not FileHandle handle || handle.IsDirectory)
            return DokanResult.AccessDenied;
        if (handle.IsCleanedUp)
            return handle.WriteSession is not null ? DokanResult.AccessDenied : DokanResult.Success;

        var session = handle.EnsureWriteSession(_streamingControl, _stop);
        if (info.PagingIo && offset < 0) return DokanResult.InvalidParameter;
        var written = 0;
        var status = OnSession(handle, session, info, async ct =>
        {
            ReadOnlyMemory<byte> payload = buffer;
            var effectiveOffset = info.WriteToEndOfFile ? -1L : offset;
            if (info.PagingIo)
            {
                var currentLen = session.CurrentLength;
                if (offset >= currentLen)
                    return DokanResult.Success;
                payload = buffer.AsMemory(0, (int)Math.Min(buffer.Length, currentLen - offset));
                effectiveOffset = offset;
            }

            if (!TryClaimActiveWrite(handle, session))
                return DokanResult.SharingViolation;
            try
            {
                var (writeStatus, writeCount, readyForEagerCommit) = await session.WriteAsync(effectiveOffset, payload, info.PagingIo, ct).ConfigureAwait(false);
                if (writeStatus != DokanResult.Success)
                    return writeStatus;
                if (readyForEagerCommit)
                    await CommitSessionAsync(handle, session, info, keepRamForFurtherWrites: !session.IsStreaming, ct, gateAlreadyHeld: true).ConfigureAwait(false);
                written = writeCount;
                return DokanResult.Success;
            }
            finally
            {
                if (session.HoldsNothing(countReservation: false))
                    ReleaseActiveWrite(session);
            }
        });
        bytesWritten = written;
        return status;
    }

    /// <summary>Runs one request on the handle's session, behind the session's gate; nothing of it once the handle is cleaned up or the session is faulted.</summary>
    private NtStatus OnSession(FileHandle handle, WriteSession session, IDokanFileInfo info, Func<CancellationToken, Task<NtStatus>> work)
    {
        try
        {
            return Sync(ct => WithTimeoutHeartbeatAsync(info, async () =>
            {
                await session.EnterGateAsync(ct).ConfigureAwait(false);
                try
                {
                    if (handle.IsCleanedUp) return DokanResult.AccessDenied;
                    if (session.IsFaulted) return DokanResult.NotImplemented;
                    return await work(ct).ConfigureAwait(false);
                }
                finally
                {
                    session.ExitGate();
                }
            }));
        }
        catch (Exception error)
        {
            return MapError(error, handle.VaultPath);
        }
    }

    private NtStatus ResizeOnSession(FileHandle handle, IDokanFileInfo info, Func<WriteSession, CancellationToken, Task<NtStatus>> resize)
    {
        var session = handle.EnsureWriteSession(_streamingControl, _stop);
        return OnSession(handle, session, info, async ct =>
        {
            if (!TryClaimActiveWrite(handle, session)) return DokanResult.SharingViolation;
            try
            {
                return await resize(session, ct).ConfigureAwait(false);
            }
            finally
            {
                if (session.HoldsNothing(countReservation: true))
                    ReleaseActiveWrite(session);
            }
        });
    }

    public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (length < 0) return DokanResult.InvalidParameter;
        if (info.Context is not FileHandle handle || handle.IsDirectory || handle.IsCleanedUp)
            return DokanResult.AccessDenied;
        return ResizeOnSession(handle, info, (session, ct) => session.SetEndOfFileAsync(length, ct));
    }

    public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (length < 0) return DokanResult.InvalidParameter;
        if (info.Context is SyntheticVolumeFileHandle)
            return DokanResult.AccessDenied;
        if (info.Context is not FileHandle handle || handle.IsDirectory)
            return DokanResult.Success;
        if (handle.IsCleanedUp)
            return DokanResult.AccessDenied;

        return handle.WriteSession is not null || length < handle.CurrentFileSize || length > RamBufferThreshold
            ? ResizeOnSession(handle, info, (session, ct) => session.SetAllocationSizeAsync(length, ct))
            : DokanResult.Success;
    }

    public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info)
    {
        if (info.Context is not FileHandle { WriteSession: { } session } handle) return DokanResult.Success;
        if (handle.IsCleanedUp) return DokanResult.AccessDenied;
        return OnSession(handle, session, info, async ct =>
        {
            try
            {
                // (a file known to be incomplete is never committed by a flush: what came so far is only pushed on)
                var incomplete = session.HasPendingReorderChunks() || session.HasIncompletePreSizedRam() || session.HasIncompletePreSizedStream();
                if (incomplete && !session.IsStreaming)
                    return DokanResult.Success;
                if (!incomplete && session.IsDirty && (!session.IsStreaming || session.HasReachedDeclaredStreamEnd()))
                {
                    await CommitSessionAsync(handle, session, info, keepRamForFurtherWrites: !session.IsStreaming, ct, gateAlreadyHeld: true).ConfigureAwait(false);
                    return DokanResult.Success;
                }
                return await session.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (session.IsFaulted)
                    ReleaseActiveWrite(session);
            }
        });
    }

    private async Task CommitSessionAsync(FileHandle handle, WriteSession session, IDokanFileInfo info, bool keepRamForFurtherWrites, CancellationToken ct, bool gateAlreadyHeld = false)
    {
        if (!gateAlreadyHeld)
            await session.EnterGateAsync(ct).ConfigureAwait(false);
        try
        {
            handle.DisposeReadHandle();
            Interlocked.Increment(ref _committingWrites);
            var committedPath = session.CurrentVaultPath;
            var parent = SplitParent(committedPath).Parent;
            var trackSha256 = HasPendingSaveFor(committedPath);
            try
            {
                var didCommit = await WithTimeoutHeartbeatAsync(info, () => session.CommitAsync(ct, keepRamForFurtherWrites, computeSha256: trackSha256)).ConfigureAwait(false);
                if (!didCommit)
                {
                    if (session.IsFaulted)
                        throw new NotSupportedException("Write session is faulted.");
                    return;
                }
                var committedSha256 = session.ConsumeLastCommittedSha256();
                var normalizedPath = DriveNameCodec.NormalizePath(committedPath);
                var committedEntry = session.ConsumeLastCommittedEntry();
                if (trackSha256)
                    ReconcilePendingSavesAfterCommit(
                        committedPath,
                        committedSha256,
                        committedEntry ?? session.ExpectedEntry ?? handle.ExpectedEntry,
                        session.ExpectedParentObjectId ?? handle.ExpectedParentObjectId);
                if (committedEntry is null
                    && _vault.Index.Entries.TryGetValue(normalizedPath, out var exactIndexed)
                    && !exactIndexed.IsDirectory
                    && string.Equals(exactIndexed.Path, normalizedPath, StringComparison.Ordinal))
                    committedEntry = exactIndexed;
                if (committedEntry is null)
                    committedEntry = await _vault.CurrentFileAsync(committedPath, ct).ConfigureAwait(false);
                if (committedEntry is null)
                {
                    var leafName = SplitParent(committedPath).Name;
                    if (leafName.Length > 0)
                    {
                        var children = await _vault.ListChildrenNowAsync(parent, ct).ConfigureAwait(false);
                        committedEntry = children.FirstOrDefault(e => !e.IsDirectory && string.Equals(SplitParent(e.Path).Name, leafName, StringComparison.Ordinal))
                            ?? children.FirstOrDefault(e => !e.IsDirectory && string.Equals(SplitParent(e.Path).Name, leafName, StringComparison.OrdinalIgnoreCase));
                    }
                }
                if (committedEntry is not null)
                {
                    var preCommitExpected = handle.ExpectedEntry ?? session.ExpectedEntry;
                    var wantUtc = (session.HasExplicitLastWriteUtc ? (DateTime?)session.LastWriteUtc : null) ?? handle.PendingTimestampSyncUtc;
                    session.RecordCommitted(committedEntry);
                    handle.RecordCommitted(committedEntry);
                    foreach (var open in _openHandles.Values)
                    {
                        if (!ReferenceEquals(open, handle)
                            && !open.HasDataOrDeleteAccess
                            && !open.IsDirectory
                            && !open.IsCleanedUp
                            && open.WriteSession is null
                            && !open.HasActiveReadHandle
                            && (SamePeerFile(open.VaultPath, open.ExpectedEntry, committedPath, preCommitExpected)
                                || SamePeerFile(open.VaultPath, open.ExpectedEntry, committedPath, committedEntry)))
                        {
                            open.UpdateCommittedMetadataOnly(committedEntry);
                        }
                    }
                    UpsertCachedEntry(parent, committedEntry);
                    if (wantUtc is { } targetUtc
                        && Math.Abs((committedEntry.ModifiedUtc.UtcDateTime - targetUtc).TotalMilliseconds) >= 1.0)
                    {
                        try
                        {
                            await ApplyPendingTimestampAsync(handle, session, targetUtc, ct).ConfigureAwait(false);
                        }
                        catch (Exception tsErr) when (tsErr is StorageConflictException or FileNotFoundException)
                        {
                            InvalidateDirectory(parent);
                        }
                    }
                }
                else
                {
                    var committedSize = session.CurrentLength;
                    session.RecordCommittedFallback(committedSize);
                    handle.UpdateCommittedSizeFallback(committedSize);
                    InvalidateDirectory(parent);
                }
            }
            catch
            {
                InvalidateDirectory(parent);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _committingWrites);
            }
        }
        finally
        {
            if (!gateAlreadyHeld)
                session.ExitGate();
        }
    }

    private async Task ApplyPendingTimestampAsync(FileHandle handle, WriteSession? session, DateTime utc, CancellationToken ct, WriteSession? cleanPeerActive = null)
    {
        var path = handle.VaultPath;
        if (path.Length == 0) return;
        var preUpdateExpected = handle.ExpectedEntry ?? cleanPeerActive?.ExpectedEntry;
        var expectedRev = preUpdateExpected?.Revision;
        var updated = await _vault.SetModifiedTimeAsync(path, utc, expectedRev, ct).ConfigureAwait(false);
        if (updated is not null)
        {
            handle.RecordCommitted(updated);
            session?.SyncCommittedMetadata(updated);
            handle.ClearPendingTimestampSync(utc);
            var updatePeer = cleanPeerActive is not null && !cleanPeerActive.IsDirty && !cleanPeerActive.IsStreaming && !cleanPeerActive.IsFaulted;
            if (updatePeer)
                cleanPeerActive!.SyncCommittedMetadata(updated);
            foreach (var open in _openHandles.Values)
            {
                if (ReferenceEquals(open, handle) || open.IsDirectory) continue;
                if (updatePeer && ReferenceEquals(open.WriteSession, cleanPeerActive))
                {
                    open.UpdateCommittedMetadataOnly(updated);
                    continue;
                }
                if (!open.IsCleanedUp
                    && (SamePeerFile(open.VaultPath, open.ExpectedEntry, path, preUpdateExpected)
                        || SamePeerFile(open.VaultPath, open.ExpectedEntry, path, updated))
                    && expectedRev is { Length: > 0 }
                    && open.ExpectedEntry?.Revision == expectedRev
                    && !open.HasActiveReadHandle
                    && (open.WriteSession is null || (!open.WriteSession.IsDirty && !open.WriteSession.IsStreaming)))
                {
                    open.UpdateCommittedMetadataOnly(updated);
                    open.WriteSession?.SyncCommittedMetadata(updated);
                }
            }
            UpsertCachedEntry(SplitParent(path).Parent, updated);
        }
        else
        {
            handle.ClearPendingTimestampSync(utc);
            if (_vault is PassthroughDriveBackend)
                InvalidateAllDirectories();
        }
    }

    public void Cleanup(string fileName, IDokanFileInfo info)
    {
        if (info.Context is not FileHandle handle) return;
        if (!handle.TryMarkCleanedUp()) return;

        var ws = handle.WriteSession;
        var gateHeld = false;
        var vaultPath = handle.VaultPath;
        try
        {
            if (ws is not null)
            {
                if (info.DeletePending)
                    ws.Abort();
                Sync(ct => WithTimeoutHeartbeatAsync(info, () => ws.EnterGateAsync(ct)));
                gateHeld = true;
            }

            vaultPath = handle.VaultPath;

            if (info.DeletePending)
            {
                if (ws is not null)
                    ReleaseActiveWrite(ws);
                handle.DisposeReadHandle();

                if ((handle.ExistedInVault || (!handle.IsDirectory && handle.ExpectedEntry is not null)) && vaultPath.Length > 0)
                {
                    if (handle.IsDirectory)
                    {
                        MoveReservation deleteReservation;
                        lock (_activeWritesLock)
                        {
                            if (IsBlockedByMoveInFlightLocked(vaultPath) || _activeWrites.Keys.Any(p => PathsOverlap(p, vaultPath)))
                                return;
                            deleteReservation = new MoveReservation(vaultPath, vaultPath);
                            _movesInFlight.Add(deleteReservation);
                        }
                        try
                        {
                            var expectedDirObjectId = handle.ExpectedEntry?.ObjectId;
                            var deleted = Sync(ct => WithTimeoutHeartbeatAsync(info, () => _vault.DeleteEmptyDirectoryAsync(vaultPath, expectedDirObjectId, ct)));
                            if (deleted)
                            {
                                RemoveCachedEntry(SplitParent(vaultPath).Parent, vaultPath);
                                InvalidateSubtree(vaultPath);
                            }
                            else
                            {
                                InvalidateDirectory(SplitParent(vaultPath).Parent);
                                InvalidateSubtree(vaultPath);
                            }
                        }
                        finally
                        {
                            lock (_activeWritesLock)
                                _movesInFlight.Remove(deleteReservation);
                        }
                    }
                    else if (handle.ExpectedEntry?.Revision is { Length: > 0 } expectedRev)
                    {
                        MoveReservation deleteReservation;
                        lock (_activeWritesLock)
                        {
                            if (IsBlockedByMoveInFlightLocked(vaultPath) || HasConflictingActiveWriteLocked(vaultPath, handle.ExpectedEntry, ws))
                                return;
                            deleteReservation = new MoveReservation(vaultPath, vaultPath);
                            _movesInFlight.Add(deleteReservation);
                        }
                        try
                        {
                            var deleted = Sync(ct => WithTimeoutHeartbeatAsync(info, () => _vault.DeleteVersionAsync(vaultPath, expectedRev, ct)));
                            if (deleted)
                                RemoveCachedEntry(SplitParent(vaultPath).Parent, vaultPath);
                            else
                                InvalidateDirectory(SplitParent(vaultPath).Parent);
                        }
                        finally
                        {
                            lock (_activeWritesLock)
                                _movesInFlight.Remove(deleteReservation);
                        }
                    }
                    else
                    {
                        InvalidateDirectory(SplitParent(vaultPath).Parent);
                    }
                }
                return;
            }

            if (ws is { IsFaulted: true })
            {
                ws.Abort();
                ReleaseActiveWrite(ws);
            }
            else if (ws is { IsDirty: true })
            {
                try
                {
                    Sync(ct => CommitSessionAsync(handle, ws, info, keepRamForFurtherWrites: false, ct, gateAlreadyHeld: true));
                }
                catch (OperationCanceledException error) when (Cancellation.IsRequested(error, _stop))
                {
                    ws.Abort();
                    throw;
                }
                catch (Exception error)
                {
                    HandleCleanupCommitFailure(vaultPath, ws, error, info);
                    return;
                }
                finally
                {
                    ReleaseActiveWrite(ws);
                }
            }
            else if (ws is not null)
            {
                ReleaseActiveWrite(ws);
            }

            if ((ws is null || !ws.IsFaulted)
                && handle.PendingTimestampSyncUtc is { } remainingUtc
                && handle.ExistedInVault
                && !handle.IsDirectory
                && vaultPath.Length > 0)
            {
                MoveReservation? cleanupTimeReservation = null;
                var skipTimestampSync = false;
                lock (_activeWritesLock)
                {
                    if (IsBlockedByMoveInFlightLocked(vaultPath)
                        || !handle.VaultPath.Equals(vaultPath, StringComparison.Ordinal))
                    {
                        skipTimestampSync = true;
                    }
                    else
                    {
                        cleanupTimeReservation = new MoveReservation(vaultPath, vaultPath);
                        _movesInFlight.Add(cleanupTimeReservation);
                    }
                }
                if (skipTimestampSync)
                {
                    InvalidateDirectory(SplitParent(vaultPath).Parent);
                }
                else
                {
                    try
                    {
                        Sync(ct => WithTimeoutHeartbeatAsync(info, () => ApplyPendingTimestampAsync(handle, ws, remainingUtc, ct)));
                    }
                    catch (Exception tsErr) when (tsErr is StorageConflictException or FileNotFoundException)
                    {
                        InvalidateDirectory(SplitParent(vaultPath).Parent);
                    }
                    finally
                    {
                        if (cleanupTimeReservation is not null)
                        {
                            lock (_activeWritesLock)
                                _movesInFlight.Remove(cleanupTimeReservation);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException error) when (Cancellation.IsRequested(error, _stop))
        {
            ws?.Abort();
        }
        catch (Exception error)
        {
            ws?.Abort();
            Console.Error.WriteLine($"Virtual USB drive cleanup failed ({AppLog.Redacted(vaultPath)}): {AppLog.Describe(error)}");
            RecordActivity(ActivityKind.Failed, vaultPath, error.Message);
        }
        finally
        {
            if (ws is not null)
                ReleaseActiveWrite(ws);
            if (gateHeld)
                ws!.ExitGate();
            handle.DisposeReadHandle();
        }
    }

    private bool HasPendingSaveFor(string vaultPath)
    {
        if (vaultPath.Length == 0) return false;
        lock (_pendingSavesLock)
        {
            foreach (var pending in _pendingSaves)
            {
                if (pending.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }

    private bool SamePendingTargetLocked(PendingSave existing, string vaultPath, VaultEntry? targetEntry, bool parentHasCaseCollision)
    {
        if (!existing.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase))
            return false;

        var existingObjId = existing.ExpectedEntry?.ObjectId;
        var targetObjId = targetEntry?.ObjectId;
        if (!string.IsNullOrEmpty(existingObjId) && !string.IsNullOrEmpty(targetObjId))
            return string.Equals(existingObjId, targetObjId, StringComparison.Ordinal);

        if (existing.VaultPath.Equals(vaultPath, StringComparison.Ordinal))
            return true;

        // Distinct casing (e.g. "Report.txt" vs "report.txt" or "Work/doc.txt" vs "work/doc.txt") without matching ObjectIds:
        // never conflate when parent has case collision, parent casing differs, either side is new/unbound,
        // ObjectId presence differs, or another pending save already holds a different-case sibling.
        if (parentHasCaseCollision
            || !string.Equals(SplitParent(existing.VaultPath).Parent, SplitParent(vaultPath).Parent, StringComparison.Ordinal)
            || existing.ExpectedEntry is null
            || targetEntry is null
            || !string.Equals(existingObjId, targetObjId, StringComparison.Ordinal))
            return false;

        foreach (var other in _pendingSaves)
        {
            if (!ReferenceEquals(other, existing)
                && other.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase)
                && !other.VaultPath.Equals(existing.VaultPath, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>
    /// R3-43: when a subsequent save to <paramref name="vaultPath"/> succeeds, discard any pending retry with identical
    /// SHA-256 (zeroing its RAM buffer), and mark any pending retry with different content as conflict-copy-only so the
    /// earlier edit is never lost and never overwrites the newer save.
    /// </summary>
    private void ReconcilePendingSavesAfterCommit(string vaultPath, byte[]? committedSha256, VaultEntry? committedEntry = null, string? committedParentObjectId = null)
    {
        var parentHasCaseCollision = DirectoryHasCaseCollision(SplitParent(vaultPath).Parent);
        List<byte[]>? toWipe = null;
        lock (_pendingSavesLock)
        {
            foreach (var pending in _pendingSaves.ToArray())
            {
                var sameParent = string.Equals(pending.ExpectedParentObjectId, committedParentObjectId, StringComparison.Ordinal);
                if (!SamePendingTargetLocked(pending, vaultPath, sameParent ? committedEntry : null, parentHasCaseCollision))
                    continue;

                if (committedSha256 is not null && sameParent && pending.Sha256.AsSpan().SequenceEqual(committedSha256))
                {
                    if (RetirePendingSaveLocked(pending) is { } buf) (toWipe ??= []).Add(buf);
                }
                else
                {
                    pending.Route = SaveTargetRoute.ConflictCopyOnly;
                    if (!sameParent && pending.ExpectedParentObjectId is { Length: > 0 } && pending.LastError is not DirectoryReplacedException)
                    {
                        pending.LastError = new DirectoryReplacedException(SplitParent(pending.VaultPath).Parent);
                        pending.AssignedConflictPath = null;
                    }
                }
            }
        }
        if (toWipe is not null)
        {
            foreach (var buf in toWipe) CryptographicOperations.ZeroMemory(buf);
        }
    }

    private static bool IsTransientSaveError(Exception error, CancellationToken stop)
    {
        if (Cancellation.IsRequested(error, stop)) return false;
        if (Cancellation.IsTimeout(error, stop)) return true;
        if (error is HttpRequestException) return true;
        if (error is Google.DriveLimitException) return false;
        if (error is Google.DriveApiException api)
        {
            if (api.StatusCode == HttpStatusCode.Forbidden
                && (string.Equals(api.Reason, "rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(api.Reason, "userRateLimitExceeded", StringComparison.OrdinalIgnoreCase)))
                return true;
            var code = (int)api.StatusCode;
            return code == 408 || code == 429 || code >= 500;
        }
        if (error is StorageConflictException or StorageFileChangedException or StorageItemGoneException or DirectoryReplacedException) return false;
        if (error is FileNotFoundException or DirectoryNotFoundException) return false;
        if (error is StreamingSlotsExhaustedException) return true;
        return error is IOException;
    }

    private static bool IsRetainableNonTransientSaveError(Exception error) =>
        error is Google.DriveLimitException
            or UnauthorizedAccessException
            or Google.DriveApiException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized };

    private static bool IsRemoteMissingSaveError(Exception error) =>
        error is StorageItemGoneException
            or DirectoryNotFoundException
            or FileNotFoundException
            or DirectoryReplacedException
            or Google.DriveApiException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone };

    private bool IsPendingTargetBusy(string vaultPath)
    {
        if (vaultPath.Length == 0) return false;
        lock (_activeWritesLock)
        {
            if (IsBlockedByMoveInFlightLocked(vaultPath))
                return true;
            foreach (var (writePath, session) in _activeWrites)
            {
                if (session.IsFaulted) continue;
                if (writePath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase)
                    || session.CurrentVaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        foreach (var handle in _openHandles.Values)
        {
            if (handle.IsDirectory || handle.IsCleanedUp || handle.WriteSession is null) continue;
            if (handle.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void RecordSaveFailureAndNotify(string vaultPath, Exception error)
    {
        Console.Error.WriteLine($"Virtual USB drive cleanup failed ({AppLog.Redacted(vaultPath)}): {AppLog.Describe(error)}");
        RecordActivity(ActivityKind.Failed, vaultPath, error.Message);
        DokanUsbDriveProvider.RaiseSaveFailedNotification(_volumeLabel, Loc.T("Google ドライブへのアップロードに失敗しました"));
    }

    private bool TryEnqueuePendingSave(
        string vaultPath,
        byte[] plaintext,
        byte[] sha256,
        VaultEntry? expectedEntry,
        DateTime? modifiedUtc,
        bool conflictCopyOnly,
        Exception? lastError,
        bool failureNotified,
        out bool shouldNotify,
        string? expectedParentObjectId = null)
    {
        shouldNotify = false;
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        var parentHasCaseCollision = DirectoryHasCaseCollision(SplitParent(vaultPath).Parent);
        var zeroIncoming = false;
        List<byte[]>? toWipe = null;
        lock (_pendingSavesLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            long reclaimableBytes = 0;
            List<PendingSave>? retiredSameContent = null;
            foreach (var existing in _pendingSaves)
            {
                if (!string.Equals(existing.ExpectedParentObjectId, expectedParentObjectId, StringComparison.Ordinal)
                    || !SamePendingTargetLocked(existing, vaultPath, expectedEntry, parentHasCaseCollision)
                    || !existing.Sha256.AsSpan().SequenceEqual(sha256))
                    continue;

                if (!existing.IsConflictCopyOnly || conflictCopyOnly)
                {
                    if (conflictCopyOnly) existing.Route = SaveTargetRoute.ConflictCopyOnly;
                    if (lastError is not null)
                    {
                        if (existing.LastError is not DirectoryReplacedException || lastError is DirectoryReplacedException)
                            existing.LastError = lastError;
                        existing.LastAttemptUtc = DateTime.UtcNow;
                    }
                    if (failureNotified && !existing.IsFailureNotified)
                    {
                        existing.AlertState = FailureAlertState.Notified;
                        shouldNotify = true;
                    }
                    zeroIncoming = true;
                    break;
                }

                (retiredSameContent ??= []).Add(existing);
                reclaimableBytes += existing.Plaintext.Length;
            }

            if (!zeroIncoming)
            {
                if (_pendingSaveBytes - reclaimableBytes + plaintext.Length > MaxPendingSaveBytes)
                    return false;

                if (retiredSameContent is not null)
                {
                    foreach (var retired in retiredSameContent)
                    {
                        if (RetirePendingSaveLocked(retired) is { } buf) (toWipe ??= []).Add(buf);
                    }
                }

                foreach (var existing in _pendingSaves)
                {
                    var sameParent = string.Equals(existing.ExpectedParentObjectId, expectedParentObjectId, StringComparison.Ordinal);
                    if (SamePendingTargetLocked(existing, vaultPath, sameParent ? expectedEntry : null, parentHasCaseCollision))
                    {
                        existing.Route = SaveTargetRoute.ConflictCopyOnly;
                        if (!sameParent
                            && existing.ExpectedParentObjectId is { Length: > 0 }
                            && existing.LastError is not DirectoryReplacedException)
                        {
                            existing.LastError = new DirectoryReplacedException(SplitParent(existing.VaultPath).Parent);
                            existing.AssignedConflictPath = null;
                        }
                    }
                }

                var id = Interlocked.Increment(ref _nextPendingSaveId);
                _pendingSaves.Add(new PendingSave(id, vaultPath, plaintext, sha256, expectedEntry, modifiedUtc, conflictCopyOnly, failureNotified, lastError, expectedParentObjectId));
                _pendingSaveBytes += plaintext.Length;
                shouldNotify = failureNotified;
            }
        }

        if (toWipe is not null)
        {
            foreach (var buf in toWipe) CryptographicOperations.ZeroMemory(buf);
        }

        if (zeroIncoming)
            CryptographicOperations.ZeroMemory(plaintext);
        return true;
    }

    private void HandleCleanupCommitFailure(string vaultPath, WriteSession ws, Exception error, IDokanFileInfo info)
    {
        // R3-115 / R3-116: If the body was already committed (IsDirty == false, e.g. only post-commit timestamp sync failed),
        // never create a conflict copy or retry the file body.
        if (!ws.IsDirty)
        {
            Console.Error.WriteLine($"Virtual USB drive post-commit cleanup failed ({AppLog.Redacted(vaultPath)}): {AppLog.Describe(error)}");
            return;
        }

        // Only rescue when complete plaintext is strictly in WriteSession._ram (_pipe is null, !IsFaulted, IsDirty, not pre-sized incomplete).
        var detached = ws.TryDetachRamForRescue(out var plaintext, out var sha256, out var expectedEntry, out var modifiedUtc, out var expectedParentObjectId);
        ws.Abort();

        if (!detached || plaintext is null || sha256 is null)
        {
            RecordSaveFailureAndNotify(vaultPath, error);
            return;
        }

        if (error is StorageConflictException or StorageFileChangedException || IsRemoteMissingSaveError(error))
        {
            var parentGone = IsRemoteMissingSaveError(error);
            if (!TryEnqueuePendingSave(vaultPath, plaintext, sha256, expectedEntry, modifiedUtc, conflictCopyOnly: parentGone, lastError: error, failureNotified: false, out _, expectedParentObjectId))
            {
                CryptographicOperations.ZeroMemory(plaintext);
                RecordSaveFailureAndNotify(vaultPath, error);
                return;
            }
            ReleaseActiveWrite(ws);
            try
            {
                Sync(ct => WithTimeoutHeartbeatAsync(info, () => FlushPendingSavesAsync(ct, respectBackoff: false)));
            }
            catch (OperationCanceledException cancel) when (Cancellation.IsRequested(cancel, _stop))
            {
                // Leftover pending entry will be notified and wiped during DrainAndDisposeCoreAsync.
            }
            catch (Exception flushError)
            {
                Console.Error.WriteLine($"Virtual USB drive immediate pending save flush failed ({AppLog.Redacted(vaultPath)}): {AppLog.Describe(flushError)}");
            }
            Exception? leftoverNotifyError = null;
            lock (_pendingSavesLock)
            {
                foreach (var pending in _pendingSaves)
                {
                    if (!pending.IsFailureNotified
                        && pending.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase)
                        && pending.Sha256.AsSpan().SequenceEqual(sha256))
                    {
                        pending.AlertState = FailureAlertState.Notified;
                        leftoverNotifyError = pending.LastError ?? error;
                        break;
                    }
                }
            }
            if (leftoverNotifyError is not null)
                RecordSaveFailureAndNotify(vaultPath, leftoverNotifyError);
            return;
        }

        if (IsTransientSaveError(error, _stop))
        {
            if (TryEnqueuePendingSave(vaultPath, plaintext, sha256, expectedEntry, modifiedUtc, conflictCopyOnly: false, lastError: error, failureNotified: true, out var shouldNotify, expectedParentObjectId))
            {
                Console.Error.WriteLine($"Virtual USB drive cleanup deferred save to RAM retry queue ({AppLog.Redacted(vaultPath)}): {AppLog.Describe(error)}");
                if (shouldNotify)
                    RecordSaveFailureAndNotify(vaultPath, error);
                return;
            }
        }
        else if (IsRetainableNonTransientSaveError(error))
        {
            if (TryEnqueuePendingSave(vaultPath, plaintext, sha256, expectedEntry, modifiedUtc, conflictCopyOnly: false, lastError: error, failureNotified: true, out var shouldNotify, expectedParentObjectId))
            {
                if (shouldNotify)
                    RecordSaveFailureAndNotify(vaultPath, error);
                return;
            }
        }

        // Cannot retain in RAM (cap exceeded / disposed / non-retainable error): wipe and notify.
        CryptographicOperations.ZeroMemory(plaintext);
        RecordSaveFailureAndNotify(vaultPath, error);
    }

    private async Task<bool> TrySaveConflictCopyAsync(PendingSave pending, CancellationToken ct)
    {
        var (parent, fileName) = SplitParent(pending.VaultPath);
        if (fileName.Length == 0) return false;

        var fallbackToRoot = false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            string? assignedPath;
            bool forceRootForReplacedParent;
            lock (_pendingSavesLock)
            {
                if (pending.IsRetired) return false;
                assignedPath = pending.AssignedConflictPath;
                forceRootForReplacedParent = pending.LastError is DirectoryReplacedException;
            }

            string? conflictPath = null;
            if (assignedPath is { Length: > 0 })
            {
                VaultEntry? existingAtAssigned = null;
                var assignedParentGone = false;
                var assignedParent = SplitParent(assignedPath).Parent;
                if (forceRootForReplacedParent && assignedParent.Length > 0)
                {
                    assignedParentGone = true;
                }
                else
                {
                    try
                    {
                        if (assignedParent.Length > 0)
                        {
                            var expectedAssignedParentId = string.Equals(assignedParent, parent, StringComparison.OrdinalIgnoreCase)
                                ? pending.ExpectedParentObjectId
                                : null;
                            var (dirExists, dirReplaced) = await CheckRemoteDirectoryAsync(assignedParent, expectedAssignedParentId, ct).ConfigureAwait(false);
                            if (dirReplaced)
                            {
                                lock (_pendingSavesLock)
                                {
                                    pending.LastError = new DirectoryReplacedException(assignedParent);
                                    pending.AssignedConflictPath = null;
                                }
                                forceRootForReplacedParent = true;
                                assignedParentGone = true;
                            }
                            else if (!dirExists)
                            {
                                assignedParentGone = true;
                            }
                            else
                            {
                                existingAtAssigned = await _vault.CurrentFileAsync(assignedPath, ct).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            existingAtAssigned = await _vault.CurrentFileAsync(assignedPath, ct).ConfigureAwait(false);
                        }
                    }
                    catch (Exception missingErr) when (IsRemoteMissingSaveError(missingErr))
                    {
                        assignedParentGone = true;
                    }
                }

                lock (_pendingSavesLock)
                {
                    if (pending.IsRetired) return false;
                    if (assignedParentGone)
                        pending.AssignedConflictPath = null;
                }

                if (!assignedParentGone)
                {
                    if (existingAtAssigned is null)
                    {
                        conflictPath = assignedPath;
                    }
                    else if (!existingAtAssigned.IsDirectory && existingAtAssigned.PlaintextSize == pending.Plaintext.Length)
                    {
                        var matches = false;
                        try { matches = await RemoteMatchesSha256Async(existingAtAssigned, pending.Sha256, ct).ConfigureAwait(false); }
                        catch (Exception readErr) when (readErr is StorageFileChangedException or StorageConflictException or StorageItemGoneException or DirectoryNotFoundException or FileNotFoundException) { matches = false; }

                        if (!StillPending(pending)) return false;

                        if (matches)
                        {
                            PublishRescued(existingAtAssigned.Path, existingAtAssigned);
                            RecordActivity(ActivityKind.Uploaded, existingAtAssigned.Path);
                            return true;
                        }
                    }
                }
            }

            if (conflictPath is null)
            {
                lock (_pendingSavesLock)
                    forceRootForReplacedParent = pending.LastError is DirectoryReplacedException;
                var saveParent = forceRootForReplacedParent || fallbackToRoot ? "" : parent;
                IReadOnlyList<VaultEntry> siblings;
                try
                {
                    siblings = await _vault.ListChildrenNowAsync(saveParent, ct).ConfigureAwait(false);
                    if (saveParent.Length > 0 && siblings.Count == 0
                        && !await RemoteDirectoryExistsAsync(saveParent, ct).ConfigureAwait(false))
                    {
                        saveParent = "";
                        siblings = await _vault.ListChildrenNowAsync("", ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (IsRemoteMissingSaveError(ex))
                {
                    saveParent = "";
                    siblings = await _vault.ListChildrenNowAsync("", ct).ConfigureAwait(false);
                }

                if (!StillPending(pending)) return false;

                var existingNames = siblings.Select(static e => LeafName(e.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var mark = Loc.F(" (このPCで変更 {0:yyyy-MM-dd HHmm})", DateTime.Now);
                var conflictName = ConflictNames.Free(fileName, mark, existingNames.Contains);
                conflictPath = saveParent.Length == 0 ? conflictName : saveParent + "/" + conflictName;

                lock (_pendingSavesLock)
                {
                    if (pending.IsRetired) return false;
                    pending.AssignedConflictPath = conflictPath;
                }
            }

            if (!StillPending(pending)) return false;

            using var ms = new MemoryStream(pending.Plaintext, writable: false);
            VaultEntry? saved;
            try
            {
                var conflictParent = SplitParent(conflictPath).Parent;
                var expectedConflictParentId = conflictParent.Length > 0
                    && string.Equals(conflictParent, parent, StringComparison.OrdinalIgnoreCase)
                    ? pending.ExpectedParentObjectId
                    : null;
                saved = await _vault.PutVersionEntryAsync(conflictPath, ms, expected: null, pending.ModifiedUtc, ct, expectedConflictParentId).ConfigureAwait(false);
            }
            catch (StorageConflictException)
            {
                // AssignedConflictPath collided with a remote folder (CurrentFileAsync returns null for folders)
                // or a concurrently created sibling; clear it so we re-list siblings and assign a fresh free name.
                lock (_pendingSavesLock)
                    pending.AssignedConflictPath = null;
                if (attempt == 0)
                    continue;
                throw;
            }
            catch (Exception goneEx) when (IsRemoteMissingSaveError(goneEx))
            {
                if (SplitParent(conflictPath).Parent.Length > 0)
                    fallbackToRoot = true;
                lock (_pendingSavesLock)
                {
                    if (goneEx is DirectoryReplacedException || pending.LastError is not DirectoryReplacedException)
                        pending.LastError = goneEx;
                    pending.AssignedConflictPath = null;
                }
                if (attempt == 0)
                    continue;
                throw;
            }

            var savedPath = saved?.Path ?? conflictPath;
            PublishRescued(savedPath, saved);
            RecordActivity(ActivityKind.Uploaded, savedPath);
            return true;
        }

        return false;
    }

    private async Task<bool> RemoteDirectoryExistsAsync(string dirPath, CancellationToken ct) =>
        (await CheckRemoteDirectoryAsync(dirPath, expectedObjectId: null, ct).ConfigureAwait(false)).Exists;

    private async Task<(bool Exists, bool Replaced)> CheckRemoteDirectoryAsync(string dirPath, string? expectedObjectId, CancellationToken ct)
    {
        if (dirPath.Length == 0) return (true, false);
        var (grandParent, dirName) = SplitParent(dirPath);
        var grandChildren = await _vault.ListChildrenNowAsync(grandParent, ct).ConfigureAwait(false);
        var match = grandChildren.FirstOrDefault(e => e.IsDirectory && string.Equals(LeafName(e.Path), dirName, StringComparison.Ordinal))
            ?? grandChildren.FirstOrDefault(e => e.IsDirectory && string.Equals(LeafName(e.Path), dirName, StringComparison.OrdinalIgnoreCase));
        if (match is null) return (false, false);
        if (!string.IsNullOrEmpty(expectedObjectId)
            && !string.IsNullOrEmpty(match.ObjectId)
            && !string.Equals(match.ObjectId, expectedObjectId, StringComparison.Ordinal))
        {
            return (true, true);
        }
        return (true, false);
    }

    private static bool IsSameExpectedVersion(VaultEntry remote, VaultEntry expected)
    {
        if (!string.IsNullOrEmpty(expected.ObjectId) && !string.IsNullOrEmpty(remote.ObjectId)
            && !string.Equals(remote.ObjectId, expected.ObjectId, StringComparison.Ordinal))
            return false;
        if (!string.IsNullOrEmpty(expected.Revision))
            return string.Equals(remote.Revision, expected.Revision, StringComparison.Ordinal);
        return remote.PlaintextSize == expected.PlaintextSize && remote.ModifiedUtc == expected.ModifiedUtc;
    }

    private async Task<bool> RemoteMatchesSha256Async(VaultEntry remote, byte[] expectedSha256, CancellationToken ct)
    {
        using var readHandle = await _vault.OpenReadAsync(remote.Path, remote.PlaintextSize, remote.Revision, ct).ConfigureAwait(false);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = ArrayPool<byte>.Shared.Rent(PipeDrainChunkSize);
        try
        {
            long offset = 0;
            while (offset < remote.PlaintextSize)
            {
                var toRead = (int)Math.Min(buf.Length, remote.PlaintextSize - offset);
                var n = await readHandle.ReadAsync(offset, buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (n == 0) return false;
                hasher.AppendData(buf, 0, n);
                offset += n;
            }
            Span<byte> actual = stackalloc byte[32];
            hasher.GetHashAndReset(actual);
            return actual.SequenceEqual(expectedSha256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buf);
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private void RetirePendingSave(PendingSave target)
    {
        byte[]? toWipe;
        lock (_pendingSavesLock) toWipe = RetirePendingSaveLocked(target);
        if (toWipe is not null) CryptographicOperations.ZeroMemory(toWipe);
    }

    private byte[]? RetirePendingSaveLocked(PendingSave target)
    {
        if (target.IsRetired) return null;
        _pendingSaves.Remove(target);
        _pendingSaveBytes = Math.Max(0L, _pendingSaveBytes - target.Plaintext.Length);
        return target.Retire();
    }

    /// <summary>Whether the save is still to be made; <paramref name="conflictOnly"/> is only ever turned on.</summary>
    private bool StillPending(PendingSave pending, ref bool conflictOnly)
    {
        lock (_pendingSavesLock)
        {
            conflictOnly |= pending.IsConflictCopyOnly;
            return !pending.IsRetired;
        }
    }

    private bool StillPending(PendingSave pending)
    {
        lock (_pendingSavesLock) return !pending.IsRetired;
    }

    /// <summary>A rescued save is in the vault at <paramref name="path"/>: the listing and Explorer follow.</summary>
    private void PublishRescued(string path, VaultEntry? entry)
    {
        var parent = SplitParent(path).Parent;
        if (entry is not null) UpsertCachedEntry(parent, entry);
        InvalidateDirectory(parent);
        _notifyDirectoryUpdated?.Invoke(parent);
    }

    private void RecordActivity(ActivityKind kind, string vaultPath, string? errorMessage = null)
    {
        if (_vaultId.Length == 0 || vaultPath.Length == 0) return;
        ActivityLog.Shared.Add(new ActivityRecord(
            _vaultId, kind, ActivityLog.NameOf(vaultPath, onPc: false), vaultPath, IsDirectory: false,
            ActivityLog.ParentOf(vaultPath), ActivityLog.Shared.Now, ErrorMessage: errorMessage));
    }

    /// <summary>
    /// Retries RAM-buffered saves from failed <see cref="Cleanup"/> commits.
    /// Implements R3-117 content verification: checks if the remote file already holds identical bytes (lost response ->
    /// zero &amp; finish without duplicates), overwrites in place if still at expected version, or saves a conflict copy
    /// via <see cref="ConflictNames.Free"/> if changed remotely.
    /// </summary>
    internal async Task FlushPendingSavesAsync(CancellationToken ct, bool respectBackoff = true)
    {
        if (!HasPendingSaves || Volatile.Read(ref _disposed) != 0) return;

        await _pendingFlushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PendingSave[] snapshot;
            lock (_pendingSavesLock)
            {
                if (_pendingSaves.Count == 0 || Volatile.Read(ref _disposed) != 0) return;
                snapshot = _pendingSaves.ToArray();
            }

            foreach (var pending in snapshot)
            {
                ct.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _disposed) != 0) break;
                if (IsPendingTargetBusy(pending.VaultPath)) continue;

                bool conflictOnly;
                lock (_pendingSavesLock)
                {
                    if (pending.IsRetired) continue;
                    if (respectBackoff
                        && pending.LastError is Google.DriveLimitException limit
                        && DateTime.UtcNow - pending.LastAttemptUtc < limit.WaitBeforeRetry)
                        continue;
                    pending.BeginSending();
                    pending.LastAttemptUtc = DateTime.UtcNow;
                    conflictOnly = pending.IsConflictCopyOnly;
                }

                Interlocked.Increment(ref _pendingFlushing);
                try
                {
                    if (!conflictOnly)
                    {
                        var pendingParent = SplitParent(pending.VaultPath).Parent;
                        if (pendingParent.Length > 0 && !string.IsNullOrEmpty(pending.ExpectedParentObjectId))
                        {
                            try
                            {
                                var (parentExists, parentReplaced) = await CheckRemoteDirectoryAsync(pendingParent, pending.ExpectedParentObjectId, ct).ConfigureAwait(false);
                                if (parentReplaced)
                                {
                                    var replacedErr = new DirectoryReplacedException(pendingParent);
                                    lock (_pendingSavesLock)
                                    {
                                        pending.Route = SaveTargetRoute.ConflictCopyOnly;
                                        pending.LastError = replacedErr;
                                        pending.AssignedConflictPath = null;
                                    }
                                    conflictOnly = true;
                                }
                                else if (!parentExists)
                                {
                                    conflictOnly = true;
                                }
                            }
                            catch (Exception missingErr) when (IsRemoteMissingSaveError(missingErr))
                            {
                                conflictOnly = true;
                            }
                        }

                        VaultEntry? remote = null;
                        if (!conflictOnly)
                        {
                            try
                            {
                                remote = await _vault.CurrentFileAsync(pending.VaultPath, ct).ConfigureAwait(false);
                            }
                            catch (Exception missingErr) when (IsRemoteMissingSaveError(missingErr))
                            {
                                conflictOnly = true;
                            }
                        }

                        if (!StillPending(pending, ref conflictOnly)) continue;

                        var remoteIsDifferentCaseSibling = remote is not null
                            && !string.Equals(remote.Path, pending.VaultPath, StringComparison.Ordinal)
                            && (string.IsNullOrEmpty(pending.ExpectedEntry?.ObjectId)
                                || string.IsNullOrEmpty(remote.ObjectId)
                                || !string.Equals(pending.ExpectedEntry.ObjectId, remote.ObjectId, StringComparison.Ordinal));

                        if (!conflictOnly && !remoteIsDifferentCaseSibling && remote is not null && remote.PlaintextSize == pending.Plaintext.Length)
                        {
                            // R3-117: Verify whether our edit already landed on the server (e.g. response lost in flight).
                            var matches = false;
                            try { matches = await RemoteMatchesSha256Async(remote, pending.Sha256, ct).ConfigureAwait(false); }
                            catch (Exception readErr) when (readErr is StorageFileChangedException or StorageConflictException or StorageItemGoneException or DirectoryNotFoundException or FileNotFoundException) { matches = false; }

                            if (!StillPending(pending, ref conflictOnly)) continue;

                            if (matches)
                            {
                                PublishRescued(remote.Path, remote);
                                RetirePendingSave(pending);
                                continue;
                            }
                        }

                        if (!conflictOnly)
                        {
                            var canOverwriteOriginal = pending.ExpectedEntry is null
                                ? (remote is null || remoteIsDifferentCaseSibling)
                                : remote is not null && !remoteIsDifferentCaseSibling && IsSameExpectedVersion(remote, pending.ExpectedEntry);

                            if (canOverwriteOriginal && pending.ExpectedEntry is null && pendingParent.Length > 0)
                            {
                                try
                                {
                                    if (!await RemoteDirectoryExistsAsync(pendingParent, ct).ConfigureAwait(false))
                                        canOverwriteOriginal = false;
                                }
                                catch (Exception missingErr) when (IsRemoteMissingSaveError(missingErr))
                                {
                                    canOverwriteOriginal = false;
                                }
                            }

                            if (canOverwriteOriginal)
                            {
                                if (!StillPending(pending, ref conflictOnly)) continue;

                                if (!conflictOnly)
                                {
                                    try
                                    {
                                        using var ms = new MemoryStream(pending.Plaintext, writable: false);
                                        var saved = await _vault.PutVersionEntryAsync(pending.VaultPath, ms, pending.ExpectedEntry, pending.ModifiedUtc, ct, pending.ExpectedParentObjectId).ConfigureAwait(false);
                                        PublishRescued(saved?.Path ?? pending.VaultPath, saved);
                                        RetirePendingSave(pending);
                                        continue;
                                    }
                                    catch (Exception conflictErr) when (conflictErr is StorageConflictException or StorageFileChangedException || IsRemoteMissingSaveError(conflictErr))
                                    {
                                        if (conflictErr is DirectoryReplacedException)
                                        {
                                            lock (_pendingSavesLock)
                                            {
                                                pending.Route = SaveTargetRoute.ConflictCopyOnly;
                                                pending.LastError = conflictErr;
                                                pending.AssignedConflictPath = null;
                                            }
                                        }
                                        conflictOnly = true;
                                    }
                                }
                            }
                            else
                            {
                                conflictOnly = true;
                            }
                        }
                    }

                    if (conflictOnly)
                    {
                        if (!StillPending(pending)) continue;
                        if (await TrySaveConflictCopyAsync(pending, ct).ConfigureAwait(false))
                            RetirePendingSave(pending);
                    }
                }
                catch (OperationCanceledException error) when (Cancellation.IsRequested(error, ct) || Cancellation.IsRequested(error, _stop))
                {
                    lock (_pendingSavesLock)
                        pending.LastError ??= error;
                    break;
                }
                catch (Exception error) when ((IsTransientSaveError(error, ct) || error is StorageConflictException or StorageFileChangedException || IsRemoteMissingSaveError(error)) && !Cancellation.IsRequested(error, _stop))
                {
                    // Transient error or conflict-copy name race persists: keep in RAM queue for the next retry cycle.
                    lock (_pendingSavesLock)
                    {
                        if (pending.LastError is not DirectoryReplacedException)
                            pending.LastError = error;
                        pending.LastAttemptUtc = DateTime.UtcNow;
                    }
                    Console.Error.WriteLine($"Virtual USB drive pending save retry deferred ({AppLog.Redacted(pending.VaultPath)}): {AppLog.Describe(error)}");
                }
                catch (Exception error)
                {
                    // Quota/permission failure: retained in RAM up to 64 MiB so the user can recover; anything else is given up. Notified only once.
                    bool shouldNotify;
                    byte[]? toWipe = null;
                    lock (_pendingSavesLock)
                    {
                        if (pending.LastError is not DirectoryReplacedException)
                            pending.LastError = error;
                        pending.LastAttemptUtc = DateTime.UtcNow;
                        shouldNotify = !pending.IsFailureNotified;
                        pending.AlertState = FailureAlertState.Notified;
                        if (!IsRetainableNonTransientSaveError(error) || Cancellation.IsRequested(error, _stop))
                            toWipe = RetirePendingSaveLocked(pending);
                    }
                    if (toWipe is not null) CryptographicOperations.ZeroMemory(toWipe);
                    if (shouldNotify)
                        RecordSaveFailureAndNotify(pending.VaultPath, error);
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingFlushing);
                    byte[]? toWipeFinally;
                    lock (_pendingSavesLock) toWipeFinally = pending.EndSending();
                    if (toWipeFinally is not null) CryptographicOperations.ZeroMemory(toWipeFinally);
                }
            }
        }
        finally
        {
            _pendingFlushGate.Release();
        }
    }

    public void CloseFile(string fileName, IDokanFileInfo info)
    {
        if (info.Context is SyntheticVolumeFileHandle)
        {
            info.Context = null;
            return;
        }
        if (info.Context is not FileHandle handle) return;
        info.Context = null;
        _openHandles.TryRemove(handle.Id, out _);
        if (handle.WriteSession is { } session)
            ReleaseActiveWrite(session);
        handle.Dispose();
    }

    private static FileInformation MakeFileInfo(string name, bool isDirectory, long length, DateTime modifiedUtc) => new()
    {
        FileName = name,
        Attributes = isDirectory ? FileAttributes.Directory : FileAttributes.Normal,
        CreationTime = modifiedUtc,
        LastAccessTime = modifiedUtc,
        LastWriteTime = modifiedUtc,
        Length = isDirectory ? 0 : length
    };

    public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
    {
        fileInfo = default;
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;

        if (info.Context is SyntheticVolumeFileHandle syntheticHandle)
        {
            fileInfo = MakeSyntheticFileInfo(syntheticHandle.FileName, syntheticHandle.Content.Length);
            return DokanResult.Success;
        }

        if (info.Context is FileHandle handle)
        {
            var handlePath = handle.VaultPath;
            if (handle.IsDirectory)
            {
                fileInfo = handlePath.Length == 0
                    ? MakeFileInfo(fileName, isDirectory: true, 0, _mountedUtc)
                    : MakeFileInfo(LeafName(handlePath), isDirectory: true, 0, handle.ModifiedUtc);
                return DokanResult.Success;
            }
            if (handle.WriteSession is { } session && (session.IsDirty || session.IsStreaming || _activeWrites.ContainsKey(handlePath)))
            {
                fileInfo = MakeFileInfo(LeafName(handlePath), isDirectory: false, session.CurrentLength, session.EffectiveLastWriteUtc);
                return DokanResult.Success;
            }
            if (handle.ExistedInVault)
            {
                var (snapPath, snapSize, snapModified) = handle.SnapshotInfo();
                fileInfo = MakeFileInfo(LeafName(snapPath), isDirectory: false, snapSize, snapModified);
                return DokanResult.Success;
            }
        }

        try
        {
            var vaultPath = info.Context is FileHandle ctxHandle ? ctxHandle.VaultPath : ToVaultPath(fileName);
            if (vaultPath.Length == 0)
            {
                fileInfo = MakeFileInfo(fileName, isDirectory: true, 0, _mountedUtc);
                return DokanResult.Success;
            }

            var (entry, _, _) = Sync(ct => LookupEntryAsync(vaultPath, ct));
            if (entry is null)
            {
                if (TryGetSyntheticVolumeFile(vaultPath, out var syntheticName, out var syntheticBytes))
                {
                    fileInfo = MakeSyntheticFileInfo(syntheticName, syntheticBytes.Length);
                    return DokanResult.Success;
                }
                return DokanResult.FileNotFound;
            }
            fileInfo = MakeFileInfo(LeafName(entry.Path), entry.IsDirectory, entry.PlaintextSize, entry.ModifiedUtc.UtcDateTime);
            return DokanResult.Success;
        }
        catch (Exception error)
        {
            return MapError(error, fileName);
        }
    }

    public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info) =>
        FindFilesWithPattern(fileName, "*", out files, info);

    public NtStatus FindFilesWithPattern(string fileName, string searchPattern, out IList<FileInformation> files, IDokanFileInfo info)
    {
        files = [];
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;

        try
        {
            var dirPath = info.Context is FileHandle ctxHandle ? ctxHandle.VaultPath : ToVaultPath(fileName);
            if (info.Context is not FileHandle && dirPath.Length > 0 && !HasValidCachedDirectory(dirPath))
            {
                var (dirEntry, _, _) = Sync(ct => LookupEntryAsync(dirPath, ct));
                if (dirEntry is null) return DokanResult.PathNotFound;
                if (!dirEntry.IsDirectory) return DokanResult.NotADirectory;
                dirPath = dirEntry.Path;
            }
            var dir = Sync(ct => GetDirectoryAsync(dirPath, ct));
            var list = new List<FileInformation>(dir.ByExactName.Count);
            List<(string Name, WriteSession Session)>? overlaid = null;

            // Overlay any in-flight write sessions directly inside this directory so Explorer sees them immediately.
            foreach (var (writePath, session) in _activeWrites)
            {
                if (!IsVisibleActiveWrite(session)) continue;
                var currentPath = session.CurrentVaultPath;
                if (!string.Equals(writePath, currentPath, StringComparison.Ordinal)) continue;
                var (parent, name) = SplitParent(currentPath);
                if (!parent.Equals(dirPath, StringComparison.Ordinal)) continue;
                if (!DokanHelper.DokanIsNameInExpression(searchPattern, name, ignoreCase: true)) continue;
                (overlaid ??= []).Add((name, session));
                list.Add(MakeFileInfo(name, isDirectory: false, session.CurrentLength, session.EffectiveLastWriteUtc));
            }

            foreach (var entry in dir.ByExactName.Values)
            {
                var name = LeafName(entry.Path);
                if (name.Length == 0) continue;
                if (overlaid is not null)
                {
                    var suppressed = false;
                    foreach (var (wName, wSession) in overlaid)
                    {
                        if (string.Equals(wName, name, StringComparison.Ordinal)
                            || (!dir.HasCaseCollision
                                && wSession.ExistedInVault
                                && string.Equals(wName, name, StringComparison.OrdinalIgnoreCase)
                                && AreSameFileIdentity(wSession.ExpectedEntry, entry)))
                        {
                            suppressed = true;
                            break;
                        }
                    }
                    if (suppressed) continue;
                }
                if (!DokanHelper.DokanIsNameInExpression(searchPattern, name, ignoreCase: true)) continue;
                list.Add(MakeFileInfo(name, entry.IsDirectory, entry.PlaintextSize, entry.ModifiedUtc.UtcDateTime));
            }

            if (dirPath.Length == 0
                && !string.IsNullOrEmpty(searchPattern)
                && searchPattern.IndexOfAny(['*', '?', '<', '>', '"']) < 0
                && TryGetSyntheticVolumeFile(searchPattern, out var syntheticName, out var syntheticBytes)
                && !dir.ByName.ContainsKey(syntheticName)
                && !dir.ByExactName.ContainsKey(syntheticName)
                && dir.CollidingNames?.Contains(syntheticName) != true
                && !(overlaid is not null && overlaid.Any(o => string.Equals(o.Name, syntheticName, StringComparison.OrdinalIgnoreCase))))
            {
                list.Add(MakeSyntheticFileInfo(syntheticName, syntheticBytes.Length));
            }

            files = list;
            return DokanResult.Success;
        }
        catch (Exception error)
        {
            return MapError(error, fileName);
        }
    }

    public NtStatus DeleteFile(string fileName, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (info.Context is SyntheticVolumeFileHandle)
            return DokanResult.AccessDenied;

        try
        {
            var vaultPath = info.Context is FileHandle ctxHandle ? ctxHandle.VaultPath : ToVaultPath(fileName);
            if (vaultPath.Length == 0) return DokanResult.AccessDenied;
            var ignoreSession = (info.Context as FileHandle)?.WriteSession;
            lock (_activeWritesLock)
            {
                if (IsBlockedByMoveInFlightLocked(vaultPath))
                    return DokanResult.SharingViolation;
                if (_activeWrites.TryGetValue(vaultPath, out var active)
                    && !ReferenceEquals(ignoreSession, active))
                {
                    return DokanResult.SharingViolation;
                }
            }
            var (entry, parentExists, canonicalParent) = Sync(ct => LookupEntryAsync(vaultPath, ct));
            if (entry is not null || parentExists)
            {
                var checkPath = entry?.Path ?? CombineCanonical(canonicalParent, LeafName(vaultPath));
                var targetEntry = entry ?? (info.Context as FileHandle)?.ExpectedEntry;
                lock (_activeWritesLock)
                {
                    if (IsBlockedByMoveInFlightLocked(checkPath)
                        || HasConflictingActiveWriteLocked(checkPath, targetEntry, ignoreSession))
                    {
                        return DokanResult.SharingViolation;
                    }
                }
            }
            if (entry is null)
                return TryGetSyntheticVolumeFile(vaultPath, out _, out _) ? DokanResult.AccessDenied : DokanResult.FileNotFound;
            if (entry.IsDirectory) return DokanResult.AccessDenied;
            if ((entry.Revision is { Length: > 4 } rev && rev.StartsWith("doc:", StringComparison.Ordinal))
                || (_vault is PassthroughDriveBackend passthrough && Sync(ct => passthrough.IsGoogleDocShortcutAsync(entry.Path, ct))))
                return DokanResult.AccessDenied;
            return DokanResult.Success;
        }
        catch (Exception error)
        {
            return MapError(error, fileName);
        }
    }

    public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;

        try
        {
            var vaultPath = info.Context is FileHandle ctxHandle ? ctxHandle.VaultPath : ToVaultPath(fileName);
            if (vaultPath.Length == 0) return DokanResult.AccessDenied;
            lock (_activeWritesLock)
            {
                if (IsBlockedByMoveInFlightLocked(vaultPath))
                    return DokanResult.SharingViolation;
            }
            var (entry, _, _) = Sync(ct => LookupEntryAsync(vaultPath, ct));
            if (entry is null) return DokanResult.PathNotFound;
            if (!entry.IsDirectory) return DokanResult.NotADirectory;
            if (info.Context is FileHandle dirHandle && dirHandle.ExpectedEntry?.ObjectId is { Length: > 0 } expectedDirId)
            {
                var liveDirId = !string.IsNullOrEmpty(entry.ObjectId)
                    ? entry.ObjectId
                    : Sync(ct => WithTimeoutHeartbeatAsync(info, () => _vault.DirectoryObjectIdAsync(entry.Path, ct)));
                if (!string.IsNullOrEmpty(liveDirId) && !string.Equals(liveDirId, expectedDirId, StringComparison.Ordinal))
                {
                    InvalidateDirectory(SplitParent(entry.Path).Parent);
                    InvalidateSubtree(entry.Path);
                    return DokanResult.FileNotFound;
                }
            }
            var children = Sync(ct => WithTimeoutHeartbeatAsync(info, () => _vault.ListChildrenNowAsync(entry.Path, ct)));
            if (children.Count > 0) return DokanResult.DirectoryNotEmpty;
            var prefix = entry.Path + "/";
            lock (_activeWritesLock)
            {
                if (IsBlockedByMoveInFlightLocked(entry.Path))
                    return DokanResult.SharingViolation;
                if (_activeWrites.Keys.Any(p => p.StartsWith(prefix, StringComparison.Ordinal)))
                    return DokanResult.DirectoryNotEmpty;
            }
            return DokanResult.Success;
        }
        catch (Exception error)
        {
            return MapError(error, fileName);
        }
    }

    public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (info.Context is SyntheticVolumeFileHandle)
            return DokanResult.AccessDenied;
        if (info.Context is FileHandle { IsCleanedUp: true })
            return DokanResult.AccessDenied;

        try
        {
            var oldPath = info.Context is FileHandle moveCtx && moveCtx.VaultPath.Length > 0
                ? moveCtx.VaultPath
                : ToVaultPath(oldName);
            var newPath = ToVaultPath(newName);
            if (oldPath.Length == 0 || newPath.Length == 0)
                return DokanResult.AccessDenied;
            if (info.Context is not FileHandle { WriteSession: not null } && string.Equals(oldPath, newPath, StringComparison.Ordinal))
                return DokanResult.Success;

            return Sync(ct => WithTimeoutHeartbeatAsync(info, () => MoveFileAsync(oldPath, newPath, replace, info, ct)));
        }
        catch (Exception error)
        {
            return MapError(error, oldName);
        }
    }

    private async Task<NtStatus> MoveFileAsync(string oldPath, string newPath, bool replace, IDokanFileInfo info, CancellationToken ct)
    {
        var ctxSession = (info.Context as FileHandle)?.WriteSession;
        if (ctxSession is not null)
            await ctxSession.EnterGateAsync(ct).ConfigureAwait(false);
        try
        {
            if (info.Context is FileHandle moveCtx)
            {
                if (moveCtx.IsCleanedUp) return DokanResult.AccessDenied;
                if (moveCtx.VaultPath.Length > 0) oldPath = moveCtx.VaultPath;
            }
            if (oldPath.Length == 0 || newPath.Length == 0)
                return DokanResult.AccessDenied;
            if (string.Equals(oldPath, newPath, StringComparison.Ordinal))
                return DokanResult.Success;
            var leafChanged = !string.Equals(LeafName(oldPath), LeafName(newPath), StringComparison.Ordinal);
            if (!IsValidLeafName(newPath, requireCanonical: leafChanged))
                return NtStatus.ObjectNameInvalid;

            VaultEntry? sourceExpectedEntry = (info.Context as FileHandle)?.ExpectedEntry;
            if (info.Context is not FileHandle)
            {
                var (preSource, _, _) = await LookupEntryAsync(oldPath, ct).ConfigureAwait(false);
                if (preSource is not null)
                {
                    oldPath = preSource.Path;
                    sourceExpectedEntry = preSource;
                }
                else
                {
                    var (oldParentRaw, oldLeafRaw) = SplitParent(oldPath);
                    if (oldParentRaw.Length > 0 && !HasValidCachedDirectory(oldParentRaw))
                    {
                        var (oldParentEntry, _, _) = await LookupEntryAsync(oldParentRaw, ct).ConfigureAwait(false);
                        if (oldParentEntry is { IsDirectory: true })
                            oldPath = CombineCanonical(oldParentEntry.Path, oldLeafRaw);
                    }
                }
            }
            var (destParentRaw, destLeafRaw) = SplitParent(newPath);
            if (destParentRaw.Length > 0 && !HasValidCachedDirectory(destParentRaw))
            {
                var (destParentEntry, _, _) = await LookupEntryAsync(destParentRaw, ct).ConfigureAwait(false);
                if (destParentEntry is { IsDirectory: true })
                    newPath = CombineCanonical(destParentEntry.Path, destLeafRaw);
            }
            if (string.Equals(oldPath, newPath, StringComparison.Ordinal))
                return DokanResult.Success;

            var caseOnly = ParentOrdinalLeafIgnoreCaseComparer.Instance.Equals(oldPath, newPath);

            // Enforce strict sharing on _activeWrites and in-flight moves: only the owning handle of a non-streaming
            // uncommitted new file may rename it, and renaming over or across any active write / move is SharingViolation.
            WriteSession? ownedUncommitted = null;
            MoveReservation moveReservation;
            lock (_activeWritesLock)
            {
                if (IsBlockedByMoveInFlightLocked(oldPath) || (!caseOnly && IsBlockedByMoveInFlightLocked(newPath)))
                    return DokanResult.SharingViolation;

                foreach (var (writePath, activeWrite) in _activeWrites)
                {
                    var isOwnHandleSession = info.Context is FileHandle ownFh && ReferenceEquals(ownFh.WriteSession, activeWrite);
                    if (IsStrictDescendantOrdinal(writePath, oldPath) || IsStrictDescendantOrdinal(oldPath, writePath))
                        return DokanResult.SharingViolation;
                    if (!caseOnly && !isOwnHandleSession
                        && (IsStrictDescendantOrdinal(writePath, newPath) || IsStrictDescendantOrdinal(newPath, writePath)
                            || string.Equals(writePath, newPath, StringComparison.Ordinal)))
                        return DokanResult.SharingViolation;

                    if (ParentOrdinalLeafIgnoreCaseComparer.Instance.Equals(writePath, oldPath)
                        && (string.Equals(writePath, oldPath, StringComparison.Ordinal)
                            || (sourceExpectedEntry is not null
                                && SamePeerFile(oldPath, sourceExpectedEntry, activeWrite.CurrentVaultPath, activeWrite.ExpectedEntry))))
                    {
                        if (isOwnHandleSession)
                        {
                            if (!activeWrite.ExistedInVault && !activeWrite.IsStreaming && !activeWrite.IsFaulted)
                            {
                                ownedUncommitted = activeWrite;
                            }
                            else if (!activeWrite.IsDirty && !activeWrite.IsStreaming && !activeWrite.IsFaulted)
                            {
                                // Already committed cleanly on this handle (e.g. after FlushFileBuffers or Eager Commit):
                                // fall through to perform server-side Move/Replace in the vault.
                            }
                            else
                            {
                                return DokanResult.SharingViolation;
                            }
                        }
                        else
                        {
                            return DokanResult.SharingViolation;
                        }
                    }
                }

                moveReservation = new MoveReservation(oldPath, newPath);
                _movesInFlight.Add(moveReservation);
            }

            try
            {
                if (ownedUncommitted is not null)
                {
                    var (destForNew, destParentExistsForNew, _) = await LookupEntryAsync(newPath, ct).ConfigureAwait(false);
                    if (!destParentExistsForNew) return DokanResult.PathNotFound;

                    if (destForNew is not null && (!caseOnly || !string.Equals(destForNew.Path, ownedUncommitted.CurrentVaultPath, StringComparison.Ordinal)))
                    {
                        if (!replace) return DokanResult.AlreadyExists;
                        if (destForNew.IsDirectory) return DokanResult.AccessDenied;
                        if (ownedUncommitted.IsFaulted || ownedUncommitted.HasIncompleteLargePreSizedRam())
                            return DokanResult.NotImplemented;

                        var activeHandle = (FileHandle)info.Context!;
                        var sameParentForReplace = string.Equals(SplitParent(oldPath).Parent, SplitParent(newPath).Parent, StringComparison.Ordinal);
                        var newParentObjectId = sameParentForReplace
                            ? (ownedUncommitted.ExpectedParentObjectId ?? activeHandle.ExpectedParentObjectId)
                            : LookupCachedDirectoryObjectId(SplitParent(newPath).Parent);
                        VaultEntry? prevSessionExpected;
                        VaultEntry? prevHandleExpected;
                        string? prevSessionParentId;
                        string? prevHandleParentId;
                        lock (_activeWritesLock)
                        {
                            if (HasConflictingActiveWriteLocked(newPath, destForNew, ownedUncommitted))
                                return DokanResult.SharingViolation;
                            prevSessionExpected = ownedUncommitted.ExpectedEntry;
                            prevHandleExpected = activeHandle.ExpectedEntry;
                            prevSessionParentId = ownedUncommitted.ExpectedParentObjectId;
                            prevHandleParentId = activeHandle.ExpectedParentObjectId;
                            // Keep oldPath reserved alongside newPath while CommitSessionAsync runs so no concurrent CreateNew(oldPath) can steal it mid-commit.
                            ownedUncommitted.UpdatePath(newPath, newParentObjectId);
                            ownedUncommitted.UpdateExpectedEntry(destForNew);
                            _activeWrites[newPath] = ownedUncommitted;
                            activeHandle.UpdatePath(newPath, newParentObjectId);
                            activeHandle.UpdateExpectedEntry(destForNew);
                        }

                        if (ownedUncommitted.IsDirty || !ownedUncommitted.HasCommittedOnHandle)
                        {
                            var wasDirty = ownedUncommitted.IsDirty;
                            ownedUncommitted.MarkDirtyForCreateIfClean();
                            try
                            {
                                await CommitSessionAsync(activeHandle, ownedUncommitted, info, keepRamForFurtherWrites: true, ct, gateAlreadyHeld: ReferenceEquals(ctxSession, ownedUncommitted)).ConfigureAwait(false);
                            }
                            catch
                            {
                                if (!wasDirty)
                                    ownedUncommitted.RestoreCleanAfterFailedCommit();
                                lock (_activeWritesLock)
                                {
                                    _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(newPath, ownedUncommitted));
                                    ownedUncommitted.UpdatePath(oldPath, prevSessionParentId);
                                    ownedUncommitted.UpdateExpectedEntry(prevSessionExpected);
                                    activeHandle.UpdatePath(oldPath, prevHandleParentId);
                                    activeHandle.UpdateExpectedEntry(prevHandleExpected);
                                    if (ownedUncommitted.IsFaulted)
                                        _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(oldPath, ownedUncommitted));
                                    else
                                        _activeWrites[oldPath] = ownedUncommitted;
                                }
                                throw;
                            }
                        }

                        lock (_activeWritesLock)
                        {
                            _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(oldPath, ownedUncommitted));
                            _activeWrites[newPath] = ownedUncommitted;
                        }

                        var oldParentUncommitted = SplitParent(oldPath).Parent;
                        var newParentUncommitted = SplitParent(newPath).Parent;
                        var committedReplacedEntry = activeHandle.ExpectedEntry;
                        if (committedReplacedEntry is not null
                            && !committedReplacedEntry.IsDirectory
                            && string.Equals(committedReplacedEntry.Path, newPath, StringComparison.Ordinal)
                            && !DirectoryHasCollisionOrDisambiguation(oldParentUncommitted, oldPath)
                            && !DirectoryHasCollisionOrDisambiguation(newParentUncommitted, committedReplacedEntry.Path))
                        {
                            RemoveCachedEntry(oldParentUncommitted, oldPath);
                            UpsertCachedEntry(newParentUncommitted, committedReplacedEntry);
                        }
                        else
                        {
                            RemoveCachedEntry(oldParentUncommitted, oldPath);
                            InvalidateDirectory(oldParentUncommitted);
                            InvalidateDirectory(newParentUncommitted);
                        }
                        return DokanResult.Success;
                    }

                    var sameParentForMove = string.Equals(SplitParent(oldPath).Parent, SplitParent(newPath).Parent, StringComparison.Ordinal);
                    var movedNewParentObjectId = sameParentForMove
                        ? (ownedUncommitted.ExpectedParentObjectId ?? (info.Context as FileHandle)?.ExpectedParentObjectId)
                        : LookupCachedDirectoryObjectId(SplitParent(newPath).Parent);
                    lock (_activeWritesLock)
                    {
                        if (!caseOnly && HasConflictingActiveWriteLocked(newPath, null, ownedUncommitted))
                            return DokanResult.SharingViolation;
                        if (!caseOnly)
                        {
                            ownedUncommitted.UpdateExpectedEntry(null);
                            if (info.Context is FileHandle fhTarget) fhTarget.UpdateExpectedEntry(null);
                        }
                        _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(oldPath, ownedUncommitted));
                        ownedUncommitted.UpdatePath(newPath, movedNewParentObjectId);
                        _activeWrites[newPath] = ownedUncommitted;
                        if (info.Context is FileHandle activeHandle)
                            activeHandle.UpdatePath(newPath, movedNewParentObjectId);
                    }
                    return DokanResult.Success;
                }

                var (source, _, _) = await LookupEntryAsync(oldPath, ct).ConfigureAwait(false);
                if (source is null) return DokanResult.FileNotFound;
                var boundMoveHandle = info.Context as FileHandle;
                if (boundMoveHandle is not null && boundMoveHandle.IsDirectory != source.IsDirectory)
                {
                    InvalidateAllDirectories();
                    return DokanResult.FileNotFound;
                }
                var boundSourceObjectId = sourceExpectedEntry?.ObjectId is { Length: > 0 } expObjId
                    ? expObjId
                    : (source.ObjectId is { Length: > 0 } srcObjId ? srcObjId : null);
                if (source.IsDirectory)
                {
                    if (sourceExpectedEntry?.ObjectId is { Length: > 0 } boundDirId)
                    {
                        var liveDirId = !string.IsNullOrEmpty(source.ObjectId)
                            ? source.ObjectId
                            : await _vault.DirectoryObjectIdAsync(source.Path, ct).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(liveDirId) && !string.Equals(liveDirId, boundDirId, StringComparison.Ordinal))
                        {
                            InvalidateAllDirectories();
                            return DokanResult.FileNotFound;
                        }
                    }
                    var oldDirPrefix = source.Path + "/";
                    lock (_activeWritesLock)
                    {
                        if (_activeWrites.Keys.Any(p => p.StartsWith(oldDirPrefix, StringComparison.Ordinal)))
                            return DokanResult.SharingViolation;
                        foreach (var open in _openHandles.Values)
                        {
                            if (ReferenceEquals(open, info.Context) || open.IsCleanedUp) continue;
                            if (open.VaultPath.StartsWith(oldDirPrefix, StringComparison.Ordinal))
                                return DokanResult.SharingViolation;
                        }
                    }
                }

                var (dest, destParentExists, _) = await LookupEntryAsync(newPath, ct).ConfigureAwait(false);
                if (!destParentExists) return DokanResult.PathNotFound;

                lock (_activeWritesLock)
                {
                    if (HasConflictingActiveWriteLocked(newPath, dest, ctxSession))
                        return DokanResult.SharingViolation;
                }

                var caseOnlyRename = ParentOrdinalLeafIgnoreCaseComparer.Instance.Equals(source.Path, newPath)
                    && (dest is null || AreSameFileIdentity(source, dest));
                var expectedSourceObjectId = boundSourceObjectId;
                if (!source.IsDirectory
                    && sourceExpectedEntry?.ObjectId is { Length: > 0 } boundSourceId
                    && source.ObjectId is { Length: > 0 } resolvedSourceId
                    && !string.Equals(resolvedSourceId, boundSourceId, StringComparison.Ordinal))
                {
                    InvalidateAllDirectories();
                    return DokanResult.FileNotFound;
                }
                if (info.Context is FileHandle handle
                    && (!handle.HasDataOrDeleteAccess || handle.ExpectedEntry?.Revision == source.Revision))
                {
                    handle.DisposeReadHandle();
                }

                var moved = false;
                var replacedExisting = false;
                if (dest is not null && !caseOnlyRename)
                {
                    if (!replace) return DokanResult.AlreadyExists;
                    if (dest.IsDirectory || source.IsDirectory) return DokanResult.AccessDenied;

                    if (dest.Revision is { Length: > 0 } targetVersion)
                    {
                        moved = await _vault.ReplaceAsync(source.Path, newPath, targetVersion, expectedSourceObjectId, expectedSourceVersion: null, ct).ConfigureAwait(false);
                        if (!moved)
                        {
                            if (_vault is PassthroughDriveBackend)
                                InvalidateAllDirectories();
                            else
                            {
                                InvalidateDirectory(SplitParent(source.Path).Parent);
                                InvalidateDirectory(SplitParent(newPath).Parent);
                            }
                            return DokanResult.SharingViolation;
                        }
                        replacedExisting = true;
                    }
                    else
                    {
                        InvalidateDirectory(SplitParent(newPath).Parent);
                        return DokanResult.SharingViolation;
                    }
                }
                else
                {
                    moved = await _vault.MoveAsync(source.Path, newPath, expectedSourceObjectId, expectedSourceVersion: null, ct).ConfigureAwait(false);
                }

                if (!moved)
                {
                    if (_vault is PassthroughDriveBackend)
                    {
                        InvalidateAllDirectories();
                    }
                    else
                    {
                        InvalidateDirectory(SplitParent(source.Path).Parent);
                        InvalidateDirectory(SplitParent(newPath).Parent);
                        if (source.IsDirectory)
                        {
                            InvalidateSubtree(source.Path);
                            InvalidateSubtree(newPath);
                        }
                    }
                    return DokanResult.FileNotFound;
                }

                VaultEntry? movedEntry = null;
                if (!source.IsDirectory)
                {
                    if (!_vault.Index.Entries.TryGetValue(DriveNameCodec.NormalizePath(newPath), out movedEntry)
                        || movedEntry.IsDirectory
                        || !string.Equals(movedEntry.Path, newPath, StringComparison.Ordinal))
                    {
                        if (_vault is PassthroughDriveBackend passthrough && !string.IsNullOrEmpty(source.ObjectId)
                            && passthrough.TryGetEntryById(source.ObjectId) is { IsDirectory: false } resolvedById)
                        {
                            movedEntry = resolvedById;
                            newPath = resolvedById.Path;
                        }
                        else
                        {
                            movedEntry = await _vault.CurrentFileAsync(newPath, ct).ConfigureAwait(false);
                        }
                    }
                }

                var sameParentCommittedMove = string.Equals(SplitParent(oldPath).Parent, SplitParent(newPath).Parent, StringComparison.Ordinal);
                var movedTargetParentObjectId = LookupCachedDirectoryObjectId(SplitParent(newPath).Parent);
                lock (_activeWritesLock)
                {
                    if (info.Context is FileHandle movedHandle)
                    {
                        var targetParentIdForHandle = sameParentCommittedMove
                            ? (movedHandle.ExpectedParentObjectId ?? movedTargetParentObjectId)
                            : movedTargetParentObjectId;
                        if (movedHandle.WriteSession is { } ws &&
                            _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(oldPath, ws)))
                        {
                            ws.UpdatePath(newPath, targetParentIdForHandle);
                            _activeWrites[newPath] = ws;
                        }
                        movedHandle.UpdatePath(newPath, targetParentIdForHandle);
                    }

                    if (!source.IsDirectory)
                    {
                        foreach (var open in _openHandles.Values)
                        {
                            if (ReferenceEquals(open, info.Context)) continue;
                            var openOldPath = open.VaultPath;
                            if (!SamePeerFile(openOldPath, open.ExpectedEntry, source.Path, source)) continue;
                            var peerParentId = sameParentCommittedMove
                                ? (open.ExpectedParentObjectId ?? movedTargetParentObjectId)
                                : movedTargetParentObjectId;
                            if (open.WriteSession is { } ws && _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(openOldPath, ws)))
                            {
                                ws.UpdatePath(newPath, peerParentId);
                                _activeWrites[newPath] = ws;
                            }
                            open.UpdatePath(newPath, peerParentId);
                            if (replacedExisting
                                && movedEntry is not null
                                && !string.Equals(movedEntry.ObjectId, source.ObjectId, StringComparison.Ordinal)
                                && !open.IsCleanedUp
                                && open.ExpectedEntry?.Revision == source.Revision
                                && SameContentRevision(open.ExpectedEntry, movedEntry, allowCrossObjectMd5Match: true)
                                && (open.WriteSession is null || (!open.WriteSession.IsDirty && !open.WriteSession.IsStreaming)))
                            {
                                open.DisposeReadHandle();
                            }
                            if (!open.IsCleanedUp
                                && movedEntry is not null
                                && !open.HasActiveReadHandle
                                && open.ExpectedEntry?.Revision == source.Revision
                                && SameContentRevision(open.ExpectedEntry, movedEntry, allowCrossObjectMd5Match: replacedExisting)
                                && (open.WriteSession is null || (!open.WriteSession.IsDirty && !open.WriteSession.IsStreaming)))
                            {
                                open.UpdateCommittedMetadataOnly(movedEntry);
                                open.WriteSession?.SyncCommittedMetadata(movedEntry);
                            }
                            else if (!open.IsCleanedUp)
                            {
                                if (open.ExpectedEntry is { } boundOpenEntry)
                                    open.UpdateExpectedEntry(boundOpenEntry with { Path = newPath });
                                if (open.WriteSession is { ExpectedEntry: { } boundOpenWsEntry } boundOpenWs)
                                    boundOpenWs.UpdateExpectedEntry(boundOpenWsEntry with { Path = newPath });
                            }
                        }
                    }
                    else
                    {
                        var oldDir = source.Path;
                        var oldPrefix = oldDir + "/";
                        var dirComparison = DirectoryHasCaseCollision(SplitParent(oldDir).Parent)
                            ? StringComparison.Ordinal
                            : StringComparison.OrdinalIgnoreCase;
                        foreach (var open in _openHandles.Values)
                        {
                            if (ReferenceEquals(open, info.Context)) continue;
                            var openOldPath = open.VaultPath;
                            string? openNewPath = null;
                            if (openOldPath.Equals(oldDir, dirComparison))
                                openNewPath = newPath;
                            else if (openOldPath.StartsWith(oldPrefix, dirComparison))
                                openNewPath = newPath + openOldPath[oldDir.Length..];
                            if (openNewPath is null) continue;
                            var openParentId = openOldPath.Equals(oldDir, dirComparison)
                                ? movedTargetParentObjectId
                                : open.ExpectedParentObjectId;
                            if (open.WriteSession is { } ws && _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(openOldPath, ws)))
                            {
                                ws.UpdatePath(openNewPath, openParentId);
                                _activeWrites[openNewPath] = ws;
                            }
                            open.UpdatePath(openNewPath, openParentId);
                        }
                    }
                }

                if (info.Context is FileHandle movedCtxHandle && movedEntry is not null)
                {
                    if (!movedCtxHandle.HasDataOrDeleteAccess)
                    {
                        movedCtxHandle.UpdateCommittedMetadataOnly(movedEntry);
                    }
                    else if (movedCtxHandle.ExpectedEntry?.Revision == source.Revision
                        && SameContentRevision(movedCtxHandle.ExpectedEntry, movedEntry, allowCrossObjectMd5Match: replacedExisting)
                        && (movedCtxHandle.WriteSession is null || (!movedCtxHandle.WriteSession.IsDirty && !movedCtxHandle.WriteSession.IsStreaming)))
                    {
                        if (replacedExisting && !string.Equals(movedEntry.ObjectId, source.ObjectId, StringComparison.Ordinal))
                            movedCtxHandle.DisposeReadHandle();
                        movedCtxHandle.WriteSession?.SyncCommittedMetadata(movedEntry);
                        if (!movedCtxHandle.HasActiveReadHandle)
                            movedCtxHandle.UpdateCommittedMetadataOnly(movedEntry);
                    }
                    else
                    {
                        if (movedCtxHandle.ExpectedEntry is { } boundHandleEntry)
                            movedCtxHandle.UpdateExpectedEntry(boundHandleEntry with { Path = newPath });
                        if (movedCtxHandle.WriteSession is { ExpectedEntry: { } boundSessionEntry } boundSession)
                            boundSession.UpdateExpectedEntry(boundSessionEntry with { Path = newPath });
                    }
                }

                var oldParent = SplitParent(source.Path).Parent;
                var newParent = SplitParent(newPath).Parent;
                if (!source.IsDirectory
                    && movedEntry is not null
                    && !movedEntry.IsDirectory
                    && string.Equals(movedEntry.Path, newPath, StringComparison.Ordinal)
                    && !DirectoryHasCollisionOrDisambiguation(oldParent, source.Path)
                    && !DirectoryHasCollisionOrDisambiguation(newParent, movedEntry.Path))
                {
                    RemoveCachedEntry(oldParent, source.Path);
                    UpsertCachedEntry(newParent, movedEntry);
                }
                else
                {
                    InvalidateDirectory(oldParent);
                    InvalidateDirectory(newParent);
                    if (source.IsDirectory)
                    {
                        InvalidateSubtree(source.Path);
                        InvalidateSubtree(newPath);
                    }
                }
                return DokanResult.Success;
            }
            finally
            {
                lock (_activeWritesLock)
                {
                    _movesInFlight.Remove(moveReservation);
                }
            }
        }
        finally
        {
            ctxSession?.ExitGate();
        }
    }

    private static bool SameContentRevision(VaultEntry? expected, VaultEntry? moved, bool allowCrossObjectMd5Match)
    {
        if (expected?.Revision is not { Length: > 0 } revA || moved?.Revision is not { Length: > 0 } revB)
            return false;
        if (string.Equals(revA, revB, StringComparison.Ordinal))
            return true;
        if (!allowCrossObjectMd5Match)
            return false;
        if (expected.ObjectId is { Length: > 0 } idA && moved.ObjectId is { Length: > 0 } idB
            && !string.Equals(idA, idB, StringComparison.Ordinal)
            && revA.StartsWith($"md5:{idA}:", StringComparison.Ordinal)
            && revB.StartsWith($"md5:{idB}:", StringComparison.Ordinal))
        {
            return string.Equals(revA[($"md5:{idA}:".Length)..], revB[($"md5:{idB}:".Length)..], StringComparison.Ordinal);
        }
        return false;
    }

    public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info) =>
        info.Context is SyntheticVolumeFileHandle ? DokanResult.AccessDenied : DokanResult.Success;

    public NtStatus SetFileTime(string fileName, DateTime? creationTime, DateTime? lastAccessTime, DateTime? lastWriteTime, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (info.Context is SyntheticVolumeFileHandle)
            return DokanResult.AccessDenied;
        if (lastWriteTime is not { } ts || ts.Year < 1601)
            return DokanResult.Success;
        var utc = ts.Kind == DateTimeKind.Utc ? ts : ts.ToUniversalTime();
        if (utc <= MinValidFileTimeUtc)
            return DokanResult.Success;
        if (info.Context is not FileHandle handle || handle.IsDirectory || handle.IsCleanedUp)
            return DokanResult.Success;

        try
        {
            return Sync(ct => WithTimeoutHeartbeatAsync(info, () => SetFileTimeAsync(handle, utc, ct)));
        }
        catch (Exception error)
        {
            return MapError(error, handle.VaultPath);
        }
    }

    private async Task<NtStatus> SetFileTimeAsync(FileHandle handle, DateTime utc, CancellationToken ct)
    {
        WriteSession? gatedSession = null;
        MoveReservation? timeReservation = null;
        while (true)
        {
            if (handle.IsCleanedUp)
            {
                gatedSession?.ExitGate();
                return DokanResult.Success;
            }
            WriteSession? candidate;
            lock (_activeWritesLock)
            {
                if (IsBlockedByMoveInFlightLocked(handle.VaultPath))
                {
                    gatedSession?.ExitGate();
                    return DokanResult.SharingViolation;
                }
                var peerActive = FindPeerActiveWriteLocked(handle.VaultPath, handle.ExpectedEntry);
                candidate = peerActive ?? handle.WriteSession;
                if ((candidate is null && gatedSession is null)
                    || (ReferenceEquals(candidate, gatedSession) && (peerActive is null || ReferenceEquals(peerActive, handle.WriteSession))))
                {
                    if (handle.IsCleanedUp)
                    {
                        gatedSession?.ExitGate();
                        return DokanResult.Success;
                    }
                    var reservePath = handle.VaultPath;
                    if (reservePath.Length > 0)
                    {
                        timeReservation = new MoveReservation(reservePath, reservePath);
                        _movesInFlight.Add(timeReservation);
                    }
                    break;
                }
            }
            if (ReferenceEquals(candidate, gatedSession))
                break;
            gatedSession?.ExitGate();
            gatedSession = candidate;
            if (gatedSession is not null)
                await gatedSession.EnterGateAsync(ct).ConfigureAwait(false);
        }

        try
        {
            if (handle.IsCleanedUp)
                return DokanResult.Success;

            var session = handle.WriteSession;
            WriteSession? otherActive = null;
            lock (_activeWritesLock)
            {
                var path = handle.VaultPath;
                if (IsBlockedByMoveInFlightLocked(path, timeReservation))
                    return DokanResult.SharingViolation;
                otherActive = FindPeerActiveWriteLocked(path, handle.ExpectedEntry, ignoreSession: session);
            }
            var prevModified = handle.ModifiedUtc;
            var prevPending = handle.PendingTimestampSyncUtc;
            var prevSessionTs = session?.CaptureLastWriteState();
            handle.SetModifiedUtc(utc);
            if (otherActive is not null && (otherActive.IsDirty || otherActive.IsStreaming))
            {
                otherActive.SetLastWriteUtc(utc);
                foreach (var open in _openHandles.Values)
                {
                    if (ReferenceEquals(open.WriteSession, otherActive))
                        open.SetModifiedUtc(utc);
                }
                handle.ClearPendingTimestampSync(utc);
                return DokanResult.Success;
            }

            if (session is not null && (session.IsDirty || session.IsStreaming))
            {
                return DokanResult.Success;
            }

            var cleanPeerActive = otherActive is not null && !otherActive.IsDirty && !otherActive.IsStreaming && !otherActive.IsFaulted
                ? otherActive
                : null;

            if (handle.ExistedInVault
                && (session is null || (!session.IsDirty && !session.IsStreaming && !session.IsFaulted)))
            {
                var expected = handle.ExpectedEntry ?? cleanPeerActive?.ExpectedEntry;
                if (expected is null || Math.Abs((expected.ModifiedUtc.UtcDateTime - utc).TotalMilliseconds) >= 1.0)
                {
                    try
                    {
                        await ApplyPendingTimestampAsync(handle, session, utc, ct, cleanPeerActive).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        handle.RestorePendingTimestampOnFailure(prevModified, prevPending);
                        if (prevSessionTs is { } prevTs)
                            session?.RestoreLastWriteState(prevTs.LastWriteUtc, prevTs.ExplicitLastWriteUtc);
                        return MapError(error, handle.VaultPath);
                    }
                }
                else
                {
                    handle.ClearPendingTimestampSync(utc);
                }
            }
            return DokanResult.Success;
        }
        finally
        {
            if (timeReservation is not null)
            {
                lock (_activeWritesLock)
                    _movesInFlight.Remove(timeReservation);
            }
            gatedSession?.ExitGate();
        }
    }

    public NtStatus LockFile(string fileName, long offset, long length, IDokanFileInfo info) => DokanResult.Success;

    public NtStatus UnlockFile(string fileName, long offset, long length, IDokanFileInfo info) => DokanResult.Success;

    private void TriggerQuotaRefreshIfNeeded()
    {
        if (_quotaProvider is null || Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested) return;
        if (Environment.TickCount64 < Volatile.Read(ref _quotaExpiresAtTicks)) return;
        if (Interlocked.CompareExchange(ref _quotaRefreshing, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var quota = await _quotaProvider(timeout.Token).ConfigureAwait(false);
                lock (_quotaLock)
                {
                    if (quota is { Total: > 0 } valid)
                        _cachedQuota = (valid.Total, Math.Max(0L, Math.Min(valid.Free, valid.Total)));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception) { }
            finally
            {
                Volatile.Write(ref _quotaExpiresAtTicks, Environment.TickCount64 + (long)QuotaTtl.TotalMilliseconds);
                Volatile.Write(ref _quotaRefreshing, 0);
            }
        });
    }

    public NtStatus GetDiskFreeSpace(out long freeBytesAvailable, out long totalNumberOfBytes, out long totalNumberOfFreeBytes, IDokanFileInfo info)
    {
        TriggerQuotaRefreshIfNeeded();
        (long Total, long Free)? cached;
        lock (_quotaLock) cached = _cachedQuota;
        if (cached is { } quota)
        {
            totalNumberOfBytes = quota.Total;
            freeBytesAvailable = quota.Free;
            totalNumberOfFreeBytes = quota.Free;
            return DokanResult.Success;
        }
        totalNumberOfBytes = 1L << 40;
        freeBytesAvailable = 1L << 39;
        totalNumberOfFreeBytes = 1L << 39;
        return DokanResult.Success;
    }

    public NtStatus GetVolumeInformation(out string volumeLabel, out FileSystemFeatures features, out string fileSystemName, out uint maximumComponentLength, IDokanFileInfo info)
    {
        volumeLabel = _volumeLabel;
        features = FileSystemFeatures.CasePreservedNames | FileSystemFeatures.UnicodeOnDisk;
        fileSystemName = AppBrand.Name;
        maximumComponentLength = 256;
        return DokanResult.Success;
    }

    public NtStatus GetFileSecurity(string fileName, out FileSystemSecurity? security, AccessControlSections sections, IDokanFileInfo info)
    {
        security = null;
        return DokanResult.NotImplemented;
    }

    public NtStatus SetFileSecurity(string fileName, FileSystemSecurity security, AccessControlSections sections, IDokanFileInfo info) =>
        DokanResult.NotImplemented;

    public NtStatus Mounted(string mountPoint, IDokanFileInfo info)
    {
        TriggerQuotaRefreshIfNeeded();
        return DokanResult.Success;
    }

    public NtStatus Unmounted(IDokanFileInfo info) => DokanResult.Success;

    public NtStatus FindStreams(string fileName, out IList<FileInformation> streams, IDokanFileInfo info)
    {
        streams = [];
        return DokanResult.NotImplemented;
    }

    public Task DrainAndDisposeAsync()
    {
        lock (_drainLock)
        {
            Volatile.Write(ref _disposed, 1);
            return _drainTask ??= DrainAndDisposeCoreAsync();
        }
    }

    private async Task DrainAndDisposeCoreAsync()
    {
        var handles = _openHandles.Values.ToArray();
        var pendingUploads = new List<Task>(handles.Length);
        List<string>? abortedDirtyPaths = null;
        foreach (var handle in handles)
        {
            if (handle.WriteSession is { } session)
            {
                if (session.IsDirty || session.IsStreaming)
                {
                    var dirtyPath = session.CurrentVaultPath;
                    if (dirtyPath.Length > 0)
                        (abortedDirtyPaths ??= []).Add(dirtyPath);
                }
                session.Abort();
                var upload = session.WaitForUploadAsync();
                if (!upload.IsCompleted) pendingUploads.Add(upload);
            }
        }
        if (pendingUploads.Count > 0)
        {
            try { await Task.WhenAll(pendingUploads).ConfigureAwait(false); }
            catch (Exception) { }
        }
        foreach (var handle in handles)
            handle.Dispose();
        _openHandles.Clear();
        if (abortedDirtyPaths is not null)
        {
            var drainError = new IOException(Loc.T("Google ドライブへのアップロードに失敗しました"));
            foreach (var dirtyPath in abortedDirtyPaths.Distinct(StringComparer.OrdinalIgnoreCase))
                RecordSaveFailureAndNotify(dirtyPath, drainError);
        }
        await _pendingFlushGate.WaitAsync().ConfigureAwait(false);
        try
        {
            PendingSave[] leftover;
            List<(string VaultPath, Exception Error)>? toNotify = null;
            List<byte[]>? toWipe = null;
            lock (_pendingSavesLock)
            {
                leftover = _pendingSaves.ToArray();
                _pendingSaves.Clear();
                _pendingSaveBytes = 0;
                foreach (var item in leftover)
                {
                    if (item.Retire() is { } buf) (toWipe ??= []).Add(buf);
                    if (!item.IsFailureNotified)
                    {
                        item.AlertState = FailureAlertState.Notified;
                        (toNotify ??= []).Add((item.VaultPath, item.LastError ?? new IOException(Loc.T("Google ドライブへのアップロードに失敗しました"))));
                    }
                }
            }
            if (toWipe is not null)
            {
                foreach (var buf in toWipe) CryptographicOperations.ZeroMemory(buf);
            }
            if (toNotify is not null)
            {
                foreach (var (path, err) in toNotify)
                    RecordSaveFailureAndNotify(path, err);
            }
        }
        finally
        {
            _pendingFlushGate.Release();
        }
        lock (_activeWritesLock)
        {
            _activeWrites.Clear();
            _movesInFlight.Clear();
        }
        lock (_dirCacheSync)
        {
            _dirCache.Clear();
            _dirGeneration.Clear();
        }
        foreach (var (_, gate) in _dirLocks.ToArray())
            gate.Dispose();
        _dirLocks.Clear();
        _streamingSlots.Dispose();
    }

    public void Dispose()
    {
        var task = DrainAndDisposeAsync();
        if (task.IsCompletedSuccessfully) return;
        if (SynchronizationContext.Current is not null)
            Task.Run(() => task).GetAwaiter().GetResult();
        else
            task.GetAwaiter().GetResult();
    }

    // ---------------------------------------------------------------- per-handle read/write state

    private sealed class FileHandle : IDisposable
    {
        private sealed class RefCountedReadHandle(VaultReadHandle handle)
        {
            private int _refs = 1;
            public VaultReadHandle Handle { get; } = handle;

            public bool TryAddRef()
            {
                while (true)
                {
                    var current = Volatile.Read(ref _refs);
                    if (current <= 0) return false;
                    if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                        return true;
                }
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref _refs) == 0)
                    Handle.Dispose();
            }
        }

        private readonly IVaultBackend _vault;
        private readonly SemaphoreSlim _openGate = new(1, 1);
        private readonly object _handleLock = new();
        private RefCountedReadHandle? _readHandle;
        private string _vaultPath;
        private string? _expectedParentObjectId;
        private bool _existedInVault;
        private VaultEntry? _expectedEntry;
        private long _fileSize;
        private DateTime _modifiedUtc;
        private DateTime? _pendingTimestampSyncUtc;
        private int _cleanedUp;
        private int _disposed;

        public FileHandle(long id, IVaultBackend vault, string vaultPath, bool isDirectory, long fileSize, DateTime modifiedUtc, bool existedInVault, CancellationToken providerStop, VaultEntry? expectedEntry, WriteSession? writeSession, bool hasDataOrDeleteAccess = false, string? expectedParentObjectId = null)
        {
            _ = providerStop;
            Id = id;
            _vault = vault;
            _vaultPath = vaultPath;
            _expectedParentObjectId = expectedParentObjectId;
            IsDirectory = isDirectory;
            _existedInVault = existedInVault;
            _expectedEntry = expectedEntry;
            _fileSize = fileSize;
            _modifiedUtc = modifiedUtc;
            WriteSession = writeSession;
            HasDataOrDeleteAccess = hasDataOrDeleteAccess;
        }

        public long Id { get; }
        public string VaultPath { get { lock (_handleLock) return _vaultPath; } }
        public string? ExpectedParentObjectId { get { lock (_handleLock) return _expectedParentObjectId; } }
        public bool IsDirectory { get; }
        public bool HasDataOrDeleteAccess { get; }
        public bool HasActiveReadHandle { get { lock (_handleLock) return _readHandle is not null; } }
        public DateTime ModifiedUtc { get { lock (_handleLock) return _modifiedUtc; } }
        public bool ExistedInVault { get { lock (_handleLock) return _existedInVault; } }
        public VaultEntry? ExpectedEntry { get { lock (_handleLock) return _expectedEntry; } }
        public long CurrentFileSize { get { lock (_handleLock) return _fileSize; } }
        public DateTime? PendingTimestampSyncUtc { get { lock (_handleLock) return _pendingTimestampSyncUtc; } }
        public WriteSession? WriteSession { get; private set; }
        public bool IsCleanedUp => Volatile.Read(ref _cleanedUp) != 0;

        public void UpdatePath(string newPath, string? expectedParentObjectId = null)
        {
            lock (_handleLock)
            {
                _vaultPath = newPath;
                _expectedParentObjectId = expectedParentObjectId;
            }
            WriteSession?.UpdatePath(newPath, expectedParentObjectId);
        }

        public void UpdateExpectedEntry(VaultEntry? entry)
        {
            lock (_handleLock) _expectedEntry = entry;
        }

        public void SetModifiedUtc(DateTime utc)
        {
            lock (_handleLock)
            {
                _modifiedUtc = utc;
                _pendingTimestampSyncUtc = utc;
            }
            WriteSession?.SetLastWriteUtc(utc);
        }

        public (string VaultPath, long FileSize, DateTime ModifiedUtc) SnapshotInfo()
        {
            lock (_handleLock) return (_vaultPath, _fileSize, _modifiedUtc);
        }

        public void RestorePendingTimestampOnFailure(DateTime prevModifiedUtc, DateTime? prevPendingUtc)
        {
            lock (_handleLock)
            {
                _modifiedUtc = prevModifiedUtc;
                _pendingTimestampSyncUtc = prevPendingUtc;
            }
        }

        public void ClearPendingTimestampSync(DateTime appliedUtc)
        {
            lock (_handleLock)
            {
                if (_pendingTimestampSyncUtc == appliedUtc)
                    _pendingTimestampSyncUtc = null;
            }
        }

        public void UpdateCommittedMetadataOnly(VaultEntry entry)
        {
            lock (_handleLock)
            {
                _existedInVault = true;
                _expectedEntry = entry;
                _fileSize = entry.PlaintextSize;
                _modifiedUtc = entry.ModifiedUtc.UtcDateTime;
                if (_pendingTimestampSyncUtc is { } pending
                    && Math.Abs((entry.ModifiedUtc.UtcDateTime - pending).TotalMilliseconds) < 1.0)
                {
                    _pendingTimestampSyncUtc = null;
                }
            }
        }

        public void UpdateCommittedSizeFallback(long committedSize)
        {
            lock (_handleLock)
            {
                _existedInVault = true;
                _expectedEntry = null;
                _fileSize = committedSize;
            }
        }

        public void RecordCommitted(VaultEntry entry)
        {
            UpdateCommittedMetadataOnly(entry);
            DisposeReadHandle();
        }

        public bool TryMarkCleanedUp() => Interlocked.Exchange(ref _cleanedUp, 1) == 0;

        public WriteSession EnsureWriteSession(StreamingControl streaming, CancellationToken stop)
        {
            if (WriteSession is { } existing) return existing;
            lock (_handleLock)
            {
                if (WriteSession is { } created) return created;
                var session = new WriteSession(
                    _vault,
                    _vaultPath,
                    _existedInVault,
                    _fileSize,
                    dirty: false,
                    _expectedEntry,
                    streaming,
                    stop,
                    _expectedParentObjectId,
                    _pendingTimestampSyncUtc);
                WriteSession = session;
                return session;
            }
        }

        private async Task<RefCountedReadHandle?> AcquireReadHandleAsync(CancellationToken ct)
        {
            lock (_handleLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return null;
                if (_readHandle is { } existing && existing.TryAddRef())
                    return existing;
            }

            await _openGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string vaultPath;
                long fileSize;
                string? revision;
                lock (_handleLock)
                {
                    if (Volatile.Read(ref _disposed) != 0) return null;
                    if (_readHandle is { } existing && existing.TryAddRef())
                        return existing;
                    vaultPath = _vaultPath;
                    fileSize = _fileSize;
                    revision = _expectedEntry?.Revision;
                }

                // Contract C: bind this handle to the exact revision observed at CreateFile or last commit; never stitch revisions.
                var opened = await _vault.OpenReadAsync(vaultPath, fileSize, revision, ct).ConfigureAwait(false);
                var wrapped = new RefCountedReadHandle(opened);
                lock (_handleLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        wrapped.Release();
                        return null;
                    }
                    wrapped.TryAddRef();
                    _readHandle = wrapped;
                    return wrapped;
                }
            }
            finally
            {
                _openGate.Release();
            }
        }

        public async Task<(NtStatus Status, int BytesRead)> ReadAsync(long offset, byte[] destination, CancellationToken ct)
        {
            if (WriteSession is { } session && (session.IsDirty || session.HasRetainedRam))
            {
                var (handled, status, count) = await session.ReadAsync(offset, destination, ct).ConfigureAwait(false);
                if (handled)
                    return (status, count);
            }

            if (destination.Length == 0)
                return (DokanResult.Success, 0);

            long fileSize;
            lock (_handleLock)
            {
                fileSize = _fileSize;
            }

            if (offset >= fileSize)
                return (DokanResult.Success, 0);

            var lease = await AcquireReadHandleAsync(ct).ConfigureAwait(false);
            if (lease is null)
                return (DokanResult.Unsuccessful, 0);

            try
            {
                var totalRead = 0;
                while (totalRead < destination.Length && offset + totalRead < fileSize)
                {
                    var n = await lease.Handle.ReadAsync(offset + totalRead, destination.AsMemory(totalRead), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    totalRead += n;
                }
                return (DokanResult.Success, totalRead);
            }
            finally
            {
                lease.Release();
            }
        }

        public void DisposeReadHandle()
        {
            if (Volatile.Read(ref _disposed) == 0) DetachReadHandle();
        }

        private void DetachReadHandle()
        {
            RefCountedReadHandle? detached;
            lock (_handleLock)
            {
                detached = _readHandle;
                _readHandle = null;
            }
            detached?.Release();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            DetachReadHandle();
            WriteSession?.Dispose();
            _openGate.Dispose();
        }
    }

    /// <summary>
    /// Zero-local-disk write session: buffers edits up to 16 MiB in RAM (supporting seeks, overwrites, and in-place
    /// updates), and seamlessly transitions sequential writes past 16 MiB to a bounded <see cref="Pipe"/> feeding
    /// <see cref="IVaultBackend.PutVersionAsync"/> directly so multi-GB uploads consume 0 disk bytes and bounded RAM.
    /// </summary>
    private sealed class WriteSession : IDisposable
    {
        private readonly IVaultBackend _vault;
        private readonly StreamingControl _streaming;
        private readonly CancellationToken _providerStop;
        private readonly CancellationTokenSource _abortCts = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _stateLock = new();
        private readonly SortedDictionary<long, byte[]> _reorderBuffer = new();
        private readonly List<(long Start, long End)> _ramWrittenRanges = [];

        private long _existingSize;
        private string _vaultPath;
        private string? _expectedParentObjectId;
        private VaultEntry? _expectedEntry;
        private VaultEntry? _lastCommittedEntry;
        private byte[]? _lastCommittedSha256;
        private MemoryStream? _ram;
        private long _ramLength;
        private Pipe? _pipe;
        private CancellationTokenSource? _uploadCts;
        private Task? _uploadTask;
        private long _streamedBytes;
        private long _highestWrittenEnd;
        private long? _declaredEndOfFile;
        private long? _preallocatedHint;
        private DateTime _lastWriteUtc;
        private DateTime? _committedModifiedUtc;

        /// <summary>The session's whole yes/no state, in one word that changes in single steps (<see cref="Change"/>).</summary>
        [Flags]
        private enum State
        {
            /// <summary>Holds an edit that is not in the vault yet.</summary>
            Dirty = 1,
            /// <summary>Nothing more is taken on this handle (an edit it cannot hold, or a stream that broke).</summary>
            Faulted = 2,
            Aborted = 4,
            /// <summary>A commit took the edit (or the session was aborted): no other one sends it until it is edited again.</summary>
            CommitClaimed = 8,
            CommittedOnHandle = 16,
            Disposed = 32,
            /// <summary>The RAM buffer stands for the whole file (an existing file's bytes were read, or it has none).</summary>
            Preloaded = 64,
            ExistedInVault = 128,
            /// <summary>The last write time was set by the program, not by the writing.</summary>
            ExplicitLastWrite = 256,
            /// <summary>A non-streaming RAM commit is actively reading <see cref="_ram"/>; Dispose defers zeroing/disposal until it finishes.</summary>
            RamCommitting = 512
        }
        private int _state;

        private bool Is(State state) => (Volatile.Read(ref _state) & (int)state) != 0;

        /// <summary>Takes <paramref name="remove"/> off and puts <paramref name="add"/> on in one step; returns what it was.</summary>
        private State Change(State add = 0, State remove = 0)
        {
            var seen = Volatile.Read(ref _state);
            while (true)
            {
                var before = Interlocked.CompareExchange(ref _state, (seen & ~(int)remove) | (int)add, seen);
                if (before == seen) return (State)before;
                seen = before;
            }
        }

        /// <summary>Edited in RAM: to be committed (again).</summary>
        private void MarkEdited()
        {
            Change(add: State.Dirty, remove: State.CommitClaimed);
            TouchLastWriteUtc();
        }

        private long Streamed => Volatile.Read(ref _streamedBytes);
        private long HighWater => Math.Max(Streamed, Volatile.Read(ref _highestWrittenEnd));
        private PipeWriter StreamWriter { get { lock (_stateLock) return _pipe!.Writer; } }

        public WriteSession(IVaultBackend vault, string vaultPath, bool existedInVault, long existingSize, bool dirty, VaultEntry? expectedEntry, StreamingControl streaming, CancellationToken providerStop, string? expectedParentObjectId = null, DateTime? explicitLastWriteUtc = null)
        {
            _vault = vault;
            _vaultPath = vaultPath;
            _expectedParentObjectId = expectedParentObjectId;
            _existingSize = existingSize;
            _expectedEntry = expectedEntry;
            _streaming = streaming;
            _providerStop = providerStop;
            _state = (int)((dirty ? State.Dirty : 0) | (existedInVault ? State.ExistedInVault : 0) | (dirty || !existedInVault ? State.Preloaded : 0) | (explicitLastWriteUtc is not null ? State.ExplicitLastWrite : 0));
            _ram = new MemoryStream();
            _committedModifiedUtc = !dirty ? expectedEntry?.ModifiedUtc.UtcDateTime : null;
            _lastWriteUtc = explicitLastWriteUtc ?? (!dirty && expectedEntry is not null ? expectedEntry.ModifiedUtc.UtcDateTime : DateTime.UtcNow);
        }

        public bool ExistedInVault => Is(State.ExistedInVault);
        public VaultEntry? ExpectedEntry { get { lock (_stateLock) return _expectedEntry; } }
        public string? ExpectedParentObjectId { get { lock (_stateLock) return _expectedParentObjectId; } }
        public bool HasRetainedRam { get { lock (_stateLock) return _pipe is null && _ram is not null && Is(State.Preloaded); } }
        public bool HasCommittedOnHandle => Is(State.CommittedOnHandle);
        public bool HasPreSizedReservation { get { lock (_stateLock) return _declaredEndOfFile is not null || _preallocatedHint is not null; } }
        /// <summary>Whether the path need not stay claimed for this session (faulted, or clean with nothing sent on this handle).</summary>
        public bool HoldsNothing(bool countReservation) =>
            IsFaulted || (!IsDirty && !IsStreaming && !HasCommittedOnHandle && !(countReservation && HasPreSizedReservation));
        private long RamWrittenEndLocked => _ramWrittenRanges is [(0, var end), ..] ? end : 0;

        public bool HasIncompletePreSizedRam()
        {
            lock (_stateLock)
                return _pipe is null && _declaredEndOfFile is { } d && (_ram is null || _ram.Length < d || RamWrittenEndLocked < d);
        }
        public bool HasIncompleteLargePreSizedRam()
        {
            lock (_stateLock)
                return _pipe is null && _declaredEndOfFile is { } d && d > RamBufferThreshold && (_ram is null || _ram.Length < d);
        }
        public VaultEntry? ConsumeLastCommittedEntry()
        {
            lock (_stateLock)
            {
                var entry = _lastCommittedEntry;
                _lastCommittedEntry = null;
                return entry;
            }
        }
        public byte[]? ConsumeLastCommittedSha256()
        {
            lock (_stateLock)
            {
                var sha = _lastCommittedSha256;
                _lastCommittedSha256 = null;
                return sha;
            }
        }
        /// <summary>
        /// Detaches the complete RAM plaintext buffer for Cleanup failure rescue ONLY when the edit lives completely in
        /// <see cref="_ram"/> (<c>_pipe is null &amp;&amp; !IsFaulted &amp;&amp; IsDirty</c>, and not an incomplete pre-sized stream
        /// where <c>declaredEof &gt; ram.Length</c>). Immediately zeroes and disposes <see cref="_ram"/> upon detachment.
        /// Caller must hold the session gate.
        /// </summary>
        public bool TryDetachRamForRescue(out byte[]? plaintext, out byte[]? sha256, out VaultEntry? expectedEntry, out DateTime? modifiedUtc, out string? expectedParentObjectId)
        {
            plaintext = null;
            sha256 = null;
            expectedEntry = null;
            modifiedUtc = null;
            expectedParentObjectId = null;
            MemoryStream? ramToDispose;
            lock (_stateLock)
            {
                if (_pipe is not null
                    || IsFaulted
                    || !IsDirty
                    || _ram is null
                    || (_declaredEndOfFile is { } declared && declared > _ram.Length))
                {
                    return false;
                }
                var length = checked((int)_ram.Length);
                var data = new byte[length];
                if (length > 0)
                {
                    if (_ram.TryGetBuffer(out var seg) && seg.Array is not null)
                    {
                        Buffer.BlockCopy(seg.Array, seg.Offset, data, 0, length);
                    }
                    else
                    {
                        _ram.Position = 0;
                        _ram.ReadExactly(data);
                    }
                }
                plaintext = data;
                sha256 = SHA256.HashData(data);
                expectedEntry = _expectedEntry;
                modifiedUtc = ExplicitLastWriteUtc;
                expectedParentObjectId = _expectedParentObjectId;
                ramToDispose = _ram;
                _ram = null;
                Volatile.Write(ref _ramLength, 0);
                ResetRamWrittenRangesLocked(0);
            }
            ZeroAndDisposeMemoryStream(ramToDispose);
            return true;
        }
        private void RecordRamWrittenRangeLocked(long start, long end)
        {
            if (end <= start) return;
            var i = 0;
            while (i < _ramWrittenRanges.Count && _ramWrittenRanges[i].End < start) i++;
            var mergedStart = start;
            var mergedEnd = end;
            var removeStart = i;
            while (i < _ramWrittenRanges.Count && _ramWrittenRanges[i].Start <= mergedEnd)
            {
                if (_ramWrittenRanges[i].Start < mergedStart) mergedStart = _ramWrittenRanges[i].Start;
                if (_ramWrittenRanges[i].End > mergedEnd) mergedEnd = _ramWrittenRanges[i].End;
                i++;
            }
            if (i > removeStart)
                _ramWrittenRanges.RemoveRange(removeStart, i - removeStart);
            _ramWrittenRanges.Insert(removeStart, (mergedStart, mergedEnd));
        }
        private void ClipRamWrittenRangesLocked(long length)
        {
            for (var i = _ramWrittenRanges.Count - 1; i >= 0; i--)
            {
                var (s, e) = _ramWrittenRanges[i];
                if (s >= length)
                    _ramWrittenRanges.RemoveAt(i);
                else if (e > length)
                    _ramWrittenRanges[i] = (s, length);
            }
        }
        private void ResetRamWrittenRangesLocked(long contiguousEnd)
        {
            _ramWrittenRanges.Clear();
            if (contiguousEnd > 0)
                _ramWrittenRanges.Add((0, contiguousEnd));
        }
        private async Task<VaultEntry?> RecoverExistingEntryAsync(string vaultPath, CancellationToken ct)
        {
            var current = await _vault.CurrentFileAsync(vaultPath, ct).ConfigureAwait(false);
            if (current is { IsDirectory: false }) return current;
            var (parent, leafName) = SplitParent(vaultPath);
            if (leafName.Length == 0) return null;
            var children = await _vault.ListChildrenNowAsync(parent, ct).ConfigureAwait(false);
            return children.FirstOrDefault(e => !e.IsDirectory && string.Equals(SplitParent(e.Path).Name, leafName, StringComparison.OrdinalIgnoreCase));
        }
        public bool HasIncompletePreSizedStream()
        {
            lock (_stateLock)
                return _pipe is not null && _declaredEndOfFile is { } exp && Streamed < exp;
        }
        public bool HasReachedDeclaredStreamEnd()
        {
            lock (_stateLock)
                return _pipe is not null && _reorderBuffer.Count == 0 && _declaredEndOfFile is { } exp && exp > 0 && Streamed == exp;
        }
        public string CurrentVaultPath
        {
            get { lock (_stateLock) return _vaultPath; }
        }
        public bool IsStreaming
        {
            get { lock (_stateLock) return _pipe is not null; }
        }
        public bool IsDirty => Is(State.Dirty);
        public bool IsFaulted => Is(State.Faulted);
        public bool HasExplicitLastWriteUtc => Is(State.ExplicitLastWrite);
        public DateTime LastWriteUtc
        {
            get { lock (_stateLock) return _lastWriteUtc; }
        }
        public DateTime EffectiveLastWriteUtc
        {
            get
            {
                lock (_stateLock)
                {
                    return IsDirty || _pipe is not null || HasExplicitLastWriteUtc ? _lastWriteUtc : _committedModifiedUtc ?? _lastWriteUtc;
                }
            }
        }
        private DateTime? ExplicitLastWriteUtc
        {
            get { lock (_stateLock) return HasExplicitLastWriteUtc ? _lastWriteUtc : null; }
        }

        public long CurrentLength
        {
            get
            {
                lock (_stateLock)
                {
                    var written = _pipe is not null ? HighWater : Volatile.Read(ref _ramLength);
                    if (!Is(State.Preloaded) && _existingSize > written) written = _existingSize;
                    return _declaredEndOfFile is { } declared && declared > written ? declared : written;
                }
            }
        }

        public void UpdatePath(string newVaultPath, string? expectedParentObjectId = null)
        {
            lock (_stateLock)
            {
                _vaultPath = newVaultPath;
                _expectedParentObjectId = expectedParentObjectId;
            }
        }

        public void UpdateExpectedEntry(VaultEntry? expectedEntry)
        {
            lock (_stateLock) _expectedEntry = expectedEntry;
        }

        public void MarkDirtyForCreateIfClean() => Change(add: State.Dirty, remove: State.CommitClaimed);

        public void RestoreCleanAfterFailedCommit() => Change(remove: State.Dirty);

        public (DateTime LastWriteUtc, bool ExplicitLastWriteUtc) CaptureLastWriteState()
        {
            lock (_stateLock) return (_lastWriteUtc, HasExplicitLastWriteUtc);
        }

        public void RestoreLastWriteState(DateTime lastWriteUtc, bool explicitLastWriteUtc)
        {
            lock (_stateLock)
            {
                if (IsDirty || _pipe is not null) return;
                _lastWriteUtc = lastWriteUtc;
                Change(add: explicitLastWriteUtc ? State.ExplicitLastWrite : 0, remove: State.ExplicitLastWrite);
            }
        }

        public void SyncCommittedMetadata(VaultEntry entry)
        {
            lock (_stateLock)
            {
                Change(add: State.ExistedInVault, remove: IsDirty ? 0 : State.ExplicitLastWrite);
                _existingSize = entry.PlaintextSize;
                _expectedEntry = entry;
                _committedModifiedUtc = entry.ModifiedUtc.UtcDateTime;
                if (!HasExplicitLastWriteUtc) _lastWriteUtc = entry.ModifiedUtc.UtcDateTime;
            }
        }

        public void RecordCommitted(VaultEntry entry)
        {
            Change(add: State.CommittedOnHandle);
            SyncCommittedMetadata(entry);
        }

        public void RecordCommittedFallback(long committedSize)
        {
            lock (_stateLock)
            {
                Change(add: State.CommittedOnHandle | State.ExistedInVault);
                _existingSize = committedSize;
                _expectedEntry = null;
            }
        }

        public Task WaitForUploadAsync()
        {
            lock (_stateLock) return _uploadTask ?? Task.CompletedTask;
        }

        public void SetLastWriteUtc(DateTime utc)
        {
            lock (_stateLock)
            {
                _lastWriteUtc = utc;
                Change(add: State.ExplicitLastWrite);
            }
        }

        private void TouchLastWriteUtc()
        {
            lock (_stateLock)
            {
                if (!HasExplicitLastWriteUtc) _lastWriteUtc = DateTime.UtcNow;
            }
        }

        private void Poison()
        {
            Change(add: State.Faulted);
            Abort();
        }

        /// <summary>Gives the RAM buffer <paramref name="length"/> bytes; what was never written of them is remembered as still to come.</summary>
        private void ResizeRam(long length)
        {
            lock (_stateLock)
            {
                _ram = EnsureRamCapacityZeroingOld(_ram ?? new MemoryStream(), length);
                SetMemoryStreamLengthZeroingTail(_ram, length);
                Volatile.Write(ref _ramLength, length);
                Change(add: State.Preloaded);
                ClipRamWrittenRangesLocked(length);
                _declaredEndOfFile = length > 0 && RamWrittenEndLocked < length ? length : null;
                _preallocatedHint = null;
            }
        }

        /// <summary>The caller holds the gate (as for every method below that changes the content).</summary>
        public async Task<NtStatus> SetAllocationSizeAsync(long length, CancellationToken ct)
        {
            if (Is(State.Disposed)) return DokanResult.Unsuccessful;
            if (IsFaulted) return DokanResult.NotImplemented;

            if (IsStreaming)
            {
                if (length < HighWater)
                {
                    Poison();
                    return DokanResult.NotImplemented;
                }
                lock (_stateLock)
                {
                    if (_declaredEndOfFile is { } declared && declared > length)
                        _declaredEndOfFile = length;
                }
                return DokanResult.Success;
            }

            // Record or clear large pre-allocation hint (e.g. Explorer CopyFileEx > 16 MiB) on empty/new files without allocating RAM or changing CurrentLength.
            if (Streamed == 0 && Volatile.Read(ref _ramLength) == 0 && CurrentLength == 0)
            {
                lock (_stateLock)
                    _preallocatedHint = length > RamBufferThreshold ? length : null;
            }

            if (length >= CurrentLength) return DokanResult.Success;
            if (length > 0 && await PreloadExistingUnlockedAsync(ct).ConfigureAwait(false) is var preload && preload != DokanResult.Success)
                return preload;

            if (length <= RamBufferThreshold)
            {
                // (no buffer though preloaded: its content was handed over as the handle closed)
                bool detachedAfterPreload;
                lock (_stateLock) detachedAfterPreload = _ram is null && Is(State.Preloaded);
                if (detachedAfterPreload) return DokanResult.Success;
                ResizeRam(length);
            }
            else
            {
                lock (_stateLock)
                {
                    _declaredEndOfFile = length;
                    _preallocatedHint = length;
                }
            }
            MarkEdited();
            return DokanResult.Success;
        }

        public async Task<(bool Handled, NtStatus Status, int BytesRead)> ReadAsync(long offset, byte[] destination, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (IsStreaming)
                    return (true, DokanResult.NotImplemented, 0);
                if (!Is(State.Preloaded) && !IsDirty)
                    return (false, DokanResult.Success, 0);
                lock (_stateLock)
                {
                    if (_ram is null)
                        return (true, DokanResult.NotImplemented, 0);
                    if (offset >= _ram.Length)
                        return (true, DokanResult.Success, 0);
                    _ram.Position = offset;
                    var read = _ram.Read(destination, 0, destination.Length);
                    return (true, DokanResult.Success, read);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<NtStatus> SetEndOfFileAsync(long length, CancellationToken ct)
        {
            if (IsFaulted) return DokanResult.NotImplemented;

            if (IsStreaming)
            {
                var highWater = HighWater;
                if (length < highWater)
                {
                    Poison();
                    return DokanResult.NotImplemented;
                }
                lock (_stateLock)
                {
                    if (length > highWater && (_declaredEndOfFile is null || length > _declaredEndOfFile.Value))
                        return DokanResult.NotImplemented;
                    _declaredEndOfFile = length;
                }
                TouchLastWriteUtc();
                return DokanResult.Success;
            }

            if (!IsDirty && length == CurrentLength)
            {
                if (length <= RamBufferThreshold)
                    lock (_stateLock) _preallocatedHint = null;
                return DokanResult.Success;
            }

            if (length > 0 && await PreloadExistingUnlockedAsync(ct).ConfigureAwait(false) is var preload && preload != DokanResult.Success)
                return preload;

            if (length <= RamBufferThreshold)
            {
                ResizeRam(length);
            }
            else
            {
                // Record large pre-sized EOF (> 16 MiB CopyFileEx / Explorer copy) without pre-allocating RAM.
                lock (_stateLock)
                {
                    if (_ram is { Length: > 0 } || RamWrittenEndLocked > 0)
                        return DokanResult.NotImplemented;
                    _declaredEndOfFile = length;
                }
            }
            MarkEdited();
            return DokanResult.Success;
        }

        public async Task<(NtStatus Status, int BytesWritten, bool ReadyForEagerCommit)> WriteAsync(long offset, ReadOnlyMemory<byte> data, bool isPagingIo, CancellationToken ct)
        {
            try
            {
                if (IsFaulted) return (DokanResult.NotImplemented, 0, false);

                if (!IsStreaming)
                {
                    var preload = await PreloadExistingUnlockedAsync(ct).ConfigureAwait(false);
                    if (preload != DokanResult.Success)
                        return (preload, 0, false);

                    long? declaredEof;
                    long? preallocHint;
                    long ramLen;
                    lock (_stateLock)
                    {
                        declaredEof = _declaredEndOfFile;
                        preallocHint = _preallocatedHint;
                        ramLen = _ram!.Length;
                    }

                    var currentEof = declaredEof is { } d && d > ramLen ? d : ramLen;
                    var targetOffset = offset < 0 ? currentEof : offset;
                    var endOffset = targetOffset + data.Length;
                    var preSizedHint = declaredEof ?? preallocHint ?? 0;
                    // Files <= 16 MiB stay in seekable RAM; pre-sized > 16 MiB copies transition to Pipe on first write
                    // even when an out-of-order initial chunk arrives at targetOffset > 0 within MaxReorderBytes.
                    var startStreamingEarly = preSizedHint > RamBufferThreshold
                        && ramLen == 0
                        && (targetOffset == 0 || (targetOffset > 0 && endOffset <= MaxReorderBytes));
                    if (!startStreamingEarly && endOffset <= RamBufferThreshold)
                    {
                        long ramWrittenEnd;
                        long finalRamLen;
                        lock (_stateLock)
                        {
                            _ram = EnsureRamCapacityZeroingOld(_ram!, endOffset);
                            _ram.Position = targetOffset;
                            _ram.Write(data.Span);
                            finalRamLen = _ram.Length;
                            Volatile.Write(ref _ramLength, finalRamLen);
                            if (data.Length > 0)
                                RecordRamWrittenRangeLocked(targetOffset, endOffset);
                            ramWrittenEnd = RamWrittenEndLocked;
                        }
                        MarkEdited();
                        var readyRam = !isPagingIo
                            && declaredEof is { } exactRam && exactRam > 0
                            && ramWrittenEnd == exactRam
                            && finalRamLen == exactRam;
                        return (DokanResult.Success, data.Length, readyRam);
                    }

                    // Exceeds 16 MiB RAM threshold (or pre-sized > 16 MiB copy): transition to bounded Pipe streaming.
                    if (!startStreamingEarly && targetOffset != ramLen)
                    {
                        if (IsDirty) Poison();
                        return (DokanResult.NotImplemented, 0, false);
                    }

                    await TransitionToPipeUnlockedAsync(ct).ConfigureAwait(false);
                }

                await ThrowIfUploadEndedAsync().ConfigureAwait(false);

                long? streamDeclaredEof;
                lock (_stateLock) streamDeclaredEof = _declaredEndOfFile;
                var currentHighWater = HighWater;
                var streamOffset = offset < 0
                    ? (streamDeclaredEof is { } sd && sd > currentHighWater ? sd : currentHighWater)
                    : offset;
                if (streamOffset < Streamed)
                {
                    Poison();
                    return (DokanResult.NotImplemented, 0, false);
                }

                if (data.Length == 0)
                {
                    Change(add: State.Dirty);
                    TouchLastWriteUtc();
                    return (DokanResult.Success, 0, false);
                }

                if (streamOffset > Streamed)
                {
                    var chunkEnd = streamOffset + data.Length;
                    lock (_stateLock)
                    {
                        if (_reorderBuffer.Count >= MaxReorderChunks
                            || chunkEnd - Streamed > MaxReorderBytes
                            || OverlapsReorderBufferLocked(streamOffset, chunkEnd))
                        {
                            Poison();
                            return (DokanResult.NotImplemented, 0, false);
                        }

                        var copy = data.ToArray();
                        _reorderBuffer[streamOffset] = copy;
                    }
                    if (chunkEnd > Volatile.Read(ref _highestWrittenEnd))
                        Volatile.Write(ref _highestWrittenEnd, chunkEnd);
                    Change(add: State.Dirty);
                    TouchLastWriteUtc();
                    return (DokanResult.Success, data.Length, false);
                }

                // streamOffset == _streamedBytes: reject overlap with any buffered out-of-order chunk ahead.
                lock (_stateLock)
                {
                    foreach (var (firstBufferedOffset, _) in _reorderBuffer)
                    {
                        if (streamOffset + data.Length > firstBufferedOffset)
                        {
                            Poison();
                            return (DokanResult.NotImplemented, 0, false);
                        }
                        break;
                    }
                }

                await WriteToPipeUnlockedAsync(data, ct).ConfigureAwait(false);

                while (true)
                {
                    byte[]? nextChunk;
                    lock (_stateLock)
                    {
                        if (!_reorderBuffer.TryGetValue(Streamed, out nextChunk))
                            break;
                        _reorderBuffer.Remove(Streamed);
                    }
                    try
                    {
                        await WriteToPipeUnlockedAsync(nextChunk, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(nextChunk);
                    }
                }

                Change(add: State.Dirty);
                TouchLastWriteUtc();
                var readyStream = !isPagingIo
                    && streamDeclaredEof is { } exactStream && exactStream > 0
                    && Streamed == exactStream
                    && !HasPendingReorderChunks();
                return (DokanResult.Success, data.Length, readyStream);
            }
            catch
            {
                if (IsStreaming) Poison();
                throw;
            }
        }

        private bool OverlapsReorderBufferLocked(long start, long end)
        {
            foreach (var (existingStart, existingBytes) in _reorderBuffer)
            {
                if (existingStart >= end) break;
                if (existingStart + existingBytes.Length > start) return true;
            }
            return false;
        }

        public bool HasPendingReorderChunks()
        {
            lock (_stateLock) return _reorderBuffer.Count > 0;
        }

        private void ClearReorderBuffer()
        {
            lock (_stateLock)
            {
                foreach (var chunk in _reorderBuffer.Values)
                    CryptographicOperations.ZeroMemory(chunk);
                _reorderBuffer.Clear();
            }
        }

        private async Task WriteToPipeUnlockedAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            _streaming.BeginPusher();
            try
            {
                var flush = await StreamWriter.WriteAsync(bytes, ct).ConfigureAwait(false);
                if (flush.IsCompleted)
                {
                    await WaitForUploadAsync().ConfigureAwait(false);
                    throw new IOException("Upload stream ended unexpectedly.");
                }
                _streaming.TouchActivity();
                var next = Streamed + bytes.Length;
                Volatile.Write(ref _streamedBytes, next);
                if (next > Volatile.Read(ref _highestWrittenEnd))
                    Volatile.Write(ref _highestWrittenEnd, next);
            }
            finally
            {
                _streaming.EndPusher();
            }
        }

        /// <summary>A stream that ended before all was written: its error is the request's.</summary>
        private Task ThrowIfUploadEndedAsync() => WaitForUploadAsync() is { IsCompleted: true } ended ? ended : Task.CompletedTask;

        /// <summary>The stream cannot become the whole file: broken off, its upload waited for, and the error to throw.</summary>
        private async Task<IOException> BreakOffStreamAsync(string reason)
        {
            Poison();
            try { await WaitForUploadAsync().ConfigureAwait(false); }
            catch (Exception) { }
            return new IOException(reason);
        }

        /// <summary>Where and over which version the edit is committed; an existing file whose version is not known is looked up first.</summary>
        private async Task<(string Path, VaultEntry? Expected, DateTime? ModifiedUtc, string? ExpectedParentObjectId)> CommitTargetAsync(CancellationToken ct)
        {
            string path;
            bool existed;
            VaultEntry? expected;
            DateTime? modifiedUtc;
            string? expectedParentObjectId;
            lock (_stateLock)
                (path, existed, expected, modifiedUtc, expectedParentObjectId) = (_vaultPath, ExistedInVault, _expectedEntry, ExplicitLastWriteUtc, _expectedParentObjectId);
            if (existed && expected is null)
            {
                expected = await RecoverExistingEntryAsync(path, ct).ConfigureAwait(false)
                    ?? throw new StorageFileChangedException(path);
                lock (_stateLock) _expectedEntry = expected;
            }
            return (path, expected, modifiedUtc, expectedParentObjectId);
        }

        /// <summary>Reads an existing file's bytes into RAM once. An edit already begun that cannot be completed so faults the session.</summary>
        private async Task<NtStatus> PreloadExistingUnlockedAsync(CancellationToken ct)
        {
            if (Is(State.Preloaded)) return DokanResult.Success;
            bool existed;
            long existingSize;
            string path;
            string? expectedRevision;
            lock (_stateLock)
            {
                existed = ExistedInVault;
                existingSize = _existingSize;
                path = _vaultPath;
                expectedRevision = _expectedEntry?.Revision;
            }
            if (existingSize > RamBufferThreshold)
            {
                if (IsDirty) Poison();
                return DokanResult.NotImplemented;
            }
            MemoryStream ram;
            lock (_stateLock)
            {
                _ram ??= new MemoryStream();
                ram = _ram;
            }
            if (existed)
            {
                lock (_stateLock)
                {
                    SetMemoryStreamLengthZeroingTail(ram, 0);
                    if (existingSize > 0)
                    {
                        ram = EnsureRamCapacityZeroingOld(ram, existingSize);
                        _ram = ram;
                    }
                }
                var buf = ArrayPool<byte>.Shared.Rent(PipeDrainChunkSize);
                try
                {
                    using var readHandle = await _vault.OpenReadAsync(path, existingSize, expectedRevision, ct).ConfigureAwait(false);
                    if (existingSize == 0)
                    {
                        var n = await readHandle.ReadAsync(0, buf.AsMemory(0, 1), ct).ConfigureAwait(false);
                        if (n != 0)
                            throw new StorageFileChangedException(path);
                    }
                    else
                    {
                        long offset = 0;
                        while (offset < existingSize)
                        {
                            var toRead = (int)Math.Min(buf.Length, existingSize - offset);
                            var n = await readHandle.ReadAsync(offset, buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                            if (n == 0)
                                throw new StorageFileChangedException(path);
                            lock (_stateLock) ram.Write(buf, 0, n);
                            offset += n;
                        }
                    }
                }
                catch (Exception ex) when (ex is StorageFileChangedException or StorageConflictException)
                {
                    lock (_stateLock) SetMemoryStreamLengthZeroingTail(ram, 0);
                    if (IsDirty) Poison();
                    return DokanResult.SharingViolation;
                }
                catch
                {
                    lock (_stateLock) SetMemoryStreamLengthZeroingTail(ram, 0);
                    throw;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(buf);
                    ArrayPool<byte>.Shared.Return(buf);
                }
                lock (_stateLock)
                {
                    Volatile.Write(ref _ramLength, ram.Length);
                    ResetRamWrittenRangesLocked(ram.Length);
                }
            }
            else
            {
                lock (_stateLock) ResetRamWrittenRangesLocked(0);
            }
            Change(add: State.Preloaded);
            return DokanResult.Success;
        }

        private async Task TransitionToPipeUnlockedAsync(CancellationToken ct)
        {
            if (Is(State.Aborted))
                throw new OperationCanceledException("Write aborted.");

            // Bound active Pipe streaming uploads to 4 (< NativeVaultBackend._writes' 8 slots) to prevent 9-stream deadlock,
            // and fail cleanly with InsufficientResources if all 4 slots sit completely idle past StreamingStallTimeoutMs.
            var stallTimeoutMs = Math.Max(50, _streaming.StallTimeoutMs());
            var sliceMs = Math.Min(1000, Math.Max(25, stallTimeoutMs / 4));
            using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _providerStop, _abortCts.Token))
            {
                while (!await _streaming.Slots.WaitAsync(sliceMs, waitCts.Token).ConfigureAwait(false))
                {
                    if (_streaming.ActivePushers() > 0)
                    {
                        _streaming.TouchActivity();
                        continue;
                    }
                    if (Environment.TickCount64 - _streaming.LastActivityTicks() >= stallTimeoutMs)
                    {
                        if (IsDirty) Poison();
                        throw new StreamingSlotsExhaustedException();
                    }
                }
            }
            _streaming.TouchActivity();
            var slotHandedToUpload = false;
            try
            {
                if (Is(State.Aborted))
                    throw new OperationCanceledException("Write aborted.");

                var (vaultPath, expectedEntry, modifiedUtc, expectedParentObjectId) = await CommitTargetAsync(ct).ConfigureAwait(false);

                var pipePool = DokanUsbDriveProvider.PipeBackingPoolForTesting.Value is { } backing
                    ? new ZeroingMemoryPool(backing)
                    : ZeroingMemoryPool.Instance;
                var pipe = new Pipe(new PipeOptions(
                    pool: pipePool,
                    pauseWriterThreshold: PipePauseThreshold,
                    resumeWriterThreshold: PipeResumeThreshold,
                    useSynchronizationContext: false));
                var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(_providerStop);
                var uploadToken = uploadCts.Token;
                var readerStream = new ActivityTrackingReadStream(pipe.Reader.AsStream(leaveOpen: true), _streaming.TouchActivity);

                lock (_stateLock)
                {
                    if (Is(State.Aborted))
                    {
                        try { uploadCts.Cancel(); } catch (ObjectDisposedException) { }
                        uploadCts.Dispose();
                        try { pipe.Writer.Complete(new OperationCanceledException("Write aborted.")); } catch (Exception) { }
                        try { pipe.Reader.Complete(new OperationCanceledException("Write aborted.")); } catch (Exception) { }
                        throw new OperationCanceledException("Write aborted.");
                    }
                    _pipe = pipe;
                    _uploadCts = uploadCts;
                    slotHandedToUpload = true;
                    _uploadTask = Task.Run(async () =>
                    {
                        Exception? readerError = null;
                        try
                        {
                            var committedEntry = await _vault.PutVersionEntryAsync(vaultPath, readerStream, expectedEntry, modifiedUtc, uploadToken, expectedParentObjectId).ConfigureAwait(false);
                            lock (_stateLock) _lastCommittedEntry = committedEntry;
                        }
                        catch (Exception ex)
                        {
                            readerError = ex;
                            throw;
                        }
                        finally
                        {
                            try { await pipe.Reader.CompleteAsync(readerError).ConfigureAwait(false); }
                            catch (Exception) { }
                            _streaming.TouchActivity();
                            try { _streaming.Slots.Release(); }
                            catch (ObjectDisposedException) { }
                        }
                    }, CancellationToken.None);
                }

                // Drain existing <= 16 MiB RAM buffer into the Pipe in bounded chunks, then free RAM immediately.
                MemoryStream? ram;
                lock (_stateLock)
                {
                    ram = _ram;
                    _ram = null;
                    Volatile.Write(ref _ramLength, 0);
                    ResetRamWrittenRangesLocked(0);
                }
                if (ram is not null)
                {
                    try
                    {
                        ram.Position = 0;
                        var chunk = new byte[PipeDrainChunkSize];
                        try
                        {
                            int read;
                            while ((read = ram.Read(chunk, 0, chunk.Length)) > 0)
                                await WriteToPipeUnlockedAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(chunk);
                        }
                    }
                    finally
                    {
                        ZeroAndDisposeMemoryStream(ram);
                    }
                }
            }
            catch
            {
                if (!slotHandedToUpload)
                {
                    _streaming.TouchActivity();
                    try { _streaming.Slots.Release(); }
                    catch (ObjectDisposedException) { }
                }
                throw;
            }
        }

        public Task EnterGateAsync(CancellationToken ct) => _gate.WaitAsync(ct);

        public void ExitGate() => _gate.Release();

        public async Task<NtStatus> FlushAsync(CancellationToken ct)
        {
            try
            {
                if (IsFaulted) return DokanResult.NotImplemented;
                await ThrowIfUploadEndedAsync().ConfigureAwait(false);
                if (HasPendingReorderChunks())
                    return DokanResult.Success;
                if (IsStreaming)
                {
                    _streaming.BeginPusher();
                    try
                    {
                        var flush = await StreamWriter.FlushAsync(ct).ConfigureAwait(false);
                        if (flush.IsCompleted)
                            await WaitForUploadAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        _streaming.EndPusher();
                    }
                }
                return DokanResult.Success;
            }
            catch
            {
                if (IsStreaming) Poison();
                throw;
            }
        }

        public async Task<bool> CommitAsync(CancellationToken ct, bool keepRamForFurtherWrites = false, bool computeSha256 = false)
        {
            var streaming = IsStreaming;
            try
            {
                if (IsFaulted)
                {
                    Abort();
                    return false;
                }
                if (!IsDirty || (Change(add: State.CommitClaimed) & State.CommitClaimed) != 0) return false;
                lock (_stateLock) _lastCommittedSha256 = null;

                if (!streaming)
                {
                    long? declaredEof;
                    MemoryStream? ram;
                    lock (_stateLock)
                    {
                        if (Is(State.Disposed) || _ram is null)
                            return false;
                        Change(add: State.RamCommitting);
                        declaredEof = _declaredEndOfFile;
                        ram = _ram;
                    }
                    try
                    {
                        // Never zero-fill multi-GB pre-sized files when source crashed or cancelled before writing data.
                        if (declaredEof is { } targetLen && targetLen > RamBufferThreshold && ram.Length < targetLen)
                        {
                            Poison();
                            throw new IOException("Incomplete pre-sized write stream.");
                        }

                        var (vaultPath, expectedEntry, modifiedUtc, expectedParentObjectId) = await CommitTargetAsync(ct).ConfigureAwait(false);
                        byte[]? sha256 = null;
                        if (computeSha256)
                        {
                            if (ram.TryGetBuffer(out var seg) && seg.Array is not null)
                                sha256 = SHA256.HashData(seg.Array.AsSpan(seg.Offset, checked((int)ram.Length)));
                            else
                            {
                                ram.Position = 0;
                                sha256 = SHA256.HashData(ram);
                            }
                        }
                        ram.Position = 0;
                        var committedEntry = await _vault.PutVersionEntryAsync(vaultPath, ram, expectedEntry, modifiedUtc, ct, expectedParentObjectId).ConfigureAwait(false);
                        lock (_stateLock)
                        {
                            _lastCommittedEntry = committedEntry;
                            _lastCommittedSha256 = sha256;
                        }
                        if (keepRamForFurtherWrites)
                        {
                            lock (_stateLock)
                            {
                                _declaredEndOfFile = null;
                                ResetRamWrittenRangesLocked(ram.Length);
                            }
                        }
                        Change(remove: keepRamForFurtherWrites ? State.Dirty | State.CommitClaimed : State.Dirty);
                        return true;
                    }
                    finally
                    {
                        MemoryStream? deferredDisposeRam = null;
                        lock (_stateLock)
                        {
                            Change(remove: State.RamCommitting);
                            if (Is(State.Disposed) && _ram is not null)
                            {
                                deferredDisposeRam = _ram;
                                _ram = null;
                                Volatile.Write(ref _ramLength, 0);
                            }
                        }
                        ZeroAndDisposeMemoryStream(deferredDisposeRam);
                    }
                }

                _streaming.BeginPusher();
                try
                {
                    if (HasPendingReorderChunks())
                    {
                        ClearReorderBuffer();
                        throw await BreakOffStreamAsync("Incomplete non-contiguous write stream.").ConfigureAwait(false);
                    }

                    // Abort instead of zero-padding if source crashed or cancelled before reaching declared EOF.
                    if (HasIncompletePreSizedStream())
                        throw await BreakOffStreamAsync("Incomplete pre-sized write stream.").ConfigureAwait(false);

                    await StreamWriter.CompleteAsync().ConfigureAwait(false);
                    await WaitForUploadAsync().ConfigureAwait(false);
                }
                finally
                {
                    _streaming.EndPusher();
                }
                var committedLen = Streamed;
                CancellationTokenSource? doneCts;
                MemoryStream? staleRam;
                lock (_stateLock)
                {
                    _pipe = null;
                    _uploadTask = null;
                    doneCts = _uploadCts;
                    _uploadCts = null;
                    _declaredEndOfFile = null;
                    _preallocatedHint = null;
                    _existingSize = committedLen;
                    Change(add: State.ExistedInVault | State.CommittedOnHandle, remove: State.Preloaded | State.Dirty | State.CommitClaimed);
                    staleRam = _ram;
                    _ram = null;
                    Volatile.Write(ref _ramLength, 0);
                    ResetRamWrittenRangesLocked(0);
                    Volatile.Write(ref _streamedBytes, 0);
                    Volatile.Write(ref _highestWrittenEnd, 0);
                }
                ZeroAndDisposeMemoryStream(staleRam);
                doneCts?.Dispose();
                return true;
            }
            catch
            {
                if (streaming)
                    Poison();
                else if (!IsFaulted)
                    // Transient RAM commit failure: still dirty, and a later FlushFileBuffers / Cleanup may try again.
                    Change(remove: State.CommitClaimed);
                throw;
            }
        }

        public void Abort()
        {
            if ((Change(add: State.Aborted) & State.Aborted) != 0) return;
            Change(add: State.CommitClaimed);
            ClearReorderBuffer();
            try { _abortCts.Cancel(); }
            catch (ObjectDisposedException) { }
            CancellationTokenSource? cts;
            Pipe? pipe;
            Task? uploadTask;
            lock (_stateLock)
            {
                cts = _uploadCts;
                pipe = _pipe;
                uploadTask = _uploadTask;
            }
            try { cts?.Cancel(); }
            catch (ObjectDisposedException) { }
            try { pipe?.Reader.CancelPendingRead(); }
            catch (Exception) { }
            try { pipe?.Writer.Complete(new OperationCanceledException("Write aborted.")); }
            catch (Exception) { }
            // System.IO.Pipelines single-reader ownership: only complete PipeReader from Abort() when no active
            // upload reader task owns it; otherwise the upload task's finally completes PipeReader once it exits.
            if (pipe is not null && (uploadTask is null || uploadTask.IsCompleted))
            {
                try { pipe.Reader.Complete(new OperationCanceledException("Write aborted.")); }
                catch (Exception) { }
            }
        }

        public void Dispose()
        {
            if ((Change(add: State.Disposed) & State.Disposed) != 0) return;
            Abort();
            ClearReorderBuffer();
            Task? task;
            MemoryStream? ram = null;
            CancellationTokenSource? uploadCts;
            lock (_stateLock)
            {
                (task, uploadCts) = (_uploadTask, _uploadCts);
                _uploadCts = null;
                if (!Is(State.RamCommitting))
                {
                    ram = _ram;
                    _ram = null;
                    Volatile.Write(ref _ramLength, 0);
                }
            }
            if (task is { IsCompleted: false })
            {
                try { task.GetAwaiter().GetResult(); }
                catch (Exception) { }
            }
            ZeroAndDisposeMemoryStream(ram);
            uploadCts?.Dispose();
            _abortCts.Dispose();
            // Do not dispose _gate (SemaphoreSlim without AvailableWaitHandle holds zero unmanaged OS handles);
            // avoids ObjectDisposedException if a late concurrent caller enters/exits around disposal.
        }
    }
}

/// <summary>
/// Thin <see cref="MemoryPool{T}"/> wrapper over <see cref="MemoryPool{T}.Shared"/> that zeros every rented buffer
/// via <see cref="CryptographicOperations.ZeroMemory"/> before returning it to the shared pool, so plaintext chunks
/// streamed through <see cref="Pipe"/> (&gt; 16 MiB uploads) never linger in <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
internal sealed class ZeroingMemoryPool : MemoryPool<byte>
{
    internal static readonly ZeroingMemoryPool Instance = new(Shared);

    private readonly MemoryPool<byte> _inner;

    internal ZeroingMemoryPool(MemoryPool<byte> inner) => _inner = inner;

    public override int MaxBufferSize => _inner.MaxBufferSize;

    public override IMemoryOwner<byte> Rent(int minBufferSize = -1) =>
        new ZeroingMemoryOwner(_inner.Rent(minBufferSize));

    protected override void Dispose(bool disposing)
    {
    }

    private sealed class ZeroingMemoryOwner(IMemoryOwner<byte> inner) : IMemoryOwner<byte>
    {
        private IMemoryOwner<byte>? _inner = inner;

        public Memory<byte> Memory
        {
            get
            {
                var current = Volatile.Read(ref _inner) ?? throw new ObjectDisposedException(nameof(ZeroingMemoryOwner));
                return current.Memory;
            }
        }

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _inner, null);
            if (current is null) return;
            try
            {
                CryptographicOperations.ZeroMemory(current.Memory.Span);
            }
            finally
            {
                current.Dispose();
            }
        }
    }
}
